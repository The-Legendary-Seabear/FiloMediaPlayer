using System.Net;
using System.Reflection;
using System.Security.Claims;
using Amazon.S3;
using Amazon.S3.Model;
using Filo.Api.Controllers;
using Filo.Api.Data;
using Filo.Api.Infrastructure;
using Filo.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filo.Api.Tests;

/// <summary>
/// S3 stand-in. Never contacts AWS; records deletions and can be told to fail.
/// Only the calls the API makes in these tests are implemented.
/// </summary>
public class FakeS3
{
    public FakeS3()
    {
        Client = DispatchProxy.Create<IAmazonS3, Proxy>();
        ((Proxy)(object)Client).Owner = this;
    }

    public IAmazonS3 Client { get; }

    public List<string> DeletedKeys { get; } = new();

    public List<string> PutKeys { get; } = new();

    // When set, DeleteObjectAsync throws this instead of succeeding.
    public Exception? DeleteFailure { get; set; }

    public class Proxy : DispatchProxy
    {
        public FakeS3 Owner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IAmazonS3.DeleteObjectAsync) when args is [DeleteObjectRequest request, ..]:
                    if (Owner.DeleteFailure != null)
                        return Task.FromException<DeleteObjectResponse>(Owner.DeleteFailure);

                    Owner.DeletedKeys.Add(request.Key);
                    return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });

                case nameof(IAmazonS3.PutObjectAsync) when args is [PutObjectRequest putRequest, ..]:
                    Owner.PutKeys.Add(putRequest.Key);
                    return Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

                case nameof(IAmazonS3.GetPreSignedURL) when args is [GetPreSignedUrlRequest urlRequest, ..]:
                    return $"https://fake-s3.test/{urlRequest.Key}";

                case "Dispose":
                    return null;

                default:
                    throw new NotSupportedException($"FakeS3 does not implement {method?.Name}.");
            }
        }
    }
}

/// <summary>
/// One isolated in-memory database per test, with two users.
/// </summary>
public sealed class TestHost : IDisposable
{
    public const int Alice = 1;
    public const int Bob = 2;

    private readonly SqliteConnection _connection;

    public FakeS3 S3 { get; } = new();

    public IConfiguration Configuration { get; } = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AWS:BucketName"] = "test-bucket",
            ["S3:BucketName"] = "test-bucket"
        })
        .Build();

    public TestHost()
    {
        // The database lives as long as this connection is open.
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        using var context = NewContext();
        context.Database.EnsureCreated();

        context.Users.AddRange(
            new ApplicationUser { Id = Alice, UserName = "alice" },
            new ApplicationUser { Id = Bob, UserName = "bob" });
        context.SaveChanges();
    }

    /// <summary>A fresh context, so assertions read the database, not a cache.</summary>
    public FiloDbContext NewContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<FiloDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptors)
            .Options);

    public StorageCleanupService Cleanup(FiloDbContext context) =>
        new(context, S3.Client, Configuration, NullLogger<StorageCleanupService>.Instance);

    public MediaController MediaController(FiloDbContext context, int userId) =>
        AsUser(new MediaController(S3.Client, Configuration, context, Cleanup(context)), userId);

    public PlaylistsController PlaylistsController(FiloDbContext context, int userId) =>
        AsUser(new PlaylistsController(S3.Client, Configuration, context), userId);

    public ThumbnailsController ThumbnailsController(FiloDbContext context, int userId) =>
        AsUser(new ThumbnailsController(S3.Client, Configuration, context, Cleanup(context)), userId);

    private static T AsUser<T>(T controller, int userId) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) },
                    "Test"))
            }
        };
        return controller;
    }

    // ---- Seed helpers ----

    public Thumbnail AddThumbnail(int userId, string name = "Art")
    {
        using var context = NewContext();
        var thumbnail = new Thumbnail
        {
            UserId = userId,
            Name = name,
            S3ObjectKey = $"users/{userId}/thumbnails/{Guid.NewGuid()}.png"
        };
        context.Thumbnails.Add(thumbnail);
        context.SaveChanges();
        return thumbnail;
    }

    public MediaFile AddMedia(int userId, string title = "Song", int? thumbnailId = null, string? key = null)
    {
        using var context = NewContext();
        var media = new MediaFile
        {
            UserId = userId,
            Title = title,
            OriginalFileName = $"{title}.mp3",
            ContentType = "audio/mpeg",
            ThumbnailId = thumbnailId,
            S3ObjectKey = key ?? $"users/{userId}/media/{Guid.NewGuid()}.mp3",
            UploadedAt = DateTime.UtcNow
        };
        context.MediaFiles.Add(media);
        context.SaveChanges();
        return media;
    }

    public Playlist AddPlaylist(int userId, string name = "Mix", int? thumbnailId = null, params int[] mediaIds)
    {
        using var context = NewContext();
        var playlist = new Playlist { UserId = userId, Name = name, ThumbnailId = thumbnailId };
        context.Playlists.Add(playlist);
        context.SaveChanges();

        for (int i = 0; i < mediaIds.Length; i++)
        {
            context.PlaylistMedia.Add(new PlaylistMedia
            {
                PlaylistId = playlist.PlaylistId,
                MediaFileId = mediaIds[i],
                Position = i
            });
        }
        context.SaveChanges();
        return playlist;
    }

    public ProcessingJob AddJob(
        int userId,
        ProcessingJobStatus status,
        int? mediaFileId = null,
        string jobType = "Conversion",
        string parametersJson = "{}",
        DateTime? lastHeartbeatAt = null)
    {
        using var context = NewContext();
        var job = new ProcessingJob
        {
            OwnerUserId = userId,
            MediaFileId = mediaFileId,
            JobType = jobType,
            Status = status,
            ParametersJson = parametersJson,
            CreatedAt = DateTime.UtcNow,
            LastHeartbeatAt = lastHeartbeatAt
        };
        context.ProcessingJobs.Add(job);
        context.SaveChanges();
        return job;
    }

    public void Dispose() => _connection.Dispose();
}

/// <summary>
/// Makes every SaveChanges fail, as if PostgreSQL were unavailable.
/// </summary>
public class FailingSaveInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default) =>
        throw new DbUpdateException("Simulated database failure.");
}
