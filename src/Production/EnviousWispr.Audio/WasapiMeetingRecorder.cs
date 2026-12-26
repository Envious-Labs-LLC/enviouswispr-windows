using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EnviousWispr.Audio;

internal interface IMeetingTrackCapture : IAsyncDisposable
{
    event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

    event EventHandler<Exception?>? Stopped;

    /// <summary>The microphone this capture opened, when it knows.</summary>
    AudioDeviceId? DeviceId => null;

    void Start();

    void Stop();
}

internal interface IMeetingTrackCaptureFactory
{
    Task<IMeetingTrackCapture> CreateMicrophoneAsync(
        AudioDeviceId? preferredDeviceId,
        CancellationToken cancellationToken);

    Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Lock-free microphone mute gate controlled by call mute following (#4248).
/// Zeroes only the recorded local mic track while leaving system loopback capture
/// and Windows hardware/endpoint mute untouched.
/// </summary>
public sealed class MeetingMuteGate
{
    private int _micMutedByCallFollow;

    public bool IsMicMuted => Volatile.Read(ref _micMutedByCallFollow) != 0;

    public void SetMicMutedByCallFollow(bool muted) =>
        Volatile.Write(ref _micMutedByCallFollow, muted ? 1 : 0);

    public void Reset() => Volatile.Write(ref _micMutedByCallFollow, 0);
}

/// <summary>
/// Dual-track WASAPI meeting recorder writing crash-safe 60s 16 kHz mono WAV segments for the
/// microphone and for the call sound (everything the computer plays except this app), with graceful
/// mic-only fallback when the call sound cannot be captured.
/// </summary>
public sealed class WasapiMeetingRecorder : IMeetingRecorder
{
    private readonly IMeetingTrackCaptureFactory _captureFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Lazy<IAudioDeviceCatalog>? _devices;

    public MeetingMuteGate MuteGate { get; } = new();

    public WasapiMeetingRecorder()
        : this(new DefaultMeetingTrackCaptureFactory(), TimeProvider.System, static () => new WasapiDeviceCatalog())
    {
    }

    /// <param name="devices">
    /// The microphones to choose from when a meeting loses the one it had; asked for only then.
    /// </param>
    internal WasapiMeetingRecorder(
        IMeetingTrackCaptureFactory captureFactory,
        TimeProvider? timeProvider = null,
        Func<IAudioDeviceCatalog>? devices = null)
    {
        ArgumentNullException.ThrowIfNull(captureFactory);
        _captureFactory = captureFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _devices = devices is null ? null : new Lazy<IAudioDeviceCatalog>(devices);
    }

    public async Task<IMeetingRecordingSession> StartAsync(
        MeetingStartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MeetingDirectory);
        Directory.CreateDirectory(options.MeetingDirectory);

        MuteGate.Reset();
        var session = new MeetingRecordingSession(
            options,
            _captureFactory,
            _timeProvider,
            MuteGate,
            _devices);
        await session.InitializeAndStartAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public Task<bool> TryMixAudioToWavAsync(
        string meetingDirectory,
        IReadOnlyList<MeetingSegmentInfo> micSegments,
        IReadOnlyList<MeetingSegmentInfo> systemSegments,
        string outputWavPath,
        CancellationToken cancellationToken = default) =>
        MeetingWaveMixer.TryMixToWavAsync(
            meetingDirectory,
            micSegments,
            systemSegments,
            outputWavPath,
            cancellationToken);

    internal sealed class MeetingRecordingSession : IMeetingRecordingSession
    {
        private const long SilenceGapThresholdMs = 450;

        /// <summary>
        /// The call sound capture sends zeros while nobody plays anything. A pause up to this long keeps its
        /// length in the piece, so words are read with the ones around them; a longer one is not stored.
        /// </summary>
        private const long HeldCallSilenceMs = 10_000;

        /// <summary>A microphone delivering nothing this long is taken to be gone; a muted one still delivers.</summary>
        private static readonly TimeSpan MicStallAfter = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan WatchEvery = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan DeviceListWait = TimeSpan.FromSeconds(5);

        private readonly MeetingStartOptions _options;
        private readonly IMeetingTrackCaptureFactory _factory;
        private readonly TimeProvider _timeProvider;
        private readonly MeetingMuteGate _muteGate;
        private readonly Lazy<IAudioDeviceCatalog>? _devices;
        private readonly long _startedTimestamp;
        private readonly SemaphoreSlim _stopGate = new(1, 1);
        private readonly CancellationTokenSource _stopping = new();

        /// <summary>Microphones handed out and not steady since; touched by one open at a time.</summary>
        private readonly HashSet<string> _triedMicrophones = new(StringComparer.Ordinal);
        private AudioDeviceId? _startedOn;
        private long _micHeardSinceMs = -1;
        private volatile bool _micSteady;

        private MeetingCaptureTrack? _mic;
        private MeetingCaptureTrack? _system;
        private ITimer? _watch;
        private MeetingTrackSegmentWriter? _micWriter;
        private MeetingTrackSegmentWriter? _systemWriter;

        private MeetingTrackStatus _micStatus = MeetingTrackStatus.Off;
        private MeetingTrackStatus _systemStatus = MeetingTrackStatus.Off;
        private AppError? _captureWarning;
        private bool _usedMicOnlyFallback;
        private volatile bool _stopped;
        private MeetingRecordingStopResult? _stopResult;

        public MeetingRecordingSession(
            MeetingStartOptions options,
            IMeetingTrackCaptureFactory factory,
            TimeProvider timeProvider,
            MeetingMuteGate muteGate,
            Lazy<IAudioDeviceCatalog>? devices)
        {
            _options = options;
            _factory = factory;
            _timeProvider = timeProvider;
            _muteGate = muteGate;
            _devices = devices;
            _startedTimestamp = _timeProvider.GetTimestamp();
            MeetingId = options.MeetingId;
            StartedAtUtc = _timeProvider.GetUtcNow();
        }

        public event EventHandler? CaptureChanged;

        public Guid MeetingId { get; }

        public DateTimeOffset StartedAtUtc { get; }

        public MeetingTrackStatus MicStatus => _micStatus;

        public MeetingTrackStatus SystemStatus => _systemStatus;

        public bool UsedMicOnlyFallback => _usedMicOnlyFallback;

        public MeetingCaptureHealth Health => new(
            MicrophoneDown: _mic?.IsDown == true,
            CallSoundDown: _system?.IsDown == true,
            NotSaving: _mic?.WriteFailed == true || _system?.WriteFailed == true);

        public IReadOnlyList<MeetingMissingPart> MissingParts => [.. _mic?.Missing ?? [], .. _system?.Missing ?? []];

        /// <summary>The closes and reopenings in progress, if any.</summary>
        internal Task Busy =>
            Task.WhenAll(_mic?.Busy ?? Task.CompletedTask, _system?.Busy ?? Task.CompletedTask);

        public async Task InitializeAndStartAsync(CancellationToken cancellationToken)
        {
            try
            {
                var capture = await _factory
                    .CreateMicrophoneAsync(_options.PreferredMicrophoneId, cancellationToken)
                    .ConfigureAwait(false);
                _startedOn = _options.PreferredMicrophoneId ?? capture.DeviceId;
                _micWriter = new MeetingTrackSegmentWriter(
                    _options.MeetingDirectory,
                    MeetingTrackKind.Microphone,
                    gapSplitThresholdMs: SilenceGapThresholdMs);
                _mic = NewTrack(MeetingTrackKind.Microphone, _micWriter, ReopenMicrophoneAsync, MicStallAfter, WriteMic);
                _mic.Start(capture);
                _micStatus = MeetingTrackStatus.Captured;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                await StopTracksAsync().ConfigureAwait(false);
                _micStatus = MeetingTrackStatus.Failed;
                throw;
            }

            if (!_options.CaptureSystemAudio)
            {
                _systemStatus = MeetingTrackStatus.Off;
                StartWatch();
                return;
            }

            try
            {
                var capture = await _factory
                    .CreateLoopbackAsync(cancellationToken)
                    .ConfigureAwait(false);
                _systemWriter = new MeetingTrackSegmentWriter(
                    _options.MeetingDirectory,
                    MeetingTrackKind.System,
                    gapSplitThresholdMs: SilenceGapThresholdMs,
                    heldSilenceMs: HeldCallSilenceMs);
                _system = NewTrack(
                    MeetingTrackKind.System, _systemWriter, _factory.CreateLoopbackAsync, stallAfter: null, WriteSystem);
                _system.Start(capture);
                _systemStatus = MeetingTrackStatus.Captured;
            }
            catch (OperationCanceledException)
            {
                await StopTracksAsync().ConfigureAwait(false);
                throw;
            }
            catch
            {
                // Graceful mic-only fallback when system loopback capture fails or no render endpoint exists.
                if (_system is { } failed)
                {
                    _system = null;
                    await failed.StopAsync().ConfigureAwait(false);
                }

                _systemStatus = MeetingTrackStatus.Failed;
                _usedMicOnlyFallback = true;
                _captureWarning = new AppError(
                    AppErrorCode.AudioDeviceUnavailable,
                    AppErrorStage.MeetingCapture,
                    CanRetry: false);
            }

            StartWatch();
        }

        public async Task<MeetingRecordingStopResult> StopAsync(CancellationToken cancellationToken = default)
        {
            await _stopGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_stopped && _stopResult is not null)
                {
                    return _stopResult;
                }

                _stopped = true;

                // The meeting ends when it is asked to, not when a slow driver has let go.
                var stoppedAtMs = ElapsedMs();
                await StopTracksAsync().ConfigureAwait(false);
                _muteGate.Reset();

                var micSegments = _micWriter?.FinalizeAll() ?? [];
                var systemSegments = _systemWriter?.FinalizeAll() ?? [];
                var segmentMaxEndMs = Math.Max(
                    micSegments.Count > 0 ? micSegments[^1].EndMs : 0,
                    systemSegments.Count > 0 ? systemSegments[^1].EndMs : 0);
                var totalDurationMs = Math.Max(stoppedAtMs, segmentMaxEndMs);

                var missing = MissingParts;
                if (missing.Count > 0)
                {
                    _captureWarning ??= new AppError(
                        AppErrorCode.AudioDeviceLost,
                        AppErrorStage.MeetingCapture,
                        CanRetry: false);
                }

                _stopResult = new MeetingRecordingStopResult(
                    _micStatus,
                    _systemStatus,
                    micSegments,
                    systemSegments,
                    totalDurationMs,
                    _usedMicOnlyFallback,
                    _captureWarning,
                    missing);
                return _stopResult;
            }
            finally
            {
                _stopGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_stopped)
            {
                try
                {
                    await StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    await StopTracksAsync().ConfigureAwait(false);
                    _muteGate.Reset();
                }
            }

            _micWriter?.Dispose();
            _systemWriter?.Dispose();
            _stopGate.Dispose();
            _stopping.Dispose();
        }

        private MeetingCaptureTrack NewTrack(
            MeetingTrackKind kind,
            MeetingTrackSegmentWriter writer,
            Func<CancellationToken, Task<IMeetingTrackCapture>> reopen,
            TimeSpan? stallAfter,
            Func<ReadOnlyMemory<float>, long, bool> write) =>
            new(
                kind,
                writer,
                reopen,
                stallAfter,
                ElapsedMs,
                write,
                (samples, elapsedMs) => NotifyLiveSamples(kind, samples, elapsedMs),
                RaiseCaptureChanged,
                _stopping.Token);

        private long ElapsedMs() =>
            Math.Max(0, (long)_timeProvider.GetElapsedTime(_startedTimestamp).TotalMilliseconds);

        private void StartWatch() =>
            _watch = _timeProvider.CreateTimer(_ => Watch(), null, WatchEvery, Timeout.InfiniteTimeSpan);

        private void Watch()
        {
            if (_stopped)
            {
                return;
            }

            _mic?.Tick();
            _system?.Tick();
            _watch?.Change(WatchEvery, Timeout.InfiniteTimeSpan);
        }

        private async Task StopTracksAsync()
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
            if (_watch is { } watch)
            {
                await watch.DisposeAsync().ConfigureAwait(false);
            }

            await Task.WhenAll(_mic?.StopAsync() ?? Task.CompletedTask, _system?.StopAsync() ?? Task.CompletedTask)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The same rule as at the start, by name, passing over any microphone handed out and not steady since,
        /// so one that drops again at once gives way to another. Once all have been tried they are all tried
        /// again.
        /// </summary>
        private async Task<IMeetingTrackCapture> ReopenMicrophoneAsync(CancellationToken cancellationToken)
        {
            if (_micSteady)
            {
                _triedMicrophones.Clear();
            }

            _micSteady = false;
            Interlocked.Exchange(ref _micHeardSinceMs, -1);
            IReadOnlyList<AudioDeviceInfo> devices = _devices is null
                ? []
                : await Task.Run(() => _devices.Value.GetCaptureDevicesAsync(cancellationToken), cancellationToken)
                    .WaitAsync(DeviceListWait, cancellationToken)
                    .ConfigureAwait(false);

            var pick = PickMicrophone(devices);
            if (pick is null && _triedMicrophones.Count > 0)
            {
                _triedMicrophones.Clear();
                pick = PickMicrophone(devices);
            }

            var id = pick ?? throw new InvalidOperationException("No microphone can be opened.");
            _triedMicrophones.Add(id.Value);
            return await _factory.CreateMicrophoneAsync(id, cancellationToken).ConfigureAwait(false);
        }

        private AudioDeviceId? PickMicrophone(IReadOnlyList<AudioDeviceInfo> devices) =>
            InputDeviceResolver.ResolveReplacement(
                devices, _options.PreferredMicrophoneId?.Value, _startedOn, _triedMicrophones);

        private bool WriteMic(ReadOnlyMemory<float> samples, long elapsedMs)
        {
            var heardSince = Interlocked.CompareExchange(ref _micHeardSinceMs, elapsedMs, -1);
            if (heardSince >= 0 && elapsedMs - heardSince >= MeetingCaptureTrack.SteadyMs)
            {
                _micSteady = true;
            }
            if (_muteGate.IsMicMuted || (_options.ShouldMuteMicrophone?.Invoke() ?? false))
            {
                WriteZeroMicSamples(samples.Length, elapsedMs);
                return false;
            }

            _micWriter?.WriteSamples(samples.Span, elapsedMs);
            return true;
        }

        private void WriteZeroMicSamples(int sampleCount, long elapsedMs)
        {
            if (sampleCount <= 0 || _micWriter is null)
            {
                return;
            }

            var zeroBuffer = ArrayPool<float>.Shared.Rent(sampleCount);
            try
            {
                Array.Clear(zeroBuffer, 0, sampleCount);
                _micWriter.WriteSamples(zeroBuffer.AsSpan(0, sampleCount), elapsedMs);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(zeroBuffer);
            }
        }

        private bool WriteSystem(ReadOnlyMemory<float> samples, long elapsedMs)
        {
            _systemWriter?.WriteSamples(samples.Span, elapsedMs);
            return true;
        }

        private void NotifyLiveSamples(MeetingTrackKind track, ReadOnlyMemory<float> samples, long elapsedMs)
        {
            if (_stopped || samples.IsEmpty || _options.OnLiveSamples is not { } listener)
            {
                return;
            }

            try
            {
                listener(track, samples, elapsedMs);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
        }

        private void RaiseCaptureChanged()
        {
            try
            {
                CaptureChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
        }
    }
}

/// <summary>
/// Writes mono 16 kHz 16-bit PCM audio in crash-safe rotating 60s <c>.wav.partial</c> files,
/// updating RIFF/data headers and atomically renaming each finalized segment to <c>.wav</c>.
/// </summary>
internal sealed class MeetingTrackSegmentWriter : IDisposable
{
    private readonly string _directory;
    private readonly MeetingTrackKind _track;
    private readonly long _gapSplitThresholdMs;
    private readonly long _maxHeldFrames;
    private readonly object _gate = new();
    private readonly List<MeetingSegmentInfo> _completed = [];

    private FileStream? _stream;
    private string? _partialPath;
    private string? _finalFileName;
    private int _nextIndex = 1;
    private long _segmentStartMs;
    private long _segmentFrames;
    private long _lastWriteElapsedMs = -1;
    private long _heldFrames;
    private bool _finalized;

    /// <param name="heldSilenceMs">
    /// Zero keeps every sample as it arrives. Above zero, silence is counted instead of written: it is put
    /// back when sound returns within this time, and left out otherwise.
    /// </param>
    public MeetingTrackSegmentWriter(
        string directory,
        MeetingTrackKind track,
        long gapSplitThresholdMs = 450,
        long heldSilenceMs = 0)
    {
        _directory = directory;
        _track = track;
        _gapSplitThresholdMs = gapSplitThresholdMs;
        _maxHeldFrames = heldSilenceMs * MeetingAudioFormat.SampleRate / 1000;
    }

    /// <summary>When the last written sound ends; null before any.</summary>
    public long? EndMs
    {
        get { lock (_gate) { return _lastWriteElapsedMs >= 0 ? _lastWriteElapsedMs : null; } }
    }

    /// <summary>Saves the piece being written, so the next sound starts one at its own time.</summary>
    public void CloseSegment()
    {
        lock (_gate)
        {
            if (!_finalized)
            {
                CloseAndPromoteCurrentSegment();
                _heldFrames = 0;
            }
        }
    }

    public void WriteSamples(ReadOnlySpan<float> samples, long elapsedMs)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            if (_finalized)
            {
                return;
            }

            var incomingMs = Math.Max(0, elapsedMs);
            if (_maxHeldFrames > 0)
            {
                if (IsStoredAsSilence(samples))
                {
                    _heldFrames += samples.Length;
                    return;
                }

                PutBackHeldSilenceLocked(incomingMs);
            }

            if (_stream is not null &&
                _lastWriteElapsedMs >= 0 &&
                incomingMs - _lastWriteElapsedMs > _gapSplitThresholdMs &&
                _segmentFrames > 0)
            {
                var actualCoveredMs = _segmentStartMs + SamplesToMs(_segmentFrames);
                if (incomingMs - actualCoveredMs > _gapSplitThresholdMs)
                {
                    CloseAndPromoteCurrentSegment();
                }
            }

            AppendLocked(samples, incomingMs);
        }
    }

