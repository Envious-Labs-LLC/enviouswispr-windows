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
    int RemainingSeconds = 0,
    bool IsQuietCheck = false)
{
    public static CallDetectionDecision None { get; } = new(CallDetectionActionKind.None);
}

/// <summary>
/// Pure policy state machine governing EnviousMeet automatic call prompts, auto-start,
/// 1.5s mic-release debounce, 15s minimum recording age, 10-minute quiet backstop,
/// single-call manual-start follow, unseen-card deferrals, and end-of-call countdowns.
/// </summary>
public sealed class CallDetectionPolicy
{
    public static readonly TimeSpan ReleaseDebounce = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan MinimumRecordingAge = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan QuietBackstop = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan EndCountdownDuration = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan QuietAnswerWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CallSoundRecentWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CallSoundHoldCap = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan StartupGraceWindow = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AlwaysAsksRepeatCooldown = TimeSpan.FromMinutes(2);

    private bool _detectorOwnedRecording;
    private bool _endFollowingReleased;
    private DateTimeOffset? _recordingStartedAtUtc;
    private DateTimeOffset? _pendingStartUntilUtc;
    private string? _trackedAppName;
    private DetectedCallSignal? _trackedCall;
    private string? _activeCallKey;
    private string? _lastObservedCallKey;
    private string? _offeredCallKey;

    // Stopped by hand or answered "Not now": left alone until no call holds the microphone.
    private readonly HashSet<string> _declinedCallKeys = new(StringComparer.Ordinal);
    private DetectedCallSignal? _declinedBrowserCall;
    private DetectedCallSignal? _lastObservedCall;
    private DateTimeOffset _lastEvaluationNowUtc;
    private readonly Dictionary<string, DateTimeOffset> _alwaysAsksCooldownByRoom = new(StringComparer.OrdinalIgnoreCase);
    private bool _askPromptVisible;
    private DateTimeOffset? _micReleasedAtUtc;
    private DateTimeOffset? _releasedAtUtc;
    private DateTimeOffset? _quietStartedAtUtc;
    private DateTimeOffset? _countdownStartedAtUtc;
    private bool _countdownDisplayed;
    private bool _countdownStartedByMicRelease;
    private int _lastCountdownSeconds = -1;

    public bool IsAskPromptVisible => _askPromptVisible;

    public bool IsEndCountdownActive => _countdownStartedAtUtc.HasValue;

    public bool IsDetectorFollowingCall => _detectorOwnedRecording && !_endFollowingReleased;

    public DetectedCallSignal? ActiveTrackedBrowserCall =>
        _detectorOwnedRecording && !_endFollowingReleased && _trackedCall is { IsBrowser: true }
            ? _trackedCall
            : null;

    /// <summary>The browser call the person stopped or declined, while its browser may still hold the microphone.</summary>
    public DetectedCallSignal? DeclinedBrowserCall => _declinedBrowserCall;

    public bool RequiresActivePolling(MeetingCallDetectionMode mode, bool isMeetingRecording)
    {
        _ = isMeetingRecording;
        return mode != MeetingCallDetectionMode.Off ||
               _askPromptVisible ||
               _countdownStartedAtUtc.HasValue;
    }

    public void NotifyRecordingStartedFromAsk(string? appName, DateTimeOffset nowUtc)
    {
        _detectorOwnedRecording = true;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = nowUtc;
        _pendingStartUntilUtc = nowUtc + StartupGraceWindow;
        _trackedAppName = NormalizeAppName(appName, _trackedAppName);
        _activeCallKey = _lastObservedCallKey ?? _activeCallKey;
        _askPromptVisible = false;
        _offeredCallKey = null;
        _declinedCallKeys.Remove(_activeCallKey ?? string.Empty);
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _lastCountdownSeconds = -1;
    }

    public void NotifyAskDismissed(DetectedCallSignal? activeCall, DateTimeOffset? dismissedAtUtc = null)
    {
        _askPromptVisible = false;
        _offeredCallKey = null;
        if (activeCall is not null)
        {
            Decline(BuildCallKey(activeCall), activeCall);
            if (activeCall.IsAlwaysAsks)
            {
                _alwaysAsksCooldownByRoom[BuildAlwaysAsksRoomIdentity(activeCall)] = dismissedAtUtc ?? _lastEvaluationNowUtc;
            }
        }
        else if (!string.IsNullOrEmpty(_lastObservedCallKey))
        {
            Decline(_lastObservedCallKey, _lastObservedCall);
        }
    }

