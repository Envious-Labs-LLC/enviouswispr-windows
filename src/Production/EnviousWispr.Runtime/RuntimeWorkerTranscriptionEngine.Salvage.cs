using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Services.Runtime;

public sealed partial class RuntimeWorkerTranscriptionEngine
{
    private readonly object _fallbackLock = new();
    private readonly SemaphoreSlim _fallbackGate = new(1, 1);
    private Func<ITranscriptionEngine?>? _cpuFallbackFactory;
    private ITranscriptionEngine? _fallbackEngine;
    private CancellationTokenSource? _fallbackAbortCts;

    /// <summary>Gets the current monotonic worker generation token observed by the supervisor.</summary>
    public long CurrentWorkerGeneration => _supervisor.CurrentWorkerGeneration;

    /// <summary>Raised when the owned worker process exits or breaks IPC unexpectedly.</summary>
    public event EventHandler<WorkerExitedEvent>? WorkerExited
    {
        add => _supervisor.WorkerExited += value;
        remove => _supervisor.WorkerExited -= value;
    }

    /// <summary>Attaches a lazy CPU fallback engine factory for when active GPU recovery fails or repeats.</summary>
    public RuntimeWorkerTranscriptionEngine WithCpuFallbackFactory(Func<ITranscriptionEngine?>? factory)
    {
        lock (_fallbackLock)
        {
            _cpuFallbackFactory = factory;
        }

        return this;
    }

    // A card the processor took over answers from the stand-in, whose own worker may be the dead one (#666).
    private void AllowRestartForNewDictation()
    {
        _supervisor.AllowRestartForNewDictation();
        ITranscriptionEngine? standIn;
        lock (_fallbackLock)
        {
            standIn = _fallbackEngine;
        }

        (standIn as RuntimeWorkerTranscriptionEngine)?.AllowRestartForNewDictation();
    }

    private bool CardAlreadyTakenOver
    {
        get
        {
            lock (_fallbackLock)
            {
                return _provider == RuntimeProviderKind.Vulkan && _fallbackEngine is not null;
            }
        }
    }

    private bool CanTakeOverCard
    {
        get
        {
            lock (_fallbackLock)
            {
                return _provider == RuntimeProviderKind.Vulkan &&
                    (_cpuFallbackFactory is not null || _fallbackEngine is not null);
            }
        }
    }

    private async Task<ITranscriptionEngine?> TakeOverCardAsync(CancellationToken cancellationToken) =>
        _provider == RuntimeProviderKind.Vulkan
            ? await GetOrCreateFallbackEngineAsync(cancellationToken).ConfigureAwait(false)
            : null;

    /// <inheritdoc />
    public bool IsRetryableWorkerDeath(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is OperationCanceledException)
        {
            return false;
        }

        if (exception is TranscriptionEngineException engineException)
        {
            return engineException.Error.Code is AppErrorCode.RuntimeWorkerFailed
                or AppErrorCode.RuntimeProviderUnavailable
                or AppErrorCode.RuntimeProviderIncompatible
                or AppErrorCode.TranscriptionFailed
                or AppErrorCode.TranscriptionPreprocessorFailed
                or AppErrorCode.TranscriptionEncoderFailed
                or AppErrorCode.TranscriptionDecoderFailed;
        }

