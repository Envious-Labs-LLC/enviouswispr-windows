using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// Orchestrates call mute following during an active EnviousMeet recording, polling
/// <see cref="ICallMuteReader"/>, advancing <see cref="MeetingMuteFollower"/> with
/// fail-open semantics, and updating the local microphone recording gate outside locks.
/// </summary>
public sealed class MeetingMuteFollowCoordinator : IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);

    private readonly ICallMuteReader _muteReader;
    private readonly ICallSignalSource _callSignalSource;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _isMeetingRecording;
    private readonly Action<bool> _setMicMutedGate;
    private readonly TimeProvider _timeProvider;
    private readonly MeetingMuteFollower _follower;
    private readonly object _gate = new();

    private CancellationTokenSource? _sessionCts;
    private Task? _pollTask;
    private Task? _inFlightEvalTask;
    private DetectedCallSignal? _lastCallSignal;
    private long _sessionEpoch;
    private int _pollInProgress;
    private MeetingMuteFollowSnapshot _lastPublished;
    private bool _disposed;

    public MeetingMuteFollowCoordinator(
        ICallMuteReader muteReader,
        ICallSignalSource callSignalSource,
        Func<bool> isEnabled,
        Func<bool> isMeetingRecording,
        Action<bool> setMicMutedGate,
        TimeProvider? timeProvider = null,
        TimeSpan? debounce = null,
        TimeSpan? stalenessTimeout = null)
    {
        _muteReader = muteReader ?? throw new ArgumentNullException(nameof(muteReader));
        _callSignalSource = callSignalSource ?? throw new ArgumentNullException(nameof(callSignalSource));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        _isMeetingRecording = isMeetingRecording ?? throw new ArgumentNullException(nameof(isMeetingRecording));
        _setMicMutedGate = setMicMutedGate ?? throw new ArgumentNullException(nameof(setMicMutedGate));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _follower = new MeetingMuteFollower(_isEnabled(), debounce, stalenessTimeout);
        _lastPublished = _follower.Current;
    }

    public event Action<MeetingMuteFollowSnapshot>? StatusChanged;

    public MeetingMuteFollowSnapshot CurrentStatus
    {
        get
        {
            lock (_gate)
            {
                return _follower.Current;
            }
        }
    }

    public void StartSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancellationTokenSource? previousCts;
        MeetingMuteFollowSnapshot? toPublish;
        lock (_gate)
        {
            previousCts = _sessionCts;
            _sessionEpoch++;
            var epoch = _sessionEpoch;
            _lastCallSignal = null;
            _ = _follower.Reset();
            var enabled = _isEnabled();
            var snap = _follower.SetEnabled(enabled);
            _sessionCts = new CancellationTokenSource();
            _pollTask = RunPollLoopAsync(epoch, _sessionCts.Token);
            toPublish = CapturePublishLocked(snap, force: true, resetGateIfUnmuted: enabled ? false : true);
        }

        previousCts?.Cancel();
        previousCts?.Dispose();
        EmitStatus(toPublish);
    }

    public void NotifyPreferencesChanged()
    {
        var enabled = _isEnabled();
        MeetingMuteFollowSnapshot? toPublish;
        lock (_gate)
        {
            var snap = _follower.SetEnabled(enabled);
            toPublish = CapturePublishLocked(snap, force: false);
        }

        if (!enabled)
        {
            _setMicMutedGate(false);
        }

        EmitStatus(toPublish);
    }

    public Task StopSessionAsync() => StopSessionAsync(resetMuteGate: true);

    public async Task StopSessionAsync(bool resetMuteGate)
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        MeetingMuteFollowSnapshot? toPublish;
        lock (_gate)
        {
            cts = _sessionCts;
            pollTask = _pollTask;
            _sessionEpoch++;
            _sessionCts = null;
            _pollTask = null;
            _lastCallSignal = null;
            var snap = _follower.Reset();
            toPublish = CapturePublishLocked(snap, force: true, applyMuteGate: resetMuteGate);
        }

        if (resetMuteGate)
        {
            _setMicMutedGate(false);
        }

        EmitStatus(toPublish);

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        if (pollTask is not null)
        {
            try
            {
                await pollTask.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        Task? inFlightEvalTask;
        lock (_gate)
        {
            inFlightEvalTask = _inFlightEvalTask;
            _inFlightEvalTask = null;
        }

        if (inFlightEvalTask is not null)
        {
            try
            {
                await inFlightEvalTask.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public void AdvanceStaleness()
    {
        if (_disposed)
        {
            return;
        }

        MeetingMuteFollowSnapshot? toPublish;
        lock (_gate)
        {
            if (!_isMeetingRecording() || !_isEnabled())
            {
                return;
            }

            var before = _follower.Current;
            var after = _follower.Advance(_timeProvider.GetUtcNow());
            toPublish = after.Equals(before) ? null : CapturePublishLocked(after, force: false);
        }

        EmitStatus(toPublish);
    }

    public Task EvaluateOnceAsync(CancellationToken cancellationToken = default)
    {
        long epoch;
        Task? active;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            epoch = _sessionEpoch;
            active = _inFlightEvalTask;
        }

        if (Volatile.Read(ref _pollInProgress) != 0 && active is not null)
        {
            return active;
        }

        return EvaluateForEpochAsync(epoch, cancellationToken);
    }

    private async Task EvaluateForEpochAsync(long epoch, CancellationToken cancellationToken)
    {
        if (_disposed || Interlocked.CompareExchange(ref _pollInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var isRecording = _isMeetingRecording();
            var enabled = _isEnabled();
            if (!isRecording || !enabled)
            {
                MeetingMuteFollowSnapshot? idlePublish = null;
                var shouldResetGate = false;
                lock (_gate)
                {
                    if (_disposed || epoch != _sessionEpoch)
                    {
                        return;
                    }

                    var snap = isRecording ? _follower.SetEnabled(enabled) : _follower.Reset();
                    if (!enabled && snap.State != MeetingMuteFollowState.Disabled)
                    {
                        snap = _follower.SetEnabled(false);
                    }

                    idlePublish = CapturePublishLocked(snap, force: false);
                    shouldResetGate = true;
                }

                if (shouldResetGate)
                {
                    _setMicMutedGate(false);
                }

                EmitStatus(idlePublish);
                return;
            }

            var call = await _callSignalSource.ProbeActiveCallAsync(cancellationToken).ConfigureAwait(false);
            MeetingMuteFollowSnapshot? bindPublish = null;
            if (call is not null)
            {
                lock (_gate)
                {
                    if (_disposed || epoch != _sessionEpoch || !_isMeetingRecording() || !_isEnabled())
                    {
                        return;
                    }

                    var sameCall = _lastCallSignal is not null &&
                                   (_lastCallSignal.ProcessId == call.ProcessId ||
                                       _lastCallSignal.IsTeamsApp && call.IsTeamsApp) &&
                                   string.Equals(_lastCallSignal.AppName, call.AppName, StringComparison.Ordinal);
                    if (!sameCall)
                    {
                        _lastCallSignal = call;
                        var boundSnap = _follower.Bind(call.AppName);
                        bindPublish = CapturePublishLocked(boundSnap, force: false);
                    }
                }

                EmitStatus(bindPublish);
                var reading = await _muteReader.ReadSelfMuteAsync(call, cancellationToken).ConfigureAwait(false);
                ApplyReadingAndPublish(epoch, reading);
                return;
            }

            // No live call detected: check if UAT override is set, otherwise unbind cleanly.
            var uatReading = await _muteReader.ReadSelfMuteAsync(null, cancellationToken).ConfigureAwait(false);
            if (uatReading.CanSeeMuteState || uatReading.State != CallSelfMuteState.Unknown)
            {
                var uatApp = string.IsNullOrWhiteSpace(uatReading.AppName) ? "Zoom" : uatReading.AppName.Trim();
                lock (_gate)
                {
                    if (_disposed || epoch != _sessionEpoch || !_isMeetingRecording() || !_isEnabled())
                    {
                        return;
                    }

                    var sameUat = _lastCallSignal is not null &&
                                  _lastCallSignal.ProcessId == 0 &&
                                  string.Equals(_lastCallSignal.AppName, uatApp, StringComparison.Ordinal);
                    if (!sameUat)
                    {
                        _lastCallSignal = new DetectedCallSignal(uatApp, "zoom", false, 0);
                        _ = _follower.Bind(uatApp);
                    }
                }

                ApplyReadingAndPublish(epoch, uatReading);
                return;
            }

            MeetingMuteFollowSnapshot? unbindPublish;
            lock (_gate)
            {
                if (_disposed || epoch != _sessionEpoch || !_isMeetingRecording() || !_isEnabled())
                {
                    return;
                }

                _lastCallSignal = null;
                var unbound = _follower.Unbind();
                unbindPublish = CapturePublishLocked(unbound, force: false);
            }

            EmitStatus(unbindPublish);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            ApplyReadingAndPublish(epoch, CallSelfMuteReading.Unavailable(observedAtUtc: _timeProvider.GetUtcNow()));
        }
        finally
        {
            Interlocked.Exchange(ref _pollInProgress, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopSessionAsync().ConfigureAwait(false);
    }

    private void ApplyReadingAndPublish(long epoch, CallSelfMuteReading reading)
    {
        MeetingMuteFollowSnapshot? toPublish;
        MeetingMuteFollowSnapshot after;
        lock (_gate)
        {
            if (_disposed || epoch != _sessionEpoch || !_isMeetingRecording() || !_isEnabled())
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            after = _follower.ApplyReading(reading, now);
            after = _follower.Advance(now);
            toPublish = CapturePublishLocked(after, force: false);
        }

        EmitStatus(toPublish);
    }

    private async Task RunPollLoopAsync(long epoch, CancellationToken cancellationToken)
    {
        LaunchEvaluateIfIdle(epoch, cancellationToken);
        using var timer = new PeriodicTimer(PollInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                AdvanceStaleness();
                LaunchEvaluateIfIdle(epoch, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void LaunchEvaluateIfIdle(long epoch, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _pollInProgress) != 0 || _disposed || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var evalTask = EvaluateForEpochAsync(epoch, cancellationToken);
        lock (_gate)
        {
            if (epoch == _sessionEpoch)
            {
                _inFlightEvalTask = evalTask;
            }
        }
    }

    private MeetingMuteFollowSnapshot? CapturePublishLocked(
        MeetingMuteFollowSnapshot snapshot,
        bool force,
        bool applyMuteGate = true,
        bool resetGateIfUnmuted = true)
    {
        if (applyMuteGate && (snapshot.ShouldMuteMicrophone || resetGateIfUnmuted))
        {
            _setMicMutedGate(snapshot.ShouldMuteMicrophone);
        }

        if (!force && snapshot.Equals(_lastPublished))
        {
            return null;
        }

        _lastPublished = snapshot;
        return snapshot;
    }

    private void EmitStatus(MeetingMuteFollowSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            StatusChanged?.Invoke(snapshot);
        }
    }
}
