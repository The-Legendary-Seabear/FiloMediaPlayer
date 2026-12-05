namespace Filo.Api.Models
{
    /// <summary>
    /// An S3 object that must be deleted because the database record that
    /// owned it was deleted.
    /// </summary>
    /// <remarks>
    /// PostgreSQL and S3 cannot share a transaction. The row is written in the
    /// same transaction that deletes the owning record, so the intent to
    /// delete the object is never lost. It is removed once S3 confirms the
    /// deletion; until then <see cref="Infrastructure.StorageCleanupWorker"/>
    /// retries it.
    /// </remarks>
    public class PendingStorageDeletion
    {
        public int PendingStorageDeletionId { get; set; }

        public string S3ObjectKey { get; set; } = string.Empty;

        // The user who owned the deleted record. Only keys under this user's
        // prefixes are ever deleted.
        public int OwnerUserId { get; set; }

        // What was deleted, e.g. "Media" or "Thumbnail". Diagnostic only.
        public string Reason { get; set; } = string.Empty;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public DateTime? LastAttemptAt { get; set; }

        public int AttemptCount { get; set; }

        public string? LastError { get; set; }
    }
}
