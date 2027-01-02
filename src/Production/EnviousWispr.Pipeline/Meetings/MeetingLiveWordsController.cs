using System.Globalization;
using System.Text;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Preview;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// Streams dual-track live PCM frames during an active EnviousMeet recording through Windows's
/// local Live Preview engine in bounded chunks, formatting rolling display-only live words
/// while yielding immediately whenever foreground dictation or shutdown arrives.
/// </summary>
public sealed class MeetingLiveWordsController : IAsyncDisposable
{
    private const int SampleRate = MeetingAudioFormat.SampleRate;
    private const int MinimumChunkSamples = SampleRate * 3 / 2; // 1.5s
    private const int StrideNewSamples = SampleRate; // 1.0s
    private const int MaxChunkSamples = SampleRate * 6; // 6.0s chunk commit cadence
    private const int MaxUnconfirmedWindowSamples = SampleRate * LiveWordsRollingTrim.MaxUnconfirmedWindowSeconds; // 25.0s
    private const int HardBufferCapSamples = MaxUnconfirmedWindowSamples + (SampleRate * 5); // 30.0s hard cap
    private const long SilenceCommitGapMs = 1_200;
    private const float SpeechEnergyRmsThreshold = 0.0025f;
    private const int MaxRetainedLines = 200;
    private const int IdleEngineTimeoutMs = 8_000;

    private readonly Func<ILivePreviewEngine?> _createEngine;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _isDictationActive;
    private readonly Func<CancellationToken> _getBackgroundPreemptionToken;
    private readonly Func<string?>? _currentModel;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _engineGate = new(1, 1);

    private readonly TrackAccumulator _micTrack = new(MeetingTrackKind.Microphone);
    private readonly TrackAccumulator _systemTrack = new(MeetingTrackKind.System);
    private readonly List<string> _committedLines = [];

    private CancellationTokenSource? _sessionCts;
    private Task? _workerTask;
    private ILivePreviewEngine? _activeEngine;
    private bool _engineStarted;
    private string? _activeModel;
    private Guid? _activeMeetingId;
    private DictationSessionId _previewSessionId = DictationSessionId.Create();
    private long _sequence;
    private string _uatSeedText = string.Empty;
    private Guid? _transcriptMeetingId;
    private bool _disposed;

    public MeetingLiveWordsController(
        Func<ILivePreviewEngine?> createEngine,
        Func<bool> isEnabled,
        Func<bool> isDictationActive,
        Func<CancellationToken> getBackgroundPreemptionToken,
        TimeProvider? timeProvider = null,
        Func<string?>? currentModel = null)
    {
        _currentModel = currentModel;
        _createEngine = createEngine ?? throw new ArgumentNullException(nameof(createEngine));
        _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
        _isDictationActive = isDictationActive ?? throw new ArgumentNullException(nameof(isDictationActive));
        _getBackgroundPreemptionToken = getBackgroundPreemptionToken ?? throw new ArgumentNullException(nameof(getBackgroundPreemptionToken));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action? LiveWordsUpdated;

    /// <summary>The meeting the words belong to. Kept after Stop, until the next meeting starts.</summary>
    public Guid? TranscriptMeetingId
    {
        get
        {
            lock (_gate)
            {
                return _transcriptMeetingId;
            }
        }
    }

    public string CurrentTranscript
    {
        get
        {
            lock (_gate)
            {
                return BuildFormattedTranscriptLocked();
            }
        }
    }

    public void BeginSession(Guid meetingId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancellationTokenSource? previousCts;
        Task? previousWorker;
        lock (_gate)
        {
            previousCts = _sessionCts;
            previousWorker = _workerTask;

            _activeMeetingId = meetingId;
            _transcriptMeetingId = meetingId;
            _previewSessionId = DictationSessionId.Create();
            _sequence = 0;
            _micTrack.Reset();
            _systemTrack.Reset();
            _committedLines.Clear();
            _uatSeedText = string.Empty;

            _sessionCts = new CancellationTokenSource();
            _workerTask = RunWorkerLoopAsync(meetingId, _sessionCts.Token);
        }

        previousCts?.Cancel();
        previousCts?.Dispose();
        _ = previousWorker;
        LiveWordsUpdated?.Invoke();
    }

    public void SeedTranscriptForUat(Guid meetingId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_gate)
        {
            if (_activeMeetingId.HasValue && _activeMeetingId.Value != meetingId)
            {
                return;
            }

            _activeMeetingId = meetingId;
            _transcriptMeetingId = meetingId;
            _uatSeedText = text.Trim();
        }

        LiveWordsUpdated?.Invoke();
    }

