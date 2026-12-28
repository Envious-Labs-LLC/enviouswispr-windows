using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.App.Composition;

/// <summary>The shell's leaf reads and notifications the session's wiring needs; nothing here sequences anything.</summary>
/// <remarks>
/// EVERY MEMBER IS A VALUE READ AT THE CALL, ONE NOTIFICATION, OR ONE OPERATION. The reads change
/// under the session (an engine loads, a word is taught, a setting is saved), which is why they are
/// reads and not values. The three teardown members are the shell's parts of the session's disposal,
/// one operation each, called in the executor's order (<c>DictationSessionExecutor.DisposeSessionAsync</c>:
/// observers off the capture, the controller disposed by the executor itself, the references let go,
/// the route disposed) once the session is quiescent and the background work has stopped under the
/// shutdown's budget; the shell decides nothing about when. <see cref="AttachedSession"/> is the
/// shell's own view of the session in flight - null once <see cref="ReleaseSession"/> has let go of
/// the controller, which a disposed controller does not say for itself. The inventory of every
/// member's body, and of every other callback the shell supplies, is the "Session ownership
/// inventory" in <c>.claude/knowledge/pipeline.md</c>.
/// </remarks>
public sealed record SessionShell(
    ISessionView View,
    Func<DictationSessionSnapshot?> AttachedSession,
    Func<DictationPreferences> Dictation,
    Func<ITranscriptionEngine?> Engine,
    Func<ITextDelivery?> Delivery,
    Func<FinalizationOptions> Options,
    Func<string?> CloudPolishProviderName,
    Func<Guid?> RunId,
    Action<bool> RecordingActive,
    Action<CapturedAudio> ArchiveAudio,
    Action DetachCaptureObservers,
    Action ReleaseSession,
    Action DisposeDeliveryRoute,
    Action<bool>? DictationActivityChanged = null,
    Action<bool>? CancelArmed = null,
    Action<bool>? PasteWaitArmed = null,
    Action<PasteCompletedEvent>? OnPasteCompleted = null,
    Func<bool, bool>? AutoStopUnavailable = null,
    Func<DictationPolishIntent, DictationTranslationTarget?>? CaptureTranslationTarget = null,
    Func<DictationSessionId, ScreenTake?>? ScreenTake = null,
    Action<ScreenNamePair>? LearnScreenName = null);

/// <summary>Everything the session's production wiring is built from.</summary>
/// <remarks>
/// THE SHELL CHOOSES THE CONCRETE THINGS - which capture, which probe, which stores - and hands them
/// here with the long-lived owners <see cref="RuntimeComposition"/> built; this file decides how
/// they are joined. The test project compiles this file as its own, so
/// the joins a test drives are the joins the app runs, not a copy of them.
/// </remarks>
public sealed record SessionCompositionParts(
    PushToTalkSessionController Controller,
    IAudioCapture Capture,
    SessionRuntime Runtime,
    ISystemResourceProbe Resources,
    IApplicationRunStateStore RunState,
    IAppLogger Logger,
    SessionShell Shell,
    TimeProvider Clock,
    PasteKeyGate? KeyGate = null);

