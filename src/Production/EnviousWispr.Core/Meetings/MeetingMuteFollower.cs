namespace EnviousWispr.Core.Meetings;

public enum CallSelfMuteState
{
    Unknown = 0,
    Muted = 1,
    Unmuted = 2,
}

public enum MeetingMuteFollowState
{
    Disabled = 0,
    Unbound = 1,
    Checking = 2,
    Muted = 3,
    Unmuted = 4,
    CannotSee = 5,
}

public sealed record CallSelfMuteReading(
    CallSelfMuteState State,
    string? AppName = null,
    DateTimeOffset? ObservedAtUtc = null,
    bool CanSeeMuteState = true)
{
    public static CallSelfMuteReading Unavailable(string? appName = null, DateTimeOffset? observedAtUtc = null) =>
        new(CallSelfMuteState.Unknown, appName, observedAtUtc, CanSeeMuteState: false);
}

public sealed record MeetingMuteFollowSnapshot(
    MeetingMuteFollowState State,
    bool ShouldMuteMicrophone,
    string? AppName = null);

public interface ICallMuteReader
{
    Task<CallSelfMuteReading> ReadSelfMuteAsync(
        DetectedCallSignal? activeCall,
        CancellationToken cancellationToken = default);
}

public interface ICaptureSessionMuteProbe
{
    Task<bool?> TryReadProcessCaptureMuteAsync(
        int processId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure fail-open state machine governing EnviousMeet call mute following (#4248).
/// Any unknown, unconfirmed, stale, disabled, or cannot-see state immediately fails open
/// (<c>ShouldMuteMicrophone = false</c>) so the user's microphone is never silenced unexpectedly.
/// </summary>
public sealed class MeetingMuteFollower
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan DefaultStalenessTimeout = TimeSpan.FromSeconds(2.5);

    private readonly TimeSpan _debounce;
    private readonly TimeSpan _stalenessTimeout;

    private bool _enabled;
    private bool _bound;
    private string? _boundAppName;
    private MeetingMuteFollowState _state;
    private DateTimeOffset? _lastValidReadingUtc;
    private CallSelfMuteState _pendingTargetState;
    private DateTimeOffset? _pendingTargetSinceUtc;

    public MeetingMuteFollower(
        bool enabled,
        TimeSpan? debounce = null,
        TimeSpan? stalenessTimeout = null)
    {
        _enabled = enabled;
        _debounce = debounce ?? DefaultDebounce;
        _stalenessTimeout = stalenessTimeout ?? DefaultStalenessTimeout;
        _state = enabled ? MeetingMuteFollowState.Unbound : MeetingMuteFollowState.Disabled;
    }

    public MeetingMuteFollowSnapshot Current => new(
        _state,
        ShouldMuteMicrophone: _state == MeetingMuteFollowState.Muted,
        _boundAppName);

    public MeetingMuteFollowSnapshot SetEnabled(bool enabled)
    {
        if (_enabled == enabled)
        {
            return Current;
        }

        _enabled = enabled;
        ClearPendingTransition();
        _lastValidReadingUtc = null;
        _state = enabled
            ? (_bound ? MeetingMuteFollowState.Checking : MeetingMuteFollowState.Unbound)
            : MeetingMuteFollowState.Disabled;
        return Current;
    }

    public MeetingMuteFollowSnapshot Bind(string? appName)
    {
        _bound = true;
        _boundAppName = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim();
        _lastValidReadingUtc = null;
        ClearPendingTransition();
        if (_enabled)
        {
            _state = MeetingMuteFollowState.Checking;
        }

        return Current;
    }

    public MeetingMuteFollowSnapshot Unbind()
    {
        _bound = false;
        _boundAppName = null;
        _lastValidReadingUtc = null;
        ClearPendingTransition();
        if (_enabled)
        {
            _state = MeetingMuteFollowState.Unbound;
        }

        return Current;
    }

    public MeetingMuteFollowSnapshot Reset()
    {
        _bound = false;
        _boundAppName = null;
        _lastValidReadingUtc = null;
        ClearPendingTransition();
        _state = _enabled ? MeetingMuteFollowState.Unbound : MeetingMuteFollowState.Disabled;
        return Current;
    }

    public MeetingMuteFollowSnapshot ApplyReading(CallSelfMuteReading reading, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (!_enabled)
        {
            _state = MeetingMuteFollowState.Disabled;
            return Current;
        }

        if (!_bound)
        {
            _state = MeetingMuteFollowState.Unbound;
            return Current;
        }

        if (!string.IsNullOrWhiteSpace(reading.AppName))
        {
            _boundAppName = reading.AppName.Trim();
        }

        var observedAt = reading.ObservedAtUtc ?? nowUtc;
        var isStale = nowUtc - observedAt > _stalenessTimeout;
        if (!reading.CanSeeMuteState || reading.State == CallSelfMuteState.Unknown || isStale)
        {
            ClearPendingTransition();
            _state = MeetingMuteFollowState.CannotSee;
            return Current;
        }

        _lastValidReadingUtc = observedAt;

        var desiredState = reading.State == CallSelfMuteState.Muted
            ? MeetingMuteFollowState.Muted
            : MeetingMuteFollowState.Unmuted;

        if (_state == desiredState)
        {
            ClearPendingTransition();
            return Current;
        }

        // Fail open immediately on the first confirmed Unmuted reading so speech onset is never clipped;
        // debounce only transitions into Muted to ignore transient UI glitches.
        if (desiredState == MeetingMuteFollowState.Unmuted)
        {
            _state = MeetingMuteFollowState.Unmuted;
            ClearPendingTransition();
            return Current;
        }

        if (_pendingTargetState != reading.State)
        {
            _pendingTargetState = reading.State;
            _pendingTargetSinceUtc = nowUtc;
        }

        if (_debounce <= TimeSpan.Zero ||
            (_pendingTargetSinceUtc.HasValue && nowUtc - _pendingTargetSinceUtc.Value >= _debounce))
        {
            _state = desiredState;
            ClearPendingTransition();
        }

        return Current;
    }

    public MeetingMuteFollowSnapshot Advance(DateTimeOffset nowUtc)
    {
        if (!_enabled || !_bound || !_lastValidReadingUtc.HasValue)
        {
            return Current;
        }

        if ((_state == MeetingMuteFollowState.Muted || _state == MeetingMuteFollowState.Unmuted) &&
            nowUtc - _lastValidReadingUtc.Value > _stalenessTimeout)
        {
            ClearPendingTransition();
            _state = MeetingMuteFollowState.CannotSee;
        }

        return Current;
    }

    private void ClearPendingTransition()
    {
        _pendingTargetState = CallSelfMuteState.Unknown;
        _pendingTargetSinceUtc = null;
    }
}
