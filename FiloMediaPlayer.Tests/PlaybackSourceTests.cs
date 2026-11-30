using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using FiloMediaPlayer.Diagnostics;
using FiloMediaPlayer.Playback;

namespace FiloMediaPlayer.Tests;

// Serves a byte array like S3 does for a presigned GET URL: honours Range
// with 206 + Content-Range, rejects HEAD with 403, and can inject failures.
internal sealed class RangeServingHandler : HttpMessageHandler
{
    private readonly byte[] _content;

    public RangeServingHandler(byte[] content) => _content = content;

    public ConcurrentQueue<(HttpMethod Method, long? From, long? To, bool HasAuthorization)> Requests { get; } = new();

    // Status code to return for the Nth range request (1-based), if any.
    public ConcurrentDictionary<int, HttpStatusCode> FailRequest { get; } = new();

    public HttpStatusCode? AlwaysStatus { get; set; }
    public bool IgnoreRange { get; set; }
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    public int? TruncateBodyTo { get; set; }

    // Truncate the body of the Nth request (1-based) to this many bytes,
    // like a connection dropping mid-download.
    public ConcurrentDictionary<int, int> TruncateRequest { get; } = new();

    // Awaited before responding to a range starting at the given offset.
    public Func<long, CancellationToken, Task>? BeforeRespond { get; set; }

    // Per-request status (e.g. 403 for an expired URL); null = serve normally.
    public Func<HttpRequestMessage, HttpStatusCode?>? StatusFor { get; set; }

    // Rewrites the Content-Range header the server reports.
    public Func<long, long, long, ContentRangeHeaderValue>? ContentRangeOverride { get; set; }

    public ConcurrentQueue<Uri> RequestedUris { get; } = new();

    // Throw instead of responding (e.g. a socket error naming the host).
    public Func<int, Exception?>? ThrowFor { get; set; }

    public int Count => Volatile.Read(ref _count);

    private int _count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var range = request.Headers.Range?.Ranges.FirstOrDefault();
        Requests.Enqueue((request.Method, range?.From, range?.To, request.Headers.Authorization != null));
        RequestedUris.Enqueue(request.RequestUri!);
        int n = Interlocked.Increment(ref _count);

        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, cancellationToken);

        if (BeforeRespond != null)
            await BeforeRespond(range?.From ?? 0, cancellationToken);

        if (ThrowFor?.Invoke(n) is { } toThrow)
            throw toThrow;

        // A presigned GET URL's signature does not cover HEAD.
        if (request.Method == HttpMethod.Head)
            return new HttpResponseMessage(HttpStatusCode.Forbidden);

        if (AlwaysStatus is { } always)
            return new HttpResponseMessage(always) { Content = new StringContent("<Error><Code>AccessDenied</Code></Error>") };

        if (StatusFor?.Invoke(request) is { } status)
            return new HttpResponseMessage(status) { Content = new StringContent("<Error><Code>AccessDenied</Code><Message>Request has expired</Message></Error>") };

        if (FailRequest.TryGetValue(n, out var failure))
            return new HttpResponseMessage(failure);

        if (TruncateRequest.TryGetValue(n, out int cut) && range != null)
        {
            long cutFrom = range.From ?? 0;
            long cutTo = Math.Min(range.To ?? _content.Length - 1, _content.Length - 1);
            var partial = _content.AsSpan((int)cutFrom, Math.Min(cut, (int)(cutTo - cutFrom + 1))).ToArray();
            var dropped = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(partial) };
            dropped.Content.Headers.ContentRange = new ContentRangeHeaderValue(cutFrom, cutTo, _content.Length);
            return dropped;
        }

        if (range == null || IgnoreRange)
        {
            var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_content) };
            full.Content.Headers.ContentLength = _content.Length;
            return full;
        }

        long from = range.From ?? 0;
        long to = Math.Min(range.To ?? _content.Length - 1, _content.Length - 1);
        var slice = _content.AsSpan((int)from, (int)(to - from + 1)).ToArray();

        if (TruncateBodyTo is int truncate && truncate < slice.Length)
            slice = slice[..truncate];

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
        response.Content.Headers.ContentRange = ContentRangeOverride?.Invoke(from, to, _content.Length)
            ?? new ContentRangeHeaderValue(from, to, _content.Length);
        return response;
    }
}

