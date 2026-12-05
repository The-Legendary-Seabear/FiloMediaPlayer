using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Filo.Api.Tests.TestHost;

namespace Filo.Api.Tests;

public class PlaylistDeletionTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    // Scenarios 1 and 3.
    [Fact]
    public async Task DeletePlaylist_WithMultipleMedia_KeepsMediaAndThumbnails()
    {
        var art = _host.AddThumbnail(Alice);
        var songArt = _host.AddThumbnail(Alice, "Song art");
        var a = _host.AddMedia(Alice, "A", songArt.ThumbnailId);
        var b = _host.AddMedia(Alice, "B");
        var c = _host.AddMedia(Alice, "C");
        var doomed = _host.AddPlaylist(Alice, "Doomed", art.ThumbnailId, a.MediaFileId, b.MediaFileId, c.MediaFileId);
        var other = _host.AddPlaylist(Alice, "Other", art.ThumbnailId, a.MediaFileId);

        using (var context = _host.NewContext())
        {
            var result = await _host.PlaylistsController(context, Alice).DeletePlaylist(doomed.PlaylistId);
            Assert.IsType<NoContentResult>(result);
        }

        using var check = _host.NewContext();
        Assert.False(await check.Playlists.AnyAsync(p => p.PlaylistId == doomed.PlaylistId));
        Assert.False(await check.PlaylistMedia.AnyAsync(pm => pm.PlaylistId == doomed.PlaylistId));

        // Media, their artwork and the playlist artwork are untouched.
        Assert.Equal(3, await check.MediaFiles.CountAsync());
        Assert.Equal(songArt.ThumbnailId, (await check.MediaFiles.SingleAsync(m => m.MediaFileId == a.MediaFileId)).ThumbnailId);
        Assert.Equal(2, await check.Thumbnails.CountAsync());

        // The other playlist keeps its entry and artwork.
        var otherNow = await check.Playlists.Include(p => p.PlaylistMedia).SingleAsync(p => p.PlaylistId == other.PlaylistId);
        Assert.Equal(art.ThumbnailId, otherNow.ThumbnailId);
        Assert.Single(otherNow.PlaylistMedia);

        // Nothing is removed from storage.
        Assert.Empty(_host.S3.DeletedKeys);
        Assert.Empty(await check.PendingStorageDeletions.ToListAsync());
    }

    // Scenario 6.
    [Fact]
    public async Task DeletePlaylist_OwnedByAnotherUser_IsRejected_AndNothingChanges()
    {
        var media = _host.AddMedia(Bob);
        var bobs = _host.AddPlaylist(Bob, "Bob's", null, media.MediaFileId);

        using (var context = _host.NewContext())
        {
            var result = await _host.PlaylistsController(context, Alice).DeletePlaylist(bobs.PlaylistId);
            Assert.IsType<NotFoundResult>(result);
        }

        using var check = _host.NewContext();
        Assert.True(await check.Playlists.AnyAsync(p => p.PlaylistId == bobs.PlaylistId));
        Assert.Equal(1, await check.PlaylistMedia.CountAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task DeletePlaylist_InvalidId_IsBadRequest(int id)
    {
        using var context = _host.NewContext();
        var result = await _host.PlaylistsController(context, Alice).DeletePlaylist(id);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task DeletePlaylist_Missing_IsNotFound()
    {
        using var context = _host.NewContext();
        var result = await _host.PlaylistsController(context, Alice).DeletePlaylist(9999);
        Assert.IsType<NotFoundResult>(result);
    }
}
