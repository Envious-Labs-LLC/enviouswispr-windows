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

    [Fact]
    public async Task ATimeLimitKeepsTheRecordingAndSaysSo()
    {
        var clock = new Deterministic.ManualClock();
        using var take = await RecordedTake.StartAsync(clock);
        var release = take.World.SubmitAsync(PushToTalkSignal.Released);
        await take.World.Engine.Entered.Task.WaitAsync(Patience);

        clock.Advance(TimeSpan.FromMinutes(4));
        await release.WaitAsync(Patience);

        Assert.Equal(1, take.LeftForTheNextLaunch);
        Assert.Equal(
            "This dictation took too long. Its recording is safe and is transcribed the next time EnviousWispr starts.",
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

        public static async Task<RecordedTake> StartAsync(TimeProvider? clock = null)
        {
            var take = new RecordedTake();
            take._store = new RecoverySpoolStore(Path.Combine(take._temp.Path, "spools"));
            Action<ReadOnlyMemory<float>>? sink = null;
            take.World = ComposedSessionWorld.CreateWithSpool("the words", take._store, () => next => sink = next, clock);
            take.World.Engine.Hold = true;
            await take.World.PressAsync();
            sink!.Invoke(FakeAudioCapture.Script((true, 2_000)));
            return take;
        }

        public void Dispose() => _temp.Dispose();
    }
}
