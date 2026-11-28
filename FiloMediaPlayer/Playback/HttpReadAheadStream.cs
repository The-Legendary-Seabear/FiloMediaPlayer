using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace FiloMediaPlayer.Playback;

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

    public int MaxAttempts { get; init; } = 3;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

public readonly record struct HttpReadAheadStats(
    long Requests,
    long BytesFetched,
    long Reads,
    long ReadsThatWaited,
    TimeSpan TotalWait,
    TimeSpan LongestWait,
    int CachedChunks,
    long Retries)
{
    public override string ToString() =>
        $"readAhead: requests={Requests} fetched={BytesFetched / (1024.0 * 1024.0):F1}MiB " +
        $"reads={Reads} waitedReads={ReadsThatWaited} " +
        $"wait={TotalWait.TotalSeconds:F2}s (longest {LongestWait.TotalSeconds:F2}s) " +
        $"cachedChunks={CachedChunks} retries={Retries}";
}

// A read-only, seekable Stream over an HTTP(S) resource that supports byte
// ranges (for example an S3 presigned GET URL).
//
// The file is fetched in fixed-size chunks with HTTP Range requests. Each
// read triggers parallel read-ahead of the following chunks, and a bounded
// LRU cache keeps recent chunks so small backward seeks are free. Memory use
// is bounded by MaxCachedChunks * ChunkSize.
//
// Never includes the URL in exception messages.
public sealed class HttpReadAheadStream : Stream
{
    private readonly HttpClient _client;
    private readonly Uri _uri;
    private readonly HttpReadAheadStreamOptions _options;
    private readonly long _length;