    private void Decline(string callKey, DetectedCallSignal? call)
    {
        _declinedCallKeys.Add(callKey);
        if (call is { IsBrowser: true })
        {
            _declinedBrowserCall = call;
        }
    }

    public void NotifyAskPromptShown()
    {
        _askPromptVisible = true;
    }

    public void NotifyAskPromptDeferred()
    {
        _askPromptVisible = false;
        _offeredCallKey = null;
    }

    public void NotifyEndCountdownShown(DateTimeOffset nowUtc)
    {
        if (_countdownStartedAtUtc.HasValue && !_countdownDisplayed)
        {
            _countdownStartedAtUtc = nowUtc;
        }

        _countdownDisplayed = true;
    }

    public void NotifyEndCountdownDeferred()
    {
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _lastCountdownSeconds = -1;
    }

    public void NotifyKeepRecording()
    {
        _endFollowingReleased = true;
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _lastCountdownSeconds = -1;
    }

    public void NotifyRecordingStartedManually(
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        DateTimeOffset nowUtc)
    {
        _askPromptVisible = false;
        _offeredCallKey = null;
        _pendingStartUntilUtc = null;
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _lastCountdownSeconds = -1;

        if (mode != MeetingCallDetectionMode.Off && activeCall is not null)
        {
            _detectorOwnedRecording = true;
            _endFollowingReleased = false;
            _recordingStartedAtUtc = nowUtc;
            _trackedAppName = activeCall.AppName;
            _trackedCall = activeCall;
            _activeCallKey = BuildCallKey(activeCall);
            _lastObservedCallKey = _activeCallKey;
            return;
        }

        _detectorOwnedRecording = false;
        _endFollowingReleased = true;
        _recordingStartedAtUtc = null;
        _trackedAppName = null;
        _trackedCall = null;
        _activeCallKey = null;
    }

    public void NotifyRecordingStopped()
    {
        // Suppress immediate re-ask / auto-restart if user stopped manually while the call still holds the mic.
        var stoppedCallKey = _activeCallKey ?? _lastObservedCallKey;
        if (!string.IsNullOrEmpty(stoppedCallKey))
        {
            Decline(stoppedCallKey, _trackedCall ?? _lastObservedCall);
        }

        _detectorOwnedRecording = false;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = null;
        _pendingStartUntilUtc = null;
        _trackedAppName = null;
        _trackedCall = null;
        _activeCallKey = null;
        _offeredCallKey = null;
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _lastCountdownSeconds = -1;
    }

    public CallDetectionDecision Evaluate(
        DateTimeOffset nowUtc,
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        bool isMeetingRecording,
        bool isDictationActive,
        bool hasRecentCaptureAudio = true,
        DateTimeOffset? callSoundHeardAtUtc = null)
    {
        _lastEvaluationNowUtc = nowUtc;
        _lastObservedCall = activeCall;
        if (activeCall is null)
        {
            _declinedCallKeys.Clear();
            _declinedBrowserCall = null;
            _lastObservedCallKey = null;
        }
        else
        {
            _lastObservedCallKey = BuildCallKey(activeCall);
        }

        if (mode == MeetingCallDetectionMode.Off)
        {
            return HandleOffMode();
        }

        if (!isMeetingRecording)
        {
            // While awaiting asynchronous recorder startup after Ask/AutoStart, do not wipe state.
            if (_detectorOwnedRecording &&
                _pendingStartUntilUtc.HasValue &&
                nowUtc < _pendingStartUntilUtc.Value)
            {
                return CallDetectionDecision.None;
            }

            return EvaluateWhileIdle(mode, activeCall, nowUtc, isDictationActive);
        }

        _pendingStartUntilUtc = null;
        return EvaluateWhileRecording(mode, activeCall, nowUtc, hasRecentCaptureAudio, callSoundHeardAtUtc);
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
            _countdownDisplayed = false;
            _lastCountdownSeconds = -1;
            return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
        }

        if (mode == MeetingCallDetectionMode.Off || activeCall is null)
        {
            if (_askPromptVisible)
            {
                _askPromptVisible = false;
                _offeredCallKey = null;
                return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
            }

            return CallDetectionDecision.None;
        }

        var callKey = BuildCallKey(activeCall);

