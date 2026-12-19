using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Meetings;

public enum CallDetectionActionKind
{
    None = 0,
    ShowAskPrompt = 1,
    DismissAskPrompt = 2,
    StartAutoRecording = 3,
    ShowEndCountdown = 4,
    UpdateEndCountdown = 5,
    DismissEndCountdown = 6,
    AutoStopRecording = 7,
}

public sealed record CallDetectionDecision(
    CallDetectionActionKind Action,
    string? AppName = null,
    int RemainingSeconds = 0)
{
    public static CallDetectionDecision None { get; } = new(CallDetectionActionKind.None);
}

/// <summary>
/// Pure policy state machine governing EnviousMeet automatic call prompts, auto-start,
/// 1.5s mic-release debounce, 15s minimum recording age, 10-minute quiet backstop,
/// single-call manual-start follow, and end-of-call countdowns.
/// </summary>
public sealed class CallDetectionPolicy
{
    public static readonly TimeSpan ReleaseDebounce = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan MinimumRecordingAge = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan QuietBackstop = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan EndCountdownDuration = TimeSpan.FromSeconds(10);

    private bool _detectorOwnedRecording;
    private bool _endFollowingReleased;
    private DateTimeOffset? _recordingStartedAtUtc;
    private string? _trackedAppName;
    private string? _dismissedCallKey;
    private bool _askPromptVisible;
    private DateTimeOffset? _micReleasedAtUtc;
    private DateTimeOffset? _quietStartedAtUtc;
    private DateTimeOffset? _countdownStartedAtUtc;
    private int _lastCountdownSeconds = -1;

    public bool IsAskPromptVisible => _askPromptVisible;

    public bool IsEndCountdownActive => _countdownStartedAtUtc.HasValue;

    public bool IsDetectorFollowingCall => _detectorOwnedRecording && !_endFollowingReleased;

    public void NotifyRecordingStartedFromAsk(string? appName, DateTimeOffset nowUtc)
    {
        _detectorOwnedRecording = true;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = nowUtc;
        _trackedAppName = NormalizeAppName(appName, _trackedAppName);
        _askPromptVisible = false;
        _dismissedCallKey = null;
        _micReleasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _lastCountdownSeconds = -1;
    }

    public void NotifyAskDismissed(DetectedCallSignal? activeCall)
    {
        _askPromptVisible = false;
        if (activeCall is not null)
        {
            _dismissedCallKey = BuildCallKey(activeCall);
        }
    }

    public void NotifyKeepRecording()
    {
        _endFollowingReleased = true;
        _countdownStartedAtUtc = null;
        _micReleasedAtUtc = null;
        _quietStartedAtUtc = null;
        _lastCountdownSeconds = -1;
    }

    public void NotifyRecordingStartedManually(
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        DateTimeOffset nowUtc)
    {
        _askPromptVisible = false;
        _countdownStartedAtUtc = null;
        _micReleasedAtUtc = null;
        _quietStartedAtUtc = null;
        _lastCountdownSeconds = -1;

        if (mode != MeetingCallDetectionMode.Off && activeCall is not null)
        {
            _detectorOwnedRecording = true;
            _endFollowingReleased = false;
            _recordingStartedAtUtc = nowUtc;
            _trackedAppName = activeCall.AppName;
            return;
        }

        _detectorOwnedRecording = false;
        _endFollowingReleased = true;
        _recordingStartedAtUtc = null;
        _trackedAppName = null;
    }

    public void NotifyRecordingStopped()
    {
        _detectorOwnedRecording = false;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = null;
        _trackedAppName = null;
        _micReleasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _lastCountdownSeconds = -1;
    }

    public CallDetectionDecision Evaluate(
        DateTimeOffset nowUtc,
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        bool isMeetingRecording,
        bool isDictationActive,
        bool hasRecentCaptureAudio = true)
    {
        if (activeCall is null)
        {
            _dismissedCallKey = null;
        }

        if (mode == MeetingCallDetectionMode.Off && !_detectorOwnedRecording && !_askPromptVisible)
        {
            return CallDetectionDecision.None;
        }

        if (!isMeetingRecording)
        {
            return EvaluateWhileIdle(mode, activeCall, nowUtc, isDictationActive);
        }

        return EvaluateWhileRecording(mode, activeCall, nowUtc, hasRecentCaptureAudio);
    }