    public void PushSamples(MeetingTrackKind track, ReadOnlyMemory<float> samples, long elapsedMs)
    {
        if (_disposed || samples.IsEmpty || !_isEnabled())
        {
            return;
        }

        var span = samples.Span;
        var hasVoice = ComputeRms(span) >= SpeechEnergyRmsThreshold;
        var shouldWake = false;

        lock (_gate)
        {
            if (!_activeMeetingId.HasValue)
            {
                return;
            }

            var target = track == MeetingTrackKind.Microphone ? _micTrack : _systemTrack;
            if (!target.HasSamples)
            {
                if (!hasVoice)
                {
                    return;
                }

                target.ChunkStartElapsedMs = Math.Max(0, elapsedMs);
            }

            target.Append(span, Math.Max(0, elapsedMs), hasVoice);
            if (target.ShouldProcess() || target.ShouldFlushSilence())
            {
                shouldWake = true;
            }
        }

        if (shouldWake)
        {
            _signal.Release();
        }
    }

    public void NotifyPreferencesChanged()
    {
        if (!_isEnabled())
        {
            _ = ReleaseEngineAsync();
        }

        _signal.Release();
    }

    public async Task StopSessionAsync()
    {
        CancellationTokenSource? cts;
        Task? worker;
        lock (_gate)
        {
            _activeMeetingId = null;
            cts = _sessionCts;
            worker = _workerTask;
            _sessionCts = null;
            _workerTask = null;
            CommitPartialLocked(_micTrack);
            CommitPartialLocked(_systemTrack);
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        if (worker is not null)
        {
            try
            {
                await worker.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await ReleaseEngineAsync().ConfigureAwait(false);
        LiveWordsUpdated?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopSessionAsync().ConfigureAwait(false);
        _signal.Dispose();
        _engineGate.Dispose();
    }

    private async Task RunWorkerLoopAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var lastWorkUtc = _timeProvider.GetUtcNow();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _ = await _signal.WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var preemptionToken = _getBackgroundPreemptionToken();
            if (!_isEnabled() || _isDictationActive() || preemptionToken.IsCancellationRequested)
            {
                await ReleaseEngineAsync().ConfigureAwait(false);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            FlushQuietTracks(meetingId);

            if (!TryDequeueWork(meetingId, out var workTrack, out var pcm, out var submittedCount, out var forceCommit))
            {
                if (_timeProvider.GetUtcNow() - lastWorkUtc > TimeSpan.FromMilliseconds(IdleEngineTimeoutMs))
                {
                    await ReleaseEngineAsync().ConfigureAwait(false);
                }

                continue;
            }

            lastWorkUtc = _timeProvider.GetUtcNow();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preemptionToken);
            using var preemptionReg = preemptionToken.Register(() => _ = AbortEngineOnPreemptionAsync());

            var updateText = await RecognizeChunkAsync(workTrack, pcm, linkedCts.Token).ConfigureAwait(false);
            if (linkedCts.IsCancellationRequested)
            {
                await AbortEngineOnPreemptionAsync().ConfigureAwait(false);
                continue;
            }

            if (updateText is null)
            {
                continue;
            }

            var changed = false;
            lock (_gate)
            {
                if (_activeMeetingId != meetingId)
                {
                    continue;
                }

                var track = workTrack == MeetingTrackKind.Microphone ? _micTrack : _systemTrack;
                track.MarkDecoded(submittedCount);
                changed = ApplyRecognitionUpdateLocked(track, updateText, submittedCount, forceCommit);
            }

            if (changed)
            {
                LiveWordsUpdated?.Invoke();
            }
        }
    }

    private void FlushQuietTracks(Guid meetingId)
    {
        var changed = false;
        lock (_gate)
        {
            if (_activeMeetingId != meetingId)
            {
                return;
            }

            foreach (var track in new[] { _micTrack, _systemTrack })
            {
                if (!track.HasSamples || track.LastVoiceElapsedMs <= 0)
                {
                    continue;
                }

                if (track.LatestElapsedMs - track.LastVoiceElapsedMs >= SilenceCommitGapMs)
                {
                    if (track.HasUndecodedVoice && track.ShouldProcess())
                    {
                        // Do not discard recognized-ready audio buffered while the preview worker is warming up.
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(track.PartialText) || track.HasSamples)
                    {
                        if (CommitPartialLocked(track))
                        {
                            changed = true;
                        }
                    }
                }
            }
        }

        if (changed)
        {
            LiveWordsUpdated?.Invoke();
        }
    }

    private bool TryDequeueWork(
        Guid meetingId,
        out MeetingTrackKind trackKind,
        out float[] samples,
        out int submittedCount,
        out bool forceCommit)
    {
        trackKind = MeetingTrackKind.Microphone;
        samples = [];
        submittedCount = 0;
        forceCommit = false;

        lock (_gate)
        {
            if (_activeMeetingId != meetingId)
            {
                return false;
            }

            var candidate = SelectPriorityTrackLocked();
            if (candidate is null || !candidate.ShouldProcess())
            {
                return false;
            }

            trackKind = candidate.Kind;
            samples = candidate.TakeRecognitionWindow(out forceCommit);
            submittedCount = samples.Length;
            return samples.Length >= MinimumChunkSamples;
        }
    }

    private TrackAccumulator? SelectPriorityTrackLocked()
    {
        var micReady = _micTrack.ShouldProcess();
        var sysReady = _systemTrack.ShouldProcess();
        if (!micReady && !sysReady)
        {
            return null;
        }

        if (micReady && !sysReady)
        {
            return _micTrack;
        }

        if (!micReady && sysReady)
        {
            return _systemTrack;
        }

        return _micTrack.PendingNewSamples >= _systemTrack.PendingNewSamples
            ? _micTrack
            : _systemTrack;
    }

    private async Task<string?> RecognizeChunkAsync(
        MeetingTrackKind trackKind,
        float[] samples,
        CancellationToken cancellationToken)
    {
        _ = trackKind;
        await _engineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cancellationToken.IsCancellationRequested || _isDictationActive() || !_isEnabled())
            {
                return null;
            }

            // A model that was chosen, downloaded or removed during the call takes over with the next words.
            var model = _currentModel?.Invoke();
            if (_activeEngine is not null && !string.Equals(model, _activeModel, StringComparison.Ordinal))
            {
                await DisposeActiveEngineLockedAsync().ConfigureAwait(false);
            }

            if (_activeEngine is null)
            {
                _activeEngine = _createEngine();
                _activeModel = model;
                _engineStarted = false;
            }

            if (_activeEngine is null)
            {
                return null;
            }

            if (!_engineStarted)
            {
                var startResult = await _activeEngine.StartAsync(cancellationToken).ConfigureAwait(false);
                if (!startResult.Succeeded)
                {
                    await DisposeActiveEngineLockedAsync().ConfigureAwait(false);
                    return null;
                }

                _engineStarted = true;
            }

            var sequence = Interlocked.Increment(ref _sequence) - 1;
            var snapshot = new AudioSnapshot(_previewSessionId, samples, SampleRate, Channels: 1);
            var update = await _activeEngine.PreviewAsync(snapshot, sequence, cancellationToken).ConfigureAwait(false);
            if (!update.Succeeded)
            {
                if (update.Error is { Code: Core.Errors.AppErrorCode.RuntimeResourceBusy or Core.Errors.AppErrorCode.RuntimeWorkerFailed })
                {
                    await DisposeActiveEngineLockedAsync().ConfigureAwait(false);
                }

                return null;
            }

            return LivePreviewTextBound.Apply(update.Text);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
        finally
        {
            _engineGate.Release();
        }
    }

