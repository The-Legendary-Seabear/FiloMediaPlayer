using System.Net;
using System.Net.Http.Headers;
using FiloMediaPlayer.Playback;

namespace FiloMediaPlayer.Tests;

public class HttpReadAheadStreamProductionTests
{
    private static readonly Uri Url = new("https://bucket.example/users/1/media/a.mp4?X-Amz-Signature=SECRET123");

    // Byte i has value i % 251, so any run of bytes reveals whether it is a
    // contiguous slice of the file.
    private static byte[] PatternContent(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)(i % 251);
        return data;
    }

    private static HttpReadAheadStreamOptions Fast(int readAhead = 2, int cache = 6) => new()
    {
        ChunkSize = 1000,
        ReadAheadChunks = readAhead,
        MaxParallelFetches = 2,
        MaxCachedChunks = cache,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        RetryMaxDelay = TimeSpan.FromMilliseconds(50),
        IdleTimeout = TimeSpan.FromSeconds(2),
        DemandRetryBudget = TimeSpan.FromSeconds(2)
    };

    [Fact]
    public async Task ConcurrentReadsAndSeeks_NeverReturnTornOrMixedData()
    {
        var content = PatternContent(50_000);
        var handler = new RangeServingHandler(content) { Delay = TimeSpan.FromMilliseconds(1) };
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Fast(readAhead: 3, cache: 8));

        var workers = Enumerable.Range(0, 6).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            var buffer = new byte[700];

            for (int i = 0; i < 150; i++)
            {
                if (random.Next(3) == 0)
                    stream.Seek(random.Next(0, 50_000), SeekOrigin.Begin);

                int read = await stream.ReadAsync(buffer);

                for (int k = 1; k < read; k++)
                    Assert.Equal((byte)((buffer[k - 1] + 1) % 251), buffer[k]);
            }
        })).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task DisposeDuringPendingRead_CancelsTheRequestAndFailsTheRead()
    {
        int cancelled = 0;
        var handler = new RangeServingHandler(PatternContent(10_000))
        {
            BeforeRespond = async (from, ct) =>
            {
                if (from != 5000)
                    return;
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref cancelled);
                    throw;
                }
            }
        };
        using var client = new HttpClient(handler);
        var stream = await HttpReadAheadStream.OpenAsync(client, Url, Fast(readAhead: 0, cache: 4));

        stream.Position = 5000;
        var pending = stream.ReadAsync(new byte[10]).AsTask();
        await Task.Delay(100);

        stream.Dispose();

        await Assert.ThrowsAnyAsync<Exception>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref cancelled));
    }

    [Fact]
    public async Task StalledConnection_IsAbandonedAfterIdleTimeoutAndRetried()
    {
        var content = PatternContent(5_000);
        int stalls = 0;
        var handler = new RangeServingHandler(content)
        {
            BeforeRespond = async (from, ct) =>
            {
                // The first request for chunk 2 hangs forever.
                if (from == 2000 && Interlocked.Increment(ref stalls) == 1)
                    await Task.Delay(Timeout.Infinite, ct);
            }
        };
        using var client = new HttpClient(handler);
        var options = new HttpReadAheadStreamOptions
        {
            ChunkSize = 1000,
            ReadAheadChunks = 0,
            MaxCachedChunks = 4,
            IdleTimeout = TimeSpan.FromMilliseconds(200),
            RetryBaseDelay = TimeSpan.FromMilliseconds(10)
        };
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, options);

        stream.Position = 2000;
        var buffer = new byte[100];
        int read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(content.AsSpan(2000, read).ToArray(), buffer[..read]);
        Assert.True(stream.GetStats().Retries >= 1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task FailedOpen_AccessDenied_IsReportedAndLeavesNothingRunning(HttpStatusCode status)
    {
        var handler = new RangeServingHandler(PatternContent(5_000)) { AlwaysStatus = status };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => HttpReadAheadStream.OpenAsync(client, Url, Fast()));

        Assert.Equal(RemoteMediaFailure.AccessDenied, ex.Kind);
        Assert.Equal((int)status, ex.StatusCode);
        Assert.False(ex.IsTransient);

        int requests = handler.Count;
        await Task.Delay(200);
        Assert.Equal(requests, handler.Count);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FailedOpen_NetworkDown_GivesUpAfterBoundedRetries()
    {
        var handler = new RangeServingHandler(PatternContent(5_000))
        {
            ThrowFor = _ => new HttpRequestException("connection refused (bucket.example)")
        };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => HttpReadAheadStream.OpenAsync(client, Url, Fast()));

        Assert.Equal(RemoteMediaFailure.Network, ex.Kind);
        Assert.True(ex.IsTransient);
        Assert.Equal(new HttpReadAheadStreamOptions().MaxAttempts, handler.Count);
        Assert.DoesNotContain("bucket.example", ex.Message);
    }

    [Fact]
    public async Task ExpiredPresignedUrl_IsRefreshedOnceAndResumesAtTheSameOffset()
    {
        var content = PatternContent(6_000);
        var handler = new RangeServingHandler(content);
        using var client = new HttpClient(handler);
        var fresh = new Uri("https://bucket.example/users/1/media/a.mp4?X-Amz-Signature=FRESH");
        int refreshes = 0;

        await using var stream = await HttpReadAheadStream.OpenAsync(
            client, Url, Fast(readAhead: 0, cache: 4), default,
            _ => { Interlocked.Increment(ref refreshes); return Task.FromResult<Uri?>(fresh); });

        // The original URL expires.
        handler.StatusFor = request => request.RequestUri!.Query.Contains("SECRET123") ? HttpStatusCode.Forbidden : null;

        stream.Position = 3000;
        var buffer = new byte[500];
        int read = await stream.ReadAsync(buffer);

        Assert.Equal(content.AsSpan(3000, read).ToArray(), buffer[..read]);
        Assert.Equal(1, refreshes);
        Assert.Equal(1, stream.GetStats().UrlRefreshes);

        var lastUri = handler.RequestedUris.Last();
        Assert.Equal(fresh, lastUri);
        Assert.Contains(handler.Requests, r => r.From == 3000);
    }

    [Fact]
    public async Task ExpiredUrl_RefreshRefused_FailsAsAccessDeniedWithoutLooping()
    {
        var handler = new RangeServingHandler(PatternContent(6_000));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(
            client, Url, Fast(readAhead: 0, cache: 4), default,
            _ => Task.FromResult<Uri?>(null));

        handler.AlwaysStatus = HttpStatusCode.Forbidden;
        int before = handler.Count;

        stream.Position = 3000;
        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[10]).AsTask());

        Assert.Equal(RemoteMediaFailure.AccessDenied, ex.Kind);
        Assert.Equal(1, handler.Count - before);
        Assert.NotNull(stream.FatalError);
    }

    [Fact]
    public async Task ExpiredUrl_SessionExpiredDuringRefresh_FailsAsAccessDenied()
    {
        var handler = new RangeServingHandler(PatternContent(6_000));
        using var client = new HttpClient(handler);

        await using var stream = await HttpReadAheadStream.OpenAsync(
            client, Url, Fast(readAhead: 0, cache: 4), default,
            _ => throw new UnauthorizedAccessException("session expired"));

        handler.AlwaysStatus = HttpStatusCode.Forbidden;
        stream.Position = 3000;

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[10]).AsTask());
        Assert.Equal(RemoteMediaFailure.AccessDenied, ex.Kind);
    }

    [Fact]
    public async Task ExpiredUrl_RefreshedUrlAlsoDenied_StopsAfterMaxRefreshes()
    {
        var handler = new RangeServingHandler(PatternContent(6_000));
        using var client = new HttpClient(handler);
        int refreshes = 0;

        await using var stream = await HttpReadAheadStream.OpenAsync(
            client, Url, Fast(readAhead: 0, cache: 4), default,
            _ => Task.FromResult<Uri?>(new Uri($"https://bucket.example/a.mp4?X-Amz-Signature=R{Interlocked.Increment(ref refreshes)}")));

        handler.AlwaysStatus = HttpStatusCode.Forbidden;
        int before = handler.Count;
        stream.Position = 3000;

        await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[10]).AsTask());

        int maxRefreshes = new HttpReadAheadStreamOptions().MaxUrlRefreshes;
        Assert.Equal(maxRefreshes, refreshes);
        Assert.Equal(maxRefreshes + 1, handler.Count - before);
    }

    [Fact]
    public async Task InvalidRange_WrongStart_FaultsAsInvalidResponse()
    {
        var handler = new RangeServingHandler(PatternContent(5_000));
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Fast(readAhead: 0, cache: 4));

        handler.ContentRangeOverride = (from, to, length) => new ContentRangeHeaderValue(from + 1, to, length);
        stream.Position = 2000;

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[10]).AsTask());
        Assert.Equal(RemoteMediaFailure.InvalidResponse, ex.Kind);
    }

    [Fact]
    public async Task InvalidRange_UnknownTotalLength_FaultsAsInvalidResponse()
    {
        var handler = new RangeServingHandler(PatternContent(5_000))
        {
            ContentRangeOverride = (from, to, _) => new ContentRangeHeaderValue(from, to)
        };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => HttpReadAheadStream.OpenAsync(client, Url, Fast()));
        Assert.Equal(RemoteMediaFailure.InvalidResponse, ex.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, RemoteMediaFailure.NotFound)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, RemoteMediaFailure.InvalidResponse)]
    [InlineData(HttpStatusCode.BadRequest, RemoteMediaFailure.InvalidResponse)]
    public async Task PermanentStatus_FaultsWithoutRetry(HttpStatusCode status, RemoteMediaFailure kind)
    {
        var handler = new RangeServingHandler(PatternContent(5_000));
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Fast(readAhead: 0, cache: 4));

        handler.AlwaysStatus = status;
        stream.Position = 2000;

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => stream.ReadAsync(new byte[10]).AsTask());
        Assert.Equal(kind, ex.Kind);
        Assert.Equal(0, stream.GetStats().Retries);
    }

    [Fact]
    public async Task Retire_DropsCacheStopsReadAheadButStillServesReads()
    {
        var content = PatternContent(20_000);
        var handler = new RangeServingHandler(content);
        using var client = new HttpClient(handler);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, Fast(readAhead: 3, cache: 6));
        await Task.Delay(100);

        stream.Retire();
        Assert.Equal(0, stream.GetStats().CachedChunks);

        stream.Position = 10_000;
        var buffer = new byte[100];
        int read = await stream.ReadAsync(buffer);
        Assert.Equal(content.AsSpan(10_000, read).ToArray(), buffer[..read]);

        await Task.Delay(100);
        // Only the chunk that was read; no read-ahead after it.
        Assert.DoesNotContain(handler.Requests, r => r.From is 11_000 or 12_000 or 13_000);
    }

    [Fact]
    public async Task MemoryBound_HoldsDuringLongPlaybackWithSeeks()
    {
        var content = PatternContent(200_000);
        using var client = new HttpClient(new RangeServingHandler(content));
        var options = Fast(readAhead: 4, cache: 8);
        await using var stream = await HttpReadAheadStream.OpenAsync(client, Url, options);

        var random = new Random(3);
        var buffer = new byte[1000];
        int maxCached = 0;

        for (int i = 0; i < 400; i++)
        {
            if (i % 25 == 0)
                stream.Position = random.Next(0, 190_000);

            await stream.ReadAsync(buffer);
            maxCached = Math.Max(maxCached, stream.GetStats().CachedChunks);
        }

        Assert.True(maxCached <= options.MaxCachedChunks, $"cache reached {maxCached} chunks");
    }
}