        // Moving to a different calling-site service/room or call withdraws an obsolete Ask card cleanly (#5458).
        if (_askPromptVisible && !string.Equals(_offeredCallKey, callKey, StringComparison.Ordinal))
        {
            _askPromptVisible = false;
            _offeredCallKey = null;
            return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
        }

        // Never interrupt active dictation; if an Ask prompt was visible, mark it displaced so it can re-surface.
        if (isDictationActive)
        {
            _askPromptVisible = false;
            _offeredCallKey = null;
            return CallDetectionDecision.None;
        }

        if (_declinedCallKeys.Contains(callKey))
        {
            return CallDetectionDecision.None;
        }

        if (activeCall.IsAlwaysAsks)
        {
            var roomIdentity = BuildAlwaysAsksRoomIdentity(activeCall);
            if (_alwaysAsksCooldownByRoom.TryGetValue(roomIdentity, out var declinedAt))
            {
                if (nowUtc - declinedAt < AlwaysAsksRepeatCooldown)
                {
                    return CallDetectionDecision.None;
                }

                _alwaysAsksCooldownByRoom.Remove(roomIdentity);
            }
        }

        _trackedAppName = activeCall.AppName;
        _trackedCall = activeCall;
        _activeCallKey = callKey;

        // Downgrade cross-window ambiguity, alwaysAsks calling sites and a bare microphone to Ask rather than AutoStart.
        var shouldAsk = mode == MeetingCallDetectionMode.Ask || activeCall.HasCrossWindowAmbiguity || activeCall.IsAlwaysAsks
            || activeCall.IsMicrophoneOnly;

        if (shouldAsk)
        {
            if (_askPromptVisible)
            {
                return CallDetectionDecision.None;
            }

            _askPromptVisible = true;
            _offeredCallKey = callKey;
            return new CallDetectionDecision(CallDetectionActionKind.ShowAskPrompt, activeCall.AppName);
        }