    private async Task ReleaseEngineAsync()
    {
        if (!await _engineGate.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await DisposeActiveEngineLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _engineGate.Release();
        }
    }

    private async Task AbortEngineOnPreemptionAsync()
    {
        var engine = _activeEngine;
        if (engine is IAbortableLivePreviewEngine abortable)
        {
            try
            {
                await abortable.AbortAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await ReleaseEngineAsync().ConfigureAwait(false);
    }

    private async Task DisposeActiveEngineLockedAsync()
    {
        var engine = _activeEngine;
        _activeEngine = null;
        _engineStarted = false;
        if (engine is null)
        {
            return;
        }

        try
        {
            await engine.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        if (engine is IAsyncDisposable asyncDisposable)
        {
            try
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private bool ApplyRecognitionUpdateLocked(
        TrackAccumulator track,
        string rawUpdateText,
        int submittedCount,
        bool reachesCommitWindow)
    {
        var rawUnits = LiveWordsRollingTrim.TokenizeWords(rawUpdateText.Trim());
        var anchorUnits = track.GetCommittedAnchorUnits();
        var fresh = LiveWordsRollingTrim.ExtractFreshAfterCut(anchorUnits, rawUnits, track.LastCommittedText);
        var freshText = LiveWordsRollingTrim.FormatFreshLine(fresh);
        var changed = !string.Equals(track.PartialText, freshText, StringComparison.Ordinal);

        var agreedCount = CountAgreedPrefix(track.PreviousFreshUnits, fresh);
        var hasDisputedWords = agreedCount < fresh.Count || agreedCount < track.PreviousFreshUnits.Count;

        if (!reachesCommitWindow)
        {
            track.PartialText = freshText;
            track.PreviousFreshUnits = fresh;
            return changed;
        }

        // Empty decode or completely settled hypothesis (or reached 25 s hard cap):
        // commit any active fresh text and release the window without retaining old overlap.
        if (fresh.Count == 0 || !hasDisputedWords || submittedCount >= MaxUnconfirmedWindowSamples)
        {
            track.PartialText = freshText;
            var committedAny = CommitTextLocked(track, freshText, track.PartialStartElapsedMs);
            track.ConsumePrefixWithoutAnchor(submittedCount, SampleRate);
            return changed || committedAny;
        }

        // Trailing words are still in dispute inside the 25 s budget: commit only the agreed
        // settled prefix (if any) and retain a prior committed sentence anchor when available.
        var committedPrefix = false;
        if (agreedCount > 0 && agreedCount < fresh.Count)
        {
            var (settledUnits, disputedUnits) = LiveWordsRollingTrim.SplitSettledAndDisputed(fresh, agreedCount);
            var settledText = LiveWordsRollingTrim.FormatFreshLine(settledUnits);
            committedPrefix = CommitTextLocked(track, settledText, track.PartialStartElapsedMs);

            var newAudioCount = Math.Max(0, submittedCount - track.OverlapSampleCount);
            var settledEndOffset = track.OverlapSampleCount +
                (int)Math.Round(newAudioCount * ((double)agreedCount / fresh.Count));
            track.AddCommittedSegment(settledUnits, Math.Min(submittedCount, Math.Max(track.OverlapSampleCount, settledEndOffset)));
            track.PartialText = LiveWordsRollingTrim.FormatFreshLine(disputedUnits);
            track.PreviousFreshUnits = disputedUnits;
            changed = true;
        }
        else
        {
            track.PartialText = freshText;
            track.PreviousFreshUnits = fresh;
        }

        track.TrimForDisputedWindow(submittedCount, SampleRate, MaxUnconfirmedWindowSamples);
        return changed || committedPrefix;
    }

    private bool CommitPartialLocked(TrackAccumulator track)
    {
        var text = track.PartialText.Trim();
        var timestampMs = track.PartialStartElapsedMs;
        track.Reset();
        return CommitTextLocked(track, text, timestampMs);
    }

    private bool CommitTextLocked(TrackAccumulator track, string text, long timestampMs)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        track.LastCommittedText = trimmed;
        var line = string.Format(
            CultureInfo.InvariantCulture,
            "[{0}] {1}: {2}",
            FormatTimestamp(timestampMs),
            MeetingShownText.Speaker(track.Kind, voice: null, names: null),
            trimmed);
        _committedLines.Add(line);
        while (_committedLines.Count > MaxRetainedLines)
        {
            _committedLines.RemoveAt(0);
        }

        return true;
    }

    private static int CountAgreedPrefix(
        IReadOnlyList<LiveWordsUnit> previous,
        IReadOnlyList<LiveWordsUnit> current)
    {
        var shared = Math.Min(previous.Count, current.Count);
        var agreed = 0;
        while (agreed < shared &&
               string.Equals(previous[agreed].Key, current[agreed].Key, StringComparison.Ordinal))
        {
            agreed++;
        }

        return agreed;
    }

    private string BuildFormattedTranscriptLocked()
    {
        if (!string.IsNullOrEmpty(_uatSeedText) && _committedLines.Count == 0 &&
            string.IsNullOrEmpty(_micTrack.PartialText) && string.IsNullOrEmpty(_systemTrack.PartialText))
        {
            return _uatSeedText;
        }

        var builder = new StringBuilder();
        foreach (var line in _committedLines)
        {
            if (builder.Length > 0)
            {
                builder.AppendLine();
            }

            builder.Append(line);
        }

        AppendActivePartial(builder, _micTrack);
        AppendActivePartial(builder, _systemTrack);
        return builder.ToString();
    }

    private static void AppendActivePartial(StringBuilder builder, TrackAccumulator track)
    {
        if (string.IsNullOrWhiteSpace(track.PartialText))
        {
            return;
        }

        if (builder.Length > 0)
        {
            builder.AppendLine();
        }

        builder.Append(CultureInfo.InvariantCulture, $"[{FormatTimestamp(track.PartialStartElapsedMs)}] {MeetingShownText.Speaker(track.Kind, voice: null, names: null)}: {track.PartialText}");
    }

    private static string FormatTimestamp(long elapsedMs)
    {
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, elapsedMs));
        return elapsed.TotalHours >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:D2}:{2:D2}", (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}", elapsed.Minutes, elapsed.Seconds);
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        double sum = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var v = samples[i];
            sum += v * v;
        }

