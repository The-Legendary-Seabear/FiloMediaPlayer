using Amazon.S3;
using Amazon.S3.Model;
using Filo.Api.Data;
using Filo.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Filo.Api.Infrastructure
{
    /// <summary>
    /// Deletes S3 objects whose database records were deleted.
    /// </summary>
    /// <remarks>
    /// Usage: call <see cref="Enqueue"/> before the SaveChanges that deletes
    /// the record, so the pending deletion commits in the same transaction.
    /// After the commit call <see cref="TryDeleteAsync"/>. Anything it cannot
    /// delete stays queued and <see cref="StorageCleanupWorker"/> retries it.
    /// S3 deletes are idempotent, so a retry is always safe.
    /// </remarks>
    public class StorageCleanupService
    {
        private const int MaxErrorLength = 2000;

        private readonly FiloDbContext _context;
        private readonly IAmazonS3 _cloudStorage;
        private readonly IConfiguration _configuration;
        private readonly ILogger<StorageCleanupService> _logger;

        public StorageCleanupService(
            FiloDbContext context,
            IAmazonS3 cloudStorage,
            IConfiguration configuration,
            ILogger<StorageCleanupService> logger)
        {
            _context = context;
            _cloudStorage = cloudStorage;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// Adds a pending deletion to the context. It is saved by the caller's
        /// next SaveChanges.
        /// </summary>
        public PendingStorageDeletion Enqueue(string s3ObjectKey, int ownerUserId, string reason)
        {
            var pending = new PendingStorageDeletion
            {
                S3ObjectKey = s3ObjectKey,
                OwnerUserId = ownerUserId,
                Reason = reason,
                CreatedAt = DateTime.UtcNow
            };

            _context.PendingStorageDeletions.Add(pending);
            return pending;
        }

        /// <summary>
        /// Objects may only be deleted from the owner's own prefixes, so a
        /// bad key can never remove another user's files.
        /// </summary>
        public static bool IsOwnedKey(string s3ObjectKey, int ownerUserId) =>
            !string.IsNullOrWhiteSpace(s3ObjectKey) &&
            !s3ObjectKey.Contains("..") &&
            (s3ObjectKey.StartsWith($"users/{ownerUserId}/", StringComparison.Ordinal) ||
             s3ObjectKey.StartsWith($"processed/{ownerUserId}/", StringComparison.Ordinal));

        /// <summary>
        /// Tries to delete the given (already saved) pending deletions. Never
        /// throws; failures are recorded on the rows for a later retry.
        /// </summary>
        /// <returns>True if every object was handled.</returns>
        public async Task<bool> TryDeleteAsync(
            IReadOnlyCollection<PendingStorageDeletion> items,
            CancellationToken cancellationToken = default)
        {
            if (items.Count == 0)
                return true;

            bool allHandled = true;
            var bucketName = _configuration["AWS:BucketName"];

            foreach (var item in items)
            {
                if (!IsOwnedKey(item.S3ObjectKey, item.OwnerUserId))
                {
                    // Never retried: deleting it would be wrong, not just failing.
                    _logger.LogWarning(
                        "Storage cleanup: refused to delete key {Key} outside user {UserId}'s prefixes.",
                        item.S3ObjectKey, item.OwnerUserId);

                    _context.PendingStorageDeletions.Remove(item);
                    continue;
                }

                try
                {
                    // Another record may (still or again) use this object.
                    bool stillReferenced =
                        await _context.MediaFiles.AnyAsync(m => m.S3ObjectKey == item.S3ObjectKey, cancellationToken) ||
                        await _context.Thumbnails.AnyAsync(t => t.S3ObjectKey == item.S3ObjectKey, cancellationToken);

                    if (stillReferenced)
                    {
                        _logger.LogWarning(
                            "Storage cleanup: key {Key} is still referenced; the object was kept.",
                            item.S3ObjectKey);

                        _context.PendingStorageDeletions.Remove(item);
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(bucketName))
                        throw new InvalidOperationException("S3 bucket is not configured.");

                    await _cloudStorage.DeleteObjectAsync(
                        new DeleteObjectRequest
                        {
                            BucketName = bucketName,
                            Key = item.S3ObjectKey
                        },
                        cancellationToken);

                    _context.PendingStorageDeletions.Remove(item);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    allHandled = false;
                    break;
                }
                catch (Exception ex)
                {
                    allHandled = false;

                    item.AttemptCount++;
                    item.LastAttemptAt = DateTime.UtcNow;
                    item.LastError = Truncate(ex.Message);

                    _logger.LogWarning(ex,
                        "Storage cleanup: could not delete {Key} (attempt {Attempt}); it will be retried.",
                        item.S3ObjectKey, item.AttemptCount);
                }
            }

            try
            {
                await _context.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The objects that were deleted stay queued; deleting them
                // again later is harmless.
                allHandled = false;
                _logger.LogError(ex, "Storage cleanup: could not update the pending deletion queue.");
            }

            return allHandled;
        }

        /// <summary>
        /// Retries pending deletions that have not been attempted recently.
        /// </summary>
        /// <returns>The number of rows attempted.</returns>
        public async Task<int> ProcessDueAsync(
            int batchSize,
            TimeSpan retryAfter,
            CancellationToken cancellationToken = default)
        {
            var cutoff = DateTime.UtcNow - retryAfter;

            // Rows created moments ago are still being handled by the request
            // that created them.
            var due = await _context.PendingStorageDeletions
                .Where(d => (d.LastAttemptAt ?? d.CreatedAt) < cutoff)
                .OrderBy(d => d.PendingStorageDeletionId)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            if (due.Count > 0)
                await TryDeleteAsync(due, cancellationToken);

            return due.Count;
        }

        private static string Truncate(string message) =>
            message.Length <= MaxErrorLength ? message : message[..MaxErrorLength];
    }
}