public class RemoteVideoStreamManagerTests
{
    private static readonly Uri Url = new("https://bucket.example/users/1/media/a.mp4?X-Amz-Signature=SECRET123");

    private static HttpReadAheadStreamOptions Fast() => new()
    {
        ChunkSize = 1000,
        ReadAheadChunks = 2,
        MaxParallelFetches = 2,
        MaxCachedChunks = 6,
        RetryBaseDelay = TimeSpan.FromMilliseconds(10),
        RetryMaxDelay = TimeSpan.FromMilliseconds(20),
        DemandRetryBudget = TimeSpan.FromSeconds(1)
    };

    private static byte[] Content(int length = 10_000)
    {
        var data = new byte[length];
        new Random(5).NextBytes(data);
        return data;
    }

    [Theory]
    [InlineData("video/mp4", "https://s3.example/a.mp4?sig=1", true)]
    [InlineData("video/quicktime", "https://s3.example/a.mov", true)]
    [InlineData("VIDEO/WEBM", "http://localhost/a.webm", true)]
    [InlineData("audio/mpeg", "https://s3.example/a.mp3", false)]
    [InlineData("video/mp4", "file:///C:/videos/a.mp4", false)]
    [InlineData("video/mp4", "not a url", false)]
    [InlineData(null, "https://s3.example/a.mp4", false)]
    public void IsCandidate_OnlyRemoteVideo(string? contentType, string url, bool expected)
    {
        Assert.Equal(expected, RemoteVideoStreamManager.IsCandidate(contentType, url));
    }