        return (float)Math.Sqrt(sum / samples.Length);
    }

    private sealed class TrackAccumulator(MeetingTrackKind kind)
    {
        private readonly record struct CommittedWindowSpan(
            IReadOnlyList<LiveWordsUnit> Units,
            int WindowEndOffsetSamples);

        private readonly List<float> _buffer = [];
        private readonly List<CommittedWindowSpan> _committedInWindow = [];
        private int _overlapSampleCount;
        private int _lastVoiceBufferOffset;
        private int _lastDecodedBufferOffset;
        private bool _holdingDisputedWindow;

        public MeetingTrackKind Kind { get; } = kind;

        public long ChunkStartElapsedMs { get; set; }

        public long PartialStartElapsedMs =>
            ChunkStartElapsedMs + (long)(_overlapSampleCount * 1000.0 / SampleRate);

        public long LatestElapsedMs { get; private set; }

        public long LastVoiceElapsedMs { get; private set; }

        public int PendingNewSamples { get; private set; }

        public int OverlapSampleCount => _overlapSampleCount;

        public string PartialText { get; set; } = string.Empty;

        public string LastCommittedText { get; set; } = string.Empty;

        public IReadOnlyList<LiveWordsUnit> PreviousFreshUnits { get; set; } = Array.Empty<LiveWordsUnit>();

        public bool HasSamples => _buffer.Count > 0;

        public bool HasUndecodedVoice => _lastVoiceBufferOffset > _lastDecodedBufferOffset;

        public void Append(ReadOnlySpan<float> samples, long elapsedMs, bool hasVoice)
        {
            if (_buffer.Count >= HardBufferCapSamples)
            {
                return;
            }

            for (var i = 0; i < samples.Length; i++)
            {
                _buffer.Add(samples[i]);
            }

            LatestElapsedMs = elapsedMs;
            if (hasVoice)
            {
                LastVoiceElapsedMs = elapsedMs;
                _lastVoiceBufferOffset = _buffer.Count;
            }

            PendingNewSamples += samples.Length;
        }

        public bool ShouldProcess()
        {
            if (_buffer.Count < MinimumChunkSamples)
            {
                return false;
            }

            if (LatestElapsedMs - LastVoiceElapsedMs >= SilenceCommitGapMs && !HasUndecodedVoice)
            {
                return false;
            }

            return PendingNewSamples >= StrideNewSamples ||
                   (_buffer.Count - _overlapSampleCount) >= MaxChunkSamples ||
                   _buffer.Count >= MaxUnconfirmedWindowSamples;
        }

        public bool ShouldFlushSilence() =>
            _buffer.Count > 0 &&
            LastVoiceElapsedMs > 0 &&
            LatestElapsedMs - LastVoiceElapsedMs >= SilenceCommitGapMs &&
            !HasUndecodedVoice;

        public float[] TakeRecognitionWindow(out bool reachesCommitWindow)
        {
            var maxWindow = _holdingDisputedWindow || _overlapSampleCount > 0
                ? MaxUnconfirmedWindowSamples
                : MaxChunkSamples;
            var count = Math.Min(_buffer.Count, maxWindow);
            var newSampleCount = count - _overlapSampleCount;
            reachesCommitWindow = count >= MaxUnconfirmedWindowSamples || newSampleCount >= MaxChunkSamples;
            return _buffer.Take(count).ToArray();
        }

        public void MarkDecoded(int submittedCount)
        {
            _lastDecodedBufferOffset = Math.Max(_lastDecodedBufferOffset, Math.Min(submittedCount, _buffer.Count));
            PendingNewSamples = Math.Max(0, _buffer.Count - _lastDecodedBufferOffset);
        }

        public LiveWordsUnit[] GetCommittedAnchorUnits()
        {
            if (_committedInWindow.Count == 0)
            {
                return Array.Empty<LiveWordsUnit>();
            }

            var units = new List<LiveWordsUnit>();
            foreach (var segment in _committedInWindow)
            {
                units.AddRange(segment.Units);
            }

            return units.ToArray();
        }

        public void AddCommittedSegment(IReadOnlyList<LiveWordsUnit> units, int windowEndOffsetSamples)
        {
            if (units.Count == 0)
            {
                return;
            }

            _committedInWindow.Add(new CommittedWindowSpan(units, windowEndOffsetSamples));
            _overlapSampleCount = Math.Max(_overlapSampleCount, windowEndOffsetSamples);
        }

        public void TrimForDisputedWindow(int retentionLineSample, int sampleRate, int maxUnconfirmedWindowSamples)
        {
            _holdingDisputedWindow = true;
            if (_committedInWindow.Count == 0)
            {
                return;
            }

            var ends = new int[_committedInWindow.Count];
            for (var i = 0; i < _committedInWindow.Count; i++)
            {
                ends[i] = _committedInWindow[i].WindowEndOffsetSamples;
            }

            var boundary = LiveWordsRollingTrim.SelectTrimBoundary(
                ends,
                bufferStartSample: 0,
                retentionLineSample,
                latestSample: _buffer.Count,
                hasDisputedWords: true,
                maxUnconfirmedWindowSamples);

            if (boundary is not { } trimSample || trimSample <= 0)
            {
                return;
            }

            RemoveBufferPrefix(trimSample, sampleRate);
        }

        public void ConsumePrefixWithoutAnchor(int sampleCount, int sampleRate)
        {
            _holdingDisputedWindow = false;
            _committedInWindow.Clear();
            _overlapSampleCount = 0;
            PreviousFreshUnits = Array.Empty<LiveWordsUnit>();
            PartialText = string.Empty;

            if (sampleCount <= 0 || _buffer.Count == 0)
            {
                return;
            }

            RemoveBufferPrefix(Math.Min(sampleCount, _buffer.Count), sampleRate);
        }

        private void RemoveBufferPrefix(int removeCount, int sampleRate)
        {
            var actual = Math.Min(removeCount, _buffer.Count);
            if (actual <= 0)
            {
                return;
            }

            _buffer.RemoveRange(0, actual);
            _lastVoiceBufferOffset = Math.Max(0, _lastVoiceBufferOffset - actual);
            _lastDecodedBufferOffset = Math.Max(0, _lastDecodedBufferOffset - actual);
            _overlapSampleCount = Math.Max(0, _overlapSampleCount - actual);

            for (var i = _committedInWindow.Count - 1; i >= 0; i--)
            {
                var shifted = _committedInWindow[i].WindowEndOffsetSamples - actual;
                if (shifted <= 0)
                {
                    _committedInWindow.RemoveAt(i);
                }
                else
                {
                    _committedInWindow[i] = _committedInWindow[i] with { WindowEndOffsetSamples = shifted };
                }
            }

            if (_buffer.Count == 0)
            {
                ChunkStartElapsedMs = 0;
                LatestElapsedMs = 0;
                LastVoiceElapsedMs = 0;
                PendingNewSamples = 0;
                return;
            }

            var consumedMs = sampleRate > 0 ? (long)(actual * 1000.0 / sampleRate) : 0L;
            ChunkStartElapsedMs += consumedMs;
            PendingNewSamples = Math.Max(PendingNewSamples, _buffer.Count - _overlapSampleCount);
        }

        public void Reset()
        {
            _buffer.Clear();
            _committedInWindow.Clear();
            _overlapSampleCount = 0;
            _lastVoiceBufferOffset = 0;
            _lastDecodedBufferOffset = 0;
            _holdingDisputedWindow = false;
            ChunkStartElapsedMs = 0;
            LatestElapsedMs = 0;
            LastVoiceElapsedMs = 0;
            PendingNewSamples = 0;
            PartialText = string.Empty;
            LastCommittedText = string.Empty;
            PreviousFreshUnits = Array.Empty<LiveWordsUnit>();
        }
    }
}
