#if DEBUG
using System.Diagnostics;
using CommunityToolkit.Maui.Views;

namespace FiloMediaPlayer.Diagnostics;

// Debug-only, opt-in experiment that plays the SAME S3 video from a local
// copy while keeping the same MediaElement, page, normalization effect and
// diagnostics:
//
//   FILO_DIAG_PLAY_FROM_LOCAL_CACHE=1   download fully, then play the file
//
// (The read-ahead stream that used to be experiment C is now the default
// on Windows; FILO_DIAG_FORCE_NATIVE_URL=1 restores the old URL path for
// comparison and is handled by the playback page.)
//
// Only video/* items on http(s) URLs are affected; audio is untouched.
internal sealed class DiagnosticSourceExperiment : IDisposable
{
    // Separate from FiloApiService: no API bearer token is ever sent to S3.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 6,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = System.Net.DecompressionMethods.None
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static int _purgedThisRun;

    // Files of sources the player has been told to stop using. They are
    // deleted once the player has opened something else (or the page goes).
    private readonly List<Action> _retired = new();
    private Action? _currentCleanup;

    public static bool Enabled => PlaybackDiagnosticFlags.PlayFromLocalCache;

    public string? CurrentLabel { get; private set; }

    private static void Log(string message) =>
        Trace.WriteLine($"[PlaybackDiag {DateTime.Now:HH:mm:ss.fff}] {message}");

    // Returns the local-copy source, or null to use the normal path.
    public async Task<MediaSource?> PrepareAsync(
        string? contentType,
        string playbackUrl,
        CancellationToken cancellationToken)
    {
        RetireCurrent();

        if (!Enabled ||
            contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true ||
            !Uri.TryCreate(playbackUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            var cache = new DiagnosticMediaCache(Client, DiagnosticMediaCache.DefaultRoot, Log);

            if (Interlocked.Exchange(ref _purgedThisRun, 1) == 0)
                Log($"diagnostic cache: removed {cache.PurgeStaleFiles()} stale file(s)");

            Log("EXPERIMENT B: downloading the complete file before playback");

            var result = await cache.DownloadAsync(uri, contentType, cancellationToken);
            string path = result.Path;

            _currentCleanup = () => DeleteWithRetry(path);
            CurrentLabel = "EXPERIMENT B: local cached copy";
            return MediaSource.FromFile(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Exception messages from the HTTP stack can contain the host or
            // URL; remove them before logging.
            Log($"EXPERIMENT FAILED ({ex.GetType().Name}: {Redact(ex.Message, uri)}); using the normal path");
            CurrentLabel = null;
            return null;
        }
    }

    // The player has opened a different source, so retired files are unused.
    public void ReleaseRetired()
    {
        foreach (var cleanup in _retired)
        {
            try
            {
                cleanup();
            }
            catch (Exception ex)
            {
                Log($"experiment cleanup failed: {ex.GetType().Name}");
            }
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        RetireCurrent();
        ReleaseRetired();
    }

    private void RetireCurrent()
    {
        if (_currentCleanup != null)
            _retired.Add(_currentCleanup);

        _currentCleanup = null;
        CurrentLabel = null;
    }

    // The player may hold the file open briefly after its source changes.
    private static void DeleteWithRetry(string path)
    {
        if (DiagnosticMediaCache.TryDelete(path))
            return;

        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));

                if (DiagnosticMediaCache.TryDelete(path))
                    return;
            }

            Log("diagnostic cache file still in use; it will be removed on the next run");
        });
    }

    internal static string Redact(string message, Uri uri)
    {
        foreach (var secret in new[] { uri.OriginalString, uri.AbsoluteUri, uri.Query, uri.Host, uri.AbsolutePath })
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                message = message.Replace(secret, "<redacted>", StringComparison.OrdinalIgnoreCase);
        }

        return message;
    }
}
#endif
