namespace FiloMediaPlayer.Playback;

// Runs automatic track advancement (after MediaEnded) safely.
//
// Windows raises MediaEnded on a Media Foundation worker thread, never on
// the UI thread. Advancing from there touched MAUI controls off the UI
// thread (COMException 0x8001010E, RPC_E_WRONG_THREAD) and mutated the
// playlist state concurrently with the Next/Previous buttons.
//
// This class hands the advance to the UI thread and drops ends that must
// not advance:
//   - stale: a different source was assigned after this one ended;
//   - overlapping: another load (Next, Previous, loop) is already in
//     progress and will replace the source;
//   - duplicate: this source's end was already handled.
//
// The page calls BeginLoad/EndLoad around every track load and
// SourceAssigned when it gives the player a new source, all on the UI thread.
public sealed class AutoAdvanceCoordinator
{
    private readonly Action<Func<Task>> _runOnUiThread;
    private readonly Action<string>? _log;

    private int _sourceGeneration;
    private int _handledGeneration = -1;
    private int _loadsInFlight;

    public AutoAdvanceCoordinator(Action<Func<Task>> runOnUiThread, Action<string>? log = null)
    {
        _runOnUiThread = runOnUiThread ?? throw new ArgumentNullException(nameof(runOnUiThread));
        _log = log;
    }

    public int SourceGeneration => Volatile.Read(ref _sourceGeneration);

    public bool IsLoadInProgress => Volatile.Read(ref _loadsInFlight) > 0;

    public void BeginLoad() => Interlocked.Increment(ref _loadsInFlight);

    public void EndLoad() => Interlocked.Decrement(ref _loadsInFlight);

    public void SourceAssigned() => Interlocked.Increment(ref _sourceGeneration);

    // Safe to call from any thread; returns immediately. The advance runs
    // later on the UI thread unless the end has become stale.
    public void OnMediaEnded(Func<Task> advance)
    {
        ArgumentNullException.ThrowIfNull(advance);

        int endedGeneration = SourceGeneration;

        _runOnUiThread(async () =>
        {
            if (!TryClaim(endedGeneration))
                return;

            await advance();
        });
    }

    // Runs on the UI thread.
    private bool TryClaim(int endedGeneration)
    {
        if (endedGeneration != SourceGeneration)
        {
            _log?.Invoke($"auto-advance ignored: source #{endedGeneration} ended but #{SourceGeneration} is now playing");
            return false;
        }

        if (IsLoadInProgress)
        {
            _log?.Invoke($"auto-advance ignored: source #{endedGeneration} ended while another load is in progress");
            return false;
        }

        if (_handledGeneration == endedGeneration)
        {
            _log?.Invoke($"auto-advance ignored: duplicate end of source #{endedGeneration}");
            return false;
        }

        _handledGeneration = endedGeneration;
        return true;
    }
}
