using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace FiloMediaPlayer.Playback;

public enum RemoteMediaFailure
{
    AccessDenied,
    NotFound,
    RangeNotSupported,
    InvalidResponse,
    Network,
    Timeout
}

// Failure of a remote media stream. Messages never contain the URL, host
// or query string.
public sealed class RemoteMediaException : IOException
{
    public RemoteMediaException(RemoteMediaFailure kind, string message, int? statusCode = null)
        : base(message)
    {
        Kind = kind;
        StatusCode = statusCode;
    }

    public RemoteMediaFailure Kind { get; }

    public int? StatusCode { get; }

    // Network and timeout failures may succeed later; the others will not.
    public bool IsTransient => Kind is RemoteMediaFailure.Network or RemoteMediaFailure.Timeout;
}

public sealed class HttpReadAheadStreamOptions
{
    // Size of one HTTP range request.
    public int ChunkSize { get; init; } = 2 * 1024 * 1024;

    // Chunks fetched ahead of the read position (12 x 2 MiB = 24 MiB, about
    // 18 s of a 10.7 Mbps video).
    public int ReadAheadChunks { get; init; } = 12;

    // Concurrent read-ahead requests. A read the player is waiting for is
    // never queued behind these.
    public int MaxParallelFetches { get; init; } = 3;

    // Memory bound: chunks kept in memory (32 x 2 MiB = 64 MiB).
    public int MaxCachedChunks { get; init; } = 32;

    // Failed attempts per chunk before the fetch gives up (a fetch resumes
    // after the bytes it already received).
    public int MaxAttempts { get; init; } = 4;

    // A request that receives nothing for this long is abandoned and retried.
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromSeconds(4);

    // How long a read the player is waiting on keeps retrying transient
    // failures (a temporary network drop) before playback fails.
    public TimeSpan DemandRetryBudget { get; init; } = TimeSpan.FromSeconds(30);

    // Fresh presigned URLs requested after 401/403 during one stream's life.
    public int MaxUrlRefreshes { get; init; } = 2;
}

public readonly record struct HttpReadAheadStats(
    long Requests,
    long BytesFetched,
    long Reads,
    long ReadsThatWaited,
    TimeSpan TotalWait,
    TimeSpan LongestWait,
    int CachedChunks,
    long Retries,
    int ConsecutiveFailures,
    int UrlRefreshes,
    bool IsFaulted)
{
    public override string ToString() =>
        $"readAhead: requests={Requests} fetched={BytesFetched / (1024.0 * 1024.0):F1}MiB " +
        $"reads={Reads} waitedReads={ReadsThatWaited} " +
        $"wait={TotalWait.TotalSeconds:F2}s (longest {LongestWait.TotalSeconds:F2}s) " +
        $"cachedChunks={CachedChunks} retries={Retries} consecutiveFailures={ConsecutiveFailures} " +
        $"urlRefreshes={UrlRefreshes}{(IsFaulted ? " FAULTED" : string.Empty)}";
}

// A read-only, seekable Stream over an HTTP(S) resource that supports byte
// ranges (for example an S3 presigned GET URL).
//
// The file is fetched in fixed-size chunks with HTTP Range requests. Each
// read triggers parallel read-ahead of the following chunks, and a bounded
// LRU cache keeps recent chunks so small backward seeks are free. Memory use
// is bounded by about (MaxCachedChunks + MaxParallelFetches) * ChunkSize.
//
// Failures:
// - transient (connection errors, idle timeouts, 408/429/5xx, truncated
//   bodies) are retried with capped exponential backoff, resuming after the
//   bytes already received;
// - 401/403 ask the optional URL refresher for a fresh presigned URL, at
//   most MaxUrlRefreshes times, and otherwise fail;
// - anything else (404, ignored ranges, inconsistent Content-Range, object
//   size changed) faults the stream: every later read fails at once and no
//   further requests are made.
//
// Never includes the URL in exception messages.
public sealed class HttpReadAheadStream : Stream
{
    private readonly HttpClient _client;
    private readonly HttpReadAheadStreamOptions _options;
    private readonly Func<CancellationToken, Task<Uri?>>? _urlRefresher;

