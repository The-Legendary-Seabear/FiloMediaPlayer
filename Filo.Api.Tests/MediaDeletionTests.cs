using Amazon.S3;
using Filo.Api.Models;
using Filo.Api.Models.Bookmarks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Filo.Api.Tests.TestHost;

namespace Filo.Api.Tests;

public class MediaDeletionTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    private async Task<IActionResult> DeleteAs(int userId, int mediaFileId)
    {
        using var context = _host.NewContext();
        return await _host.MediaController(context, userId).DeleteMedia(mediaFileId);
    }

    // Scenarios 2 and 3.
    [Fact]
    public async Task DeleteMedia_InMultiplePlaylists_KeepsPlaylistsAndSharedThumbnail()
    {
        var art = _host.AddThumbnail(Alice);
        var doomed = _host.AddMedia(Alice, "Doomed", art.ThumbnailId);
        var keeper = _host.AddMedia(Alice, "Keeper", art.ThumbnailId);
        var p1 = _host.AddPlaylist(Alice, "P1", art.ThumbnailId, doomed.MediaFileId, keeper.MediaFileId);
        var p2 = _host.AddPlaylist(Alice, "P2", null, doomed.MediaFileId);

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, doomed.MediaFileId));

        using var check = _host.NewContext();
        Assert.False(await check.MediaFiles.AnyAsync(m => m.MediaFileId == doomed.MediaFileId));
        Assert.False(await check.PlaylistMedia.AnyAsync(pm => pm.MediaFileId == doomed.MediaFileId));

        // Both playlists survive; P1 keeps its other track and its artwork.
        Assert.True(await check.Playlists.AnyAsync(p => p.PlaylistId == p2.PlaylistId));
        var p1Now = await check.Playlists.Include(p => p.PlaylistMedia).SingleAsync(p => p.PlaylistId == p1.PlaylistId);
        Assert.Equal(art.ThumbnailId, p1Now.ThumbnailId);
        Assert.Equal(keeper.MediaFileId, Assert.Single(p1Now.PlaylistMedia).MediaFileId);

        // The shared thumbnail and its image are kept.
        Assert.True(await check.Thumbnails.AnyAsync(t => t.ThumbnailId == art.ThumbnailId));
        Assert.Equal(art.ThumbnailId, (await check.MediaFiles.SingleAsync(m => m.MediaFileId == keeper.MediaFileId)).ThumbnailId);

        // Only the media's own object is deleted from S3.
        Assert.Equal(new[] { doomed.S3ObjectKey }, _host.S3.DeletedKeys);
        Assert.Empty(await check.PendingStorageDeletions.ToListAsync());
    }

    [Fact]
    public async Task DeleteMedia_RemovesBookmarks_AndKeepsJobHistoryAndConvertedCopies()
    {
        var source = _host.AddMedia(Alice, "Source");
        var converted = _host.AddMedia(Alice, "Converted", key: $"processed/{Alice}/7/output.flac");

        int jobId;
        using (var context = _host.NewContext())
        {
            var job = new ProcessingJob
            {
                OwnerUserId = Alice,
                MediaFileId = source.MediaFileId,
                OutputMediaFileId = converted.MediaFileId,
                JobType = "Conversion",
                Status = ProcessingJobStatus.Completed
            };
            context.ProcessingJobs.Add(job);
            context.MediaBookmarks.Add(new MediaBookmark { MediaFileId = source.MediaFileId, OwnerUserId = Alice, Title = "Intro" });
            context.SaveChanges();
            jobId = job.ProcessingJobId;
        }

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, source.MediaFileId));

        using var check = _host.NewContext();
        Assert.Empty(await check.MediaBookmarks.ToListAsync());

        var jobNow = await check.ProcessingJobs.SingleAsync(j => j.ProcessingJobId == jobId);
        Assert.Null(jobNow.MediaFileId);
        Assert.Equal(converted.MediaFileId, jobNow.OutputMediaFileId);

        // The converted copy is an independent media file and is kept.
        Assert.True(await check.MediaFiles.AnyAsync(m => m.MediaFileId == converted.MediaFileId));
        Assert.DoesNotContain(converted.S3ObjectKey, _host.S3.DeletedKeys);
    }

    [Fact]
    public async Task DeleteMedia_ConvertedCopy_DeletesProcessedObject_AndDetachesJob()
    {
        var source = _host.AddMedia(Alice, "Source");
        var converted = _host.AddMedia(Alice, "Converted", key: $"processed/{Alice}/7/output.flac");

        using (var context = _host.NewContext())
        {
            context.ProcessingJobs.Add(new ProcessingJob
            {
                OwnerUserId = Alice,
                MediaFileId = source.MediaFileId,
                OutputMediaFileId = converted.MediaFileId,
                JobType = "Conversion",
                Status = ProcessingJobStatus.Completed
            });
            context.SaveChanges();
        }

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, converted.MediaFileId));

        using var check = _host.NewContext();
        Assert.Null((await check.ProcessingJobs.SingleAsync()).OutputMediaFileId);
        Assert.True(await check.MediaFiles.AnyAsync(m => m.MediaFileId == source.MediaFileId));
        Assert.Equal(new[] { converted.S3ObjectKey }, _host.S3.DeletedKeys);
    }

    // Scenario 6.
    [Fact]
    public async Task DeleteMedia_OwnedByAnotherUser_IsRejected_AndStorageIsUntouched()
    {
        var bobs = _host.AddMedia(Bob);

        Assert.IsType<NotFoundResult>(await DeleteAs(Alice, bobs.MediaFileId));

        using var check = _host.NewContext();
        Assert.True(await check.MediaFiles.AnyAsync(m => m.MediaFileId == bobs.MediaFileId));
        Assert.Empty(_host.S3.DeletedKeys);
    }

    [Fact]
    public async Task DeleteMedia_InvalidId_IsBadRequest()
    {
        Assert.IsType<BadRequestObjectResult>(await DeleteAs(Alice, 0));
    }

    // Scenario 8 (S3 failure).
    [Fact]
    public async Task DeleteMedia_S3Failure_StillDeletesRecord_AndQueuesRetry()
    {
        var media = _host.AddMedia(Alice);
        _host.S3.DeleteFailure = new AmazonS3Exception("S3 is down");

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, media.MediaFileId));

        using (var check = _host.NewContext())
        {
            Assert.False(await check.MediaFiles.AnyAsync());

            var pending = await check.PendingStorageDeletions.SingleAsync();
            Assert.Equal(media.S3ObjectKey, pending.S3ObjectKey);
            Assert.Equal(1, pending.AttemptCount);
            Assert.Contains("S3 is down", pending.LastError);
        }

        // S3 recovers; the background retry finishes the job.
        _host.S3.DeleteFailure = null;

        using (var context = _host.NewContext())
        {
            int attempted = await _host.Cleanup(context).ProcessDueAsync(100, TimeSpan.Zero);
            Assert.Equal(1, attempted);
        }

        using var final = _host.NewContext();
        Assert.Empty(await final.PendingStorageDeletions.ToListAsync());
        Assert.Equal(new[] { media.S3ObjectKey }, _host.S3.DeletedKeys);
    }

    // Scenario 8 (database failure).
    [Fact]
    public async Task DeleteMedia_DatabaseFailure_ChangesNothing_AndNeverTouchesS3()
    {
        var media = _host.AddMedia(Alice);
        var playlist = _host.AddPlaylist(Alice, "P", null, media.MediaFileId);
        var queued = _host.AddJob(Alice, ProcessingJobStatus.Queued, media.MediaFileId);

        using (var context = _host.NewContext(new FailingSaveInterceptor()))
        {
            var controller = _host.MediaController(context, Alice);
            await Assert.ThrowsAsync<DbUpdateException>(() => controller.DeleteMedia(media.MediaFileId));
        }

        using var check = _host.NewContext();
        Assert.True(await check.MediaFiles.AnyAsync(m => m.MediaFileId == media.MediaFileId));
        Assert.True(await check.PlaylistMedia.AnyAsync(pm => pm.PlaylistId == playlist.PlaylistId));
        Assert.Empty(await check.PendingStorageDeletions.ToListAsync());
        Assert.Empty(_host.S3.DeletedKeys);

        // The job cancellation was rolled back with everything else.
        Assert.Equal(ProcessingJobStatus.Queued, (await check.ProcessingJobs.SingleAsync(j => j.ProcessingJobId == queued.ProcessingJobId)).Status);
    }

    [Fact]
    public async Task DeleteMedia_WhileAWorkerIsProcessingIt_IsConflict()
    {
        var media = _host.AddMedia(Alice);
        _host.AddJob(Alice, ProcessingJobStatus.Processing, media.MediaFileId, lastHeartbeatAt: DateTime.UtcNow);

        Assert.IsType<ConflictObjectResult>(await DeleteAs(Alice, media.MediaFileId));

        using var check = _host.NewContext();
        Assert.True(await check.MediaFiles.AnyAsync());
        Assert.Empty(_host.S3.DeletedKeys);
    }

    [Fact]
    public async Task DeleteMedia_UsedByActiveGraftingJob_IsConflict()
    {
        var a = _host.AddMedia(Alice, "A");
        var b = _host.AddMedia(Alice, "B");
        _host.AddJob(Alice, ProcessingJobStatus.Processing, jobType: "MediaGrafting",
            parametersJson: $"{{\"Title\":\"G\",\"MediaType\":\"audio\",\"MediaFileIds\":[{a.MediaFileId},{b.MediaFileId}]}}",
            lastHeartbeatAt: DateTime.UtcNow);

        Assert.IsType<ConflictObjectResult>(await DeleteAs(Alice, b.MediaFileId));
    }

    [Fact]
    public async Task DeleteMedia_CancelsQueuedJobsThatNeedIt()
    {
        var a = _host.AddMedia(Alice, "A");
        var b = _host.AddMedia(Alice, "B");
        var conversion = _host.AddJob(Alice, ProcessingJobStatus.Queued, a.MediaFileId);
        var grafting = _host.AddJob(Alice, ProcessingJobStatus.Queued, jobType: "MediaGrafting",
            parametersJson: $"{{\"MediaFileIds\":[{a.MediaFileId},{b.MediaFileId}]}}");
        var unrelated = _host.AddJob(Alice, ProcessingJobStatus.Queued, b.MediaFileId);

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, a.MediaFileId));

        using var check = _host.NewContext();
        var jobs = await check.ProcessingJobs.ToDictionaryAsync(j => j.ProcessingJobId);
        Assert.Equal(ProcessingJobStatus.Canceled, jobs[conversion.ProcessingJobId].Status);
        Assert.Equal(ProcessingJobStatus.Canceled, jobs[grafting.ProcessingJobId].Status);
        Assert.Equal(ProcessingJobStatus.Queued, jobs[unrelated.ProcessingJobId].Status);
    }

    [Fact]
    public async Task DeleteMedia_JobWithStaleHeartbeat_DoesNotBlockDeletion()
    {
        var media = _host.AddMedia(Alice);
        _host.AddJob(Alice, ProcessingJobStatus.Processing, media.MediaFileId,
            lastHeartbeatAt: DateTime.UtcNow - TimeSpan.FromHours(1));

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, media.MediaFileId));
    }

    [Fact]
    public async Task DeleteMedia_ThenPlaybackLookup_IsNotFound()
    {
        // A player that asks for the deleted media (e.g. auto-advance to the
        // next queued track) gets a clean 404 instead of a stale URL.
        var media = _host.AddMedia(Alice);
        Assert.IsType<NoContentResult>(await DeleteAs(Alice, media.MediaFileId));

        using var context = _host.NewContext();
        var result = await _host.MediaController(context, Alice).GetPlaybackUrl(media.MediaFileId);
        Assert.IsType<NotFoundResult>(result);
    }
}