    /// <summary>Silence that sat between the last written sound and the one arriving now.</summary>
    private void PutBackHeldSilenceLocked(long incomingMs)
    {
        var held = _heldFrames;
        _heldFrames = 0;

        // Too long to store, nothing to join it to, or a time with no buffers at all in between: the gap
        // check then starts the next piece at the sound's own time.
        if (held == 0 || held > _maxHeldFrames || _lastWriteElapsedMs < 0 ||
            incomingMs - (_lastWriteElapsedMs + SamplesToMs(held)) > _gapSplitThresholdMs)
        {
            return;
        }

        Span<float> silence = stackalloc float[1024];
        silence.Clear();
        while (held > 0)
        {
            var take = (int)Math.Min(held, silence.Length);
            AppendLocked(silence[..take], _lastWriteElapsedMs);
            held -= take;
        }
    }

    private static bool IsStoredAsSilence(ReadOnlySpan<float> samples)
    {
        // Below half a step of the stored 16-bit sound, a sample is written as zero.
        const float HalfStep = 0.5f / 32767f;
        return !samples.ContainsAnyExceptInRange(-HalfStep, HalfStep);
    }

    private void AppendLocked(ReadOnlySpan<float> samples, long startMs)
    {
        var remaining = samples;
        var offsetMs = startMs;
        while (!remaining.IsEmpty)
        {
            if (_stream is null)
            {
                OpenNextSegment(offsetMs);
            }

            var maxSegmentFrames = MeetingAudioFormat.MaxSegmentPcmBytes / MeetingAudioFormat.BytesPerSample;
            var availableFrames = (int)Math.Max(0, maxSegmentFrames - _segmentFrames);
            if (availableFrames == 0)
            {
                var nextStartMs = _segmentStartMs + SamplesToMs(_segmentFrames);
                CloseAndPromoteCurrentSegment();
                offsetMs = Math.Max(offsetMs, nextStartMs);
                continue;
            }

            var take = Math.Min(remaining.Length, availableFrames);
            WritePcm16Samples(_stream!, remaining[..take]);
            _segmentFrames += take;
            _lastWriteElapsedMs = _segmentStartMs + SamplesToMs(_segmentFrames);
            remaining = remaining[take..];

            if (_segmentFrames >= maxSegmentFrames)
            {
                var nextStartMs = _segmentStartMs + SamplesToMs(_segmentFrames);
                CloseAndPromoteCurrentSegment();
                offsetMs = Math.Max(offsetMs, nextStartMs);
            }
        }
    }