    private readonly object _gate = new();
    private readonly Dictionary<long, ChunkEntry> _chunks = new();
    private readonly SemaphoreSlim _prefetchSlots;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private Uri _uri;
    private long _length;
    private long _position;
    private long _useCounter;
    private long _waitStartedAt;
    private volatile bool _disposed;
    private volatile bool _retired;
    private RemoteMediaException? _fatal;
    private int _urlRefreshes;
    private int _consecutiveFailures;

    private long _requests, _bytesFetched, _reads, _readsThatWaited, _retries;
    private long _totalWaitTicks, _longestWaitTicks;

    private sealed class ChunkEntry
    {
        public required Task<byte[]> Task { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public long LastUsed { get; set; }
    }

    private sealed class TransientFetchException(string message) : IOException(message);

    private HttpReadAheadStream(
        HttpClient client,
        Uri uri,
        HttpReadAheadStreamOptions options,
        Func<CancellationToken, Task<Uri?>>? urlRefresher)
    {
        if (options.ChunkSize <= 0 ||
            options.ReadAheadChunks < 0 ||
            options.MaxParallelFetches <= 0 ||
            options.MaxAttempts <= 0 ||
            options.MaxUrlRefreshes < 0 ||
            options.IdleTimeout <= TimeSpan.Zero ||
            options.MaxCachedChunks < options.ReadAheadChunks + 2)
        {
            throw new ArgumentException("Invalid read-ahead options.", nameof(options));
        }

        _client = client;
        _uri = uri;
        _options = options;
        _urlRefresher = urlRefresher;
        _prefetchSlots = new SemaphoreSlim(options.MaxParallelFetches);
    }

    // Opens the stream. The first request fetches chunk 0 and learns the
    // total size from Content-Range. HEAD is deliberately not used: an S3
    // presigned URL is signed for GET only, so HEAD is rejected (403).
    //
    // urlRefresher (optional) returns a fresh presigned URL for the same
    // object through the authenticated API, or null if that is not allowed.
    public static async Task<HttpReadAheadStream> OpenAsync(
        HttpClient client,
        Uri uri,
        HttpReadAheadStreamOptions? options = null,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<Uri?>>? urlRefresher = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(uri);

        var stream = new HttpReadAheadStream(client, uri, options ?? new HttpReadAheadStreamOptions(), urlRefresher);

        try
        {
            var first = await stream
                .FetchAsync(0, stream._options.ChunkSize - 1, cancellationToken)
                .ConfigureAwait(false);

            lock (stream._gate)
            {
                stream._chunks[0] = new ChunkEntry
                {
                    Task = Task.FromResult(first),
                    Cts = new CancellationTokenSource(),
                    LastUsed = ++stream._useCounter
                };
            }

            stream.SchedulePrefetch(0);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => Interlocked.Read(ref _length);

    public override long Position
    {
        get => Interlocked.Read(ref _position);
        set => Seek(value, SeekOrigin.Begin);
    }

    // How long the read the player is currently waiting on has been blocked
    // on the network, or null when no read is waiting.
    public TimeSpan? CurrentWait
    {
        get
        {
            long started = Interlocked.Read(ref _waitStartedAt);
            return started == 0 ? null : Stopwatch.GetElapsedTime(started);
        }
    }

    // Failed attempts since the last successful download (0 when healthy).
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    // Set once the stream has failed permanently.
    public RemoteMediaException? FatalError => Volatile.Read(ref _fatal);

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Interlocked.Read(ref _position) + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0)
            throw new IOException("Cannot seek before the start of the stream.");

        Interlocked.Exchange(ref _position, target);
        return target;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override int Read(Span<byte> buffer)
    {
        var temp = new byte[buffer.Length];
        int read = Read(temp, 0, temp.Length);
        temp.AsSpan(0, read).CopyTo(buffer);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFaulted();

        if (destination.Length == 0)
            return 0;

        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            long position = Interlocked.Read(ref _position);

            if (position >= Length)
                return 0;

            Interlocked.Increment(ref _reads);

            long index = position / _options.ChunkSize;
            int offsetInChunk = (int)(position - index * _options.ChunkSize);

            byte[] chunk = await GetChunkForReadAsync(index, cancellationToken).ConfigureAwait(false);

            int count = Math.Min(destination.Length, chunk.Length - offsetInChunk);

            if (count <= 0)
                return 0;

            chunk.AsMemory(offsetInChunk, count).CopyTo(destination);

            // Advance only if nobody sought while this read was waiting:
            // a concurrent Seek must win.
            Interlocked.CompareExchange(ref _position, position + count, position);

            Evict(index);
            return count;
        }
        finally
        {
            _readLock.Release();
        }
    }

