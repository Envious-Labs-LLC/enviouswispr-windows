using EnviousWispr.App.Composition;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A wait or a failure says what is happening and what to do next. Ref: #755.</summary>
public sealed class SessionWordsTests
{
    [Fact]
    public async Task AReleaseWhileTheModelLoadsSaysSoAndThenTranscribing()
    {
        var world = ComposedSessionWorld.Create("hello world");
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
        world.EngineLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.EngineLoadAwaited.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("is warming up", world.View.Statuses[^1].Text, StringComparison.Ordinal);

        world.EngineLoad.SetResult();
        await release.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(world.View.Statuses, status => status.Text == "Transcribing locally...");
    }

    [Fact]
    public async Task AReloadingModelSaysSoUntilItHasLoadedAndReplacesOnlyThatLine()
    {
        var world = ComposedSessionWorld.Create("hello world");
        var load = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new LoadingEngine(world.Engine, load.Task);
        world.EngineRef = engine;
        world.Engine.Hold = true;
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var warming = world.View.Statuses[^1].Text;
        // The model that is loading, which is not the chosen one while another stands in.
        Assert.Contains($"{SpeechModels.For(FinalAsrEngine.CohereSmall).Name} is warming up", warming, StringComparison.Ordinal);

        engine.Loaded = true;
        load.SetResult();
        var later = await world.View.LaterWord.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("Transcribing locally...", warming), (later.Text, later.OnlyOver));
        world.Engine.Release();
        await release.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLaterLineNeverComesBackOverACancelOrAFailure(bool escape)
    {
        var world = ComposedSessionWorld.Create("hello world");
        var load = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new LoadingEngine(world.Engine, load.Task);
        world.EngineRef = engine;
        world.Engine.Hold = true;
        world.Engine.BeforeReturning = () => throw new InvalidOperationException("the model did not load");
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);
        var release = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);
        await world.Engine.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var warming = world.View.Pill;
        Assert.Contains("is warming up", warming, StringComparison.Ordinal);

        if (escape)
        {
            await world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            world.Engine.Release();
        }

        await release.WaitAsync(TimeSpan.FromSeconds(10));
        var ended = world.View.Pill;
        Assert.NotEqual(warming, ended);

        engine.Loaded = true;
        load.SetResult();
        await world.View.LaterWord.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ended, world.View.Pill);
    }

    private sealed class LoadingEngine(FakeEngine inner, Task load) : ITranscriptionEngine, IPreloadableTranscriptionEngine
    {
        public bool Loaded { get; set; }

        public string EngineId => inner.EngineId;

        public Task? Loading => Loaded ? null : load;

        public FinalAsrEngine? Model => FinalAsrEngine.CohereSmall;

        public Task PreloadAsync() => load;

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            inner.TranscribeAsync(audio, cancellationToken);
    }

    [Fact]
    public async Task APressRefusedForMemorySaysNoRecordingWasStarted()
    {
        var full = new MachineOf(new SystemResourceSnapshot(
            AvailableDiskBytes: 10L * 1024 * 1024 * 1024,
            AvailablePhysicalMemoryBytes: 0,
            MemoryLoadPercent: 100));
        var world = ComposedSessionWorld.Create("x", null, new FakeRunState(), Guid.NewGuid(), resources: full);

        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed);

        Assert.StartsWith("No recording was started", world.View.Statuses[^1].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AppErrorCode.TargetUnavailable)]
    [InlineData(AppErrorCode.AudioFormatUnsupported)]
    [InlineData(AppErrorCode.InvalidTransition)]
    public void ARareFailureSaysNothingWasRecorded(AppErrorCode code)
    {
        var status = SessionEffects.SessionStatus(
            new SessionTransitionResult(
                SessionTransitionKind.Failed,
                Error: new AppError(code, AppErrorStage.AudioCapture, CanRetry: true)),
            DictationPreferences.Default);

        Assert.Contains("Nothing was recorded", $"{status.Text} {status.Subtitle}", StringComparison.Ordinal);
    }
}
