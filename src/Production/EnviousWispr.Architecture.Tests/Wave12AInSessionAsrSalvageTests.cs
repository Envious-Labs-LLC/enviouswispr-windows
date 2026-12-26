using System.Collections.Concurrent;
using System.Diagnostics;
using EnviousWispr.App.Composition;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave12AInSessionAsrSalvageTests
{
    private const int SampleRate = 16_000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private static readonly float[] SingleNonZeroSample = [0.2f];

    [Fact]
    public void RetainedAudioBufferEnforcesMaximumSpoolSamplesAndPreservesFrozenAudioAcrossEmptyStop()
    {
        var defaultBuffer = new InSessionAudioSalvageBuffer();
        Assert.Equal(RecoverySpoolConstants.MaximumSpoolSamples, defaultBuffer.MaximumSamples);

        var boundedBuffer = new InSessionAudioSalvageBuffer(maximumSamples: 200);
        var sessionId = DictationSessionId.Create();
        boundedBuffer.BeginSession(sessionId, SampleRate, 1);

        var part1 = BuildAudio((true, 10)); // 160 samples
        var part2 = BuildAudio((true, 10)); // 160 samples (total 320 > cap 200)
        boundedBuffer.RetainSliceFrom(sessionId, 0, part1, SampleRate, 1);
        boundedBuffer.RetainSliceFrom(sessionId, part1.Length, part2, SampleRate, 1);

        Assert.Equal(200, boundedBuffer.RetainedSampleCount(sessionId));
        var frozen = boundedBuffer.Freeze(sessionId, workerGeneration: 1, "worker-crashed");
        Assert.NotNull(frozen);
        Assert.True(frozen.WasTruncatedToMaximum);
        Assert.Equal(200, frozen.Samples.Length);
        Assert.True(boundedBuffer.WasWorkerFailureObserved(sessionId));

        // Subsequent empty/faulted stop payload must restore the frozen snapshot instead of dropping speech.
        var emptyFaultAudio = new CapturedAudio(
            sessionId,
            ReadOnlyMemory<float>.Empty,
            SampleRate,
            1,
            AudioCaptureOutcome.Interrupted,
            new AppError(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true));
        var resolved = boundedBuffer.ResolveFinalAudio(sessionId, emptyFaultAudio, out var usedRetained);
        Assert.True(usedRetained);
        Assert.Equal(200, resolved.Samples.Length);
        Assert.Equal(AudioCaptureOutcome.Completed, resolved.Outcome);

        // Next session cleanly clears prior audio so sessions cannot cross-contaminate.
        var nextSessionId = DictationSessionId.Create();
        boundedBuffer.BeginSession(nextSessionId, SampleRate, 1);
        Assert.Equal(0, boundedBuffer.RetainedSampleCount(sessionId));
        Assert.Null(boundedBuffer.TryGetFrozen(sessionId));

        // Regression check: without worker failure, a healthy short non-zero stop payload must never
        // be replaced by all-zero polling snapshots captured earlier in the same take.
        var zeroPoll = new float[SampleRate];
        boundedBuffer.RetainSliceFrom(nextSessionId, 0, zeroPoll, SampleRate, 1);
        var healthyOneSampleStop = new CapturedAudio(nextSessionId, SingleNonZeroSample, SampleRate, 1);
        var resolvedHealthy = boundedBuffer.ResolveFinalAudio(nextSessionId, healthyOneSampleStop, out var usedRetainedHealthy);
        Assert.False(usedRetainedHealthy);
        Assert.Equal(SingleNonZeroSample, resolvedHealthy.Samples.ToArray());
    }

    [Fact]
    public async Task RealRuntimeWorkerUnexpectedExitFiresWorkerExitedAndRecoversWithoutPoisoningAbort()
    {
        var workerPath = ResolveWorkerExecutablePath();
        await using var supervisor = new RuntimeWorkerSupervisor(
            workerPath,
            ["--test-transcribe-stub"],
            maximumRestarts: 1);
        await using var engine = new RuntimeWorkerTranscriptionEngine(
            supervisor,
            "test:salvage-real-worker",
            startupTimeout: TimeSpan.FromSeconds(10),
            transcriptionTimeout: TimeSpan.FromSeconds(10));

        var exitedEvents = new ConcurrentQueue<WorkerExitedEvent>();
        var exitedSignal = new TaskCompletionSource<WorkerExitedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.WorkerExited += (s, args) =>
        {
            exitedEvents.Enqueue(args);
            exitedSignal.TrySetResult(args);
        };

        var started = await engine.StartAsync().WaitAsync(Patience);
        Assert.True(started.Succeeded);
        var initialPid = supervisor.WorkerProcessId;
        Assert.NotNull(initialPid);
        var generationBeforeCrash = engine.CurrentWorkerGeneration;
        Assert.True(generationBeforeCrash >= 1);

        using (var process = Process.GetProcessById(initialPid.Value))
        {
            process.Kill(entireProcessTree: true);
        }

        var observedExit = await exitedSignal.Task.WaitAsync(Patience);
        Assert.True(observedExit.Unexpected);
        Assert.Equal(generationBeforeCrash, observedExit.WorkerGeneration);
        Assert.True(engine.CurrentWorkerGeneration > generationBeforeCrash);

        // Single-attempt transcribe must fail without silently hiding internal restart when worker is dead.
        var speech = BuildAudio((true, 400));
        await Assert.ThrowsAsync<TranscriptionEngineException>(() =>
            engine.TranscribeSingleAttemptAsync(
                new CapturedAudio(DictationSessionId.Create(), speech, SampleRate, 1))
                .WaitAsync(Patience));

        // Bounded recovery restarts the crashed worker cleanly into a healthy generation.
        var recovery = await engine.TryRecoverWorkerAsync(TimeSpan.FromSeconds(10)).WaitAsync(Patience);
        Assert.Equal(WorkerRecoveryOutcome.Recovered, recovery.Outcome);
        var recoveredPid = supervisor.WorkerProcessId;
        Assert.NotNull(recoveredPid);
        Assert.NotEqual(initialPid, recoveredPid);

        var decoded = await engine.TranscribeSingleAttemptAsync(
            new CapturedAudio(DictationSessionId.Create(), speech, SampleRate, 1))
            .WaitAsync(Patience);
        Assert.Equal("test-transcribe-stub", decoded.EngineId);

        // Aborting an in-flight recovery cancels and cleans up without permanently poisoning future takes.
        await using var delayedSupervisor = new RuntimeWorkerSupervisor(
            workerPath,
            ["--test-transcribe-stub", "--health-delay-ms", "10000"],
            maximumRestarts: 2);
        var stuckRecovery = delayedSupervisor.TryRecoverWorkerAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(150);
        await delayedSupervisor.AbortRecoveryAsync().WaitAsync(Patience);
        var abortOutcome = await stuckRecovery.WaitAsync(Patience);
        Assert.Equal(WorkerRecoveryOutcome.Cancelled, abortOutcome.Outcome);
        Assert.Equal(RuntimeWorkerState.Stopped, delayedSupervisor.State);
    }

    [Fact]
    public async Task MidCaptureWorkerDeathFreezesAudioRestartsWorkerOnceShowsRecoveringAndDeliversFullTranscript()
    {
        var world = SalvageWorld.Create();
        var prefixSamples = BuildAudio((false, 200), (true, 3000), (false, 1200), (true, 500));
        var fullSamples = BuildAudio((false, 200), (true, 3000), (false, 1200), (true, 2200), (false, 300));
        world.Capture.Samples = prefixSamples;

        var workerGenerationAtStart = world.Engine.CurrentWorkerGeneration;
        world.Engine.RestartSucceeded = true;
        world.Engine.FailNextTranscribeWith = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        world.Engine.RecoveredTextFactory = audio =>
            audio.Samples.Length == fullSamples.Length
                ? "prefix words and suffix words"
                : $"unexpected-length:{audio.Samples.Length}";

        var pressResult = await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        Assert.Equal(SessionCommandDisposition.Applied, pressResult.Disposition);
        var activeSessionId = world.Controller.CurrentSession!.Id;

        // Wait for streaming poll to commit first speech chunk, then simulate mid-capture worker crash.
        world.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Engine.WaitForCallsAsync(1).WaitAsync(Patience);

        // User keeps speaking after worker death until releasing PTT.
        world.Capture.Samples = fullSamples;
        world.Engine.SimulateWorkerCrash(exitCode: -1, "mid-capture-crash");

        // Wait briefly for WorkerExited handler to freeze the retained audio snapshot.
        await SalvageWorld.WaitUntilAsync(() => world.Runtime.SalvageAudio.WasWorkerFailureObserved(activeSessionId));
        Assert.True(world.Runtime.SalvageAudio.RetainedSampleCount(activeSessionId) >= prefixSamples.Length);

        // User releases hotkey cleanly with full [pre-crash + post-crash] PCM.
        world.Capture.StopAudioFactory = id => new CapturedAudio(id, fullSamples, SampleRate, 1);
        var releaseResult = await world.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        Assert.Equal(SessionCommandDisposition.Applied, releaseResult.Disposition);
        await world.Coordinator.ShutdownAsync(Patience);

        // Must have attempted 1 bounded worker recovery restart, rendered calm Recovering speech...,
        // batch-redecoded full frozen PCM once, and delivered complete transcript cleanly.
        Assert.Equal(1, world.Engine.RecoveryAttempts);
        Assert.Equal(0, world.Engine.FallbackCalls);
        Assert.Contains(
            world.Statuses,
            status => status.State == DictationOverlayState.Recovering &&
                string.Equals(status.Text, "Recovering speech...", StringComparison.Ordinal));
        // No Discard on it: that button removes a recording rescued after a crash (#650).
        Assert.DoesNotContain(world.Statuses, status => status.State == DictationOverlayState.Recovering && status.Action is not null);
        Assert.DoesNotContain(
            world.Statuses,
            status => status.State is DictationOverlayState.Error or DictationOverlayState.Distress);

        var delivered = Assert.Single(world.Delivery.Requests);
        Assert.Equal("prefix words and suffix words", delivered.Text.Text);
        Assert.Contains(world.Logger.Codes, code => code == AppEventCode.AsrSalvageStarted);
        Assert.Contains(world.Logger.Codes, code => code == AppEventCode.AsrSalvageRecovered);
        Assert.DoesNotContain(world.Logger.SerializedLines, line => line.Contains("prefix", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, world.Runtime.SalvageAudio.RetainedSampleCount(activeSessionId));
        Assert.True(world.Engine.CurrentWorkerGeneration > workerGenerationAtStart);
    }

    [Fact]
    public async Task FinalizationWorkerDeathFallsBackToCpuWhenGpuRestartFailsAndPreservesRecoveryOnTotalFailure()
    {
        // Case A: Finalization worker death -> GPU restart fails -> CPU fallback decodes full frozen PCM and delivers.
        var fallbackWorld = SalvageWorld.Create();
        var spokenAudio = BuildAudio((true, 2200));
        fallbackWorld.Capture.Samples = spokenAudio;
        fallbackWorld.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        fallbackWorld.Engine.FailNextTranscribeWith = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        fallbackWorld.Engine.RestartSucceeded = false;
        fallbackWorld.Engine.FallbackText = "cpu fallback rescued the full dictation";

        await fallbackWorld.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        fallbackWorld.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await fallbackWorld.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await fallbackWorld.Coordinator.ShutdownAsync(Patience);

        Assert.Equal(1, fallbackWorld.Engine.RecoveryAttempts);
        Assert.Equal(1, fallbackWorld.Engine.FallbackCalls);
        Assert.Contains(
            fallbackWorld.Statuses,
            status => status.State == DictationOverlayState.Recovering &&
                string.Equals(status.Text, "Recovering speech...", StringComparison.Ordinal));
        var delivered = Assert.Single(fallbackWorld.Delivery.Requests);
        Assert.Equal("cpu fallback rescued the full dictation", delivered.Text.Text);
        Assert.Contains(fallbackWorld.Logger.Codes, code => code == AppEventCode.AsrSalvageFallbackUsed);
        Assert.Contains(fallbackWorld.Logger.Codes, code => code == AppEventCode.DictationTranscriptionDegraded);

        // Case B: RuntimeWorkerTranscriptionEngine WithCpuFallbackFactory preserves CurrentLanguage per take
        // and respects FallbackTranscriptionEngine invariants (never masks InputTooShort or Cancellation).
        var currentLanguage = "es";
        var gpuOptions = new RuntimeWorkerTranscriptionOptions(
            WorkerPath(),
            ModelDirectory: Path.GetTempPath(),
            Provider: RuntimeProviderKind.Vulkan,
            ModelPack: ParakeetModelPack.Quantized,
            IntraOpThreads: 1,
            Engine: FinalAsrEngine.Whisper,
            CurrentLanguage: () => currentLanguage);
        Assert.Equal("es", RuntimeWorkerTranscriptionEngine.LanguageFor(gpuOptions)());

        var fakePrimary = new ScriptedPrimaryWorkerEngine
        {
            Provider = RuntimeProviderKind.Vulkan,
            ErrorToThrow = new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true),
        };
        var fakeCpu = new ScriptedFallbackEngine("test:cpu-pack:isolated")
        {
            LanguageReader = () => currentLanguage,
        };
        var shortRefusal = new TranscriptionEngineException(
            new AppError(AppErrorCode.TranscriptionInputTooShort, AppErrorStage.RuntimeWorker, CanRetry: false));
        Assert.False(fakeCpu.CanFallback(shortRefusal, CancellationToken.None));
        Assert.False(fakeCpu.CanFallback(new OperationCanceledException(), CancellationToken.None));

        var wrappedWorld = SalvageWorld.Create(customEngine: fakePrimary);
        wrappedWorld.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        fakePrimary.WithFallback(fakeCpu);
        currentLanguage = "fr";
        await wrappedWorld.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        wrappedWorld.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await wrappedWorld.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await wrappedWorld.Coordinator.ShutdownAsync(Patience);

        Assert.Equal("fr", Assert.Single(fakeCpu.SeenLanguages));
        Assert.Single(wrappedWorld.Delivery.Requests);

        // Case C: Terminal failure when BOTH active recovery AND CPU fallback fail preserves calm failure and existing recovery safety.
        var terminalWorld = SalvageWorld.Create();
        terminalWorld.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        terminalWorld.Engine.FailNextTranscribeWith = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        terminalWorld.Engine.RestartSucceeded = false;
        terminalWorld.Engine.FallbackException = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeProviderUnavailable, AppErrorStage.RuntimeWorker, CanRetry: false));

        await terminalWorld.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        terminalWorld.Clock.Advance(TimeSpan.FromMilliseconds(500));
        // Existing recovery record before finalization failure must never be cleared when salvage exhausts all engines.
        terminalWorld.RecoveryStore.SeedPending("earlier saved words");
        terminalWorld.Runtime.Persistence.AdoptStartupRecovery(
            new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, terminalWorld.RecoveryStore.Current));
        await terminalWorld.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await terminalWorld.Coordinator.ShutdownAsync(Patience);

        Assert.Empty(terminalWorld.Delivery.Requests);
        Assert.Contains(terminalWorld.Logger.Codes, code => code == AppEventCode.AsrSalvageFailed);
        Assert.True(terminalWorld.Runtime.Persistence.HasPendingRecovery);
        Assert.Equal("earlier saved words", terminalWorld.RecoveryStore.Current?.Text);
        // Terminal salvage failure preserves encrypted audio spool on disk rather than deleting it.
        Assert.Empty(terminalWorld.SpoolStore.DeletedSessions);
    }

    [Fact]
    public async Task EscapeAndCancelDuringSalvageRecoveryAbortImmediatelyDisposeWorkerAndNeverPaste()
    {
        var world = SalvageWorld.Create();
        var spokenAudio = BuildAudio((true, 2000));
        world.Capture.Samples = spokenAudio;
        world.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        world.Engine.FailNextTranscribeWith = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        world.Engine.HoldRecoveryUntilCancelled = true;

        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        world.Clock.Advance(TimeSpan.FromMilliseconds(500));
        var releaseTask = world.Coordinator.SubmitAsync(PushToTalkSignal.Released);

        await world.Engine.RecoveryEntered.Task.WaitAsync(Patience);
        var cancelTask = world.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled);

        var releaseResult = await releaseTask.WaitAsync(Patience);
        await cancelTask.WaitAsync(Patience);
        await world.Coordinator.ShutdownAsync(Patience);

        Assert.Equal(SessionCommandDisposition.Applied, releaseResult.Disposition);
        Assert.Equal(DictationSessionState.Cancelled, releaseResult.Session?.State);
        Assert.True(world.Engine.RecoveryCancelledObserved);
        Assert.True(world.Engine.AbortRecoveryCalls >= 1);
        Assert.Equal(0, world.Engine.FallbackCalls);
        Assert.Empty(world.Delivery.Requests);
        Assert.Null(world.Controller.CurrentSession);

        // Cancelling a healthy take with no active recovery must never unload or abort the speech worker.
        var healthyWorld = SalvageWorld.Create();
        healthyWorld.Capture.Samples = spokenAudio;
        healthyWorld.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        await healthyWorld.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        await healthyWorld.Coordinator.SubmitAsync(PushToTalkSignal.Cancelled).WaitAsync(Patience);
        await healthyWorld.Coordinator.ShutdownAsync(Patience);

        Assert.Equal(0, healthyWorld.Engine.AbortRecoveryCalls);
        Assert.Empty(healthyWorld.Delivery.Requests);
    }

    [Fact]
    public async Task StaleDeadWorkerCallbackAfterSessionRolloverOrWorkerRestartIsStrictlyFencedAndIgnored()
    {
        // Scenario 1: Runner callback executing under an abandoned PublicationFence / rolled-over session cannot paste over Take 2.
        var world = SalvageWorld.Create();
        var spokenAudio = BuildAudio((true, 1800));
        world.Capture.Samples = spokenAudio;
        world.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);

        var session1 = DictationSessionId.Create();
        var staleFence = new PublicationFence();
        Assert.True(staleFence.TryAbandon());

        // Start a fresh active Take 2 before the superseded Take 1 callback tries to deliver.
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        var session2 = world.Controller.CurrentSession!.Id;
        Assert.NotEqual(session1, session2);

        world.Engine.RestartSucceeded = true;
        world.Engine.RecoveredTextFactory = _ => "stale dead worker words from take 1";
        world.Engine.FailNextTranscribeWith = new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));

        // Directly run Take 1 finalization with its abandoned fence while Take 2 owns the controller.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            world.Runner.RunAsync(
                session1,
                new CapturedAudio(session1, spokenAudio, SampleRate, 1),
                recoveryOnly: false,
                maxDurationReached: false,
                DictationPolishIntent.Configured,
                translationTarget: null,
                staleFence,
                CancellationToken.None));

        Assert.Empty(world.Delivery.Requests);
        Assert.Equal(session2, world.Controller.CurrentSession?.Id);

        // Now complete Take 2 normally and verify only Take 2 words are delivered cleanly.
        world.Engine.FailNextTranscribeWith = null;
        world.Engine.RecoveredTextFactory = _ => "clean take two words";
        world.Engine.PrimaryTextFactory = _ => "clean take two words";
        world.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await world.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await world.Coordinator.ShutdownAsync(Patience);

        var delivered = Assert.Single(world.Delivery.Requests);
        Assert.Equal("clean take two words", delivered.Text.Text);

        // Scenario 2: Delayed WorkerExited event carrying dead gen 1 arrives after gen 2 already started in same session -> strictly ignored.
        var genWorld = SalvageWorld.Create();
        genWorld.Capture.Samples = spokenAudio;
        genWorld.Capture.StopAudioFactory = id => new CapturedAudio(id, spokenAudio, SampleRate, 1);
        await genWorld.Coordinator.SubmitAsync(PushToTalkSignal.Pressed).WaitAsync(Patience);
        var genSession = genWorld.Controller.CurrentSession!.Id;

        genWorld.Engine.AdvanceHealthyGeneration(newGeneration: 3);
        // Fire stale exit callback belonging to gen 1 (superseded by gen 3).
        genWorld.Engine.RaiseStaleWorkerExit(staleGeneration: 1, "delayed-gen1-exit");
        await Task.Delay(50);

        Assert.False(genWorld.Runtime.SalvageAudio.WasWorkerFailureObserved(genSession));
        genWorld.Engine.PrimaryTextFactory = _ => "healthy generation two transcript";
        genWorld.Clock.Advance(TimeSpan.FromMilliseconds(500));
        await genWorld.Coordinator.SubmitAsync(PushToTalkSignal.Released).WaitAsync(Patience);
        await genWorld.Coordinator.ShutdownAsync(Patience);

        Assert.Equal(0, genWorld.Engine.RecoveryAttempts);
        var cleanDelivery = Assert.Single(genWorld.Delivery.Requests);
        Assert.Equal("healthy generation two transcript", cleanDelivery.Text.Text);
    }

    private static float[] BuildAudio(params (bool IsSpeech, int Milliseconds)[] parts)
    {
        var total = parts.Sum(part => SampleRate * part.Milliseconds / 1000);
        var buffer = new float[total];
        var cursor = 0;
        foreach (var (isSpeech, milliseconds) in parts)
        {
            var count = SampleRate * milliseconds / 1000;
            for (var i = 0; i < count; i++)
            {
                var amp = isSpeech ? 0.25f : 0.0005f;
                buffer[cursor + i] = (i % 2 == 0) ? amp : -amp;
            }

            cursor += count;
        }

        return buffer;
    }

    private static string ResolveWorkerExecutablePath() => WorkerPath();

    private static string WorkerPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        Assert.True(File.Exists(path), $"Worker apphost missing: {path}");
        return path;
    }

    private sealed class SalvageWorld
    {
        public required Deterministic.ManualClock Clock { get; init; }
        public required MutablePreferences Preferences { get; init; }
        public required FakeCapture Capture { get; init; }
        public required FaultInjectableSalvageEngine Engine { get; init; }
        public required FakeDelivery Delivery { get; init; }
        public required InMemoryRecoveryStore RecoveryStore { get; init; }
        public required FakeSpoolStore SpoolStore { get; init; }
        public required RecordingLog Logger { get; init; }
        public required SessionRuntime Runtime { get; init; }
        public required ISessionFinalization Runner { get; init; }
        public required PushToTalkSessionController Controller { get; init; }
        public required DictationSessionCoordinator Coordinator { get; init; }
        public List<DictationStatus> Statuses { get; } = [];

        public static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!predicate())
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException("Timed out waiting for salvage state transition.");
                }

                await Task.Delay(10);
            }
        }

        public static SalvageWorld Create(ITranscriptionEngine? customEngine = null)
        {
            var clock = new Deterministic.ManualClock();
            var preferences = new MutablePreferences();
            var capture = new FakeCapture();
            var salvageEngine = new FaultInjectableSalvageEngine();
            ITranscriptionEngine activeEngine = customEngine ?? salvageEngine;
            var delivery = new FakeDelivery();
            var recoveryStore = new InMemoryRecoveryStore();
            var historyStore = new InMemoryHistoryStore();
            var spoolStore = new FakeSpoolStore();
            var logger = new RecordingLog();
            var statuses = new List<DictationStatus>();
            var view = new RecordingView(statuses);

            DictationSessionCoordinator? coordinatorRef = null;
            var controller = new PushToTalkSessionController(
                capture,
                new FakeTargetProvider(),
                clock);

            var runtimeShell = new RuntimeShell(
                view,
                LivePreviewEnabled: () => false,
                History: () => HistoryPreferences.Default,
                CustomWords: static () => [],
                Audio: () => capture,
                Engine: () => activeEngine,
                PreviewEngine: static () => null,
                PreviewUnavailableReason: static () => null,
                RecordingSessionId: () => controller.CurrentSession?.Id,
                Coordinator: () => coordinatorRef,
                Leaving: static () => false,
                ClipboardText: static _ => Task.FromResult<string?>(null),
                Dictation: () => preferences.Build());

            var runtime = RuntimeComposition.Compose(new RuntimeCompositionParts(
                recoveryStore,
                historyStore,
                new DeterministicTextPipeline(),
                new UnlimitedAdmission(),
                logger,
                runtimeShell,
                clock,
                RecoverySpoolStore: spoolStore,
                RunStateStore: new FakeRunState(),
                RunId: static () => Guid.Empty));

            var finalizerShell = new SessionShell(
                view,
                AttachedSession: () => controller.CurrentSession,
                Dictation: () => preferences.Build(),
                Engine: () => activeEngine,
                Delivery: () => delivery,
                Options: static () => new FinalizationOptions(
                    CustomWords: [],
                    TextOptions: new DeterministicTextOptions(
                        WordCorrectionEnabled: false,
                        FillerRemovalEnabled: false,
                        EmojiFormatterEnabled: false,
                        SpokenPunctuationEnabled: false),
                    Snippets: SnippetVocabulary.Empty,
                    Polish: null),
                CloudPolishProviderName: static () => null,
                RunId: static () => Guid.Empty,
                RecordingActive: static _ => { },
                ArchiveAudio: static _ => { },
                DetachCaptureObservers: static () => { },
                ReleaseSession: static () => { },
                DisposeDeliveryRoute: static () => { });

            var parts = new SessionCompositionParts(
                controller,
                capture,
                runtime,
                new HealthyProbe(),
                new FakeRunState(),
                logger,
                finalizerShell,
                clock);

            var runner = new SessionFinalizationRunner(
                controller,
                runtime.Finalizer,
                runtime.Persistence,
                runtime.Streaming,
                new SessionFinalizationEffects(parts),
                clock,
                salvageBuffer: runtime.SalvageAudio);

            var executor = new DictationSessionExecutor(
                controller,
                runtime.Background(),
                runner,
                runtime.Persistence,
                parts.Resources,
                new SessionEffects(parts),
                clock: clock,
                salvageBuffer: runtime.SalvageAudio);

            var coordinator = new DictationSessionCoordinator(executor, clock: clock);
            coordinatorRef = coordinator;

            var world = new SalvageWorld
            {
                Clock = clock,
                Preferences = preferences,
                Capture = capture,
                Engine = salvageEngine,
                Delivery = delivery,
                RecoveryStore = recoveryStore,
                SpoolStore = spoolStore,
                Logger = logger,
                Runtime = runtime,
                Runner = runner,
                Controller = controller,
                Coordinator = coordinator,
            };
            world.Statuses.AddRange(statuses);
            view.ForwardTo = world.Statuses;
            return world;
        }
    }

    private sealed class MutablePreferences
    {
        // These tests are about salvage and Escape as a discard: Escape Recovery stays off here (#635 turned it on).
        public DictationPreferences Value { get; set; } = DictationPreferences.Default with { EscapeRecoveryEnabled = false };

        public DictationPreferences Build() => Value;
    }

    private sealed class FaultInjectableSalvageEngine : ISalvageableWorkerEngine, ITranscriptionFallback
    {
        private readonly object _sync = new();
        private readonly List<TaskCompletionSource> _callWaiters = [];
        private long _generation = 1;
        private int _calls;

        public string EngineId => "test:gpu:salvage";
        public string FallbackEngineId => "test:cpu:salvage";
        public long CurrentWorkerGeneration => Interlocked.Read(ref _generation);
        public event EventHandler<WorkerExitedEvent>? WorkerExited;

        public Exception? FailNextTranscribeWith { get; set; }
        public bool RestartSucceeded { get; set; } = true;
        public bool HoldRecoveryUntilCancelled { get; set; }
        public bool RecoveryCancelledObserved { get; private set; }
        public TaskCompletionSource RecoveryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RecoveryAttempts { get; private set; }
        public int AbortRecoveryCalls { get; private set; }
        public int FallbackCalls { get; private set; }
        public string FallbackText { get; set; } = "cpu fallback text";
        public Exception? FallbackException { get; set; }
        public Func<CapturedAudio, string> PrimaryTextFactory { get; set; } = _ => "primary words";
        public Func<CapturedAudio, string> RecoveredTextFactory { get; set; } = _ => "recovered words";
        private bool _recoveredActiveWorker;

        public Task WaitForCallsAsync(int count)
        {
            lock (_sync)
            {
                if (_calls >= count)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _callWaiters.Add(tcs);
                return tcs.Task;
            }
        }

        public void SimulateWorkerCrash(int exitCode, string reason)
        {
            var deadGen = Interlocked.Read(ref _generation);
            Interlocked.Increment(ref _generation);
            WorkerExited?.Invoke(this, new WorkerExitedEvent(deadGen, exitCode, Unexpected: true, reason));
        }

        public void AdvanceHealthyGeneration(long newGeneration) => Interlocked.Exchange(ref _generation, newGeneration);

        public void RaiseStaleWorkerExit(long staleGeneration, string reason) =>
            WorkerExited?.Invoke(this, new WorkerExitedEvent(staleGeneration, -1, Unexpected: true, reason));

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            TranscribeSingleAttemptAsync(audio, cancellationToken);

        public Task<Transcript> TranscribeSingleAttemptAsync(
            CapturedAudio audio,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                _calls++;
                foreach (var waiter in _callWaiters)
                {
                    waiter.TrySetResult();
                }

                _callWaiters.Clear();
            }

            if (FailNextTranscribeWith is { } ex)
            {
                FailNextTranscribeWith = null;
                throw ex;
            }

            var text = _recoveredActiveWorker ? RecoveredTextFactory(audio) : PrimaryTextFactory(audio);
            return Task.FromResult(new Transcript(audio.SessionId, text, EngineId));
        }

        public bool IsRetryableWorkerDeath(Exception exception) =>
            exception is TranscriptionEngineException
            {
                Error.Code: AppErrorCode.RuntimeWorkerFailed or AppErrorCode.RuntimeProviderUnavailable or AppErrorCode.TranscriptionFailed
            };

        public async Task<WorkerRecoveryResult> TryRecoverWorkerAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            RecoveryAttempts++;
            RecoveryEntered.TrySetResult();
            if (HoldRecoveryUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    RecoveryCancelledObserved = true;
                    return new WorkerRecoveryResult(WorkerRecoveryOutcome.Cancelled, CurrentWorkerGeneration);
                }
            }

            if (!RestartSucceeded)
            {
                return new WorkerRecoveryResult(
                    WorkerRecoveryOutcome.Failed,
                    CurrentWorkerGeneration,
                    new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
            }

            _recoveredActiveWorker = true;
            var newGen = Interlocked.Increment(ref _generation);
            return new WorkerRecoveryResult(WorkerRecoveryOutcome.Recovered, newGen);
        }

        public Task AbortRecoveryAsync(CancellationToken cancellationToken = default)
        {
            AbortRecoveryCalls++;
            RecoveryCancelledObserved = true;
            return Task.CompletedTask;
        }

        public bool CanFallback(Exception failure, CancellationToken cancellationToken) =>
            !cancellationToken.IsCancellationRequested &&
            failure is not OperationCanceledException &&
            failure is not TranscriptionEngineException { Error.Code: AppErrorCode.TranscriptionInputTooShort } &&
            IsRetryableWorkerDeath(failure);

        public Task<Transcript> TranscribeFallbackAsync(
            CapturedAudio audio,
            TranscriptionFallbackReason reason,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FallbackCalls++;
            if (FallbackException is { } ex)
            {
                throw ex;
            }

            return Task.FromResult(new Transcript(
                audio.SessionId,
                FallbackText,
                FallbackEngineId,
                UsedFallback: true,
                DegradedError: new AppError(AppErrorCode.RuntimeProviderUnavailable, AppErrorStage.RuntimeWorker, CanRetry: true)));
        }
    }

    private sealed class ScriptedPrimaryWorkerEngine : ISalvageableWorkerEngine, ITranscriptionFallback
    {
        private ITranscriptionFallback? _fallback;

        public string EngineId => "test:primary-gpu";
        public string FallbackEngineId => _fallback?.FallbackEngineId ?? "test:primary-cpu";
        public RuntimeProviderKind Provider { get; init; } = RuntimeProviderKind.Vulkan;
        public long CurrentWorkerGeneration => 1;
        public AppError ErrorToThrow { get; init; } = new(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true);

        public event EventHandler<WorkerExitedEvent>? WorkerExited
        {
            add { }
            remove { }
        }

        public void WithFallback(ITranscriptionFallback fallback) => _fallback = fallback;

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            throw new TranscriptionEngineException(ErrorToThrow);

        public Task<Transcript> TranscribeSingleAttemptAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            throw new TranscriptionEngineException(ErrorToThrow);

        public bool IsRetryableWorkerDeath(Exception exception) => exception is TranscriptionEngineException;

        public Task<WorkerRecoveryResult> TryRecoverWorkerAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerRecoveryResult(WorkerRecoveryOutcome.Failed, CurrentWorkerGeneration, ErrorToThrow));

        public Task AbortRecoveryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public bool CanFallback(Exception failure, CancellationToken cancellationToken) =>
            _fallback?.CanFallback(failure, cancellationToken) == true;

        public Task<Transcript> TranscribeFallbackAsync(
            CapturedAudio audio,
            TranscriptionFallbackReason reason,
            CancellationToken cancellationToken = default) =>
            _fallback!.TranscribeFallbackAsync(audio, reason, cancellationToken);
    }

    private sealed class ScriptedFallbackEngine(string engineId) : ITranscriptionFallback
    {
        public string FallbackEngineId { get; } = engineId;
        public Func<string?>? LanguageReader { get; init; }
        public List<string?> SeenLanguages { get; } = [];

        public bool CanFallback(Exception failure, CancellationToken cancellationToken) =>
            !cancellationToken.IsCancellationRequested &&
            failure is not OperationCanceledException &&
            failure is not TranscriptionEngineException { Error.Code: AppErrorCode.TranscriptionInputTooShort };

        public Task<Transcript> TranscribeFallbackAsync(
            CapturedAudio audio,
            TranscriptionFallbackReason reason,
            CancellationToken cancellationToken = default)
        {
            var lang = LanguageReader?.Invoke();
            SeenLanguages.Add(lang);
            return Task.FromResult(new Transcript(
                audio.SessionId,
                "language-aware fallback result",
                FallbackEngineId,
                UsedFallback: true,
                DegradedError: new AppError(AppErrorCode.RuntimeProviderUnavailable, AppErrorStage.RuntimeWorker, CanRetry: true),
                RecognitionLanguage: lang));
        }
    }

    private sealed class FakeCapture : IAudioCapture, IAudioSnapshotSource
    {
        private DictationSessionId _sessionId;
        public float[] Samples { get; set; } = BuildAudio((true, 800));
        public Func<DictationSessionId, CapturedAudio>? StopAudioFactory { get; set; }
        public bool IsCapturing { get; private set; }

#pragma warning disable CS0067
        public event EventHandler<AudioLevel>? LevelChanged;
        public event EventHandler<AudioCaptureStopped>? UnexpectedStop;
#pragma warning restore CS0067

        public Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _sessionId = request.SessionId;
            IsCapturing = true;
            return Task.FromResult(new AudioOperationResult(true));
        }

        public Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(StopAudioFactory?.Invoke(_sessionId) ?? new CapturedAudio(_sessionId, Samples, SampleRate, 1));
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new AudioOperationResult(true));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) =>
            new(_sessionId, Samples, SampleRate, 1);

        public AudioSnapshot? GetRecentTail(TimeSpan maximumDuration) =>
            new(_sessionId, Samples, SampleRate, 1);
    }

    private sealed class FakeTargetProvider : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() =>
            new TargetWindowId(1, 100, "Edit", "notepad.exe");
    }

    private sealed class FakeDelivery : ITextDelivery
    {
        public List<TextDeliveryRequest> Requests { get; } = [];

        public Task<DeliveryResult> DeliverAsync(TextDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new DeliveryResult(
                SessionId: request.Text.SessionId,
                Delivered: true,
                ClipboardFallback: false,
                Route: TextDeliveryRoute.ClipboardPaste,
                ArrivalStatus: PasteArrivalStatus.Confirmed,
                DeliveredText: request.Text.Text));
        }
    }

    private sealed class RecordingView(List<DictationStatus> initial) : ISessionView, IRuntimeView
    {
        public List<DictationStatus>? ForwardTo { get; set; }
        public int RecordingProgressUpdates { get; private set; }
        public void ShowStatus(DictationStatus status) => (ForwardTo ?? initial).Add(status);
        public void ShowNotice(string title, string message, bool isError = false) { }
        public void ReportDelivery(DeliveryReport delivered, string? detectedLanguage) { }
        public void ShowMainWindow() { }
        public void ShowPreview(LivePreviewFrame? frame) { }
        public void ShowRecoveredText(RecoveryTextLoadResult result, bool undoOffered) { }
        public void ClearRecoveredText() { }
        public void NotifyHistoryChanged() { }
        public void ShowSessionBusy(SessionHolder holder) { }
        public void SetRecordingElapsed(TimeSpan elapsed) => RecordingProgressUpdates++;
        public void SetRecordingSpeechDetected(bool speechDetected) => RecordingProgressUpdates++;
        public void SetRecordingAudioLevel(float level) => RecordingProgressUpdates++;
        public void SetRecordingNotice(RecordingNoticeKind notice) => RecordingProgressUpdates++;
        public void SetRecordingSilentMicNotice(MicSilenceLevel level) => RecordingProgressUpdates++;
        public void SetRecordingSilentMicNotice(MicSilenceLevel level, bool isEndpointMuted) => RecordingProgressUpdates++;
    }

    private sealed class InMemoryRecoveryStore : IRecoveryTextStore
    {
        public RecoveryTextRecord? Current { get; private set; }
        public void SeedPending(string text) =>
            Current = new RecoveryTextRecord(DictationSessionId.Create(), DateTimeOffset.UtcNow, text);
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current is null
                ? new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing)
                : new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, Current));
        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default)
        {
            Current = record;
            return Task.FromResult(true);
        }
        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            Current = null;
            return Task.FromResult(true);
        }
    }

    private sealed class InMemoryHistoryStore : IHistoryStore
    {
        private readonly List<DictationHistoryEntry> _entries = [];
        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult([.. _entries], HistoryLoadStatus.Loaded));
        public Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            _entries.Add(entry);
            return Task.FromResult(new HistoryOperationResult(true));
        }
        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));
        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));
        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default)
        {
            _entries.Clear();
            return Task.FromResult(new HistoryOperationResult(true));
        }
    }

    private sealed class FakeSpoolStore : IRecoverySpoolStore
    {
        public List<DictationSessionId> DeletedSessions { get; } = [];
        public string DirectoryPath => Path.GetTempPath();
        public Task<IRecoverySpoolWriter?> OpenSessionAsync(
            RecoverySpoolHeader header,
            bool canPersistRecovery,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IRecoverySpoolWriter?>(new FakeSpoolWriter(header.SessionId));
        public IReadOnlyList<RecoverySpoolMetadata> ListOrphanSpools() => [];
        public Task<RecoverySpoolReadResult> ReadAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoverySpoolReadResult(false, null, [], RecoverySpoolStatus.Recording, false));
        public Task<bool> DeleteSessionAsync(DictationSessionId sessionId)
        {
            DeletedSessions.Add(sessionId);
            return Task.FromResult(true);
        }
        public Task<bool> DeleteFileAsync(string filePath) => Task.FromResult(true);

        private sealed class FakeSpoolWriter(DictationSessionId sessionId) : IRecoverySpoolWriter
        {
            public DictationSessionId SessionId { get; } = sessionId;
            public string FilePath => Path.Combine(Path.GetTempPath(), $"{SessionId.Value:N}.spool");
            public long SamplesWritten { get; private set; }
            public void EnqueueSamples(ReadOnlyMemory<float> samples) => SamplesWritten += samples.Length;
            public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task MarkFinalizingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task DiscardAndDeleteAsync() => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeRunState : IApplicationRunStateStore
    {
        public Task<ApplicationRunStartResult> BeginRunAsync(DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationRunStartResult(Guid.NewGuid(), RunStateLoadStatus.Started, PreviousRunWasDictating: false));
        public Task<bool> HeartbeatAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<bool> SetDictationActiveAsync(Guid runId, bool active, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<bool> NoteSystemEndingAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<bool> CompleteRunAsync(Guid runId, DateTimeOffset timestamp, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<bool> CompleteRunAsync(Guid runId, DateTimeOffset timestamp, PublicationFence fence, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class RecordingLog : IAppLogger
    {
        private readonly object _lock = new();
        public List<AppLogEntry> Entries { get; } = [];
        public IReadOnlyList<AppEventCode> Codes
        {
            get
            {
                lock (_lock)
                {
                    return [.. Entries.Select(entry => entry.Event)];
                }
            }
        }
        public IReadOnlyList<string> SerializedLines
        {
            get
            {
                lock (_lock)
                {
                    return [.. Entries.Select(entry => $"{entry.Event}:{entry.Failure}:{entry.ErrorCode}:{entry.ElapsedMilliseconds}")];
                }
            }
        }
        public void Write(AppLogEntry entry)
        {
            lock (_lock)
            {
                Entries.Add(entry);
            }
        }
    }

    private sealed class UnlimitedAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(true, new Lease()));

        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class HealthyProbe : ISystemResourceProbe
    {
        public SystemResourceSnapshot Probe() =>
            new(8L * 1024 * 1024 * 1024, 16UL * 1024 * 1024 * 1024, 20u, true);
    }
}
