using System.Diagnostics;

namespace FiloMediaPlayer.Diagnostics;

// Platform-independent pieces of the playback diagnostics. They have no
// MAUI or WinRT dependencies so FiloMediaPlayer.Tests can compile and test
// them directly.

public enum BufferingCause
{
    // Before playback first reached the Playing state for this track.
    Initial,

    // Shortly after the app asked the player to seek.
    Seek,

    // Playback had started and no seek was requested: a real stall.
    Rebuffer
}

// A range of media *time* (not bytes) that the player reports as buffered.
public readonly record struct MediaTimeRange(TimeSpan Start, TimeSpan End);

public static class BufferedRangeMath
{
    // Ranges closer than this are treated as one contiguous range, and a
    // position this close to a range start counts as inside it.
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMilliseconds(250);

    // Seconds of contiguous buffered media from the playback position
    // onwards, computed from the player's buffered time ranges. This is
    // deliberately NOT derived from the download percentage: download
    // progress is a byte fraction of the file, and bytes do not map
    // linearly to playable seconds (variable bitrate, moov placement,
    // audio/video interleaving, data downloaded out of order).
    public static TimeSpan BufferedAhead(
        IEnumerable<MediaTimeRange> ranges,
        TimeSpan position,
        TimeSpan? tolerance = null)
    {
        var tol = tolerance ?? DefaultTolerance;

        foreach (var range in Merge(ranges, tol))
        {
            if (position >= range.Start - tol && position <= range.End)
                return range.End - (position > range.Start ? position : range.Start);
        }

        return TimeSpan.Zero;
    }

    // What MediaPlaybackSession.DownloadProgress claims is buffered ahead.
    // Per Microsoft's documentation the value is a fraction of the media
    // DURATION (0 = start, 1 = end) giving the position, after the current
    // playback position, up to which content is downloaded and buffered.
    // It is not a fraction of bytes. Returns null when it cannot be applied.
    public static TimeSpan? DownloadProgressAhead(
        double downloadProgress,
        TimeSpan duration,
        TimeSpan position)
    {
        if (!double.IsFinite(downloadProgress) || duration <= TimeSpan.Zero)
            return null;

        var bufferedTo = duration * Math.Clamp(downloadProgress, 0.0, 1.0);
        return bufferedTo > position ? bufferedTo - position : TimeSpan.Zero;
    }

    // Total seconds of media held in buffered ranges, after merging overlaps.
    public static TimeSpan TotalBuffered(
        IEnumerable<MediaTimeRange> ranges,
        TimeSpan? tolerance = null)
    {
        var total = TimeSpan.Zero;

        foreach (var range in Merge(ranges, tolerance ?? DefaultTolerance))
            total += range.End - range.Start;

        return total;
    }

    public static List<MediaTimeRange> Merge(
        IEnumerable<MediaTimeRange> ranges,
        TimeSpan tolerance)
    {
        var sorted = ranges
            .Where(r => r.End > r.Start)
            .OrderBy(r => r.Start)
            .ToList();

        var merged = new List<MediaTimeRange>();

        foreach (var range in sorted)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End + tolerance)
            {
                var last = merged[^1];
                merged[^1] = last with { End = range.End > last.End ? range.End : last.End };
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }
}

public readonly record struct BufferingSnapshot(
    int InitialCount,
    int SeekCount,
    int RebufferCount,
    TimeSpan InitialTime,
    TimeSpan SeekTime,
    TimeSpan RebufferTime,
    TimeSpan LongestRebuffer,
    TimeSpan? TimeToFirstPlay,
    TimeSpan SincePlaybackStarted,
    bool IsBuffering)
{
    // Share of wall-clock time since playback started that was spent in
    // unexplained stalls. 0 = never stalled.
    public double RebufferRatio =>
        SincePlaybackStarted > TimeSpan.Zero
            ? RebufferTime.TotalSeconds / SincePlaybackStarted.TotalSeconds
            : 0.0;
}

// Counts and times buffering periods for one track, split by cause, so a
// stall caused by a seek is not reported as a network stall.
public sealed class BufferingStats
{
    public static readonly TimeSpan SeekWindow = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly Func<TimeSpan> _clock;

    private TimeSpan _trackStartedAt;
    private TimeSpan? _playbackStartedAt;
    private TimeSpan? _lastSeekAt;
    private TimeSpan? _bufferingStartedAt;
    private BufferingCause _currentCause;

    private int _initialCount, _seekCount, _rebufferCount;
    private TimeSpan _initialTime, _seekTime, _rebufferTime, _longestRebuffer;

    public BufferingStats()
        : this(CreateStopwatchClock())
    {
    }

    // The clock is injectable so tests can control time.
    public BufferingStats(Func<TimeSpan> clock)
    {
        _clock = clock;
        _trackStartedAt = clock();
    }

    private static Func<TimeSpan> CreateStopwatchClock()
    {
        var stopwatch = Stopwatch.StartNew();
        return () => stopwatch.Elapsed;
    }

