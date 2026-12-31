using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;

namespace EnviousWispr.App.Composition;

/// <summary>
/// The shell's half of a push-to-talk transition: every concrete effect the executor in Pipeline
/// decides on. Rendering goes through the window's sinks, logging through the app log, the run-state
/// edge through its store. Nothing here sequences: the executor owns the order around a recording,
/// the deadline, admission, recovery and the finalisation call.
/// </summary>
internal sealed class SessionEffects(SessionCompositionParts parts, RecordingFlag? recordingFlag = null) : IDictationSessionEffects
{
    private readonly IAppLogger _logger = parts.Logger;

    private readonly ISessionView _view = parts.Shell.View;

    public bool EscapeRecoveryEnabled => parts.Shell.Dictation().EscapeRecoveryEnabled;

    public void RecordResourcePressure(AppError? failure) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.ResourcePressureDetected,
            AppFailureCategory.ResourcePressure,
            ErrorCode: failure?.Code));

    public void ShowMemoryCritical()
    {
        _view.ShowNotice(
            Loc.T("Windows memory is critically low"),
            Loc.T("Close another memory-heavy app, then try dictation again. No recording was started."),
            isError: true);
        _view.ShowStatus(DictationStatus.Distress(
            Loc.T("No recording was started. Windows memory is critically low")));
    }

    public void ShowDiskLow() =>
        _view.ShowNotice(
            Loc.T("Disk space is critically low"),
            Loc.T("Dictation can continue, but EnviousWispr may be unable to save an encrypted crash-recovery copy."));

    /// <remarks>
    /// THE HOOK'S RECORDING FLAG IS NOT SET HERE. It was, from the transitions that passed this method - and the
    /// watchdog's timeout and the lifecycle recovery abort and reset a recording without passing it, so the hook
    /// went on believing a recording ran (#86). <see cref="SessionComposition"/> ties the flag to the controller's
    /// own session changes instead, which every ending passes through.
    /// </remarks>
    public void RecordTransition(SessionTransitionResult result)
    {

        var eventCode = result.Kind switch
        {
            SessionTransitionKind.Started => AppEventCode.DictationRecordingStarted,
            SessionTransitionKind.FinalizeReady => AppEventCode.DictationCaptureFinalized,
            SessionTransitionKind.Cancelled => AppEventCode.DictationCancelled,
            SessionTransitionKind.Failed => AppEventCode.DictationSessionFailed,
            _ => (AppEventCode?)null,
        };
        if (result.Kind == SessionTransitionKind.Started &&
            parts.Capture is ICaptureStartTimings timings &&
            timings.LastDeviceOpenMilliseconds is { } openMs)
        {
            // THE NUMBER THAT DECIDES A FEATURE. Warming the capture engine removes the OPEN half
            // and nothing else, so if open is cheap the whole idea is worth nothing and the privacy
            // question behind it never needs asking. Logged rather than reasoned about, because the
            // one thing nobody has done is look.
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.CaptureDeviceOpened,
                ElapsedMilliseconds: openMs));
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.CaptureStreamStarted,
                ElapsedMilliseconds: timings.LastStreamStartMilliseconds ?? -1));
        }

        if (eventCode is not null)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                eventCode.Value,
                AppFailureCategories.For(result.Error),
                ErrorCode: result.Error?.Code));
        }
    }

    public RecordingBackgroundSettings RecordingSettings() =>
        new(
            RecordingLimits.WatchdogDuration(),
            parts.Shell.Dictation,
            WatchdogWarningLead: RecordingLimits.WarningLead());

    public void ShowInterruptionPreserving(SystemLifecycleTransition transition) =>
        _view.ShowStatus(DictationStatus.Quiet(
            transition == SystemLifecycleTransition.Suspending
                ? Loc.T("Windows is suspending. Captured audio is being preserved")
                : Loc.T("Windows locked. Captured audio is being preserved")));

    public void ShowTransitionStatus(SessionTransitionResult result)
    {
        var notice = result.Kind == SessionTransitionKind.Started &&
                     parts.Shell.AutoStopUnavailable?.Invoke(result.IsHandsFree) == true
            ? RecordingNoticeKind.AutoStopUnavailable
            : RecordingNoticeKind.None;
        _view.ShowStatus(SessionStatus(result, parts.Shell.Dictation(), notice));
    }

    public void ShowProcessing() => SessionFinalizationEffects.ShowWorking(parts);

    public void ShowMaxDurationTranscribing() =>
        _view.ShowStatus(DictationStatus.Processing(OverlayPillCatalog.MaxDurationTranscribingText));

    public void CancelRecordingCue() =>
        _view.CancelRecordingCue();

    public void RecordSessionFailure() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationSessionFailed,
            AppFailureCategory.Unknown));

    public void RecordSessionRecovered(AppError failure) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationSessionRecovered,
            AppFailureCategory.Recovery,
            ErrorCode: failure.Code));

    public void ShowSessionRecovered(SessionFailureKind kind, bool recordingKept) =>
        _view.ShowStatus(kind switch
        {
            SessionFailureKind.TimedOut when recordingKept => DictationStatus.Advisory(
                Loc.T("This dictation took too long. Its recording is safe and is transcribed the next time EnviousWispr starts.")),
            SessionFailureKind.TimedOut => DictationStatus.Error(Loc.T("Session failed and was reset safely")),
            SessionFailureKind.Interrupted or SessionFailureKind.InterruptionFailed =>
                DictationStatus.Quiet(Loc.T("Windows interrupted the session; it was reset safely")),
            SessionFailureKind.InterruptionTimedOut =>
                DictationStatus.Quiet(Loc.T("Windows interrupted the session; recovery timed out safely")),
            _ when recordingKept => DictationStatus.Advisory(
                Loc.T("Something went wrong. This recording is safe and is transcribed the next time EnviousWispr starts.")),
            _ => DictationStatus.Error(Loc.T("Session failed and was reset safely")),
        });

    /// <summary>Records whether a dictation is in flight, at every place one can end.</summary>
    /// <remarks>
    /// ONE OWNER OF SESSION TRANSITIONS, AND ITS EVERY COMMAND WRITES THIS. A key, the recording
    /// watchdog's timeout and Windows locking or suspending are all commands on one queue, and the
    /// executor records the edge in the finally of each. It used to be three flows, and writing the
    /// edge in only the first left the flag stuck true after either of the others, so a later ordinary
    /// restart told somebody their dictation was lost when it was not. A warning that fires when
    /// nothing happened is how the banner this replaces lost its meaning.
    ///
    /// READ OFF THE CONTROLLER RATHER THAN INFERRED. Each command reaches here by several routes and
    /// the controller is the only thing that knows the answer on all of them. Read through the
    /// shell's own reference to it, not the one this composition was handed: the executor's teardown
    /// disposes the controller and then tells the shell to let go of its reference (ReleaseSession),
    /// and a controller disposed still holds the session it was disposed under. The teardown runs
    /// only once the session is quiescent, so no command reads it beside the disposal; reading the
    /// reference the shell holds gives null once the session is gone, which a disposed controller
    /// would not.
    ///
    /// IT CANNOT THROW, BECAUSE ITS CALLER IS A FINALLY INSIDE THE COMMAND THAT HOLDS THE SESSION. An
    /// exception escaping here would fault the command, which the coordinator survives, but the
    /// submitter would be told of a storage fault instead of what became of the dictation - so a
    /// failed write is logged and swallowed.
    /// </remarks>
    public async Task RecordDictationEdgeAsync()
    {
        // THE SAME EDGE, TOLD TO THE WINDOW. The first-run practice box needs to know when a take is over, and
        // this is the one place every way a take can end passes; reading it off the pill's sentences would have
        // ended the take at "Capture complete. Transcribing locally", which is quiet and mid-take. Told before
        // the run-state write, and never allowed to throw into the command that holds the session.
        try
        {
            parts.Shell.DictationActivityChanged?.Invoke(parts.Shell.AttachedSession() is not null);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.UnhandledFailure,
                AppFailureCategory.Unknown));
        }

        if (parts.Shell.RunId() is not { } runId)
        {
            return;
        }

        try
        {
            if (!await parts.RunState.SetDictationActiveAsync(
                    runId,
                    parts.Shell.AttachedSession() is not null,
                    DateTimeOffset.UtcNow).ConfigureAwait(false))
            {
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.ApplicationRunStateEdgeFailed,
                    AppFailureCategory.StorageUnavailable));
            }
        }
        catch (Exception exception) when (
            exception is not (OutOfMemoryException or StackOverflowException))
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.ApplicationRunStateEdgeFailed,
                AppFailureCategory.StorageUnavailable));
        }
    }

    public void RecordInterruptionFailure() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationSessionFailed,
            AppFailureCategory.SystemLifecycle));

    public void ShowInterruptionPending() =>
        _view.ShowStatus(DictationStatus.Distress(
            Loc.T("Windows interrupted the active dictation; recovery is still pending")));

    public void ShowCleanupPending()
    {
        recordingFlag?.DisarmCancel();
        _view.ShowStatus(DictationStatus.Warning(
            Loc.T("Waiting for dictation work to finish before recovery")));
    }

    public void DetachCaptureObservers() => parts.Shell.DetachCaptureObservers();

    public void ReleaseSession() => parts.Shell.ReleaseSession();

    public void DisposeDeliveryRoute() => parts.Shell.DisposeDeliveryRoute();

    public void RecordTeardownFailure() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.UnhandledFailure,
            AppFailureCategory.Recovery));

    public void RecordRecordingTimedOut(AppError failure) =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DictationSessionRecovered,
            AppFailureCategory.Recovery,
            ErrorCode: failure.Code));

    public void ShowRecordingTimedOut() =>
        _view.ShowStatus(DictationStatus.Warning(Loc.T("Recording timed out and was cancelled safely")));

    public ISalvageableWorkerEngine? SalvageWorker => parts.Shell.Engine() as ISalvageableWorkerEngine;

    public void PreloadSpeechEngine() => _ = (parts.Shell.Engine() as IPreloadableTranscriptionEngine)?.PreloadAsync();

    public IAudioSnapshotSource? AudioSnapshotSource => parts.Capture as IAudioSnapshotSource;

    public void RecordPreviewStillRunning() =>
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.LivePreviewFailed,
            AppFailureCategory.RuntimeWorker,
            ErrorCode: AppErrorCode.RuntimeResourceBusy));

    internal static DictationStatus SessionStatus(
        SessionTransitionResult result,
        DictationPreferences dictation,
        RecordingNoticeKind notice = RecordingNoticeKind.None) => result.Kind switch
    {
        SessionTransitionKind.Started => DictationStatus.Recording(
            result.IsHandsFree
                ? Loc.Format("Recording hands-free. Press again to finish, {0} to cancel", HotkeyGestureText.Readable(dictation.CancelGesture))
                : Loc.Format("Recording. Release to finish, {0} to cancel", HotkeyGestureText.Readable(dictation.CancelGesture)),
            result.IsHandsFree,
            notice),
        SessionTransitionKind.FinalizeReady when result.Error is not null =>
            DictationStatus.Quiet(Loc.T("Capture preserved after a microphone interruption")),
        SessionTransitionKind.FinalizeReady =>
            DictationStatus.Quiet(Loc.T("Capture complete. Transcribing locally")),
        SessionTransitionKind.Cancelled => DictationStatus.Quiet(Loc.T("Cancelled. Nothing will be delivered")),
        SessionTransitionKind.Discarded => DictationStatus.Quiet(Loc.T("Idle")),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AccessDenied =>
            DictationStatus.RichError(
                Loc.T("Microphone access is blocked"),
                Loc.T("Allow EnviousWispr to use your microphone in Windows Settings."),
                new PillAction(
                    Loc.T("Open Settings"),
                    PillActionKind.OpenMicrophonePrivacySettings,
                    Loc.T("Open Windows microphone privacy settings")),
                RichErrorVariant.PermissionDenied),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AudioDeviceLost =>
            DictationStatus.Distress(Loc.T("Microphone disconnected.")),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AudioDeviceNotFound =>
            DictationStatus.RichError(
                Loc.T("No microphone found"),
                Loc.T("Please connect one."),
                new PillAction(
                    Loc.T("How to fix"),
                    PillActionKind.OpenMicrophoneSettings,
                    Loc.T("Open microphone settings to troubleshoot")),
                RichErrorVariant.MicNotResponding),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AudioDeviceNotResponding =>
            DictationStatus.RichError(
                Loc.T("Can't reach your microphone"),
                Loc.T("Another app's audio driver may be stuck. Restarting your PC usually fixes this."),
                new PillAction(
                    Loc.T("How to fix"),
                    PillActionKind.OpenMicrophoneSettings,
                    Loc.T("Open microphone settings to troubleshoot")),
                RichErrorVariant.MicNotResponding),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AudioDeviceUnavailable =>
            DictationStatus.RichError(
                Loc.T("Microphone not responding"),
                Loc.T("No audio was received from your selected microphone. Check mute switches or pick another device."),
                new PillAction(
                    Loc.T("How to fix"),
                    PillActionKind.OpenMicrophoneSettings,
                    Loc.T("Open microphone settings to troubleshoot")),
                RichErrorVariant.MicNotResponding),
        // A FAILED TAKE HOLDS NO WORDS: one that captured any is finalised instead. So each line says so. Ref: #755.
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.TargetUnavailable =>
            DictationStatus.Advisory(Loc.T("Nothing was recorded. Click where the text should go, then try again.")),
        SessionTransitionKind.Failed when result.Error?.Code == AppErrorCode.AudioFormatUnsupported =>
            DictationStatus.RichError(
                Loc.T("This microphone is not supported"),
                Loc.T("Nothing was recorded. Pick another one."),
                new PillAction(
                    Loc.T("How to fix"),
                    PillActionKind.OpenMicrophoneSettings,
                    Loc.T("How to fix")),
                RichErrorVariant.MicNotResponding),
        SessionTransitionKind.Failed => DictationStatus.Error(Loc.T("Nothing was recorded. Try again.")),
        _ => DictationStatus.Quiet(Loc.T("Idle")),
    };
}