    private readonly object _gate = new();
    private readonly Dictionary<long, ChunkEntry> _chunks = new();
    private readonly SemaphoreSlim _prefetchSlots;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private long _position;
    private long _useCounter;
    private volatile bool _disposed;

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
        long length,
        HttpReadAheadStreamOptions options)
    {
        if (options.ChunkSize <= 0 ||
            options.ReadAheadChunks < 0 ||
            options.MaxParallelFetches <= 0 ||
            options.MaxAttempts <= 0 ||
            options.MaxCachedChunks < options.ReadAheadChunks + 2)
        {
            throw new ArgumentException("Invalid read-ahead options.", nameof(options));
        }

        _client = client;
        _uri = uri;
        _length = length;
        _options = options;
        _prefetchSlots = new SemaphoreSlim(options.MaxParallelFetches);
    }

    // Opens the stream. The first request fetches chunk 0 and learns the
    // total size from Content-Range. HEAD is deliberately not used: an S3
    // presigned URL is signed for GET only, so HEAD is rejected (403).
    public static async Task<HttpReadAheadStream> OpenAsync(
        HttpClient client,
        Uri uri,
        HttpReadAheadStreamOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(uri);
        options ??= new HttpReadAheadStreamOptions();

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, options.ChunkSize - 1);

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new IOException(
                $"The server answered a range request with HTTP {(int)response.StatusCode}; " +
                "byte-range support (206) is required.");
        }

        var range = response.Content.Headers.ContentRange;

        if (range?.Length is not long length || length <= 0 || range.From != 0)
            throw new IOException("The server did not report the total size in Content-Range.");

        int expected = (int)Math.Min(options.ChunkSize, length);
        var first = await ReadExactlyAsync(response, expected, cancellationToken).ConfigureAwait(false);

        var stream = new HttpReadAheadStream(client, uri, length, options);
        stream.RecordOpeningRequest(first.Length);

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

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => Interlocked.Read(ref _position);
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Interlocked.Read(ref _position) + offset,
            SeekOrigin.End => _length + offset,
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

        if (destination.Length == 0)
            return 0;

        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            long position = Interlocked.Read(ref _position);

            if (position >= _length)
                return 0;

            Interlocked.Increment(ref _reads);

            long index = position / _options.ChunkSize;
            int offsetInChunk = (int)(position - index * _options.ChunkSize);

            var chunkTask = GetChunk(index, demand: true);
            SchedulePrefetch(index);

            byte[] chunk;

            if (chunkTask.IsCompletedSuccessfully)
            {
                chunk = chunkTask.Result;
            }
            else
            {
                var waited = Stopwatch.StartNew();

                try
                {
                    chunk = await chunkTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    // A failed or cancelled read-ahead: fetch it again on demand.
                    chunk = await GetChunk(index, demand: true, replaceFailed: true)
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                RecordWait(waited.Elapsed);
            }

            int count = Math.Min(destination.Length, chunk.Length - offsetInChunk);

            if (count <= 0)
                return 0;

            chunk.AsMemory(offsetInChunk, count).CopyTo(destination);
            Interlocked.Exchange(ref _position, position + count);
            Evict(index);
            return count;
        }
        finally
        {
            _readLock.Release();
        }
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
            Interlocked.Read(ref _retries));
    }

    private void RecordOpeningRequest(int bytes)
    {
        Interlocked.Increment(ref _requests);
        Interlocked.Add(ref _bytesFetched, bytes);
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

    private Task<byte[]> GetChunk(long index, bool demand, bool replaceFailed = false)
    {
        lock (_gate)
        {
            if (_chunks.TryGetValue(index, out var existing))
            {
                bool failed = existing.Task.IsFaulted || existing.Task.IsCanceled;

                if (!failed || !(replaceFailed || !demand))
                {
                    existing.LastUsed = ++_useCounter;
                    return existing.Task;
                }

                _chunks.Remove(index);
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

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
    }

    private void SchedulePrefetch(long index)
    {
        long lastChunk = (_length - 1) / _options.ChunkSize;

        for (long i = index + 1; i <= Math.Min(lastChunk, index + _options.ReadAheadChunks); i++)
        {
            if (_disposed)
                return;

            GetChunk(i, demand: false);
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
            long end = Math.Min(start + _options.ChunkSize, _length) - 1;
            int expected = (int)(end - start + 1);

            for (int attempt = 1; ; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_options.RequestTimeout);

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, _uri);
                    request.Headers.Range = new RangeHeaderValue(start, end);
                    Interlocked.Increment(ref _requests);

                    using var response = await _client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);

                    int status = (int)response.StatusCode;

                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        if (status >= 500 || status is 408 or 429)
                            throw new TransientFetchException($"HTTP {status} for chunk {index}.");

                        // 403 (expired/invalid presigned URL), 404, ...: do not retry.
                        throw new IOException($"Range request for chunk {index} returned HTTP {status}.");
                    }

                    if (response.Content.Headers.ContentRange?.From != start)
                        throw new IOException($"Unexpected Content-Range for chunk {index}.");

                    var data = await ReadExactlyAsync(response, expected, timeout.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _bytesFetched, data.Length);
                    return data;
                }
                catch (Exception ex) when (
                    attempt < _options.MaxAttempts &&
                    !cancellationToken.IsCancellationRequested &&
                    IsTransient(ex))
                {
                    Interlocked.Increment(ref _retries);
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    // Socket messages can name the host; keep only the category.
                    throw new IOException($"Network error fetching chunk {index} ({ex.HttpRequestError}).");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException($"Timed out fetching chunk {index}.");
                }
            }
        }
        finally
        {
            if (holdsSlot)
                _prefetchSlots.Release();
        }
    }

    private static bool IsTransient(Exception ex) =>
        ex is TransientFetchException or HttpRequestException or OperationCanceledException;

    private static async Task<byte[]> ReadExactlyAsync(
        HttpResponseMessage response,
        int expected,
        CancellationToken cancellationToken)
    {
        var data = new byte[expected];

        await using var body = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        int read = 0;

        while (read < expected)
        {
            int n = await body.ReadAsync(data.AsMemory(read), cancellationToken).ConfigureAwait(false);

            if (n == 0)
                break;

            read += n;
        }

        if (read != expected)
            throw new TransientFetchException($"Response ended early ({read}/{expected} bytes).");

        return data;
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

            lock (_gate)
                _chunks.Clear();
        }

        base.Dispose(disposing);
    }
}
