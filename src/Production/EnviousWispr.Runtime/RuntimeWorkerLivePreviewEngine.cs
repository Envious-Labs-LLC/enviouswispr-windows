using System.Diagnostics;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Services.Runtime;

public sealed class RuntimeWorkerLivePreviewEngine : IAbortableLivePreviewEngine, IRuntimeResourceScoped
{
    private readonly Func<IWorkerTranscriptionRuntime>? _replacement;
    private readonly RuntimeResourceArbiter? _resourceArbiter;
    private readonly RuntimeResourceKind _resource;
    private readonly TimeSpan _resourceTimeout;
    private readonly bool _keepWarmBetweenTakes;
    private IWorkerTranscriptionRuntime _engine;
    private IAsyncDisposable? _resourceLease;
    private Task? _inFlight;
    private bool _startSucceeded;
    private bool _retired;
    private bool _disposed;

    public RuntimeResourceKind ResourceKind => _resource;

    public RuntimeWorkerLivePreviewEngine(
        RuntimeWorkerTranscriptionOptions options,
        RuntimeResourceArbiter resourceArbiter,
        TimeSpan? resourceTimeout = null)
        : this(
            CreateRuntime(options),
            // A preview on the card holds no lease there. A finished piece of a long take waits two seconds for
            // a lease before it runs, and a release inside that wait made the text up to two seconds late (#557).
            options.Provider == RuntimeProviderKind.Cpu ? resourceArbiter : null,
            options.Provider == RuntimeProviderKind.Cpu
                ? RuntimeResourceKind.Cpu
                : RuntimeResourceKind.Accelerator,
            resourceTimeout,
            () => CreateRuntime(options),
            // On the card too: stopping a card worker at the release took 0.6 to 0.8 seconds before the
            // final text, and the next take started it again. Ref: #557.
            keepWarmBetweenTakes: true)
    {
    }

