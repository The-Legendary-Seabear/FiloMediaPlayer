using Amazon.S3;
using Amazon.S3.Model;
using Filo.Api.Data;
using Filo.Api.DTOs;
using Filo.Api.Infrastructure;
using Filo.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;
using static Microsoft.EntityFrameworkCore.DbLoggerCategory;

namespace Filo.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class MediaController : ControllerBase
    {
        private readonly IAmazonS3 _cloudStorage;
        private readonly IConfiguration _configuration;
        private readonly FiloDbContext _context;
        private readonly StorageCleanupService _storageCleanup;

        // A processing job whose worker has not reported for this long is
        // treated as dead and no longer blocks deleting its media.
        internal static readonly TimeSpan ActiveJobHeartbeatWindow = TimeSpan.FromMinutes(2);

        public MediaController(IAmazonS3 cloudStorage, IConfiguration configuration, FiloDbContext context, StorageCleanupService storageCleanup)
        {
            _cloudStorage = cloudStorage;
            _configuration = configuration;
            _context = context;
            _storageCleanup = storageCleanup;

        }

        [RequestSizeLimit(6_000_000_000)]
        [RequestFormLimits(MultipartBodyLengthLimit = 6_000_000_000)]
        [HttpPost("upload")]
        public async Task<IActionResult> UploadMedia([FromForm]IFormFile file, [FromForm]string name)
        {
            if(file == null || file.Length == 0)
            {
                return BadRequest();
            }
            if(string.IsNullOrWhiteSpace(name))
            {
                return BadRequest();
            }

            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId)) 
            {
                return Unauthorized();
            }

            var fileExtension = Path.GetExtension(file.FileName);
            var uniqueId = Guid.NewGuid();
            string awsPath = $"users/{userId}/media/{uniqueId}{fileExtension}";

            var bucketName = _configuration["AWS:BucketName"];
            if (string.IsNullOrEmpty(bucketName))
            {
                return BadRequest();
            }

            PutObjectRequest objectRequest = new PutObjectRequest();
            objectRequest.BucketName = bucketName;
            objectRequest.Key = awsPath;
            objectRequest.InputStream = file.OpenReadStream();

            var response = await _cloudStorage.PutObjectAsync(objectRequest);
            if(response.HttpStatusCode != System.Net.HttpStatusCode.OK)
            {
                return BadRequest();
            }

            // Decided by the extension when known (this also covers the old
            // .mov special case), since clients may send no part type.
            var contentType = MediaContentTypes.Resolve(file.ContentType, file.FileName);

            MediaFile media = new MediaFile();
            media.Title = name;
            media.UserId = userId;
            media.OriginalFileName = file.FileName;
            media.S3ObjectKey = awsPath;
            media.ContentType = contentType;

            // The processing worker checks downloaded sources against this
            // size; it was never recorded (always 0), which silently turned
            // that integrity check off for every uploaded file.
            media.FileSizeBytes = file.Length;

            _context.MediaFiles.Add(media);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Media created successfully" });
        }

        [HttpGet("{mediaFileId}/playback")]
        public async Task<IActionResult> GetPlaybackUrl(int mediaFileId)
        {
            if(!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId)) 
            {
                return Unauthorized();
            }

            var media = await _context.MediaFiles.Include(mf => mf.Thumbnail).FirstOrDefaultAsync(mf => mf.UserId == userId && mf.MediaFileId == mediaFileId);
            if(media == null)
            {
                return NotFound();
            }

            System.Diagnostics.Debug.WriteLine(
    $"Normalization API: Media ID = {media.MediaFileId}, " +
    $"Gain = {media.NormalizationGainDb?.ToString("F2") ?? "NULL"}");



            var bucketName = _configuration["AWS:BucketName"];
            if(string.IsNullOrEmpty(bucketName))
            {
                return BadRequest();
            }

            var getPreSignedUrlRequest = new GetPreSignedUrlRequest
            {
                BucketName = bucketName,
                Key = media.S3ObjectKey,
                Expires = DateTime.UtcNow.AddHours(2)
            };

            var mediaUrl = _cloudStorage.GetPreSignedURL(getPreSignedUrlRequest);

            if(media.Thumbnail != null)
            {
                var thumbnailPreSignedURL = new GetPreSignedUrlRequest
                {
                    BucketName = bucketName,
                    Key = media.Thumbnail.S3ObjectKey,
                    Expires = DateTime.UtcNow.AddHours(2)
                };

                var thumbnailurl = _cloudStorage.GetPreSignedURL(thumbnailPreSignedURL);

                var playbackMediaResponseWithThumbnail = new PlaybackMediaResponse { Title = media.Title, MediaFileId = media.MediaFileId, PlaybackUrl = mediaUrl , ContentType = media.ContentType, ThumbnailUrl = thumbnailurl, NormalizationGainDb = media.NormalizationGainDb };

                return Ok(playbackMediaResponseWithThumbnail);
            }

            var playbackMediaResponse = new PlaybackMediaResponse { Title = media.Title, MediaFileId = media.MediaFileId, PlaybackUrl = mediaUrl, ContentType = media.ContentType, NormalizationGainDb = media.NormalizationGainDb };

            return Ok(playbackMediaResponse);
        }

        [HttpGet("{mediaFileId}")]
        public async Task<IActionResult> GetMedia(int mediaFileId)
        {
            // Retrieve authenticated user ID
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            // Retrieve media belonging to user
            var media = await _context.MediaFiles.Include(mf => mf.Thumbnail).FirstOrDefaultAsync(mf => mf.UserId == userId && mf.MediaFileId == mediaFileId);
            if (media == null)
            {
                return NotFound();
            }


            if (media.Thumbnail != null)
            {
                var bucketName = _configuration["AWS:BucketName"];
                if (string.IsNullOrEmpty(bucketName))
                {
                    return BadRequest();
                }

                var request = new GetPreSignedUrlRequest
                {
                    BucketName = bucketName,
                    Key = media.Thumbnail.S3ObjectKey,
                    Expires = DateTime.UtcNow.AddMinutes(30)
                };

                var imageUrl = _cloudStorage.GetPreSignedURL(request);
                var mediaResponseWithThumbnail = new MediaResponse { MediaFileId = media.MediaFileId, Title = media.Title, ThumbnailId = media.ThumbnailId, ThumbnailUrl = imageUrl, OriginalFileName = media.OriginalFileName, ContentType = media.ContentType };
                return Ok(mediaResponseWithThumbnail);
                }

            var mediaResponseWithoutThumbnail = new MediaResponse { MediaFileId = media.MediaFileId, Title = media.Title, ThumbnailId = media.ThumbnailId, OriginalFileName = media.OriginalFileName, ContentType = media.ContentType };

            return Ok(mediaResponseWithoutThumbnail);
        }

        [HttpPut("{mediaFileId}")]
        public async Task<IActionResult> UpdateMedia( int mediaFileId, UpdateMediaRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var media = await _context.MediaFiles.Include(mf => mf.Thumbnail).FirstOrDefaultAsync(mf => mf.UserId == userId && mf.MediaFileId == mediaFileId);
            if (media == null)
            {
                return NotFound();
            }

            if(request == null || string.IsNullOrWhiteSpace(request.Title))
            {
                return BadRequest();
            }

            if(request.ThumbnailId != media.ThumbnailId)
            {
                if (request.ThumbnailId.HasValue)
                {
                    var thumbnail = await _context.Thumbnails.FirstOrDefaultAsync(tm => tm.ThumbnailId == request.ThumbnailId && tm.UserId == userId);
                    if (thumbnail == null)
                    {
                        return NotFound();
                    }

                    media.ThumbnailId = request.ThumbnailId;

                }

                else
                {
                    media.ThumbnailId = null;
                }
            }

            if (request.Title != media.Title)
            {
                media.Title = request.Title;
            }

            await _context.SaveChangesAsync();

            return Ok();
        }

        [HttpGet("{mediaFileId}/playlists")]
        public async Task<IActionResult> GetMediaPlaylists(int mediaFileId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var media = await _context.MediaFiles.FirstOrDefaultAsync(mf => mf.MediaFileId == mediaFileId && mf.UserId == userId);

            if (media == null)
            {
                return NotFound();
            }

            var playlistIds = await _context.PlaylistMedia.Where(pm => pm.MediaFileId == mediaFileId).Select(pm => pm.PlaylistId).ToListAsync();
            var playlists = await _context.Playlists.Where(p => p.UserId == userId && playlistIds.Contains(p.PlaylistId)).Select(p => new PlaylistResponse{ PlaylistId = p.PlaylistId, Name = p.Name}).ToListAsync();

            return Ok(playlists);
        }

        [HttpGet("{mediaFileId}/available-playlists")]
        public async Task<IActionResult> GetAvailableMediaPlaylists(int mediaFileId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var media = await _context.MediaFiles.FirstOrDefaultAsync(mf => mf.MediaFileId == mediaFileId && mf.UserId == userId);

            if (media == null)
            {
                return NotFound();
            }

            var playlistIds = await _context.PlaylistMedia.Where(pm => pm.MediaFileId == mediaFileId).Select(pm => pm.PlaylistId).ToListAsync();

            var playlists = await _context.Playlists.Where(p => p.UserId == userId && !playlistIds.Contains(p.PlaylistId)).Select(p => new PlaylistResponse{ PlaylistId = p.PlaylistId, Name = p.Name}).ToListAsync();

            return Ok(playlists);
        }


        [HttpGet]
        public async Task<IActionResult> GetAllMedia()
        {
            if (!int.TryParse(
                User.FindFirstValue(ClaimTypes.NameIdentifier),
                out int userId))
            {
                return Unauthorized();
            }

            var mediaFiles = await _context.MediaFiles
                .AsNoTracking()
                .Where(m => m.UserId == userId)
                .Include(m => m.Thumbnail)
                .OrderBy(m => m.Title)
                .ToListAsync();

            var bucketName = _configuration["AWS:BucketName"];

            if (string.IsNullOrWhiteSpace(bucketName))
                return StatusCode(500, "S3 bucket is not configured.");

            var results = new List<MediaResponse>();

            foreach (var media in mediaFiles)
            {
                string? thumbnailUrl = null;

                if (media.Thumbnail != null)
                {
                    var request = new GetPreSignedUrlRequest
                    {
                        BucketName = bucketName,
                        Key = media.Thumbnail.S3ObjectKey,
                        Expires = DateTime.UtcNow.AddMinutes(30)
                    };

                    thumbnailUrl = _cloudStorage.GetPreSignedURL(request);
                }

                results.Add(new MediaResponse
                {
                    MediaFileId = media.MediaFileId,
                    Title = media.Title,
                    OriginalFileName = media.OriginalFileName,
                    ContentType = media.ContentType,
                    ThumbnailId = media.ThumbnailId,
                    ThumbnailUrl = thumbnailUrl
                });
            }

            return Ok(results);
        }

        // Deletes the media record, its playlist entries and bookmarks, and its
        // S3 object. The thumbnail it uses and the playlists containing it are
        // independent and are left untouched. Converted copies are separate
        // media records and are kept too.
        [HttpDelete("{mediaFileId}")]
        public async Task<IActionResult> DeleteMedia(int mediaFileId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (mediaFileId <= 0)
            {
                return BadRequest("Invalid media id.");
            }

            // Another user's media is reported as missing, as elsewhere.
            var media = await _context.MediaFiles.FirstOrDefaultAsync(m => m.MediaFileId == mediaFileId && m.UserId == userId);
            if (media == null)
            {
                return NotFound();
            }

            var unfinishedJobs = await _context.ProcessingJobs
                .Where(j => j.OwnerUserId == userId &&
                    (j.Status == ProcessingJobStatus.Queued || j.Status == ProcessingJobStatus.Processing))
                .ToListAsync();

            var jobsUsingMedia = unfinishedJobs.Where(j => JobUsesMedia(j, mediaFileId)).ToList();
            var heartbeatCutoff = DateTime.UtcNow - ActiveJobHeartbeatWindow;

            // A worker is reading this file right now.
            if (jobsUsingMedia.Any(j => j.Status == ProcessingJobStatus.Processing &&
                (j.LastHeartbeatAt ?? j.StartedAt ?? j.CreatedAt) >= heartbeatCutoff))
            {
                return Conflict("This media is being processed. Wait for the conversion to finish, then try again.");
            }

            await using var transaction = await _context.Database.BeginTransactionAsync();

            // Jobs that have not started yet would fail without their source.
            // Only still-queued jobs are canceled, so a job a worker claims at
            // this moment is not overwritten (it fails cleanly on the missing
            // source instead).
            var queuedJobIds = jobsUsingMedia
                .Where(j => j.Status == ProcessingJobStatus.Queued)
                .Select(j => j.ProcessingJobId)
                .ToList();

            if (queuedJobIds.Count > 0)
            {
                await _context.ProcessingJobs
                    .Where(j => queuedJobIds.Contains(j.ProcessingJobId) && j.Status == ProcessingJobStatus.Queued)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(j => j.Status, ProcessingJobStatus.Canceled)
                        .SetProperty(j => j.ErrorMessage, "The source media was deleted.")
                        .SetProperty(j => j.CompletedAt, DateTime.UtcNow));
            }

            // Removed or detached explicitly rather than relying on database
            // cascades, so exactly these rows change and nothing else.
            var playlistEntries = await _context.PlaylistMedia.Where(pm => pm.MediaFileId == mediaFileId).ToListAsync();
            _context.PlaylistMedia.RemoveRange(playlistEntries);

            var bookmarks = await _context.MediaBookmarks.Where(b => b.MediaFileId == mediaFileId).ToListAsync();
            _context.MediaBookmarks.RemoveRange(bookmarks);

            // Job history is kept, without the link to the deleted media.
            var linkedJobs = await _context.ProcessingJobs
                .Where(j => j.MediaFileId == mediaFileId || j.OutputMediaFileId == mediaFileId)
                .ToListAsync();

            foreach (var job in linkedJobs)
            {
                if (job.MediaFileId == mediaFileId)
                    job.MediaFileId = null;

                if (job.OutputMediaFileId == mediaFileId)
                    job.OutputMediaFileId = null;
            }

            _context.MediaFiles.Remove(media);

            // Committed together with the deletion, so the S3 object is
            // deleted eventually even if S3 is unavailable right now.
            PendingStorageDeletion? pending = null;
            if (!string.IsNullOrWhiteSpace(media.S3ObjectKey))
            {
                pending = _storageCleanup.Enqueue(media.S3ObjectKey, userId, "Media");
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            // The media is deleted at this point; a storage failure is retried
            // in the background and is not an error for the user.
            if (pending != null)
            {
                await _storageCleanup.TryDeleteAsync(new[] { pending });
            }

            return NoContent();
        }

        private static bool JobUsesMedia(ProcessingJob job, int mediaFileId)
        {
            if (job.MediaFileId == mediaFileId || job.OutputMediaFileId == mediaFileId)
                return true;

            // Grafting jobs list their sources in the parameters.
            if (job.JobType != "MediaGrafting" || string.IsNullOrWhiteSpace(job.ParametersJson))
                return false;

            try
            {
                using var document = JsonDocument.Parse(job.ParametersJson);

                if (!document.RootElement.TryGetProperty("MediaFileIds", out var ids) ||
                    ids.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                return ids.EnumerateArray().Any(id =>
                    id.ValueKind == JsonValueKind.Number &&
                    id.TryGetInt32(out var value) &&
                    value == mediaFileId);
            }
            catch (JsonException)
            {
                return false;
            }
        }


    }

}