    public IReadOnlyList<MeetingSegmentInfo> FinalizeAll()
    {
        lock (_gate)
        {
            if (!_finalized)
            {
                _finalized = true;
                CloseAndPromoteCurrentSegment();
            }

            return [.. _completed];
        }
    }

    public void Dispose() => FinalizeAll();

    private void OpenNextSegment(long startMs)
    {
        var index = _nextIndex++;
        var partialName = MeetingAudioFormat.FormatSegmentFileName(_track, index, startMs, partial: true);
        _finalFileName = MeetingAudioFormat.FormatSegmentFileName(_track, index, startMs, partial: false);
        _partialPath = Path.Combine(_directory, partialName);
        _segmentStartMs = startMs;
        _segmentFrames = 0;

        // Unbuffered: what a write took is already with the file system, so a full disk cannot lose it at save time.
        _stream = new FileStream(_partialPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);
        Span<byte> header = stackalloc byte[MeetingAudioFormat.WavHeaderBytes];
        MeetingWaveHeader.WriteHeader(header, dataBytes: 0);
        _stream.Write(header);
    }

    private void CloseAndPromoteCurrentSegment()
    {
        if (_stream is null || _partialPath is null || _finalFileName is null)
        {
            return;
        }

        var stream = _stream;
        var partialPath = _partialPath;
        var finalFileName = _finalFileName;
        var finalPath = Path.Combine(_directory, finalFileName);
        var frames = _segmentFrames;
        var startMs = _segmentStartMs;

        _stream = null;
        _partialPath = null;
        _finalFileName = null;
        _segmentFrames = 0;

        try
        {
            if (frames <= 0)
            {
                stream.Dispose();
                TryDeleteQuietly(partialPath);
                return;
            }

            var dataBytes = (int)Math.Min(int.MaxValue - MeetingAudioFormat.WavHeaderBytes, frames * MeetingAudioFormat.BytesPerSample);
            Span<byte> header = stackalloc byte[MeetingAudioFormat.WavHeaderBytes];
            MeetingWaveHeader.WriteHeader(header, dataBytes);
            stream.Position = 0;
            stream.Write(header);
            stream.Flush(flushToDisk: true);
            stream.Dispose();

            File.Move(partialPath, finalPath, overwrite: true);
            _completed.Add(new MeetingSegmentInfo(
                Index: _completed.Count + 1,
                finalFileName,
                startMs,
                frames));
        }
        catch
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
            }
        }
    }

    private static void WritePcm16Samples(Stream stream, ReadOnlySpan<float> samples)
    {
        const int BatchSize = 1024;
        Span<byte> buffer = stackalloc byte[BatchSize * 2];
        var offset = 0;
        while (offset < samples.Length)
        {
            var chunk = Math.Min(BatchSize, samples.Length - offset);
            for (var i = 0; i < chunk; i++)
            {
                var clamped = Math.Clamp(samples[offset + i], -1f, 1f);
                var pcm = (short)Math.Round(clamped * 32767f, MidpointRounding.AwayFromZero);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.Slice(i * 2, 2), pcm);
            }

            stream.Write(buffer[..(chunk * 2)]);
            offset += chunk;
        }
    }

    private static long SamplesToMs(long frames) =>
        (long)Math.Round(frames * 1000.0 / MeetingAudioFormat.SampleRate, MidpointRounding.AwayFromZero);

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}

