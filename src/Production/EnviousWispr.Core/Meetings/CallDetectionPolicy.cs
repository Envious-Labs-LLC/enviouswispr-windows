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
    /// <summary>The offered call is an app the person added, so the app knows no name to title a meeting with.</summary>
    public bool IsAddedApp { get; init; }

    /// <summary>On an automatic stop that a released microphone started: when it was let go.</summary>
    public DateTimeOffset? MicReleasedAtUtc { get; init; }

    public static CallDetectionDecision None { get; } = new(CallDetectionActionKind.None);
}

/// <summary>
/// Pure policy state machine governing EnviousMeet automatic call prompts, auto-start,
/// 1.5s mic-release debounce, 15s minimum recording age, 10-minute quiet backstop,
/// single-call manual-start follow, unseen-card deferrals, and end-of-call countdowns.
/// A recording never ends during a call: when unsure it goes on, or asks.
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

    // A call joined long after a hand start is more likely a break in a talk being recorded than its subject.
    public static readonly TimeSpan HandStartFollowWindow = TimeSpan.FromMinutes(10);

    private bool _detectorOwnedRecording;
    private DateTimeOffset? _handStartedAtUtc; // Started by hand with no call, and none taken up yet.
    private DetectedCallSignal? _keptCall; // Kept with the microphone free: no count until it is on it again.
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
    private bool _countdownPaused;
    private TimeSpan _countdownLength; // What was left to count when the card last started or paused.
    private int _lastCountdownSeconds = -1;

    /// <summary>
    /// Whether the quiet check may count the recording as silent. Never for one that records only the person's
    /// voice: somebody listening to a long call is quiet, and the call cannot be heard.
    /// </summary>
    public static bool HasRecentAudio(bool recordsOnlyMyVoice, bool heardAudio) => recordsOnlyMyVoice || heardAudio;

    /// <summary>
    /// When call sound was last heard, for the hold after the microphone is released. A recording of only the
    /// person's voice cannot hear the call, so its released microphone is held for the whole <see cref="CallSoundHoldCap"/>.
    /// </summary>
    public static DateTimeOffset? CallSoundHeardAt(bool recordsOnlyMyVoice, DateTimeOffset nowUtc, DateTimeOffset? heardAtUtc) =>
        recordsOnlyMyVoice ? nowUtc : heardAtUtc;

    public bool IsAskPromptVisible => _askPromptVisible;

    public bool IsEndCountdownActive => _countdownStartedAtUtc.HasValue;

    public bool IsDetectorFollowingCall => _detectorOwnedRecording;

    public bool IsDeclined(DetectedCallSignal call) => _declinedCallKeys.Contains(BuildCallKey(call));

    public bool AwaitsCallAfterHandStart(DateTimeOffset nowUtc) =>
        nowUtc - _handStartedAtUtc <= HandStartFollowWindow;

    public DetectedCallSignal? ActiveTrackedBrowserCall =>
        _detectorOwnedRecording && _trackedCall is { IsBrowser: true }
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

    /// <summary>The added app a recording is following, by its identity.</summary>
    public string? FollowedAddedApp =>
        _detectorOwnedRecording && _trackedCall is { IsAddedApp: true } call ? call.CallingRoomKey : null;

    /// <summary>The call a recording is following; one just started from the card follows the call that was offered.</summary>
    public DetectedCallSignal? FollowedCall => _detectorOwnedRecording ? _trackedCall ?? _lastObservedCall : null;

    /// <summary>The followed app was switched off or taken off the list: the recording goes on as one started by hand.</summary>
    /// <returns>True when an end countdown was running, and so has to be withdrawn.</returns>
    public bool ForgetFollowedCall()
    {
        var countingDown = _countdownStartedAtUtc.HasValue;
        // The same as a hand start with detection off; the time is not used then.
        NotifyRecordingStartedManually(MeetingCallDetectionMode.Off, activeCall: null, default);
        return countingDown;
    }

    public void NotifyRecordingStartedFromAsk(string? appName, DateTimeOffset nowUtc)
    {
        _detectorOwnedRecording = true;
        _handStartedAtUtc = null;
        _keptCall = null;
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
        // The call is still followed. With the microphone already free, nothing counts until this call takes it
        // again; with the call still on it (the quiet card), the next hang-up counts.
        _keptCall = IsSameRoom(_lastObservedCall, _trackedCall)
            ? null
            : _trackedCall ?? new(_trackedAppName ?? string.Empty, string.Empty, false, 0);
        _countdownStartedAtUtc = null;
        _countdownDisplayed = false;
        _countdownStartedByMicRelease = false;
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
        _handStartedAtUtc = null;
        _keptCall = null;

        // An added app only ever offers itself: a hand start beside it stays a hand recording.
        if (mode != MeetingCallDetectionMode.Off && activeCall is { IsAddedApp: false })
        {
            Follow(activeCall, nowUtc);
            return;
        }

        _detectorOwnedRecording = false;
        _handStartedAtUtc = mode == MeetingCallDetectionMode.Off ? null : nowUtc;
        _recordingStartedAtUtc = null;
        _trackedAppName = null;
        _trackedCall = null;
        _activeCallKey = null;
    }

    private void Follow(DetectedCallSignal call, DateTimeOffset recordingStartedAtUtc)
    {
        _detectorOwnedRecording = true;
        _handStartedAtUtc = null;
        _recordingStartedAtUtc = recordingStartedAtUtc;
        _trackedAppName = call.AppName;
        _trackedCall = call;
        _activeCallKey = BuildCallKey(call);
        _lastObservedCallKey = _activeCallKey;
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
        _handStartedAtUtc = null;
        _keptCall = null;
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
            return new CallDetectionDecision(CallDetectionActionKind.ShowAskPrompt, activeCall.AppName)
            {
                IsAddedApp = activeCall.IsAddedApp,
            };
        }

        _askPromptVisible = false;
        _offeredCallKey = null;
        _detectorOwnedRecording = true;
        _handStartedAtUtc = null;
        _keptCall = null;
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

        // A hand start takes up one proven call, and only when nothing else holds the microphone.
        if (!_detectorOwnedRecording && AwaitsCallAfterHandStart(nowUtc) &&
            activeCall is { IsMicrophoneOnly: false, IsAlwaysAsks: false, SharesMicrophone: false } &&
            !_declinedCallKeys.Contains(BuildCallKey(activeCall)))
        {
            Follow(activeCall, _handStartedAtUtc!.Value);
        }

        if (mode == MeetingCallDetectionMode.Off || !_detectorOwnedRecording)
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
            if (IsSameRoom(effectiveCall, _keptCall))
            {
                _keptCall = null;
            }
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
            // The quiet card asks about silence, so any sound withdraws it, also while the microphone is free.
            var callIsBack = _countdownStartedByMicRelease ? effectiveCall is not null : hasRecentCaptureAudio;
            if (callIsBack)
            {
                _countdownStartedAtUtc = null;
                _countdownDisplayed = false;
                _countdownStartedByMicRelease = false;
                _quietStartedAtUtc = null;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
            }

            // As on the Mac: call sound hides a release countdown, which then goes on with the time it had left.
            if (_countdownStartedByMicRelease && (callSoundHolds || _countdownPaused))
            {
                if (!_countdownPaused)
                {
                    if (_countdownDisplayed)
                    {
                        var left = _countdownLength - (nowUtc - _countdownStartedAtUtc.Value);
                        _countdownLength = left > TimeSpan.Zero ? left : TimeSpan.Zero;
                    }

                    _countdownPaused = true;
                    _countdownDisplayed = false;
                    return new CallDetectionDecision(CallDetectionActionKind.DismissEndCountdown);
                }

                if (callSoundHolds)
                {
                    return CallDetectionDecision.None;
                }

                _countdownPaused = false;
                _countdownStartedAtUtc = nowUtc;
                _countdownDisplayed = false;
                _lastCountdownSeconds = Math.Max(1, (int)Math.Ceiling(_countdownLength.TotalSeconds));
                return new CallDetectionDecision(
                    CallDetectionActionKind.ShowEndCountdown, _trackedAppName, _lastCountdownSeconds);
            }

            // Do not advance countdown or auto-stop unless the UI confirmed the countdown card appeared.
            if (!_countdownDisplayed)
            {
                return CallDetectionDecision.None;
            }

            var elapsedCountdown = nowUtc - _countdownStartedAtUtc.Value;
            if (elapsedCountdown >= _countdownLength)
            {
                var releasedAt = _countdownStartedByMicRelease ? _releasedAtUtc : null;
                _countdownStartedAtUtc = null;
                _countdownDisplayed = false;
                _countdownStartedByMicRelease = false;
                _lastCountdownSeconds = -1;
                return new CallDetectionDecision(CallDetectionActionKind.AutoStopRecording, _trackedAppName, 0)
                {
                    MicReleasedAtUtc = releasedAt,
                };
            }

            var remaining = Math.Max(1, (int)Math.Ceiling((_countdownLength - elapsedCountdown).TotalSeconds));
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
        if (effectiveCall is null && _keptCall is null)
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
        _countdownPaused = false;
        _countdownLength = triggeredByMicRelease ? EndCountdownDuration : QuietAnswerWindow;
        var initialRemaining = (int)_countdownLength.TotalSeconds;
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
        _handStartedAtUtc = null;
        _keptCall = null;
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

    // A browser call is told from another of the same service by its room, where one is known.
    private static bool IsSameRoom(DetectedCallSignal? call, DetectedCallSignal? other) =>
        call is not null && other is not null &&
        string.Equals(call.AppName, other.AppName, StringComparison.Ordinal) &&
        (call.CallingRoomKey is null || other.CallingRoomKey is null ||
            string.Equals(call.CallingRoomKey, other.CallingRoomKey, StringComparison.OrdinalIgnoreCase));

    private static string BuildCallKey(DetectedCallSignal signal) =>
        signal.IsTeamsApp ? signal.AppName :
        signal.IsAddedApp ? $"added:{signal.CallingRoomKey}" :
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
