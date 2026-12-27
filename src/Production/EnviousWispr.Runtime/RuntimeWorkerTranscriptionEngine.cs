using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Runtime;

/// <param name="Language">The Whisper language the worker loads with.</param>
/// <param name="CurrentLanguage">Read at every take and sent with it, so a language changed in the running app reaches the next take with no restart (#241); null sends <paramref name="Language"/>. Ignored for Parakeet, which takes no language.</param>
public sealed record RuntimeWorkerTranscriptionOptions(
    string WorkerExecutable,
    string ModelDirectory,
    RuntimeProviderKind Provider,
    ParakeetModelPack ModelPack,
    int IntraOpThreads,
    int InterOpThreads = 1,
    int MaximumTokensPerStep = 10,
    int CpuFallbackThreads = 8,
    TimeSpan? StartupTimeout = null,
    TimeSpan? TranscriptionTimeout = null,
    int MaximumWorkerRestarts = 1,
    FinalAsrEngine Engine = FinalAsrEngine.Parakeet,
    WhisperModelPack WhisperPack = WhisperModelPack.Quantized,
    string? Language = null,
    ProcessPriorityClass? WorkerPriority = null,
    Func<string?>? CurrentLanguage = null,
    bool AllowFullPrecisionFallback = true,
    IRuntimeResourceAdmission? ResourceAdmission = null,
    TimeSpan? ResourceWaitTimeout = null,
    ISystemResourceProbe? ResourceProbe = null,
    Func<bool>? IsSessionActive = null,
    TimeProvider? Clock = null,
    TimeSpan? IdleCheckInterval = null,
    IAppLogger? Logger = null);

/// <summary>
/// One take made on a graphics card: how long it took, how long its audio was, and whether the worker
/// was already warm, so the time says something about the card.
/// </summary>
public sealed record GraphicsTake(TimeSpan Took, TimeSpan Audio, bool Warm);

internal interface IWorkerTranscriptionRuntime : ITranscriptionEngine, IAsyncDisposable
{
    /// <summary>The worker's process id while one is alive, or null: the one fact the preview's resource follows.</summary>
    int? WorkerProcessId { get; }

    Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default);

    Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Kills the worker for a shutdown without waiting for a request in flight; terminal.</summary>
    Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline);
}

public sealed partial class RuntimeWorkerTranscriptionEngine : IWorkerTranscriptionRuntime, IBackgroundTranscriptionEngine, IRuntimeResourceScoped, ISalvageableWorkerEngine, ITranscriptionFallback, IPreloadableTranscriptionEngine
{
    private const int RequiredSampleRate = 16_000;
    private static readonly TimeSpan DefaultResourceWaitTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultIdleCheckInterval = TimeSpan.FromSeconds(60);

    private readonly RuntimeWorkerSupervisor _supervisor;
    private readonly TimeSpan _startupTimeout;
    private readonly TimeSpan? _explicitTranscriptionTimeout;
    private readonly TimeSpan _transcriptionTimeout;
    private readonly FinalAsrEngine _engine;
    private readonly RuntimeProviderKind _provider;
    private readonly Func<string?> _language;

    /// <summary>Gets the runtime provider configured for this engine instance.</summary>
    public RuntimeProviderKind Provider => _provider;
    private readonly IRuntimeResourceAdmission? _resourceAdmission;
    private readonly RuntimeResourceKind _resourceKind;
    private readonly TimeSpan _resourceWaitTimeout;
    private readonly ISystemResourceProbe? _resourceProbe;
    private readonly Func<bool>? _isSessionActive;
    private readonly TimeProvider _clock;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _unloadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly Task? _idleMonitorTask;
    private readonly object _preloadLock = new();
    private CancellationTokenSource? _preloadCancellation;
    private Task _preload = Task.CompletedTask;

    // Done when a worker next comes up ready, whether a preload started it or a take did (#755).
    private TaskCompletionSource _nextReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastUsedUtcTicks;
    private long _takesStarted;
    private int _activeTranscriptions;
    private int _speechCheckOffLogged;
    private long _timedGeneration;
    private bool _disposed;

