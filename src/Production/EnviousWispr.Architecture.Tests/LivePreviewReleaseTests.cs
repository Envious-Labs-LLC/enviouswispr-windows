using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A key release never waits for a preview pass, and costs the preview little while recording (#497).</summary>
public sealed class LivePreviewReleaseTests
{
    private static readonly float[] SampleAudio = [0.2f];

    [Fact]
    public async Task AWarmWorkersPassIsLeftToFinishWhenTheReleaseCancelsIt()
    {
        using var arbiter = new RuntimeResourceArbiter();
        var runtime = new HeldRuntime();
        var preview = WarmPreview(runtime, arbiter);
        await preview.StartAsync();
        using var released = new CancellationTokenSource();
        var pass = preview.PreviewAsync(Snapshot(), 0, released.Token);

        released.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        var stopped = await preview.StopAsync();
        var final = await arbiter.AcquireAsync(RuntimeResourceKind.Cpu, RuntimeWorkloadKind.FinalAsr, TimeSpan.Zero);

        Assert.True(stopped.Succeeded);
        Assert.True(final.Succeeded);
        Assert.False(runtime.Passes[0].IsCompleted);
        Assert.False(runtime.Tokens[0].CanBeCanceled);
        await final.Lease!.DisposeAsync();
        runtime.Finish();
        await preview.DisposeAsync();
        Assert.Equal(0, runtime.Aborts);
    }

    [Fact]
    public async Task TheNextRecordingsPassWaitsForTheOneStillRunning()
    {
        using var arbiter = new RuntimeResourceArbiter();
        var runtime = new HeldRuntime();
        await using var preview = WarmPreview(runtime, arbiter);
        await preview.StartAsync();
        using var released = new CancellationTokenSource();
        var first = preview.PreviewAsync(Snapshot(), 0, released.Token);
        released.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await preview.StopAsync();
        await preview.StartAsync();

        var second = preview.PreviewAsync(Snapshot(), 1);
        _ = Assert.Single(runtime.Passes);
        runtime.Finish();
        await runtime.SecondPass.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.Finish();

        Assert.True((await second).Succeeded);
    }

    [Fact]
    public async Task ShutdownAbortsAPassStillRunningInsteadOfWaitingForIt()
    {
        using var arbiter = new RuntimeResourceArbiter();
        var runtime = new HeldRuntime();
        var preview = WarmPreview(runtime, arbiter);
        await preview.StartAsync();
        using var released = new CancellationTokenSource();
        var pass = preview.PreviewAsync(Snapshot(), 0, released.Token);
        released.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);

        await preview.DisposeAsync();

        Assert.Equal(1, runtime.Aborts);
    }

    [Fact]
    public async Task AWorkerThatIsNotKeptWarmStillGetsTheCancel()
    {
        using var arbiter = new RuntimeResourceArbiter();
        var runtime = new HeldRuntime();
        await using var preview = new RuntimeWorkerLivePreviewEngine(runtime, arbiter, RuntimeResourceKind.Accelerator);
        await preview.StartAsync();
        using var released = new CancellationTokenSource();
        var pass = preview.PreviewAsync(Snapshot(), 0, released.Token);

        released.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        Assert.True(runtime.Tokens[0].IsCancellationRequested);
        runtime.Finish();
    }

    [Fact]
    public void TheParakeetPreviewWorkerDoesNotSpinBetweenPasses()
    {
        var options = new RuntimeWorkerTranscriptionOptions(
            "worker.exe",
            "model",
            RuntimeProviderKind.Cpu,
            ParakeetModelPack.Quantized,
            IntraOpThreads: 8);

        Assert.True(options.AllowThreadSpinning);
        Assert.False(RuntimeWorkerLivePreviewEngine.NormalizePreviewOptions(options).AllowThreadSpinning);
    }

    private static RuntimeWorkerLivePreviewEngine WarmPreview(HeldRuntime runtime, RuntimeResourceArbiter arbiter) =>
        new(runtime, arbiter, RuntimeResourceKind.Cpu, keepWarmBetweenTakes: true);

    private static AudioSnapshot Snapshot() => new(DictationSessionId.Create(), SampleAudio, 16_000, 1);

    private sealed class HeldRuntime : IWorkerTranscriptionRuntime
    {
        private readonly List<TaskCompletionSource<Transcript>> _held = [];

        public List<Task<Transcript>> Passes { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        public TaskCompletionSource SecondPass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Aborts { get; private set; }

        public string EngineId => "held";

        public int? WorkerProcessId => 4242;

        public Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Ready));

        public Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeWorkerResult(true, RuntimeWorkerState.Stopped));

        public Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline)
        {
            Aborts++;
            Finish();
            return Task.FromResult(new RuntimeWorkerAbortResult(RuntimeWorkerAbortOutcome.Exited, 4242));
        }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            var source = new TaskCompletionSource<Transcript>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => source.TrySetCanceled(cancellationToken));
            _held.Add(source);
            Tokens.Add(cancellationToken);
            Passes.Add(source.Task);
            if (Passes.Count == 2)
            {
                SecondPass.TrySetResult();
            }

            return source.Task;
        }

        public void Finish()
        {
            foreach (var source in _held)
            {
                source.TrySetResult(new Transcript(DictationSessionId.Create(), "words", EngineId));
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
