using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Pipeline;

public sealed partial class DictationSessionExecutor
{
    private readonly object _salvageTrackingLock = new();
    private PublicationFence? _activeTakeFence;
    private DictationSessionId? _activeTakeSessionId;
    private ISalvageableWorkerEngine? _subscribedWorker;
    private EventHandler<WorkerExitedEventArgs>? _workerExitedHandler;

    private void BeginSalvageTakeTracking(DictationSessionId sessionId)
    {
        DetachWorkerExitSubscription();

        PublicationFence? previousFence;
        PublicationFence newFence = new();
        lock (_salvageTrackingLock)
        {
            previousFence = _activeTakeFence;
            _activeTakeFence = newFence;
            _activeTakeSessionId = sessionId;
        }

        previousFence?.TryAbandon();
        _salvageBuffer.BeginSession(sessionId);

        if (_effects.SalvageWorker is not { } worker)
        {
            return;
        }

        var baselineGeneration = worker.CurrentWorkerGeneration;
        void OnWorkerExited(object? sender, WorkerExitedEventArgs args) =>
            HandleMidTakeWorkerExited(sessionId, newFence, worker, baselineGeneration, args);

        lock (_salvageTrackingLock)
        {
            if (!ReferenceEquals(_activeTakeFence, newFence) || !newFence.IsOpen)
            {
                return;
            }

            _subscribedWorker = worker;
            _workerExitedHandler = OnWorkerExited;
            worker.WorkerExited += OnWorkerExited;
        }
    }

    private PublicationFence EnsureActiveTakeFence(DictationSessionId sessionId)
    {
        lock (_salvageTrackingLock)
        {
            if (_activeTakeSessionId == sessionId && _activeTakeFence is { } existing)
            {
                return existing;
            }

            _activeTakeFence?.TryAbandon();
            var fresh = new PublicationFence();
            _activeTakeFence = fresh;
            _activeTakeSessionId = sessionId;
            return fresh;
        }
    }

    private void HandleMidTakeWorkerExited(
        DictationSessionId sessionId,
        PublicationFence takeFence,
        ISalvageableWorkerEngine worker,
        long baselineGeneration,
        WorkerExitedEventArgs args)
    {
        if (!args.Unexpected ||
            !takeFence.IsOpen ||
            _controller.CurrentSession?.Id != sessionId ||
            args.WorkerGeneration < baselineGeneration ||
            worker.CurrentWorkerGeneration > args.WorkerGeneration + 1)
        {
            return;
        }

        try
        {
            if (_effects.AudioSnapshotSource is { } snapshotSource)
            {
                var snapshot = snapshotSource.GetSnapshot(TimeSpan.MaxValue);
                if (snapshot is not null &&
                    snapshot.SessionId == sessionId &&
                    !snapshot.Samples.IsEmpty)
                {
                    _salvageBuffer.RetainSliceFrom(
                        sessionId,
                        startSample: 0,
                        snapshot.Samples,
                        snapshot.SampleRate,
                        snapshot.Channels);
                }
            }
        }
        catch
        {
            // Preserve previously retained slices if capture snapshot threw concurrently.
        }

        _salvageBuffer.Freeze(sessionId, args.WorkerGeneration, args.Reason);
        _background.NotifyWorkerExitedMidCapture(sessionId, args.WorkerGeneration, args.Reason);
    }

    private void AbandonActiveTakeSalvage(DictationSessionId? sessionId, bool abortWorkers)
    {
        DetachWorkerExitSubscription();

        PublicationFence? fenceToAbandon = null;
        lock (_salvageTrackingLock)
        {
            if (sessionId is null || _activeTakeSessionId == sessionId)
            {
                fenceToAbandon = _activeTakeFence;
                _activeTakeFence = null;
                _activeTakeSessionId = null;
            }
        }

        fenceToAbandon?.TryAbandon();
        if (sessionId is { } targetId)
        {
            _salvageBuffer.Clear(targetId);
        }

        if (abortWorkers && _effects.SalvageWorker is { } worker)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await worker.AbortRecoveryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort abort cleanup when user cancels active or recovering take.
                }
            });
        }
    }

    private void DetachWorkerExitSubscription()
    {
        ISalvageableWorkerEngine? worker;
        EventHandler<WorkerExitedEventArgs>? handler;
        lock (_salvageTrackingLock)
        {
            worker = _subscribedWorker;
            handler = _workerExitedHandler;
            _subscribedWorker = null;
            _workerExitedHandler = null;
        }

        if (worker is not null && handler is not null)
        {
            try
            {
                worker.WorkerExited -= handler;
            }
            catch
            {
                // Ignore teardown race.
            }
        }
    }
}