    /// <summary>
    /// A take an engine on a graphics card answered. Raised on the caller's thread before the words go
    /// back, so a handler returns at once. Ref: #549.
    /// </summary>
    public event Action<GraphicsTake>? GraphicsTakeCompleted;

    /// <summary>The model this engine was started with.</summary>
    public FinalAsrEngine Engine => _engine;

    public RuntimeWorkerTranscriptionEngine(RuntimeWorkerTranscriptionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);
        var workerModelId = options.Engine switch
        {
            FinalAsrEngine.Whisper => WhisperModelIds.For(options.WhisperPack),
            FinalAsrEngine.Parakeet => ParakeetModelIds.Final,
            FinalAsrEngine.CohereLarge => CohereModelIds.Large,
            FinalAsrEngine.CohereSmall => CohereModelIds.Small,
        };
        EngineId = $"{workerModelId}:{options.Provider.ToString().ToLowerInvariant()}:isolated";
        _engine = options.Engine;
        _provider = options.Provider;
        _startupTimeout = options.StartupTimeout ?? TimeSpan.FromSeconds(30);
        _explicitTranscriptionTimeout = options.TranscriptionTimeout;
        _transcriptionTimeout = options.TranscriptionTimeout ?? TimeSpan.FromMinutes(2);
        _language = LanguageFor(options);
        _resourceAdmission = options.ResourceAdmission;
        _resourceKind = options.Provider == RuntimeProviderKind.Cpu
            ? RuntimeResourceKind.Cpu
            : RuntimeResourceKind.Accelerator;
        _resourceWaitTimeout = options.ResourceWaitTimeout ?? DefaultResourceWaitTimeout;
        _resourceProbe = options.ResourceProbe;
        _isSessionActive = options.IsSessionActive;
        _clock = options.Clock ?? TimeProvider.System;
        _logger = options.Logger;
        _lastUsedUtcTicks = _clock.GetUtcNow().UtcTicks;
        _supervisor = new RuntimeWorkerSupervisor(
            options.WorkerExecutable,
            CreateWorkerArguments(options),
            options.MaximumWorkerRestarts,
            options.WorkerPriority,
            clock: options.Clock);
        _supervisor.BecameReady += OnWorkerReady;