/// <summary>Joins the session's owners into the coordinator the shell submits to.</summary>
/// <remarks>
/// ONE PLACE THE APP AND ITS TESTS BOTH CALL. Before this the runner, the executor and the coordinator
/// were built inline in the shell, behind a window, so the only proof that the production joins held
/// was a journey through the built app. Now the same method builds them for a test with fakes at the
/// leaves - a fake capture, a fake engine, a fake delivery route, a fake window - and the test drives
/// the coordinator the app would have.
/// </remarks>
public static class SessionComposition
{
    public static DictationSessionCoordinator Compose(SessionCompositionParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var runtime = parts.Runtime;
        var flag = RecordingFlag.Follow(parts.Controller, parts.Shell.RecordingActive, parts.Shell.CancelArmed);
        TakeEndingLog.Follow(parts.Controller, parts.Logger, parts.Clock);
        if (parts.KeyGate is { } keyGate)
        {
            // THE GATE IS OPEN FOR THE TAKE IN DELIVERY AND NO OTHER, so a paste of saved words never waits (#499).
            parts.Controller.SessionChanged += (_, session) =>
            {
                if (session.State == DictationSessionState.Delivering)
                {
                    keyGate.Open(session.Id);
                }
                else if (session.State is DictationSessionState.Completed or
                    DictationSessionState.Cancelled or DictationSessionState.Failed)
                {
                    keyGate.Close(session.Id);
                }
            };
            if (parts.Shell.PasteWaitArmed is { } armed)
            {
                keyGate.WaitingChanged += armed;
            }
        }

        var effects = new SessionFinalizationEffects(parts, flag);
        parts.Controller.SessionChanged += effects.ObserveTake;
        var runner = new SessionFinalizationRunner(
            parts.Controller,
            runtime.Finalizer,
            runtime.Persistence,
            runtime.Streaming,
            effects,
            parts.Clock,
            salvageBuffer: runtime.SalvageAudio);
        var cancelledTakes = new CancelledTakeFinisher(
            parts.Controller,
            runtime.Finalizer,
            runtime.Persistence,
            effects,
            parts.Clock);
        var executor = new DictationSessionExecutor(
            parts.Controller,
            runtime.Background(),
            runner,
            runtime.Persistence,
            parts.Resources,
            new SessionEffects(parts, flag),
            clock: parts.Clock,
            salvageBuffer: runtime.SalvageAudio,
            cancelledTakes: cancelledTakes);
        // Built beside the controller so a press captures its target and delivery choice from the
        // same provider the controller would have asked, at the instant of the key, before the
        // queue's first hop.
        DictationSessionCoordinator? coordinator = null;
        void OnCaptureUnexpectedStop(object? _, AudioCaptureStopped args)
        {
            if (coordinator is not { } targetCoordinator)
            {
                return;
            }

            try
            {
                _ = targetCoordinator.NotifyCaptureFaultedAsync(args.SessionId, args.Error);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        parts.Capture.UnexpectedStop += OnCaptureUnexpectedStop;
        coordinator = new DictationSessionCoordinator(
            executor,
            parts.Controller.CaptureStartContext,
            parts.Clock,
            parts.Controller.CaptureReleaseTarget,
            parts.Controller.CaptureReleaseTarget,
            onDispose: () => parts.Capture.UnexpectedStop -= OnCaptureUnexpectedStop,
            captureTranslationTarget: parts.Shell.CaptureTranslationTarget,
            keyGate: parts.KeyGate);
        coordinator.BecameIdle += cancelledTakes.NoteIdle;
        cancelledTakes.Drained += coordinator.NotifyIfBecameIdle;
        return coordinator;
    }
}

/// <summary>The one writer of how a take ended. Ref: #498.</summary>
internal static class TakeEndingLog
{
    public static void Follow(PushToTalkSessionController controller, IAppLogger logger, TimeProvider clock) =>
        controller.SessionEnded += (_, ending) =>
        {
            // Some endings are raised outside the take's own flow (a stuck cleanup, the app closing), so the
            // scope that puts the take's id on the line is opened here.
            using var dictation = DictationScope.Begin(ending.SessionId.Value);
            logger.Write(new AppLogEntry(
                clock.GetUtcNow(),
                AppEventCode.DictationEnded,
                ErrorCode: ending.ErrorCode,
                TakeOutcome: ending.Outcome));
        };
}

/// <summary>Tells the hook whether a recording is running, and whether cancel is armed, read from the controller's own session changes. Ref: #86.</summary>
/// <remarks>
/// THE CONTROLLER IS THE ONE PLACE EVERY ENDING PASSES: a release, a cancel, a failed stop, and the watchdog's and the
/// lifecycle recovery's abort all change its session and raise <see cref="PushToTalkSessionController.SessionChanged"/>.
/// The flag used to be set from the transitions the executor recorded, and the two aborts record none, so after a
/// timeout the hook swallowed Escape everywhere until the next recording. A reset raises nothing, and needs nothing:
/// it only follows an ending, which already said false. Only a change is passed on, so the hook hears each edge once.
/// </remarks>
internal sealed class RecordingFlag
{
    private readonly Action<bool> _recordingActive;
    private readonly Action<bool>? _cancelArmed;
    private readonly Lock _sync = new();
    private bool _active;
    private bool _cancelActive;

    private RecordingFlag(Action<bool> recordingActive, Action<bool>? cancelArmed)
    {
        _recordingActive = recordingActive;
        _cancelArmed = cancelArmed;
    }

    public static RecordingFlag Follow(
        PushToTalkSessionController controller,
        Action<bool> recordingActive,
        Action<bool>? cancelArmed = null)
    {
        var flag = new RecordingFlag(recordingActive, cancelArmed);
        controller.SessionChanged += (_, session) =>
        {
            var isRecording = session?.State == DictationSessionState.Recording;
            var isCancelArmed = session?.State is DictationSessionState.Recording or DictationSessionState.Finalizing;
            flag.Set(isRecording, isCancelArmed);
        };
        return flag;
    }

    public void DisarmCancel()
    {
        lock (_sync)
        {
            if (_cancelActive)
            {
                _cancelActive = false;
                _cancelArmed?.Invoke(false);
            }
        }
    }

    private void Set(bool active, bool cancelActive)
    {
        lock (_sync)
        {
            if (active != _active)
            {
                _active = active;
                _recordingActive(active);
            }

            if (cancelActive != _cancelActive)
            {
                _cancelActive = cancelActive;
                _cancelArmed?.Invoke(cancelActive);
            }
        }
    }
}
