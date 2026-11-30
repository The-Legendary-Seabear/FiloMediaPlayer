namespace FiloMediaPlayer.Playback;

public readonly record struct StreamOpenResult(HttpReadAheadStream? Stream, string? FallbackReason)
{
    public bool UseNativeUrl => Stream is null;
}

// Owns the read-ahead streams used for remote video on one playback page.
//
// - OpenAsync opens a stream for a new track and cancels any open that is
//   still in progress (rapid Next/Previous), so an older track can never
//   deliver its stream after a newer one.
// - Activate records which stream the player was given (null for a URL or
//   file source) and retires the previous one at once: its read-ahead and
//   cache are dropped so it stops using the network and memory.
// - ReleaseRetired disposes retired streams once the player has opened (or
//   failed) the new source and can no longer read them.
// - Dispose cancels everything; it is called when the page is removed.
//
// Fallback policy for OpenAsync:
// - access denied / not found: thrown, never silently replaced by another path;
// - cancelled (superseded or disposed): OperationCanceledException;
// - anything else (no range support, unexpected response, network errors
//   that outlasted the retries): the caller should use the native URL.
//
// Plain .NET with no platform APIs, so it compiles on every platform; the
// page only uses it on Windows.
public sealed class RemoteVideoStreamManager : IDisposable
{
    // Shared by all pages: pooled connections, no default headers (the
    // presigned URL is the only credential S3 needs; the API's bearer token
    // must never be sent to S3).
    private static readonly Lazy<HttpClient> SharedClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 6,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = System.Net.DecompressionMethods.None
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    });

    private const int MaxRetiredStreams = 2;

    private readonly HttpClient _client;
    private readonly HttpReadAheadStreamOptions? _options;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly List<HttpReadAheadStream> _retired = new();

    private CancellationTokenSource? _openCts;
    private HttpReadAheadStream? _current;
    private bool _disposed;

    public RemoteVideoStreamManager(
        HttpClient? client = null,
        HttpReadAheadStreamOptions? options = null,
        Action<string>? log = null)
    {
        _client = client ?? SharedClient.Value;
        _options = options;
        _log = log;
    }

    // Remote video over http(s). Audio and local files keep their existing
    // playback path.
    public static bool IsCandidate(string? contentType, string? playbackUrl) =>
        contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true &&
        Uri.TryCreate(playbackUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public HttpReadAheadStream? Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    public int RetiredCount
    {
        get
        {
            lock (_gate)
                return _retired.Count;
        }
    }

    public async Task<StreamOpenResult> OpenAsync(
        Uri uri,
        Func<CancellationToken, Task<Uri?>>? urlRefresher = null)
    {
        CancellationTokenSource cts;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelPendingOpenLocked();
            cts = _openCts = new CancellationTokenSource();
        }

        try
        {
            var stream = await HttpReadAheadStream
                .OpenAsync(_client, uri, _options, cts.Token, urlRefresher)
                .ConfigureAwait(false);

            lock (_gate)
            {
                // Superseded or disposed while the first bytes arrived.
                if (cts.IsCancellationRequested || _disposed)
                {
                    stream.Dispose();
                    throw new OperationCanceledException(cts.Token);
                }
            }

            return new StreamOpenResult(stream, null);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw;
        }
        catch (RemoteMediaException ex) when (ex.Kind is RemoteMediaFailure.AccessDenied or RemoteMediaFailure.NotFound)
        {
            _log?.Invoke($"read-ahead stream refused ({ex.Kind}); not falling back");
            throw;
        }
        catch (Exception ex)
        {
            string reason = ex is RemoteMediaException remote ? remote.Kind.ToString() : ex.GetType().Name;
            _log?.Invoke($"read-ahead stream unavailable ({reason}); using the native URL");
            return new StreamOpenResult(null, reason);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_openCts, cts))
                    _openCts = null;
            }

            cts.Dispose();
        }
    }

    // A load for a track that does not use a stream has started.
    public void CancelPendingOpen()
    {
        lock (_gate)
            CancelPendingOpenLocked();
    }

    // The player has been given a new source: `stream`, or null for a URL
    // or file. The previous stream stops downloading immediately.
    public void Activate(HttpReadAheadStream? stream)
    {
        HttpReadAheadStream? toDispose = null;

        lock (_gate)
        {
            if (_disposed)
            {
                stream?.Dispose();
                return;
            }

            var previous = _current;
            _current = stream;

            if (previous is null || ReferenceEquals(previous, stream))
                return;

            previous.Retire();
            _retired.Add(previous);

            if (_retired.Count > MaxRetiredStreams)
            {
                toDispose = _retired[0];
                _retired.RemoveAt(0);
            }
        }

        toDispose?.Dispose();
    }

    // The player has opened or failed the current source, so it no longer
    // reads any retired stream.
    public void ReleaseRetired()
    {
        List<HttpReadAheadStream> streams;

        lock (_gate)
        {
            streams = _retired.ToList();
            _retired.Clear();
        }

        foreach (var stream in streams)
            stream.Dispose();
    }

    public void Dispose()
    {
        List<HttpReadAheadStream> streams;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            CancelPendingOpenLocked();

            streams = _retired.ToList();
            _retired.Clear();

            if (_current != null)
                streams.Add(_current);

            _current = null;
        }

        foreach (var stream in streams)
            stream.Dispose();
    }

    private void CancelPendingOpenLocked()
    {
        if (_openCts is null)
            return;

        try
        {
            _openCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _openCts = null;
    }
}