    /// <param name="resourceArbiter">Null for a preview that holds no lease, so nothing waits for it.</param>
    /// <param name="replacement">Builds a fresh runtime after an abort retired the one in use; null leaves the engine unable to start again after an abort.</param>
    /// <param name="keepWarmBetweenTakes">Keeps the underlying worker resident across takes while releasing the resource arbiter lease cleanly before Final ASR; respects ModelUnloadPolicy idle/pressure unload.</param>
    internal RuntimeWorkerLivePreviewEngine(
        IWorkerTranscriptionRuntime engine,
        RuntimeResourceArbiter? resourceArbiter,
        RuntimeResourceKind resource,
        TimeSpan? resourceTimeout = null,
        Func<IWorkerTranscriptionRuntime>? replacement = null,
        bool keepWarmBetweenTakes = false)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _replacement = replacement;
        _resourceArbiter = resourceArbiter;
        _resource = resource;
        _resourceTimeout = resourceTimeout ?? TimeSpan.Zero;
        _keepWarmBetweenTakes = keepWarmBetweenTakes;
        Watch(engine);
    }

    /// <summary>A preview worker did not come up ready, the first one or any replacement.</summary>
    public event Action? WorkerStartFailed;

    private void Watch(IWorkerTranscriptionRuntime runtime)
    {
        if (runtime is RuntimeWorkerTranscriptionEngine worker)
        {
            worker.WorkerStartFailed += () => WorkerStartFailed?.Invoke();
        }
    }

    internal bool KeepsWarmBetweenTakes => _keepWarmBetweenTakes;

    internal bool TakesALease => _resourceArbiter is not null;

    /// <summary>The runtime in use; after an observed abort, the replacement the next start built.</summary>
    internal IWorkerTranscriptionRuntime Runtime => _engine;

    public string EngineId => _engine.EngineId;

    /// <summary>The preview's worker while one is alive, so its memory counts as the app's own.</summary>
    public int? WorkerProcessId => _engine.WorkerProcessId;

    public async Task<RuntimeWorkerResult> StartAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_resourceLease is not null)
        {
            return new RuntimeWorkerResult(true, RuntimeWorkerState.Ready);
        }

        // AN ABORTED RUNTIME IS TERMINAL, AND THE PREVIEW IS NOT. The supervisor an abort ended
        // refuses every start after, by design; the next recording's preview needs a runtime of its
        // own, so the retired one is let go of - disposed, its process already seen gone - and a
        // fresh one built in its place. Without a way to build one, the start is refused as the
        // supervisor would refuse it.
        if (_retired)
        {
            if (_replacement is null)
            {
                return new RuntimeWorkerResult(
                    false,
                    RuntimeWorkerState.Aborted,
                    new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: false));
            }

            var retired = _engine;
            _engine = _replacement();
            Watch(_engine);
            _retired = false;
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        // The lease also says this preview is started, so one that holds nothing keeps a stand-in.
        var lease = NothingHeld.Instance;
        if (_resourceArbiter is not null)
        {
            var acquired = await _resourceArbiter.AcquireAsync(
                _resource,
                RuntimeWorkloadKind.LivePreview,
                _resourceTimeout,
                cancellationToken).ConfigureAwait(false);
            if (!acquired.Succeeded)
            {
                return new RuntimeWorkerResult(
                    false,
                    RuntimeWorkerState.Faulted,
                    acquired.Error);
            }

            lease = acquired.Lease!;
        }

        _startSucceeded = false;
        _resourceLease = lease;
        try
        {
            var started = await _engine.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!started.Succeeded)
            {
                await ReleaseResourceIfWorkerGoneAsync().ConfigureAwait(false);
            }
            else
            {
                _startSucceeded = true;
            }

            return started;
        }
        catch
        {
            // A START CANCELLED HALF-WAY MAY HAVE LEFT A WORKER RUNNING, on the resource this lease
            // stands for; the stop the preview controller issues next takes it down and lets go.
            await ReleaseResourceIfWorkerGoneAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Records a pass that outlives the caller's cancel, and observes a failure nobody awaits.</summary>
    private Task<Transcript> LeftRunning(Task<Transcript> pass)
    {
        _inFlight = pass;
        _ = pass.ContinueWith(
            static finished => _ = finished.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return pass;
    }

    /// <summary>Lets go of the resource only when no worker of this engine is alive to be on it.</summary>
    private async Task ReleaseResourceIfWorkerGoneAsync()
    {
        if (_engine.WorkerProcessId is null)
        {
            await ReleaseResourceAsync().ConfigureAwait(false);
        }
    }

    public async Task<LivePreviewUpdate> PreviewAsync(
        AudioSnapshot snapshot,
        long sequence,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (_resourceLease is null)
        {
            return Failure(snapshot, sequence, AppErrorCode.RuntimeResourceBusy);
        }

        try
        {
            // One pass at a time: a pass the last recording walked away from finishes first.
            if (_inFlight is { IsCompleted: false } abandoned)
            {
                await abandoned.WaitAsync(cancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var audio = new CapturedAudio(
                snapshot.SessionId,
                snapshot.Samples,
                snapshot.SampleRate,
                snapshot.Channels);
            // A KEY RELEASE DOES NOT WAIT FOR A PASS (#497). A worker that stays warm is left to finish:
            // the caller's cancel ends the wait at once and never reaches the request.
            var transcript = _keepWarmBetweenTakes
                ? await LeftRunning(_engine.TranscribeAsync(audio, CancellationToken.None))
                    .WaitAsync(cancellationToken).ConfigureAwait(false)
                : await _engine.TranscribeAsync(audio, cancellationToken).ConfigureAwait(false);
            return new LivePreviewUpdate(
                snapshot.SessionId.Value,
                sequence,
                Succeeded: true,
                LivePreviewTextBound.Apply(transcript.Text),
                transcript.DetectedLanguage,
                RecognitionLanguage: transcript.RecognitionLanguage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TranscriptionEngineException exception)
        {
            return new LivePreviewUpdate(
                snapshot.SessionId.Value,
                sequence,
                Succeeded: false,
                string.Empty,
                Error: exception.Error);
        }
    }

    public async Task<RuntimeWorkerResult> StopAsync(
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return new RuntimeWorkerResult(true, RuntimeWorkerState.Disposed);
        }

        // Keep the live preview worker warm between dictations, so the release does not wait for the
        // worker teardown and the next take avoids a cold spawn.
        // Always release the arbiter lease before Final ASR; idle/memory-pressure unload is handled
        // via ModelUnloadPolicy inside the runtime engine.
        if (_keepWarmBetweenTakes &&
            _startSucceeded &&
            !_retired &&
            _engine.WorkerProcessId is not null)
        {
            await ReleaseResourceAsync().ConfigureAwait(false);
            return new RuntimeWorkerResult(true, RuntimeWorkerState.Ready);
        }

        // THE RESOURCE FOLLOWS THE WORKER. A stop that could not see the worker go reports so, and
        // the lease stays with the preview until one that does - or an abort - sees it.
        var stopped = await _engine.StopAsync(cancellationToken).ConfigureAwait(false);
        if (stopped.Succeeded || _engine.WorkerProcessId is null)
        {
            _startSucceeded = false;
            await ReleaseResourceAsync().ConfigureAwait(false);
        }

        return stopped;
    }

    /// <summary>Kills the preview's worker - for a release its stop refused, or a shutdown; terminal. The resource it held is let go of only once the worker is seen gone.</summary>
    /// <remarks>
    /// THE RESOURCE FOLLOWS THE WORKER, NOT THE CALL. A worker whose exit was not observed may still
    /// be on the accelerator or the CPU the lease stands for; handing that to the final engine would
    /// put two workers on it. So the lease is released on an observed exit (or when there was no
    /// worker), and kept - with the generation that still owns the process - otherwise.
    /// </remarks>
    public async Task<RuntimeWorkerAbortResult> AbortAsync(TimeSpan deadline)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        var result = await _engine.AbortAsync(deadline).ConfigureAwait(false);
        _retired = true;
        _startSucceeded = false;
        if (result.Outcome is RuntimeWorkerAbortOutcome.Exited or RuntimeWorkerAbortOutcome.NoWorker)
        {
            await ReleaseResourceAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            // A pass left running would make the stop below wait for it; shutdown does not.
            if (_inFlight is { IsCompleted: false })
            {
                await _engine.AbortAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }

            // STOPPED BEFORE DISPOSED, so the disposal has a word on whether the worker went; the
            // lease is let go of only on that word.
            var stopped = await _engine.StopAsync().ConfigureAwait(false);
            await _engine.DisposeAsync().ConfigureAwait(false);
            if (stopped.Succeeded || _engine.WorkerProcessId is null)
            {
                await ReleaseResourceAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _disposed = true;
            GC.SuppressFinalize(this);
        }
    }

    private sealed class NothingHeld : IAsyncDisposable
    {
        public static readonly IAsyncDisposable Instance = new NothingHeld();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async ValueTask ReleaseResourceAsync()
    {
        var lease = Interlocked.Exchange(ref _resourceLease, null);
        if (lease is not null)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static LivePreviewUpdate Failure(
        AudioSnapshot snapshot,
        long sequence,
        AppErrorCode code) => new(
        snapshot.SessionId.Value,
        sequence,
        Succeeded: false,
        string.Empty,
        Error: new AppError(code, AppErrorStage.RuntimeResource, CanRetry: true));

    private static RuntimeWorkerTranscriptionEngine CreateRuntime(
        RuntimeWorkerTranscriptionOptions options) =>
        new(NormalizePreviewOptions(options));

    internal static RuntimeWorkerTranscriptionOptions NormalizePreviewOptions(
        RuntimeWorkerTranscriptionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Engine == Core.Settings.FinalAsrEngine.Whisper)
        {
            if (options.WhisperPack != WhisperModelPack.PreviewSmall)
            {
                throw new ArgumentException(
                    "Whisper live preview requires the dedicated small Whisper model pack.",
                    nameof(options));
            }

            return options with
            {
                WorkerPriority = ProcessPriorityClass.BelowNormal,
                MaximumWorkerRestarts = 0,
                // LivePreviewEngine already holds _resourceLease for the session; clearing
                // ResourceAdmission prevents the inner engine from re-acquiring and self-deadlocking.
                ResourceAdmission = null,
            };
        }

        if (options.Engine == Core.Settings.FinalAsrEngine.Parakeet)
        {
            if (options.Provider != RuntimeProviderKind.Cpu ||
                options.ModelPack != ParakeetModelPack.Quantized)
            {
                throw new ArgumentException(
                    "Parakeet live preview requires the quantized INT8 model pack on the CPU.",
                    nameof(options));
            }

            return options with
            {
                WorkerPriority = ProcessPriorityClass.BelowNormal,
                MaximumWorkerRestarts = 0,
                AllowFullPrecisionFallback = false,
                ResourceAdmission = null,
            };
        }

        throw new ArgumentException(
            "Live preview requires either the Parakeet quantized CPU model pack or the small Whisper model pack.",
            nameof(options));
    }
}
