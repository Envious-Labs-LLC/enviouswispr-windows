using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The executor decides; the shell acts. These tests drive the real state machine with a fake microphone
/// and a fake shell that writes down every effect in the order it was asked for, so the order of effects
/// the old handler had is asserted rather than assumed.
/// </summary>
public sealed class DictationSessionExecutorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CriticalMemoryNeverOpensCapture()
    {
        var (executor, capture, effects, _, world) = BuildWithFinalization(resources: LowMemory);

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Null(result.Session);
        Assert.Equal(0, capture.StartCount);
        Assert.Equal(["RecordResourcePressure:LowMemory", "ShowMemoryCritical", "RecordDictationEdge"], effects.Trace);
        Assert.False(world.Persistence.CanPersistRecovery, "low memory with low disk: the copy is refused too");
    }

    [Fact]
    public async Task PressingRecordWhileRecoveryIsPendingClearsItAndStartsRecording()
    {
        // MACOS NEVER REFUSES A PRESS FOR WAITING WORDS. The new recording supersedes the recovery
        // copy only once the controller confirms the new recording actually started.
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        world.Persistence.HasPendingRecovery = true;

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.False(world.Persistence.HasPendingRecovery, "the waiting recovery is superseded");
        Assert.Equal(1, capture.StartCount);
        Assert.Equal(1, world.Resources.Probes);
        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        Assert.Same(controller.CurrentSession, result.Session);
        Assert.Equal(
            ["ShowTransitionStatus:Started", "RecordTransition:Started", "ClearRecoveryText", "RecordingSettings", "Background:Start", "RecordDictationEdge"],
            effects.Trace);
    }

    [Fact]
    public async Task EveryStartedRecordingPreloadsTheSpeechEngineAndARefusedOneDoesNot()
    {
        var (executor, capture, effects, _, _) = BuildWithFinalization();
        capture.StartResultFactory = _ => new AudioOperationResult(Succeeded: false);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        Assert.Equal(0, effects.Preloads);

        capture.StartResultFactory = _ => new AudioOperationResult(Succeeded: true);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        Assert.Equal(1, effects.Preloads);
    }

    [Fact]
    public async Task CriticalMemoryOrFailedStartKeepsPendingRecoveryIntact()
    {
        // A press that never opens a replacement recording must never delete the waiting copy.
        var (lowMemExecutor, _, _, _, lowMemWorld) = BuildWithFinalization(resources: LowMemory);
        lowMemWorld.Persistence.HasPendingRecovery = true;

        await lowMemExecutor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.True(lowMemWorld.Persistence.HasPendingRecovery, "low memory refused the press, so the words stay");

        var (failedStartExecutor, capture, _, _, failedWorld) = BuildWithFinalization();
        failedWorld.Persistence.HasPendingRecovery = true;
        capture.StartResultFactory = _ => new AudioOperationResult(Succeeded: false);

        await failedStartExecutor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.True(failedWorld.Persistence.HasPendingRecovery, "a failed microphone start never discards recovery");
    }

    [Fact]
    public async Task LowDiskDisablesRecoveryPersistenceOnly()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization(resources: LowDisk);
        effects.EscapeRecoveryEnabled = true;
        bool? persistenceAllowedAsCaptureOpened = null;
        capture.StartResultFactory = _ =>
        {
            persistenceAllowedAsCaptureOpened = world.Persistence.CanPersistRecovery;
            return new AudioOperationResult(Succeeded: true);
        };

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(1, capture.StartCount);
        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        Assert.True(executor.EscapeRecoveryForSession, "the recording carries the setting it was started with");
        Assert.False(persistenceAllowedAsCaptureOpened, "the persistence owner is told before the microphone opens");
        Assert.False(world.Persistence.CanPersistRecovery);
        Assert.Equal(
            ["RecordResourcePressure:LowDiskSpace", "ShowDiskLow", "ShowTransitionStatus:Started", "RecordTransition:Started", "RecordingSettings", "Background:Start", "RecordDictationEdge"],
            effects.Trace);
        Assert.Equal(controller.CurrentSession?.Id, TracingBackgroundWork.StartedSession);
        Assert.Same(controller.CurrentSession, result.Session);
    }

    [Fact]
    public async Task APreviewWhoseEngineRefusedItsStopIsEndedByForceBeforeTheFinalTranscription()
    {
        // PREVIEW RELEASES ITS RESOURCES BEFORE FINAL ASR, AND A REFUSED STOP IS NOT A RELEASE. The
        // stop reports the preview still running - its worker there, its lease held; the executor
        // ends the worker under its own deadline before the finalisation is invoked, and says nothing
        // when the abort saw it go.
        var (executor, _, effects, _, _) = BuildWithFinalization();
        var background = TracingBackgroundWork.Instance!;
        background.UnboundedStopReport = new BackgroundStopReport(StopOutcome.Completed, StopOutcome.Completed, StopOutcome.StillRunning);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(
            ["ShowProcessing", "Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "Background:AbortPreview:3s", "Finalize:recoveryOnly=False", "RecordDictationEdge"],
            effects.Trace);

        // A KILL NOT SEEN THROUGH IS ASKED FOR ONCE MORE - the second attempt kills again and watches
        // again - and a worker seen gone then is a release like any other.
        var (slow, _, slowEffects, _, _) = BuildWithFinalization();
        var slowBackground = TracingBackgroundWork.Instance!;
        slowBackground.UnboundedStopReport = new BackgroundStopReport(StopOutcome.Completed, StopOutcome.Completed, StopOutcome.StillRunning);
        slowBackground.AbortOutcomes.Clear();
        slowBackground.AbortOutcomes.AddRange([StopOutcome.StillRunning, StopOutcome.Completed]);
        await slow.ExecuteAsync(Press(), CancellationToken.None);
        slowEffects.Trace.Clear();

        await slow.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(
            ["ShowProcessing", "Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "Background:AbortPreview:3s", "Background:AbortPreview:3s", "Finalize:recoveryOnly=False", "RecordDictationEdge"],
            slowEffects.Trace);
    }

    [Fact]
    public async Task APreviewWorkerNotSeenGoneAfterTwoKillsEndsTheDictationAsAFailedSessionRatherThanTranscribingBesideIt()
    {
        // THE FINAL ENGINE IS NOT PUT BESIDE A WORKER NOBODY HAS SEEN LEAVE. Both kills went unseen;
        // the preview's failure is recorded, the finalisation is never invoked, and the session is
        // reset as a failed one with the runtime's own error - the words are not transcribed on a
        // resource a worker may still be on.
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        var background = TracingBackgroundWork.Instance!;
        background.UnboundedStopReport = new BackgroundStopReport(StopOutcome.Completed, StopOutcome.Completed, StopOutcome.StillRunning);
        background.AbortOutcomes.Clear();
        background.AbortOutcomes.Add(StopOutcome.StillRunning);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Empty(world.Finalization.Finalized);
        Assert.Null(controller.CurrentSession);
        Assert.Equal(
            [
                "ShowProcessing", "Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop",
                "Background:AbortPreview:3s", "Background:AbortPreview:3s", "RecordPreviewStillRunning",
                "Background:StopWatchdog", "Background:Stop",
                "RecordSessionRecovered:RuntimeResourceBusy", "ShowPendingRecovery", "ShowSessionRecovered:Failed", "RecordDictationEdge",
            ],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
        Assert.Equal(1, capture.StopCount);
    }

    [Fact]
    public async Task AReleaseStopsTheWatchdogFirstAndFinalisesExactlyOnce()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(0, capture.CancelCount);
        Assert.Equal(
            ["ShowProcessing", "Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "Finalize:recoveryOnly=False", "RecordDictationEdge"],
            effects.Trace);
        Assert.Single(finalization.Finalized);
        Assert.Equal([0.2f], finalization.Finalized[0].Samples.ToArray());
        Assert.Equal(DictationSessionState.Finalizing, result.Session?.State);
    }

    [Fact]
    public async Task EscapeWithRecoveryOnReleasesAndFinalisesForRecoveryOnly()
    {
        var (executor, capture, effects, _) = Build();
        effects.EscapeRecoveryEnabled = true;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Cancelled), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(0, capture.CancelCount);
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "Finalize:recoveryOnly=True", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task EscapeWithRecoveryOffCancelsStopsBackgroundWorkAndResets()
    {
        var (executor, capture, effects, controller) = Build();
        effects.EscapeRecoveryEnabled = false;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Cancelled), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(DictationSessionState.Cancelled, result.Session?.State);
        Assert.Equal(0, capture.StopCount);
        Assert.Equal(1, capture.CancelCount);
        Assert.Null(controller.CurrentSession);
        Assert.False(executor.EscapeRecoveryForSession);
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:Cancelled", "Background:Stop", "ShowTransitionStatus:Cancelled", "RecordDictationEdge"],
            effects.Trace);
    }

    [Fact]
    public async Task EscapeWhileAStuckMicrophoneIsStoppingStillThrowsTheTakeAway()
    {
        using var driver = new ManualResetEventSlim();
        var escaped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DictationSessionExecutor? pressed = null;
        // Escape is pressed as the stop begins: pressed after it, a slow machine may already have given the driver up.
        var recorder = new WasapiAudioCaptureTests.FakeRecorderSession
        {
            HangStop = driver,
            OnStop = () => escaped.TrySetResult(pressed!.TryCancelProcessingForEscape()),
        };
        await using var microphone = new WasapiAudioCapture(
            new WasapiAudioCaptureTests.FakeRecorderFactory(recorder),
            TimeSpan.FromSeconds(1),
            deviceCallLimit: TimeSpan.FromMilliseconds(500));
        var (executor, _, _, _, world) = BuildWithFinalization(microphone: microphone);
        pressed = executor;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        recorder.Emit(0.25f);

        var release = Task.Run(() => executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None));
        try
        {
            Assert.True(await escaped.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            await release.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            driver.Set();
        }

        // Either it was never handed on, or it was handed on already cancelled: no words come of it.
        Assert.True(world.Finalization.Token is null or { IsCancellationRequested: true });
    }

    [Fact]
    public async Task AReleaseWithNothingRecordingIsIgnoredAndStillShowsAStatus()
    {
        var (executor, _, effects, _) = Build();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Null(result.Session);
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:Ignored", "ShowTransitionStatus:Ignored", "RecordDictationEdge"],
            effects.Trace);
    }

    [Fact]
    public async Task ATransitionThatThrowsIsRecordedAndRecoveredAsAFailure()
    {
        var (executor, capture, effects, _) = Build();
        capture.StartResultFactory = _ => throw new InvalidOperationException("synthetic microphone failure");

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Equal(
            ["ShowTransitionStatus:Started", "CancelRecordingCue", "RecordSessionFailure", "Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:InvalidTransition", "ShowPendingRecovery", "ShowSessionRecovered:Failed", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task ATransitionThatTimesOutIsRecoveredAsATimeout()
    {
        var (executor, capture, effects, _) = Build();
        capture.StartResultFactory = _ => throw new OperationCanceledException("synthetic deadline");

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Equal(
            ["ShowTransitionStatus:Started", "CancelRecordingCue", "Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:SessionTimedOut", "ShowPendingRecovery", "ShowSessionRecovered:TimedOut", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task RecoveryStopsBackgroundThenAbortsAndResetsOnce()
    {
        // A FINALISATION THAT FAILS LEAVES A SESSION IN FINALIZING. The recovery stops the background
        // work first, then aborts and resets the controller exactly once, then records and shows the
        // recovery; nothing is left for a second pass to find.
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var recording = controller.CurrentSession;
        effects.Trace.Clear();
        world.Finalization.Throws = true;
        var states = new List<DictationSessionState>();
        controller.SessionChanged += (_, snapshot) => states.Add(snapshot.State);
        // The first stop is the finalisation's own; the recovery's is the second, and it is held so
        // that what the controller looks like while the background work is still stopping is visible.
        TracingBackgroundWork.Instance!.HoldStop = true;
        TracingBackgroundWork.Instance.HoldFromCall = 2;

        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        await TracingBackgroundWork.Instance.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DictationSessionState.Finalizing, controller.CurrentSession?.State);
        Assert.Equal([DictationSessionState.Finalizing], states);
        Assert.DoesNotContain(effects.Trace, entry => entry.StartsWith("RecordSessionRecovered:", StringComparison.Ordinal));

        TracingBackgroundWork.Instance.AllowStopExit.SetResult();
        var result = await release.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Null(controller.CurrentSession);
        Assert.Equal(recording?.Id, result.Session?.Id);
        // Finalizing on the release, Failed on the abort, then the reset - one abort, one reset, both
        // after the held stop was let go.
        Assert.Equal([DictationSessionState.Finalizing, DictationSessionState.Failed], states);
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(0, capture.CancelCount);
        var recoveryStopped = effects.Trace.LastIndexOf("Background:Stop");
        var recovered = effects.Trace.IndexOf("RecordSessionRecovered:InvalidTransition");
        Assert.True(recoveryStopped > effects.Trace.IndexOf("Finalize:recoveryOnly=False"), "the recovery's stop follows the failed finalisation");
        Assert.True(recovered > recoveryStopped, "the recovery is recorded only after the background work is stopped");
        Assert.Equal(1, effects.Trace.Count(entry => entry.StartsWith("RecordSessionRecovered:", StringComparison.Ordinal)));
        Assert.Equal(1, effects.Trace.Count(entry => entry == "ShowPendingRecovery"));
        Assert.Equal(["RecordSessionRecovered:InvalidTransition", "ShowPendingRecovery", "ShowSessionRecovered:Failed", "RecordDictationEdge"], effects.Trace[recovered..]);
    }

    [Fact]
    public async Task AFinalisationThatThrowsIsRecoveredBeforeItsDeadlineIsReleased()
    {
        var (executor, _, effects, controller, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var recording = controller.CurrentSession;
        effects.Trace.Clear();
        finalization.Throws = true;

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Equal(recording?.Id, result.Session?.Id);
        // THE ORDER IS THE POINT: recovery runs while the deadline is still armed, then the deadline is
        // released, then the edge - exactly as the shell always did it. Lock/suspend and shutdown cancel
        // that deadline from their own callbacks and must still find it during the recovery.
        Assert.Equal(
            ["ShowProcessing", "Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "Finalize:recoveryOnly=False", "RecordSessionFailure", "Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:InvalidTransition", "ShowPendingRecovery", "ShowSessionRecovered:Failed", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
        Assert.True(effects.DeadlineArmedDuringRecovery, "recovery ran after the deadline had already been released");
    }

    [Fact]
    public async Task WindowsLockingMidRecordingReleasesAndKeepsTheAudioAsAKeyReleaseWould()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var recording = controller.CurrentSession;
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(Interruption(SystemLifecycleTransition.SessionLocked), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(recording?.Id, result.Session?.Id);
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(0, capture.CancelCount);
        // The order the shell's lifecycle callback had: watchdog off, release, then the same
        // finalisation a key release gets, told which transition it is preserving for so the status is
        // shown after the loops have stopped and before transcription, where it always was.
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "ShowInterruptionPreserving:SessionLocked", "Finalize:recoveryOnly=False", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
        Assert.Single(finalization.Finalized);
    }

    [Fact]
    public async Task PressShowsRecordingPillAndCueBeforeCaptureDeviceOpens()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        world.Persistence.HasPendingRecovery = true;
        var holdStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.HoldStart = holdStart;

        var pressTask = executor.ExecuteAsync(Press(), CancellationToken.None);

        await effects.StartedShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pressTask.IsCompleted);
        Assert.Equal(["ShowTransitionStatus:Started"], effects.Trace);
        Assert.True(world.Persistence.HasPendingRecovery, "pending recovery waits until capture start is confirmed");

        holdStart.SetResult();
        var result = await pressTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Equal(1, effects.Trace.Count(entry => entry == "ShowTransitionStatus:Started"));
    }

    [Fact]
    public async Task FailedCaptureStartCancelsOptimisticCueAndKeepsPendingRecovery()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        world.Persistence.HasPendingRecovery = true;
        capture.StartResultFactory = _ => new AudioOperationResult(Succeeded: false);

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Null(controller.CurrentSession);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.Equal(
            [
                "ShowTransitionStatus:Started",
                "RecordTransition:Failed",
                "CancelRecordingCue",
                "Background:Stop",
                "ShowTransitionStatus:Failed",
                "RecordDictationEdge",
            ],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task PressReleaseShowsProcessingAndStopCueBeforeCaptureStops()
    {
        var (executor, capture, effects, controller, _) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        var holdStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.HoldStop = holdStop;

        var releaseTask = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        await effects.ProcessingShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await capture.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(releaseTask.IsCompleted);
        Assert.Equal("ShowProcessing", effects.Trace[0]);
        Assert.DoesNotContain("RecordTransition:FinalizeReady", effects.Trace);

        holdStop.SetResult();
        var result = await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(DictationSessionState.Finalizing, controller.CurrentSession?.State);
        Assert.DoesNotContain("ShowTransitionStatus:FinalizeReady", effects.Trace);
        Assert.Contains("Finalize:recoveryOnly=False", effects.Trace);
    }

    [Fact]
    public async Task SpuriousReleaseWhileIdleDoesNotFlashProcessing()
    {
        var (executor, _, effects, controller, _) = BuildWithFinalization();

        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Null(controller.CurrentSession);
        Assert.DoesNotContain("ShowProcessing", effects.Trace);
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:Ignored", "ShowTransitionStatus:Ignored", "RecordDictationEdge"],
            effects.Trace);
    }

    [Fact]
    public async Task AnInterruptionWhoseReleaseFailsLetsGoOfTheEscapeSettingBeforeRecovering()
    {
        // ESCAPE RECOVERY WAS ON WHEN THE RECORDING STARTED. Windows locks, the microphone hands back an
        // error and no audio, so the release fails and nothing is finalised. The shell cleared the
        // setting at the transition; so must the executor, or the next recording inherits it.
        var (executor, capture, effects, controller) = Build();
        effects.EscapeRecoveryEnabled = true;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        Assert.True(executor.EscapeRecoveryForSession);
        effects.Trace.Clear();
        capture.StopAudioFactory = id => new CapturedAudio(
            id,
            ReadOnlyMemory<float>.Empty,
            SampleRate: 16_000,
            Channels: 1,
            AudioCaptureOutcome.Interrupted,
            new AppError(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true));
        bool? escapeAsRecoveryRan = null;
        effects.OnSessionRecovered = () => escapeAsRecoveryRan = executor.EscapeRecoveryForSession;

        var result = await executor.ExecuteAsync(Interruption(SystemLifecycleTransition.SessionLocked), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Null(controller.CurrentSession);
        Assert.False(executor.EscapeRecoveryForSession);
        Assert.False(escapeAsRecoveryRan, "the setting was still held when the recovery ran");
        Assert.Equal("RecordTransition:Failed", effects.Trace[1]);
        Assert.Contains("RecordSessionRecovered:Cancelled", effects.Trace);
    }

    [Fact]
    public async Task WindowsSuspendingWithNothingRecordingDoesNothingButRecordTheEdge()
    {
        // The shell's callback returned when there was no session; so does the command, and the
        // edge is still recorded in its finally, as it was.
        var (executor, capture, effects, _) = Build();

        var result = await executor.ExecuteAsync(Interruption(SystemLifecycleTransition.Suspending), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Ignored, result.Disposition);
        Assert.Equal(0, capture.StopCount);
        Assert.Equal(["RecordDictationEdge"], effects.Trace);
    }

    [Fact]
    public async Task WindowsLockingMidFinalisationResetsSafelyAndSaysSo()
    {
        // A session that is finalising is not recording: the interruption recovers it as the shell
        // did - stops everything, aborts, resets, and says Windows interrupted it.
        var (executor, capture, effects, controller) = Build();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        await controller.ReleaseAsync();
        Assert.Equal(DictationSessionState.Finalizing, controller.CurrentSession?.State);
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(Interruption(SystemLifecycleTransition.SessionLocked), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(1, capture.StopCount);
        Assert.Equal(["Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:Cancelled", "ShowPendingRecovery", "ShowSessionRecovered:Interrupted", "RecordDictationEdge"], effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task AnExpiredInterruptionSaysRecoveryIsPendingAndTouchesNothing()
    {
        // The coordinator decides that an interruption waited too long; the executor is told and
        // says so, outside the session, as the shell said it when its five-second gate wait failed.
        var (executor, capture, effects, controller) = Build();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        await executor.ExpireAsync(Interruption(SystemLifecycleTransition.SessionLocked));

        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        Assert.Equal(0, capture.StopCount);
        Assert.Equal(["ShowInterruptionPending"], effects.Trace);
    }

    [Fact]
    public async Task AnInterruptionThatWaitedBehindATakeStillBeingWorkedOnSaysNothing()
    {
        var (executor, _, effects, _, _) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var background = TracingBackgroundWork.Instance!;
        background.HoldStop = true;
        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        await background.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        effects.Trace.Clear();

        await executor.ExpireAsync(Interruption(SystemLifecycleTransition.SessionLocked));

        Assert.DoesNotContain("ShowInterruptionPending", effects.Trace);
        background.AllowStopExit.SetResult();
        await release.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TheTeardownHandsOneDeadlineDownAsWhatIsLeftOfItAndJoinsTheDisposalUnderTheRest()
    {
        // ONE DEADLINE, NOT ONE PER OWNER. The watchdog's stop takes a second, the background's stop
        // takes another; each was handed what was left when it began, and the disposal after them is
        // joined under the remainder. THE DISPOSAL'S ORDER IS THE EXECUTOR'S: the shell's observers
        // off the capture, then the controller (its capture with it), then the shell's references,
        // then the delivery route. The report says every owner and the disposal finished.
        var clock = new Deterministic.ManualClock();
        var (executor, capture, effects, _, _) = BuildWithFinalization(clock: clock);
        var background = TracingBackgroundWork.Instance!;
        background.SpendOnStop = () => clock.Advance(TimeSpan.FromSeconds(1));
        capture.OnDispose = () => effects.Trace.Add("Capture:Dispose");

        var report = await executor.TearDownAsync(TimeSpan.FromSeconds(4)).WaitAsync(Patience);

        Assert.Equal(
            [
                "Background:StopWatchdog:4s", "Background:StopWatchdog", "Background:Stop:3s", "Background:Stop",
                "DetachCaptureObservers", "Capture:Dispose", "ReleaseSession", "DisposeDeliveryRoute",
            ],
            effects.Trace);
        Assert.Equal(StopOutcome.Completed, report.Watchdog);
        Assert.True(report.Background.Completed);
        Assert.Equal(StopOutcome.Completed, report.Disposal);
        Assert.False(report.DisposalFaulted);
        Assert.True(report.Completed);
    }

    [Fact]
    public async Task TheDisposalCancelsARecordingStillOpenBeforeTheCaptureGoes()
    {
        // THE CONTROLLER'S DISPOSAL IS PART OF THE SEQUENCE, NOT AN OPAQUE EFFECT: a recording still
        // open when the teardown runs is cancelled by the controller before its capture is disposed.
        var (executor, capture, effects, controller, _) = BuildWithFinalization(clock: new Deterministic.ManualClock());
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        effects.Trace.Clear();
        capture.OnDispose = () => effects.Trace.Add("Capture:Dispose");

        var report = await executor.TearDownAsync(TimeSpan.FromSeconds(4)).WaitAsync(Patience);

        Assert.Equal(1, capture.CancelCount);
        Assert.Equal(
            ["Background:StopWatchdog:4s", "Background:StopWatchdog", "Background:Stop:4s", "Background:Stop", "DetachCaptureObservers", "Capture:Dispose", "ReleaseSession", "DisposeDeliveryRoute"],
            effects.Trace);
        Assert.True(report.Completed);
    }

    [Fact]
    public async Task AStepOfTheDisposalThatThrowsIsRecordedAndTheStepsAfterItStillRun()
    {
        // A FAULT IS OVER, NOT OUTSTANDING. The route's disposal throws: it is recorded, the sequence
        // has already let the references go, and the report says the disposal finished and faulted -
        // so the shutdown is quiescent but not clean.
        var (executor, capture, effects, _, _) = BuildWithFinalization(clock: new Deterministic.ManualClock());
        capture.OnDispose = () => throw new InvalidOperationException("the device is gone");
        effects.DisposeDeliveryRouteThrows = true;

        var report = await executor.TearDownAsync(TimeSpan.FromSeconds(4)).WaitAsync(Patience);

        Assert.Equal(
            [
                "Background:StopWatchdog:4s", "Background:StopWatchdog", "Background:Stop:4s", "Background:Stop",
                "DetachCaptureObservers", "RecordTeardownFailure", "ReleaseSession", "DisposeDeliveryRoute", "RecordTeardownFailure",
            ],
            effects.Trace);
        Assert.Equal(StopOutcome.Completed, report.Disposal);
        Assert.True(report.DisposalFaulted);
        Assert.True(report.Completed);
        var shutdown = new ShutdownReport(ShutdownOutcome.Quiescent, false, false, false, 0, report);
        Assert.True(shutdown.SessionQuiescent);
        Assert.False(shutdown.Clean);
    }

    [Fact]
    public async Task TheDisposalIsNotRunBehindAnOwnerThatHadNotFinished()
    {
        // AN OWNER STILL RUNNING STILL USES WHAT THE DISPOSAL WOULD DISPOSE. The preview outlived its
        // deadline: the capture and the controller are its, the disposal is not run, and the
        // report says which owner and that the disposal did not run - the teardown is not complete.
        var (executor, _, effects, _) = Build();
        TracingBackgroundWork.Instance!.BoundedStopReport = new BackgroundStopReport(
            StopOutcome.Completed, StopOutcome.Completed, StopOutcome.StillRunning);

        var report = await executor.TearDownAsync(TimeSpan.FromSeconds(4)).WaitAsync(Patience);

        Assert.DoesNotContain("DetachCaptureObservers", effects.Trace);
        Assert.DoesNotContain("ReleaseSession", effects.Trace);
        Assert.Equal(StopOutcome.StillRunning, report.Background.Preview);
        Assert.Null(report.Disposal);
        Assert.False(report.Completed);
    }

    [Fact]
    public async Task ATeardownGivenNothingLeftStillStopsAndObservesEveryOwnerAndWaitsForNone()
    {
        // ZERO IS A DEADLINE, NOT A REFUSAL. The budget the shutdown had is spent; the teardown is
        // still asked for, so every owner is cancelled and looked at - a finished one reports
        // finished - and the disposal is issued and observed at once: one held inside the capture's
        // disposal is reported still running rather than waited for, on a clock nobody advances.
        var clock = new Deterministic.ManualClock();
        var (executor, capture, effects, _, _) = BuildWithFinalization(clock: clock);
        capture.HoldDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var report = await executor.TearDownAsync(TimeSpan.Zero).WaitAsync(Patience);

        Assert.Equal(
            ["Background:StopWatchdog:0s", "Background:StopWatchdog", "Background:Stop:0s", "Background:Stop", "DetachCaptureObservers"],
            effects.Trace);
        Assert.Equal(StopOutcome.Completed, report.Watchdog);
        Assert.True(report.Background.Completed);
        Assert.Equal(StopOutcome.StillRunning, report.Disposal);
        Assert.False(report.DisposalFaulted);
        Assert.False(report.Completed);
        capture.HoldDispose.SetResult();
    }

    [Fact]
    public async Task ADisposalThatOutlivesWhatIsLeftIsReportedNotWaitedFor()
    {
        // THE DISPOSAL IS UNDER THE SAME DEADLINE. Two seconds of four are left when it is issued; the
        // capture's disposal is still held when they pass; the report says so and the teardown returns.
        var clock = new Deterministic.ManualClock();
        var (executor, capture, effects, _, _) = BuildWithFinalization(clock: clock);
        TracingBackgroundWork.Instance!.SpendOnStop = () => clock.Advance(TimeSpan.FromSeconds(1));
        capture.HoldDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var teardown = executor.TearDownAsync(TimeSpan.FromSeconds(4));
        await clock.WhenRegistered(1).WaitAsync(Patience);
        Assert.False(teardown.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(2));

        var report = await teardown.WaitAsync(Patience);
        Assert.Equal(StopOutcome.StillRunning, report.Disposal);
        Assert.False(report.Completed);
        Assert.Contains("DetachCaptureObservers", effects.Trace);
        Assert.DoesNotContain("ReleaseSession", effects.Trace);
        capture.HoldDispose.SetResult();
    }

    [Fact]
    public async Task AfterAdmissionClosedAFinalisationKeepsItsWordsAndDeliversNothing()
    {
        // THE APP IS LEAVING. A finalisation that starts after admission closed runs for recovery only -
        // the words are kept, nothing is pasted into whatever is in front - and the runner is told
        // that a delivery not yet issued is not to be issued.
        var (executor, _, effects, _, world) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();

        executor.Close();
        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.True(world.Finalization.DeliveryClosed, "the runner was told delivery is closed");
        Assert.Contains("Finalize:recoveryOnly=True", effects.Trace);
    }

    [Fact]
    public async Task ADisposedDependencyWhileTheSessionIsLiveIsAnOrdinaryFailureAndIsRecovered()
    {
        // TORN DOWN IS A STATE, NOT AN EXCEPTION TYPE. A shell effect that throws ObjectDisposedException
        // while nothing has been torn down is a bug in the shell, and it gets the ordinary recovery.
        var (executor, _, effects, _) = Build();
        TracingBackgroundWork.StartThrows = new ObjectDisposedException("a status line");

        var result = await executor.ExecuteAsync(Press(), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Equal(
            ["ShowTransitionStatus:Started", "RecordTransition:Started", "RecordingSettings", "Background:Start", "CancelRecordingCue", "RecordSessionFailure", "Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:InvalidTransition", "ShowPendingRecovery", "ShowSessionRecovered:Failed", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task TheProcessingDeadlineIsArmedBeforeTheBackgroundStopAndCoversIt()
    {
        var clock = new Deterministic.ManualClock();
        var (executor, _, _, _, world) = BuildWithFinalization(processingDeadline: TimeSpan.FromMinutes(3), clock: clock);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var background = TracingBackgroundWork.Instance!;
        background.HoldStop = true;
        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        await background.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(executor.IsProcessing);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.False(release.IsCompleted);
        Assert.False(executor.HasRetainedCleanup);
        var registered = clock.Registered;
        clock.Advance(TimeSpan.FromMinutes(3));
        await background.OrdinaryCancellation.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.WhenRegistered(registered + 1).WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionCommandDisposition.Failed, (await release.WaitAsync(TimeSpan.FromSeconds(10))).Disposition);
        Assert.True(executor.HasRetainedCleanup);
        Assert.True(executor.IsProcessing);
        var teardown = await executor.TearDownAsync(TimeSpan.Zero);
        Assert.Null(teardown.Disposal);
        Assert.False(teardown.Background.Completed);
        Assert.Null(world.Finalization.Token);
        var join = executor.JoinRetainedCleanupAsync();
        Assert.False(join.IsCompleted);
        background.AllowStopExit.SetResult();
        Assert.True(await join.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(executor.IsProcessing);
    }

    [Fact]
    public async Task CancellingProcessingReachesAFinalisationInFlightAndAStopStillRunning()
    {
        // THE SHELL'S EXIT CANCELS THE FINALISATION IN FLIGHT AT ONCE, and a stop still running when
        // it does finds the deadline already armed, so the token the finalisation is then handed is
        // cancelled.
        var (executor, _, effects, _, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();
        TracingBackgroundWork.Instance!.HoldStop = true;

        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        await TracingBackgroundWork.Instance.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        executor.CancelProcessing();
        TracingBackgroundWork.Instance.AllowStopExit.SetResult();

        var result = await release.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Null(finalization.Token);
        Assert.Contains("RecordSessionRecovered:SessionTimedOut", effects.Trace);
        Assert.Contains("ShowSessionRecovered:TimedOut", effects.Trace);
    }

    [Fact]
    public async Task TheDeadlineIsHeldThroughARecoveryStillRunningAndReleasedWhenItEnds()
    {
        // A FINALISATION THAT FAILED IS BEING RECOVERED, and the recovery is itself waiting on the
        // background work. An exit arriving now still finds the deadline to cancel; the deadline is
        // held for the whole of the recovery and let go only when the command ends.
        var (executor, _, effects, _, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();
        finalization.Throws = true;
        // The first stop is the finalisation's own; the second is the recovery's, and that is the
        // one held.
        TracingBackgroundWork.Instance!.HoldStop = true;
        TracingBackgroundWork.Instance.HoldFromCall = 2;
        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        await finalization.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TracingBackgroundWork.Instance.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(executor.IsProcessing, "the deadline is still held while the recovery runs");
        executor.CancelProcessing();
        Assert.True(finalization.Token!.Value.IsCancellationRequested);
        Assert.True(executor.IsProcessing, "cancelling does not release; the command's end does");

        TracingBackgroundWork.Instance.AllowStopExit.SetResult();
        var result = await release.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.False(executor.IsProcessing);
        Assert.Contains("RecordSessionRecovered:InvalidTransition", effects.Trace);
        Assert.Contains("ShowSessionRecovered:Failed", effects.Trace);
    }

    [Fact]
    public async Task ACancelRacingTheFinalisationsCompletionEndsCleanlyEitherWay()
    {
        // THE TWO ENDINGS RACE AND NEITHER MAY THROW OUT: the finalisation is held; it is released
        // and cancelled in the same breath. Whichever wins, the command ends with the deadline
        // released and no disposal exception escaping the executor.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var (executor, _, effects, _, world) = BuildWithFinalization();
        var finalization = world.Finalization;
            await executor.ExecuteAsync(Press(), CancellationToken.None);
            finalization.Hold = true;
            var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
            await finalization.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var cancel = Task.Run(executor.CancelProcessing);
            finalization.AllowExit.SetResult();
            await cancel;
            var result = await release.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Contains(result.Disposition, new[] { SessionCommandDisposition.Applied, SessionCommandDisposition.Failed });
            Assert.False(executor.IsProcessing);
            executor.CancelProcessing();
            Assert.Contains("RecordDictationEdge", effects.Trace);
        }
    }

    [Fact]
    public async Task CancellingProcessingWithNothingInFlightDoesNothing()
    {
        var (executor, _, effects, _) = Build();

        executor.CancelProcessing();

        Assert.False(executor.IsProcessing);
        Assert.Empty(effects.Trace);
    }

    [Fact]
    public async Task AnInterruptionWhoseFinalisationThrowsIsRecoveredAsAnInterruptionFailure()
    {
        var (executor, _, effects, _, world) = BuildWithFinalization();
        var finalization = world.Finalization;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        effects.Trace.Clear();
        finalization.Throws = true;

        var result = await executor.ExecuteAsync(Interruption(SystemLifecycleTransition.SessionLocked), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Equal(
            ["Background:StopWatchdog", "RecordTransition:FinalizeReady", "Background:Stop", "ShowInterruptionPreserving:SessionLocked", "Finalize:recoveryOnly=False", "RecordInterruptionFailure", "Background:StopWatchdog", "Background:Stop", "RecordSessionRecovered:InvalidTransition", "ShowPendingRecovery", "ShowSessionRecovered:InterruptionFailed", "RecordDictationEdge"],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
        Assert.True(effects.DeadlineArmedDuringRecovery, "recovery ran after the deadline had already been released");
    }

    [Fact]
    public async Task ATimeoutForTheRecordingStillInFlightStopsAndTranscribesGracefully()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var recording = controller.CurrentSession!;
        effects.Trace.Clear();

        var result = await executor.ExecuteAsync(Timeout(recording.Id), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Applied, result.Disposition);
        Assert.Equal(recording.Id, result.Session?.Id);
        Assert.Equal(0, capture.CancelCount);
        Assert.Equal(1, capture.StopCount);
        Assert.Single(world.Finalization.Finalized);
        Assert.True(world.Finalization.LastMaxDurationReached);
        Assert.Equal(
            [
                "RecordRecordingTimedOut:SessionTimedOut",
                "ShowMaxDurationTranscribing",
                "Background:StopWatchdog",
                "RecordTransition:FinalizeReady",
                "Background:Stop",
                "Finalize:recoveryOnly=False",
                "RecordDictationEdge",
            ],
            effects.Trace.Where(entry => !entry.StartsWith("Background:Stop:", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task ComputeFinalizationDeadlineScalesLongAudioOnlyWhenDefaultDeadlineIsActive()
    {
        var defaultExecutor = Build().Executor;
        Assert.Equal(TimeSpan.FromMinutes(3), defaultExecutor.ComputeFinalizationDeadline(sampleCount: 16_000 * 10, sampleRate: 16_000));
        Assert.Equal(TimeSpan.FromSeconds(120 + (3600 * 0.5)), defaultExecutor.ComputeFinalizationDeadline(sampleCount: 16_000 * 3600, sampleRate: 16_000));
        Assert.Equal(TimeSpan.FromMinutes(35), defaultExecutor.ComputeFinalizationDeadline(sampleCount: 16_000 * 10_000, sampleRate: 16_000));

        var customExecutor = BuildWithFinalization(processingDeadline: TimeSpan.FromSeconds(5)).Executor;
        Assert.Equal(TimeSpan.FromSeconds(5), customExecutor.ComputeFinalizationDeadline(sampleCount: 16_000 * 3600, sampleRate: 16_000));
    }

    [Fact]
    public async Task ATimeoutWhoseFinalizationThrowsRecoversSafely()
    {
        var (executor, capture, effects, controller, world) = BuildWithFinalization();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var recording = controller.CurrentSession!;
        effects.Trace.Clear();
        world.Finalization.Throws = true;

        var result = await executor.ExecuteAsync(Timeout(recording.Id), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Null(controller.CurrentSession);
        Assert.Contains("RecordRecordingTimedOut:SessionTimedOut", effects.Trace);
        Assert.Contains("RecordSessionRecovered:SessionTimedOut", effects.Trace);
        Assert.Contains("ShowSessionRecovered:TimedOut", effects.Trace);
    }

    [Fact]
    public async Task ATimeoutForARecordingThatHasMovedOnDoesNothing()
    {
        // The watchdog of an earlier recording fires after that recording ended and a new one began.
        var (executor, capture, effects, controller) = Build();
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var first = controller.CurrentSession!.Id;
        await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Cancelled), CancellationToken.None);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var second = controller.CurrentSession!.Id;
        effects.Trace.Clear();

        var stale = await executor.ExecuteAsync(Timeout(first), CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Ignored, stale.Disposition);
        Assert.Equal(second, controller.CurrentSession?.Id);
        Assert.Equal(DictationSessionState.Recording, controller.CurrentSession?.State);
        Assert.Equal(1, capture.CancelCount);
        Assert.Equal(["RecordDictationEdge"], effects.Trace);
    }

    [Fact]
    public async Task OrdinaryDrainAndRunnerShareTheOriginalProcessingDeadline()
    {
        var clock = new Deterministic.ManualClock();
        var (executor, _, _, _, world) = BuildWithFinalization(clock: clock);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var background = TracingBackgroundWork.Instance!;
        background.HoldStop = true;
        world.Finalization.Hold = true;
        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        try
        {
            await background.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(120));
            Assert.False(release.IsCompleted);
            Assert.False(background.OrdinaryToken.IsCancellationRequested);
            background.AllowStopExit.TrySetResult();
            await world.Finalization.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(background.OrdinaryToken, world.Finalization.Token);
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.False(world.Finalization.Token!.Value.IsCancellationRequested);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(world.Finalization.Token.Value.IsCancellationRequested);
            Assert.Equal(SessionCommandDisposition.Failed, (await release.WaitAsync(TimeSpan.FromSeconds(10))).Disposition);
        }
        finally
        {
            background.AllowStopExit.TrySetResult();
            world.Finalization.AllowExit.TrySetResult();
            await release.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOriginalTokenNeverAdmitsTheRunnerAfterDrain(bool expire)
    {
        var clock = new Deterministic.ManualClock();
        var (executor, _, _, _, world) = BuildWithFinalization(clock: clock);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var background = TracingBackgroundWork.Instance!;
        background.AfterOrdinary = () =>
        {
            if (expire)
            {
                clock.Advance(TimeSpan.FromMinutes(3));
            }
            else
            {
                executor.CancelProcessing();
            }
        };
        var result = await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SessionCommandDisposition.Failed, result.Disposition);
        Assert.Empty(world.Finalization.Finalized);
        Assert.Null(world.Finalization.Token);
    }

    [Fact]
    public async Task CleanupStartNotifiesOuterObserverAcrossSynchronousPrefixAndOldPhaseStaysClosed()
    {
        var clock = new OwnershipClock();
        var (executor, _, _, _, world) = BuildWithFinalization(clock: clock);
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        var background = TracingBackgroundWork.Instance!;
        background.BlockOrdinaryCleanupPrefix = true;
        var release = executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None);
        Func<TimeSpan>? old = null;
        try
        {
            await background.PrefixEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            old = background.OrdinaryCleanup!;
            Assert.Equal(2, background.ConcurrentCleanupReadings!.Length);
            Assert.All(background.ConcurrentCleanupReadings, value => Assert.Equal(TimeSpan.FromSeconds(5), value));
            await clock.WhenRegistered(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(SessionCommandDisposition.Failed, (await release.WaitAsync(TimeSpan.FromSeconds(10))).Disposition);
            Assert.True(executor.HasRetainedCleanup);
            Assert.True(executor.IsProcessing);
            Assert.False(background.OrdinaryToken.IsCancellationRequested);
            Assert.Null(world.Finalization.Token);
            Assert.Equal(TimeSpan.Zero, old());
        }
        finally
        {
            background.ReleasePrefix.TrySetResult();
            await release.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await executor.JoinRetainedCleanupAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(TimeSpan.Zero, old!());
        background.BlockOrdinaryCleanupPrefix = false;
        await executor.ExecuteAsync(Press(), CancellationToken.None);
        await executor.ExecuteAsync(new SessionCommand(PushToTalkSignal.Released), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.Zero, old());
    }

    [Fact]
    public async Task PromotionOnlyPressIsIgnoredWhenInitialRecordingIsNotActive()
    {
        var (executor, capture, effects, controller, _) = BuildWithFinalization();

        var result = await executor.ExecuteAsync(
            Press() with { IsHandsFree = true, PromotionOnly = true },
            CancellationToken.None);

        Assert.Equal(SessionCommandDisposition.Ignored, result.Disposition);
        Assert.Null(result.Session);
        Assert.Null(controller.CurrentSession);
        Assert.Equal(0, capture.StartCount);
        Assert.Equal(["RecordDictationEdge"], effects.Trace);
    }

    private static SessionCommand Interruption(SystemLifecycleTransition transition) => new(
        SessionCommandKind.Interruption,
        PushToTalkSignal.Cancelled,
        Transition: transition);

    private static SessionCommand Timeout(DictationSessionId sessionId) => new(
        SessionCommandKind.Timeout,
        PushToTalkSignal.Cancelled,
        TimedOutSession: sessionId);

    private static SessionCommand Press() => new(
        PushToTalkSignal.Pressed,
        new RecordingStartContext(new TargetWindowId(101), TextDeliveryOptions.Default));

    private static readonly SystemResourceSnapshot Healthy = new(
        AvailableDiskBytes: 10L * 1024 * 1024 * 1024,
        AvailablePhysicalMemoryBytes: 8UL * 1024 * 1024 * 1024,
        MemoryLoadPercent: 40);

    private static readonly SystemResourceSnapshot LowMemory = Healthy with
    {
        AvailablePhysicalMemoryBytes = SystemResourceAdmissionPolicy.MinimumDictationMemoryBytes - 1,
        AvailableDiskBytes = SystemResourceAdmissionPolicy.MinimumRecoveryDiskBytes - 1,
    };

    private static readonly SystemResourceSnapshot LowDisk = Healthy with
    {
        AvailableDiskBytes = SystemResourceAdmissionPolicy.MinimumRecoveryDiskBytes - 1,
    };

    private static (DictationSessionExecutor Executor, FakeAudioCapture Capture, FakeEffects Effects, PushToTalkSessionController Controller) Build()
    {
        var (executor, capture, effects, controller, _) = BuildWithFinalization();
        return (executor, capture, effects, controller);
    }

    private static (DictationSessionExecutor Executor, FakeAudioCapture Capture, FakeEffects Effects, PushToTalkSessionController Controller, ExecutorWorld World) BuildWithFinalization(
        SystemResourceSnapshot? resources = null,
        TimeSpan? processingDeadline = null,
        TimeProvider? clock = null,
        IAudioCapture? microphone = null)
    {
        var capture = new FakeAudioCapture();
        var controller = new PushToTalkSessionController(
            microphone ?? capture,
            new FakeTargetProvider(101),
            minimumHoldDuration: TimeSpan.Zero);
        var effects = new FakeEffects();
        var finalization = new FakeFinalization(effects.Trace);
        var persistence = new FakeRecoveryState(effects.Trace);
        var probe = new FakeResources(resources ?? Healthy);
        var executor = new DictationSessionExecutor(
            controller,
            new TracingBackgroundWork(effects.Trace),
            finalization,
            persistence,
            probe,
            effects,
            processingDeadline,
            clock);
        effects.IsProcessing = () => executor.IsProcessing;
        return (executor, capture, effects, controller, new ExecutorWorld(finalization, persistence, probe));
    }

    /// <summary>The executor's other collaborators, for the tests that read or hold them.</summary>
    private sealed record ExecutorWorld(FakeFinalization Finalization, FakeRecoveryState Persistence, FakeResources Resources)
    {
        // The finalization is also reachable as the fifth tuple item for the older tests' shape.
        public static implicit operator FakeFinalization(ExecutorWorld world) => world.Finalization;
    }

    private sealed class FakeRecoveryState(List<string> trace) : ISessionRecoveryState
    {
        public bool HasPendingRecovery { get; set; }

        public bool CanPersistRecovery { get; set; } = true;

        public void ShowPendingRecovery() => trace.Add("ShowPendingRecovery");

        public Task ClearRecoveryTextAsync()
        {
            trace.Add("ClearRecoveryText");
            HasPendingRecovery = false;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeResources(SystemResourceSnapshot snapshot) : ISystemResourceProbe
    {
        public int Probes { get; private set; }

        public SystemResourceSnapshot Probe()
        {
            Probes++;
            return snapshot;
        }
    }

    private sealed class FakeEffects : IDictationSessionEffects
    {
        public List<string> Trace { get; } = [];


        public int Preloads { get; private set; }

        public void PreloadSpeechEngine() => Preloads++;

        public bool FinalizeThrows { get; set; }


        public bool DeadlineArmed { get; private set; }

        public bool DeadlineArmedDuringRecovery { get; private set; }

        public bool EscapeRecoveryEnabled { get; set; }

        public void RecordResourcePressure(AppError? failure) => Trace.Add($"RecordResourcePressure:{failure?.Code}");

        public void ShowMemoryCritical() => Trace.Add("ShowMemoryCritical");

        public void ShowDiskLow() => Trace.Add("ShowDiskLow");

        public void RecordTransition(SessionTransitionResult result) => Trace.Add($"RecordTransition:{result.Kind}");

        public RecordingBackgroundSettings RecordingSettings()
        {
            Trace.Add("RecordingSettings");
            return new RecordingBackgroundSettings(TimeSpan.FromMinutes(5), () => DictationPreferences.Default);
        }

        public void ShowInterruptionPreserving(SystemLifecycleTransition transition) => Trace.Add($"ShowInterruptionPreserving:{transition}");

        public TaskCompletionSource<bool> StartedShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ProcessingShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ShowTransitionStatus(SessionTransitionResult result)
        {
            Trace.Add($"ShowTransitionStatus:{result.Kind}");
            if (result.Kind == SessionTransitionKind.Started)
            {
                StartedShown.TrySetResult(true);
            }
        }

        public void ShowProcessing()
        {
            Trace.Add("ShowProcessing");
            ProcessingShown.TrySetResult(true);
        }

        public void ShowMaxDurationTranscribing()
        {
            Trace.Add("ShowMaxDurationTranscribing");
            ProcessingShown.TrySetResult(true);
        }

        public void CancelRecordingCue() => Trace.Add("CancelRecordingCue");

        public void RecordSessionFailure() => Trace.Add("RecordSessionFailure");

        /// <summary>Whether the executor still holds the command's processing deadline; read at recovery time.</summary>
        public Func<bool>? IsProcessing { get; set; }

        /// <summary>Runs as the recovery is recorded; what the executor holds at that moment is visible to it.</summary>
        public Action? OnSessionRecovered { get; set; }

        public void RecordSessionRecovered(AppError failure)
        {
            Trace.Add($"RecordSessionRecovered:{failure.Code}");
            DeadlineArmedDuringRecovery = IsProcessing?.Invoke() == true;
            OnSessionRecovered?.Invoke();
        }

        public void ShowSessionRecovered(SessionFailureKind kind, bool recordingKept) => Trace.Add($"ShowSessionRecovered:{kind}");

        public Task RecordDictationEdgeAsync()
        {
            Trace.Add("RecordDictationEdge");
            return Task.CompletedTask;
        }

        public void RecordInterruptionFailure() => Trace.Add("RecordInterruptionFailure");

        public void ShowInterruptionPending() => Trace.Add("ShowInterruptionPending");

        public void ShowCleanupPending() => Trace.Add("ShowCleanupPending");

        /// <summary>When set, the route's disposal throws.</summary>
        public bool DisposeDeliveryRouteThrows { get; set; }

        public void DetachCaptureObservers() => Trace.Add("DetachCaptureObservers");

        public void ReleaseSession() => Trace.Add("ReleaseSession");

        public void DisposeDeliveryRoute()
        {
            Trace.Add("DisposeDeliveryRoute");
            if (DisposeDeliveryRouteThrows)
            {
                throw new InvalidOperationException("the adapter would not close");
            }
        }

        public void RecordTeardownFailure() => Trace.Add("RecordTeardownFailure");

        public void RecordRecordingTimedOut(AppError failure) => Trace.Add($"RecordRecordingTimedOut:{failure.Code}");

        public void RecordPreviewStillRunning() => Trace.Add("RecordPreviewStillRunning");

        public void ShowRecordingTimedOut() => Trace.Add("ShowRecordingTimedOut");
    }

    /// <summary>The executor's seam for the record-to-deliver path: traced, holdable, and made to fail on request.</summary>
    private sealed class FakeFinalization(List<string> trace) : ISessionFinalization
    {
        public List<CapturedAudio> Finalized { get; } = [];

        public bool DeliveryClosed { get; private set; }

        public void CloseDelivery() => DeliveryClosed = true;

        public bool IsEscapeClaimed { get; private set; }

        public bool TryAdmitEscape() => IsEscapeClaimed = true;

        public bool Throws { get; set; }

        public bool Hold { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken? Token { get; private set; }

        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool LastMaxDurationReached { get; private set; }

        public Task<FinalizationReport> RunAsync(DictationSessionId sessionId, CapturedAudio audio, bool recoveryOnly, CancellationToken cancellationToken) =>
            RunAsync(sessionId, audio, recoveryOnly, maxDurationReached: false, cancellationToken);

        public async Task<FinalizationReport> RunAsync(DictationSessionId sessionId, CapturedAudio audio, bool recoveryOnly, bool maxDurationReached, CancellationToken cancellationToken)
        {
            LastMaxDurationReached = maxDurationReached;
            trace.Add($"Finalize:recoveryOnly={recoveryOnly}");
            Finalized.Add(audio);
            Token = cancellationToken;
            if (Throws)
            {
                Failed.TrySetResult();
                throw new InvalidOperationException("synthetic finalisation failure");
            }

            if (Hold)
            {
                Entered.TrySetResult();
                await AllowExit.Task.WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new FinalizationReport(FinalizationOutcome.Held);
        }
    }

    /// <summary>The executor's seam for the four things beside a recording: traced, and made to fail on request.</summary>
    private sealed class TracingBackgroundWork : ISessionBackgroundWork
    {
        private readonly List<string> trace;

        public TracingBackgroundWork(List<string> trace)
        {
            this.trace = trace;
            Instance = this;
        }

        /// <summary>The one built last; the tests run one executor at a time.</summary>
        public static TracingBackgroundWork? Instance { get; private set; }

        public static DictationSessionId? StartedSession { get; private set; }

        public static Exception? StartThrows { get; set; }

        public static Exception? StopThrows { get; set; }

        public bool HoldStop { get; set; }

        /// <summary>Which stop, counting from one, the hold applies to; the earlier ones pass through.</summary>
        public int HoldFromCall { get; set; } = 1;

        private int _stops;

        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowStopExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(DictationSessionId sessionId, RecordingBackgroundSettings settings)
        {
            trace.Add("Background:Start");
            StartedSession = sessionId;
            var failure = StartThrows;
            StartThrows = null;
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }

        /// <summary>What the unbounded stop reports: every owner finished unless a test says the preview's engine refused.</summary>
        public BackgroundStopReport UnboundedStopReport { get; set; } = BackgroundStopReport.AllCompleted;

        /// <summary>What each abort of the preview reports, in order; the last answer repeats.</summary>
        public List<StopOutcome> AbortOutcomes { get; } = [StopOutcome.Completed];

        private int _aborts;

        public async Task<BackgroundStopReport> StopAsync()
        {
            trace.Add("Background:Stop");
            var failure = StopThrows;
            StopThrows = null;
            if (failure is not null)
            {
                throw failure;
            }

            if (HoldStop && ++_stops >= HoldFromCall)
            {
                StopEntered.TrySetResult();
                await AllowStopExit.Task;
            }

            return UnboundedStopReport;
        }

        public CancellationToken OrdinaryToken { get; private set; }
        public Func<TimeSpan>? OrdinaryCleanup { get; private set; }
        public Action? AfterOrdinary { get; set; }
        public bool BlockOrdinaryCleanupPrefix { get; set; }
        public TimeSpan[]? ConcurrentCleanupReadings { get; private set; }
        public TaskCompletionSource OrdinaryCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PrefixEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePrefix { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BackgroundStopReport> CompleteOrdinaryAsync(
            Func<TimeSpan> cleanupRemaining,
            CancellationToken processingToken)
        {
            OrdinaryToken = processingToken;
            OrdinaryCleanup = cleanupRemaining;
            processingToken.Register(() => OrdinaryCancellation.TrySetResult());
            if (BlockOrdinaryCleanupPrefix)
            {
                ConcurrentCleanupReadings = Task.WhenAll(Task.Run(cleanupRemaining), Task.Run(cleanupRemaining))
                    .WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                PrefixEntered.TrySetResult();
                ReleasePrefix.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
            }

            return Complete();
            async Task<BackgroundStopReport> Complete()
            {
                var report = await StopAsync();
                AfterOrdinary?.Invoke();
                return report;
            }
        }

        public Task<BackgroundStopReport> JoinStoppedAsync(Action observeFailure) => StopAsync();

        public Task<StopOutcome> AbortPreviewAsync(TimeSpan deadline)
        {
            trace.Add($"Background:AbortPreview:{deadline.TotalSeconds}s");
            var outcome = AbortOutcomes[Math.Min(_aborts, AbortOutcomes.Count - 1)];
            _aborts++;
            return Task.FromResult(outcome);
        }

        public BackgroundStopReport BoundedStopReport { get; set; } = BackgroundStopReport.AllCompleted;

        public StopOutcome BoundedWatchdogOutcome { get; set; } = StopOutcome.Completed;

        /// <summary>What each bounded stop does with the clock before it answers: the time it takes.</summary>
        public Action? SpendOnStop { get; set; }

        public async Task<BackgroundStopReport> StopAsync(TimeSpan deadline)
        {
            trace.Add($"Background:Stop:{deadline.TotalSeconds}s");
            await StopAsync();
            SpendOnStop?.Invoke();
            return BoundedStopReport;
        }

        public Task StopWatchdogAsync()
        {
            trace.Add("Background:StopWatchdog");
            return Task.CompletedTask;
        }

        public async Task<StopOutcome> StopWatchdogAsync(TimeSpan deadline)
        {
            trace.Add($"Background:StopWatchdog:{deadline.TotalSeconds}s");
            await StopWatchdogAsync();
            SpendOnStop?.Invoke();
            return BoundedWatchdogOutcome;
        }
    }

    private sealed class FakeTargetProvider(nint window) : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() => new TargetWindowId(window);
    }

    private sealed class FakeAudioCapture : IAudioCapture
    {
        private static readonly float[] OneSample = [0.2f];
        private DictationSessionId _sessionId;

        public event EventHandler<AudioLevel>? LevelChanged
        {
            add { }
            remove { }
        }

        public bool IsCapturing { get; private set; }

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public int CancelCount { get; private set; }

        public Func<AudioCaptureRequest, AudioOperationResult>? StartResultFactory { get; set; }

        public TaskCompletionSource? HoldStart { get; set; }

        public TaskCompletionSource? HoldStop { get; set; }

        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            StartCount++;
            _sessionId = request.SessionId;
            if (HoldStart is { } holdStart)
            {
                await holdStart.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var result = StartResultFactory?.Invoke(request) ?? new AudioOperationResult(Succeeded: true);
            IsCapturing = result.Succeeded;
            return result;
        }

        public Func<DictationSessionId, CapturedAudio>? StopAudioFactory { get; set; }

        public async Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            if (HoldStop is { } holdStop)
            {
                StopEntered.TrySetResult();
                await holdStop.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            IsCapturing = false;
            return StopAudioFactory?.Invoke(_sessionId) ??
                new CapturedAudio(_sessionId, OneSample, SampleRate: 16_000, Channels: 1);
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCount++;
            IsCapturing = false;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        /// <summary>When set, the disposal does not finish until it is completed.</summary>
        public TaskCompletionSource? HoldDispose { get; set; }

        /// <summary>When set, run as the disposal begins: a trace, or a throw.</summary>
        public Action? OnDispose { get; set; }

        public async ValueTask DisposeAsync()
        {
            OnDispose?.Invoke();
            if (HoldDispose is { } hold)
            {
                await hold.Task;
            }
        }
    }
}
