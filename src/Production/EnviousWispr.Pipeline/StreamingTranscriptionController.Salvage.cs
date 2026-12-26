using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Pipeline;

public sealed partial class StreamingTranscriptionController
{
    /// <summary>Returns whether a worker death or retryable worker exit was observed during capture for <paramref name="sessionId"/>.</summary>
    public bool WasWorkerDeathObservedInSession(DictationSessionId sessionId)
    {
        lock (_progressSync)
        {
            if (_sessionId == sessionId && _workerFailedMidTake)
            {
                return true;
            }
        }

        return _salvageBuffer?.WasWorkerFailureObserved(sessionId) == true;
    }

    /// <summary>
    /// Handles an asynchronous worker death during capture by invalidating partial streaming state, freezing all
    /// retained PCM audio, and terminating the streaming poll loop cleanly without touching audio capture.
    /// </summary>
    public void NotifyWorkerExitedMidCapture(
        DictationSessionId sessionId,
        long workerGeneration,
        string reason)
    {
        using var dictation = DictationScope.Begin(sessionId.Value);
        StreamingWork? activeWork = null;
        lock (_ownership)
        {
            lock (_progressSync)
            {
                if (_sessionId != sessionId && _salvageBuffer is null)
                {
                    return;
                }

                if (_sessionId == sessionId)
                {
                    _workerFailedMidTake = true;
                }
            }

            _usable = false;
            if (_sessionId == sessionId && _work is not null)
            {
                activeWork = _work;
                activeWork.AdmissionClosed = true;
            }
        }

        _usable = false;
        _salvageBuffer?.FreezeFromSnapshot(sessionId, _effects.Audio, workerGeneration, reason);
        _logger.Write(new AppLogEntry(
            _clock.GetUtcNow(),
            AppEventCode.StreamingAbandoned,
            AppFailureCategory.RuntimeWorker,
            ErrorCode: Core.Errors.AppErrorCode.RuntimeWorkerFailed));

        if (activeWork is not null)
        {
            try
            {
                activeWork.Scheduling.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down.
            }

            try
            {
                activeWork.Request.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down.
            }
        }
    }

    /// <summary>Clears partial streaming head-start before batch-redecoding a frozen audio snapshot.</summary>
    public void InvalidateHeadStartForSalvage(DictationSessionId sessionId)
    {
        lock (_progressSync)
        {
            if (_sessionId != sessionId)
            {
                return;
            }

            _streamed.Clear();
            _lastCommittedTranscript = null;
            _streamedThroughSample = 0;
            _carriedThroughSample = 0;
        }

        _usable = false;
        _hadEmptySegment = true;
    }

    /// <summary>Decodes frozen whole-session PCM cleanly (chunked if exceeding 60s) for bounded salvage or CPU fallback.</summary>
    public static Task<Transcript> TranscribeWholeAudioForSalvageAsync(
        ITranscriptionEngine engine,
        CapturedAudio frozenAudio,
        Func<CapturedAudio, CancellationToken, Task<Transcript>> decodePieceAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(frozenAudio);
        ArgumentNullException.ThrowIfNull(decodePieceAsync);
        return TranscribePossiblyLongAudioAsync(
            engine,
            frozenAudio,
            cancellationToken,
            applyShortQuietFloorGate: false,
            singleAttemptForSalvage: true,
            pieceInvoker: decodePieceAsync);
    }

    private static Task<Transcript> DecodePieceAsync(
        ITranscriptionEngine engine,
        CapturedAudio pieceAudio,
        bool singleAttemptForSalvage,
        Func<CapturedAudio, CancellationToken, Task<Transcript>>? pieceInvoker,
        CancellationToken cancellationToken)
    {
        if (pieceInvoker is not null)
        {
            return pieceInvoker(pieceAudio, cancellationToken);
        }

        return singleAttemptForSalvage && engine is ISalvageableWorkerEngine salvage
            ? salvage.TranscribeSingleAttemptAsync(pieceAudio, cancellationToken)
            : engine.TranscribeAsync(pieceAudio, cancellationToken);
    }

    private void SnapshotAndFreezeForSalvage(
        DictationSessionId sessionId,
        long workerGeneration,
        string reason) =>
        _salvageBuffer?.FreezeFromSnapshot(sessionId, _effects.Audio, workerGeneration, reason);
}
