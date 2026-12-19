using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Reliability;

namespace EnviousWispr.Core.Dictation;

/// <summary>Immutable frozen 16kHz mono PCM snapshot captured for in-session ASR salvage.</summary>
public sealed record FrozenSessionAudio(
    DictationSessionId SessionId,
    ReadOnlyMemory<float> Samples,
    int SampleRate,
    int Channels,
    long WorkerGeneration,
    string Reason,
    bool WasTruncatedToMaximum = false);

/// <summary>
/// Retains captured 16kHz mono PCM samples inside an active dictation session (bounded strictly to
/// <see cref="RecoverySpoolConstants.MaximumSpoolSamples"/>) and freezes the snapshot across ASR worker crashes
/// until final transcription succeeds or cancellation discards the session.
/// </summary>
public sealed class InSessionAudioSalvageBuffer
{
    private const int ChunkSampleCapacity = 16_000;

    private readonly object _sync = new();
    private readonly int _maximumSamples;
    private readonly List<float[]> _chunks = [];

    /// <summary>Creates a buffer bounded by <see cref="RecoverySpoolConstants.MaximumSpoolSamples"/>.</summary>
    public InSessionAudioSalvageBuffer()
        : this((int)Math.Min(int.MaxValue, RecoverySpoolConstants.MaximumSpoolSamples))
    {
    }