        return exception is IOException;
    }

    /// <summary>
    /// Executes a single transcription attempt without silently spending an internal restart so in-session
    /// salvage can freeze audio, update the UI calmly, and fence the recovery attempt.
    /// </summary>
    public Task<Transcript> TranscribeSingleAttemptAsync(
        CapturedAudio audio,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _takesStarted);
        if (CardAlreadyTakenOver)
        {
            return TranscribeFallbackAsync(audio, TranscriptionFallbackReason.PrimaryWorkerRestartFailed, cancellationToken);
        }

        return TranscribeCoreAsync(
            audio,
            acquireForegroundResources: true,
            allowInternalRestart: false,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<WorkerRecoveryResult> TryRecoverWorkerAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        CanTakeOverCard
            ? Task.FromResult(new WorkerRecoveryResult(WorkerRecoveryOutcome.NotSupported, CurrentWorkerGeneration))
            : _supervisor.TryRecoverWorkerAsync(timeout, cancellationToken);

    /// <inheritdoc />
    public async Task AbortRecoveryAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? fallbackAbort;
        ITranscriptionEngine? fallbackEngine;
        lock (_fallbackLock)
        {
            fallbackAbort = _fallbackAbortCts;
            fallbackEngine = _fallbackEngine;
        }

        if (fallbackAbort is not null)
        {
            try
            {
                fallbackAbort.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Fallback already completed before abort landed.
            }
        }

        await _supervisor.AbortRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (fallbackEngine is IRuntimeWorkerLifecycle fallbackLifecycle)
        {
            await fallbackLifecycle.AbortRecoveryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public string FallbackEngineId
    {
        get
        {
            lock (_fallbackLock)
            {
                return _fallbackEngine?.EngineId ?? $"{EngineId}:cpu-fallback";
            }
        }
    }

    /// <inheritdoc />
    public bool CanFallback(Exception failure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (_disposed || cancellationToken.IsCancellationRequested || failure is OperationCanceledException)
        {
            return false;
        }

        if (failure is TranscriptionEngineException { Error.Code: AppErrorCode.TranscriptionInputTooShort })
        {
            return false;
        }

        lock (_fallbackLock)
        {
            if (_cpuFallbackFactory is null && _fallbackEngine is null)
            {
                return false;
            }
        }

        return IsRetryableWorkerDeath(failure);
    }

    /// <inheritdoc />
    public Task<Transcript> TranscribeFallbackAsync(
        CapturedAudio audio,
        TranscriptionFallbackReason reason,
        CancellationToken cancellationToken = default) =>
        TakeOverTakeAsync(audio, reason, acquireForegroundResources: true, cancellationToken);

    /// <summary>
    /// The take on the processor. A meeting's background take stays one: asking for the foreground would
    /// cancel the very meeting that is waiting for it.
    /// </summary>
    private async Task<Transcript> TakeOverTakeAsync(
        CapturedAudio audio,
        TranscriptionFallbackReason reason,
        bool acquireForegroundResources,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var engine = await GetOrCreateFallbackEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            throw new TranscriptionEngineException(
                new AppError(AppErrorCode.RuntimeProviderUnavailable, AppErrorStage.RuntimeWorker, CanRetry: false));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        lock (_fallbackLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _fallbackAbortCts = linked;
        }

        try
        {
            var transcript = !acquireForegroundResources && engine is IBackgroundTranscriptionEngine background
                ? await background.TranscribePreAdmittedBackgroundAsync(audio, linked.Token).ConfigureAwait(false)
                : await engine.TranscribeAsync(audio, linked.Token).ConfigureAwait(false);
            var degradedCode = reason == TranscriptionFallbackReason.PrimaryWorkerRestartFailed
                ? AppErrorCode.RuntimeProviderUnavailable
                : AppErrorCode.RuntimeWorkerFailed;
            return transcript with
            {
                UsedFallback = true,
                DegradedError = transcript.DegradedError ?? new AppError(degradedCode, AppErrorStage.RuntimeWorker, CanRetry: true),
            };
        }
        finally
        {
            lock (_fallbackLock)
            {
                if (ReferenceEquals(_fallbackAbortCts, linked))
                {
                    _fallbackAbortCts = null;
                }
            }
        }
    }

    private async Task<ITranscriptionEngine?> GetOrCreateFallbackEngineAsync(CancellationToken cancellationToken)
    {
        lock (_fallbackLock)
        {
            if (_fallbackEngine is not null)
            {
                return _fallbackEngine;
            }
        }

        await _fallbackGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ITranscriptionEngine? existing;
            Func<ITranscriptionEngine?>? factory;
            lock (_fallbackLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                existing = _fallbackEngine;
                factory = _cpuFallbackFactory;
            }

            if (existing is not null)
            {
                return existing;
            }

            var created = factory?.Invoke();
            if (created is null)
            {
                return null;
            }

            lock (_fallbackLock)
            {
                if (_disposed)
                {
                    _ = Task.Run(
                        async () => await DisposeEngineSafeAsync(created).ConfigureAwait(false),
                        CancellationToken.None);
                    return null;
                }

                _fallbackEngine = created;
                return created;
            }
        }
        finally
        {
            _fallbackGate.Release();
        }
    }

    private async ValueTask DisposeSalvageFallbackAsync()
    {
        ITranscriptionEngine? engine;
        CancellationTokenSource? fallbackAbort;
        lock (_fallbackLock)
        {
            fallbackAbort = _fallbackAbortCts;
            engine = _fallbackEngine;
            _fallbackEngine = null;
            _cpuFallbackFactory = null;
        }

        if (fallbackAbort is not null)
        {
            try
            {
                fallbackAbort.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        await DisposeEngineSafeAsync(engine).ConfigureAwait(false);
        _fallbackGate.Dispose();
    }

    private static async ValueTask DisposeEngineSafeAsync(ITranscriptionEngine? engine)
    {
        switch (engine)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }
}