    [Fact]
    public async Task Open_ReturnsStream_ActivateMakesItCurrent()
    {
        using var manager = new RemoteVideoStreamManager(new HttpClient(new RangeServingHandler(Content())), Fast());

        var result = await manager.OpenAsync(Url);

        Assert.False(result.UseNativeUrl);
        Assert.Null(manager.Current);
        manager.Activate(result.Stream);
        Assert.Same(result.Stream, manager.Current);
    }

    [Fact]
    public async Task RapidTrackSwitching_CancelsTheOlderOpen()
    {
        var gate = new TaskCompletionSource();
        bool first = true;
        var handler = new RangeServingHandler(Content())
        {
            // The first track's opening request is slow.
            BeforeRespond = (from, ct) =>
            {
                if (first)
                {
                    first = false;
                    return gate.Task.WaitAsync(ct);
                }
                return Task.CompletedTask;
            }
        };
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var olderOpen = manager.OpenAsync(Url);
        await Task.Delay(50);
        var newerOpen = manager.OpenAsync(new Uri("https://bucket.example/b.mp4?X-Amz-Signature=B"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => olderOpen);
        var newer = await newerOpen;
        Assert.NotNull(newer.Stream);
        gate.TrySetResult();
    }

    [Fact]
    public async Task CancelPendingOpen_ForANonStreamTrack_CancelsTheOpen()
    {
        var handler = new RangeServingHandler(Content())
        {
            BeforeRespond = (from, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var open = manager.OpenAsync(Url);
        await Task.Delay(50);
        manager.CancelPendingOpen();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, RemoteMediaFailure.AccessDenied)]
    [InlineData(HttpStatusCode.Unauthorized, RemoteMediaFailure.AccessDenied)]
    [InlineData(HttpStatusCode.NotFound, RemoteMediaFailure.NotFound)]
    public async Task AuthorizationAndNotFound_AreNeverSilentlyReplacedByTheNativeUrl(HttpStatusCode status, RemoteMediaFailure kind)
    {
        var handler = new RangeServingHandler(Content()) { AlwaysStatus = status };
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var ex = await Assert.ThrowsAsync<RemoteMediaException>(() => manager.OpenAsync(Url));
        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task NoRangeSupport_FallsBackToTheNativeUrl()
    {
        var handler = new RangeServingHandler(Content()) { IgnoreRange = true };
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var result = await manager.OpenAsync(Url);

        Assert.True(result.UseNativeUrl);
        Assert.Equal(nameof(RemoteMediaFailure.RangeNotSupported), result.FallbackReason);
    }

    [Fact]
    public async Task NetworkFailureAtOpen_FallsBackToTheNativeUrl()
    {
        var handler = new RangeServingHandler(Content()) { ThrowFor = _ => new HttpRequestException("down") };
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var result = await manager.OpenAsync(Url);

        Assert.True(result.UseNativeUrl);
        Assert.Equal(nameof(RemoteMediaFailure.Network), result.FallbackReason);
    }

    [Fact]
    public async Task Activate_RetiresThePreviousStream_ReleaseRetiredDisposesIt()
    {
        var handler = new RangeServingHandler(Content(30_000));
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var first = (await manager.OpenAsync(Url)).Stream!;
        manager.Activate(first);

        // Next track is audio (URL source): the video stream is retired.
        manager.Activate(null);

        Assert.Null(manager.Current);
        Assert.Equal(1, manager.RetiredCount);
        Assert.Equal(0, first.GetStats().CachedChunks);

        manager.ReleaseRetired();

        Assert.Equal(0, manager.RetiredCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.ReadAsync(new byte[1]).AsTask());
    }

    [Fact]
    public async Task RetiredStreams_AreBounded()
    {
        using var manager = new RemoteVideoStreamManager(new HttpClient(new RangeServingHandler(Content())), Fast());
        var streams = new List<HttpReadAheadStream>();

        for (int i = 0; i < 5; i++)
        {
            var stream = (await manager.OpenAsync(Url)).Stream!;
            streams.Add(stream);
            manager.Activate(stream);
        }

        Assert.True(manager.RetiredCount <= 2);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => streams[0].ReadAsync(new byte[1]).AsTask());
    }

    [Fact]
    public async Task Dispose_CancelsPendingOpenAndDisposesEveryStream()
    {
        var slow = new TaskCompletionSource();
        int opens = 0;
        var handler = new RangeServingHandler(Content())
        {
            BeforeRespond = (from, ct) => from == 0 && Interlocked.Increment(ref opens) == 3 ? slow.Task.WaitAsync(ct) : Task.CompletedTask
        };
        var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());

        var a = (await manager.OpenAsync(Url)).Stream!;
        manager.Activate(a);
        var b = (await manager.OpenAsync(Url)).Stream!;
        manager.Activate(b);
        var pending = manager.OpenAsync(Url);
        await Task.Delay(50);

        manager.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.ReadAsync(new byte[1]).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => b.ReadAsync(new byte[1]).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.OpenAsync(Url));

        // A stream handed over after the page was released is not leaked.
        var late = await HttpReadAheadStream.OpenAsync(new HttpClient(new RangeServingHandler(Content())), Url, Fast());
        manager.Activate(late);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => late.ReadAsync(new byte[1]).AsTask());
    }

    [Fact]
    public async Task RepeatedPlaybackSessions_LeaveNoStreamsOrRequestsBehind()
    {
        var handler = new RangeServingHandler(Content(20_000)) { Delay = TimeSpan.FromMilliseconds(1) };
        var client = new HttpClient(handler);
        var allStreams = new List<HttpReadAheadStream>();

        for (int session = 0; session < 10; session++)
        {
            // One playback page: a few tracks, then the page is left.
            using var manager = new RemoteVideoStreamManager(client, Fast());

            for (int track = 0; track < 4; track++)
            {
                var stream = (await manager.OpenAsync(Url)).Stream!;
                allStreams.Add(stream);
                manager.Activate(stream);
                await stream.ReadAsync(new byte[500]);
                manager.ReleaseRetired();
            }
        }

        foreach (var stream in allStreams)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());

        // Nothing keeps downloading after every page is gone.
        await Task.Delay(200);
        int settled = handler.Count;
        await Task.Delay(300);
        Assert.Equal(settled, handler.Count);
    }

    [Fact]
    public async Task AutomaticAdvanceAfterRemoteVideo_RetiresTheVideoStreamAndAdvancesOnce()
    {
        var handler = new RangeServingHandler(Content(30_000));
        using var manager = new RemoteVideoStreamManager(new HttpClient(handler), Fast());
        var ui = new Queue<Func<Task>>();
        var coordinator = new AutoAdvanceCoordinator(ui.Enqueue);

        // Track 1: remote video through the read-ahead stream.
        coordinator.BeginLoad();
        var video = (await manager.OpenAsync(Url)).Stream!;
        manager.Activate(video);
        coordinator.SourceAssigned();
        coordinator.EndLoad();

        int advances = 0;

        // Track 1 ends (reported twice); the page advances to an audio track.
        Func<Task> advance = () =>
        {
            advances++;
            coordinator.BeginLoad();
            manager.CancelPendingOpen();
            manager.Activate(null);
            coordinator.SourceAssigned();
            coordinator.EndLoad();
            return Task.CompletedTask;
        };

        coordinator.OnMediaEnded(advance);
        coordinator.OnMediaEnded(advance);

        while (ui.Count > 0)
            await ui.Dequeue()();

        // MediaOpened for the audio track.
        manager.ReleaseRetired();

        Assert.Equal(1, advances);
        Assert.Null(manager.Current);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => video.ReadAsync(new byte[1]).AsTask());
    }
}

public class PlaybackActivityEvaluatorTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    [Fact]
    public void Failure_WinsOverEverything() =>
        Assert.Equal(PlaybackActivity.Failed, PlaybackActivityEvaluator.Evaluate(true, true, true, Long, 3));

    [Fact]
    public void BeforeMediaOpens_IsLoading() =>
        Assert.Equal(PlaybackActivity.Loading, PlaybackActivityEvaluator.Evaluate(false, true, false, Long, 0));

    [Fact]
    public void StreamWaitingWhileRetrying_IsReconnecting() =>
        Assert.Equal(PlaybackActivity.Reconnecting, PlaybackActivityEvaluator.Evaluate(false, false, false, Short, 1));

    [Fact]
    public void LongStreamWait_IsBuffering() =>
        Assert.Equal(PlaybackActivity.Buffering, PlaybackActivityEvaluator.Evaluate(false, false, false, Long, 0));

    [Fact]
    public void ShortStreamWait_IsNotShown() =>
        Assert.Equal(PlaybackActivity.Normal, PlaybackActivityEvaluator.Evaluate(false, false, false, Short, 0));

    [Fact]
    public void NativePlayerBuffering_IsBuffering() =>
        Assert.Equal(PlaybackActivity.Buffering, PlaybackActivityEvaluator.Evaluate(false, false, true, null, 0));

    [Fact]
    public void Healthy_ShowsNowPlaying()
    {
        var activity = PlaybackActivityEvaluator.Evaluate(false, false, false, null, 0);
        Assert.Equal(PlaybackActivity.Normal, activity);
        Assert.Equal("NOW PLAYING", PlaybackActivityEvaluator.Caption(activity));
    }

    [Fact]
    public void Captions_ContainNoPercentages()
    {
        foreach (var activity in Enum.GetValues<PlaybackActivity>())
            Assert.DoesNotContain("%", PlaybackActivityEvaluator.Caption(activity));
    }
}