public class HttpReadAheadStreamTests
{
    private static readonly Uri Url = new("https://bucket.example/users/1/media/a.mp4?X-Amz-Signature=SECRET123");

    private static byte[] Content(int length)
    {
        var data = new byte[length];
        new Random(42).NextBytes(data);
        return data;
    }

    private static HttpReadAheadStreamOptions SmallChunks(int readAhead = 3, int cache = 8) => new()
    {
        ChunkSize = 1000,
        ReadAheadChunks = readAhead,
        MaxParallelFetches = 2,
        MaxCachedChunks = cache,
        IdleTimeout = TimeSpan.FromSeconds(5),
        RetryBaseDelay = TimeSpan.FromMilliseconds(20)
    };

    private static async Task<byte[]> ReadAllAsync(Stream stream, int bufferSize = 333)
    {
        using var output = new MemoryStream();
        var buffer = new byte[bufferSize];
        int read;

        while ((read = await stream.ReadAsync(buffer)) > 0)
            output.Write(buffer, 0, read);

        return output.ToArray();
    }

    [Fact]
    public async Task Open_UsesRangedGetNotHead_AndLearnsLength()
    {
        var handler = new RangeServingHandler(Content(10_500));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());

        Assert.Equal(10_500, stream.Length);
        Assert.True(stream.CanSeek);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Head);

        var first = handler.Requests.First();
        Assert.Equal(HttpMethod.Get, first.Method);
        Assert.Equal(0, first.From);
        Assert.Equal(999, first.To);
    }

    [Fact]
    public async Task SequentialRead_ReturnsExactBytes()
    {
        var content = Content(10_500);
        using var client = new HttpClient(new RangeServingHandler(content));

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());

        Assert.Equal(content, await ReadAllAsync(stream));
    }

    [Fact]
    public async Task SyncRead_ReturnsExactBytes()
    {
        var content = Content(4_321);
        using var client = new HttpClient(new RangeServingHandler(content));

        using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());
        using var output = new MemoryStream();
        stream.CopyTo(output, 256);

        Assert.Equal(content, output.ToArray());
    }

    [Fact]
    public async Task Read_PrefetchesFollowingChunks()
    {
        var handler = new RangeServingHandler(Content(10_000));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks(readAhead: 3));

        // Opening fetched chunk 0 and scheduled chunks 1-3 without any read.
        await WaitUntil(() => handler.Requests.Count(r => r.From is 1000 or 2000 or 3000) == 3);
        Assert.DoesNotContain(handler.Requests, r => r.From == 4000);
    }

    [Fact]
    public async Task Seek_ThenRead_ReturnsBytesAtNewPosition()
    {
        var content = Content(10_500);
        using var client = new HttpClient(new RangeServingHandler(content));

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());

        stream.Seek(7_250, SeekOrigin.Begin);
        var buffer = new byte[500];
        int read = await stream.ReadAsync(buffer);

        Assert.Equal(500, read);
        Assert.Equal(content.AsSpan(7_250, 500).ToArray(), buffer);
        Assert.Equal(7_750, stream.Position);

        // Backward seek (e.g. the normalization flush) also works.
        stream.Position = 7_000;
        read = await stream.ReadAsync(buffer);
        Assert.Equal(content.AsSpan(7_000, read).ToArray(), buffer[..read]);
    }

    [Fact]
    public async Task ReadAtOrPastEnd_ReturnsZero()
    {
        using var client = new HttpClient(new RangeServingHandler(Content(1_500)));
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());

        stream.Seek(0, SeekOrigin.End);
        Assert.Equal(0, await stream.ReadAsync(new byte[10]));

        stream.Position = 99_999;
        Assert.Equal(0, await stream.ReadAsync(new byte[10]));
    }

    [Fact]
    public async Task TransientServerError_IsRetried()
    {
        var content = Content(5_000);
        var handler = new RangeServingHandler(content) { Delay = TimeSpan.FromMilliseconds(5) };
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks(readAhead: 0, cache: 4));

        // Request #2 is the first fetch after opening (chunk 1).
        handler.FailRequest[2] = HttpStatusCode.ServiceUnavailable;

        Assert.Equal(content, await ReadAllAsync(stream));
        Assert.True(stream.GetStats().Retries >= 1);
    }

    [Fact]
    public async Task ExpiredUrl_FailsWithoutRetryAndWithoutLeakingUrl()
    {
        var handler = new RangeServingHandler(Content(5_000));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks(readAhead: 0, cache: 4));
        handler.AlwaysStatus = HttpStatusCode.Forbidden;

        stream.Position = 3_000;
        var ex = await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[100]).AsTask());

        Assert.Contains("403", ex.Message);
        Assert.DoesNotContain("SECRET123", ex.Message);
        Assert.DoesNotContain("bucket.example", ex.Message);
        Assert.Equal(0, stream.GetStats().Retries);
    }

    [Fact]
    public async Task ServerIgnoringRanges_IsRejectedAtOpen()
    {
        var handler = new RangeServingHandler(Content(5_000)) { IgnoreRange = true };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => HttpReadAheadStream.OpenAsync(client, Url, SmallChunks()));
        Assert.Equal(RemoteMediaFailure.RangeNotSupported, ex.Kind);
    }

    [Fact]
    public async Task TruncatedChunk_IsRetriedThenFails()
    {
        var handler = new RangeServingHandler(Content(5_000));
        using var client = new HttpClient(handler);

        var options = new HttpReadAheadStreamOptions
        {
            ChunkSize = 1000,
            ReadAheadChunks = 0,
            MaxCachedChunks = 4,
            RetryBaseDelay = TimeSpan.FromMilliseconds(10),
            DemandRetryBudget = TimeSpan.FromMilliseconds(300)
        };
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, options);
        handler.TruncateBodyTo = 10;

        stream.Position = 2_000;
        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[100]).AsTask());
        Assert.True(ex.IsTransient);
        Assert.True(stream.GetStats().Retries >= 1);
    }

    [Fact]
    public async Task Cache_StaysWithinBound()
    {
        var content = Content(50_000);
        using var client = new HttpClient(new RangeServingHandler(content));

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks(readAhead: 3, cache: 6));

        Assert.Equal(content, await ReadAllAsync(stream, 1000));
        Assert.True(stream.GetStats().CachedChunks <= 6, $"cached {stream.GetStats().CachedChunks}");
    }

    [Fact]
    public async Task NeverSendsAuthorizationHeader()
    {
        var handler = new RangeServingHandler(Content(3_000));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());
        await ReadAllAsync(stream);

        Assert.All(handler.Requests, r => Assert.False(r.HasAuthorization));
    }

    [Fact]
    public async Task ReadAfterDispose_Throws()
    {
        using var client = new HttpClient(new RangeServingHandler(Content(3_000)));
        var stream = await HttpReadAheadStream.OpenAsync(client, Url, SmallChunks());
        await stream.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[10]).AsTask());
    }

    [Fact]
    public async Task InvalidOptions_AreRejected()
    {
        using var client = new HttpClient(new RangeServingHandler(Content(10)));

        await Assert.ThrowsAsync<ArgumentException>(() => HttpReadAheadStream.OpenAsync(client, Url,
            new HttpReadAheadStreamOptions { ChunkSize = 10, ReadAheadChunks = 5, MaxCachedChunks = 3 }));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);

        Assert.True(condition());
    }
}

