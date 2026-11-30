using System.Collections.Concurrent;
using FiloMediaPlayer.Playback;

namespace FiloMediaPlayer.Tests;

public class AutoAdvanceCoordinatorTests
{
    // A deterministic stand-in for MainThread.BeginInvokeOnMainThread:
    // work is queued and only runs when the test pumps it.
    private sealed class ManualUiQueue
    {
        private readonly Queue<Func<Task>> _queue = new();

        public void Post(Func<Task> work) => _queue.Enqueue(work);

        public int Pending => _queue.Count;

        public async Task PumpAsync()
        {
            while (_queue.Count > 0)
                await _queue.Dequeue()();
        }
    }

    // Mirrors the page: every load calls BeginLoad/SourceAssigned/EndLoad.
    private static async Task SimulateLoadAsync(AutoAdvanceCoordinator coordinator, bool succeeds = true, Task? gate = null)
    {
        coordinator.BeginLoad();

        try
        {
            if (gate != null)
                await gate;

            if (succeeds)
                coordinator.SourceAssigned();
        }
        finally
        {
            coordinator.EndLoad();
        }
    }

    [Fact]
    public async Task MediaEnded_DoesNotAdvanceInline_OnlyWhenTheUiThreadRunsIt()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator);

        int advances = 0;
        coordinator.OnMediaEnded(() => { advances++; return Task.CompletedTask; });

        Assert.Equal(0, advances);
        Assert.Equal(1, ui.Pending);

        await ui.PumpAsync();
        Assert.Equal(1, advances);
    }

    [Fact]
    public async Task MediaEndedFromWorkerThread_AdvancesOnTheUiThread()
    {
        // A dedicated thread plays the UI thread.
        var work = new BlockingCollection<Func<Task>>();
        int uiThreadId = 0;
        var uiThread = new Thread(() =>
        {
            uiThreadId = Environment.CurrentManagedThreadId;
            foreach (var item in work.GetConsumingEnumerable())
                item().GetAwaiter().GetResult();
        }) { IsBackground = true };
        uiThread.Start();

        var coordinator = new AutoAdvanceCoordinator(work.Add);

        // The track must be loaded before it can end (as in the app).
        var loaded = new TaskCompletionSource();
        work.Add(async () =>
        {
            await SimulateLoadAsync(coordinator);
            loaded.SetResult();
        });
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var advancedOn = new TaskCompletionSource<int>();
        int raisedOn = 0;

        // Like Windows: MediaEnded is raised on a worker thread.
        await Task.Run(() =>
        {
            raisedOn = Environment.CurrentManagedThreadId;
            coordinator.OnMediaEnded(() =>
            {
                advancedOn.SetResult(Environment.CurrentManagedThreadId);
                return Task.CompletedTask;
            });
        });

        int threadId = await advancedOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        work.CompleteAdding();

        Assert.Equal(uiThreadId, threadId);
        Assert.NotEqual(raisedOn, threadId);
    }

    [Fact]
    public async Task DuplicateEndOfSameSource_AdvancesOnce()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator);

        int advances = 0;
        Func<Task> advance = () => { advances++; return Task.CompletedTask; };

        coordinator.OnMediaEnded(advance);
        coordinator.OnMediaEnded(advance);
        await ui.PumpAsync();

        Assert.Equal(1, advances);
    }

    [Fact]
    public async Task EndQueuedBeforeNextPressed_IsIgnoredOnceNextHasStarted()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator);

        int autoAdvances = 0;

        // Track ends; the advance is queued for the UI thread...
        coordinator.OnMediaEnded(() => { autoAdvances++; return Task.CompletedTask; });

        // ...but the Next button handler runs first and starts a load.
        var release = new TaskCompletionSource();
        var nextLoad = SimulateLoadAsync(coordinator, gate: release.Task);

        await ui.PumpAsync();
        release.SetResult();
        await nextLoad;

        Assert.Equal(0, autoAdvances);
    }

    [Fact]
    public async Task EndOfOldSourceArrivingAfterNewSourceAssigned_IsIgnored()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator);

        int autoAdvances = 0;
        coordinator.OnMediaEnded(() => { autoAdvances++; return Task.CompletedTask; });

        // Next completed (new source assigned) before the queued end ran.
        await SimulateLoadAsync(coordinator);
        await ui.PumpAsync();

        Assert.Equal(0, autoAdvances);
    }

    [Fact]
    public async Task EndDuringFailedManualLoad_ThenOldTrackEnds_StillAdvances()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator);

        // Next was pressed but the load failed: the old track keeps playing.
        await SimulateLoadAsync(coordinator, succeeds: false);

        int autoAdvances = 0;
        coordinator.OnMediaEnded(() => { autoAdvances++; return Task.CompletedTask; });
        await ui.PumpAsync();

        Assert.Equal(1, autoAdvances);
    }

    [Fact]
    public async Task ConsecutiveAutomaticTransitions_EachAdvanceOnce()
    {
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post);
        await SimulateLoadAsync(coordinator); // initial selection

        int advances = 0;
        Func<Task> advance = async () =>
        {
            advances++;
            await SimulateLoadAsync(coordinator); // next track loads
        };

        for (int track = 0; track < 5; track++)
        {
            coordinator.OnMediaEnded(advance);
            coordinator.OnMediaEnded(advance); // a duplicate end must not skip a track
            await ui.PumpAsync();
        }

        Assert.Equal(5, advances);
        Assert.Equal(6, coordinator.SourceGeneration);
    }

    [Fact]
    public async Task IgnoredEnds_AreLoggedWithReason()
    {
        var log = new List<string>();
        var ui = new ManualUiQueue();
        var coordinator = new AutoAdvanceCoordinator(ui.Post, log.Add);
        await SimulateLoadAsync(coordinator);

        coordinator.OnMediaEnded(() => Task.CompletedTask);
        coordinator.OnMediaEnded(() => Task.CompletedTask);
        await ui.PumpAsync();

        Assert.Single(log);
        Assert.Contains("duplicate", log[0]);
    }
}