    private CallDetectionDecision EvaluateWhileIdle(
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        DateTimeOffset nowUtc,
        bool isDictationActive)
    {
        if (_detectorOwnedRecording)
        {
            NotifyRecordingStopped();
        }

        if (_countdownStartedAtUtc.HasValue)
        {
            _countdownStartedAtUtc = null;
            _lastCountdownSeconds = -1;
            return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
        }

        if (mode == MeetingCallDetectionMode.Off || activeCall is null)
        {
            if (_askPromptVisible)
            {
                _askPromptVisible = false;
                return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
            }

            return CallDetectionDecision.None;
        }

        // Never interrupt active dictation; wait until the dictation turn ends before prompting or starting.
        if (isDictationActive)
        {
            return CallDetectionDecision.None;
        }

        var callKey = BuildCallKey(activeCall);
        if (string.Equals(_dismissedCallKey, callKey, StringComparison.Ordinal))
        {
            return CallDetectionDecision.None;
        }

        _trackedAppName = activeCall.AppName;

        if (mode == MeetingCallDetectionMode.Ask)
        {
            if (_askPromptVisible)
            {
                return CallDetectionDecision.None;
            }

            _askPromptVisible = true;
            return new CallDetectionDecision(CallDetectionActionKind.ShowAskPrompt, activeCall.AppName);
        }

        _askPromptVisible = false;
        _detectorOwnedRecording = true;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = nowUtc;
        _micReleasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _lastCountdownSeconds = -1;
        return new CallDetectionDecision(CallDetectionActionKind.StartAutoRecording, activeCall.AppName);
    }

    private CallDetectionDecision EvaluateWhileRecording(
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        DateTimeOffset nowUtc,
        bool hasRecentCaptureAudio)
    {
        if (_askPromptVisible)
        {
            _askPromptVisible = false;
            return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
        }

        if (mode == MeetingCallDetectionMode.Off || !_detectorOwnedRecording || _endFollowingReleased)
        {
            if (_countdownStartedAtUtc.HasValue)
            {
                _countdownStartedAtUtc = null;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
            }

            return CallDetectionDecision.None;
        }

        if (activeCall is not null)
        {
            _trackedAppName = activeCall.AppName;
            _micReleasedAtUtc = null;
        }

        if (_countdownStartedAtUtc.HasValue)
        {
            if (activeCall is not null && hasRecentCaptureAudio)
            {
                _countdownStartedAtUtc = null;
                _quietStartedAtUtc = null;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
            }

            var elapsedCountdown = nowUtc - _countdownStartedAtUtc.Value;
            if (elapsedCountdown >= EndCountdownDuration)
            {
                _countdownStartedAtUtc = null;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.AutoStopRecording, _trackedAppName, 0);
            }

            var remaining = Math.Max(1, (int)Math.Ceiling((EndCountdownDuration - elapsedCountdown).TotalSeconds));
            if (remaining != _lastCountdownSeconds)
            {
                _lastCountdownSeconds = remaining;
                return new CallDetectionDecision(
                    CallDetectionActionKind.UpdateEndCountdown,
                    _trackedAppName,
                    remaining);
            }

            return CallDetectionDecision.None;
        }

        var startedAt = _recordingStartedAtUtc ?? nowUtc;
        if (nowUtc - startedAt < MinimumRecordingAge)
        {
            return CallDetectionDecision.None;
        }

        var shouldTriggerEnd = false;
        if (activeCall is null)
        {
            _micReleasedAtUtc ??= nowUtc;
            if (nowUtc - _micReleasedAtUtc.Value >= ReleaseDebounce)
            {
                shouldTriggerEnd = true;
            }
        }

        if (!shouldTriggerEnd)
        {
            if (hasRecentCaptureAudio)
            {
                _quietStartedAtUtc = null;
            }
            else
            {
                _quietStartedAtUtc ??= nowUtc;
                if (nowUtc - _quietStartedAtUtc.Value >= QuietBackstop)
                {
                    shouldTriggerEnd = true;
                }
            }
        }

        if (!shouldTriggerEnd)
        {
            return CallDetectionDecision.None;
        }

        _countdownStartedAtUtc = nowUtc;
        var initialRemaining = (int)EndCountdownDuration.TotalSeconds;
        _lastCountdownSeconds = initialRemaining;
        return new CallDetectionDecision(
            CallDetectionActionKind.ShowEndCountdown,
            _trackedAppName,
            initialRemaining);
    }

    private static string BuildCallKey(DetectedCallSignal signal) =>
        $"{signal.ProcessId}:{signal.ProcessName}:{signal.AppName}";

    private static string? NormalizeAppName(string? candidate, string? fallback) =>
        string.IsNullOrWhiteSpace(candidate) ? fallback : candidate.Trim();
}
