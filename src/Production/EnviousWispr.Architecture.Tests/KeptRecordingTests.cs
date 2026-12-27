using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Errors;
using EnviousWispr.Storage.Reliability;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A take nobody got words from keeps its recording; only the person's own cancel deletes it. Ref #577.</summary>
public sealed class KeptRecordingTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(SystemLifecycleTransition.SessionLocked)]
    [InlineData(SystemLifecycleTransition.Suspending)]
    public async Task ALockOrSleepWhileTranscribingStillPutsTheWordsInHistory(SystemLifecycleTransition transition)
    {
        using var take = await RecordedTake.StartAsync();
        var release = take.World.SubmitAsync(PushToTalkSignal.Released);
        await take.World.Engine.Entered.Task.WaitAsync(Patience);

        var interruption = take.World.Coordinator.InterruptAsync(transition);
        take.World.Engine.Release();
        await Task.WhenAll(release, interruption).WaitAsync(Patience);

        Assert.False(take.World.Engine.Token!.Value.IsCancellationRequested);
        Assert.Equal("the words", Assert.Single(take.World.HistoryStore.Added).Text);
    }

    [Theory]
    [InlineData(2_000, "This dictation took too long. Its recording is safe and is transcribed the next time EnviousWispr starts.")]
    // Shorter than the next launch will read: the line must not promise it.
    [InlineData(300, "Session failed and was reset safely")]
    public async Task ATimeLimitPromisesOnlyARecordingTheNextLaunchReads(int milliseconds, string line)
    {
        var clock = new Deterministic.ManualClock();
        using var take = await RecordedTake.StartAsync(clock, milliseconds);
        var release = take.World.SubmitAsync(PushToTalkSignal.Released);
        await take.World.Engine.Entered.Task.WaitAsync(Patience);
        // The file is finished beside the transcription (#663). The fake clock must not outrun the real disk.
        await take.World.Persistence.WaitForRecordingCopyAsync(take.World.SessionId).WaitAsync(Patience);

        clock.Advance(TimeSpan.FromMinutes(4));
        await release.WaitAsync(Patience);
        // The release can be answered while its cleanup is still ending; the line comes after that.
        await (take.World.Coordinator.RetainedSlotCompletion ?? Task.CompletedTask).WaitAsync(Patience);

        Assert.Equal(1, take.LeftForTheNextLaunch);
        Assert.Equal(line, take.World.View.Statuses[^1].Text);
    }

    [Fact]
    public async Task AnUnexpectedFailureSaysTheRecordingIsKept()
    {
        using var take = await RecordedTake.StartAsync();
        take.World.Engine.Hold = false;
        take.World.Engine.BeforeReturning = () => throw new InvalidOperationException("unexpected");

        await take.World.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await (take.World.Coordinator.RetainedSlotCompletion ?? Task.CompletedTask).WaitAsync(Patience);

        Assert.Equal(1, take.LeftForTheNextLaunch);
        Assert.Equal(
            "Something went wrong. This recording is safe and is transcribed the next time EnviousWispr starts.",
            take.World.View.Statuses[^1].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATakeTheEngineCouldNotReadKeepsItsRecording(bool engineMissing)
    {
        using var take = await RecordedTake.StartAsync();
        take.World.Engine.Hold = false;
        if (engineMissing)
        {
            take.World.EngineRef = null!;
        }
        else
        {
            take.World.Engine.BeforeReturning = () => throw new TranscriptionEngineException(
                new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));
        }

        await take.World.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);

        Assert.Equal(1, take.LeftForTheNextLaunch);
    }

    [Theory]
    [InlineData(2_000, "This dictation could not be transcribed. Its recording is safe and is transcribed the next time EnviousWispr starts.")]
    // Shorter than the next launch will read: the line must not promise it.
    [InlineData(300, "This dictation could not be transcribed. If it happens again, restart EnviousWispr.")]
    public async Task AFailedTranscriptionSaysWhetherTheRecordingIsKept(int milliseconds, string line)
    {
        using var take = await RecordedTake.StartAsync(milliseconds: milliseconds);
        take.World.Engine.Hold = false;
        take.World.Engine.BeforeReturning = () => throw new TranscriptionEngineException(
            new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));

        await take.World.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);

        Assert.Equal(line, take.World.View.Statuses[^1].Text);
    }

    [Fact]
    public async Task TheCancelKeyWhileTranscribingDeletesTheRecording()
    {
        using var take = await RecordedTake.StartAsync();
        var release = take.World.SubmitAsync(PushToTalkSignal.Released);
        await take.World.Engine.Entered.Task.WaitAsync(Patience);

        var cancel = take.World.SubmitAsync(PushToTalkSignal.Cancelled);
        await Task.WhenAll(release, cancel).WaitAsync(Patience);

        Assert.Equal(0, take.LeftForTheNextLaunch);
        Assert.Empty(take.World.HistoryStore.Added);
    }

    /// <summary>A take recorded into the production recording store, its transcription held until released.</summary>
    private sealed class RecordedTake : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();
        private RecoverySpoolStore _store = null!;

        public ComposedSessionWorld World { get; private set; } = null!;

        /// <summary>The recordings a fresh start of the app would find.</summary>
        public int LeftForTheNextLaunch => new RecoverySpoolStore(_store.DirectoryPath).ListOrphanSpools().Count;

        public static async Task<RecordedTake> StartAsync(TimeProvider? clock = null, int milliseconds = 2_000)
        {
            var take = new RecordedTake();
            take._store = new RecoverySpoolStore(Path.Combine(take._temp.Path, "spools"));
            Action<ReadOnlyMemory<float>>? sink = null;
            take.World = ComposedSessionWorld.CreateWithSpool("the words", take._store, () => next => sink = next, clock);
            take.World.Engine.Hold = true;
            await take.World.PressAsync();
            sink!.Invoke(FakeAudioCapture.Script((true, milliseconds)));
            return take;
        }

        public void Dispose()
        {
            // The recording file is finished beside the dictation (#663), and the exit waits for it so.
            World.Persistence.DrainPendingHistoryAsync(Patience).GetAwaiter().GetResult();
            _temp.Dispose();
        }
    }
}
