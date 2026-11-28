using FiloMediaPlayer.Diagnostics;

namespace FiloMediaPlayer.Tests;

public class BufferedRangeMathTests
{
    private static MediaTimeRange R(double start, double end) =>
        new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void BufferedAhead_UsesTheRangeContainingThePosition()
    {
        var ranges = new[] { R(0, 30), R(60, 90) };

        Assert.Equal(S(20), BufferedRangeMath.BufferedAhead(ranges, S(10)));
        Assert.Equal(S(15), BufferedRangeMath.BufferedAhead(ranges, S(75)));
    }

    [Fact]
    public void BufferedAhead_IsZeroInAGap()
    {
        var ranges = new[] { R(0, 30), R(60, 90) };

        Assert.Equal(TimeSpan.Zero, BufferedRangeMath.BufferedAhead(ranges, S(45)));
    }

    [Fact]
    public void BufferedAhead_IsZeroWithNoRanges()
    {
        Assert.Equal(TimeSpan.Zero, BufferedRangeMath.BufferedAhead(Array.Empty<MediaTimeRange>(), S(5)));
    }

    [Fact]
    public void BufferedAhead_MergesAdjacentAndUnsortedRanges()
    {
        // 10-20 and 20.1-40 are within the 250 ms tolerance: one range.
        var ranges = new[] { R(20.1, 40), R(10, 20), R(0, 5) };

        Assert.Equal(S(28), BufferedRangeMath.BufferedAhead(ranges, S(12)));
    }

    [Fact]
    public void BufferedAhead_PositionJustBeforeRangeStartCountsFromStart()
    {
        var ranges = new[] { R(10, 20) };

        // 0.1 s before the start is within tolerance (e.g. right after a seek).
        Assert.Equal(S(10), BufferedRangeMath.BufferedAhead(ranges, S(9.9)));
    }

    [Fact]
    public void TotalBuffered_DoesNotDoubleCountOverlaps()
    {
        var ranges = new[] { R(0, 30), R(20, 40), R(100, 110) };

        Assert.Equal(S(50), BufferedRangeMath.TotalBuffered(ranges));
    }

    [Fact]
    public void Merge_IgnoresEmptyAndInvertedRanges()
    {
        var merged = BufferedRangeMath.Merge(
            new[] { R(5, 5), R(10, 2), R(1, 3) },
            TimeSpan.Zero);

        Assert.Single(merged);
        Assert.Equal(R(1, 3), merged[0]);
    }
}

public class BufferingStatsTests
{
    private TimeSpan _now = TimeSpan.Zero;

    private BufferingStats Create() => new(() => _now);

    private void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    [Fact]
    public void BufferingBeforeFirstPlay_IsInitial()
    {
        var stats = Create();

        Assert.Equal(BufferingCause.Initial, stats.BufferingStarted());
        Advance(2);
        var ended = stats.BufferingEnded();

        Assert.Equal(BufferingCause.Initial, ended!.Value.Cause);
        Assert.Equal(TimeSpan.FromSeconds(2), ended.Value.Duration);

        var snapshot = stats.Snapshot();
        Assert.Equal(1, snapshot.InitialCount);
        Assert.Equal(0, snapshot.RebufferCount);
    }

    [Fact]
    public void BufferingShortlyAfterSeek_IsSeek()
    {
        var stats = Create();
        stats.NotePlaybackStarted();
        Advance(10);

        stats.NoteSeekRequested();
        Advance(0.5);

        Assert.Equal(BufferingCause.Seek, stats.BufferingStarted());
        Advance(1);
        stats.BufferingEnded();

        var snapshot = stats.Snapshot();
        Assert.Equal(1, snapshot.SeekCount);
        Assert.Equal(0, snapshot.RebufferCount);
        Assert.Equal(TimeSpan.Zero, snapshot.RebufferTime);
    }

    [Fact]
    public void BufferingLongAfterSeek_IsRebuffer()
    {
        var stats = Create();
        stats.NotePlaybackStarted();
        stats.NoteSeekRequested();
        Advance(BufferingStats.SeekWindow.TotalSeconds + 1);

        Assert.Equal(BufferingCause.Rebuffer, stats.BufferingStarted());
    }

    [Fact]
    public void Rebuffers_AccumulateCountTotalLongestAndRatio()
    {
        var stats = Create();
        Advance(1.5); // time to first play
        stats.NotePlaybackStarted();

        Advance(10);
        stats.BufferingStarted();
        Advance(3);
        stats.BufferingEnded();

        Advance(10);
        stats.BufferingStarted();
        Advance(7);
        stats.BufferingEnded();

        var s = stats.Snapshot();

        Assert.Equal(2, s.RebufferCount);
        Assert.Equal(TimeSpan.FromSeconds(10), s.RebufferTime);
        Assert.Equal(TimeSpan.FromSeconds(7), s.LongestRebuffer);
        Assert.Equal(TimeSpan.FromSeconds(1.5), s.TimeToFirstPlay);
        Assert.Equal(TimeSpan.FromSeconds(30), s.SincePlaybackStarted);
        Assert.Equal(10.0 / 30.0, s.RebufferRatio, 6);
        Assert.False(s.IsBuffering);
    }

    [Fact]
    public void Snapshot_IncludesOpenStall()
    {
        var stats = Create();
        stats.NotePlaybackStarted();
        Advance(5);
        stats.BufferingStarted();
        Advance(4);

        var s = stats.Snapshot();

        Assert.True(s.IsBuffering);
        Assert.Equal(TimeSpan.FromSeconds(4), s.RebufferTime);
        Assert.Equal(TimeSpan.FromSeconds(4), s.LongestRebuffer);
    }

    [Fact]
    public void RepeatedStartWithoutEnd_CountsOnce()
    {
        var stats = Create();
        stats.NotePlaybackStarted();
        stats.BufferingStarted();
        Advance(1);
        stats.BufferingStarted();
        Advance(1);
        stats.BufferingEnded();

        var s = stats.Snapshot();
        Assert.Equal(1, s.RebufferCount);
        Assert.Equal(TimeSpan.FromSeconds(2), s.RebufferTime);
    }

    [Fact]
    public void EndWithoutStart_ReturnsNull()
    {
        Assert.Null(Create().BufferingEnded());
    }

    [Fact]
    public void TimeToFirstPlay_IsNullBeforePlayback()
    {
        Assert.Null(Create().Snapshot().TimeToFirstPlay);
    }
}

public class PlaybackDiagnosticFlagsTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("0", false)]
    [InlineData("yes", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSet_AcceptsOnlyExplicitOptIn(string? value, bool expected)
    {
        Assert.Equal(expected, PlaybackDiagnosticFlags.IsSet("X", _ => value));
    }
}