        _askPromptVisible = false;
        _offeredCallKey = null;
        _detectorOwnedRecording = true;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = nowUtc;
        _pendingStartUntilUtc = nowUtc + StartupGraceWindow;
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _lastCountdownSeconds = -1;
        return new CallDetectionDecision(CallDetectionActionKind.StartAutoRecording, activeCall.AppName);
    }

    private CallDetectionDecision EvaluateWhileRecording(
        MeetingCallDetectionMode mode,
        DetectedCallSignal? activeCall,
        DateTimeOffset nowUtc,
        bool hasRecentCaptureAudio,
        DateTimeOffset? callSoundHeardAtUtc)
    {
        if (_askPromptVisible)
        {
            _askPromptVisible = false;
            _offeredCallKey = null;
            return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
        }

        if (mode == MeetingCallDetectionMode.Off || !_detectorOwnedRecording || _endFollowingReleased)
        {
            if (_countdownStartedAtUtc.HasValue)
            {
                _countdownStartedAtUtc = null;
                _countdownDisplayed = false;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
            }

            return CallDetectionDecision.None;
        }

        // AlwaysAsks calling sites offer only while idle: an unrelated AlwaysAsks tab during another recording
        // never steals tracking or cancels/resets its end countdown (#5458). Nor does a call stopped or declined.
        var effectiveCall = activeCall;
        if (effectiveCall is not null &&
            (effectiveCall.IsAlwaysAsks || _declinedCallKeys.Contains(BuildCallKey(effectiveCall))) &&
            !string.Equals(BuildCallKey(effectiveCall), _activeCallKey, StringComparison.Ordinal))
        {
            effectiveCall = null;
        }

        if (effectiveCall is not null)
        {
            _trackedAppName = effectiveCall.AppName;
            _trackedCall = effectiveCall;
            _activeCallKey = BuildCallKey(effectiveCall);
            _micReleasedAtUtc = _releasedAtUtc = null;
        }

        if (effectiveCall is null)
        {
            _releasedAtUtc ??= nowUtc;
        }

        // Muting can close the microphone while the other side talks on. The cap runs from the release and
        // sound never restarts it, so music after a call cannot keep the recording going.
        var callSoundHolds = effectiveCall is null
            && nowUtc - _releasedAtUtc!.Value < CallSoundHoldCap
            && nowUtc - callSoundHeardAtUtc < CallSoundRecentWindow;

        if (_countdownStartedAtUtc.HasValue)
        {
            var callIsBack = effectiveCall is not null && (_countdownStartedByMicRelease || hasRecentCaptureAudio);
            if (callIsBack || (_countdownStartedByMicRelease && callSoundHolds))
            {
                _countdownStartedAtUtc = null;
                _countdownDisplayed = false;
                _countdownStartedByMicRelease = false;
                _quietStartedAtUtc = null;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
            }

            // Do not advance countdown or auto-stop unless the UI confirmed the countdown card appeared.
            if (!_countdownDisplayed)
            {
                return CallDetectionDecision.None;
            }

            var countdown = _countdownStartedByMicRelease ? EndCountdownDuration : QuietAnswerWindow;
            var elapsedCountdown = nowUtc - _countdownStartedAtUtc.Value;
            if (elapsedCountdown >= countdown)
            {
                _countdownStartedAtUtc = null;
                _countdownDisplayed = false;
                _countdownStartedByMicRelease = false;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.AutoStopRecording, _trackedAppName, 0);
            }

            var remaining = Math.Max(1, (int)Math.Ceiling((countdown - elapsedCountdown).TotalSeconds));
            if (remaining != _lastCountdownSeconds)
            {
                _lastCountdownSeconds = remaining;
                return new CallDetectionDecision(
                    CallDetectionActionKind.UpdateEndCountdown,
                    _trackedAppName,
                    remaining,
                    IsQuietCheck: !_countdownStartedByMicRelease);
            }

            return CallDetectionDecision.None;
        }

        var startedAt = _recordingStartedAtUtc ?? nowUtc;
        if (nowUtc - startedAt < MinimumRecordingAge)
        {
            return CallDetectionDecision.None;
        }

        var shouldTriggerEnd = false;
        var triggeredByMicRelease = false;
        if (effectiveCall is null)
        {
            _micReleasedAtUtc ??= nowUtc;
            if (!callSoundHolds && nowUtc - _micReleasedAtUtc.Value >= ReleaseDebounce)
            {
                shouldTriggerEnd = true;
                triggeredByMicRelease = true;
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
                    triggeredByMicRelease = false;
                }
            }
        }

        if (!shouldTriggerEnd)
        {
            return CallDetectionDecision.None;
        }

        _countdownStartedAtUtc = nowUtc;
        _countdownDisplayed = false;
        _countdownStartedByMicRelease = triggeredByMicRelease;
        var initialRemaining = (int)(triggeredByMicRelease ? EndCountdownDuration : QuietAnswerWindow).TotalSeconds;
        _lastCountdownSeconds = initialRemaining;
        return new CallDetectionDecision(
            CallDetectionActionKind.ShowEndCountdown,
            _trackedAppName,
            initialRemaining,
            IsQuietCheck: !triggeredByMicRelease);
    }

    private CallDetectionDecision HandleOffMode()
    {
        _detectorOwnedRecording = false;
        _endFollowingReleased = false;
        _recordingStartedAtUtc = null;
        _pendingStartUntilUtc = null;
        _trackedAppName = null;
        _trackedCall = null;
        _activeCallKey = null;
        _offeredCallKey = null;
        _micReleasedAtUtc = _releasedAtUtc = null;
        _quietStartedAtUtc = null;
        _lastCountdownSeconds = -1;

        if (_askPromptVisible)
        {
            _askPromptVisible = false;
            _offeredCallKey = null;
            return new CallDetectionDecision(CallDetectionActionKind.DismissAskPrompt);
        }

        if (_countdownStartedAtUtc.HasValue)
        {
            _countdownStartedAtUtc = null;
            _countdownDisplayed = false;
            _countdownStartedByMicRelease = false;
            return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
        }

        return CallDetectionDecision.None;
    }

    private static string BuildCallKey(DetectedCallSignal signal) =>
        string.IsNullOrWhiteSpace(signal.CallingRoomKey)
            ? $"{signal.ProcessId}:{signal.ProcessName}:{signal.AppName}"
            : $"{signal.ProcessId}:{signal.ProcessName}:{signal.AppName}:{signal.CallingRoomKey}";

    private static string BuildAlwaysAsksRoomIdentity(DetectedCallSignal signal) =>
        string.IsNullOrWhiteSpace(signal.CallingRoomKey)
            ? signal.AppName
            : $"{signal.AppName}:{signal.CallingRoomKey}";

    private static string? NormalizeAppName(string? candidate, string? fallback) =>
        string.IsNullOrWhiteSpace(candidate) ? fallback : candidate.Trim();
}