    // Stops all background downloading and frees the cache. Used when the
    // player has been given a different source; reads still work (on
    // demand, without read-ahead) in case the player reads a little more
    // before it switches.
    public void Retire()
    {
        _retired = true;
        CancelAndClear();
    }

    public HttpReadAheadStats GetStats()
    {
        int cached;

        lock (_gate)
            cached = _chunks.Count;

        return new HttpReadAheadStats(
            Interlocked.Read(ref _requests),
            Interlocked.Read(ref _bytesFetched),
            Interlocked.Read(ref _reads),
            Interlocked.Read(ref _readsThatWaited),
            TimeSpan.FromTicks(Interlocked.Read(ref _totalWaitTicks)),
            TimeSpan.FromTicks(Interlocked.Read(ref _longestWaitTicks)),
            cached,
            Interlocked.Read(ref _retries),
            ConsecutiveFailures,
            Volatile.Read(ref _urlRefreshes),
            FatalError != null);
    }

    private async Task<byte[]> GetChunkForReadAsync(long index, CancellationToken cancellationToken)
    {
        var task = GetChunk(index, replaceFailed: false);
        SchedulePrefetch(index);

        if (task.IsCompletedSuccessfully)
            return task.Result;

        long started = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _waitStartedAt, started);

        try
        {
            while (true)
            {
                try
                {
                    return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    ThrowIfFaulted();

                    // A cancelled read-ahead, or a transient failure that used
                    // up its attempts: keep trying while within the budget.
                    bool retryable = ex is OperationCanceledException or RemoteMediaException { IsTransient: true };

                    if (!retryable || Stopwatch.GetElapsedTime(started) > _options.DemandRetryBudget)
                        throw;

                    task = GetChunk(index, replaceFailed: true);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _waitStartedAt, 0);
            RecordWait(Stopwatch.GetElapsedTime(started));
        }
    }

    private void RecordWait(TimeSpan wait)
    {
        Interlocked.Increment(ref _readsThatWaited);
        Interlocked.Add(ref _totalWaitTicks, wait.Ticks);

        long current;

        while (wait.Ticks > (current = Interlocked.Read(ref _longestWaitTicks)))
        {
            if (Interlocked.CompareExchange(ref _longestWaitTicks, wait.Ticks, current) == current)
                break;
        }
    }

    // Returns the chunk the player needs, starting a fetch if necessary.
    private Task<byte[]> GetChunk(long index, bool replaceFailed)
    {
        lock (_gate)
        {
            if (_chunks.TryGetValue(index, out var existing))
            {
                bool failed = existing.Task.IsFaulted || existing.Task.IsCanceled;

                if (!failed || !replaceFailed)
                {
                    existing.LastUsed = ++_useCounter;
                    return existing.Task;
                }

                _chunks.Remove(index);
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
            return StartFetch(index, demand: true);
        }
    }

    // Must be called with _gate held.
    private Task<byte[]> StartFetch(long index, bool demand)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var task = Task.Run(() => FetchChunkAsync(index, demand, cts.Token));
        _ = task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);

        _chunks[index] = new ChunkEntry
        {
            Task = task,
            Cts = cts,
            LastUsed = ++_useCounter
        };

        return task;
    }

    private void SchedulePrefetch(long index)
    {
        long length = Length;

        if (length <= 0)
            return;

        long lastChunk = (length - 1) / _options.ChunkSize;

        lock (_gate)
        {
            for (long i = index + 1; i <= Math.Min(lastChunk, index + _options.ReadAheadChunks); i++)
            {
                // No background downloading once faulted or replaced, and
                // never beyond the memory bound.
                if (_disposed || _retired || _fatal != null || _chunks.Count >= _options.MaxCachedChunks)
                    return;

                if (_chunks.TryGetValue(i, out var existing))
                {
                    bool failed = existing.Task.IsFaulted || existing.Task.IsCanceled;

                    if (!failed)
                        continue;

                    _chunks.Remove(i);
                }

                StartFetch(i, demand: false);
            }
        }
    }