public static class MeetingWaveMixer
{
    public static float[]? ReadMono16KhzWav(string wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= MeetingAudioFormat.WavHeaderBytes)
            {
                return [];
            }

            stream.Position = MeetingAudioFormat.WavHeaderBytes;
            var payloadBytes = (int)(stream.Length - MeetingAudioFormat.WavHeaderBytes);
            payloadBytes -= payloadBytes % MeetingAudioFormat.BytesPerSample;
            if (payloadBytes <= 0)
            {
                return [];
            }

            var raw = new byte[payloadBytes];
            var totalRead = 0;
            while (totalRead < payloadBytes)
            {
                var read = stream.Read(raw, totalRead, payloadBytes - totalRead);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            var frames = totalRead / MeetingAudioFormat.BytesPerSample;
            var samples = new float[frames];
            for (var i = 0; i < frames; i++)
            {
                var pcm = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(i * 2, 2));
                samples[i] = pcm / 32768f;
            }

            return samples;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    public static async Task<bool> TryMixToWavAsync(
        string meetingDirectory,
        IReadOnlyList<MeetingSegmentInfo> micSegments,
        IReadOnlyList<MeetingSegmentInfo> systemSegments,
        string outputWavPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(meetingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputWavPath);
        ArgumentNullException.ThrowIfNull(micSegments);
        ArgumentNullException.ThrowIfNull(systemSegments);

        if (micSegments.Count == 0 && systemSegments.Count == 0)
        {
            return false;
        }

        return await Task.Run(() =>
        {
            long totalFrames = 0;
            var placements = new List<(string Path, long StartFrame, long FrameCount)>(
                micSegments.Count + systemSegments.Count);

            foreach (var seg in micSegments.Concat(systemSegments))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(meetingDirectory, seg.FileName);
                if (!File.Exists(path) || seg.FrameCount <= 0)
                {
                    continue;
                }

                var startFrame = Math.Max(0, (long)Math.Round(seg.StartMs * (MeetingAudioFormat.SampleRate / 1000.0)));
                placements.Add((path, startFrame, seg.FrameCount));
                var endFrame = startFrame + seg.FrameCount;
                if (endFrame > totalFrames)
                {
                    totalFrames = endFrame;
                }
            }

            if (placements.Count == 0 || totalFrames <= 0)
            {
                return false;
            }

            var directory = Path.GetDirectoryName(outputWavPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{outputWavPath}.{Guid.NewGuid():N}.tmp";
            const int ChunkFrames = 160_000; // 10 seconds at 16 kHz per streaming pass.
            var mixBuffer = new float[ChunkFrames];
            var pcmBuffer = new byte[ChunkFrames * MeetingAudioFormat.BytesPerSample];
            long totalDataBytes = 0;

            try
            {
                using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    Span<byte> header = stackalloc byte[MeetingAudioFormat.WavHeaderBytes];
                    MeetingWaveHeader.WriteHeader(header, dataBytes: 0);
                    output.Write(header);

                    for (long windowStart = 0; windowStart < totalFrames; windowStart += ChunkFrames)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var windowFrames = (int)Math.Min(ChunkFrames, totalFrames - windowStart);
                        Array.Clear(mixBuffer, 0, windowFrames);

                        foreach (var (path, segStart, segFrames) in placements)
                        {
                            var segEnd = segStart + segFrames;
                            if (segEnd <= windowStart || segStart >= windowStart + windowFrames)
                            {
                                continue;
                            }

                            var overlapStart = Math.Max(windowStart, segStart);
                            var overlapEnd = Math.Min(windowStart + windowFrames, segEnd);
                            var count = (int)(overlapEnd - overlapStart);
                            if (count <= 0)
                            {
                                continue;
                            }

                            var fileFrameOffset = overlapStart - segStart;
                            var windowOffset = (int)(overlapStart - windowStart);
                            AccumulateWavSlice(path, fileFrameOffset, count, mixBuffer.AsSpan(windowOffset, count));
                        }

                        for (var i = 0; i < windowFrames; i++)
                        {
                            var clamped = Math.Clamp(mixBuffer[i], -1f, 1f);
                            var pcm = (short)Math.Round(clamped * 32767f, MidpointRounding.AwayFromZero);
                            BinaryPrimitives.WriteInt16LittleEndian(pcmBuffer.AsSpan(i * 2, 2), pcm);
                        }

                        var byteCount = windowFrames * MeetingAudioFormat.BytesPerSample;
                        output.Write(pcmBuffer, 0, byteCount);
                        totalDataBytes += byteCount;
                    }

                    var cappedDataBytes = (int)Math.Min(int.MaxValue - MeetingAudioFormat.WavHeaderBytes, totalDataBytes);
                    MeetingWaveHeader.WriteHeader(header, cappedDataBytes);
                    output.Position = 0;
                    output.Write(header);
                    output.Flush(flushToDisk: true);
                }

                File.Move(tempPath, outputWavPath, overwrite: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                TryDeleteQuietly(tempPath);
                throw;
            }
            catch
            {
                TryDeleteQuietly(tempPath);
                return false;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void AccumulateWavSlice(
        string wavPath,
        long frameOffset,
        int frameCount,
        Span<float> destination)
    {
        try
        {
            using var stream = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var byteOffset = MeetingAudioFormat.WavHeaderBytes + (frameOffset * MeetingAudioFormat.BytesPerSample);
            if (byteOffset >= stream.Length)
            {
                return;
            }

            stream.Position = byteOffset;
            var maxAvailableBytes = (int)Math.Min(
                frameCount * MeetingAudioFormat.BytesPerSample,
                stream.Length - byteOffset);
            maxAvailableBytes -= maxAvailableBytes % MeetingAudioFormat.BytesPerSample;
            if (maxAvailableBytes <= 0)
            {
                return;
            }

            var bytes = new byte[maxAvailableBytes];
            var readTotal = 0;
            while (readTotal < maxAvailableBytes)
            {
                var read = stream.Read(bytes, readTotal, maxAvailableBytes - readTotal);
                if (read <= 0)
                {
                    break;
                }

                readTotal += read;
            }

            var readFrames = readTotal / MeetingAudioFormat.BytesPerSample;
            for (var i = 0; i < readFrames; i++)
            {
                var pcm = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2));
                destination[i] += pcm / 32768f;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}

internal static class MeetingWaveHeader
{
    public static void WriteHeader(Span<byte> destination, int dataBytes)
    {
        // "RIFF", fileSize, "WAVE", "fmt ", 16, PCM(1), 1ch, 16000Hz, byteRate, blockAlign, 16bit, "data", dataBytes.
        destination[0] = (byte)'R';
        destination[1] = (byte)'I';
        destination[2] = (byte)'F';
        destination[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..8], 36 + dataBytes);
        destination[8] = (byte)'W';
        destination[9] = (byte)'A';
        destination[10] = (byte)'V';
        destination[11] = (byte)'E';
        destination[12] = (byte)'f';
        destination[13] = (byte)'m';
        destination[14] = (byte)'t';
        destination[15] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(destination[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(destination[20..22], 1);
        BinaryPrimitives.WriteInt16LittleEndian(destination[22..24], MeetingAudioFormat.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(destination[24..28], MeetingAudioFormat.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(
            destination[28..32],
            MeetingAudioFormat.SampleRate * MeetingAudioFormat.Channels * MeetingAudioFormat.BytesPerSample);
        BinaryPrimitives.WriteInt16LittleEndian(
            destination[32..34],
            MeetingAudioFormat.Channels * MeetingAudioFormat.BytesPerSample);
        BinaryPrimitives.WriteInt16LittleEndian(destination[34..36], MeetingAudioFormat.BitsPerSample);
        destination[36] = (byte)'d';
        destination[37] = (byte)'a';
        destination[38] = (byte)'t';
        destination[39] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(destination[40..44], dataBytes);
    }
}

internal sealed class DefaultMeetingTrackCaptureFactory : IMeetingTrackCaptureFactory
{
    /// <summary>Opening this capture took 11 to 53 ms in 40 tries; past this, the default output is used.</summary>
    private static readonly TimeSpan OpenDeadline = TimeSpan.FromSeconds(3);

    private readonly WasapiRecorderFactory _micFactory = new();
    private readonly Func<Task<IMeetingTrackCapture>> _openAllButThisApp;
    private readonly Func<IMeetingTrackCapture> _openDefaultOutput;
    private readonly TimeSpan _openDeadline;

    public DefaultMeetingTrackCaptureFactory()
        : this(OpenAllButThisAppAsync, OpenDefaultOutput)
    {
    }

    internal DefaultMeetingTrackCaptureFactory(
        Func<Task<IMeetingTrackCapture>> openAllButThisApp,
        Func<IMeetingTrackCapture> openDefaultOutput,
        TimeSpan? openDeadline = null)
    {
        _openAllButThisApp = openAllButThisApp;
        _openDefaultOutput = openDefaultOutput;
        _openDeadline = openDeadline ?? OpenDeadline;
    }

    public async Task<IMeetingTrackCapture> CreateMicrophoneAsync(
        AudioDeviceId? preferredDeviceId,
        CancellationToken cancellationToken)
    {
        var session = await _micFactory.CreateAsync(preferredDeviceId, cancellationToken).ConfigureAwait(false);
        return new MicTrackCaptureAdapter(session);
    }

    /// <summary>
    /// Everything the computer plays except this app, as on the Mac: a call is recorded whichever output it
    /// uses, and a change of output does not end it. Where Windows refuses that, the default output is
    /// recorded, as before.
    /// </summary>
    public async Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<IMeetingTrackCapture>? opening = null;
        try
        {
            opening = _openAllButThisApp();
            var allButThisApp = await opening.WaitAsync(_openDeadline, cancellationToken).ConfigureAwait(false);
            return new FallbackMeetingTrackCapture(allButThisApp, _openDefaultOutput);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Given up on: should it still open later, it is closed again.
            _ = opening?.ContinueWith(
                static late => late.Result.DisposeAsync().AsTask(),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            return _openDefaultOutput();
        }
    }

    private static async Task<IMeetingTrackCapture> OpenAllButThisAppAsync()
    {
        // The speech worker is a child of this process, so the tree leaves it out too.
        var recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(40)
            .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(MeetingAudioFormat.SampleRate, 1))
            .BuildAsync()
            .ConfigureAwait(false);

        // Silent packets are kept: the writer needs them to give a pause its length.
        return new LoopbackTrackCaptureAdapter(recorder, keepSilentPackets: true);
    }

    private static IMeetingTrackCapture OpenDefaultOutput() =>
        new LoopbackTrackCaptureAdapter(
            new WasapiRecorderBuilder()
                .WithSharedMode()
                .WithPollingSync()
                .WithLoopbackCapture()
                .WithBufferLength(40)
                .Build(),
            keepSilentPackets: false);

    private sealed class MicTrackCaptureAdapter : IMeetingTrackCapture
    {
        private readonly IAudioRecorderSession _session;

        public MicTrackCaptureAdapter(IAudioRecorderSession session)
        {
            _session = session;
            _session.DataAvailable += OnDataAvailable;
            _session.Stopped += OnStopped;
        }

        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public AudioDeviceId? DeviceId => _session.DeviceId;

        public void Start() => _session.Start();

        public void Stop() => _session.Stop();

        public async ValueTask DisposeAsync()
        {
            _session.DataAvailable -= OnDataAvailable;
            _session.Stopped -= OnStopped;
            await _session.DisposeAsync().ConfigureAwait(false);
        }

        private void OnDataAvailable(object? sender, AudioRecorderData data)
        {
            if (data.Bytes.IsEmpty)
            {
                return;
            }

            if (data.IsSilent)
            {
                var silentCount = data.Bytes.Length / sizeof(float);
                if (silentCount > 0)
                {
                    SamplesAvailable?.Invoke(this, new float[silentCount]);
                }

                return;
            }

            var floatSpan = MemoryMarshal.Cast<byte, float>(data.Bytes.Span);
            SamplesAvailable?.Invoke(this, floatSpan.ToArray());
        }

        private void OnStopped(object? sender, AudioRecorderStopped args) =>
            Stopped?.Invoke(this, args.Exception);
    }

    private sealed class LoopbackTrackCaptureAdapter : IMeetingTrackCapture
    {
        private readonly WasapiRecorder _recorder;
        private readonly bool _keepSilentPackets;
        private AudioBufferFormat? _sourceFormat;

        public LoopbackTrackCaptureAdapter(WasapiRecorder recorder, bool keepSilentPackets)
        {
            _recorder = recorder;
            _keepSilentPackets = keepSilentPackets;
            if (recorder.WaveFormat is { } format)
            {
                _sourceFormat = ResolveBufferFormat(format);
            }

            _recorder.DataAvailable += OnDataAvailable;
            _recorder.RecordingStopped += OnRecordingStopped;
        }

        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start() => _recorder.StartRecording();

        public void Stop() => _recorder.StopRecording();

        public async ValueTask DisposeAsync()
        {
            _recorder.DataAvailable -= OnDataAvailable;
            _recorder.RecordingStopped -= OnRecordingStopped;
            await _recorder.DisposeAsync().ConfigureAwait(false);
        }

        private void OnDataAvailable(
            ReadOnlySpan<byte> data,
            AudioClientBufferFlags flags,
            long devicePosition,
            long performanceCounterPosition)
        {
            // A silent packet arrives as zeros (the library clears it).
            if (data.IsEmpty || (!_keepSilentPackets && (flags & AudioClientBufferFlags.Silent) != 0))
            {
                return;
            }

            if (_sourceFormat is not { } format)
            {
                if (_recorder.WaveFormat is not { } waveFormat)
                {
                    return;
                }

                format = ResolveBufferFormat(waveFormat);
                _sourceFormat = format;
            }

            var samples = DownmixAndResampleTo16Khz(data, format);
            if (samples.Length > 0)
            {
                SamplesAvailable?.Invoke(this, samples);
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs args) =>
            Stopped?.Invoke(this, args.Exception);

        private static readonly Guid IeeeFloatSubType = new("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid PcmSubType = new("00000001-0000-0010-8000-00aa00389b71");

        private static AudioBufferFormat ResolveBufferFormat(WaveFormat format)
        {
            AudioSampleEncoding encoding;
            if (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
            {
                if (ext.SubFormat == IeeeFloatSubType)
                {
                    encoding = AudioSampleEncoding.Ieee754Single;
                }
                else if (ext.SubFormat == PcmSubType && format.BitsPerSample is 16 or 24 or 32)
                {
                    encoding = format.BitsPerSample switch
                    {
                        16 => AudioSampleEncoding.SignedPcm16,
                        24 => AudioSampleEncoding.SignedPcm24,
                        _ => AudioSampleEncoding.SignedPcm32,
                    };
                }
                else
                {
                    encoding = AudioSampleEncoding.Ieee754Single;
                }
            }
            else
            {
                encoding = format.Encoding switch
                {
                    WaveFormatEncoding.IeeeFloat => AudioSampleEncoding.Ieee754Single,
                    WaveFormatEncoding.Pcm when format.BitsPerSample == 16 => AudioSampleEncoding.SignedPcm16,
                    WaveFormatEncoding.Pcm when format.BitsPerSample == 24 => AudioSampleEncoding.SignedPcm24,
                    WaveFormatEncoding.Pcm when format.BitsPerSample == 32 => AudioSampleEncoding.SignedPcm32,
                    _ when format.BitsPerSample == 16 => AudioSampleEncoding.SignedPcm16,
                    _ when format.BitsPerSample == 24 => AudioSampleEncoding.SignedPcm24,
                    _ => AudioSampleEncoding.Ieee754Single,
                };
            }

            return new AudioBufferFormat(format.SampleRate, Math.Clamp(format.Channels, 1, 32), encoding);
        }

        private static float[] DownmixAndResampleTo16Khz(ReadOnlySpan<byte> source, AudioBufferFormat format)
        {
            if (format.Channels == 1)
            {
                return AudioSampleConverter.ConvertToMono16Khz(source, format).Samples;
            }

            var bytesPerSample = AudioSampleConverter.BytesPerSample(format.Encoding);
            var bytesPerFrame = bytesPerSample * format.Channels;
            var frameCount = source.Length / bytesPerFrame;
            if (frameCount == 0)
            {
                return [];
            }

            var mono = new float[frameCount];
            var invChannels = 1f / format.Channels;
            for (var frame = 0; frame < frameCount; frame++)
            {
                var sum = 0f;
                var frameOffset = frame * bytesPerFrame;
                for (var ch = 0; ch < format.Channels; ch++)
                {
                    var slice = source.Slice(frameOffset + (ch * bytesPerSample), bytesPerSample);
                    sum += AudioSampleConverter.Decode(slice, format.Encoding);
                }

                mono[frame] = Math.Clamp(sum * invChannels, -1f, 1f);
            }

            return AudioSampleConverter.ResampleMonoTo16Khz(mono, format.SampleRate);
        }
    }
}

/// <summary>
/// Windows can refuse a capture when it starts, not only when it is built: at once, or a moment later on
/// the capture's own thread, before its first sound. The first choice is then dropped and the fallback
/// started in its place.
/// </summary>
internal sealed class FallbackMeetingTrackCapture : IMeetingTrackCapture
{
    private readonly Func<IMeetingTrackCapture> _openFallback;
    private readonly object _gate = new();
    private IMeetingTrackCapture _current;
    private bool _onFallback;
    private bool _closed;
    private volatile bool _heard;

    public FallbackMeetingTrackCapture(IMeetingTrackCapture first, Func<IMeetingTrackCapture> openFallback)
    {
        _openFallback = openFallback;
        _current = first;
        Attach(first);
    }

    public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

    public event EventHandler<Exception?>? Stopped;

    public void Start()
    {
        lock (_gate)
        {
            try
            {
                _current.Start();
            }
            catch (Exception exception) when (!_onFallback && exception is not OutOfMemoryException)
            {
                SwitchToFallbackLocked();
            }
        }
    }

    public void Stop()
    {
        IMeetingTrackCapture current;
        lock (_gate)
        {
            _closed = true;
            current = _current;
        }

        // Outside the lock: a stop that waits for the capture's thread must not wait for one that waits here.
        current.Stop();
    }

    public ValueTask DisposeAsync()
    {
        IMeetingTrackCapture current;
        lock (_gate)
        {
            _closed = true;
            current = _current;
            Detach(current);
        }

        return current.DisposeAsync();
    }

    private void SwitchToFallbackLocked()
    {
        var fallback = _openFallback();
        var refused = _current;
        Detach(refused);
        _current = fallback;
        _onFallback = true;
        Attach(fallback);

        // Not awaited: this can run on the refused capture's own thread, which has to return before it closes.
        _ = refused.DisposeAsync().AsTask();
        fallback.Start();
    }

    private void Attach(IMeetingTrackCapture capture)
    {
        capture.SamplesAvailable += OnSamples;
        capture.Stopped += OnStopped;
    }

    private void Detach(IMeetingTrackCapture capture)
    {
        capture.SamplesAvailable -= OnSamples;
        capture.Stopped -= OnStopped;
    }

    private void OnSamples(object? sender, ReadOnlyMemory<float> samples)
    {
        _heard = true;
        SamplesAvailable?.Invoke(this, samples);
    }

    private void OnStopped(object? sender, Exception? exception)
    {
        // This capture sends packets from the start, so one that fails before the first never ran.
        lock (_gate)
        {
            if (exception is not null && !_heard && !_onFallback && !_closed)
            {
                try
                {
                    SwitchToFallbackLocked();
                    return;
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    // Neither can run: the loss is reported below.
                }
            }
        }

        Stopped?.Invoke(this, exception);
    }
}
