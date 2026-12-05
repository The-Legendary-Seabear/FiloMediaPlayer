using Amazon.S3;
using Amazon.S3.Model;
using Filo.Api.Data;
using Filo.Api.DTOs;
using Filo.Api.Infrastructure;
using Filo.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace Filo.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class ThumbnailsController : ControllerBase
    {

        private readonly IAmazonS3 _cloudStorage;
        private readonly IConfiguration _configuration;
        private readonly FiloDbContext _context;
        private readonly StorageCleanupService _storageCleanup;

        // Matches the limit of the name field in the client.
        internal const int MaxNameLength = 255;

        public ThumbnailsController(IAmazonS3 cloudStorage, IConfiguration configuration, FiloDbContext context, StorageCleanupService storageCleanup)
        {
            _cloudStorage = cloudStorage;
            _configuration = configuration;
            _context = context;
            _storageCleanup = storageCleanup;

        }


            [HttpPost("upload")]
        public async Task<IActionResult> UploadThumbnail([FromForm] IFormFile file, [FromForm] string name)
        {
            if (file == null || file.Length == 0)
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
            string awsPath = $"users/{userId}/thumbnails/{uniqueId}{fileExtension}";

            var bucketName = _configuration["AWS:BucketName"];
            if (string.IsNullOrWhiteSpace(bucketName))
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

            Thumbnail thumbnail = new Thumbnail();
            thumbnail.UserId = userId;
            thumbnail.Name = name;
            thumbnail.S3ObjectKey = awsPath;

            _context.Thumbnails.Add(thumbnail);
            await _context.SaveChangesAsync();

            return Ok(new { message = "Thumbnail created successfully" });
        }

        [HttpGet]
        public async Task<IActionResult> GetThumbnails()
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var queryThumbnails = await _context.Thumbnails.Where(t => t.UserId == userId).ToListAsync();

            var bucketName = _configuration["AWS:BucketName"];
            if (string.IsNullOrWhiteSpace(bucketName))
            {
                return BadRequest();
            }

            var thumbnailResponses = queryThumbnails.Select(thumbnail =>
            {
                var request = new GetPreSignedUrlRequest
                {
                    BucketName = bucketName,
                    Key = thumbnail.S3ObjectKey,
                    Expires = DateTime.UtcNow.AddMinutes(30)
                };

                var imageUrl = _cloudStorage.GetPreSignedURL(request);

                return new ThumbnailResponse { ThumbnailId = thumbnail.ThumbnailId, Name = thumbnail.Name, ImageUrl = imageUrl };
            }).ToList();


            return Ok(thumbnailResponses);
        }

        [HttpGet("{thumbnailId}")]
        public async Task<IActionResult> GetOneThumbnail(int thumbnailId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            var queryThumbnail = await _context.Thumbnails.FirstOrDefaultAsync(t => t.UserId == userId && t.ThumbnailId == thumbnailId);
            if(queryThumbnail == null)
            {
                return NotFound();
            }

            var bucketName = _configuration["AWS:BucketName"];
            if (string.IsNullOrWhiteSpace(bucketName))
            {
                return BadRequest();
            }

            var request = new GetPreSignedUrlRequest
            {
                BucketName = bucketName,
                Key = queryThumbnail.S3ObjectKey,
                Expires = DateTime.UtcNow.AddMinutes(30)
            };

            var imageUrl = _cloudStorage.GetPreSignedURL(request);

            var thumbnailResponse = new ThumbnailResponse
            {
                ThumbnailId = queryThumbnail.ThumbnailId, Name = queryThumbnail.Name, ImageUrl = imageUrl
            };

            return Ok(thumbnailResponse);
        }

        // Renames the thumbnail. The name is its only editable property; the
        // image and the media/playlists using it do not change.
        [HttpPut("{thumbnailId}")]
        public async Task<IActionResult> UpdateThumbnail(int thumbnailId, UpdateThumbnailRequest request)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Name))
            {
                return BadRequest("Please enter a thumbnail name.");
            }

            var name = request.Name.Trim();
            if (name.Length > MaxNameLength)
            {
                return BadRequest($"Thumbnail names can be at most {MaxNameLength} characters.");
            }

            var thumbnail = await _context.Thumbnails.FirstOrDefaultAsync(t => t.ThumbnailId == thumbnailId && t.UserId == userId);
            if (thumbnail == null)
            {
                return NotFound();
            }

            thumbnail.Name = name;
            await _context.SaveChangesAsync();

            return Ok();
        }

        // Deletes the thumbnail and its image. Media and playlists using it are
        // kept; they lose the reference and show their default artwork.
        [HttpDelete("{thumbnailId}")]
        public async Task<IActionResult> DeleteThumbnail(int thumbnailId)
        {
            if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId))
            {
                return Unauthorized();
            }

            if (thumbnailId <= 0)
            {
                return BadRequest("Invalid thumbnail id.");
            }

            // Another user's thumbnail is reported as missing, as elsewhere.
            var thumbnail = await _context.Thumbnails.FirstOrDefaultAsync(t => t.ThumbnailId == thumbnailId && t.UserId == userId);
            if (thumbnail == null)
            {
                return NotFound();
            }

            // Cleared explicitly rather than relying on the database's
            // ON DELETE SET NULL, so only the reference changes.
            var media = await _context.MediaFiles.Where(m => m.ThumbnailId == thumbnailId).ToListAsync();
            foreach (var item in media)
            {
                item.ThumbnailId = null;
            }

            var playlists = await _context.Playlists.Where(p => p.ThumbnailId == thumbnailId).ToListAsync();
            foreach (var playlist in playlists)
            {
                playlist.ThumbnailId = null;
            }

            _context.Thumbnails.Remove(thumbnail);

            // Committed together with the deletion, so the image is deleted
            // eventually even if S3 is unavailable right now.
            PendingStorageDeletion? pending = null;
            if (!string.IsNullOrWhiteSpace(thumbnail.S3ObjectKey))
            {
                pending = _storageCleanup.Enqueue(thumbnail.S3ObjectKey, userId, "Thumbnail");
            }

            // One SaveChanges is one transaction: all or nothing.
            await _context.SaveChangesAsync();

            // The thumbnail is deleted at this point; a storage failure is
            // retried in the background and is not an error for the user.
            if (pending != null)
            {
                await _storageCleanup.TryDeleteAsync(new[] { pending });
            }

            return NoContent();
        }
    }
}