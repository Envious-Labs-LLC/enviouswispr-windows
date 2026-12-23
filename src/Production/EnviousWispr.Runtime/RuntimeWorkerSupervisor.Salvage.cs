using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;
using System.Diagnostics;

namespace EnviousWispr.Services.Runtime;

public sealed partial class RuntimeWorkerSupervisor
{
    private long _generationSequence;
    private CancellationTokenSource? _recoveryCts;
    private bool _recoveryAborted;

    /// <summary>Monotonically increasing worker generation token incremented on every spawn and recovery abort.</summary>
    public long CurrentWorkerGeneration => Volatile.Read(ref _generationSequence);

    /// <summary>Raised when an active worker process exits or breaks its IPC channel unexpectedly.</summary>
    public event EventHandler<WorkerExitedEvent>? WorkerExited;

    /// <summary>Attempts one bounded worker restart/recovery within <paramref name="timeout"/> without bypassing crash-loop limits.</summary>
    public async Task<WorkerRecoveryResult> TryRecoverWorkerAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new WorkerRecoveryResult(WorkerRecoveryOutcome.Cancelled, CurrentWorkerGeneration);
        }

        var boundedTimeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(15);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_lifecycle)
        {
            if (_disposed || _aborted)
            {
                return new WorkerRecoveryResult(
                    WorkerRecoveryOutcome.Failed,
                    CurrentWorkerGeneration,
                    new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: false));
            }

            _recoveryAborted = false;
            _recoveryCts = linked;
        }

        try
        {
            var result = await EnsureHealthyAsync(boundedTimeout, linked.Token).ConfigureAwait(false);
            if (WasRecoveryCancelled(cancellationToken))
            {
                return new WorkerRecoveryResult(WorkerRecoveryOutcome.Cancelled, CurrentWorkerGeneration);
            }

            return result.Succeeded
                ? new WorkerRecoveryResult(WorkerRecoveryOutcome.Recovered, CurrentWorkerGeneration)
                : new WorkerRecoveryResult(
                    WorkerRecoveryOutcome.Failed,
                    CurrentWorkerGeneration,
                    result.Error ?? new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        }
        catch (OperationCanceledException) when (WasRecoveryCancelled(cancellationToken))
        {
            return new WorkerRecoveryResult(WorkerRecoveryOutcome.Cancelled, CurrentWorkerGeneration);
        }
        catch (OperationCanceledException)
        {
            return new WorkerRecoveryResult(
                WorkerRecoveryOutcome.Failed,
                CurrentWorkerGeneration,
                new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        }
        finally
        {
            lock (_lifecycle)
            {
                if (ReferenceEquals(_recoveryCts, linked))
                {
                    _recoveryCts = null;
                }
            }
        }
    }

    /// <summary>Cancels any retrying worker recovery attempt and kills any in-flight retrying worker without permanently poisoning future takes.</summary>
    public async Task AbortRecoveryAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? inFlight;
        bool stopNeeded;
        lock (_lifecycle)
        {
            inFlight = _recoveryCts;
            stopNeeded = inFlight is not null || State is RuntimeWorkerState.Starting or RuntimeWorkerState.Faulted;
            if (!stopNeeded)
            {
                return;
            }

            _recoveryAborted = true;
            _generation?.MarkExpectedShutdown();
            Interlocked.Increment(ref _generationSequence);
        }

        if (inFlight is not null)
        {
            try
            {
                inFlight.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Recovery finished racing the abort.
            }
        }

        using var stopWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stopWait.CancelAfter(TimeSpan.FromSeconds(2));
        var acquired = false;
        try
        {
            await _gate.WaitAsync(stopWait.Token).ConfigureAwait(false);
            acquired = true;
            if (!_disposed && !_aborted)
            {
                Volatile.Read(ref _generation)?.MarkExpectedShutdown();
                var stopped = await StopCoreAsync().ConfigureAwait(false);
                State = stopped ? RuntimeWorkerState.Stopped : RuntimeWorkerState.Faulted;
            }
        }
        catch (OperationCanceledException)
        {
            // Force-kill the active process if the gate is held by a wedged startup/transcribe request.
            Process? process;
            lock (_lifecycle)
            {
                _generation?.MarkExpectedShutdown();
                process = _generation?.Process;
            }

            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Best-effort process termination during urgent abort.
                }
            }
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
        }
    }

    private bool WasRecoveryCancelled(CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
        {
            return true;
        }

        lock (_lifecycle)
        {
            return _recoveryAborted;
        }
    }

    private void AttachProcessExitObserver(WorkerGeneration generation, Process process)
    {
        try
        {
            process.EnableRaisingEvents = true;
            void Handler(object? s, EventArgs args) => OnGenerationProcessExited(generation, process);
            generation.ExitedHandler = Handler;
            process.Exited += Handler;
        }
        catch
        {
            // If process already exited before subscribing, End/next request observes exit.
        }
    }

    private static void DetachProcessExitObserver(WorkerGeneration generation, Process process)
    {
        if (generation.ExitedHandler is not { } handler)
        {
            return;
        }

        generation.ExitedHandler = null;
        try
        {
            process.Exited -= handler;
        }
        catch
        {
            // Ignore disposal races on Process.
        }
    }

    private void OnGenerationProcessExited(WorkerGeneration generation, Process process)
    {
        if (generation.IsExpectedShutdown || _disposed || Volatile.Read(ref _aborted) ||
            (generation.QuietStartup && !generation.IsReady))
        {
            return;
        }

        int? exitCode = null;
        try
        {
            if (process.HasExited)
            {
                exitCode = process.ExitCode;
            }
        }
        catch
        {
            // Process handle may have been closed concurrently during End().
        }

        if (!generation.IsReady && exitCode is null or 0)
        {
            return;
        }

        NotifyUnexpectedWorkerExit(
            generation,
            exitCode,
            exitCode is { } code ? $"worker-exited:{code}" : "worker-exited");
    }

    private void NotifyUnexpectedWorkerExit(WorkerGeneration? generation, int? exitCode, string reason)
    {
        if (generation is null ||
            generation.IsExpectedShutdown ||
            _disposed ||
            Volatile.Read(ref _aborted) ||
            !generation.TryClaimUnexpectedExitNotification())
        {
            return;
        }

        if (ReferenceEquals(Volatile.Read(ref _generation), generation))
        {
            Interlocked.Increment(ref _generationSequence);
        }
        var handler = WorkerExited;
        if (handler is null)
        {
            return;
        }

        var args = new WorkerExitedEvent(
            generation.GenerationNumber,
            exitCode,
            Unexpected: true,
            reason);
        _ = Task.Run(() =>
        {
            try
            {
                handler.Invoke(this, args);
            }
            catch
            {
                // Observer exceptions must never crash the runtime process watcher.
            }
        });
    }
}