        if (_resourceProbe is not null || options.IdleCheckInterval is not null)
        {
            var interval = options.IdleCheckInterval ?? DefaultIdleCheckInterval;
            _idleMonitorTask = RunIdleMonitorAsync(interval);
        }
    }

    /// <summary>The engine over a supervisor a test built: the production adapter, a worker of the test's choosing.</summary>
    internal RuntimeWorkerTranscriptionEngine(
        RuntimeWorkerSupervisor supervisor,
        string engineId,
        TimeSpan? startupTimeout = null,
        TimeSpan? transcriptionTimeout = null,
        Func<string?>? language = null,
        IRuntimeResourceAdmission? resourceAdmission = null,
        RuntimeResourceKind resourceKind = RuntimeResourceKind.Cpu,
        TimeSpan? resourceWaitTimeout = null,
        FinalAsrEngine engine = FinalAsrEngine.Parakeet,
        RuntimeProviderKind? provider = null,
        ISystemResourceProbe? resourceProbe = null,
        Func<bool>? isSessionActive = null,
        TimeProvider? clock = null,
        TimeSpan? idleCheckInterval = null,
        IAppLogger? logger = null,
        Func<ITranscriptionEngine?>? cpuFallbackFactory = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineId);
        _supervisor = supervisor;
        _supervisor.BecameReady += OnWorkerReady;
        _language = language ?? (static () => null);
        EngineId = engineId;
        _engine = engine;
        _provider = provider ?? (resourceKind == RuntimeResourceKind.Cpu
            ? RuntimeProviderKind.Cpu
            : RuntimeProviderKind.Vulkan);
        _startupTimeout = startupTimeout ?? TimeSpan.FromSeconds(30);
        _explicitTranscriptionTimeout = transcriptionTimeout;
        _transcriptionTimeout = transcriptionTimeout ?? TimeSpan.FromMinutes(2);
        _resourceAdmission = resourceAdmission;
        _resourceKind = resourceKind;
        _resourceWaitTimeout = resourceWaitTimeout ?? DefaultResourceWaitTimeout;
        _resourceProbe = resourceProbe;
        _isSessionActive = isSessionActive;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _cpuFallbackFactory = cpuFallbackFactory;
        _lastUsedUtcTicks = _clock.GetUtcNow().UtcTicks;

        if (_resourceProbe is not null || idleCheckInterval is not null)
        {
            _idleMonitorTask = RunIdleMonitorAsync(idleCheckInterval ?? DefaultIdleCheckInterval);
        }
    }

    public string EngineId { get; }

    public RuntimeResourceKind ResourceKind => _resourceKind;

    public int? WorkerProcessId => _supervisor.WorkerProcessId;

    /// <summary>A worker of this engine did not come up ready. Raised on whichever thread was starting it.</summary>
    public event Action? WorkerStartFailed
    {
        add => _supervisor.StartFailed += value;
        remove => _supervisor.StartFailed -= value;
    }

    public async Task<RuntimeWorkerResult> StartAsync(CancellationToken cancellationToken = default)
    {
        TouchLastUsed();
        var started = await _supervisor.StartAsync(_startupTimeout, cancellationToken).ConfigureAwait(false);

        // A card with a processor engine behind it: the processor takes over a card that will not start.
        return !started.Succeeded && await TakeOverCardAsync(cancellationToken).ConfigureAwait(false) is not null
            ? new RuntimeWorkerResult(true, RuntimeWorkerState.Ready)
            : started;
    }

    public async Task<RuntimeWorkerResult> StopAsync(CancellationToken cancellationToken = default)
    {
        // A stop does not wait out a load nobody will use.
        CancelPreload();
        return await _supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts loading an engine that was unloaded, beside the recording that will need it (#512).</summary>
    /// <remarks>
    /// THIS IS ALSO HOW THE ENGINE HEARS OF A NEW DICTATION, which may try a dead worker's start once (#666).
    /// NOTHING WAITS FOR THIS AND IT NEVER THROWS. The load has the engine's own lifetime, not the take's, so a cancelled
    /// take leaves it running. It claims no resource: while polish holds the graphics card it does not start at all,
    /// because a load that lost the card could settle on the processor, and the take claims the card before it loads.
    /// </remarks>
    public Task PreloadAsync()
    {
        AllowRestartForNewDictation();
        lock (_preloadLock)
        {
            if (_disposed || !_preload.IsCompleted || IsAcceleratorTaken())
            {
                return _preload;
            }

            TouchLastUsed();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
            _preloadCancellation = cancellation;
            _preload = Task.Run(() => PreloadCoreAsync(cancellation));
            return _preload;
        }
    }

    /// <inheritdoc />
    public Task? Loading
    {
        get
        {
            // A card the processor took over answers from the stand-in, so its state is the one that counts.
            ITranscriptionEngine? standIn;
            lock (_fallbackLock)
            {
                standIn = _fallbackEngine;
            }

            if (standIn is not null)
            {
                return (standIn as IPreloadableTranscriptionEngine)?.Loading;
            }

            // Taken before the state is read, so a start that ends between the two still completes it.
            var next = Volatile.Read(ref _nextReady).Task;
            return _supervisor.State == RuntimeWorkerState.Ready ? null : next;
        }
    }

    /// <inheritdoc />
    FinalAsrEngine? IPreloadableTranscriptionEngine.Model => _engine;

    private void OnWorkerReady() =>
        Interlocked.Exchange(ref _nextReady, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private bool IsAcceleratorTaken() =>
        _resourceKind == RuntimeResourceKind.Accelerator &&
        _resourceAdmission is RuntimeResourceArbiter arbiter &&
        arbiter.ActiveOwners.TryGetValue(RuntimeResourceKind.Accelerator, out var owner) &&
        owner is RuntimeWorkloadKind.LocalPolish or RuntimeWorkloadKind.LocalPolishBackground;

    private async Task PreloadCoreAsync(CancellationTokenSource cancellation)
    {
        try
        {
            // The unload's gate: a press that lands during an unload loads after it, not underneath it.
            await _unloadGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                await _supervisor.PreloadAsync(_startupTimeout, cancellation.Token).ConfigureAwait(false);
                TouchLastUsed();
            }
            finally
            {
                _unloadGate.Release();
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // The take that follows loads the engine itself, and reports what it meets.
        }
        finally
        {
            lock (_preloadLock)
            {
                // No newer preload can have replaced it: one starts only after this task completes.
                _preloadCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private void CancelPreload()
    {
        lock (_preloadLock)
        {
            _preloadCancellation?.Cancel();
        }
    }

    public Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline) => _supervisor.AbortAsync(deadline);

    internal static TimeSpan ComputePieceTimeout(
        TimeSpan audioDuration,
        FinalAsrEngine engine,
        RuntimeProviderKind provider,
        TimeSpan? configuredTimeout = null)
    {
        if (configuredTimeout is { } explicitTimeout)
        {
            return explicitTimeout;
        }

        var secondsPerAudioSecond = engine switch
        {
            FinalAsrEngine.Whisper => provider == RuntimeProviderKind.Cpu ? 4.0 : 1.5,
            FinalAsrEngine.Parakeet => 1.5,

            // Cohere runs well under the length of the audio on a processor too. Ref: #519.
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => 1.5,
        };
        var chunkSeconds = Math.Max(0.0, audioDuration.TotalSeconds);
        var scaledSeconds = Math.Clamp(
            60.0 + (chunkSeconds * secondsPerAudioSecond),
            120.0,
            420.0);
        return TimeSpan.FromSeconds(scaledSeconds);
    }

    internal async Task<bool> CheckIdleUnloadAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _supervisor.WorkerProcessId is null)
        {
            return false;
        }

        var isRecording = Volatile.Read(ref _activeTranscriptions) > 0 ||
            (_isSessionActive?.Invoke() == true);
        if (isRecording)
        {
            TouchLastUsed();
            return false;
        }

        var idle = _clock.GetUtcNow() - new DateTimeOffset(Interlocked.Read(ref _lastUsedUtcTicks), TimeSpan.Zero);
        if (idle < TimeSpan.Zero)
        {
            idle = TimeSpan.Zero;
        }

        SystemResourceSnapshot? snapshot = null;
        if (_resourceProbe is not null)
        {
            try
            {
                snapshot = _resourceProbe.Probe();
            }
            catch
            {
                snapshot = null;
            }
        }

        var holdsGraphicsMemory = _provider != RuntimeProviderKind.Cpu;
        if (ModelUnloadPolicy.Decide(isRecording: false, idle, snapshot, holdsGraphicsMemory) != ModelUnloadDecision.Unload)
        {
            return false;
        }

        await _unloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed ||
                _supervisor.WorkerProcessId is null ||
                Volatile.Read(ref _activeTranscriptions) > 0 ||
                _isSessionActive?.Invoke() == true)
            {
                return false;
            }

            var recheckedIdle = _clock.GetUtcNow() -
                new DateTimeOffset(Interlocked.Read(ref _lastUsedUtcTicks), TimeSpan.Zero);
            if (ModelUnloadPolicy.Decide(isRecording: false, recheckedIdle, snapshot, holdsGraphicsMemory) != ModelUnloadDecision.Unload)
            {
                return false;
            }

            var stopped = await _supervisor.StopAsync(cancellationToken).ConfigureAwait(false);
            if (stopped.Succeeded &&
                snapshot is { IsAvailable: true } &&
                snapshot.AvailablePhysicalMemoryBytes < ModelUnloadPolicy.MemoryPressureBytes)
            {
                _logger?.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    AppEventCode.ResourcePressureDetected));
            }

            return stopped.Succeeded;
        }
        finally
        {
            _unloadGate.Release();
        }
    }

    private void TouchLastUsed() =>
        Interlocked.Exchange(ref _lastUsedUtcTicks, _clock.GetUtcNow().UtcTicks);

    private async Task RunIdleMonitorAsync(TimeSpan interval)
    {
        try
        {
            while (!_lifetimeCancellation.IsCancellationRequested)
            {
                await Task.Delay(interval, _clock, _lifetimeCancellation.Token).ConfigureAwait(false);
                try
                {
                    await CheckIdleUnloadAsync(_lifetimeCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Never allow idle unload background tick failure to fault the host runtime.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task<Transcript> TranscribeAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default) =>
        TranscribeOrTakeOverAsync(audio, acquireForegroundResources: true, cancellationToken);

    public Task<Transcript> TranscribePreAdmittedBackgroundAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default) =>
        TranscribeOrTakeOverAsync(audio, acquireForegroundResources: false, cancellationToken);

    /// <summary>A take on a Vulkan card that fails is made again on the processor, where one is attached.</summary>
    private async Task<Transcript> TranscribeOrTakeOverAsync(
        CapturedAudio audio,
        bool acquireForegroundResources,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _takesStarted);
        if (CardAlreadyTakenOver)
        {
            return await TakeOverTakeAsync(
                audio,
                TranscriptionFallbackReason.PrimaryWorkerRestartFailed,
                acquireForegroundResources,
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // No quiet second worker on a card: its failure has to be seen, so the processor takes over.
            return await TranscribeCoreAsync(audio, acquireForegroundResources, allowInternalRestart: !CanTakeOverCard, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            _provider == RuntimeProviderKind.Vulkan && CanFallback(exception, cancellationToken))
        {
            return await TakeOverTakeAsync(
                audio,
                TranscriptionFallbackReason.PrimaryWorkerRestartFailed,
                acquireForegroundResources,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How many takes this engine has been asked for, so a timing run can tell one ran beside it.</summary>
    public long TakesStarted => Interlocked.Read(ref _takesStarted);

    private async Task<Transcript> TranscribeCoreAsync(
        CapturedAudio audio,
        bool acquireForegroundResources,
        bool allowInternalRestart,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (audio.Outcome == AudioCaptureOutcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (audio.SampleRate != RequiredSampleRate || audio.Channels != 1)
        {
            throw Failure(AppErrorCode.AudioFormatUnsupported, canRetry: false);
        }

        if (audio.Samples.IsEmpty)
        {
            return new Transcript(audio.SessionId, string.Empty, EngineId, []);
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        var effectiveCancellationToken = linkedCancellation.Token;

        var mapName = $"EnviousWispr.Audio.{Guid.NewGuid():N}";
        var byteLength = checked((long)audio.Samples.Length * sizeof(float));
        using var map = MemoryMappedFile.CreateNew(
            mapName,
            byteLength,
            MemoryMappedFileAccess.ReadWrite);
        using (var view = map.CreateViewStream(0, byteLength, MemoryMappedFileAccess.Write))
        {
            view.Write(MemoryMarshal.AsBytes(audio.Samples.Span));
        }

        var request = new RuntimeWorkerTranscriptionRequest(
            audio.SessionId.Value,
            mapName,
            audio.Samples.Length,
            // READ NOW, AT THE TAKE, not when the worker was built: the setting as it stands. A second reading of
            // one piece brings its own (#598).
            audio.Language ?? _language(),
            audio.WantsWordTimes,
            audio.ClearVoiceOnly);

        // Dictation-first front door: foreground takes acquire FinalAsr (which preempts background
        // work). Pre-admitted background callers (e.g. EnviousMeet final pass) already hold a
        // LocalPolishBackground lease and must not claim FinalAsr or self-preempt.
        IAsyncDisposable? resourceLease = null;
        IAsyncDisposable? cpuFallbackLease = null;
        RuntimeWorkerResponse? response;
        var took = TimeSpan.Zero;
        var warm = false;
        var audioDuration = TimeSpan.FromSeconds(audio.Samples.Length / (double)RequiredSampleRate);
        var requestTimeout = ComputePieceTimeout(
            audioDuration,
            _engine,
            _provider,
            _explicitTranscriptionTimeout);
        Interlocked.Increment(ref _activeTranscriptions);
        TouchLastUsed();
        try
        {
            if (acquireForegroundResources && _resourceAdmission is not null)
            {
                var acquired = await _resourceAdmission.AcquireAsync(
                    _resourceKind,
                    RuntimeWorkloadKind.FinalAsr,
                    _resourceWaitTimeout,
                    effectiveCancellationToken).ConfigureAwait(false);
                if (acquired.Succeeded)
                {
                    resourceLease = acquired.Lease;
                }

                if (_resourceKind == RuntimeResourceKind.Accelerator)
                {
                    // GPU workers build an internal CPU fallback when accelerator load or inference fails,
                    // so reserve Cpu as well in fixed Accelerator -> Cpu order to block CPU-bound limbs.
                    var cpuAcquired = await _resourceAdmission.AcquireAsync(
                        RuntimeResourceKind.Cpu,
                        RuntimeWorkloadKind.FinalAsr,
                        _resourceWaitTimeout,
                        effectiveCancellationToken).ConfigureAwait(false);
                    if (cpuAcquired.Succeeded)
                    {
                        cpuFallbackLease = cpuAcquired.Lease;
                    }
                }
            }

            var generation = _supervisor.CurrentWorkerGeneration;
            var running = _supervisor.WorkerProcessId is not null;
            var started = Stopwatch.GetTimestamp();
            response = await _supervisor.TranscribeAsync(
                request,
                requestTimeout,
                allowInternalRestart,
                effectiveCancellationToken).ConfigureAwait(false);
            took = Stopwatch.GetElapsedTime(started);

            // Warm: the worker was up before this take, was not replaced during it, and has answered before.
            // A take the speech check answered never reached the engine, so it warms nothing.
            warm = response?.Transcript?.NoSpeechScore is null &&
                running && generation == _supervisor.CurrentWorkerGeneration &&
                Interlocked.Exchange(ref _timedGeneration, generation) == generation;
            if (response is null && !allowInternalRestart)
            {
                throw Failure(AppErrorCode.RuntimeWorkerFailed);
            }

            if (response is null)
            {
                var recovery = await _supervisor.EnsureHealthyAsync(
                    _startupTimeout,
                    effectiveCancellationToken).ConfigureAwait(false);
                if (!recovery.Succeeded)
                {
                    throw Failure(AppErrorCode.RuntimeWorkerFailed);
                }

                response = await _supervisor.TranscribeAsync(
                    request,
                    requestTimeout,
                    effectiveCancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            TouchLastUsed();
            Interlocked.Decrement(ref _activeTranscriptions);
            if (cpuFallbackLease is not null)
            {
                await cpuFallbackLease.DisposeAsync().ConfigureAwait(false);
            }

            if (resourceLease is not null)
            {
                await resourceLease.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (response?.Status != "complete" || response.Transcript is null)
        {
            throw new TranscriptionEngineException(
                response?.Error ?? new AppError(
                    AppErrorCode.TranscriptionFailed,
                    AppErrorStage.FinalAsr,
                    CanRetry: true));
        }

        var transcript = response.Transcript;
        if (transcript.SessionId != audio.SessionId.Value)
        {
            throw Failure(AppErrorCode.TranscriptionFailed);
        }

        if (transcript.CutShort)
        {
            // Counted, never shown: the text is delivered as it is, and nothing about it is recorded.
            _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.TranscriptionCutShort));
        }

        LogSpeechCheck(transcript, audioDuration, audio.ClearVoiceOnly);

        // A take no engine ran on says nothing about how fast the card is.
        if (_provider != RuntimeProviderKind.Cpu && transcript.NoSpeechScore is null)
        {
            try
            {
                GraphicsTakeCompleted?.Invoke(new GraphicsTake(took, audioDuration, warm));
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // The words are on their way back: whatever a listener does, they arrive.
                _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.GraphicsMemoryCheckFailed));
            }
        }

        return new Transcript(
            audio.SessionId,
            transcript.Text,
            transcript.EngineId,
            transcript.TokenTimings,
            transcript.UsedFallback,
            transcript.DegradedError,
            transcript.DetectedLanguage,
            transcript.RecognitionLanguage,
            transcript.DetectedLanguageConfidence,
            transcript.CutShort,
            NobodySpoke: transcript.NoSpeechScore is not null);
    }

    // THE APP KEEPS THE LOG, so the worker reports and this writes: each take judged empty, each quiet ending
    // left out (#609), and once when the check is not there at all (#552).
    private void LogSpeechCheck(RuntimeWorkerTranscript transcript, TimeSpan audioDuration, bool quietEnding)
    {
        if (transcript.SpeechCheckOff && Interlocked.Exchange(ref _speechCheckOffLogged, 1) == 0)
        {
            _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.SpeechCheckUnavailable));
        }

        if (transcript.NoSpeechScore is { } score)
        {
            _logger?.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                quietEnding ? AppEventCode.SpeechCheckLeftOutQuietEnding : AppEventCode.SpeechCheckHeardNothing,
                SpeechCheck: new SpeechCheckDiagnostic(
                    (int)Math.Min(audioDuration.TotalMilliseconds, SpeechCheckDiagnostic.MaximumAudioMilliseconds),
                    (int)Math.Clamp(Math.Round(score * 100), 0, 100))));
        }
    }

    /// <summary>What each take is told: the live language preference, or the load-time fallback.</summary>
    internal static Func<string?> LanguageFor(RuntimeWorkerTranscriptionOptions options) =>
        options.CurrentLanguage ?? (() => options.Language);

    private static string[] CreateWorkerArguments(RuntimeWorkerTranscriptionOptions options)
    {
        var arguments = new List<string>
        {
            "--asr-engine",
            options.Engine.ToString(),
            "--asr-model-directory",
            Path.GetFullPath(options.ModelDirectory),
            "--asr-provider",
            options.Provider.ToString(),
            "--asr-model-pack",
            options.ModelPack.ToString(),
            "--asr-intra-op-threads",
            options.IntraOpThreads.ToString(CultureInfo.InvariantCulture),
            "--asr-inter-op-threads",
            options.InterOpThreads.ToString(CultureInfo.InvariantCulture),
            "--asr-maximum-tokens-per-step",
            options.MaximumTokensPerStep.ToString(CultureInfo.InvariantCulture),
            "--asr-cpu-fallback-threads",
            options.CpuFallbackThreads.ToString(CultureInfo.InvariantCulture),
        };
        if (options.Engine == FinalAsrEngine.Whisper)
        {
            arguments.Add("--asr-whisper-model-pack");
            arguments.Add(options.WhisperPack.ToString());
            arguments.Add("--asr-whisper-language");
            arguments.Add(string.IsNullOrWhiteSpace(options.Language) ? "auto" : options.Language);
        }
        else if (!options.AllowFullPrecisionFallback)
        {
            arguments.Add("--asr-disable-fp32-fallback");
        }

        return arguments.ToArray();
    }

    private static void Validate(RuntimeWorkerTranscriptionOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.WorkerExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.IntraOpThreads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.InterOpThreads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumTokensPerStep, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CpuFallbackThreads, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaximumWorkerRestarts);
        if (options.StartupTimeout is { } startupTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(startupTimeout, TimeSpan.Zero);
        }

        if (options.TranscriptionTimeout is { } transcriptionTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(transcriptionTimeout, TimeSpan.Zero);
        }

        if (options.IdleCheckInterval is { } idleCheckInterval)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleCheckInterval, TimeSpan.Zero);
        }
    }

    private static TranscriptionEngineException Failure(
        AppErrorCode code,
        bool canRetry = true) => new(
        new AppError(code, AppErrorStage.FinalAsr, canRetry));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        Task preload;
        lock (_preloadLock)
        {
            _disposed = true;
            preload = _preload;
        }

        // Cancels a preload in flight too, so the disposal below does not wait out its load.
        _lifetimeCancellation.Cancel();
        await preload.ConfigureAwait(false);
        if (_idleMonitorTask is not null)
        {
            await _idleMonitorTask.ConfigureAwait(false);
        }

        await _supervisor.DisposeAsync().ConfigureAwait(false);
        await DisposeSalvageFallbackAsync().ConfigureAwait(false);
        _unloadGate.Dispose();
        _lifetimeCancellation.Dispose();
        GC.SuppressFinalize(this);
    }
}
