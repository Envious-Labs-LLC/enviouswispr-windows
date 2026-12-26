using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Regressions and structural invariants for Track 1A (#483): Dictate/Stop button reliability,
/// keybind capture unsticking, global hook isolation, Ctrl+Win masking, typing-guard gestures,
/// optimistic startup stop, and non-blocking warm microphone teardown.
/// </summary>
public sealed class RecordButtonAndHotkeyReliabilityTests
{
    private const uint LeftControl = 0xA2;
    private const uint RightControl = 0xA3;
    private const uint LeftWindows = 0x5B;
    private const uint LetterC = 0x43;
    private const uint F8 = 0x77;

    private static readonly XNamespace PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    // ---- 1. HotkeyGesturePolicy: Toggle tap + PTT double-tap after typing, and deferred hold credit ----

    [Fact]
    public void ToggleModeSingleTapInsideTypingWindowStartsToggleRecording()
    {
        var policy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: true);
        var ms = (int value) => TimeSpan.FromMilliseconds(value);

        // User was typing at t=0; taps RightCtrl at t=80..140ms inside OtherKeyDismissalWindow (1s).
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(LetterC, isKeyDown: true, ms(0)));
        policy.Process(LetterC, isKeyDown: false, ms(40));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(80)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, ms(140)));

        // After MultiTapWindow, Toggle recording activates rather than being swallowed.
        Assert.Equal(HotkeyGestureOutcome.ToggleStarted, policy.Elapsed(ms(460)));
        Assert.True(policy.IsRecordingHandsFree);

        // Next tap stops it cleanly.
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(700)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, ms(760)));
        Assert.Equal(HotkeyGestureOutcome.ToggleStopped, policy.Elapsed(ms(1_080)));
        Assert.False(policy.IsRecordingHandsFree);
    }

    [Fact]
    public void ToggleModeDeferredTapFollowedImmediatelyByTypingStillPromotes()
    {
        var policy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: true);
        var ms = (int value) => TimeSpan.FromMilliseconds(value);

        policy.Process(LetterC, isKeyDown: true, ms(0));
        policy.Process(LetterC, isKeyDown: false, ms(30));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(60)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, ms(110)));

        // Typing right after lifting the Toggle tap promotes cleanly instead of discarding.
        Assert.Equal(HotkeyGestureOutcome.ToggleStarted, policy.Process(LetterC, isKeyDown: true, ms(150)));
        Assert.True(policy.IsRecordingHandsFree);
    }

    [Fact]
    public void DeferredHoldAfterTypingReleasedAtThresholdWithoutElapsedCompletesCleanly()
    {
        var ms = (int value) => TimeSpan.FromMilliseconds(value);

        // Toggle mode: PressDown just after typing -> advance >= ModifierHoldThreshold WITHOUT Elapsed -> PressUp starts toggle.
        var togglePolicy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: true);
        togglePolicy.Process(LetterC, isKeyDown: true, ms(0));
        togglePolicy.Process(LetterC, isKeyDown: false, ms(30));
        Assert.Equal(HotkeyGestureOutcome.Nothing, togglePolicy.Process(RightControl, isKeyDown: true, ms(100)));
        Assert.Equal(
            HotkeyGestureOutcome.ToggleStarted,
            togglePolicy.Process(RightControl, isKeyDown: false, ms(100) + HotkeyGesturePolicy.ModifierHoldThreshold));
        Assert.True(togglePolicy.IsRecordingHandsFree);

        // Push-to-talk mode: slightly slower tap crossing 200ms (< MultiTapWindow) without Elapsed still counts toward double-tap.
        var pttPolicy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);
        pttPolicy.Process(LetterC, isKeyDown: true, ms(0));
        pttPolicy.Process(LetterC, isKeyDown: false, ms(30));
        Assert.Equal(HotkeyGestureOutcome.Nothing, pttPolicy.Process(RightControl, isKeyDown: true, ms(100)));
        Assert.Equal(
            HotkeyGestureOutcome.Nothing,
            pttPolicy.Process(RightControl, isKeyDown: false, ms(100) + HotkeyGesturePolicy.ModifierHoldThreshold + ms(10)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, pttPolicy.Process(RightControl, isKeyDown: true, ms(360)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, pttPolicy.Process(RightControl, isKeyDown: false, ms(410)));
        Assert.Equal(HotkeyGestureOutcome.ToggleStarted, pttPolicy.Elapsed(ms(410) + HotkeyGesturePolicy.MultiTapWindow));
        Assert.True(pttPolicy.IsRecordingHandsFree);
    }

    [Fact]
    public void PttDoubleTapInsideTypingWindowStartsHandsFreeWhileChordStillDisqualifies()
    {
        var policy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);
        var ms = (int value) => TimeSpan.FromMilliseconds(value);

        policy.Process(LetterC, isKeyDown: true, ms(0));
        policy.Process(LetterC, isKeyDown: false, ms(30));

        // Double tap immediately after typing starts hands-free.
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(80)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, ms(130)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(200)));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: false, ms(250)));
        Assert.Equal(HotkeyGestureOutcome.ToggleStarted, policy.Elapsed(ms(570)));
        Assert.True(policy.IsRecordingHandsFree);

        // Stop hands-free.
        policy.Process(RightControl, isKeyDown: true, ms(800));
        policy.Process(RightControl, isKeyDown: false, ms(850));
        Assert.Equal(HotkeyGestureOutcome.ToggleStopped, policy.Elapsed(ms(1_170)));

        // Negative control: pressing another key *during* the RightCtrl press disqualifies taps.
        policy.Process(LetterC, isKeyDown: true, ms(1_200));
        policy.Process(LetterC, isKeyDown: false, ms(1_220));
        policy.Process(RightControl, isKeyDown: true, ms(1_260));
        policy.Process(LetterC, isKeyDown: true, ms(1_280));
        policy.Process(LetterC, isKeyDown: false, ms(1_295));
        policy.Process(RightControl, isKeyDown: false, ms(1_310));
        policy.Process(RightControl, isKeyDown: true, ms(1_360));
        policy.Process(RightControl, isKeyDown: false, ms(1_410));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Elapsed(ms(1_750)));
        Assert.False(policy.IsRecordingHandsFree);
    }

    [Fact]
    public async Task DeferredHoldStartAfterTypingCreditsThresholdAgainstMinimumHoldDuration()
    {
        var policy = new HotkeyGesturePolicy(RightControl, needsHoldThreshold: true, toggleMode: false);
        var ms = (int value) => TimeSpan.FromMilliseconds(value);

        policy.Process(LetterC, isKeyDown: true, ms(0));
        policy.Process(LetterC, isKeyDown: false, ms(30));
        Assert.Equal(HotkeyGestureOutcome.Nothing, policy.Process(RightControl, isKeyDown: true, ms(100)));
        Assert.Equal(HotkeyGestureOutcome.HoldStarted, policy.Elapsed(ms(300)));
        var deferredCredit = policy.ConsumeDeferredHoldElapsed();
        Assert.Equal(TimeSpan.FromMilliseconds(200), deferredCredit);
        Assert.Equal(TimeSpan.Zero, policy.ConsumeDeferredHoldElapsed());

        var clock = new Deterministic.ManualClock();
        var audio = new StubAudioCapture();
        await using var controller = new PushToTalkSessionController(
            audio,
            new StubTargetProvider(new TargetWindowId(42)),
            timeProvider: clock,
            minimumHoldDuration: TimeSpan.FromMilliseconds(500));

        // Total physical hold = 200ms (deferred before activation) + 350ms (post-activation) = 550ms (>= 500ms).
        var press = await controller.PressAsync(deferredCredit);
        Assert.Equal(SessionTransitionKind.Started, press.Kind);
        clock.Advance(TimeSpan.FromMilliseconds(350));

        var release = await controller.ReleaseAsync();
        Assert.Equal(SessionTransitionKind.FinalizeReady, release.Kind);
        Assert.Equal(1, audio.StopCount);
        Assert.Equal(0, audio.CancelCount);
    }

    // ---- 2. HeldModifierKeys: Simultaneous Ctrl+Win grace window ----

    [Fact]
    public void SimultaneousCtrlWinPressesSurviveLaggingKeyboardStateWithinGracePeriod()
    {
        var clock = new Deterministic.ManualClock();
        var held = new HeldModifierKeys(clock);

        Assert.Equal(HotkeyModifiers.Control, held.Observe(LeftControl, isKeyDown: true, _ => false));
        clock.Advance(TimeSpan.FromMilliseconds(8));

        // Simulate GetAsyncKeyState still reporting Control up 8ms later when LeftWin arrives.
        var combined = held.Observe(LeftWindows, isKeyDown: true, _ => false);
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Windows, combined);

        // Lifting Win still preserves Control within the grace window.
        clock.Advance(TimeSpan.FromMilliseconds(10));
        var afterWinUp = held.Observe(LeftWindows, isKeyDown: false, _ => false);
        Assert.Equal(HotkeyModifiers.Control, afterWinUp);

        // Non-modifier typing still enforces TheStateCanOnlySayUp immediately.
        var isolated = new HeldModifierKeys(clock);
        isolated.Observe(LeftControl, isKeyDown: true, _ => false);
        Assert.Equal(HotkeyModifiers.None, isolated.Observe(LetterC, isKeyDown: true, _ => false));
    }

    // ---- 3. HotkeyEdgeTracker: Ctrl+Win menu mask & PTT interop with UI/Tray recording ----

    [Fact]
    public void CtrlWinEmitsMenuMaskOnHoldAndDoubleTapSoStartMenuNeverPops()
    {
        var tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(0, HotkeyModifiers.Control | HotkeyModifiers.Windows),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);
        var held = new HeldModifierKeys();

        // Press Hold -> Tap 1 PressDown emits MaskMenuKey before release.
        var m1 = held.Observe(LeftControl, isKeyDown: true, _ => false);
        tracker.Process(LeftControl, isKeyDown: true, HotkeyModifiers.None, m1);
        var m2 = held.Observe(LeftWindows, isKeyDown: true, vk => vk == LeftControl);
        var holdStart = tracker.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Control, m2);
        Assert.Equal(PushToTalkSignal.Pressed, holdStart.Signal);
        Assert.True(holdStart.MaskMenuKey);
        tracker.SetRecordingActive(true);
        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + TimeSpan.FromMilliseconds(40));

        var m3 = held.Observe(LeftWindows, isKeyDown: false, _ => true);
        var holdEnd = tracker.Process(LeftWindows, isKeyDown: false, HotkeyModifiers.Control | HotkeyModifiers.Windows, m3);
        Assert.Equal(PushToTalkSignal.Released, holdEnd.Signal);
        Assert.True(holdEnd.MaskMenuKey);
        held.Observe(LeftControl, isKeyDown: false, _ => false);
        tracker.Process(LeftControl, isKeyDown: false, HotkeyModifiers.Control, HotkeyModifiers.None);
        tracker.SetRecordingActive(false);

        // Tap 1 + Tap 2 double-tap: Tap 2 press-down emits MaskMenuKey even when HoldStarted didn't fire.
        static void QuickPress(HotkeyEdgeTracker edge, HeldModifierKeys modifiers, out bool pressMasked)
        {
            var cDown = modifiers.Observe(LeftControl, isKeyDown: true, _ => false);
            edge.Process(LeftControl, isKeyDown: true, HotkeyModifiers.None, cDown);
            var wDown = modifiers.Observe(LeftWindows, isKeyDown: true, vk => vk == LeftControl);
            var wDecision = edge.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Control, wDown);
            pressMasked = wDecision.MaskMenuKey;
            var wUp = modifiers.Observe(LeftWindows, isKeyDown: false, _ => true);
            edge.Process(LeftWindows, isKeyDown: false, HotkeyModifiers.Control | HotkeyModifiers.Windows, wUp);
            var cUp = modifiers.Observe(LeftControl, isKeyDown: false, _ => false);
            edge.Process(LeftControl, isKeyDown: false, HotkeyModifiers.Control, cUp);
        }

        QuickPress(tracker, held, out var tap1Masked);
        QuickPress(tracker, held, out var tap2Masked);
        Assert.True(tap1Masked);
        Assert.True(tap2Masked);
    }

    [Fact]
    public void PushToTalkHotkeysStopExternalUiOrTrayStartedRecording()
    {
        // Case A: Ctrl+Win tap in PushToTalk mode stops recording started via UI Dictate / Tray.
        var ctrlWinTracker = new HotkeyEdgeTracker(
            new HotkeyBinding(0, HotkeyModifiers.Control | HotkeyModifiers.Windows),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);
        var held = new HeldModifierKeys();
        ctrlWinTracker.SetRecordingActive(true);

        var cDown = held.Observe(LeftControl, isKeyDown: true, _ => false);
        ctrlWinTracker.Process(LeftControl, isKeyDown: true, HotkeyModifiers.None, cDown);
        var wDown = held.Observe(LeftWindows, isKeyDown: true, vk => vk == LeftControl);
        var downMask = ctrlWinTracker.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Control, wDown);
        Assert.True(downMask.MaskMenuKey);

        var wUp = held.Observe(LeftWindows, isKeyDown: false, _ => true);
        _ = ctrlWinTracker.Process(LeftWindows, isKeyDown: false, HotkeyModifiers.Control | HotkeyModifiers.Windows, wUp);
        var cUp = held.Observe(LeftControl, isKeyDown: false, _ => false);
        _ = ctrlWinTracker.Process(LeftControl, isKeyDown: false, HotkeyModifiers.Control, cUp);

        Thread.Sleep(HotkeyGesturePolicy.MultiTapWindow + TimeSpan.FromMilliseconds(40));
        var tapStop = ctrlWinTracker.TickDecision();
        Assert.NotNull(tapStop);
        Assert.Equal(PushToTalkSignal.Released, tapStop!.Value.Signal);
        Assert.True(tapStop.Value.MaskMenuKey);

        // Case A2: Confirmed hold (> ModifierHoldThreshold) of Ctrl+Win also stops immediately on release.
        ctrlWinTracker.SetRecordingActive(false);
        ctrlWinTracker.SetRecordingActive(true);
        var cHoldDown = held.Observe(LeftControl, isKeyDown: true, _ => false);
        ctrlWinTracker.Process(LeftControl, isKeyDown: true, HotkeyModifiers.None, cHoldDown);
        var wHoldDown = held.Observe(LeftWindows, isKeyDown: true, vk => vk == LeftControl);
        ctrlWinTracker.Process(LeftWindows, isKeyDown: true, HotkeyModifiers.Control, wHoldDown);
        Thread.Sleep(HotkeyGesturePolicy.ModifierHoldThreshold + TimeSpan.FromMilliseconds(40));
        var wHoldUp = held.Observe(LeftWindows, isKeyDown: false, _ => true);
        var holdStop = ctrlWinTracker.Process(LeftWindows, isKeyDown: false, HotkeyModifiers.Control | HotkeyModifiers.Windows, wHoldUp);
        Assert.Equal(PushToTalkSignal.Released, holdStop.Signal);
        Assert.True(holdStop.MaskMenuKey);

        // Case B: Ordinary F8 in PushToTalk mode also stops an external UI/Tray recording.
        var f8Tracker = new HotkeyEdgeTracker(
            new HotkeyBinding(F8, HotkeyModifiers.None),
            new HotkeyBinding(HotkeyEdgeTracker.EscapeVirtualKey, HotkeyModifiers.None),
            new HotkeyBinding('W', HotkeyModifiers.Control | HotkeyModifiers.Alt),
            DictationRecordingMode.PushToTalk);
        f8Tracker.SetRecordingActive(true);

        var f8Stop = f8Tracker.Process(F8, isKeyDown: true, HotkeyModifiers.None);
        Assert.True(f8Stop.Consume);
        Assert.Equal(PushToTalkSignal.Released, f8Stop.Signal);
    }

    // ---- 5. DictationSessionCoordinator: Optimistic IsStartingOrRecording & Busy notification ----

    [Fact]
    public async Task CoordinatorExposesIsStartingOrRecordingDuringStartupAndNotifiesBusyWithoutHolder()
    {
        var pressStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishPress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<SessionCommand> seen = [];
        List<(PushToTalkSignal Signal, SessionHolder? Holder)> busyEvents = [];

        var executor = new InlineCommandExecutor(async command =>
        {
            seen.Add(command);
            if (command.Signal == PushToTalkSignal.Pressed)
            {
                pressStarted.TrySetResult();
                await finishPress.Task.ConfigureAwait(false);
                return new SessionCommandResult(
                    SessionCommandDisposition.Applied,
                    DictationSessionSnapshot.Start(DateTimeOffset.UtcNow));
            }

            return new SessionCommandResult(SessionCommandDisposition.Applied);
        });

        await using var coordinator = new DictationSessionCoordinator(executor);
        coordinator.CommandBusy += (signal, holder) => busyEvents.Add((signal, holder));

        Assert.False(coordinator.IsStartingOrRecording);

        // Manual UI Dictate starts a hands-free session; during startup IsStartingOrRecording must be true.
        var pressTask = coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: true,
            DictationPolishIntent.Configured);
        await pressStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(coordinator.IsStartingOrRecording);

        // A stray duplicate hands-free press while already hands-free must be refused Busy (not promoted) and notify CommandBusy.
        var duplicateHandsFree = await coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: true,
            DictationPolishIntent.Configured).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionCommandDisposition.Busy, duplicateHandsFree.Disposition);
        Assert.Null(duplicateHandsFree.BusyHolder);
        Assert.Contains((PushToTalkSignal.Pressed, (SessionHolder?)null), busyEvents);

        // Clicking Stop during optimistic startup submits Released cleanly and flips IsStartingOrRecording false.
        var releaseTask = coordinator.SubmitAsync(PushToTalkSignal.Released);
        Assert.False(coordinator.IsStartingOrRecording);

        finishPress.SetResult();
        var pressResult = await pressTask.WaitAsync(TimeSpan.FromSeconds(5));
        var releaseResult = await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SessionCommandDisposition.Applied, pressResult.Disposition);
        Assert.Equal(SessionCommandDisposition.Applied, releaseResult.Disposition);
        Assert.Equal([PushToTalkSignal.Pressed, PushToTalkSignal.Released], seen.Select(c => c.Signal).ToArray());
    }

    [Fact]
    public async Task IsStartingOrRecordingIsTrueImmediatelyBeforeConsumerDequeuesPress()
    {
        List<SessionCommand> seen = [];
        var executor = new InlineCommandExecutor(command =>
        {
            seen.Add(command);
            return Task.FromResult(new SessionCommandResult(
                SessionCommandDisposition.Applied,
                command.Signal == PushToTalkSignal.Pressed
                    ? DictationSessionSnapshot.Start(DateTimeOffset.UtcNow)
                    : null));
        });

        await using var coordinator = new DictationSessionCoordinator(executor);

        var pressTask = coordinator.SubmitAsync(
            PushToTalkSignal.Pressed,
            forSession: null,
            isHandsFree: true,
            DictationPolishIntent.Configured);

        // Synchronously after SubmitAsync(Pressed) returns, even before ConsumeAsync has dequeued,
        // IsStartingOrRecording must already be true so an immediate Stop click sends Released, not Pressed.
        Assert.True(coordinator.IsStartingOrRecording);

        var releaseTask = coordinator.SubmitAsync(PushToTalkSignal.Released);
        Assert.False(coordinator.IsStartingOrRecording);

        await Task.WhenAll(pressTask, releaseTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([PushToTalkSignal.Pressed, PushToTalkSignal.Released], seen.Select(c => c.Signal).ToArray());
    }

    // ---- 8. WasapiAudioCapture: Warm teardown does not block StartAsync ----

    [Fact]
    public async Task SlowWarmTeardownDoesNotBlockConcurrentStartAsync()
    {
        var clock = new Deterministic.ManualClock();
        var recorders = new List<SlowStopRecorderSession>();
        var factory = new InlineRecorderFactory(_ =>
        {
            var session = new SlowStopRecorderSession(autoCompleteOnStop: recorders.Count != 0);
            recorders.Add(session);
            return session;
        });

        await using var capture = new WasapiAudioCapture(
            factory,
            stopTimeout: TimeSpan.FromSeconds(2),
            timeProvider: clock,
            isBluetoothDevice: _ => false);

        await capture.SetWarmPolicyAsync(MicrophoneWarmPolicy.Always);
        var warmTake = await capture.StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), new AudioDeviceId("mic-1")));
        Assert.True(warmTake.Succeeded);
        recorders[0].EmitSample(0.2f);
        _ = await capture.StopAsync();
        Assert.Single(recorders);

        // Start a refresh to mic-2 whose mic-1 Stop() hangs up to _stopTimeout (never finishes yet).
        var refreshTask = capture.RefreshWarmAsync(new AudioDeviceId("mic-2"));
        await recorders[0].StopCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(refreshTask.IsCompleted);

        // Concurrent StartAsync must NOT block behind mic-1's 2-second warm teardown.
        var started = await capture
            .StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), new AudioDeviceId("mic-3")))
            .WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.True(started.Succeeded);
        Assert.True(recorders.Count >= 2);

        recorders[0].CompleteStop();
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));
        await capture.CancelAsync();
    }

    [Fact]
    public async Task RapidDetachedWarmTeardownsDrainCleanlyAndStaleRecorderCallbacksAreIgnored()
    {
        var clock = new Deterministic.ManualClock();
        var recorders = new List<SlowStopRecorderSession>();
        var factory = new InlineRecorderFactory(_ =>
        {
            var session = new SlowStopRecorderSession(autoCompleteOnStop: true);
            recorders.Add(session);
            return session;
        });

        await using var capture = new WasapiAudioCapture(
            factory,
            stopTimeout: TimeSpan.FromSeconds(2),
            timeProvider: clock,
            isBluetoothDevice: _ => false);

        var unexpectedStops = 0;
        capture.UnexpectedStop += (_, _) => Interlocked.Increment(ref unexpectedStops);

        // Drive repeated synchronous-completing warm handoffs to cover Task.Run vs map registration ordering.
        await capture.SetWarmPolicyAsync(MicrophoneWarmPolicy.Always);
        for (var i = 0; i < 15; i++)
        {
            var device = new AudioDeviceId($"mic-{i}");
            Assert.True((await capture.StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), device))).Succeeded);
            recorders[^1].EmitSample(0.25f);
            _ = await capture.StopAsync();
        }

        // Snapshot event handlers on the most recently warmed recorder before detaching via device swap.
        var staleRecorder = recorders[^1];
        var (staleDataHandler, staleStopHandler) = staleRecorder.SnapshotHandlers();

        var freshStarted = await capture
            .StartAsync(new AudioCaptureRequest(DictationSessionId.Create(), new AudioDeviceId("mic-fresh")))
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(freshStarted.Succeeded);
        var freshRecorder = recorders[^1];

        // Late in-flight callbacks dispatched from the detached recorder after mic-fresh is active must be fenced.
        var staleBytes = new byte[sizeof(float)];
        BitConverter.TryWriteBytes(staleBytes, 0.99f);
        staleDataHandler?.Invoke(staleRecorder, new AudioRecorderData(staleBytes, IsSilent: false));
        staleStopHandler?.Invoke(staleRecorder, new AudioRecorderStopped(new InvalidOperationException("stale stop")));

        freshRecorder.EmitSample(0.35f);
        var stopped = await capture.StopAsync();
        Assert.Equal(AudioCaptureOutcome.Completed, stopped.Outcome);
        Assert.Null(stopped.Error);
        Assert.Equal([0.35f], stopped.Samples.ToArray());
        Assert.Equal(0, Volatile.Read(ref unexpectedStops));

        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ---- 4, 6, 7. Hook isolation, Presentation, Keybinds & App Runtime contracts ----

    [Fact]
    public void RecordToolbarButtonPresentationHandlesReadinessAndInFlightStatesCleanly()
    {
        Assert.False(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Processing, isReadyToDictate: true));
        Assert.False(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Recovering, isReadyToDictate: true));
        Assert.False(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Hidden, isReadyToDictate: false));
        Assert.True(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Hidden, isReadyToDictate: true));
        Assert.True(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Success, isReadyToDictate: true));
        Assert.True(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Recording, isReadyToDictate: false));
        Assert.True(RecordToolbarButtonPresentation.IsInteractive(DictationOverlayState.Recording, isReadyToDictate: true));
    }

    [Fact]
    public void ReliabilityContractsHoldAcrossHookWindowAndAppRuntimeSources()
    {
        var root = FindRepositoryRoot();
        var controlsDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Theme", "Controls.xaml"));
        var layoutDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Theme", "Layout.xaml"));

        var minWidthToken = layoutDoc.Root!.Elements()
            .FirstOrDefault(e => (string?)e.Attribute(XamlNamespace + "Key") == "BrandRecordToolbarButtonMinWidth");
        Assert.NotNull(minWidthToken);
        Assert.Equal("96", minWidthToken!.Value.Trim());

        var recordStyle = controlsDoc.Descendants(PresentationNamespace + "Style")
            .Single(s => (string?)s.Attribute(XamlNamespace + "Key") == "BrandRecordToolbarButtonStyle");
        Assert.Contains(recordStyle.Elements(PresentationNamespace + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "MinWidth" &&
            (string?)setter.Attribute("Value") == "{StaticResource BrandRecordToolbarButtonMinWidth}");
        var recordingGroup = recordStyle.Descendants(PresentationNamespace + "VisualStateGroup")
            .Single(g => (string?)g.Attribute(XamlNamespace + "Name") == "RecordingStates");
        var recordingStateNames = recordingGroup.Elements(PresentationNamespace + "VisualState")
            .Select(v => (string?)v.Attribute(XamlNamespace + "Name"))
            .ToArray();
        Assert.Contains("Idle", recordingStateNames);
        Assert.Contains("Recording", recordingStateNames);

        var mainWindowCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.xaml.cs"));
        Assert.DoesNotContain("RecordToolbarButton.Style =", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("VisualStateManager.GoToState(", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("RecordToolbarButtonPresentation.IsInteractive(", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("!sender.IsVisible", mainWindowCs, StringComparison.Ordinal);

        var keybindsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Keybinds.cs"));
        Assert.Contains("_suppressFocusKeybindCapture = true", keybindsCs, StringComparison.Ordinal);
        var cancelBody = keybindsCs[keybindsCs.IndexOf("private void CancelKeybindCapture()", StringComparison.Ordinal)..];
        var cancelEnd = cancelBody.IndexOf("private void StopKeybindCaptureSession()", StringComparison.Ordinal);
        var cancelSegment = cancelBody[..cancelEnd];
        Assert.DoesNotContain("return;", cancelSegment, StringComparison.Ordinal);
        Assert.Contains("KeybindCaptureActiveChanged?.Invoke(false);", cancelSegment, StringComparison.Ordinal);

        var runtimeCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.DictationRuntime.cs"));
        Assert.Contains("_sessionController?.IsStartingOrRecording == true", runtimeCs, StringComparison.Ordinal);
        // The Record button tells a rescue to stop and never waits for it; the app resumes it and drops
        // what the person dealt with (#650).
        Assert.Contains("_recoveryReplayCoordinator?.RequestYieldBetweenItems();", runtimeCs, StringComparison.Ordinal);
        Assert.Contains("_sessionCoordinator.BecameIdle += ResumeRecoveryReplay;", runtimeCs, StringComparison.Ordinal);
        Assert.Contains("_recoverySpoolStore.DeleteSessionAsync(sessionId)", runtimeCs, StringComparison.Ordinal);
        var appCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.xaml.cs"));
        Assert.Contains("_ = OnHistoryEntriesDeletedAsync(deleted)", appCs, StringComparison.Ordinal);
        Assert.Contains("await DeleteKeptRecordingsAsync()", runtimeCs, StringComparison.Ordinal);
        var engineCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.EngineReconfiguration.cs"));
        Assert.Contains("StartStartupRecoveryReplay()", engineCs, StringComparison.Ordinal);
        Assert.Contains("CopyInsteadOfPaste = true", runtimeCs, StringComparison.Ordinal);
        Assert.Contains("_sessionCoordinator.CommandBusy += OnSessionCommandBusy;", runtimeCs, StringComparison.Ordinal);

        var trayCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs"));
        Assert.Contains("_pushToTalkHook?.ReinstallIfNeeded();", trayCs, StringComparison.Ordinal);

        var hookCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.Services", "Input", "WindowsPushToTalkHook.cs"));
        Assert.Contains("GetMessage(", hookCs, StringComparison.Ordinal);
        Assert.Contains("PostThreadMessage(", hookCs, StringComparison.Ordinal);
        Assert.Contains("ThreadPriority.Highest", hookCs, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromMilliseconds(15)", hookCs, StringComparison.Ordinal);
        Assert.DoesNotContain("WindowsForegroundTargetProvider.ForegroundWindow()", hookCs, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class InlineCommandExecutor(Func<SessionCommand, Task<SessionCommandResult>> handler) : ISessionCommandExecutor
    {
        public Task<SessionCommandResult> ExecuteAsync(SessionCommand command, CancellationToken stoppingToken) =>
            handler(command);
    }

    private sealed class StubTargetProvider(TargetWindowId target) : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() => target;
    }

    private sealed class StubAudioCapture : IAudioCapture
    {
        private DictationSessionId _sessionId;

        public event EventHandler<AudioLevel>? LevelChanged
        {
            add { }
            remove { }
        }

        public bool IsCapturing { get; private set; }
        public int StopCount { get; private set; }
        public int CancelCount { get; private set; }

        public Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _sessionId = request.SessionId;
            IsCapturing = true;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        private static readonly float[] OneSample = [0.2f];

        public Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            IsCapturing = false;
            return Task.FromResult(new CapturedAudio(_sessionId, OneSample, SampleRate: 16_000, Channels: 1));
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCount++;
            IsCapturing = false;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InlineRecorderFactory(Func<AudioDeviceId?, IAudioRecorderSession> create) : IAudioRecorderFactory
    {
        public Task<IAudioRecorderSession> CreateAsync(AudioDeviceId? deviceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(create(deviceId));
    }

    private sealed class SlowStopRecorderSession(bool autoCompleteOnStop) : IAudioRecorderSession
    {
        public event EventHandler<AudioRecorderData>? DataAvailable;

        public event EventHandler<AudioRecorderStopped>? Stopped;

        public TaskCompletionSource StopCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (EventHandler<AudioRecorderData>? Data, EventHandler<AudioRecorderStopped>? Stop) SnapshotHandlers() =>
            (DataAvailable, Stopped);

        public void EmitSample(float sample)
        {
            var bytes = new byte[sizeof(float)];
            BitConverter.TryWriteBytes(bytes, sample);
            DataAvailable?.Invoke(this, new AudioRecorderData(bytes, IsSilent: false));
        }

        public void Start()
        {
        }

        public void Stop()
        {
            StopCalled.TrySetResult();
            if (autoCompleteOnStop)
            {
                Stopped?.Invoke(this, new AudioRecorderStopped(null));
            }
        }

        public void CompleteStop() => Stopped?.Invoke(this, new AudioRecorderStopped(null));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