public class DiagnosticMediaCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FiloDiagTests_" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = new();
    private static readonly Uri Url = new("https://bucket.example/users/1/media/clip.mov?X-Amz-Signature=SECRET123");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private DiagnosticMediaCache Create(HttpMessageHandler handler, long maxBytes = DiagnosticMediaCache.DefaultMaxBytes, long? free = null) =>
        new(new HttpClient(handler), _root, _log.Add, maxBytes, _ => free);

    [Fact]
    public async Task Download_WritesExactBytes_KeepsExtension_LogsNoUrl()
    {
        var content = new byte[123_456];
        new Random(1).NextBytes(content);

        var result = await Create(new RangeServingHandler(content)).DownloadAsync(Url, "video/quicktime", CancellationToken.None);

        Assert.Equal(content, await File.ReadAllBytesAsync(result.Path));
        Assert.Equal(".mov", Path.GetExtension(result.Path));
        Assert.Equal(content.Length, result.Bytes);
        Assert.DoesNotContain(_log, line => line.Contains("SECRET123") || line.Contains("bucket.example"));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Fact]
    public async Task TruncatedDownload_DeletesPartialFile()
    {
        var cache = Create(new TruncatingHandler(10_000, 4_000));

        await Assert.ThrowsAsync<IOException>(() => cache.DownloadAsync(Url, "video/mp4", CancellationToken.None));
        Assert.Empty(Directory.Exists(_root) ? Directory.GetFiles(_root) : Array.Empty<string>());
    }

    [Fact]
    public async Task OverSizeLimit_IsRefusedAndNothingIsLeft()
    {
        var cache = Create(new RangeServingHandler(new byte[5_000]), maxBytes: 1_000);

        await Assert.ThrowsAsync<IOException>(() => cache.DownloadAsync(Url, "video/mp4", CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task LowDiskSpace_IsRefused()
    {
        var cache = Create(new RangeServingHandler(new byte[5_000]), free: 1_000);

        var ex = await Assert.ThrowsAsync<IOException>(() => cache.DownloadAsync(Url, "video/mp4", CancellationToken.None));
        Assert.Contains("disk space", ex.Message);
    }

    [Fact]
    public async Task HttpError_ReportsStatusOnly()
    {
        var cache = Create(new RangeServingHandler(new byte[10]) { AlwaysStatus = HttpStatusCode.Forbidden });

        var ex = await Assert.ThrowsAsync<IOException>(() => cache.DownloadAsync(Url, "video/mp4", CancellationToken.None));
        Assert.Contains("403", ex.Message);
        Assert.DoesNotContain("SECRET123", ex.Message);
    }

    [Fact]
    public async Task Cancellation_DeletesPartialFile()
    {
        var handler = new RangeServingHandler(new byte[10_000]) { Delay = TimeSpan.FromSeconds(5) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(handler).DownloadAsync(Url, "video/mp4", cts.Token));
        Assert.Empty(Directory.Exists(_root) ? Directory.GetFiles(_root) : Array.Empty<string>());
    }

    [Fact]
    public void PurgeStaleFiles_RemovesLeftovers()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "old.mp4"), "x");
        File.WriteAllText(Path.Combine(_root, "old.mp4.partial"), "x");

        Assert.Equal(2, Create(new RangeServingHandler(new byte[1])).PurgeStaleFiles());
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("https://x/a.MOV?sig=1", null, ".mov")]
    [InlineData("https://x/a.mp4", "video/quicktime", ".mp4")]
    [InlineData("https://x/noext", "video/quicktime", ".mov")]
    [InlineData("https://x/noext", "video/webm", ".webm")]
    [InlineData("https://x/noext", null, ".mp4")]
    public void ChooseExtension_PrefersUrlExtension(string url, string? contentType, string expected)
    {
        Assert.Equal(expected, DiagnosticMediaCache.ChooseExtension(new Uri(url), contentType));
    }

    // Declares a Content-Length but ends the body early.
    private sealed class TruncatingHandler(int declared, int actual) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[actual]))
            };
            response.Content.Headers.ContentLength = declared;
            return Task.FromResult(response);
        }
    }
}

public class DownloadProgressAheadTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void IsFractionOfDurationMinusPosition()
    {
        // 50% of 200 s = buffered to 100 s; at 40 s that is 60 s ahead.
        Assert.Equal(S(60), BufferedRangeMath.DownloadProgressAhead(0.5, S(200), S(40)));
    }

    [Fact]
    public void FullProgress_MeansBufferedToTheEnd()
    {
        Assert.Equal(S(123), BufferedRangeMath.DownloadProgressAhead(1.0, S(223), S(100)));
    }

    [Fact]
    public void BehindPosition_IsZero()
    {
        Assert.Equal(TimeSpan.Zero, BufferedRangeMath.DownloadProgressAhead(0.1, S(100), S(50)));
    }

    [Fact]
    public void UnknownDurationOrProgress_IsNull()
    {
        Assert.Null(BufferedRangeMath.DownloadProgressAhead(0.5, TimeSpan.Zero, S(1)));
        Assert.Null(BufferedRangeMath.DownloadProgressAhead(double.NaN, S(100), S(1)));
    }
}