    public void NotePlaybackStarted()
    {
        lock (_gate)
            _playbackStartedAt ??= _clock();
    }

    public void NoteSeekRequested()
    {
        lock (_gate)
            _lastSeekAt = _clock();
    }

    public BufferingCause BufferingStarted()
    {
        lock (_gate)
        {
            var now = _clock();

            // A repeated start without an end: keep the first start time.
            if (_bufferingStartedAt != null)
                return _currentCause;

            _bufferingStartedAt = now;

            if (_playbackStartedAt == null)
                _currentCause = BufferingCause.Initial;
            else if (_lastSeekAt is { } seekAt && now - seekAt <= SeekWindow)
                _currentCause = BufferingCause.Seek;
            else
                _currentCause = BufferingCause.Rebuffer;

            switch (_currentCause)
            {
                case BufferingCause.Initial: _initialCount++; break;
                case BufferingCause.Seek: _seekCount++; break;
                default: _rebufferCount++; break;
            }

            return _currentCause;
        }
    }

    // Returns the length of the buffering period that just ended, or null
    // if no buffering period was open.
    public (BufferingCause Cause, TimeSpan Duration)? BufferingEnded()
    {
        lock (_gate)
        {
            if (_bufferingStartedAt is not { } startedAt)
                return null;

            var duration = _clock() - startedAt;
            _bufferingStartedAt = null;
            Accumulate(_currentCause, duration);
            return (_currentCause, duration);
        }
    }

    private void Accumulate(BufferingCause cause, TimeSpan duration)
    {
        switch (cause)
        {
            case BufferingCause.Initial:
                _initialTime += duration;
                break;
            case BufferingCause.Seek:
                _seekTime += duration;
                break;
            default:
                _rebufferTime += duration;
                if (duration > _longestRebuffer)
                    _longestRebuffer = duration;
                break;
        }
    }

    // Includes a buffering period that is still open.
    public BufferingSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = _clock();
            var initial = _initialTime;
            var seek = _seekTime;
            var rebuffer = _rebufferTime;
            var longest = _longestRebuffer;

            if (_bufferingStartedAt is { } startedAt)
            {
                var open = now - startedAt;

                switch (_currentCause)
                {
                    case BufferingCause.Initial: initial += open; break;
                    case BufferingCause.Seek: seek += open; break;
                    default:
                        rebuffer += open;
                        if (open > longest) longest = open;
                        break;
                }
            }

            return new BufferingSnapshot(
                _initialCount,
                _seekCount,
                _rebufferCount,
                initial,
                seek,
                rebuffer,
                longest,
                _playbackStartedAt - _trackStartedAt,
                _playbackStartedAt is { } started ? now - started : TimeSpan.Zero,
                _bufferingStartedAt != null);
        }
    }
}

// Opt-in switches for A/B testing. The behaviour-changing switches only
// work in Debug builds so they can never reach testers by accident.
public static class PlaybackDiagnosticFlags
{
    // Debug builds always log diagnostics. Release builds log only when
    // FILO_PLAYBACK_DIAGNOSTICS=1 (output goes to Trace, e.g. DebugView).
#if DEBUG
    public static bool Enabled => true;
#else
    public static bool Enabled { get; } = IsSet("FILO_PLAYBACK_DIAGNOSTICS");
#endif

    // A/B test: do not attach the normalization effect to the native player.
#if DEBUG
    public static bool DisableNormalizationEffect { get; } =
        IsSet("FILO_DIAG_DISABLE_NORMALIZATION_EFFECT");
#else
    public static bool DisableNormalizationEffect => false;
#endif

    // A/B test: reproduce the old leak by not releasing the player when the
    // playback page is removed.
#if DEBUG
    public static bool SkipPlayerCleanup { get; } =
        IsSet("FILO_DIAG_SKIP_PLAYER_CLEANUP");
#else
    public static bool SkipPlayerCleanup => false;
#endif

    // Experiment B: download the whole video to a temporary file first and
    // play that file through the same MediaElement. Isolates the remote
    // delivery path from decoding and rendering.
#if DEBUG
    public static bool PlayFromLocalCache { get; } =
        IsSet("FILO_DIAG_PLAY_FROM_LOCAL_CACHE");
#else
    public static bool PlayFromLocalCache => false;
#endif

    // Experiment C: stream the same URL through Filo's own read-ahead HTTP
    // stream instead of Windows' built-in HTTP media source.
#if DEBUG
    public static bool PlayViaReadAheadStream { get; } =
        IsSet("FILO_DIAG_PLAY_VIA_READAHEAD_STREAM");
#else
    public static bool PlayViaReadAheadStream => false;
#endif

    public static bool IsSet(string name, Func<string, string?>? read = null)
    {
        string? value = (read ?? Environment.GetEnvironmentVariable)(name);

        return value is not null &&
               (value == "1" ||
                value.Equals("true", StringComparison.OrdinalIgnoreCase));
    }
}
