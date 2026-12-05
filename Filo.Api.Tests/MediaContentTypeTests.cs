using Filo.Api.DTOs;
using Filo.Api.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Filo.Api.Tests.TestHost;

namespace Filo.Api.Tests;

// The playback page shows artwork only for audio/* media. Uploads from the
// MAUI client carried no part Content-Type, so they were stored with an empty
// type and lost their artwork during playback.
public class MediaContentTypeTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData(null, "Messmer the Impaler.mp3", "audio/mpeg")]
    [InlineData("", "song.MP3", "audio/mpeg")]
    [InlineData("application/octet-stream", "track.flac", "audio/flac")]
    [InlineData("audio/mp3", "track.mp3", "audio/mpeg")]
    [InlineData("", "clip.mov", "video/quicktime")]
    [InlineData("video/mp4", "clip.mp4", "video/mp4")]
    [InlineData("audio/x-custom", "file.xyz", "audio/x-custom")]
    [InlineData("", "file.xyz", "application/octet-stream")]
    [InlineData(null, "no-extension", "application/octet-stream")]
    public void Resolve_PrefersKnownExtension_ThenDeclaredType(string? declared, string fileName, string expected)
    {
        Assert.Equal(expected, MediaContentTypes.Resolve(declared, fileName));
    }

    // Converted and grafted files get these types from the processing
    // pipeline; uploads must agree so both behave the same in the client.
    [Theory]
    [InlineData(".mp3", "audio/mpeg")]
    [InlineData(".flac", "audio/flac")]
    [InlineData(".wav", "audio/wav")]
    [InlineData(".mp4", "video/mp4")]
    [InlineData(".webm", "video/webm")]
    [InlineData(".mkv", "video/x-matroska")]
    public void Resolve_MatchesTheProcessingPipeline(string extension, string pipelineType)
    {
        Assert.Equal(pipelineType, MediaContentTypes.ByExtension[extension]);
    }

    [Fact]
    public async Task Upload_WithoutPartContentType_StoresAudioType_AndPlaybackReportsIt()
    {
        var art = _host.AddThumbnail(Alice);

        // Exactly what the client sent before: no Content-Type on the part.
        var bytes = new byte[] { 1, 2, 3 };
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "Messmer the Impaler.mp3")
        {
            Headers = new HeaderDictionary()
        };
        Assert.True(string.IsNullOrEmpty(file.ContentType));

        using (var context = _host.NewContext())
        {
            var result = await _host.MediaController(context, Alice).UploadMedia(file, "Messmer the Impaler");
            Assert.IsType<OkObjectResult>(result);
        }

        int mediaId;
        using (var context = _host.NewContext())
        {
            var media = await context.MediaFiles.SingleAsync();
            Assert.Equal("audio/mpeg", media.ContentType);

            // Recorded so the worker can verify its download.
            Assert.Equal(bytes.Length, media.FileSizeBytes);
            mediaId = media.MediaFileId;

            media.ThumbnailId = art.ThumbnailId;
            await context.SaveChangesAsync();
        }

        using (var context = _host.NewContext())
        {
            var playback = Assert.IsType<PlaybackMediaResponse>(Assert.IsType<OkObjectResult>(
                await _host.MediaController(context, Alice).GetPlaybackUrl(mediaId)).Value);

            Assert.StartsWith("audio/", playback.ContentType);
            Assert.False(string.IsNullOrEmpty(playback.ThumbnailUrl));
        }
    }
}
