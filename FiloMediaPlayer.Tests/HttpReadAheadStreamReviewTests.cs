using System.Net;
using System.Net.Http.Headers;
using FiloMediaPlayer.Playback;

namespace FiloMediaPlayer.Tests;

// Regression tests for defects found while reviewing HttpReadAheadStream
// for production use.
public class HttpReadAheadStreamReviewTests
{
    private static readonly Uri Url = new("https://bucket.example/users/1/media/a.mp4?X-Amz-Signature=SECRET123");

    private static byte[] Content(int length)
    {
        var data = new byte[length];
        new Random(7).NextBytes(data);
        return data;
    }

    private static HttpReadAheadStreamOptions Options(int readAhead = 0, int cache = 4) => new()
    {
        ChunkSize = 1000,
        ReadAheadChunks = readAhead,
        MaxParallelFetches = 2,
        MaxCachedChunks = cache
    };

    // Defect: a Seek made while a read was waiting for the network was
    // overwritten when that read finished, so the player read the wrong bytes.
    [Fact]
    public async Task SeekDuringPendingRead_IsNotOverwrittenByTheRead()
    {
        var gate = new TaskCompletionSource();
        var handler = new RangeServingHandler(Content(10_000))
        {
            BeforeRespond = (from, ct) => from == 5000 ? gate.Task.WaitAsync(ct) : Task.CompletedTask
        };
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Options());

        stream.Position = 5000;
        var pending = stream.ReadAsync(new byte[100]).AsTask();

        stream.Seek(200, SeekOrigin.Begin);
        gate.SetResult();
        await pending;

        Assert.Equal(200, stream.Position);
    }

    // Defect: after a permanent failure (e.g. 403), every read re-requested
    // the failed chunk and all read-ahead chunks.
    [Fact]
    public async Task PermanentFailure_StopsFurtherRequests()
    {
        var handler = new RangeServingHandler(Content(20_000));
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Options(readAhead: 3, cache: 6));
        await Task.Delay(200); // let the initial read-ahead finish

        handler.AlwaysStatus = HttpStatusCode.Forbidden;

        // The first failing read may race a couple of read-ahead requests...
        stream.Position = 8000;
        await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[10]).AsTask());
        await Task.Delay(200);
        int afterFirstFailure = handler.Count;

        // ...but after that, nothing more is requested.
        for (int i = 1; i < 5; i++)
        {
            stream.Position = 8000 + i * 2000;
            await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[10]).AsTask());
        }

        await Task.Delay(200);
        Assert.Equal(afterFirstFailure, handler.Count);
    }

    // Defect: an interrupted download restarted the chunk from its first
    // byte instead of resuming after the bytes already received.
    [Fact]
    public async Task InterruptedChunk_ResumesFromTheReceivedOffset()
    {
        var content = Content(5_000);
        var handler = new RangeServingHandler(content);
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Options());

        handler.TruncateRequest[handler.Count + 1] = 300;
        stream.Position = 1000;
        var buffer = new byte[1000];
        int read = await stream.ReadAsync(buffer);

        Assert.Equal(content.AsSpan(1000, read).ToArray(), buffer[..read]);
        Assert.Contains(handler.Requests, r => r.From == 1300 && r.To == 1999);
    }

    // Defect: only Content-Range "from" was checked, so a response for a
    // different object size (object replaced) was accepted as valid data.
    [Fact]
    public async Task ResponseForDifferentObjectSize_IsRejected()
    {
        var handler = new RangeServingHandler(Content(5_000));
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Options());

        handler.ContentRangeOverride = (from, to, length) => new ContentRangeHeaderValue(from, to, length + 1);
        stream.Position = 2000;

        await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[10]).AsTask());
    }

    // Defect: a socket error during open escaped unwrapped, and its message
    // can name the S3 host.
    [Fact]
    public async Task OpenNetworkError_DoesNotLeakHost()
    {
        var handler = new RangeServingHandler(Content(5_000))
        {
            ThrowFor = _ => new HttpRequestException("No such host is known. (bucket.example:443)")
        };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAnyAsync<IOException>(() => HttpReadAheadStream.OpenAsync(client, Url, Options()));
        Assert.DoesNotContain("bucket.example", ex.ToString());
        Assert.DoesNotContain("SECRET123", ex.ToString());
    }

    // Defect: a brief outage (a few seconds of 503s / dropped connections)
    // exhausted the retries and failed playback permanently.
    [Fact]
    public async Task BriefOutage_IsRiddenOut()
    {
        var content = Content(5_000);
        var handler = new RangeServingHandler(content);
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Options());

        var outageEnds = DateTime.UtcNow.AddSeconds(3);
        handler.StatusFor = _ => DateTime.UtcNow < outageEnds ? HttpStatusCode.ServiceUnavailable : null;

        stream.Position = 3000;
        var buffer = new byte[500];
        int read = await stream.ReadAsync(buffer);

        Assert.Equal(content.AsSpan(3000, read).ToArray(), buffer[..read]);
    }
}