    internal InSessionAudioSalvageBuffer(int maximumSamples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSamples);
        _maximumSamples = maximumSamples;
    }

    /// <summary>Gets the maximum sample count retained by this buffer.</summary>
    public int MaximumSamples => _maximumSamples;
    private DictationSessionId? _sessionId;
    private int _sampleRate = 16_000;
    private int _channels = 1;
    private int _totalSamples;
    private int _lastChunkUsed;
    private bool _truncatedToMaximum;
    private bool _workerFailureObserved;
    private long _failureWorkerGeneration;
    private string? _freezeReason;
    private FrozenSessionAudio? _frozen;
    private int _materializedSamples;

    /// <summary>Starts retaining captured PCM for <paramref name="sessionId"/>, discarding any older take's buffer.</summary>
    public void BeginSession(DictationSessionId sessionId, int sampleRate = 16_000, int channels = 1)
    {
        lock (_sync)
        {
            if (_sessionId == sessionId)
            {
                return;
            }

            ResetLocked(sessionId, sampleRate, channels);
        }
    }

    /// <summary>Appends a contiguous slice of newly captured PCM samples for <paramref name="sessionId"/>.</summary>
    public void AppendSlice(DictationSessionId sessionId, ReadOnlySpan<float> slice, int sampleRate = 16_000, int channels = 1)
    {
        if (slice.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                return;
            }

            UpdateFormatLocked(sampleRate, channels);
            AppendClampedLocked(slice);
        }
    }

    /// <summary>Updates the retained buffer from a cumulative audio snapshot without duplicating previously retained samples.</summary>
    public void RetainCumulativeSnapshot(
        DictationSessionId sessionId,
        ReadOnlyMemory<float> cumulativeSamples,
        int sampleRate = 16_000,
        int channels = 1) =>
        RetainSliceFrom(sessionId, startSample: 0, cumulativeSamples, sampleRate, channels);

    /// <summary>Updates the retained buffer from a slice starting at <paramref name="startSample"/> without duplicating retained samples.</summary>
    public void RetainSliceFrom(
        DictationSessionId sessionId,
        int startSample,
        ReadOnlyMemory<float> samples,
        int sampleRate = 16_000,
        int channels = 1)
    {
        if (samples.IsEmpty || startSample < 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                return;
            }

            UpdateFormatLocked(sampleRate, channels);
            if (startSample > _totalSamples)
            {
                // Keep contiguous retention invariant cleanly aligned if an incremental reader ever skipped ahead.
                return;
            }

            var alreadyRetainedInSlice = _totalSamples - startSample;
            if (samples.Length <= alreadyRetainedInSlice)
            {
                return;
            }

            AppendClampedLocked(samples.Span[alreadyRetainedInSlice..]);
        }
    }

    /// <summary>
    /// Marks a worker death/failure for <paramref name="sessionId"/> and freezes all currently retained audio so
    /// subsequent stops or empty fault payloads cannot discard spoken audio.
    /// </summary>
    public FrozenSessionAudio? Freeze(DictationSessionId sessionId, long workerGeneration, string reason)
    {
        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                return null;
            }

            _workerFailureObserved = true;
            if (_failureWorkerGeneration == 0 && workerGeneration > 0)
            {
                _failureWorkerGeneration = workerGeneration;
            }

            _freezeReason = string.IsNullOrWhiteSpace(reason) ? _freezeReason ?? "worker-death" : reason;
            return MaterializeFrozenLocked(workerGeneration, _freezeReason);
        }
    }

    /// <summary>
    /// Captures a snapshot synchronously from <paramref name="snapshotSource"/> (if available) and freezes the
    /// retained session audio for salvage recovery.
    /// </summary>
    public FrozenSessionAudio? FreezeFromSnapshot(
        DictationSessionId sessionId,
        IAudioSnapshotSource? snapshotSource,
        long workerGeneration,
        string reason)
    {
        try
        {
            if (snapshotSource is not null)
            {
                var snapshot = snapshotSource.GetSnapshot(TimeSpan.MaxValue);
                if (snapshot is not null &&
                    snapshot.SessionId == sessionId &&
                    !snapshot.Samples.IsEmpty)
                {
                    RetainSliceFrom(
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
            // Preserve whatever samples were already retained before the snapshot attempt.
        }

        return Freeze(sessionId, workerGeneration, reason);
    }

    /// <summary>Ingests <paramref name="audio"/> up to the maximum spool cap and freezes it immediately for salvage.</summary>
    public FrozenSessionAudio? FreezeAudio(
        DictationSessionId sessionId,
        CapturedAudio audio,
        long workerGeneration,
        string reason)
    {
        ArgumentNullException.ThrowIfNull(audio);
        lock (_sync)
        {
            if (_sessionId is null)
            {
                ResetLocked(sessionId, audio.SampleRate, audio.Channels);
            }
            else if (_sessionId != sessionId)
            {
                return null;
            }

            UpdateFormatLocked(audio.SampleRate, audio.Channels);
            if (audio.Samples.Length > _totalSamples)
            {
                AppendClampedLocked(audio.Samples.Span[_totalSamples..]);
            }

            _workerFailureObserved = true;
            if (_failureWorkerGeneration == 0 && workerGeneration > 0)
            {
                _failureWorkerGeneration = workerGeneration;
            }

            _freezeReason = string.IsNullOrWhiteSpace(reason) ? _freezeReason ?? "worker-death" : reason;
            return MaterializeFrozenLocked(workerGeneration, _freezeReason);
        }
    }

    /// <summary>Returns whether a mid-session worker failure was already frozen for <paramref name="sessionId"/>.</summary>
    public bool WasWorkerFailureObserved(DictationSessionId sessionId)
    {
        lock (_sync)
        {
            return _sessionId == sessionId && _workerFailureObserved;
        }
    }

    /// <summary>Returns the current frozen snapshot for <paramref name="sessionId"/>, if any.</summary>
    public FrozenSessionAudio? TryGetFrozen(DictationSessionId sessionId)
    {
        lock (_sync)
        {
            if (_sessionId != sessionId || _frozen is null)
            {
                return null;
            }

            if (_totalSamples > _materializedSamples && _freezeReason is not null)
            {
                return MaterializeFrozenLocked(_failureWorkerGeneration, _freezeReason);
            }

            return _frozen;
        }
    }

    /// <summary>Returns the number of PCM samples currently retained for <paramref name="sessionId"/>.</summary>
    public int RetainedSampleCount(DictationSessionId sessionId)
    {
        lock (_sync)
        {
            return _sessionId == sessionId ? _totalSamples : 0;
        }
    }

    /// <summary>
    /// Reconciles the audio returned by capture stop with the retained/frozen session buffer so pre-crash
    /// and post-crash audio are preserved together within <see cref="RecoverySpoolConstants.MaximumSpoolSamples"/>.
    /// </summary>
    public CapturedAudio ResolveFinalAudio(
        DictationSessionId sessionId,
        CapturedAudio stopAudio,
        out bool usedRetainedAudio)
    {
        ArgumentNullException.ThrowIfNull(stopAudio);
        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                usedRetainedAudio = false;
                return ClampStopAudio(stopAudio);
            }

            if (!_workerFailureObserved)
            {
                // Healthy capture returns the authoritative stop buffer; never replace it with
                // intermediate polling snapshots (which may be trailing zeros or different test stubs).
                usedRetainedAudio = false;
                return ClampStopAudio(stopAudio);
            }

            UpdateFormatLocked(stopAudio.SampleRate, stopAudio.Channels);
            var stopIsLostOrEmpty = stopAudio.Samples.IsEmpty || stopAudio.Error is not null;
            if (!stopIsLostOrEmpty && stopAudio.Samples.Length > _totalSamples)
            {
                AppendClampedLocked(stopAudio.Samples.Span[_totalSamples..]);
            }

            if (_totalSamples == 0)
            {
                usedRetainedAudio = false;
                return ClampStopAudio(stopAudio);
            }

            // Preserve frozen non-zero speech when stop truncated/lost samples; otherwise use the merged full take.
            var useFrozenOverShortStop = stopIsLostOrEmpty ||
                (stopAudio.Samples.Length < _totalSamples && HasNonZeroSamplesLocked());
            if (!useFrozenOverShortStop && stopAudio.Samples.Length >= _totalSamples)
            {
                usedRetainedAudio = true;
                return ClampStopAudio(stopAudio);
            }

            var snapshot = MaterializeFrozenLocked(
                _failureWorkerGeneration,
                _freezeReason ?? (stopIsLostOrEmpty ? "capture-loss-salvage" : "in-session-salvage"));
            usedRetainedAudio = true;
            var outcome = stopAudio.Outcome == AudioCaptureOutcome.Cancelled
                ? AudioCaptureOutcome.Cancelled
                : AudioCaptureOutcome.Completed;
            return new CapturedAudio(
                sessionId,
                snapshot.Samples,
                snapshot.SampleRate,
                snapshot.Channels,
                outcome,
                stopAudio.Samples.IsEmpty && _totalSamples > 0 ? null : stopAudio.Error,
                stopAudio.DrainedPreRollSampleCount);
        }
    }

    /// <summary>Clears retained audio once final transcription completes or the user cancels the take.</summary>
    public void Clear(DictationSessionId sessionId)
    {
        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                return;
            }

            ResetLocked(null, 16_000, 1);
        }
    }

    private CapturedAudio ClampStopAudio(CapturedAudio stopAudio) =>
        stopAudio.Samples.Length <= _maximumSamples
            ? stopAudio
            : stopAudio with { Samples = stopAudio.Samples[.._maximumSamples] };

    private void ResetLocked(DictationSessionId? sessionId, int sampleRate, int channels)
    {
        _chunks.Clear();
        _sessionId = sessionId;
        _sampleRate = sampleRate > 0 ? sampleRate : 16_000;
        _channels = channels > 0 ? channels : 1;
        _totalSamples = 0;
        _lastChunkUsed = 0;
        _truncatedToMaximum = false;
        _workerFailureObserved = false;
        _failureWorkerGeneration = 0;
        _freezeReason = null;
        _frozen = null;
        _materializedSamples = 0;
    }

    private void UpdateFormatLocked(int sampleRate, int channels)
    {
        if (sampleRate > 0)
        {
            _sampleRate = sampleRate;
        }

        if (channels > 0)
        {
            _channels = channels;
        }
    }

    private void AppendClampedLocked(ReadOnlySpan<float> slice)
    {
        var remainingBudget = _maximumSamples - _totalSamples;
        if (remainingBudget <= 0)
        {
            _truncatedToMaximum = true;
            return;
        }

        var toCopy = slice;
        if (toCopy.Length > remainingBudget)
        {
            toCopy = toCopy[..remainingBudget];
            _truncatedToMaximum = true;
        }

        var offset = 0;
        while (offset < toCopy.Length)
        {
            if (_chunks.Count == 0 || _lastChunkUsed >= ChunkSampleCapacity)
            {
                _chunks.Add(new float[ChunkSampleCapacity]);
                _lastChunkUsed = 0;
            }

            var currentChunk = _chunks[^1];
            var writable = Math.Min(ChunkSampleCapacity - _lastChunkUsed, toCopy.Length - offset);
            toCopy.Slice(offset, writable).CopyTo(currentChunk.AsSpan(_lastChunkUsed, writable));
            _lastChunkUsed += writable;
            _totalSamples += writable;
            offset += writable;
        }
    }

    private bool HasNonZeroSamplesLocked()
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            var chunk = _chunks[i];
            var count = i == _chunks.Count - 1 ? _lastChunkUsed : chunk.Length;
            for (var j = 0; j < count; j++)
            {
                if (chunk[j] != 0.0f)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private FrozenSessionAudio MaterializeFrozenLocked(long workerGeneration, string reason)
    {
        if (_frozen is not null && _materializedSamples == _totalSamples)
        {
            return _frozen;
        }

        var samples = new float[_totalSamples];
        var cursor = 0;
        for (var i = 0; i < _chunks.Count; i++)
        {
            var chunk = _chunks[i];
            var count = i == _chunks.Count - 1 ? _lastChunkUsed : chunk.Length;
            if (count > 0)
            {
                Array.Copy(chunk, 0, samples, cursor, count);
                cursor += count;
            }
        }

        _materializedSamples = _totalSamples;
        _frozen = new FrozenSessionAudio(
            _sessionId!.Value,
            samples,
            _sampleRate,
            _channels,
            workerGeneration,
            reason,
            _truncatedToMaximum);
        return _frozen;
    }
}
