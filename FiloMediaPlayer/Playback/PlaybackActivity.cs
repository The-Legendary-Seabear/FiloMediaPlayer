namespace FiloMediaPlayer.Playback;

public enum PlaybackActivity
{
    Normal,
    Loading,
    Buffering,
    Reconnecting,
    Failed
}

// Decides what the playback page tells the user, from facts the page
// already has. No percentages: the only download figure Windows offers
// (DownloadProgress) was shown to be unreliable for these sources.
public static class PlaybackActivityEvaluator
{
    // A read-ahead read must wait this long before it is reported, so
    // ordinary chunk requests do not make the caption flicker.
    public static readonly TimeSpan StreamWaitThreshold = TimeSpan.FromSeconds(1);

    public static PlaybackActivity Evaluate(
        bool failed,
        bool loading,
        bool nativeBuffering,
        TimeSpan? streamWait,
        int streamConsecutiveFailures)
    {
        if (failed)
            return PlaybackActivity.Failed;

        // Before the new media has opened.
        if (loading)
            return PlaybackActivity.Loading;

        // The player is waiting on the read-ahead stream, which is retrying
        // after network errors.
        if (streamWait.HasValue && streamConsecutiveFailures > 0)
            return PlaybackActivity.Reconnecting;

        if (streamWait >= StreamWaitThreshold || nativeBuffering)
            return PlaybackActivity.Buffering;

        return PlaybackActivity.Normal;
    }

    public static string Caption(PlaybackActivity activity) => activity switch
    {
        PlaybackActivity.Loading => "LOADING…",
        PlaybackActivity.Buffering => "BUFFERING…",
        PlaybackActivity.Reconnecting => "RECONNECTING…",
        PlaybackActivity.Failed => "PLAYBACK FAILED",
        _ => "NOW PLAYING"
    };
}