/// <summary>How long a recording may run before the watchdog ends it.</summary>
public static class RecordingLimits
{
    public static readonly TimeSpan MaximumRecordingDuration = TimeSpan.FromMinutes(60);

    public static readonly TimeSpan ApproachingCapWarningLead = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan HardCaptureBackstopDuration = TimeSpan.FromMinutes(61);

    /// <summary>The production limit, or a short one a journey asked for through the environment.</summary>
    public static TimeSpan WatchdogDuration()
    {
        var requested = Environment.GetEnvironmentVariable(
            "ENVIOUSWISPR_UAT_RECORDING_TIMEOUT_MILLISECONDS");
        return int.TryParse(requested, out var milliseconds) &&
            milliseconds is >= 500 and <= 3_600_000
                ? TimeSpan.FromMilliseconds(milliseconds)
                : MaximumRecordingDuration;
    }

    /// <summary>Warning lead before the recording limit, or a short UAT override.</summary>
    public static TimeSpan WarningLead()
    {
        var requested = Environment.GetEnvironmentVariable(
            "ENVIOUSWISPR_UAT_WARNING_LEAD_MILLISECONDS");
        return int.TryParse(requested, out var milliseconds) &&
            milliseconds is >= 0 and <= 3_599_000
                ? TimeSpan.FromMilliseconds(milliseconds)
                : ApproachingCapWarningLead;
    }
}
