using System.Buffers.Binary;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Audio;

public sealed class WasapiAudioCapture :
    IMicrophoneTestCapture,
    IAudioIncrementalSnapshotSource,
    ICaptureStartTimings,
    IWarmAudioCapture,
    ISilentMicSampleSource
{
    public static readonly TimeSpan DefaultHardCaptureBackstop = TimeSpan.FromMinutes(61);
    public static readonly TimeSpan WiredFirstPacketTimeout = TimeSpan.FromMilliseconds(800);
    public static readonly TimeSpan BluetoothFirstPacketTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan BluetoothSettlingProbeDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan BluetoothColdStartSettlingDelay = TimeSpan.FromMilliseconds(250);
    private const int PreRollCapacitySamples = 8_000;
    private const int MuteProbeIntervalSamples = 8_000;

    private static readonly AudioBufferFormat CaptureFormat = new(
        AudioSampleConverter.TargetSampleRate,
        Channels: 1,
        AudioSampleEncoding.Ieee754Single);

    private enum CaptureState
    {
        Cold = 0,
        WarmIdle = 1,
        Capturing = 2,
        DrainingToWarm = 3,
    }

    private readonly object _bufferGate = new();
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Task> _pendingWarmTeardowns = new();
    private int _nextWarmTeardownId;
    private readonly MemoryStream _capturedBytes = new();
    private readonly float[] _preRollRing = new float[PreRollCapacitySamples];
    private readonly TimeLimitedRecorderFactory _recorderFactory;
    private readonly Func<AudioDeviceId?, bool> _isBluetoothDevice;
    private readonly Func<AudioDeviceId, bool> _isHeadsetQuiet;
    private readonly Func<MicrophoneConsent> _readConsent;
    private readonly TimeSpan _stopTimeout;
    private readonly long _maxCapturedBytes;
    private readonly TimeProvider _timeProvider;
    private IAudioRecorderSession? _recorder;
    private TaskCompletionSource<Exception?>? _recordingStopped;
    private TaskCompletionSource? _warmDrainTcs;
    private AudioCaptureRequest? _request;
    private AudioDeviceId? _warmDeviceId;
    private ITimer? _warmTeardownTimer;
    private ITimer? _headsetCheckTimer;
    private int _headsetQuestionOut;
    // Replaced whole, never changed in place, so a reader needs no lock.
    private volatile HashSet<AudioDeviceId> _heldHeadsets = [];
    private ITimer? _firstPacketWatchdogTimer;
    private CaptureState _state = CaptureState.Cold;
    private int _warmPolicy = (int)MicrophoneWarmPolicy.Off;
    private long _warmIdleSinceTimestamp;
    private long? _lastWarmPacketTimestamp;
    private long _warmGeneration;
    private long _captureAttemptGeneration;
    private int _inFlightCaptureCallbacks;
    private int _preRollWriteIndex;
    private int _preRollCount;
    private int _drainedPreRollSampleCount;
    private int _exactZeroRunSamples;
    private bool _exactZeroSinceTakeStart = true;
    private bool _sawNonZeroPostPreRoll;
    private bool _lastCaptureWasWholeZero;
    private bool _isEndpointMuted;
    private bool _lastCaptureWasEndpointMuted;
    private AppErrorCode? _stallErrorCode;
    private volatile bool _isCapturing;
    private volatile bool _clientRequestedStop;
    private volatile bool _backendStopped;
    private volatile bool _unexpectedStop;
    private bool _suppressUnexpectedStopEvent;
    private int _backstopTriggered;
    private int _backstopSignalled;
    private bool _disposed;
    private Action<ReadOnlyMemory<float>>? _recoverySpoolSink;
    private readonly object _spoolDispatchGate = new();
    private float[]? _pendingWarmPreRollSpoolPacket;
    // What arrives while a stop is still running: saved with the recording only if it does stop (#724).
    private List<float[]>? _spoolAfterRelease;
    private long? _lastDeviceOpenMilliseconds;
    private long? _lastStreamStartMilliseconds;
    private int _packets;
    private int _silentPackets;
    private float _peak;
    private float _rms;

    public WasapiAudioCapture()
        : this(
            new WasapiRecorderFactory(),
            TimeSpan.FromSeconds(2),
            DefaultHardCaptureBackstop,
            TimeProvider.System,
            WasapiDeviceCatalog.IsBluetoothDevice,
            defaultDeviceId: WasapiDeviceCatalog.CachedDefaultCaptureId,
            isHeadsetQuiet: new WindowsHeadsetPlaybackProbe().IsQuiet)
    {
    }

    /// <summary>
    /// Registers or clears an incremental mono 16 kHz PCM sink used to stream live capture audio into an
    /// encrypted recovery spool without disturbing capture buffers or hot-path latencies.
    /// </summary>
    public void AttachRecoverySpoolSink(Action<ReadOnlyMemory<float>>? sink) =>
        Volatile.Write(ref _recoverySpoolSink, sink);

    private void PublishSpoolPacket(float[]? livePacket)
    {
        lock (_spoolDispatchGate)
        {
            float[]? preRoll;
            lock (_bufferGate)
            {
                preRoll = _pendingWarmPreRollSpoolPacket;
                _pendingWarmPreRollSpoolPacket = null;
                if (livePacket is not null && _spoolAfterRelease is { } afterRelease)
                {
                    afterRelease.Add(livePacket);
                    livePacket = null;
                }
            }

            var sink = Volatile.Read(ref _recoverySpoolSink);
            if (sink is null)
            {
                return;
            }

            if (preRoll is { Length: > 0 })
            {
                sink(preRoll);
            }

            if (livePacket is { Length: > 0 })
            {
                sink(livePacket);
            }
        }
    }

    private void SaveWhatArrivedWhileStopping()
    {
        lock (_spoolDispatchGate)
        {
            List<float[]>? packets;
            lock (_bufferGate)
            {
                packets = _spoolAfterRelease;
                _spoolAfterRelease = null;
            }

            if (packets is not null && Volatile.Read(ref _recoverySpoolSink) is { } sink)
            {
                foreach (var packet in packets)
                {
                    sink(packet);
                }
            }
        }
    }

    internal WasapiAudioCapture(
        IAudioRecorderFactory recorderFactory,
        TimeSpan stopTimeout,
        TimeSpan? hardCaptureBackstop = null,
        TimeProvider? timeProvider = null,
        Func<AudioDeviceId?, bool>? isBluetoothDevice = null,
        Func<MicrophoneConsent>? readConsent = null,
        TimeSpan? deviceCallLimit = null,
        Func<string?>? defaultDeviceId = null,
        Func<AudioDeviceId, bool>? isHeadsetQuiet = null)
    {
        ArgumentNullException.ThrowIfNull(recorderFactory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(stopTimeout, TimeSpan.Zero);
        var effectiveBackstop = hardCaptureBackstop ?? DefaultHardCaptureBackstop;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveBackstop, TimeSpan.Zero);

        _timeProvider = timeProvider ?? TimeProvider.System;
        // Five seconds, the Mac's limit: a sleeping headset opens inside it, a stuck driver never does (#724).
        _recorderFactory = new TimeLimitedRecorderFactory(
            recorderFactory,
            deviceCallLimit ?? TimeSpan.FromSeconds(5),
            defaultDeviceId ?? (static () => null),
            _timeProvider);
        _isBluetoothDevice = isBluetoothDevice ?? (static _ => false);
        // Nobody to ask means nobody can say it is quiet, and a headset that cannot be vouched for is let go.
        _isHeadsetQuiet = isHeadsetQuiet ?? (static _ => false);
        _readConsent = readConsent ?? WindowsMicrophoneConsent.Read;
        _stopTimeout = stopTimeout;
        var requestedSamples = effectiveBackstop.TotalSeconds * AudioSampleConverter.TargetSampleRate;
        var maxSamples = requestedSamples >= (int.MaxValue / sizeof(float))
            ? int.MaxValue / sizeof(float)
            : Math.Max(1L, (long)Math.Ceiling(requestedSamples));
        _maxCapturedBytes = maxSamples * sizeof(float);
    }

    public event EventHandler<AudioLevel>? LevelChanged;

    public event EventHandler<AudioCaptureStopped>? UnexpectedStop;

    public event EventHandler<DictationSessionId>? MaxDurationBackstopReached;

    public bool IsCapturing => _isCapturing;

    public MicrophoneWarmPolicy WarmPolicy => (MicrophoneWarmPolicy)Volatile.Read(ref _warmPolicy);

    public long? LastDeviceOpenMilliseconds => _lastDeviceOpenMilliseconds;

    public long? LastStreamStartMilliseconds => _lastStreamStartMilliseconds;

    internal Action? BeforeDataConversionForTesting { get; set; }

    internal Action? BeforeAnyDataConversionForTesting { get; set; }

    public int LastPacketCount => Volatile.Read(ref _packets);

    public int LastSilentPacketCount => Volatile.Read(ref _silentPackets);

    public float LastPeak => _peak;

    public float LastRootMeanSquare => _rms;

    public bool IsEndpointMuted => Volatile.Read(ref _isEndpointMuted);

    public bool LastCaptureWasEndpointMuted => Volatile.Read(ref _lastCaptureWasEndpointMuted);

    public ExactZeroRun? CurrentExactZeroRun
    {
        get
        {
            lock (_bufferGate)
            {
                if (_state != CaptureState.Capturing || !_isCapturing)
                {
                    return null;
                }

                return new ExactZeroRun(_exactZeroRunSamples, _exactZeroSinceTakeStart, Volatile.Read(ref _isEndpointMuted));
            }
        }
    }

    public bool LastCaptureWasWholeZero => Volatile.Read(ref _lastCaptureWasWholeZero);

    public async Task SetWarmPolicyAsync(
        MicrophoneWarmPolicy policy,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        DetachedWarmCapture? detached = null;
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Volatile.Write(ref _warmPolicy, (int)policy);
            if (_state != CaptureState.WarmIdle || IsHeldHeadset(_warmDeviceId))
            {
                return;
            }

            CancelWarmTeardownTimer();
            switch (policy)
            {
                case MicrophoneWarmPolicy.Off:
                    detached = DetachWarmForTeardownLocked();
                    break;
                case MicrophoneWarmPolicy.Always:
                    break;
                case MicrophoneWarmPolicy.Seconds10:
                case MicrophoneWarmPolicy.Seconds30:
                case MicrophoneWarmPolicy.Seconds60:
                    var timeout = WarmTimeoutFor(policy);
                    var elapsed = _timeProvider.GetElapsedTime(_warmIdleSinceTimestamp);
                    if (elapsed >= timeout)
                    {
                        detached = DetachWarmForTeardownLocked();
                    }
                    else
                    {
                        ScheduleWarmTeardownTimerLocked(timeout - elapsed);
                    }

                    break;
            }
        }
        finally
        {
            _transitionGate.Release();
        }

        if (detached is not null)
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }
    }

    public async Task RefreshWarmAsync(
        AudioDeviceId? deviceId,
        bool isBluetooth = false,
        CancellationToken cancellationToken = default)
    {
        DetachedWarmCapture? detached;
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _state != CaptureState.WarmIdle)
            {
                return;
            }

            if (_warmDeviceId == deviceId && !_backendStopped && !_unexpectedStop)
            {
                return;
            }

            detached = DetachWarmForTeardownLocked();
        }
        finally
        {
            _transitionGate.Release();
        }

        if (detached is not null)
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }

        var warmPolicy = WarmPolicy;
        if (_disposed || warmPolicy == MicrophoneWarmPolicy.Off)
        {
            return;
        }

        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            warmPolicy = WarmPolicy;
            if (_disposed || _state != CaptureState.Cold || warmPolicy == MicrophoneWarmPolicy.Off)
            {
                return;
            }

            IAudioRecorderSession? recorder = null;
            try
            {
                recorder = await _recorderFactory.CreateAsync(deviceId, cancellationToken).ConfigureAwait(false);
                lock (_bufferGate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    ClearPreRollRingLocked();
                    _capturedBytes.SetLength(0);
                    _capturedBytes.Capacity = 0;
                    _recordingStopped = new TaskCompletionSource<Exception?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _recorder = recorder;
                    _warmDeviceId = deviceId;
                    _clientRequestedStop = false;
                    _backendStopped = false;
                    _unexpectedStop = false;
                    _lastWarmPacketTimestamp = null;
                    _state = CaptureState.WarmIdle;
                    _warmGeneration++;
                    _warmIdleSinceTimestamp = _timeProvider.GetTimestamp();
                }

                recorder.DataAvailable += OnDataAvailable;
                recorder.Stopped += OnRecordingStopped;
                recorder.Start();
                Volatile.Write(ref _isEndpointMuted, SafeIsEndpointMuted(recorder));
                ScheduleWarmEndLocked(warmPolicy);
                recorder = null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or COMException or OperationCanceledException)
            {
                if (recorder is not null)
                {
                    try
                    {
                        await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                ClearSession();
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    public async Task TearDownWarmAsync(CancellationToken cancellationToken = default)
    {
        DetachedWarmCapture? detached;
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _state != CaptureState.WarmIdle)
            {
                return;
            }

            detached = DetachWarmForTeardownLocked();
        }
        finally
        {
            _transitionGate.Release();
        }

        if (detached is not null)
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }
    }

    public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumDuration, TimeSpan.Zero);
        // SATURATES RATHER THAN OVERFLOWS, AND A CALLER ASKING FOR EVERYTHING IS THE REASON. The
        // streaming head start wants the whole recording rather than a window - a commit is a range
        // measured from the start, so a rolling window would make those indices mean something
        // different on every poll - and it says so with `TimeSpan.MaxValue`. That is about 9.2e11
        // seconds; times the sample rate it is about 1.5e16, and the `checked` cast threw
        // `OverflowException` on the FIRST poll of every recording ever made. Measured 2026-09-03:
        // the head start was abandoned 511 ms in, every single time, since the day it shipped.
        //
        // NOT ONLY THE SENTINEL. A year-long duration overflowed too, so this was never about one
        // magic value being mishandled.
        //
        // A CEILING THAT CANNOT BE REACHED IS NOT A LIMIT. This value only ever TRIMS the buffer, so
        // clamping it changes nothing for any duration a caller could mean, and it removes the one
        // way "give me everything" could become a crash. Ref: #96.
        var requestedSamples = Math.Ceiling(
            maximumDuration.TotalSeconds * AudioSampleConverter.TargetSampleRate);
        var maximumSamples = requestedSamples >= int.MaxValue
            ? int.MaxValue
            : Math.Max(1, (int)requestedSamples);
        var maximumBytes = (long)maximumSamples * sizeof(float);
        byte[] bytes;
        DictationSessionId sessionId;
        lock (_bufferGate)
        {
            if (!_isCapturing || _request is null)
            {
                return null;
            }

            sessionId = _request.SessionId;
            var byteCount = (int)Math.Min(_capturedBytes.Length, maximumBytes);
            if (!_capturedBytes.TryGetBuffer(out var buffer) || buffer.Array is null)
            {
                return null;
            }

            bytes = buffer.Array.AsSpan(
                buffer.Offset + checked((int)_capturedBytes.Length) - byteCount,
                byteCount).ToArray();
        }

        var samples = DecodeCapturedFloats(bytes, _recorder?.Format ?? CaptureFormat);
        return new AudioSnapshot(
            sessionId,
            samples,
            AudioSampleConverter.TargetSampleRate,
            Channels: 1);
    }

    public IncrementalAudioSnapshot? GetSnapshotFrom(int startSample)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startSample);
        byte[]? tailBytes = null;
        DictationSessionId sessionId;
        int clampedStartSample;
        int totalSamples;
        lock (_bufferGate)
        {
            if (!_isCapturing || _request is null)
            {
                return null;
            }

            sessionId = _request.SessionId;
            var totalBytes = checked((int)_capturedBytes.Length);
            totalSamples = totalBytes / sizeof(float);
            clampedStartSample = Math.Min(startSample, totalSamples);
            var byteOffset = clampedStartSample * sizeof(float);
            var tailByteCount = totalBytes - byteOffset;
            if (tailByteCount > 0 && _capturedBytes.TryGetBuffer(out var buffer) && buffer.Array is null == false)
            {
                tailBytes = buffer.Array.AsSpan(buffer.Offset + byteOffset, tailByteCount).ToArray();
            }
        }

        var tailSamples = tailBytes is null
            ? ReadOnlyMemory<float>.Empty
            : DecodeCapturedFloats(tailBytes, _recorder?.Format ?? CaptureFormat);
        return new IncrementalAudioSnapshot(
            sessionId,
            AudioSampleConverter.TargetSampleRate,
            clampedStartSample,
            totalSamples,
            tailSamples);
    }

    public async Task<AudioOperationResult> StartAsync(
        AudioCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state == CaptureState.Capturing)
            {
                return Failure(AppErrorCode.CaptureAlreadyActive, canRetry: false);
            }

            CancelFirstPacketWatchdogTimer();
            bool isBluetooth;
            try
            {
                isBluetooth = request.IsBluetooth || await _recorderFactory
                    .AskAsync(request.DeviceId, () => _isBluetoothDevice(request.DeviceId))
                    .ConfigureAwait(false);
            }
            catch (AudioDriverTimeoutException)
            {
                return Failure(AppErrorCode.AudioDeviceNotResponding, canRetry: true);
            }

            // Only now: a question that was never answered must not leave a kept-open microphone with no
            // timer to close it.
            CancelWarmTeardownTimer();
            if (_state == CaptureState.WarmIdle)
            {
                var reusedWarm = false;
                IAudioRecorderSession? warmRecorder = null;
                long attemptGeneration = 0;
                lock (_bufferGate)
                {
                    if (_state == CaptureState.WarmIdle &&
                        _recorder is not null &&
                        !_backendStopped &&
                        !_unexpectedStop &&
                        _warmDeviceId == request.DeviceId)
                    {
                        _capturedBytes.SetLength(0);
                        _capturedBytes.Capacity = 0;
                        _pendingWarmPreRollSpoolPacket = DrainPreRollToCapturedBytesLocked(
                            captureSpoolCopy: Volatile.Read(ref _recoverySpoolSink) is not null);
                        _packets = 0;
                        _silentPackets = 0;
                        _peak = 0f;
                        _rms = 0f;
                        _exactZeroRunSamples = 0;
                        _exactZeroSinceTakeStart = true;
                        _sawNonZeroPostPreRoll = false;
                        _stallErrorCode = null;
                        Volatile.Write(ref _lastCaptureWasWholeZero, false);
                        Volatile.Write(ref _lastCaptureWasEndpointMuted, false);
                        _request = request;
                        _clientRequestedStop = false;
                        _unexpectedStop = false;
                        _suppressUnexpectedStopEvent = false;
                        Volatile.Write(ref _backstopTriggered, 0);
                        Volatile.Write(ref _backstopSignalled, 0);
                        _warmGeneration++;
                        attemptGeneration = ++_captureAttemptGeneration;
                        _state = CaptureState.Capturing;
                        _isCapturing = true;
                        warmRecorder = _recorder;
                        reusedWarm = true;
                        if (IsHeldHeadset(_warmDeviceId))
                        {
                            NotifyHeldHeadsetChanged();
                        }
                    }
                }

                if (reusedWarm)
                {
                    Volatile.Write(ref _isEndpointMuted, SafeIsEndpointMuted(warmRecorder));
                    // Always watch for a live packet on the new take even if warm idle recently saw audio,
                    // because _packets was reset for this recording and a dead stream at handoff must fail fast.
                    ArmFirstPacketWatchdog(
                        attemptGeneration,
                        isBluetooth ? BluetoothFirstPacketTimeout : WiredFirstPacketTimeout,
                        request,
                        isBluetooth,
                        allowBluetoothRetry: false);

                    _lastDeviceOpenMilliseconds = 0;
                    _lastStreamStartMilliseconds = 0;
                    PublishSpoolPacket(null);

                    return new AudioOperationResult(Succeeded: true);
                }

                var staleWarm = DetachWarmForTeardownLocked();
                TrackDetachedWarmTeardown(staleWarm);
            }
            else if (_recorder is not null)
            {
                return Failure(AppErrorCode.CaptureAlreadyActive, canRetry: false);
            }

            Volatile.Write(ref _lastCaptureWasWholeZero, false);
            Volatile.Write(ref _lastCaptureWasEndpointMuted, false);

            var maxAttempts = isBluetooth ? 2 : 1;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                var openTimer = System.Diagnostics.Stopwatch.StartNew();
                IAudioRecorderSession recorder;
                try
                {
                    recorder = await _recorderFactory
                        .CreateAsync(request.DeviceId, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    return Failure(AppErrorCode.AudioFormatUnsupported, canRetry: true);
                }
                catch (UnauthorizedAccessException)
                {
                    return Failure(AppErrorCode.AccessDenied, canRetry: true);
                }
                catch (AudioDriverTimeoutException)
                {
                    return Failure(AppErrorCode.AudioDeviceNotResponding, canRetry: true);
                }
                catch (Exception exception) when (exception is InvalidOperationException or COMException)
                {
                    if (attempt + 1 < maxAttempts)
                    {
                        await Task.Delay(BluetoothColdStartSettlingDelay, _timeProvider, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    return OpenFailure(exception, request.DeviceId);
                }
                finally
                {
                    openTimer.Stop();
                    _lastDeviceOpenMilliseconds = openTimer.ElapsedMilliseconds;
                }

                long attemptGeneration;
                lock (_bufferGate)
                {
                    _capturedBytes.SetLength(0);
                    _capturedBytes.Capacity = 0;
                    ClearPreRollRingLocked();
                    _drainedPreRollSampleCount = 0;
                    _packets = 0;
                    _silentPackets = 0;
                    _peak = 0f;
                    _rms = 0f;
                    _exactZeroRunSamples = 0;
                    _exactZeroSinceTakeStart = true;
                    _sawNonZeroPostPreRoll = false;
                    _stallErrorCode = null;
                    _lastWarmPacketTimestamp = null;
                    _request = request;
                    _warmDeviceId = request.DeviceId;
                    _recordingStopped = new TaskCompletionSource<Exception?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _recorder = recorder;
                    _clientRequestedStop = false;
                    _backendStopped = false;
                    _unexpectedStop = false;
                    _suppressUnexpectedStopEvent = isBluetooth && attempt + 1 < maxAttempts;
                    Volatile.Write(ref _backstopTriggered, 0);
                    Volatile.Write(ref _backstopSignalled, 0);
                    attemptGeneration = ++_captureAttemptGeneration;
                    _state = CaptureState.Capturing;
                    _isCapturing = true;
                }

                recorder.DataAvailable += OnDataAvailable;
                recorder.Stopped += OnRecordingStopped;

                try
                {
                    var startTimer = System.Diagnostics.Stopwatch.StartNew();
                    recorder.Start();
                    startTimer.Stop();
                    _lastStreamStartMilliseconds = startTimer.ElapsedMilliseconds;

                    // If Bluetooth SCO initialization immediately stopped before delivering any packet,
                    // allow one bounded teardown + reopen settling retry before failing.
                    if (isBluetooth && attempt + 1 < maxAttempts && _backendStopped && Volatile.Read(ref _packets) == 0)
                    {
                        await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
                        ClearSession();
                        await Task.Delay(BluetoothColdStartSettlingDelay, _timeProvider, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    DictationSessionId? deferredStopSession = null;
                    lock (_bufferGate)
                    {
                        if (_suppressUnexpectedStopEvent)
                        {
                            _suppressUnexpectedStopEvent = false;
                            if (_unexpectedStop && _state == CaptureState.Capturing && _request is { } stoppedReq)
                            {
                                _isCapturing = false;
                                deferredStopSession = stoppedReq.SessionId;
                            }
                        }
                    }

                    if (deferredStopSession is { } missedSession)
                    {
                        UnexpectedStop?.Invoke(
                            this,
                            new AudioCaptureStopped(
                                missedSession,
                                new AppError(
                                    AppErrorCode.AudioDeviceLost,
                                    AppErrorStage.AudioCapture,
                                    CanRetry: true)));
                    }

                    Volatile.Write(ref _isEndpointMuted, SafeIsEndpointMuted(recorder));
                    if (Volatile.Read(ref _packets) == 0 && !_backendStopped && !_unexpectedStop)
                    {
                        var canRetryInWatchdog = isBluetooth && attempt == 0;
                        var initialTimeout = canRetryInWatchdog
                            ? BluetoothSettlingProbeDelay
                            : (isBluetooth
                                ? BluetoothFirstPacketTimeout - BluetoothSettlingProbeDelay
                                : WiredFirstPacketTimeout);
                        ArmFirstPacketWatchdog(
                            attemptGeneration,
                            initialTimeout,
                            request,
                            isBluetooth,
                            allowBluetoothRetry: canRetryInWatchdog);
                    }

                    return new AudioOperationResult(Succeeded: true);
                }
                catch (AudioDriverTimeoutException)
                {
                    await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
                    ClearSession();
                    return Failure(AppErrorCode.AudioDeviceNotResponding, canRetry: true);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or ArgumentException or COMException)
                {
                    await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
                    ClearSession();
                    if (attempt + 1 < maxAttempts && exception is InvalidOperationException or COMException)
                    {
                        await Task.Delay(BluetoothColdStartSettlingDelay, _timeProvider, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    return OpenFailure(exception, request.DeviceId);
                }
            }

            return Failure(AppErrorCode.AudioDeviceUnavailable, canRetry: true);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>Why a microphone would not open or start, as far as Windows says.</summary>
    /// <remarks>
    /// THE PRIVACY SWITCH AND AN EMPTY MACHINE ARE NOT A DEAD MICROPHONE (#649). A switch that reads
    /// Blocked answers for itself; "access denied" counts as the switch only when the switches could
    /// not be read as allowing, so a refusal from anything else does not send the person to the wrong
    /// page. "Not found" means no microphone only when none was asked for by name: a saved one that
    /// is gone is retried on the Windows default.
    /// </remarks>
    private AudioOperationResult OpenFailure(Exception exception, AudioDeviceId? deviceId)
    {
        const int accessDenied = unchecked((int)0x80070005);
        const int elementNotFound = unchecked((int)0x80070490);
        var consent = _readConsent();
        var code = consent == MicrophoneConsent.Blocked ||
            (exception.HResult == accessDenied && consent != MicrophoneConsent.Allowed)
                ? AppErrorCode.AccessDenied
                : deviceId is null && exception.HResult == elementNotFound
                    ? AppErrorCode.AudioDeviceNotFound
                    : AppErrorCode.AudioDeviceUnavailable;
        return Failure(code, canRetry: true);
    }

    public async Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
    {
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != CaptureState.Capturing || _request is null)
            {
                return EmptyFailure(AppErrorCode.InvalidTransition);
            }

            if (_recorder is null)
            {
                if (_unexpectedStop)
                {
                    var abortedRequest = _request;
                    var abortedError = _stallErrorCode ?? AppErrorCode.AudioDeviceLost;
                    ClearSession();
                    return Interrupted(abortedRequest.SessionId, [], 0, abortedError);
                }

                return EmptyFailure(AppErrorCode.InvalidTransition);
            }

            if (_recordingStopped is null)
            {
                return EmptyFailure(AppErrorCode.InvalidTransition);
            }

            CancelFirstPacketWatchdogTimer();
            var recorder = _recorder;
            var request = _request;
            var stopped = _recordingStopped;
            var warmPolicy = WarmPolicy;

            float[]? warmSamples = null;
            var warmDrainedPreRoll = 0;
            var transitionedToWarm = false;
            TaskCompletionSource? drainTcs = null;
            var attemptWarmTransition = false;
            lock (_bufferGate)
            {
                if ((warmPolicy != MicrophoneWarmPolicy.Off || IsHeldHeadset(_warmDeviceId)) &&
                    !_backendStopped && !_unexpectedStop)
                {
                    attemptWarmTransition = true;
                    _isCapturing = false;
                    _state = CaptureState.DrainingToWarm;
                    ClearPreRollRingLocked();
                    if (_inFlightCaptureCallbacks > 0)
                    {
                        drainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _warmDrainTcs = drainTcs;
                    }
                }
            }

            if (attemptWarmTransition)
            {
                var drainTimedOut = false;
                if (drainTcs is not null)
                {
                    try
                    {
                        await drainTcs.Task
                            .WaitAsync(_stopTimeout, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        drainTimedOut = true;
                    }
                }

                lock (_bufferGate)
                {
                    _warmDrainTcs = null;
                    if (!drainTimedOut && !_backendStopped && !_unexpectedStop && _state == CaptureState.DrainingToWarm)
                    {
                        warmSamples = SnapshotSamplesLocked();
                        warmDrainedPreRoll = _drainedPreRollSampleCount;
                        var isWholeZero = !_sawNonZeroPostPreRoll && (_packets > 0 || warmSamples.Length > warmDrainedPreRoll);
                        Volatile.Write(ref _lastCaptureWasWholeZero, isWholeZero);
                        Volatile.Write(
                            ref _lastCaptureWasEndpointMuted,
                            isWholeZero && Volatile.Read(ref _isEndpointMuted));
                        _drainedPreRollSampleCount = 0;
                        _pendingWarmPreRollSpoolPacket = null;
                        _exactZeroRunSamples = 0;
                        _exactZeroSinceTakeStart = true;
                        _sawNonZeroPostPreRoll = false;
                        _request = null;
                        _clientRequestedStop = false;
                        _backendStopped = false;
                        _unexpectedStop = false;
                        Volatile.Write(ref _backstopTriggered, 0);
                        Volatile.Write(ref _backstopSignalled, 0);
                        _state = CaptureState.WarmIdle;
                        _warmGeneration++;
                        _warmIdleSinceTimestamp = _timeProvider.GetTimestamp();
                        transitionedToWarm = true;
                    }
                }
            }

            if (transitionedToWarm)
            {
                ScheduleWarmEndLocked(warmPolicy);
                return new CapturedAudio(
                    request.SessionId,
                    warmSamples!,
                    AudioSampleConverter.TargetSampleRate,
                    Channels: 1,
                    DrainedPreRollSampleCount: warmDrainedPreRoll);
            }

            Exception? stopException = null;
            int heldAtRelease;
            lock (_bufferGate)
            {
                heldAtRelease = (int)_capturedBytes.Length;
                _spoolAfterRelease = [];
            }

            if (!_backendStopped)
            {
                _clientRequestedStop = true;
                _isCapturing = false;
                try
                {
                    recorder.Stop();
                }
                catch (Exception exception) when (exception is InvalidOperationException or COMException)
                {
                    stopException = exception;
                }
            }

            if (stopException is null)
            {
                try
                {
                    stopException = await stopped.Task
                        .WaitAsync(_stopTimeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException timeoutException)
                {
                    stopException = timeoutException;
                }
            }

            var stopTimedOut = stopException is TimeoutException or AudioDriverTimeoutException;
            if (!stopTimedOut)
            {
                SaveWhatArrivedWhileStopping();
            }

            var interrupted = _unexpectedStop || stopException is not null;
            var errorCode = stopException is AudioDriverTimeoutException
                ? AppErrorCode.AudioDeviceNotResponding
                : _stallErrorCode ?? AppErrorCode.AudioDeviceLost;
            float[] samples;
            int coldDrainedPreRoll;
            lock (_bufferGate)
            {
                // A STOP THAT TIMED OUT LEFT THE MICROPHONE RUNNING: what arrived after the release is not
                // part of the dictation (#724).
                if (stopTimedOut)
                {
                    _capturedBytes.SetLength(Math.Min(heldAtRelease, _capturedBytes.Length));
                }

                samples = SnapshotSamplesLocked();
                coldDrainedPreRoll = _drainedPreRollSampleCount;
                var isWholeZero = !_sawNonZeroPostPreRoll && (_packets > 0 || samples.Length > coldDrainedPreRoll);
                Volatile.Write(ref _lastCaptureWasWholeZero, isWholeZero);
                Volatile.Write(
                    ref _lastCaptureWasEndpointMuted,
                    isWholeZero && Volatile.Read(ref _isEndpointMuted));
            }

            try
            {
                await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or COMException)
            {
                stopException ??= exception;
                interrupted = true;
            }

            ClearSession();
            return interrupted
                ? Interrupted(request.SessionId, samples, coldDrainedPreRoll, errorCode)
                : new CapturedAudio(
                    request.SessionId,
                    samples,
                    AudioSampleConverter.TargetSampleRate,
                    Channels: 1,
                    DrainedPreRollSampleCount: coldDrainedPreRoll);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    public async Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
    {
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CancelCoreLockedAsync(emitSilentLevel: true).ConfigureAwait(false);
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _transitionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await CancelCoreLockedAsync(emitSilentLevel: true).ConfigureAwait(false);
            _disposed = true;
        }
        finally
        {
            _transitionGate.Release();
        }

        await DrainPendingWarmTeardownsAsync().ConfigureAwait(false);
        _capturedBytes.Dispose();
        _transitionGate.Dispose();
    }

    private async Task<AudioOperationResult> CancelCoreLockedAsync(bool emitSilentLevel)
    {
        CancelWarmTeardownTimer();
        CancelFirstPacketWatchdogTimer();
        Exception? cleanupException = null;
        if (_recorder is not null)
        {
            var recorder = _recorder;
            var stopped = _recordingStopped;
            if (stopped is not null && !_backendStopped)
            {
                _clientRequestedStop = true;
                _isCapturing = false;
                try
                {
                    recorder.Stop();
                    await stopped.Task
                        .WaitAsync(_stopTimeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or COMException or TimeoutException)
                {
                    cleanupException = exception;
                }
            }

            try
            {
                await ReleaseRecorderAsync(recorder).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or COMException)
            {
                cleanupException ??= exception;
            }
        }

        lock (_bufferGate)
        {
            _capturedBytes.SetLength(0);
            _capturedBytes.Capacity = 0;
            ClearPreRollRingLocked();
            _drainedPreRollSampleCount = 0;
            Volatile.Write(ref _lastCaptureWasWholeZero, false);
        }

        ClearSession();
        if (emitSilentLevel)
        {
            LevelChanged?.Invoke(this, AudioLevel.Silent);
        }

        return cleanupException is null
            ? new AudioOperationResult(Succeeded: true)
            : Failure(
                cleanupException is AudioDriverTimeoutException
                    ? AppErrorCode.AudioDeviceNotResponding
                    : AppErrorCode.AudioDeviceLost,
                canRetry: true);
    }

    private sealed record DetachedWarmCapture(
        IAudioRecorderSession Recorder,
        TaskCompletionSource<Exception?>? Stopped,
        bool AlreadyStopped,
        EventHandler<AudioRecorderStopped> DetachedStopHandler);

    private DetachedWarmCapture? DetachWarmForTeardownLocked()
    {
        CancelWarmTeardownTimer();
        CancelFirstPacketWatchdogTimer();
        var recorder = _recorder;
        var stopped = _recordingStopped;
        var alreadyStopped = _backendStopped;
        DetachedWarmCapture? detached = null;
        if (recorder is not null)
        {
            EventHandler<AudioRecorderStopped> detachedStopHandler = (_, args) => stopped?.TrySetResult(args.Exception);
            recorder.DataAvailable -= OnDataAvailable;
            recorder.Stopped -= OnRecordingStopped;
            if (stopped is not null && !alreadyStopped)
            {
                recorder.Stopped += detachedStopHandler;
            }

            detached = new DetachedWarmCapture(recorder, stopped, alreadyStopped, detachedStopHandler);
        }

        ClearSession();
        return detached;
    }

    private async Task CompleteDetachedWarmTeardownAsync(DetachedWarmCapture detached)
    {
        if (detached.Stopped is not null && !detached.AlreadyStopped)
        {
            try
            {
                detached.Recorder.Stop();
                await detached.Stopped.Task
                    .WaitAsync(_stopTimeout, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or COMException or TimeoutException)
            {
            }
        }

        detached.Recorder.Stopped -= detached.DetachedStopHandler;
        try
        {
            await detached.Recorder.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
        }
    }

    private void TrackDetachedWarmTeardown(DetachedWarmCapture? detached) =>
        _ = RegisterDetachedWarmTeardown(detached)?.Invoke();

    /// <summary>Shutdown waits for a registered teardown from this moment; the caller says when it runs.</summary>
    private Func<Task>? RegisterDetachedWarmTeardown(DetachedWarmCapture? detached)
    {
        if (detached is null)
        {
            return null;
        }

        var id = Interlocked.Increment(ref _nextWarmTeardownId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Register before invoking the teardown task so synchronous or immediate completion cannot
        // run TryRemove ahead of dictionary insertion.
        _pendingWarmTeardowns[id] = completion.Task;
        return () => RunTrackedWarmTeardownAsync(id, detached, completion);
    }

    private async Task RunTrackedWarmTeardownAsync(
        int id,
        DetachedWarmCapture detached,
        TaskCompletionSource completion)
    {
        try
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }
        finally
        {
            _pendingWarmTeardowns.TryRemove(id, out _);
            completion.TrySetResult();
        }
    }

    private async Task DrainPendingWarmTeardownsAsync()
    {
        while (!_pendingWarmTeardowns.IsEmpty)
        {
            var pending = _pendingWarmTeardowns.Values.ToArray();
            if (pending.Length == 0)
            {
                break;
            }

            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    public AudioDeviceId? HeldHeadset
    {
        get
        {
            lock (_bufferGate)
            {
                return _state == CaptureState.WarmIdle && IsHeldHeadset(_warmDeviceId) ? _warmDeviceId : null;
            }
        }
    }

    public event EventHandler? HeldHeadsetChanged;

    public async Task SetHeldHeadsetsAsync(
        IReadOnlyCollection<AudioDeviceId> headsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(headsets);
        DetachedWarmCapture? detached = null;
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var wasHeld = IsHeldHeadset(_warmDeviceId);
            _heldHeadsets = [.. headsets];
            if (_state != CaptureState.WarmIdle)
            {
                return;
            }

            if (IsHeldHeadset(_warmDeviceId))
            {
                if (!wasHeld)
                {
                    var left = HeadsetHold.Duration - _timeProvider.GetElapsedTime(_warmIdleSinceTimestamp);
                    if (left <= TimeSpan.Zero)
                    {
                        detached = DetachWarmForTeardownLocked();
                    }
                    else
                    {
                        ScheduleWarmTeardownTimerLocked(left);
                        ScheduleHeadsetCheckLocked();
                    }
                }
            }
            else if (wasHeld)
            {
                // Switched off: the headset is given back at once, not when readiness would have let it go.
                detached = DetachWarmForTeardownLocked();
            }
        }
        finally
        {
            _transitionGate.Release();
            NotifyHeldHeadsetChanged();
        }

        if (detached is not null)
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }
    }

    private bool IsHeldHeadset(AudioDeviceId? deviceId) =>
        deviceId is { } id && _heldHeadsets.Contains(id);

    private void NotifyHeldHeadsetChanged()
    {
        if (HeldHeadsetChanged is { } handler)
        {
            // Off this thread: callers may hold a capture lock.
            ThreadPool.QueueUserWorkItem(_ => handler(this, EventArgs.Empty));
        }
    }

    /// <summary>Decides when the waiting microphone closes: a held headset has its own time.</summary>
    private void ScheduleWarmEndLocked(MicrophoneWarmPolicy policy)
    {
        if (IsHeldHeadset(_warmDeviceId))
        {
            ScheduleWarmTeardownTimerLocked(HeadsetHold.Duration);
            ScheduleHeadsetCheckLocked();
            NotifyHeldHeadsetChanged();
            return;
        }

        ScheduleWarmTeardownForPolicyLocked(policy);
    }

    private void ScheduleHeadsetCheckLocked()
    {
        var generation = _warmGeneration;
        var timer = _timeProvider.CreateTimer(
            static state =>
            {
                var (self, gen) = ((WasapiAudioCapture, long))state!;
                _ = self.CheckHeldHeadsetAsync(gen);
            },
            (this, generation),
            HeadsetHold.PlaybackCheckInterval,
            Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _headsetCheckTimer, timer)?.Dispose();
    }

    /// <summary>
    /// Lets a held headset go when something else plays through it, so it returns to normal sound. One check
    /// at a time: the next is scheduled only when this one answered. It asks outside the transition lock, so
    /// a slow answer never delays a press.
    /// </summary>
    private async Task CheckHeldHeadsetAsync(long generation)
    {
        AudioDeviceId device;
        lock (_bufferGate)
        {
            if (_disposed || _state != CaptureState.WarmIdle || _warmGeneration != generation ||
                _warmDeviceId is not { } held || !IsHeldHeadset(held))
            {
                return;
            }

            device = held;
        }

        // A question that never came back is not asked again: nobody can say it is quiet.
        var quiet = false;
        if (Interlocked.CompareExchange(ref _headsetQuestionOut, 1, 0) == 0)
        {
            // A driver that does not answer must not keep the headset: the deadline lets it go without the answer.
            var asked = _timeProvider.GetTimestamp();
            using var deadline = _timeProvider.CreateTimer(
                _ => _ = EndHeadsetCheckAsync(generation, quiet: false),
                state: null,
                HeadsetHold.PlaybackCheckDeadline,
                Timeout.InfiniteTimeSpan);
            try
            {
                // An answer past the deadline does not count, even if the timer has not run yet.
                quiet = _isHeadsetQuiet(device) &&
                    _timeProvider.GetElapsedTime(asked) < HeadsetHold.PlaybackCheckDeadline;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
            finally
            {
                Volatile.Write(ref _headsetQuestionOut, 0);
            }
        }

        await EndHeadsetCheckAsync(generation, quiet).ConfigureAwait(false);
    }

    /// <summary>Acts on one answer, if the hold it was asked about is still on.</summary>
    private async Task EndHeadsetCheckAsync(long generation, bool quiet)
    {
        Func<Task>? teardown;
        try
        {
            await _transitionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || _state != CaptureState.WarmIdle || _warmGeneration != generation)
            {
                return;
            }

            if (quiet)
            {
                ScheduleHeadsetCheckLocked();
                return;
            }

            teardown = RegisterDetachedWarmTeardown(DetachWarmForTeardownLocked());
        }
        finally
        {
            try
            {
                _transitionGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Outside the gate: stopping a slow driver must not make the next press wait.
        if (teardown is not null)
        {
            await teardown().ConfigureAwait(false);
        }
    }

    private void ScheduleWarmTeardownForPolicyLocked(MicrophoneWarmPolicy policy)
    {
        CancelWarmTeardownTimer();
        if (policy is MicrophoneWarmPolicy.Off or MicrophoneWarmPolicy.Always)
        {
            return;
        }

        ScheduleWarmTeardownTimerLocked(WarmTimeoutFor(policy));
    }

    private void ScheduleWarmTeardownTimerLocked(TimeSpan delay)
    {
        CancelWarmTeardownTimer();
        var generation = _warmGeneration;
        _warmTeardownTimer = _timeProvider.CreateTimer(
            static state =>
            {
                var (self, gen) = ((WasapiAudioCapture, long))state!;
                _ = self.TearDownWarmIfGenerationMatchesAsync(gen);
            },
            (this, generation),
            delay,
            Timeout.InfiniteTimeSpan);
    }

    private void CancelWarmTeardownTimer()
    {
        var timer = Interlocked.Exchange(ref _warmTeardownTimer, null);
        timer?.Dispose();
        Interlocked.Exchange(ref _headsetCheckTimer, null)?.Dispose();
    }

    private async Task TearDownWarmIfGenerationMatchesAsync(long generation)
    {
        DetachedWarmCapture? detached = null;
        try
        {
            await _transitionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || _state != CaptureState.WarmIdle || _warmGeneration != generation)
            {
                return;
            }

            detached = DetachWarmForTeardownLocked();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }
        finally
        {
            try
            {
                _transitionGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (detached is not null)
        {
            await CompleteDetachedWarmTeardownAsync(detached).ConfigureAwait(false);
        }
    }

    private static TimeSpan WarmTimeoutFor(MicrophoneWarmPolicy policy) => policy switch
    {
        MicrophoneWarmPolicy.Seconds10 => TimeSpan.FromSeconds(10),
        MicrophoneWarmPolicy.Seconds30 => TimeSpan.FromSeconds(30),
        MicrophoneWarmPolicy.Seconds60 => TimeSpan.FromSeconds(60),
        _ => TimeSpan.FromSeconds(30),
    };

    private void OnDataAvailable(object? sender, AudioRecorderData args)
    {
        // AN EMPTY BUFFER IS NOT A MEASUREMENT OF SILENCE, AND TREATING IT AS ONE BLINDED EVERY
        // METER IN THE APP. This recorder delivers a zero-length packet on roughly half its
        // callbacks, and each one arrived within a millisecond of a real one - so the sequence was
        // always a true level published and then a zero published over the top of it. Anything
        // reading the latest level, which is what both meters do, therefore read a zero on
        // virtually every look, and the recording pill sat at its floor through dictations that
        // transcribed perfectly.
        //
        // MEASURED, NOT INFERRED. Ten consecutive packets of a real dictation: 516, 0, 640, 0, 640,
        // 0, 640, 0, 640, 0 bytes, with the empty ones landing in the same millisecond as the full
        // one before them, and every one of them flagged NOT silent. The full packets carried a
        // coherent rising attack from 0.000012 to 0.000509, so nothing about the audio or the
        // conversion was ever wrong.
        //
        // BEFORE THE COUNTERS, DELIBERATELY. An empty packet is not a packet that arrived quietly,
        // it is a callback with nothing in it. These callbacks are flagged NOT silent, so counting
        // them would halve the silent RATIO rather than raise it - a capture that was genuinely
        // half silent would read as a quarter silent, and the microphone test's whole job is to
        // tell three kinds of nothing apart. LastPacketCount means packets of audio that arrived,
        // not times the recorder woke up.
        if (args.Bytes.Length == 0)
        {
            return;
        }

        bool enteredDuringCapture;
        lock (_bufferGate)
        {
            if (!ReferenceEquals(sender, _recorder))
            {
                return;
            }

            if (_state == CaptureState.Capturing)
            {
                _inFlightCaptureCallbacks++;
                enteredDuringCapture = true;
            }
            else if (_state is CaptureState.WarmIdle or CaptureState.DrainingToWarm)
            {
                enteredDuringCapture = false;
            }
            else
            {
                return;
            }
        }

        try
        {
            BeforeAnyDataConversionForTesting?.Invoke();
            if (enteredDuringCapture)
            {
                BeforeDataConversionForTesting?.Invoke();
            }

            var format = (sender as IAudioRecorderSession)?.Format ?? CaptureFormat;
            var hitBackstop = false;
            var wroteAudio = false;
            float[]? spoolPacket = null;
            var probeMute = false;
            IAudioRecorderSession? activeRecorderForMute = null;
            DictationSessionId backstopSession = default;
            var levelPeak = 0f;
            var levelRms = 0f;

            if (IsNativeMono16KhzFloat(format))
            {
                if (args.Bytes.Length % sizeof(float) != 0)
                {
                    throw new ArgumentException("Audio data must contain complete frames.", nameof(args));
                }

                var sampleCountTotal = args.Bytes.Length / sizeof(float);
                if (args.IsSilent)
                {
                    lock (_bufferGate)
                    {
                        if (!ReferenceEquals(sender, _recorder))
                        {
                            return;
                        }

                        if (!enteredDuringCapture)
                        {
                            if (_state is CaptureState.WarmIdle or CaptureState.DrainingToWarm)
                            {
                                if (!_backendStopped && !_unexpectedStop)
                                {
                                    _lastWarmPacketTimestamp = _timeProvider.GetTimestamp();
                                    AppendSilentPreRollLocked(sampleCountTotal);
                                }

                                return;
                            }

                            if (_state != CaptureState.Capturing ||
                                _request is null ||
                                Volatile.Read(ref _backstopTriggered) != 0)
                            {
                                return;
                            }
                        }
                        else if (_state is not (CaptureState.Capturing or CaptureState.DrainingToWarm) ||
                            _request is null ||
                            Volatile.Read(ref _backstopTriggered) != 0)
                        {
                            return;
                        }

                        var firstLivePacket = Interlocked.Increment(ref _packets) == 1;
                        if (firstLivePacket)
                        {
                            CancelFirstPacketWatchdogTimer();
                        }

                        Interlocked.Increment(ref _silentPackets);
                        var remaining = _maxCapturedBytes - _capturedBytes.Length;
                        var writeCount = args.Bytes.Length;
                        if (remaining <= 0)
                        {
                            writeCount = 0;
                            hitBackstop = true;
                        }
                        else if (writeCount >= remaining)
                        {
                            writeCount = (int)(remaining - (remaining % sizeof(float)));
                            hitBackstop = true;
                        }

                        if (writeCount > 0)
                        {
                            WriteSilentBytesLocked(writeCount);
                            wroteAudio = true;
                            var writtenSamples = writeCount / sizeof(float);
                            if (Volatile.Read(ref _recoverySpoolSink) is not null)
                            {
                                spoolPacket = new float[writtenSamples];
                            }

                            var previousZero = _exactZeroRunSamples;
                            _exactZeroRunSamples += writtenSamples;
                            if (_exactZeroRunSamples / MuteProbeIntervalSamples != previousZero / MuteProbeIntervalSamples ||
                                firstLivePacket)
                            {
                                probeMute = true;
                                activeRecorderForMute = _recorder;
                            }
                        }

                        if (hitBackstop)
                        {
                            backstopSession = _request.SessionId;
                            Volatile.Write(ref _backstopTriggered, 1);
                        }
                    }
                }
                else
                {
                    var nativeFloats = MemoryMarshal.Cast<byte, float>(args.Bytes.Span);
                    MeasureNativeMono16KhzFloat(nativeFloats, out levelPeak, out levelRms);

                    lock (_bufferGate)
                    {
                        if (!ReferenceEquals(sender, _recorder))
                        {
                            return;
                        }

                        if (!enteredDuringCapture)
                        {
                            if (_state is CaptureState.WarmIdle or CaptureState.DrainingToWarm)
                            {
                                if (!_backendStopped && !_unexpectedStop)
                                {
                                    _lastWarmPacketTimestamp = _timeProvider.GetTimestamp();
                                    AppendClampedPreRollLocked(nativeFloats);
                                }

                                return;
                            }

                            if (_state != CaptureState.Capturing ||
                                _request is null ||
                                Volatile.Read(ref _backstopTriggered) != 0)
                            {
                                return;
                            }
                        }
                        else if (_state is not (CaptureState.Capturing or CaptureState.DrainingToWarm) ||
                            _request is null ||
                            Volatile.Read(ref _backstopTriggered) != 0)
                        {
                            return;
                        }

                        if (Interlocked.Increment(ref _packets) == 1)
                        {
                            CancelFirstPacketWatchdogTimer();
                        }

                        var remaining = _maxCapturedBytes - _capturedBytes.Length;
                        var writeCount = args.Bytes.Length;
                        if (remaining <= 0)
                        {
                            writeCount = 0;
                            hitBackstop = true;
                        }
                        else if (writeCount >= remaining)
                        {
                            writeCount = (int)(remaining - (remaining % sizeof(float)));
                            hitBackstop = true;
                        }

                        if (writeCount > 0)
                        {
                            var nativeSlice = nativeFloats[..(writeCount / sizeof(float))];
                            WriteClampedNativeFloatsLocked(nativeSlice);
                            wroteAudio = true;
                            if (Volatile.Read(ref _recoverySpoolSink) is not null)
                            {
                                spoolPacket = CopyClampedFloats(nativeSlice);
                            }

                            if (levelPeak > _peak)
                            {
                                _peak = levelPeak;
                            }

                            if (levelRms > _rms)
                            {
                                _rms = levelRms;
                            }

                            var previousZero = _exactZeroRunSamples;
                            foreach (var rawSample in nativeFloats[..(writeCount / sizeof(float))])
                            {
                                var sample = Math.Clamp(rawSample, -1f, 1f);
                                if (sample == 0f)
                                {
                                    _exactZeroRunSamples++;
                                }
                                else
                                {
                                    _exactZeroRunSamples = 0;
                                    _exactZeroSinceTakeStart = false;
                                    _sawNonZeroPostPreRoll = true;
                                }
                            }

                            if (_exactZeroRunSamples > 0 &&
                                _exactZeroRunSamples / MuteProbeIntervalSamples != previousZero / MuteProbeIntervalSamples)
                            {
                                probeMute = true;
                                activeRecorderForMute = _recorder;
                            }
                        }

                        if (hitBackstop)
                        {
                            backstopSession = _request.SessionId;
                            Volatile.Write(ref _backstopTriggered, 1);
                        }
                    }
                }
            }
            else
            {
                var bytes = args.IsSilent ? new byte[args.Bytes.Length] : args.Bytes.ToArray();
                var converted = AudioSampleConverter.ConvertToMono16Khz(bytes, format);
                levelPeak = converted.Peak;
                levelRms = converted.RootMeanSquare;
                lock (_bufferGate)
                {
                    if (!ReferenceEquals(sender, _recorder))
                    {
                        return;
                    }

                    if (!enteredDuringCapture)
                    {
                        if (_state is CaptureState.WarmIdle or CaptureState.DrainingToWarm)
                        {
                            if (!_backendStopped && !_unexpectedStop)
                            {
                                _lastWarmPacketTimestamp = _timeProvider.GetTimestamp();
                                AppendPreRollLocked(converted.Samples);
                            }

                            return;
                        }

                        if (_state != CaptureState.Capturing ||
                            _request is null ||
                            Volatile.Read(ref _backstopTriggered) != 0)
                        {
                            return;
                        }
                    }
                    else if (_state is not (CaptureState.Capturing or CaptureState.DrainingToWarm) ||
                        _request is null ||
                        Volatile.Read(ref _backstopTriggered) != 0)
                    {
                        return;
                    }

                    if (Interlocked.Increment(ref _packets) == 1)
                    {
                        CancelFirstPacketWatchdogTimer();
                    }

                    if (args.IsSilent)
                    {
                        Interlocked.Increment(ref _silentPackets);
                    }

                    var remaining = _maxCapturedBytes - _capturedBytes.Length;
                    var writeCount = bytes.Length;
                    if (remaining <= 0)
                    {
                        writeCount = 0;
                        hitBackstop = true;
                    }
                    else if (writeCount >= remaining)
                    {
                        writeCount = (int)(remaining - (remaining % sizeof(float)));
                        hitBackstop = true;
                    }

                    if (writeCount > 0)
                    {
                        _capturedBytes.Write(bytes.AsSpan(0, writeCount));
                        wroteAudio = true;
                        if (Volatile.Read(ref _recoverySpoolSink) is not null)
                        {
                            spoolPacket = args.IsSilent
                                ? new float[converted.Samples.Length]
                                : writeCount == bytes.Length
                                    ? converted.Samples
                                    : AudioSampleConverter.ConvertToMono16Khz(bytes.AsSpan(0, writeCount).ToArray(), format).Samples;
                        }

                        if (converted.Peak > _peak)
                        {
                            _peak = converted.Peak;
                        }

                        if (converted.RootMeanSquare > _rms)
                        {
                            _rms = converted.RootMeanSquare;
                        }

                        var sampleCount = Math.Min(converted.Samples.Length, writeCount / sizeof(float));
                        if (args.IsSilent)
                        {
                            _exactZeroRunSamples += sampleCount;
                            probeMute = true;
                            activeRecorderForMute = _recorder;
                        }
                        else
                        {
                            var samplesSpan = converted.Samples.AsSpan(0, sampleCount);
                            foreach (var sample in samplesSpan)
                            {
                                if (sample == 0f)
                                {
                                    _exactZeroRunSamples++;
                                }
                                else
                                {
                                    _exactZeroRunSamples = 0;
                                    _exactZeroSinceTakeStart = false;
                                    _sawNonZeroPostPreRoll = true;
                                }
                            }
                        }
                    }

                    if (hitBackstop)
                    {
                        backstopSession = _request.SessionId;
                        Volatile.Write(ref _backstopTriggered, 1);
                    }
                }
            }

            if (probeMute && activeRecorderForMute is not null)
            {
                Volatile.Write(ref _isEndpointMuted, SafeIsEndpointMuted(activeRecorderForMute));
            }

            if (wroteAudio && _state == CaptureState.Capturing)
            {
                LevelChanged?.Invoke(this, new AudioLevel(levelPeak, levelRms));
            }

            if (spoolPacket is { Length: > 0 })
            {
                PublishSpoolPacket(spoolPacket);
            }

            if (hitBackstop && Interlocked.CompareExchange(ref _backstopSignalled, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(
                    static state =>
                    {
                        var (self, id) = ((WasapiAudioCapture, DictationSessionId))state!;
                        self.MaxDurationBackstopReached?.Invoke(self, id);
                    },
                    (this, backstopSession));
            }
        }
        catch (ArgumentException exception)
        {
            TaskCompletionSource<Exception?>? stoppedTcs;
            lock (_bufferGate)
            {
                if (!ReferenceEquals(sender, _recorder))
                {
                    return;
                }

                _unexpectedStop = true;
                _isCapturing = false;
                stoppedTcs = _recordingStopped;
            }

            stoppedTcs?.TrySetResult(exception);
        }
        finally
        {
            if (enteredDuringCapture)
            {
                TaskCompletionSource? drainToSignal = null;
                lock (_bufferGate)
                {
                    if (ReferenceEquals(sender, _recorder))
                    {
                        if (_inFlightCaptureCallbacks > 0)
                        {
                            _inFlightCaptureCallbacks--;
                        }

                        if (_inFlightCaptureCallbacks == 0)
                        {
                            drainToSignal = _warmDrainTcs;
                        }
                    }
                }

                drainToSignal?.TrySetResult();
            }
        }
    }

    private void OnRecordingStopped(object? sender, AudioRecorderStopped args)
    {
        var scheduleWarmCleanup = false;
        long warmGeneration = 0;
        DictationSessionId? unexpectedSessionId = null;
        TaskCompletionSource<Exception?>? stoppedTcs;
        TaskCompletionSource? drainToSignal = null;
        lock (_bufferGate)
        {
            if (!ReferenceEquals(sender, _recorder))
            {
                return;
            }

            _backendStopped = true;
            stoppedTcs = _recordingStopped;
            if (_state is CaptureState.Capturing or CaptureState.DrainingToWarm && !_clientRequestedStop)
            {
                _unexpectedStop = true;
                _isCapturing = false;
                drainToSignal = _warmDrainTcs;
                if (!_suppressUnexpectedStopEvent &&
                    _state == CaptureState.Capturing &&
                    _request is { } activeRequest)
                {
                    unexpectedSessionId = activeRequest.SessionId;
                }
            }
            else if (_state == CaptureState.WarmIdle && !_clientRequestedStop)
            {
                scheduleWarmCleanup = true;
                warmGeneration = _warmGeneration;
            }
        }

        CancelFirstPacketWatchdogTimer();
        drainToSignal?.TrySetResult();
        stoppedTcs?.TrySetResult(args.Exception);
        if (unexpectedSessionId is { } faultedSession)
        {
            UnexpectedStop?.Invoke(
                this,
                new AudioCaptureStopped(
                    faultedSession,
                    new AppError(
                        AppErrorCode.AudioDeviceLost,
                        AppErrorStage.AudioCapture,
                        CanRetry: true)));
        }

        if (scheduleWarmCleanup)
        {
            _ = Task.Run(() => TearDownWarmIfGenerationMatchesAsync(warmGeneration));
        }
    }

    private void AppendPreRollLocked(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        if (samples.Length >= PreRollCapacitySamples)
        {
            samples[^PreRollCapacitySamples..].CopyTo(_preRollRing);
            _preRollWriteIndex = 0;
            _preRollCount = PreRollCapacitySamples;
            return;
        }

        var firstPart = Math.Min(samples.Length, PreRollCapacitySamples - _preRollWriteIndex);
        samples[..firstPart].CopyTo(_preRollRing.AsSpan(_preRollWriteIndex, firstPart));
        var remaining = samples.Length - firstPart;
        if (remaining > 0)
        {
            samples[firstPart..].CopyTo(_preRollRing.AsSpan(0, remaining));
        }

        _preRollWriteIndex = (_preRollWriteIndex + samples.Length) % PreRollCapacitySamples;
        _preRollCount = Math.Min(PreRollCapacitySamples, _preRollCount + samples.Length);
    }

    private float[]? DrainPreRollToCapturedBytesLocked(bool captureSpoolCopy = false)
    {
        if (_preRollCount == 0)
        {
            _drainedPreRollSampleCount = 0;
            return null;
        }

        var maxSamples = (int)Math.Min(_preRollCount, _maxCapturedBytes / sizeof(float));
        if (maxSamples <= 0)
        {
            ClearPreRollRingLocked();
            _drainedPreRollSampleCount = 0;
            return null;
        }

        var start = (_preRollWriteIndex - maxSamples + PreRollCapacitySamples) % PreRollCapacitySamples;
        var firstPart = Math.Min(maxSamples, PreRollCapacitySamples - start);
        var firstSpan = _preRollRing.AsSpan(start, firstPart);
        WriteSamplesAsLittleEndian(firstSpan);
        var remaining = maxSamples - firstPart;
        var secondSpan = remaining > 0 ? _preRollRing.AsSpan(0, remaining) : ReadOnlySpan<float>.Empty;
        if (remaining > 0)
        {
            WriteSamplesAsLittleEndian(secondSpan);
        }

        float[]? copy = null;
        if (captureSpoolCopy)
        {
            copy = new float[maxSamples];
            firstSpan.CopyTo(copy.AsSpan(0, firstPart));
            if (remaining > 0)
            {
                secondSpan.CopyTo(copy.AsSpan(firstPart, remaining));
            }
        }

        _drainedPreRollSampleCount = maxSamples;
        ClearPreRollRingLocked();
        return copy;
    }

    private void WriteSamplesAsLittleEndian(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        if (BitConverter.IsLittleEndian)
        {
            _capturedBytes.Write(MemoryMarshal.AsBytes(samples));
            return;
        }

        Span<byte> buffer = stackalloc byte[sizeof(float)];
        foreach (var sample in samples)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, BitConverter.SingleToInt32Bits(sample));
            _capturedBytes.Write(buffer);
        }
    }

    private void ClearPreRollRingLocked()
    {
        Array.Clear(_preRollRing);
        _preRollWriteIndex = 0;
        _preRollCount = 0;
    }

    private float[] SnapshotSamplesLocked()
    {
        var byteCount = checked((int)_capturedBytes.Length);
        if (byteCount == 0 || !_capturedBytes.TryGetBuffer(out var buffer) || buffer.Array is null)
        {
            _capturedBytes.SetLength(0);
            _capturedBytes.Capacity = 0;
            return [];
        }

        try
        {
            return DecodeCapturedFloats(
                buffer.Array.AsSpan(buffer.Offset, byteCount),
                _recorder?.Format ?? CaptureFormat);
        }
        finally
        {
            _capturedBytes.SetLength(0);
            _capturedBytes.Capacity = 0;
        }
    }

    private static bool IsNativeMono16KhzFloat(AudioBufferFormat format) =>
        BitConverter.IsLittleEndian &&
        format.SampleRate == AudioSampleConverter.TargetSampleRate &&
        format.Channels == 1 &&
        format.Encoding == AudioSampleEncoding.Ieee754Single;

    private static float[] DecodeCapturedFloats(ReadOnlySpan<byte> bytes, AudioBufferFormat format)
    {
        if (bytes.IsEmpty)
        {
            return [];
        }

        if (IsNativeMono16KhzFloat(format))
        {
            var samples = new float[bytes.Length / sizeof(float)];
            bytes.CopyTo(MemoryMarshal.AsBytes(samples.AsSpan()));
            return samples;
        }

        return AudioSampleConverter.ConvertToMono16Khz(bytes, format).Samples;
    }

    private static void MeasureNativeMono16KhzFloat(
        ReadOnlySpan<float> samples,
        out float peak,
        out float rootMeanSquare)
    {
        if (samples.IsEmpty)
        {
            peak = 0f;
            rootMeanSquare = 0f;
            return;
        }

        double sumSquares = 0;
        peak = 0f;
        foreach (var raw in samples)
        {
            var clamped = Math.Clamp(raw, -1f, 1f);
            peak = Math.Max(peak, Math.Abs(clamped));
            sumSquares += clamped * clamped;
        }

        rootMeanSquare = (float)Math.Sqrt(sumSquares / samples.Length);
    }

    private void AppendSilentPreRollLocked(int sampleCount)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        if (sampleCount >= PreRollCapacitySamples)
        {
            Array.Clear(_preRollRing);
            _preRollWriteIndex = 0;
            _preRollCount = PreRollCapacitySamples;
            return;
        }

        var firstPart = Math.Min(sampleCount, PreRollCapacitySamples - _preRollWriteIndex);
        Array.Clear(_preRollRing, _preRollWriteIndex, firstPart);
        var remaining = sampleCount - firstPart;
        if (remaining > 0)
        {
            Array.Clear(_preRollRing, 0, remaining);
        }

        _preRollWriteIndex = (_preRollWriteIndex + sampleCount) % PreRollCapacitySamples;
        _preRollCount = Math.Min(PreRollCapacitySamples, _preRollCount + sampleCount);
    }

    private void AppendClampedPreRollLocked(ReadOnlySpan<float> rawSamples)
    {
        if (rawSamples.IsEmpty)
        {
            return;
        }

        var tail = rawSamples.Length >= PreRollCapacitySamples
            ? rawSamples[^PreRollCapacitySamples..]
            : rawSamples;
        foreach (var sample in tail)
        {
            _preRollRing[_preRollWriteIndex] = Math.Clamp(sample, -1f, 1f);
            _preRollWriteIndex = (_preRollWriteIndex + 1) % PreRollCapacitySamples;
            _preRollCount = Math.Min(PreRollCapacitySamples, _preRollCount + 1);
        }
    }

    private void WriteClampedNativeFloatsLocked(ReadOnlySpan<float> rawSamples)
    {
        if (rawSamples.IsEmpty)
        {
            return;
        }

        if (BitConverter.IsLittleEndian)
        {
            var needsClamping = false;
            foreach (var sample in rawSamples)
            {
                if (!(sample is >= -1f and <= 1f))
                {
                    needsClamping = true;
                    break;
                }
            }

            if (!needsClamping)
            {
                _capturedBytes.Write(MemoryMarshal.AsBytes(rawSamples));
                return;
            }
        }

        Span<byte> scratch = stackalloc byte[sizeof(float)];
        foreach (var sample in rawSamples)
        {
            var clamped = Math.Clamp(sample, -1f, 1f);
            BinaryPrimitives.WriteInt32LittleEndian(scratch, BitConverter.SingleToInt32Bits(clamped));
            _capturedBytes.Write(scratch);
        }
    }

    private static float[] CopyClampedFloats(ReadOnlySpan<float> samples)
    {
        var copy = new float[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            copy[i] = Math.Clamp(samples[i], -1f, 1f);
        }

        return copy;
    }

    private void WriteSilentBytesLocked(int byteCount)
    {
        Span<byte> zeros = stackalloc byte[1024];
        zeros.Clear();
        var remaining = byteCount;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, zeros.Length);
            _capturedBytes.Write(zeros[..chunk]);
            remaining -= chunk;
        }
    }

    private static bool SafeIsEndpointMuted(IAudioRecorderSession? recorder)
    {
        if (recorder is null)
        {
            return false;
        }

        try
        {
            return recorder.IsEndpointMuted();
        }
        catch
        {
            return false;
        }
    }

    private void ArmFirstPacketWatchdog(
        long attemptGeneration,
        TimeSpan timeout,
        AudioCaptureRequest request,
        bool isBluetooth,
        bool allowBluetoothRetry)
    {
        CancelFirstPacketWatchdogTimer();
        _firstPacketWatchdogTimer = _timeProvider.CreateTimer(
            static state =>
            {
                var (self, gen, req, bt, allowRetry) =
                    ((WasapiAudioCapture, long, AudioCaptureRequest, bool, bool))state!;
                _ = self.OnFirstPacketWatchdogDueAsync(gen, req, bt, allowRetry);
            },
            (this, attemptGeneration, request, isBluetooth, allowBluetoothRetry),
            timeout,
            Timeout.InfiniteTimeSpan);
    }

    private void CancelFirstPacketWatchdogTimer()
    {
        var timer = Interlocked.Exchange(ref _firstPacketWatchdogTimer, null);
        timer?.Dispose();
    }

    internal async Task OnFirstPacketWatchdogDueAsync(
        long attemptGeneration,
        AudioCaptureRequest request,
        bool isBluetooth,
        bool allowBluetoothRetry)
    {
        try
        {
            await _transitionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var stalledSession = false;
        var stallErrorCode = AppErrorCode.AudioDeviceUnavailable;
        IAudioRecorderSession? stalledRecorder = null;
        TaskCompletionSource<Exception?>? stoppedTcs = null;
        try
        {
            if (_disposed ||
                _state != CaptureState.Capturing ||
                _captureAttemptGeneration != attemptGeneration ||
                Volatile.Read(ref _packets) > 0 ||
                _unexpectedStop ||
                _clientRequestedStop)
            {
                return;
            }

            CancelFirstPacketWatchdogTimer();

            if (allowBluetoothRetry && isBluetooth)
            {
                var priorRecorder = _recorder;
                var priorStopped = _recordingStopped;
                var priorAlreadyStopped = _backendStopped;
                if (priorRecorder is not null)
                {
                    if (priorStopped is not null && !priorAlreadyStopped)
                    {
                        _clientRequestedStop = true;
                        try
                        {
                            priorRecorder.Stop();
                            await priorStopped.Task.WaitAsync(_stopTimeout, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (
                            exception is InvalidOperationException or COMException or TimeoutException)
                        {
                        }
                    }

                    try
                    {
                        await ReleaseRecorderAsync(priorRecorder).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or COMException)
                    {
                    }

                    lock (_bufferGate)
                    {
                        if (ReferenceEquals(_recorder, priorRecorder))
                        {
                            _recorder = null;
                            _recordingStopped = null;
                        }
                    }
                }

                await Task.Delay(BluetoothColdStartSettlingDelay, _timeProvider, CancellationToken.None)
                    .ConfigureAwait(false);
                if (_disposed || _captureAttemptGeneration != attemptGeneration)
                {
                    return;
                }

                try
                {
                    var retryRecorder = await _recorderFactory
                        .CreateAsync(request.DeviceId, CancellationToken.None)
                        .ConfigureAwait(false);
                    var abandoned = false;
                    lock (_bufferGate)
                    {
                        if (_disposed || _captureAttemptGeneration != attemptGeneration)
                        {
                            abandoned = true;
                        }
                        else
                        {
                            _recordingStopped = new TaskCompletionSource<Exception?>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            _recorder = retryRecorder;
                            _clientRequestedStop = false;
                            _backendStopped = false;
                            _unexpectedStop = false;
                        }
                    }

                    if (abandoned)
                    {
                        await ReleaseRecorderAsync(retryRecorder).ConfigureAwait(false);
                        return;
                    }

                    retryRecorder.DataAvailable += OnDataAvailable;
                    retryRecorder.Stopped += OnRecordingStopped;
                    retryRecorder.Start();
                    Volatile.Write(ref _isEndpointMuted, SafeIsEndpointMuted(retryRecorder));

                    if (Volatile.Read(ref _packets) == 0 && !_backendStopped && !_unexpectedStop)
                    {
                        var remainingBudget = BluetoothFirstPacketTimeout - BluetoothSettlingProbeDelay;
                        if (remainingBudget > TimeSpan.Zero)
                        {
                            ArmFirstPacketWatchdog(
                                attemptGeneration,
                                remainingBudget,
                                request,
                                isBluetooth,
                                allowBluetoothRetry: false);
                        }
                    }

                    return;
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or ArgumentException or COMException or UnauthorizedAccessException)
                {
                    stallErrorCode = exception switch
                    {
                        AudioDriverTimeoutException => AppErrorCode.AudioDeviceNotResponding,
                        UnauthorizedAccessException => AppErrorCode.AccessDenied,
                        ArgumentException => AppErrorCode.AudioFormatUnsupported,
                        _ => AppErrorCode.AudioDeviceUnavailable,
                    };
                }
            }

            lock (_bufferGate)
            {
                if (_disposed ||
                    _state != CaptureState.Capturing ||
                    _captureAttemptGeneration != attemptGeneration ||
                    Volatile.Read(ref _packets) > 0)
                {
                    return;
                }

                stalledSession = true;
                stalledRecorder = _recorder;
                stoppedTcs = _recordingStopped;
                _clientRequestedStop = true;
                _unexpectedStop = true;
                _backendStopped = true;
                _isCapturing = false;
                _stallErrorCode = stallErrorCode;
                _capturedBytes.SetLength(0);
                _capturedBytes.Capacity = 0;
                _drainedPreRollSampleCount = 0;
            }

            if (stalledRecorder is not null)
            {
                try
                {
                    stalledRecorder.Stop();
                }
                catch (Exception exception) when (exception is InvalidOperationException or COMException)
                {
                }
            }

            stoppedTcs?.TrySetResult(null);
        }
        finally
        {
            try
            {
                _transitionGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (stalledSession)
        {
            UnexpectedStop?.Invoke(
                this,
                new AudioCaptureStopped(
                    request.SessionId,
                    new AppError(
                        stallErrorCode,
                        AppErrorStage.AudioCapture,
                        CanRetry: true)));
        }
    }

    private async ValueTask ReleaseRecorderAsync(IAudioRecorderSession recorder)
    {
        recorder.DataAvailable -= OnDataAvailable;
        recorder.Stopped -= OnRecordingStopped;
        await recorder.DisposeAsync().ConfigureAwait(false);
    }

    private void ClearSession()
    {
        TaskCompletionSource? drainToSignal;
        lock (_bufferGate)
        {
            _state = CaptureState.Cold;
            _isCapturing = false;
            _inFlightCaptureCallbacks = 0;
            drainToSignal = _warmDrainTcs;
            _warmDrainTcs = null;
            _recorder = null;
            _recordingStopped = null;
            _request = null;
            if (IsHeldHeadset(_warmDeviceId))
            {
                NotifyHeldHeadsetChanged();
            }

            _warmDeviceId = null;
            _drainedPreRollSampleCount = 0;
            _pendingWarmPreRollSpoolPacket = null;
            _spoolAfterRelease = null;
            ClearPreRollRingLocked();
            _exactZeroRunSamples = 0;
            _exactZeroSinceTakeStart = true;
            _sawNonZeroPostPreRoll = false;
            _clientRequestedStop = false;
            _backendStopped = false;
            _unexpectedStop = false;
            _suppressUnexpectedStopEvent = false;
            _stallErrorCode = null;
            _isEndpointMuted = false;
            _warmGeneration++;
            _captureAttemptGeneration++;
            Volatile.Write(ref _backstopTriggered, 0);
            Volatile.Write(ref _backstopSignalled, 0);
        }

        drainToSignal?.TrySetResult();
    }

    private static AudioOperationResult Failure(AppErrorCode code, bool canRetry) => new(
        Succeeded: false,
        new AppError(code, AppErrorStage.AudioCapture, canRetry));

    private static CapturedAudio EmptyFailure(AppErrorCode code) => new(
        new DictationSessionId(Guid.Empty),
        ReadOnlyMemory<float>.Empty,
        AudioSampleConverter.TargetSampleRate,
        Channels: 1,
        AudioCaptureOutcome.Interrupted,
        new AppError(code, AppErrorStage.AudioCapture, CanRetry: false));

    private static CapturedAudio Interrupted(
        DictationSessionId sessionId,
        float[] samples,
        int drainedPreRollSampleCount = 0,
        AppErrorCode errorCode = AppErrorCode.AudioDeviceLost) => new(
        sessionId,
        samples,
        AudioSampleConverter.TargetSampleRate,
        Channels: 1,
        AudioCaptureOutcome.Interrupted,
        new AppError(
            errorCode,
            AppErrorStage.AudioCapture,
            CanRetry: samples.Length > 0 || errorCode == AppErrorCode.AudioDeviceUnavailable),
        DrainedPreRollSampleCount: drainedPreRollSampleCount);
}
