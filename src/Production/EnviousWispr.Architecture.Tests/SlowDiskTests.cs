using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Storage.Reliability;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A disk that does not answer holds up the recording's safety copy, never the dictation. Ref #663.</summary>
public sealed class SlowDiskTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheWordsAreDeliveredWhileTheRecordingFileIsStillBeingWritten()
    {
        using var take = await HeldTake.StartAsync();
        take.HoldDisk();

        var release = take.World.SubmitAsync(PushToTalkSignal.Released);

        await take.World.Engine.Entered.Task.WaitAsync(Patience);
        await release.WaitAsync(Patience);
        Assert.Equal(1, take.World.Delivery.Deliveries);
        Assert.Equal(1, take.Files);
        Assert.NotNull(Assert.Single(
            take.World.Log.Entries, entry => entry.Event == AppEventCode.DictationTranscriptionStarted).ElapsedMilliseconds);
        // Paste Last has its words at once. The bound is under the five seconds a removal would wait.
        await take.World.Persistence.WaitForPendingHistoryAsync().WaitAsync(TimeSpan.FromSeconds(3));
        // A quit, and so "Delete all data", waits for this file, and one it cannot get is not a clean exit.
        await Assert.ThrowsAsync<TimeoutException>(
            () => take.World.Persistence.DrainForExitAsync(TimeSpan.FromMilliseconds(50)));
        take.LetDiskGo();
        Assert.True(await take.World.Persistence.DrainPendingHistoryAsync(Patience));
        Assert.Equal(0, take.Files);
    }

    /// <summary>History could not save, so the file is kept on purpose; "Delete all history" takes it too.</summary>
    [Fact]
    public async Task DeletingAllHistoryLeavesNoRecordingThatWasStillBeingWritten()
    {
        using var take = await HeldTake.StartAsync();
        take.World.HistoryStore.Reject = true;
        take.HoldDisk();
        await take.World.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);

        await take.World.Persistence.ForgetCancelledAsync(deletedEntries: null).WaitAsync(Patience);
        take.LetDiskGo();

        Assert.True(await take.World.Persistence.DrainPendingHistoryAsync(Patience));
        Assert.Equal(0, take.Files);
    }

    /// <summary>Everything said before "Delete all history" goes; the take in hand keeps its file. Ref: #650.</summary>
    [Fact]
    public async Task DeletingAllHistoryKeepsOnlyTheRecordingOfTheTakeInHand()
    {
        using var take = await HeldTake.StartAsync();
        take.World.HistoryStore.Reject = true;
        await take.World.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        Assert.True(await take.World.Persistence.DrainPendingHistoryAsync(Patience));

        // The next take is being transcribed, its file not yet on disk, when History is emptied.
        await take.World.PressAsync();
        take.Say();
        var inHand = take.World.Controller.CurrentSession!.Id;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        take.World.Engine.OnEntered = () => reached.TrySetResult();
        take.World.Engine.Hold = true;
        take.HoldDisk();
        var releasing = take.World.SubmitAsync(PushToTalkSignal.Released);
        await reached.Task.WaitAsync(Patience);
        await take.World.Persistence.ForgetCancelledAsync(deletedEntries: null, inHand).WaitAsync(Patience);
        take.LetDiskGo();
        Assert.True(await take.World.Persistence.DrainPendingHistoryAsync(Patience));
        await new RecoverySpoolStore(take.Folder).DeleteAllAsync(inHand);

        Assert.Contains(inHand.Value.ToString("N"), Assert.Single(Directory.GetFiles(take.Folder)), StringComparison.OrdinalIgnoreCase);
        take.World.Engine.Release();
        await releasing.WaitAsync(Patience);
    }

    [Fact]
    public async Task TheNextRecordingDoesNotWaitForAKeptCancelsFile()
    {
        using var take = await HeldTake.StartAsync(keepCancelled: true);
        take.HoldDisk();

        await take.World.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        await take.World.Engine.Entered.Task.WaitAsync(Patience);
        var next = await take.World.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        Assert.Equal(SessionCommandDisposition.Applied, next.Disposition);
        take.LetDiskGo();
        await take.World.Coordinator.SubmitAsync(PushToTalkSignal.Discarded).WaitAsync(Patience);
    }

    [Fact]
    public async Task ARecordingStartedOnAHeldDiskCanStillBeReleased()
    {
        using var take = HeldTake.Create();
        take.HoldDisk();

        var press = Task.Run(() => take.World.Coordinator.SubmitAsync(PushToTalkSignal.Pressed));
        // deadline-fallback: the recording file exists once the press has reached the disk.
        Assert.True(SpinWait.SpinUntil(() => take.Files == 1, Patience));
        var release = Task.Run(() => take.World.SubmitAsync(PushToTalkSignal.Released));

        await take.World.Engine.Entered.Task.WaitAsync(Patience);
        await Task.WhenAll(press, release).WaitAsync(Patience);
    }

    // #666: the line may promise the recording only once its file is finished, so it waits for that.
    [Fact]
    public async Task AFailedTranscriptionWaitsForTheFileBeforeSayingItIsKept()
    {
        var clock = new CopyWaitClock();
        using var take = await HeldTake.StartAsync(clock: clock);
        take.World.Engine.BeforeReturning = () => throw new TranscriptionEngineException(
            new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
        take.HoldDisk();

        var release = take.World.SubmitAsync(PushToTalkSignal.Released);
        await Task.WhenAny(clock.CopyAwaited, release).WaitAsync(Patience);
        take.LetDiskGo();
        await release.WaitAsync(Patience);

        Assert.Contains("Its recording is safe", take.World.View.Statuses[^1].Text);
    }

    /// <summary>The system clock, telling when somebody starts the five second wait for a recording file.</summary>
    private sealed class CopyWaitClock : TimeProvider
    {
        private readonly TaskCompletionSource _awaited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CopyAwaited => _awaited.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(5))
            {
                _awaited.TrySetResult();
            }

            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>A take recorded into the production recording store, on a disk the test can hold.</summary>
    private sealed class HeldTake : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();
        private readonly ManualResetEventSlim _disk = new(initialState: true);
        private Action<ReadOnlyMemory<float>>? _sink;

        public ComposedSessionWorld World { get; private set; } = null!;

        public int Files => Directory.Exists(Path.Combine(_temp.Path, "spools"))
            ? Directory.GetFiles(Path.Combine(_temp.Path, "spools")).Length
            : 0;

        public static HeldTake Create(bool keepCancelled = false, TimeProvider? clock = null)
        {
            var take = new HeldTake();
            var store = new RecoverySpoolStore(
                Path.Combine(take._temp.Path, "spools"),
                path => new HeldDiskStream(path, take._disk));
            take.World = ComposedSessionWorld.CreateWithSpool("the words", store, () => next => take._sink = next, clock);
            take.World.Dictation = DictationPreferences.Default with { EscapeRecoveryEnabled = keepCancelled };
            return take;
        }

        public static async Task<HeldTake> StartAsync(bool keepCancelled = false, TimeProvider? clock = null)
        {
            var take = Create(keepCancelled, clock);
            await take.World.PressAsync();
            take.Say();
            return take;
        }

        public string Folder => Path.Combine(_temp.Path, "spools");

        public void Say() => _sink!.Invoke(FakeAudioCapture.Script((true, 2_000)));

        public void HoldDisk() => _disk.Reset();

        public void LetDiskGo() => _disk.Set();

        public void Dispose()
        {
            LetDiskGo();
            World.Persistence.DrainPendingHistoryAsync(Patience).GetAwaiter().GetResult();
            try
            {
                _temp.Dispose();
            }
            catch (IOException)
            {
                // A failing run can leave the file open; the temporary folder is the system's to clear.
            }
        }
    }

    /// <summary>The recording file, where every forced write waits until the disk is let go.</summary>
    private sealed class HeldDiskStream(string path, ManualResetEventSlim disk)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite)
    {
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                // Bounded, so a red run ends instead of hanging.
                disk.Wait(TimeSpan.FromSeconds(20));
            }

            base.Flush(flushToDisk);
        }
    }
}
