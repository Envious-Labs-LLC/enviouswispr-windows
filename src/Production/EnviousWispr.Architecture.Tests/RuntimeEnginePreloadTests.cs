using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A press loads an engine that was unloaded, beside the recording (#512).</summary>
public sealed class RuntimeEnginePreloadTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task APressLoadsAnUnloadedEngineOnceAndALaterPressAddsNoWorker()
    {
        var supervisor = Supervisor();
        await using var engine = Engine(supervisor);

        await engine.PreloadAsync().WaitAsync(Patience);
        var loaded = supervisor.WorkerProcessId;
        await engine.PreloadAsync().WaitAsync(Patience);

        Assert.NotNull(loaded);
        Assert.Equal(loaded, supervisor.WorkerProcessId);
        Assert.Equal(0, supervisor.HandlesClosed);
    }

    [Fact]
    public async Task ATakeReleasedWhileThePreloadRunsUsesThatOneStart()
    {
        var supervisor = Supervisor("--health-delay-ms", "800");
        await using var engine = Engine(supervisor);

        var preload = engine.PreloadAsync();
        await engine.TranscribeAsync(Take()).WaitAsync(Patience);
        await preload.WaitAsync(Patience);

        Assert.NotNull(supervisor.WorkerProcessId);
        Assert.Equal(0, supervisor.HandlesClosed);
    }

    [Fact]
    public async Task APreloadThatFailsLeavesTheTakeToLoadTheEngineAndReportsNoCrash()
    {
        // The worker answers nothing until this file exists, so the preload's limit passes on any machine.
        var gate = Path.Combine(Path.GetTempPath(), $"EnviousWispr-health-gate-{Guid.NewGuid():N}");
        var supervisor = Supervisor("--test-health-gate", gate);
        var exits = 0;
        supervisor.WorkerExited += (_, _) => Interlocked.Increment(ref exits);
        await using var engine = Engine(supervisor, startupTimeout: TimeSpan.FromMilliseconds(200));

        await engine.PreloadAsync().WaitAsync(Patience);
        Assert.Equal(RuntimeWorkerState.Stopped, supervisor.State);
        File.WriteAllText(gate, string.Empty);
        // The single attempt is the path that refuses a worker which stopped unexpectedly.
        await engine.TranscribeSingleAttemptAsync(Take()).WaitAsync(Patience);
        File.Delete(gate);

        Assert.Equal(RuntimeWorkerState.Ready, supervisor.State);
        Assert.Equal(0, Volatile.Read(ref exits));
    }

    [Fact]
    public async Task AWorkerThatDiesWhileItPreloadsIsNotACrashMidTake()
    {
        // A program that is no worker leaves with a failure code before it is ever ready.
        var supervisor = BrokenSupervisor();
        var exits = 0;
        supervisor.WorkerExited += (_, _) => Interlocked.Increment(ref exits);
        await using var engine = Engine(supervisor);

        await engine.PreloadAsync().WaitAsync(Patience);
        await Task.Delay(200);

        Assert.Equal(RuntimeWorkerState.Stopped, supervisor.State);
        Assert.Equal(0, Volatile.Read(ref exits));
    }

    [Fact]
    public async Task APressDoesNotRestartAFaultedWorker()
    {
        var supervisor = BrokenSupervisor();
        await using var engine = Engine(supervisor);
        Assert.False((await engine.StartAsync()).Succeeded);

        await engine.PreloadAsync().WaitAsync(Patience);

        Assert.Equal(RuntimeWorkerState.Faulted, supervisor.State);
    }

    [Fact]
    public async Task APressDuringAnUnloadEndsWithTheEngineLoaded()
    {
        var clock = new Deterministic.ManualClock();
        var supervisor = Supervisor("--shutdown-delay-ms", "500");
        await using var engine = Engine(
            supervisor,
            probe: new TightMemory(),
            clock: clock,
            idleCheckInterval: TimeSpan.FromHours(1));
        await engine.StartAsync();
        var first = supervisor.WorkerProcessId;
        clock.Advance(TimeSpan.FromMinutes(2));

        var unload = engine.CheckIdleUnloadAsync();
        await engine.PreloadAsync().WaitAsync(Patience);

        Assert.True(await unload.WaitAsync(Patience));
        Assert.NotNull(supervisor.WorkerProcessId);
        Assert.NotEqual(first, supervisor.WorkerProcessId);
    }

    [Fact]
    public async Task AStopCancelsThePreloadAndAPressAfterItLoadsAgain()
    {
        // A PC going to sleep stops the worker; the first press after it wakes loads it.
        var supervisor = Supervisor("--health-delay-ms", "3000");
        await using var engine = Engine(supervisor);
        var preload = engine.PreloadAsync();
        await Task.Delay(300);

        Assert.True((await engine.StopAsync().WaitAsync(Patience)).Succeeded);
        await preload.WaitAsync(Patience);
        Assert.Null(supervisor.WorkerProcessId);

        await engine.PreloadAsync().WaitAsync(Patience);
        Assert.NotNull(supervisor.WorkerProcessId);
    }

    [Fact]
    public async Task QuittingDoesNotWaitOutAPreload()
    {
        var supervisor = Supervisor("--health-delay-ms", "60000");
        var engine = Engine(supervisor, startupTimeout: TimeSpan.FromSeconds(90));
        var preload = engine.PreloadAsync();
        await Task.Delay(300);

        await engine.DisposeAsync().AsTask().WaitAsync(Patience);

        Assert.True(preload.IsCompleted);
        Assert.True(supervisor.WorkerGone);
    }

    [Theory]
    [InlineData(RuntimeWorkloadKind.LocalPolishBackground, false)]
    [InlineData(RuntimeWorkloadKind.LocalPolish, false)]
    [InlineData(RuntimeWorkloadKind.LivePreview, true)]
    public async Task APreloadStandsAsideWhilePolishHoldsTheGraphicsCard(RuntimeWorkloadKind holder, bool loads)
    {
        using var arbiter = new RuntimeResourceArbiter();
        var held = await arbiter.AcquireAsync(RuntimeResourceKind.Accelerator, holder, TimeSpan.Zero);
        var supervisor = Supervisor();
        await using var engine = Engine(supervisor, arbiter: arbiter);

        await engine.PreloadAsync().WaitAsync(Patience);

        Assert.Equal(loads, supervisor.WorkerProcessId is not null);
        // It claims nothing of its own.
        Assert.Equal(holder, arbiter.ActiveOwners[RuntimeResourceKind.Accelerator]);
        await held.Lease!.DisposeAsync();
    }

    [Fact]
    public async Task ALoadTheTakeStartsItselfIsStillHeardOf()
    {
        // The preload stands aside for polish, so the take loads the model: the pill has to hear of that (#755).
        using var arbiter = new RuntimeResourceArbiter();
        var held = await arbiter.AcquireAsync(
            RuntimeResourceKind.Accelerator, RuntimeWorkloadKind.LocalPolish, TimeSpan.Zero);
        await using var engine = Engine(Supervisor(), arbiter: arbiter);
        await engine.PreloadAsync().WaitAsync(Patience);

        var loaded = ((IPreloadableTranscriptionEngine)engine).Loading;
        Assert.False(loaded!.IsCompleted);

        await held.Lease!.DisposeAsync();
        await engine.TranscribeAsync(Take()).WaitAsync(Patience);
        await loaded.WaitAsync(Patience);
        Assert.Null(((IPreloadableTranscriptionEngine)engine).Loading);
    }

    private static CapturedAudio Take()
    {
        var speech = new float[1600];
        Array.Fill(speech, 0.2f);
        return new CapturedAudio(DictationSessionId.Create(), speech, 16_000, 1);
    }

    private static RuntimeWorkerSupervisor Supervisor(params string[] arguments) =>
        new(WorkerPath(), ["--test-transcribe-stub", .. arguments], maximumRestarts: 1);

    // Windows' own file finder rejects the worker's arguments and exits with an error at once.
    private static RuntimeWorkerSupervisor BrokenSupervisor() =>
        new(Path.Combine(Environment.SystemDirectory, "where.exe"), [], maximumRestarts: 1);

    private static string WorkerPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        Assert.True(File.Exists(path), $"Worker apphost missing: {path}");
        return path;
    }

    private static RuntimeWorkerTranscriptionEngine Engine(
        RuntimeWorkerSupervisor supervisor,
        TimeSpan? startupTimeout = null,
        ISystemResourceProbe? probe = null,
        TimeProvider? clock = null,
        TimeSpan? idleCheckInterval = null,
        RuntimeResourceArbiter? arbiter = null) => new(
        supervisor,
        "test:preload",
        startupTimeout ?? TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(10),
        resourceAdmission: arbiter,
        resourceKind: arbiter is null ? RuntimeResourceKind.Cpu : RuntimeResourceKind.Accelerator,
        resourceProbe: probe,
        clock: clock,
        idleCheckInterval: idleCheckInterval);

    private sealed class TightMemory : ISystemResourceProbe
    {
        public SystemResourceSnapshot Probe() => new(
            AvailableDiskBytes: long.MaxValue,
            AvailablePhysicalMemoryBytes: ModelUnloadPolicy.MemoryPressureBytes / 2,
            MemoryLoadPercent: 95,
            IsAvailable: true);
    }
}
