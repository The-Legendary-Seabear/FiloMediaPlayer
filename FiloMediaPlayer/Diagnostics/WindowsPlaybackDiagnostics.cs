#if WINDOWS
using System.Diagnostics;
using System.Net.NetworkInformation;
using Windows.Media.Playback;

namespace FiloMediaPlayer.Diagnostics;

// Instruments the native Windows MediaPlayer behind MediaElement so that
// buffering on remote media can be attributed to a cause.
//
// It reports these separately and never mixes them up:
//   - downloadProgress: MediaPlaybackSession.DownloadProgress. Per
//     Microsoft's documentation this is a fraction of the media DURATION
//     (0 = start, 1 = end) marking the position, after the playback
//     position, up to which content is downloaded and buffered. It is not
//     a byte fraction. "claimsAhead" is that position minus the playhead.
//   - bufferedAhead: seconds of media in the buffered time range that
//     contains the playback position (MediaPlaybackSession.GetBufferedRanges).
//     When the two disagree, the log shows both rather than picking one.
//   - nicRx: receive rate of all network adapters (system-wide, all apps),
//     to tell "no data arriving" from "data arriving but not playable".
//   - Buffering periods: BufferingStarted/BufferingEnded, classified as
//     initial, seek-induced or rebuffer (a real stall).
//
// It also tracks every native player it has seen, so it can report
// whether players from earlier playback pages are still alive and
// downloading (resource leak check).
//
// Never logs playback URLs, query strings, or tokens.
public sealed class WindowsPlaybackDiagnostics : IDisposable
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(5);

    private static readonly object RegistryGate = new();
    private static readonly List<(int PageId, WeakReference<MediaPlayer> Player)> Registry = new();
    private static int _nextPageId;
    private static int _pagesCreated;
    private static int _pagesReleased;

    private readonly object _gate = new();
    private readonly int _pageId;
    private MediaPlayer? _player;
    private MediaPlaybackSession? _session;
    private Timer? _sampleTimer;
    private BufferingStats _stats = new();
    private string _trackLabel = "(none)";
    private bool _trackInfoLogged;
    private bool _disposed;

    // Silent stalls: the player reports Playing but the position does not
    // move. Windows' HTTP source was observed doing this after a dropped
    // connection, with little or no Buffering reported.
    private TimeSpan? _lastSamplePosition;
    private long _lastSampleTimestamp;
    private int _silentStalls;

    // Optional extra text for sample lines (e.g. read-ahead stream stats).
    public Func<string?>? ExtraSampleInfo { get; set; }

    public WindowsPlaybackDiagnostics()
    {
        _pageId = Interlocked.Increment(ref _nextPageId);
        Interlocked.Increment(ref _pagesCreated);
    }

    public int PageId => _pageId;

    public static void Log(string message)
    {
        if (PlaybackDiagnosticFlags.Enabled)
            Trace.WriteLine($"[PlaybackDiag {DateTime.Now:HH:mm:ss.fff}] {message}");
    }

    private void LogPage(string message) => Log($"page#{_pageId} {message}");

    // Safe to call repeatedly; re-attaches only if the native player changed.
    public void Attach(MediaPlayer player)
    {
        if (!PlaybackDiagnosticFlags.Enabled)
            return;

        lock (_gate)
        {
            if (_disposed || ReferenceEquals(player, _player))
                return;

            DetachSession();

            _player = player;
            _session = player.PlaybackSession;

            _session.BufferingStarted += OnBufferingStarted;
            _session.BufferingEnded += OnBufferingEnded;
            _session.PlaybackStateChanged += OnPlaybackStateChanged;
            _session.DownloadProgressChanged += OnDownloadProgressChanged;
            _session.SeekCompleted += OnSeekCompleted;

            player.MediaEnded += OnNativeMediaEnded;
            player.MediaFailed += OnNativeMediaFailed;

            _sampleTimer ??= new Timer(_ => Sample(), null, SampleInterval, SampleInterval);
        }

        lock (RegistryGate)
            Registry.Add((_pageId, new WeakReference<MediaPlayer>(player)));

        LogPage("attached to native MediaPlayer");
    }

    // Call when a new source is about to be assigned to the player.
    public void BeginTrack(
        int mediaFileId,
        string? contentType,
        string? playbackUrl,
        string? sourceLabel = null)
    {
        if (!PlaybackDiagnosticFlags.Enabled)
            return;

        string kind = contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true
            ? "video"
            : contentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
                ? "audio"
                : "unknown";

        // Only the scheme is logged; the URL itself is a credential.
        string origin = sourceLabel ?? (Uri.TryCreate(playbackUrl, UriKind.Absolute, out var uri)
            ? (uri.IsFile ? "local file" : $"remote {uri.Scheme} via MediaElement URL source")
            : "unparseable source");

        string previousSummary;

        lock (_gate)
        {
            previousSummary = _trackLabel == "(none)" ? string.Empty : FormatSummary();
            _trackLabel = $"media {mediaFileId} ({kind}, {contentType ?? "?"}, {origin})";
            _stats = new BufferingStats();
            _trackInfoLogged = false;
            _lastSamplePosition = null;
            _silentStalls = 0;
        }

        Interlocked.Exchange(ref _lastDownloadDecile, -1);

        if (previousSummary.Length > 0)
            LogPage($"SUMMARY (track replaced) {previousSummary}");

        LogPage($"begin track {_trackLabel}; " +
                $"normalization effect {(PlaybackDiagnosticFlags.DisableNormalizationEffect ? "DISABLED by FILO_DIAG_DISABLE_NORMALIZATION_EFFECT" : "enabled")}");

        LogLeakCheck();
    }

    public void NoteSeekRequested()
    {
        lock (_gate)
            _stats.NoteSeekRequested();
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession session, object args)
    {
        var state = SafeGet(() => session.PlaybackState, MediaPlaybackState.None);

        bool logTrackInfo = false;

        if (state == MediaPlaybackState.Playing)
        {
            lock (_gate)
            {
                _stats.NotePlaybackStarted();
                logTrackInfo = !_trackInfoLogged;
                _trackInfoLogged = true;
            }
        }

        LogPage($"state -> {state} at {FormatTime(SafeGet(() => session.Position, TimeSpan.Zero))}");

        if (logTrackInfo)
            LogTrackInfo(session);
    }

    // Once per track: what the native player is actually playing.
    private void LogTrackInfo(MediaPlaybackSession session)
    {
        uint width = SafeGet(() => session.NaturalVideoWidth, 0u);
        uint height = SafeGet(() => session.NaturalVideoHeight, 0u);
        object? source = SafeGet(() => (object?)_player?.Source, null);

        // TotalDownloadProgress (a byte proportion of the whole item) only
        // exists when the source is a MediaPlaybackItem.
        string total = source is MediaPlaybackItem item
            ? $" totalDownloadProgress={SafeGet(() => item.TotalDownloadProgress, double.NaN):P1} (bytes of whole item)"
            : string.Empty;

        LogPage($"track info: video={width}x{height} " +
                $"nativeSource={source?.GetType().Name ?? "null"}{total}");
    }

    private void OnBufferingStarted(MediaPlaybackSession session, object args)
    {
        BufferingCause cause;

        lock (_gate)
            cause = _stats.BufferingStarted();

        // Windows 10 2004+ also says whether it thinks this interrupts playback.
        string native = args is MediaPlaybackSessionBufferingStartedEventArgs started
            ? $" nativeInterruption={SafeGet(() => (bool?)started.IsPlaybackInterruption, null)}"
            : string.Empty;

        LogPage($"BUFFERING START cause={cause}{native} {DescribeBuffer(session)}");
    }

    private void OnBufferingEnded(MediaPlaybackSession session, object args)
    {
        (BufferingCause Cause, TimeSpan Duration)? ended;

        lock (_gate)
            ended = _stats.BufferingEnded();

        string length = ended is { } e
            ? $"cause={e.Cause} lasted {e.Duration.TotalSeconds:F2}s"
            : "(no matching start)";

        LogPage($"BUFFERING END {length} {DescribeBuffer(session)}");
    }

    private void OnNativeMediaEnded(MediaPlayer sender, object args)
    {
        LogPage($"native MediaEnded on {(MainThread.IsMainThread ? "the UI thread" : "a worker thread")} " +
                $"(thread {Environment.CurrentManagedThreadId})");
    }

    private void OnNativeMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        LogPage($"native MediaFailed error={args.Error} " +
                $"HRESULT=0x{SafeGet(() => args.ExtendedErrorCode?.HResult ?? 0, 0):X8} " +
                $"message={SafeGet(() => args.ErrorMessage, "")}");
    }

    // Seeks from the native transport controls bypass the page, so they are
    // only visible here. A stall logged right before this line was most
    // likely caused by that seek, even if classified as a rebuffer.
    private void OnSeekCompleted(MediaPlaybackSession session, object args)
    {
        LogPage($"seek completed {DescribeBuffer(session)}");
    }

    // Logged only at 10% steps to keep the output readable.
    private int _lastDownloadDecile = -1;

    private void OnDownloadProgressChanged(MediaPlaybackSession session, object args)
    {
        double progress = SafeGet(() => session.DownloadProgress, double.NaN);

        if (!double.IsFinite(progress))
            return;

        int decile = (int)Math.Floor(progress * 10);

        if (Interlocked.Exchange(ref _lastDownloadDecile, decile) != decile)
            LogPage($"downloadProgress {progress:P0} of duration (player reports content buffered up to this point)");
    }

    private void Sample()
    {
        MediaPlaybackSession? session;

        lock (_gate)
        {
            if (_disposed)
                return;

            session = _session;
        }

        if (session == null)
            return;

        SampleNetwork();

        var state = SafeGet(() => session.PlaybackState, MediaPlaybackState.None);
        var position = SafeGet(() => session.Position, TimeSpan.Zero);
        long now = Stopwatch.GetTimestamp();
        string? silentStall = null;

        lock (_gate)
        {
            if (state == MediaPlaybackState.Playing &&
                _lastSamplePosition is { } previous)
            {
                double elapsed = Stopwatch.GetElapsedTime(_lastSampleTimestamp, now).TotalSeconds;
                double advanced = (position - previous).TotalSeconds;

                if (elapsed >= 4 && advanced >= 0 && advanced < 0.5)
                {
                    _silentStalls++;
                    silentStall = $"SILENT STALL #{_silentStalls}: state is Playing but position moved " +
                                  $"{advanced:F2}s in {elapsed:F1}s";
                }
            }

            _lastSamplePosition = state == MediaPlaybackState.Playing ? position : null;
            _lastSampleTimestamp = now;
        }

        if (silentStall != null)
            LogPage($"{silentStall} {DescribeBuffer(session)}");

        if (state is not (MediaPlaybackState.Playing or MediaPlaybackState.Buffering))
            return;

        string extra = SafeGet(() => ExtraSampleInfo?.Invoke(), null) is { Length: > 0 } info
            ? $" | {info}"
            : string.Empty;

        LogPage($"sample state={state} {DescribeBuffer(session)} | {FormatSummary()}{extra}");
    }

    private static string DescribeBuffer(MediaPlaybackSession session)
    {
        var position = SafeGet(() => session.Position, TimeSpan.Zero);
        var duration = SafeGet(() => session.NaturalDuration, TimeSpan.Zero);
        double download = SafeGet(() => session.DownloadProgress, double.NaN);
        double bufferingProgress = SafeGet(() => session.BufferingProgress, double.NaN);

        var ranges = SafeGet(
            () => session.GetBufferedRanges()
                .Select(r => new MediaTimeRange(r.Start, r.End))
                .ToList(),
            new List<MediaTimeRange>());

        var ahead = BufferedRangeMath.BufferedAhead(ranges, position);
        var total = BufferedRangeMath.TotalBuffered(ranges);
        int rangeCount = BufferedRangeMath.Merge(ranges, BufferedRangeMath.DefaultTolerance).Count;
        var claimsAhead = BufferedRangeMath.DownloadProgressAhead(download, duration, position);

        return $"pos={FormatTime(position)}/{FormatTime(duration)} " +
               $"bufferedAhead={ahead.TotalSeconds:F1}s " +
               $"bufferedTotal={total.TotalSeconds:F1}s in {rangeCount} range(s) " +
               $"downloadProgress={(double.IsFinite(download) ? download.ToString("P1") : "n/a")} " +
               $"claimsAhead={(claimsAhead is { } c ? $"{c.TotalSeconds:F1}s" : "n/a")} " +
               $"rebufferFill={(double.IsFinite(bufferingProgress) ? bufferingProgress.ToString("P0") : "n/a")} " +
               $"nicRx={FormatNic()}";
    }

    // System-wide receive rate over the last sample interval.
    private static readonly object NicGate = new();
    private static long _lastNicBytes = -1;
    private static long _lastNicTimestamp;
    private static double _lastNicMbps = double.NaN;

    private static void SampleNetwork()
    {
        long bytes = SafeGet(() => NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Sum(n => n.GetIPStatistics().BytesReceived), -1L);

        if (bytes < 0)
            return;

        long now = Stopwatch.GetTimestamp();

        lock (NicGate)
        {
            if (_lastNicBytes >= 0 && bytes >= _lastNicBytes)
            {
                double seconds = Stopwatch.GetElapsedTime(_lastNicTimestamp, now).TotalSeconds;

                if (seconds > 0)
                    _lastNicMbps = (bytes - _lastNicBytes) * 8 / seconds / 1e6;
            }

            _lastNicBytes = bytes;
            _lastNicTimestamp = now;
        }
    }

    private static string FormatNic()
    {
        lock (NicGate)
            return double.IsFinite(_lastNicMbps) ? $"{_lastNicMbps:F1}Mbps(all apps, last 5s)" : "n/a";
    }

    private string FormatSummary()
    {
        BufferingSnapshot s;
        string label;
        int silentStalls;

        lock (_gate)
        {
            s = _stats.Snapshot();
            label = _trackLabel;
            silentStalls = _silentStalls;
        }

        return $"{label}: " +
               $"timeToFirstPlay={(s.TimeToFirstPlay is { } t ? $"{t.TotalSeconds:F2}s" : "not yet")} " +
               $"initial={s.InitialCount}x/{s.InitialTime.TotalSeconds:F1}s " +
               $"seek={s.SeekCount}x/{s.SeekTime.TotalSeconds:F1}s " +
               $"REBUFFER={s.RebufferCount}x/{s.RebufferTime.TotalSeconds:F1}s " +
               $"(longest {s.LongestRebuffer.TotalSeconds:F1}s, " +
               $"{s.RebufferRatio:P1} of {s.SincePlaybackStarted.TotalSeconds:F0}s since first play) " +
               $"silentStalls={silentStalls}" +
               (s.IsBuffering ? " [buffering now]" : string.Empty);
    }

    // Reports native players owned by other (earlier) playback pages that
    // are still alive, and whether they are still playing or downloading.
    private void LogLeakCheck()
    {
        List<(int PageId, MediaPlayer Player)> others = new();

        lock (RegistryGate)
        {
            Registry.RemoveAll(entry => !entry.Player.TryGetTarget(out _));

            foreach (var (pageId, weak) in Registry)
            {
                if (pageId != _pageId && weak.TryGetTarget(out var player))
                    others.Add((pageId, player));
            }
        }

        int active = 0;
        var details = new List<string>();

        foreach (var (pageId, player) in others)
        {
            string detail = SafeGet(() =>
            {
                var session = player.PlaybackSession;
                var state = session.PlaybackState;
                bool hasSource = player.Source != null;

                if (hasSource && state is MediaPlaybackState.Playing
                    or MediaPlaybackState.Buffering
                    or MediaPlaybackState.Opening)
                {
                    active++;
                }

                return $"page#{pageId}: state={state} hasSource={hasSource} " +
                       $"download={session.DownloadProgress:P0}";
            }, $"page#{pageId}: disposed/unreachable");

            details.Add(detail);
        }

        LogPage($"LEAK CHECK pages created={Volatile.Read(ref _pagesCreated)} " +
                $"released={Volatile.Read(ref _pagesReleased)}; " +
                $"other native players alive={others.Count}, still active={active}" +
                (details.Count > 0 ? " -> " + string.Join("; ", details) : string.Empty));
    }

    // Logs the final summary and detaches. Idempotent.
    public void Dispose()
    {
        string summary;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            // Monitor is re-entrant, so FormatSummary can take _gate again here.
            summary = _trackLabel == "(none)" ? string.Empty : FormatSummary();

            _sampleTimer?.Dispose();
            _sampleTimer = null;
            DetachSession();

            if (_player != null)
            {
                var player = _player;

                lock (RegistryGate)
                {
                    Registry.RemoveAll(entry =>
                        !entry.Player.TryGetTarget(out var p) || ReferenceEquals(p, player));
                }
            }

            _player = null;
        }

        Interlocked.Increment(ref _pagesReleased);

        if (summary.Length > 0)
            LogPage($"SUMMARY (page released) {summary}");

        LogPage("diagnostics released");
    }

    private void DetachSession()
    {
        if (_player != null)
        {
            try
            {
                _player.MediaEnded -= OnNativeMediaEnded;
                _player.MediaFailed -= OnNativeMediaFailed;
            }
            catch (Exception ex)
            {
                Log($"detach player events failed: {ex.GetType().Name}");
            }
        }

        if (_session == null)
            return;

        try
        {
            _session.BufferingStarted -= OnBufferingStarted;
            _session.BufferingEnded -= OnBufferingEnded;
            _session.PlaybackStateChanged -= OnPlaybackStateChanged;
            _session.DownloadProgressChanged -= OnDownloadProgressChanged;
            _session.SeekCompleted -= OnSeekCompleted;
        }
        catch (Exception ex)
        {
            Log($"detach failed: {ex.GetType().Name}");
        }

        _session = null;
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.f") : t.ToString(@"m\:ss\.f");

    private static T SafeGet<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch
        {
            // The native player may already be closed or disposed.
            return fallback;
        }
    }
}
#endif
