using Amazon.S3;
using Filo.Api.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Filo.Api.Tests.TestHost;

namespace Filo.Api.Tests;

public class ThumbnailTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    private async Task<IActionResult> DeleteAs(int userId, int thumbnailId)
    {
        using var context = _host.NewContext();
        return await _host.ThumbnailsController(context, userId).DeleteThumbnail(thumbnailId);
    }

    private async Task<IActionResult> RenameAs(int userId, int thumbnailId, string name)
    {
        using var context = _host.NewContext();
        return await _host.ThumbnailsController(context, userId)
            .UpdateThumbnail(thumbnailId, new UpdateThumbnailRequest { Name = name });
    }

    // Scenario 4.
    [Fact]
    public async Task DeleteThumbnail_ReferencedByManyRecords_ClearsReferences_KeepsRecords()
    {
        var art = _host.AddThumbnail(Alice);
        var otherArt = _host.AddThumbnail(Alice, "Other");
        var m1 = _host.AddMedia(Alice, "M1", art.ThumbnailId);
        var m2 = _host.AddMedia(Alice, "M2", art.ThumbnailId);
        var m3 = _host.AddMedia(Alice, "M3", otherArt.ThumbnailId);
        var p1 = _host.AddPlaylist(Alice, "P1", art.ThumbnailId, m1.MediaFileId, m2.MediaFileId);
        var p2 = _host.AddPlaylist(Alice, "P2", art.ThumbnailId);

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, art.ThumbnailId));

        using var check = _host.NewContext();
        Assert.False(await check.Thumbnails.AnyAsync(t => t.ThumbnailId == art.ThumbnailId));

        // Every record survives; only the reference is cleared.
        Assert.Equal(3, await check.MediaFiles.CountAsync());
        Assert.Equal(2, await check.Playlists.CountAsync());
        Assert.Equal(2, await check.PlaylistMedia.CountAsync());
        Assert.Null((await check.MediaFiles.SingleAsync(m => m.MediaFileId == m1.MediaFileId)).ThumbnailId);
        Assert.Null((await check.MediaFiles.SingleAsync(m => m.MediaFileId == m2.MediaFileId)).ThumbnailId);
        Assert.Null((await check.Playlists.SingleAsync(p => p.PlaylistId == p1.PlaylistId)).ThumbnailId);
        Assert.Null((await check.Playlists.SingleAsync(p => p.PlaylistId == p2.PlaylistId)).ThumbnailId);

        // Unrelated artwork is untouched.
        Assert.Equal(otherArt.ThumbnailId, (await check.MediaFiles.SingleAsync(m => m.MediaFileId == m3.MediaFileId)).ThumbnailId);

        // Only the thumbnail image is deleted from S3.
        Assert.Equal(new[] { art.S3ObjectKey }, _host.S3.DeletedKeys);
    }

    // Scenario 5: the client shows its default artwork when ThumbnailUrl is null.
    [Fact]
    public async Task DeleteThumbnail_AffectedRecordsReturnNoArtwork()
    {
        var art = _host.AddThumbnail(Alice);
        var media = _host.AddMedia(Alice, "M", art.ThumbnailId);
        var playlist = _host.AddPlaylist(Alice, "P", art.ThumbnailId, media.MediaFileId);

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, art.ThumbnailId));

        using var context = _host.NewContext();
        var mediaController = _host.MediaController(context, Alice);
        var playlistsController = _host.PlaylistsController(context, Alice);

        var single = Assert.IsType<MediaResponse>(Assert.IsType<OkObjectResult>(await mediaController.GetMedia(media.MediaFileId)).Value);
        Assert.Null(single.ThumbnailId);
        Assert.Null(single.ThumbnailUrl);

        var all = Assert.IsAssignableFrom<IEnumerable<MediaResponse>>(Assert.IsType<OkObjectResult>(await mediaController.GetAllMedia()).Value);
        Assert.Null(Assert.Single(all).ThumbnailUrl);

        var playlistResponse = Assert.IsType<PlaylistResponse>(Assert.IsType<OkObjectResult>(await playlistsController.GetPlaylist(playlist.PlaylistId)).Value);
        Assert.Null(playlistResponse.ThumbnailUrl);

        var tracks = Assert.IsAssignableFrom<IEnumerable<MediaResponse>>(Assert.IsType<OkObjectResult>(await playlistsController.GetPlaylistMedia(playlist.PlaylistId)).Value);
        Assert.Null(Assert.Single(tracks).ThumbnailUrl);
    }

    // Scenario 6.
    [Fact]
    public async Task DeleteThumbnail_OwnedByAnotherUser_IsRejected()
    {
        var bobsArt = _host.AddThumbnail(Bob);
        var bobsMedia = _host.AddMedia(Bob, "M", bobsArt.ThumbnailId);

        Assert.IsType<NotFoundResult>(await DeleteAs(Alice, bobsArt.ThumbnailId));

        using var check = _host.NewContext();
        Assert.True(await check.Thumbnails.AnyAsync(t => t.ThumbnailId == bobsArt.ThumbnailId));
        Assert.Equal(bobsArt.ThumbnailId, (await check.MediaFiles.SingleAsync(m => m.MediaFileId == bobsMedia.MediaFileId)).ThumbnailId);
        Assert.Empty(_host.S3.DeletedKeys);
    }

    // Scenario 8 (S3 failure).
    [Fact]
    public async Task DeleteThumbnail_S3Failure_StillDeletesRecord_AndQueuesRetry()
    {
        var art = _host.AddThumbnail(Alice);
        _host.S3.DeleteFailure = new AmazonS3Exception("Access Denied");

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, art.ThumbnailId));

        using var check = _host.NewContext();
        Assert.False(await check.Thumbnails.AnyAsync());
        Assert.Equal(art.S3ObjectKey, (await check.PendingStorageDeletions.SingleAsync()).S3ObjectKey);
    }

    // Scenario 8 (database failure).
    [Fact]
    public async Task DeleteThumbnail_DatabaseFailure_KeepsReferences_AndNeverTouchesS3()
    {
        var art = _host.AddThumbnail(Alice);
        var media = _host.AddMedia(Alice, "M", art.ThumbnailId);

        using (var context = _host.NewContext(new FailingSaveInterceptor()))
        {
            var controller = _host.ThumbnailsController(context, Alice);
            await Assert.ThrowsAsync<DbUpdateException>(() => controller.DeleteThumbnail(art.ThumbnailId));
        }

        using var check = _host.NewContext();
        Assert.True(await check.Thumbnails.AnyAsync());
        Assert.Equal(art.ThumbnailId, (await check.MediaFiles.SingleAsync()).ThumbnailId);
        Assert.Empty(await check.PendingStorageDeletions.ToListAsync());
        Assert.Empty(_host.S3.DeletedKeys);
    }

    // Scenario 10.
    [Fact]
    public async Task RenameThumbnail_PersistsName_AndKeepsImageAndAssociations()
    {
        var art = _host.AddThumbnail(Alice, "Old name");
        var media = _host.AddMedia(Alice, "M", art.ThumbnailId);
        var playlist = _host.AddPlaylist(Alice, "P", art.ThumbnailId);

        Assert.IsType<OkResult>(await RenameAs(Alice, art.ThumbnailId, "  New name  "));

        using var check = _host.NewContext();
        var now = await check.Thumbnails.SingleAsync();
        Assert.Equal("New name", now.Name);
        Assert.Equal(art.S3ObjectKey, now.S3ObjectKey);
        Assert.Equal(art.ThumbnailId, (await check.MediaFiles.SingleAsync(m => m.MediaFileId == media.MediaFileId)).ThumbnailId);
        Assert.Equal(art.ThumbnailId, (await check.Playlists.SingleAsync(p => p.PlaylistId == playlist.PlaylistId)).ThumbnailId);
        Assert.Empty(_host.S3.DeletedKeys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RenameThumbnail_BlankName_IsBadRequest(string name)
    {
        var art = _host.AddThumbnail(Alice, "Keep");

        Assert.IsType<BadRequestObjectResult>(await RenameAs(Alice, art.ThumbnailId, name));

        using var check = _host.NewContext();
        Assert.Equal("Keep", (await check.Thumbnails.SingleAsync()).Name);
    }

    [Fact]
    public async Task RenameThumbnail_TooLong_IsBadRequest()
    {
        var art = _host.AddThumbnail(Alice);
        Assert.IsType<BadRequestObjectResult>(await RenameAs(Alice, art.ThumbnailId, new string('x', 256)));
    }

    [Fact]
    public async Task RenameThumbnail_OwnedByAnotherUser_IsRejected()
    {
        var bobsArt = _host.AddThumbnail(Bob, "Bob's");

        Assert.IsType<NotFoundResult>(await RenameAs(Alice, bobsArt.ThumbnailId, "Mine now"));

        using var check = _host.NewContext();
        Assert.Equal("Bob's", (await check.Thumbnails.SingleAsync()).Name);
    }

    // Scenario 11: the editor's calls (load, save, delete) work on their own,
    // without an All Thumbnails page in front of them.
    [Fact]
    public async Task EditorFlow_Load_Rename_Reload_Delete()
    {
        var art = _host.AddThumbnail(Alice, "Sunset");

        using (var context = _host.NewContext())
        {
            var loaded = Assert.IsType<ThumbnailResponse>(Assert.IsType<OkObjectResult>(
                await _host.ThumbnailsController(context, Alice).GetOneThumbnail(art.ThumbnailId)).Value);
            Assert.Equal("Sunset", loaded.Name);
            Assert.False(string.IsNullOrWhiteSpace(loaded.ImageUrl));
        }

        Assert.IsType<OkResult>(await RenameAs(Alice, art.ThumbnailId, "Dusk"));

        using (var context = _host.NewContext())
        {
            var reloaded = Assert.IsType<ThumbnailResponse>(Assert.IsType<OkObjectResult>(
                await _host.ThumbnailsController(context, Alice).GetOneThumbnail(art.ThumbnailId)).Value);
            Assert.Equal("Dusk", reloaded.Name);
        }

        Assert.IsType<NoContentResult>(await DeleteAs(Alice, art.ThumbnailId));

        using (var context = _host.NewContext())
        {
            Assert.IsType<NotFoundResult>(await _host.ThumbnailsController(context, Alice).GetOneThumbnail(art.ThumbnailId));
        }

        // A second delete (e.g. a retried request) is a harmless 404.
        Assert.IsType<NotFoundResult>(await DeleteAs(Alice, art.ThumbnailId));
    }
}