    private void Evict(long currentIndex)
    {
        long windowStart = currentIndex - 1;
        long windowEnd = currentIndex + _options.ReadAheadChunks;

        lock (_gate)
        {
            // After a seek, stop downloading chunks that are no longer near
            // the read position.
            foreach (var (index, entry) in _chunks.ToList())
            {
                bool inWindow = index >= windowStart && index <= windowEnd;

                if (!inWindow && !entry.Task.IsCompleted)
                {
                    TryCancel(entry.Cts);
                    _chunks.Remove(index);
                }
            }

            int excess = _chunks.Count - _options.MaxCachedChunks;

            if (excess <= 0)
                return;

            var victims = _chunks
                .Where(kv => kv.Key < windowStart || kv.Key > windowEnd)
                .OrderBy(kv => kv.Value.LastUsed)
                .Take(excess)
                .Select(kv => kv.Key)
                .ToList();

            foreach (var index in victims)
            {
                TryCancel(_chunks[index].Cts);
                _chunks.Remove(index);
            }
        }
    }

    private async Task<byte[]> FetchChunkAsync(long index, bool demand, CancellationToken cancellationToken)
    {
        bool holdsSlot = false;

        if (!demand)
        {
            await _prefetchSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            holdsSlot = true;
        }

        try
        {
            long start = index * _options.ChunkSize;
            long end = Math.Min(start + _options.ChunkSize, Length) - 1;
            return await FetchAsync(start, end, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (holdsSlot)
                _prefetchSlots.Release();
        }
    }

    // Downloads bytes [start, requestedEnd]. When the total length is not
    // yet known (opening), requestedEnd may lie past the end of the file.
    private async Task<byte[]> FetchAsync(long start, long requestedEnd, CancellationToken cancellationToken)
    {
        byte[]? data = null;
        int received = 0;
        int failures = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfFaulted();

            long from = start + received;
            long to = data is null ? requestedEnd : start + data.Length - 1;
            Uri requestUri = Volatile.Read(ref _uri);

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(_options.IdleTimeout);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                request.Headers.Range = new RangeHeaderValue(from, to);
                Interlocked.Increment(ref _requests);

                using var response = await _client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                    .ConfigureAwait(false);

                int status = (int)response.StatusCode;

                if (status is 401 or 403)
                {
                    // Most likely an expired presigned URL: ask for a fresh
                    // one through the authenticated API, a bounded number of times.
                    if (await TryRefreshUrlAsync(requestUri, cancellationToken).ConfigureAwait(false))
                        continue;

                    throw Fault(RemoteMediaFailure.AccessDenied, $"Access to the media was denied (HTTP {status}).", status);
                }

                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw ClassifyStatus(status);

                var range = response.Content.Headers.ContentRange;
                long knownLength = Length;

                if (range?.From != from || range.To is null || range.Length is not long total || total <= 0)
                    throw Fault(RemoteMediaFailure.InvalidResponse, "The server returned an invalid Content-Range.", status);

                if (knownLength > 0 && total != knownLength)
                    throw Fault(RemoteMediaFailure.InvalidResponse, "The media changed size during playback.", status);

                if (data is null)
                {
                    long end = Math.Min(requestedEnd, total - 1);

                    if (range.To != end)
                        throw Fault(RemoteMediaFailure.InvalidResponse, "The server returned a different byte range than requested.", status);

                    if (knownLength <= 0)
                        Interlocked.Exchange(ref _length, total);

                    data = new byte[end - start + 1];
                }
                else if (range.To != start + data.Length - 1)
                {
                    throw Fault(RemoteMediaFailure.InvalidResponse, "The server returned a different byte range than requested.", status);
                }

                await using var body = await response.Content
                    .ReadAsStreamAsync(idle.Token)
                    .ConfigureAwait(false);

                while (received < data.Length)
                {
                    int n = await body.ReadAsync(data.AsMemory(received), idle.Token).ConfigureAwait(false);

                    if (n == 0)
                        break;

                    received += n;
                    Interlocked.Add(ref _bytesFetched, n);

                    // Re-arm: only a connection that stops delivering times out.
                    idle.CancelAfter(_options.IdleTimeout);
                }

                if (received == data.Length)
                {
                    Volatile.Write(ref _consecutiveFailures, 0);
                    return data;
                }

                throw new TransientFetchException("The response ended early.");
            }
            catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
            {
                failures++;
                Interlocked.Increment(ref _consecutiveFailures);

                if (failures >= _options.MaxAttempts)
                {
                    // Socket messages can name the host; keep only the category.
                    throw ex is OperationCanceledException
                        ? new RemoteMediaException(RemoteMediaFailure.Timeout, "The media server stopped responding.")
                        : new RemoteMediaException(RemoteMediaFailure.Network, $"A network error interrupted the media download ({DescribeTransient(ex)}).");
                }

                Interlocked.Increment(ref _retries);
                await Task.Delay(Backoff(failures), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) =>
        ex is TransientFetchException or HttpRequestException or OperationCanceledException ||
        (ex is IOException && ex is not RemoteMediaException);

    private static string DescribeTransient(Exception ex) => ex switch
    {
        HttpRequestException http => http.HttpRequestError.ToString(),
        TransientFetchException transient => transient.Message,
        _ => ex.GetType().Name
    };

    private Exception ClassifyStatus(int status) => status switch
    {
        200 => Fault(RemoteMediaFailure.RangeNotSupported, "The server does not support byte-range requests.", status),
        404 or 410 => Fault(RemoteMediaFailure.NotFound, $"The media was not found (HTTP {status}).", status),
        408 or 429 or >= 500 => new TransientFetchException($"HTTP {status}"),
        _ => Fault(RemoteMediaFailure.InvalidResponse, $"Unexpected HTTP {status} from the media server.", status)
    };

    // Records a permanent failure and stops all background downloading.
    private RemoteMediaException Fault(RemoteMediaFailure kind, string message, int? status)
    {
        var fault = new RemoteMediaException(kind, message, status);

        if (Interlocked.CompareExchange(ref _fatal, fault, null) == null)
            CancelPrefetches();

        return fault;
    }

    private void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _fatal) is { } fatal)
            throw new RemoteMediaException(fatal.Kind, fatal.Message, fatal.StatusCode);
    }

    private TimeSpan Backoff(int failures)
    {
        double ms = _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, failures - 1);
        ms = Math.Min(ms, _options.RetryMaxDelay.TotalMilliseconds);

        // +/-20% jitter so parallel fetches do not retry in lockstep.
        return TimeSpan.FromMilliseconds(ms * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    private async Task<bool> TryRefreshUrlAsync(Uri failedUri, CancellationToken cancellationToken)
    {
        if (_urlRefresher is null)
            return false;

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Another fetch already refreshed it: retry with the new URL.
            if (!ReferenceEquals(Volatile.Read(ref _uri), failedUri))
                return true;

            if (_urlRefreshes >= _options.MaxUrlRefreshes)
                return false;

            Interlocked.Increment(ref _urlRefreshes);

            Uri? fresh;

            try
            {
                fresh = await _urlRefresher(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Includes an expired Filo session: never fall back to anything.
                return false;
            }

            if (fresh is null || (fresh.Scheme != Uri.UriSchemeHttps && fresh.Scheme != Uri.UriSchemeHttp))
                return false;

            Volatile.Write(ref _uri, fresh);
            return true;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    // Cancels in-flight read-ahead (not reads the player is waiting on).
    private void CancelPrefetches()
    {
        lock (_gate)
        {
            foreach (var (index, entry) in _chunks.ToList())
            {
                if (!entry.Task.IsCompleted)
                {
                    TryCancel(entry.Cts);
                    _chunks.Remove(index);
                }
            }
        }
    }

    private void CancelAndClear()
    {
        lock (_gate)
        {
            foreach (var entry in _chunks.Values)
                TryCancel(entry.Cts);

            _chunks.Clear();
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            TryCancel(_disposeCts);
            CancelAndClear();
        }

        base.Dispose(disposing);
    }
}
