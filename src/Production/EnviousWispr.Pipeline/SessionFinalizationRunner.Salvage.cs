using System.Diagnostics;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Pipeline;

public sealed partial class SessionFinalizationRunner
{
    private async Task<Transcript> TranscribeOrSalvageAsync(
        DictationSessionId sessionId,
        CapturedAudio audioForTranscription,
        ITranscriptionEngine engine,
        bool midCaptureWorkerDied,
        PublicationFence effectiveFence,
        Action onSalvageStarted,
        CancellationToken cancellationToken)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
        var fallback = engine as ITranscriptionFallback ?? _effects.TranscriptionFallback;
        if (midCaptureWorkerDied)
        {
            onSalvageStarted();
            return await RunBoundedSalvageAsync(
                    sessionId,
                    audioForTranscription,
                    engine,
                    fallback,
                    initialException: null,
                    effectiveFence,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            // THE HEAD START IS THE STREAMING OWNER'S TO USE. The loop was stopped by the finalisation
            // before this ran, so what it committed is settled; the owner decides whether it is usable.
            var useSingleAttempt = engine is ISalvageableWorkerEngine;
            return await _streaming
                .TranscribeUsingAnyHeadStartAsync(
                    engine,
                    audioForTranscription,
                    singleAttemptForSalvage: useSingleAttempt,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            !cancellationToken.IsCancellationRequested &&
            !IsEscapeClaimed &&
            exception is not OperationCanceledException &&
            CanEnterSalvage(engine, fallback, exception, cancellationToken))
        {
            onSalvageStarted();
            _salvageBuffer?.FreezeAudio(
                sessionId,
                audioForTranscription,
                (engine as ISalvageableWorkerEngine)?.CurrentWorkerGeneration ?? 0,
                "finalization-worker-death");
            _streaming.InvalidateHeadStartForSalvage(sessionId);
            _effects.ShowRecoveringSpeech();
            return await RunBoundedSalvageAsync(
                    sessionId,
                    audioForTranscription,
                    engine,
                    fallback,
                    exception,
                    effectiveFence,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<Transcript> RunBoundedSalvageAsync(
        DictationSessionId sessionId,
        CapturedAudio audioForTranscription,
        ITranscriptionEngine engine,
        ITranscriptionFallback? fallback,
        Exception? initialException,
        PublicationFence effectiveFence,
        CancellationToken cancellationToken)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
        var frozenSnapshot = _salvageBuffer?.TryGetFrozen(sessionId);
        var frozenAudio = frozenSnapshot is not null && frozenSnapshot.Samples.Length > 0
            ? new CapturedAudio(
                sessionId,
                frozenSnapshot.Samples,
                frozenSnapshot.SampleRate,
                frozenSnapshot.Channels,
                AudioCaptureOutcome.Completed,
                Error: null,
                DrainedPreRollSampleCount: audioForTranscription.DrainedPreRollSampleCount)
            : audioForTranscription;

        var salvageTimer = Stopwatch.StartNew();
        _effects.RecordSalvageEvent(
            AppEventCode.AsrSalvageStarted,
            AppFailureCategory.RuntimeWorker,
            (initialException as TranscriptionEngineException)?.Error.Code);

        var salvageEngine = engine as ISalvageableWorkerEngine;
        Exception lastFailure = initialException ?? new TranscriptionEngineException(
            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
        var activeRecoveryAttemptedAndSucceeded = false;

        if (salvageEngine is not null)
        {
            var recovery = await salvageEngine
                .TryRecoverWorkerAsync(_salvageRecoveryTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (recovery.Outcome == WorkerRecoveryOutcome.Cancelled || cancellationToken.IsCancellationRequested)
            {
                await AbortSalvageWorkersBestEffortAsync(engine, fallback).ConfigureAwait(false);
                throw new OperationCanceledException(cancellationToken);
            }

            EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
            if (recovery.Outcome == WorkerRecoveryOutcome.Recovered)
            {
                activeRecoveryAttemptedAndSucceeded = true;
                var expectedGeneration = salvageEngine.CurrentWorkerGeneration;
                try
                {
                    var recoveredTranscript = await StreamingTranscriptionController.TranscribeWholeAudioForSalvageAsync(
                            salvageEngine,
                            frozenAudio,
                            (piece, ct) => salvageEngine.TranscribeSingleAttemptAsync(piece, ct),
                            cancellationToken)
                        .ConfigureAwait(false);
                    EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
                    if (salvageEngine.CurrentWorkerGeneration != expectedGeneration)
                    {
                        lastFailure = new TranscriptionEngineException(
                            new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true));
                    }
                    else
                    {
                        salvageTimer.Stop();
                        _effects.RecordSalvageEvent(
                            AppEventCode.AsrSalvageRecovered,
                            elapsedMilliseconds: salvageTimer.ElapsedMilliseconds);
                        return recoveredTranscript;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception retryException)
                {
                    lastFailure = retryException;
                    if (lastFailure is TranscriptionEngineException { Error.Code: AppErrorCode.TranscriptionInputTooShort })
                    {
                        throw;
                    }
                }
            }
            else if (recovery.Error is { } recoveryError)
            {
                lastFailure = new TranscriptionEngineException(recoveryError);
            }
        }

        EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
        if (fallback is not null && fallback.CanFallback(lastFailure, cancellationToken))
        {
            var reason = activeRecoveryAttemptedAndSucceeded
                ? TranscriptionFallbackReason.PrimaryWorkerRepeatedFailure
                : TranscriptionFallbackReason.PrimaryWorkerRestartFailed;
            try
            {
                var fallbackTranscript = await StreamingTranscriptionController.TranscribeWholeAudioForSalvageAsync(
                        engine,
                        frozenAudio,
                        (piece, ct) => fallback.TranscribeFallbackAsync(piece, reason, ct),
                        cancellationToken)
                    .ConfigureAwait(false);
                EnsureSessionAndFenceOpen(sessionId, effectiveFence, cancellationToken);
                salvageTimer.Stop();
                _effects.RecordSalvageEvent(
                    AppEventCode.AsrSalvageFallbackUsed,
                    AppFailureCategory.RuntimeWorker,
                    fallbackTranscript.DegradedError?.Code,
                    salvageTimer.ElapsedMilliseconds);
                return fallbackTranscript;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception fallbackFailure)
            {
                lastFailure = fallbackFailure;
            }
        }

        salvageTimer.Stop();
        var terminalError = (lastFailure as TranscriptionEngineException)?.Error
            ?? new AppError(AppErrorCode.RuntimeWorkerFailed, AppErrorStage.RuntimeWorker, CanRetry: true);
        _effects.RecordSalvageEvent(
            AppEventCode.AsrSalvageFailed,
            AppFailureCategories.For(terminalError),
            terminalError.Code,
            salvageTimer.ElapsedMilliseconds);
        if (lastFailure is TranscriptionEngineException typedFailure)
        {
            throw typedFailure;
        }

        throw new TranscriptionEngineException(terminalError, lastFailure);
    }

    private static bool CanEnterSalvage(
        ITranscriptionEngine engine,
        ITranscriptionFallback? fallback,
        Exception failure,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            failure is OperationCanceledException ||
            failure is TranscriptionEngineException { Error.Code: AppErrorCode.TranscriptionInputTooShort })
        {
            return false;
        }

        if (engine is ISalvageableWorkerEngine salvage)
        {
            return salvage.IsRetryableWorkerDeath(failure) ||
                (fallback is not null && fallback.CanFallback(failure, cancellationToken));
        }

        return fallback is not null && fallback.CanFallback(failure, cancellationToken);
    }

    private void EnsureSessionAndFenceOpen(
        DictationSessionId sessionId,
        PublicationFence fence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsEscapeClaimed ||
            !fence.IsOpen ||
            (_controller.CurrentSession is { Id: var activeId } && activeId != sessionId))
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private static async Task AbortSalvageWorkersBestEffortAsync(
        ITranscriptionEngine engine,
        ITranscriptionFallback? fallback)
    {
        if (engine is IRuntimeWorkerLifecycle primaryLifecycle)
        {
            try
            {
                await primaryLifecycle.AbortRecoveryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort worker cleanup during cancel/abort.
            }
        }

        if (fallback is IRuntimeWorkerLifecycle fallbackLifecycle && !ReferenceEquals(fallback, engine))
        {
            try
            {
                await fallbackLifecycle.AbortRecoveryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort fallback worker cleanup during cancel/abort.
            }
        }
    }
}
