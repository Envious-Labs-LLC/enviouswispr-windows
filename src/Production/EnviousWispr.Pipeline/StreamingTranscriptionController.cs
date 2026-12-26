using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Pipeline;

/// <summary>
/// The shell's half of streaming transcription: the final engine it built, the capture it can sample,
/// and whether Live Preview - which stands streaming down - is on.
/// </summary>
public interface IStreamingTranscriptionEffects
{
    /// <summary>The user's Live Preview switch, read when a recording starts.</summary>
    bool LivePreviewEnabled { get; }

    /// <summary>
    /// True when Live Preview actively holds the same runtime hardware resource (CPU or Accelerator) as
    /// final ASR, so streaming yields rather than contending without an arbiter lease.
    /// </summary>
    bool YieldsToLivePreview => false;

    /// <summary>The final speech engine in force, or null when none is loaded.</summary>
    ITranscriptionEngine? Engine { get; }

    /// <summary>The take so far, or null when the capture in force cannot be sampled.</summary>
    IAudioSnapshotSource? Audio { get; }

    /// <summary>True while startup ASR warmup is still initializing.</summary>
    bool IsEngineInitializing => false;

    /// <summary>Waits until startup ASR warmup finishes before reading <see cref="Engine"/> and <see cref="YieldsToLivePreview"/>.</summary>
    Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Transcribes finished parts of a recording while the user is still speaking, and at the release
/// transcribes only what it did not already cover, joining the two. Runs without a window.
/// </summary>
/// <remarks>
/// ITS WORST CASE IS TODAY'S BEHAVIOUR, and that is the design rather than a safety net bolted on. The
/// full audio is kept regardless; the streamed text is only USED if every commit succeeded. Any
/// failure - a dead worker, a cancelled request, an exception - clears the usable flag and the release
/// transcribes the whole take exactly as it always did. Dictation working is the first rule this
/// product has, and a speed feature must not be able to break it.
///
/// ONE NARROW EXCEPTION, AND IT IS A KNOWN LIMIT (#578). A loud stretch that comes back with no words is
/// not a failure: it is read once more together with the speech after it. A stretch with no words in that
/// second reading either, while the stretch beside it waits its turn, is left without words. A long
/// noise gives several such stretches in a row, and reading the whole take for it cost many seconds.
///
/// SO THERE IS NO SETTING. A change that cannot make things worse does not need one, and every switch
/// added is a thing a user has to understand before they benefit.
///
/// COORDINATED WITH LIVE PREVIEW. When Live Preview is enabled, streaming keeps anchoring finished
/// quiet-valley chunks into the committed prefix so preview only decodes the trailing uncommitted window.
///
/// ONE OWNER FOR THE BUFFER AND THE JOIN. The committed text, the sample the commits reach, and the
/// usable flag are written by the loop and read by the release; they live together so the release
/// reads the loop's last word and not a shell field somebody else could reset. The loop has been
/// stopped before the release reads - the finalisation stops it first - so the reads are of settled
/// state, and the join checks its conditions again anyway, because this is the last place to refuse.
/// </remarks>
public sealed partial class StreamingTranscriptionController
{
    /// <summary>How often the loop looks for a stretch it can commit.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a pause has to be before the words in front of it are finished.</summary>
    private static readonly TimeSpan SegmentPause = TimeSpan.FromMilliseconds(400);

    private readonly IStreamingTranscriptionEffects _effects;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _clock;
    private readonly UatRuntimePhaseJournal? _phaseJournal;
    private readonly InSessionAudioSalvageBuffer? _salvageBuffer;
    private readonly StreamingTranscriptAccumulator _streamed = new();
    private readonly object _ownership = new();
    private readonly object _progressSync = new();
    private StreamingWork? _work;
    private bool _workerFailedMidTake;

    private sealed class StreamingWork
    {
        public CancellationTokenSource Scheduling { get; } = new();
        public CancellationTokenSource Request { get; } = new();
        public Task Loop { get; set; } = Task.CompletedTask;
        public bool AdmissionClosed { get; set; }
        public bool CleanupClosed { get; set; }
        public Task? Stop { get; set; }
        public Task? RequestCancellation { get; set; }
        public required Lazy<Task> CancellationDispatch { get; set; }
        public bool OrdinaryStop { get; set; }
        public CancellationToken ProcessingToken { get; set; }
        public Func<TimeSpan>? CleanupRemaining { get; set; }
    }

    private DictationSessionId? _sessionId;
    private Transcript? _lastCommittedTranscript;
    // The one language this take's pieces are held to (#598).
    private DictationLanguage _language;
    private int _streamedThroughSample;
    // Where the stretch waiting to be read again ends; past _streamedThroughSample only while one waits (#578).
    private int _carriedThroughSample;
    private int _lastSnapshotSamples;
    // A stretch with no answer that the head start cannot keep: the release reads the whole take.
    private bool _hadEmptySegment;
    private bool _usable;

    public StreamingTranscriptionController(
        IStreamingTranscriptionEffects effects,
        IAppLogger logger,
        TimeProvider clock,
        UatRuntimePhaseJournal? phaseJournal = null,
        InSessionAudioSalvageBuffer? salvageBuffer = null)
    {
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clock);
        _effects = effects;
        _logger = logger;
        _clock = clock;
        _language = new DictationLanguage(clock);
        _phaseJournal = phaseJournal ?? UatRuntimePhaseJournal.FromEnvironment();
        _salvageBuffer = salvageBuffer;
    }

    internal InSessionAudioSalvageBuffer? SalvageBuffer => _salvageBuffer;

    /// <summary>Whether a streaming loop has been started and not yet stopped.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_ownership)
            {
                return _work is not null;
            }
        }
    }

    /// <summary>The loop, so a test can wait for one that ends on its own rather than poll for it.</summary>
    internal Task? Loop
    {
        get
        {
            lock (_ownership)
            {
                return _work?.Loop;
            }
        }
    }

    /// <summary>Returns a thread-safe snapshot of committed streaming progress for preview coordination.</summary>
    public StreamingProgressSnapshot? SnapshotProgress()
    {
        lock (_progressSync)
        {
            if (_sessionId is not { } sessionId)
            {
                return null;
            }

            return new StreamingProgressSnapshot(
                sessionId.Value,
                _streamedThroughSample,
                _streamed.ToString());
        }
    }

    /// <summary>Forgets the last take and starts committing this one when engine and capture are available.</summary>
    public void Start(DictationSessionId sessionId)
    {
        lock (_ownership)
        {
            // An unfinished stop owns the buffer even when its loop has ended.
            if (_work is not null)
            {
                _logger.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    AppEventCode.StreamingAbandoned,
                    AppFailureCategory.RuntimeWorker,
                    ErrorCode: AppErrorCode.RuntimeResourceBusy));
                return;
            }

            lock (_progressSync)
            {
                _streamed.Clear();
                _lastCommittedTranscript = null;
                _language = new DictationLanguage(_clock);
                _streamedThroughSample = 0;
                _carriedThroughSample = 0;
                _sessionId = sessionId;
            }

            _lastSnapshotSamples = 0;
            _hadEmptySegment = false;
            _usable = false;
            _workerFailedMidTake = false;
            _salvageBuffer?.BeginSession(sessionId);
            if (_effects.Audio is not { } snapshots)
            {
                return;
            }

            var isInitializing = _effects.IsEngineInitializing;
            if (!isInitializing && (_effects.YieldsToLivePreview || _effects.Engine is not { }))
            {
                return;
            }

            var engine = isInitializing ? null : _effects.Engine;
            _usable = true;
            StreamingWork work = null!;
            work = new StreamingWork
            {
                // The processing callback only schedules this owned dispatch. It never waits on
                // the ownership lock or on native cancellation callbacks on the cancelling thread.
                CancellationDispatch = new Lazy<Task>(() => Task.Run(() => RequestCancellation(work))),
            };
            _work = work;
            work.Loop = RunAsync(snapshots, engine, sessionId, work);
        }
    }

    private async Task RunAsync(
        IAudioSnapshotSource snapshots,
        ITranscriptionEngine? engine,
        DictationSessionId sessionId,
        StreamingWork work)
    {
        var cancellationToken = work.Scheduling.Token;
        // Every flow that serves a dictation opens the scope for itself. Inheriting one would in
        // fact work here - a child async flow keeps the AsyncLocal value it captured even after the
        // caller disposes its own scope - and that is exactly why this does not rely on it: the
        // join would then be a property of who happened to call whom, invisible at this method and
        // unprovable by anything. Opening it here makes it a property of this flow, which a gate
        // can check. One line per flow, and the flows are the methods that take a session id.
        using var dictation = DictationScope.Begin(sessionId.Value);
        SpeechSegmenter? segmenter = null;

        try
        {
            if (engine is null)
            {
                await _effects.WaitUntilEngineReadyAsync(cancellationToken).ConfigureAwait(false);
                if (_effects.YieldsToLivePreview || _effects.Engine is not { } readyEngine)
                {
                    lock (_ownership)
                    {
                        _usable = false;
                    }

                    return;
                }

                engine = readyEngine;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(PollInterval, _clock, cancellationToken).ConfigureAwait(false);
                lock (_ownership)
                {
                    if (work.AdmissionClosed)
                    {
                        break;
                    }
                }

                int snapshotStartSample;
                int totalCapturedSamples;
                ReadOnlyMemory<float> snapshotSamples;
                int snapshotSampleRate;
                int snapshotChannels;
                if (snapshots is IAudioIncrementalSnapshotSource incremental)
                {
                    var incrementalSnapshot = incremental.GetSnapshotFrom(_streamedThroughSample);
                    if (incrementalSnapshot is null ||
                        incrementalSnapshot.SessionId != sessionId ||
                        incrementalSnapshot.Samples.IsEmpty)
                    {
                        continue;
                    }

                    snapshotStartSample = incrementalSnapshot.StartSample;
                    totalCapturedSamples = incrementalSnapshot.TotalCapturedSamples;
                    snapshotSamples = incrementalSnapshot.Samples;
                    snapshotSampleRate = incrementalSnapshot.SampleRate;
                    snapshotChannels = 1;
                }
                else
                {
                    // Legacy fallback for snapshot-only sources: request the whole buffer.
                    var snapshot = snapshots.GetSnapshot(TimeSpan.MaxValue);
                    if (snapshot is null || snapshot.SessionId != sessionId)
                    {
                        continue;
                    }

                    snapshotStartSample = 0;
                    totalCapturedSamples = snapshot.Samples.Length;
                    snapshotSamples = snapshot.Samples;
                    snapshotSampleRate = snapshot.SampleRate;
                    snapshotChannels = snapshot.Channels;
                }

                // THE SEGMENTER LEARNS THE RATE FROM THE AUDIO IT SEGMENTS, at the first snapshot,
                // rather than assuming the capture's target rate from a project this one does not
                // reference. The rate does not change within a take.
                _salvageBuffer?.RetainSliceFrom(
                    sessionId,
                    snapshotStartSample,
                    snapshotSamples,
                    snapshotSampleRate,
                    snapshotChannels);
                segmenter ??= new SpeechSegmenter(snapshotSampleRate, SegmentPause);
                // A carried stretch is sent again, so the next pause is looked for after it, not inside it.
                // It is still unread, so the minute without a pause is counted from its start (#591).
                var carriesStretch = _carriedThroughSample > _streamedThroughSample;
                var localCommitted = Math.Max(
                    0,
                    (carriesStretch ? _carriedThroughSample : _streamedThroughSample) - snapshotStartSample);
                var localCommit = StreamingCommitPlanner.NextCommit(
                    snapshotSamples.Span,
                    snapshotSampleRate,
                    localCommitted,
                    segmenter,
                    heldFrom: carriesStretch ? Math.Max(0, _streamedThroughSample - snapshotStartSample) : null);
                if (localCommit is not { } localRange)
                {
                    continue;
                }

                var newStartSample = snapshotStartSample + localRange.StartSample;
                var newEndSample = snapshotStartSample + localRange.EndSample;
                var range = new StreamingCommit(
                    carriesStretch ? _streamedThroughSample : newStartSample, newEndSample, localRange.ByTheClock);
                // NO PIECE IS LONGER THAN THE RELEASE READ'S (#591). A held stretch and what follows it can pass
                // a minute, and so can a pause found late, while an earlier piece was still being read. What is
                // sent is then what the release read would send from the same start, and what is left over,
                // which may be the end of the held stretch, goes with the next piece.
                if (range.LengthSamples > snapshotSampleRate * AudioQuietCut.MaximumPieceSeconds)
                {
                    var length = AudioQuietCut.NextPieceLength(
                        snapshotSamples.Span[(range.StartSample - snapshotStartSample)..], atEnd: false, snapshotSampleRate);
                    range = new StreamingCommit(range.StartSample, range.StartSample + length, ByTheClock: true);
                }

                var slice = snapshotSamples.Slice(range.StartSample - snapshotStartSample, range.LengthSamples);
                var newSlice = snapshotSamples.Slice(localRange.StartSample, localRange.LengthSamples);
                var coverage = _phaseJournal is not null
                    ? segmenter.MeasureCoverage(snapshotSamples.Span, range.StartSample - snapshotStartSample, range.EndSample - snapshotStartSample)
                    : default;
                var remainingInSnapshot = Math.Max(0, totalCapturedSamples - range.EndSample);
                var sampleRate = snapshotSampleRate > 0 ? (int?)snapshotSampleRate : null;
                var segmentStarted = _clock.GetTimestamp();
                using var correlation = UatRuntimePhaseJournal.BeginRequestCorrelation(out var requestId);
                Task<Transcript> request;
                lock (_ownership)
                {
                    // Selection alone is not admission: stop and issue share this boundary.
                    if (work.AdmissionClosed)
                    {
                        break;
                    }

                    _phaseJournal?.Record(
                        UatRuntimePhase.StreamingSegmentAdmitted,
                        sessionId.Value,
                        requestId: requestId,
                        startSample: range.StartSample,
                        endSample: range.EndSample,
                        coveredSamples: _streamedThroughSample,
                        remainingSamples: remainingInSnapshot,
                        speechSamples: coverage.SpeechSamples,
                        silenceSamples: coverage.SilenceSamples,
                        sampleRate: sampleRate);
                    var segmentAudio = new CapturedAudio(sessionId, slice, snapshotSampleRate, snapshotChannels);
                    var speech = engine;
                    request = _language.ReadAsync(
                        segmentAudio,
                        (audio, token) => DecodePieceAsync(
                            speech, audio, singleAttemptForSalvage: true, pieceInvoker: null, token),
                        work.Request.Token);
                }

                Transcript transcript;
                try
                {
                    transcript = await request.ConfigureAwait(false);
                    work.Request.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    _phaseJournal?.Record(
                        UatRuntimePhase.StreamingSegmentCancelled,
                        sessionId.Value,
                        requestId: correlation.RequestId,
                        startSample: range.StartSample,
                        endSample: range.EndSample,
                        coveredSamples: _streamedThroughSample,
                        remainingSamples: remainingInSnapshot,
                        speechSamples: coverage.SpeechSamples,
                        silenceSamples: coverage.SilenceSamples,
                        sampleRate: sampleRate);
                    throw;
                }
                catch (Exception exception) when (
                    exception is not (StackOverflowException or OutOfMemoryException))
                {
                    _phaseJournal?.Record(
                        UatRuntimePhase.StreamingSegmentFailed,
                        sessionId.Value,
                        requestId: correlation.RequestId,
                        startSample: range.StartSample,
                        endSample: range.EndSample,
                        coveredSamples: _streamedThroughSample,
                        remainingSamples: remainingInSnapshot,
                        speechSamples: coverage.SpeechSamples,
                        silenceSamples: coverage.SilenceSamples,
                        sampleRate: sampleRate);
                    throw;
                }

                var segmentElapsedMs = (long)_clock.GetElapsedTime(segmentStarted).TotalMilliseconds;
                var isSegmentEmpty = string.IsNullOrWhiteSpace(transcript.Text);
                // Nobody spoke is an answer, not a miss: no engine ran, so none missed words (#552).
                var isUnanswered = isSegmentEmpty && !transcript.NobodySpoke;
                var newStretchIsVoiced = !AudioQuietCut.IsBelowVoicedFloor(newSlice.Span);
                lock (_progressSync)
                {
                    if (isUnanswered && transcript.DegradedError is null && newStretchIsVoiced && !range.ByTheClock)
                    {
                        // A loud stretch with no words is read once more, together with the speech after it
                        // (#578). Only the newest one waits: what stood before it has now been read twice.
                        // A piece cut by the clock is not held: the release read reads that same audio once,
                        // and a minute of noise with nobody in it comes back empty (#591).
                        _streamedThroughSample = newStartSample;
                        _carriedThroughSample = newEndSample;
                    }
                    else
                    {
                        if (isUnanswered && transcript.DegradedError is not null)
                        {
                            _hadEmptySegment = true;
                        }
                        else if (isSegmentEmpty)
                        {
                            // Quiet stretches that decode empty cleanly preserve committed chunks (F11).
                            _lastCommittedTranscript ??= transcript;
                        }
                        else
                        {
                            _streamed.Append(transcript.Text, PieceSeamCasing.For(transcript));
                            _lastCommittedTranscript = _lastCommittedTranscript is { UsedFallback: true } prior && !transcript.UsedFallback
                                ? transcript with { UsedFallback = true, DegradedError = prior.DegradedError }
                                : transcript;
                        }

                        _streamedThroughSample = range.EndSample;
                        _carriedThroughSample = 0;
                    }
                }

                _lastSnapshotSamples = totalCapturedSamples;
                _phaseJournal?.Record(
                    UatRuntimePhase.StreamingSegmentReturned,
                    sessionId.Value,
                    requestId: correlation.RequestId,
                    startSample: range.StartSample,
                    endSample: range.EndSample,
                    coveredSamples: _streamedThroughSample,
                    remainingSamples: remainingInSnapshot,
                    speechSamples: coverage.SpeechSamples,
                    silenceSamples: coverage.SilenceSamples,
                    sampleRate: sampleRate);
                _logger.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    isSegmentEmpty
                        ? AppEventCode.StreamingSegmentEmpty
                        : AppEventCode.StreamingSegmentCommitted,
                    ElapsedMilliseconds: segmentElapsedMs));
            }
        }
        catch (OperationCanceledException)
        {
            // The recording ended, which is the ordinary case. What has been committed so far
            // stays usable - the ranges already transcribed are still correct.
        }
        catch (Exception exception) when (
            exception is not (StackOverflowException or OutOfMemoryException))
        {
            // ANY failure gives up on the head start entirely rather than delivering a partial
            // transcript. Half a dictation is worse than a slow one.
            _usable = false;
            if (engine is ISalvageableWorkerEngine salvage && salvage.IsRetryableWorkerDeath(exception))
            {
                _workerFailedMidTake = true;
                SnapshotAndFreezeForSalvage(sessionId, salvage.CurrentWorkerGeneration, "streaming-worker-death");
            }
            // THE CAUGHT EXCEPTION IS READ RATHER THAN DISCARDED. This handler used to assert
            // AsrUnavailable whatever had happened, so a busy runtime, a dead worker and a missing
            // model pack wrote one identical line and no log could tell them apart. The engine
            // already carries the code it failed with, so the category is now observed instead of
            // chosen when the handler was written.
            var error = (exception as TranscriptionEngineException)?.Error;
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.StreamingAbandoned,
                // UNKNOWN WHEN THE EXCEPTION IS UNTYPED, because the catch takes almost anything -
                // a disposed runtime, a memory-mapped read, an infrastructure fault - and calling
                // all of those AsrUnavailable is the same false assertion this change removed for
                // the typed case.
                error is null ? AppFailureCategory.Unknown : AppFailureCategories.For(error),
                ErrorCode: error?.Code));
        }
    }

    /// <summary>
    /// Closes admission for new streaming polls or segment requests while leaving any already-issued
    /// segment request running until ordinary completion or stop joins it.
    /// </summary>
    public void CloseAdmission()
    {
        lock (_ownership)
        {
            if (_work is not { } work || work.CleanupClosed)
            {
                return;
            }

            work.AdmissionClosed = true;
        }
    }

    /// <summary>Cancels active speech work and joins the same owned stop.</summary>
    public Task<StopOutcome> StopAsync() => StopAsync(deadline: null);

    /// <summary>Cancels active speech work; unfinished callbacks and work remain owned.</summary>
    public Task<StopOutcome> StopAsync(TimeSpan? deadline, CancellationToken cancellationToken = default) =>
        StopOwnedAsync(deadline, ordinary: false, cleanupRemaining: null, CancellationToken.None, cancellationToken);

    /// <summary>
    /// Stops admission while issued speech work finishes under the original processing deadline.
    /// Only cancellation or post-processing cleanup starts the shared cleanup allowance. An expired
    /// observation never means that native work or its cancellation callbacks have ended.
    /// </summary>
    public Task<StopOutcome> CompleteOrdinaryAsync(Func<TimeSpan> cleanupRemaining, CancellationToken processingToken)
    {
        ArgumentNullException.ThrowIfNull(cleanupRemaining);
        return StopOwnedAsync(null, ordinary: true, cleanupRemaining, processingToken, CancellationToken.None);
    }

    private async Task<StopOutcome> StopOwnedAsync(
        TimeSpan? deadline,
        bool ordinary,
        Func<TimeSpan>? cleanupRemaining,
        CancellationToken processingToken,
        CancellationToken waitCancellation)
    {
        if (deadline is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero);
        }

        _phaseJournal?.Record(UatRuntimePhase.StopEntered, DictationScope.Current, coveredSamples: _streamedThroughSample);
        StreamingWork work;
        Task stop;
        lock (_ownership)
        {
            if (_work is not { } current)
            {
                _phaseJournal?.Record(UatRuntimePhase.StopCompleted, DictationScope.Current, coveredSamples: _streamedThroughSample);
                return StopOutcome.Completed;
            }

            work = current;
            if (!ordinary)
            {
                RequestCancellation(work);
            }

            if (work.Stop is null)
            {
                work.AdmissionClosed = true;
                work.OrdinaryStop = ordinary;
                work.ProcessingToken = processingToken;
                work.CleanupRemaining = cleanupRemaining;
                var schedulingCancellation = work.Scheduling.CancelAsync();
                work.Stop = FinishStopAsync(work, schedulingCancellation, ordinary, processingToken);
            }

            stop = work.Stop;
        }

        try
        {
            if (ordinary && work.OrdinaryStop)
            {
                try
                {
                    await stop.WaitAsync(work.ProcessingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (work.ProcessingToken.IsCancellationRequested)
                {
                    return await BoundedJoin.JoinAsync(stop, work.CleanupRemaining!(), _clock, CancellationToken.None).ConfigureAwait(false);
                }

                return StopOutcome.Completed;
            }

            // An abort that won the first-stop boundary cannot be revived by an ordinary caller.
            return await BoundedJoin
                .JoinAsync(stop, ordinary ? cleanupRemaining!() : deadline, _clock, waitCancellation)
                .ConfigureAwait(false);
        }
        finally
        {
            if (stop.IsCompleted)
            {
                try
                {
                    // Completion may race a timed-out wait. Observe the actual ending before release.
                    await stop.ConfigureAwait(false);
                }
                finally
                {
                    var completedOwnedWork = false;
                    lock (_ownership)
                    {
                        if (ReferenceEquals(_work, work))
                        {
                            _work = null;
                            work.Scheduling.Dispose();
                            work.Request.Dispose();
                            completedOwnedWork = true;
                        }
                    }

                    if (completedOwnedWork)
                    {
                        _phaseJournal?.Record(UatRuntimePhase.StopCompleted, DictationScope.Current, coveredSamples: _streamedThroughSample);
                    }
                }
            }
        }
    }

    // Joins only the stop already owned; never escalates or creates another cleanup operation.
    internal async Task<StopOutcome> JoinOwnedStopAsync()
    {
        StreamingWork? work;
        Task? stop;
        lock (_ownership)
        {
            work = _work;
            if (work is null)
            {
                return StopOutcome.Completed;
            }

            stop = work.Stop;
            if (stop is null)
            {
                return StopOutcome.StillRunning;
            }
        }

        try
        {
            await stop.ConfigureAwait(false);
            return StopOutcome.Completed;
        }
        finally
        {
            if (stop.IsCompleted)
            {
                var completedOwnedWork = false;
                lock (_ownership)
                {
                    if (ReferenceEquals(_work, work))
                    {
                        _work = null;
                        work.Scheduling.Dispose();
                        work.Request.Dispose();
                        completedOwnedWork = true;
                    }
                }

                if (completedOwnedWork)
                {
                    _phaseJournal?.Record(UatRuntimePhase.StopCompleted, DictationScope.Current, coveredSamples: _streamedThroughSample);
                }
            }
        }
    }

    private void RequestCancellation(StreamingWork work)
    {
        lock (_ownership)
        {
            if (work.CleanupClosed || work.RequestCancellation is not null)
            {
                return;
            }

            work.AdmissionClosed = true;
            work.RequestCancellation = work.Request.CancelAsync();
            _phaseJournal?.Record(UatRuntimePhase.CancellationRequested, DictationScope.Current);
        }
    }

    private async Task FinishStopAsync(
        StreamingWork work,
        Task schedulingCancellation,
        bool ordinary,
        CancellationToken processingToken)
    {
        try
        {
            if (ordinary)
            {
                await using var registration = processingToken.Register(
                    static state => { _ = ((Lazy<Task>)state!).Value; },
                    work.CancellationDispatch);
                try
                {
                    await work.Loop.WaitAsync(processingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (processingToken.IsCancellationRequested)
                {
                    _ = work.CancellationDispatch.Value;
                }
            }
        }
        finally
        {
            try
            {
                await work.Loop.ConfigureAwait(false);
            }
            finally
            {
                // An escaping loop fault still joins its callbacks before stop completion.
                try
                {
                    // The processing registration is already disposed. No dispatch can appear
                    // after this join, and a queued dispatch must finish before CTS disposal.
                    if (work.CancellationDispatch.IsValueCreated)
                    {
                        await work.CancellationDispatch.Value.ConfigureAwait(false);
                    }
                }
                finally
                {
                    Task requestCancellation;
                    lock (_ownership)
                    {
                        work.CleanupClosed = true;
                        requestCancellation = work.RequestCancellation ?? Task.CompletedTask;
                    }

                    await Task.WhenAll(schedulingCancellation, requestCancellation).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Transcribes only what streaming did not already cover, and joins the two.
    /// </summary>
    /// <remarks>
    /// THIS IS WHERE STREAMING PAYS. Everything committed while the user was speaking is already
    /// text, so the release only has to recognise the tail - which is why a long dictation stops
    /// costing a long wait.
    ///
    /// IT FALLS BACK TO THE WHOLE RECORDING ON ANY DOUBT, and the conditions are checked here
    /// rather than trusted from the loop. No head start, a failure flag, or a tail that would be
    /// longer than the audio all mean transcribe everything, exactly as before streaming existed.
    /// Only when the final tail or whole-recording request itself fails without caller cancellation
    /// does it preserve already-committed words as a degraded fallback rather than losing everything.
    ///
    /// THE TAIL'S ENGINE ID AND LANGUAGE ARE THE ONES REPORTED, because they came from the same
    /// engine on the same audio and the committed pieces cannot disagree about them. The token
    /// timings are the tail's alone and are already only used for diagnostics.
    /// </remarks>
    public Task<Transcript> TranscribeUsingAnyHeadStartAsync(
        ITranscriptionEngine engine,
        CapturedAudio audio,
        CancellationToken cancellationToken) =>
        TranscribeUsingAnyHeadStartAsync(engine, audio, singleAttemptForSalvage: false, cancellationToken);

    public async Task<Transcript> TranscribeUsingAnyHeadStartAsync(
        ITranscriptionEngine engine,
        CapturedAudio audio,
        bool singleAttemptForSalvage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(audio);
        lock (_ownership)
        {
            if (_work is not null)
            {
                throw new TranscriptionEngineException(new AppError(
                    AppErrorCode.RuntimeResourceBusy,
                    AppErrorStage.RuntimeWorker,
                    CanRetry: true));
            }
        }
        // The runner that calls this has opened the dictation's scope already; opened again here
        // because the line this writes belongs to the audio's dictation whoever the caller is.
        using var dictation = DictationScope.Begin(audio.SessionId.Value);
        var sameSession = _sessionId == audio.SessionId;
        var headStart = sameSession ? _streamed.ToString() : string.Empty;
        var segmenter = _phaseJournal is not null && audio.SampleRate > 0
            ? new SpeechSegmenter(audio.SampleRate, SegmentPause)
            : null;
        var usable = _usable &&
            !_workerFailedMidTake &&
            !_hadEmptySegment &&
            sameSession &&
            _streamedThroughSample > 0 &&
            (_streamedThroughSample < audio.Samples.Length ||
             (_streamedThroughSample == audio.Samples.Length &&
              audio.Outcome == AudioCaptureOutcome.Completed)) &&
            audio.Samples.Length >= _lastSnapshotSamples &&
            !string.IsNullOrWhiteSpace(headStart);

        // What the release does without a head start, and what it falls back to.
        async Task<Transcript> ReadWholeTakeAsync()
        {
            try
            {
                return await TranscribeWholeAudioAsync(
                        engine,
                        audio,
                        segmenter,
                        sameSession ? _streamedThroughSample : 0,
                        cancellationToken,
                        singleAttemptForSalvage: singleAttemptForSalvage)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception exception) when (
                CanPreserveCommittedHeadStart(audio, headStart, sameSession, engine, singleAttemptForSalvage, exception, cancellationToken))
            {
                return PreserveCommittedHeadStart(audio.SessionId, headStart, engine.EngineId, exception);
            }
        }

        if (!usable)
        {
            return await ReadWholeTakeAsync().ConfigureAwait(false);
        }

        var remainingSamples = audio.Samples.Length - _streamedThroughSample;
        if (remainingSamples == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _phaseJournal?.Record(
                UatRuntimePhase.FinalTailSkipped,
                audio.SessionId.Value,
                startSample: _streamedThroughSample,
                endSample: audio.Samples.Length,
                coveredSamples: _streamedThroughSample,
                remainingSamples: 0,
                speechSamples: 0,
                silenceSamples: 0,
                sampleRate: audio.SampleRate > 0 ? audio.SampleRate : null);
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.StreamingHeadStartUsed,
                ElapsedMilliseconds: 0));
            return _language.Stamp(new Transcript(
                audio.SessionId,
                headStart,
                _lastCommittedTranscript?.EngineId ?? engine.EngineId,
                TokenTimings: _lastCommittedTranscript?.TokenTimings ?? [],
                UsedFallback: _lastCommittedTranscript?.UsedFallback ?? false,
                DegradedError: _lastCommittedTranscript?.DegradedError,
                DetectedLanguage: _lastCommittedTranscript?.DetectedLanguage,
                RecognitionLanguage: _lastCommittedTranscript?.RecognitionLanguage));
        }

        var tailCoverage = segmenter?.MeasureCoverage(audio.Samples.Span, _streamedThroughSample, audio.Samples.Length)
            ?? default;
        var tailAudio = audio with
        {
            Samples = audio.Samples[_streamedThroughSample..],
        };
        var tailStarted = _clock.GetTimestamp();
        Transcript tail;
        try
        {
            using var tailCorrelation = UatRuntimePhaseJournal.BeginRequestCorrelation(out var tailRequestId);
            _phaseJournal?.Record(
                UatRuntimePhase.FinalTailDispatched,
                audio.SessionId.Value,
                requestId: tailRequestId,
                startSample: _streamedThroughSample,
                endSample: audio.Samples.Length,
                coveredSamples: _streamedThroughSample,
                remainingSamples: remainingSamples,
                speechSamples: tailCoverage.SpeechSamples,
                silenceSamples: tailCoverage.SilenceSamples,
                sampleRate: audio.SampleRate > 0 ? audio.SampleRate : null);
            // The tail goes on from the pieces. A copy, so a tail that fails adds nothing to what was typed.
            // Its end is compared with the whole take (#609), unless a stretch still waits to be read again:
            // the tail is that stretch's second reading (#578).
            tail = await TranscribePossiblyLongAudioAsync(
                    engine,
                    tailAudio,
                    cancellationToken,
                    singleAttemptForSalvage: singleAttemptForSalvage,
                    language: _language.Copy(),
                    endingOf: _carriedThroughSample > _streamedThroughSample ? null : audio.Samples)
                .ConfigureAwait(false);
            _phaseJournal?.Record(
                UatRuntimePhase.FinalTailReturned,
                audio.SessionId.Value,
                requestId: tailCorrelation.RequestId,
                startSample: _streamedThroughSample,
                endSample: audio.Samples.Length,
                coveredSamples: audio.Samples.Length,
                remainingSamples: 0,
                speechSamples: tailCoverage.SpeechSamples,
                silenceSamples: tailCoverage.SilenceSamples,
                sampleRate: audio.SampleRate > 0 ? audio.SampleRate : null);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (TranscriptionEngineException exception) when (
            exception.Error.Code == AppErrorCode.TranscriptionInputTooShort &&
            exception.Error.Stage == AppErrorStage.FinalAsr)
        {
            if (IsRunning)
            {
                // An unfinished stop still owns the loop; it may admit or finish engine work.
                // This refusal must not start another request while that ownership remains.
                throw;
            }

            // This precise error is emitted before native admission. Other errors do not promise
            // that the runtime is safe to reuse, so they never enter this recovery path.
            _usable = false;
            _logger.Write(new AppLogEntry(
                _clock.GetUtcNow(),
                AppEventCode.StreamingAbandoned,
                AppFailureCategories.For(exception.Error),
                ErrorCode: exception.Error.Code));
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await TranscribeWholeAudioAsync(
                        engine,
                        audio,
                        segmenter,
                        _streamedThroughSample,
                        cancellationToken,
                        applyShortQuietFloorGate: false,
                        allowDegradedLeadSalvage: false,
                        singleAttemptForSalvage: singleAttemptForSalvage)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception wholeException) when (
                CanPreserveCommittedHeadStart(audio, headStart, sameSession, engine, singleAttemptForSalvage, wholeException, cancellationToken))
            {
                return PreserveCommittedHeadStart(audio.SessionId, headStart, engine.EngineId, wholeException);
            }
        }
        catch (Exception exception) when (
            CanPreserveCommittedHeadStart(audio, headStart, sameSession, engine, singleAttemptForSalvage, exception, cancellationToken))
        {
            return PreserveCommittedHeadStart(audio.SessionId, headStart, engine.EngineId, exception);
        }

        // A stretch still waiting, and a tail with no words: the tail was mostly that audio again, so it had
        // no real second reading. Read the whole take rather than lose the last sentence (#578).
        if (_carriedThroughSample > _streamedThroughSample && string.IsNullOrWhiteSpace(tail.Text))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await ReadWholeTakeAsync().ConfigureAwait(false);
        }

        var tailElapsedMs = (long)_clock.GetElapsedTime(tailStarted).TotalMilliseconds;
        var joined = new StreamingTranscriptAccumulator();
        joined.Append(headStart);
        joined.Append(tail.Text, PieceSeamCasing.For(tail));

        _logger.Write(new AppLogEntry(
            _clock.GetUtcNow(),
            AppEventCode.StreamingHeadStartUsed,
            ElapsedMilliseconds: tailElapsedMs));

        var usedFallback = tail.UsedFallback || (_lastCommittedTranscript?.UsedFallback ?? false);
        var degradedError = tail.DegradedError ?? _lastCommittedTranscript?.DegradedError;
        // A last piece with no words says nothing about the language: the typed words carry it.
        var wordless = string.IsNullOrWhiteSpace(tail.Text) ? _lastCommittedTranscript : null;
        return tail with
        {
            Text = joined.ToString(),
            NobodySpoke = false,
            UsedFallback = usedFallback,
            DegradedError = degradedError,
            DetectedLanguage = tail.DetectedLanguage ?? _lastCommittedTranscript?.DetectedLanguage,
            RecognitionLanguage = tail.RecognitionLanguage ?? _lastCommittedTranscript?.RecognitionLanguage,
            // With the certainty it was heard with, so an unsure language does not count toward offering to lock it.
            DetectedLanguageConfidence = tail.DetectedLanguageConfidence ?? wordless?.DetectedLanguageConfidence,
        };
    }

    private async Task<Transcript> TranscribeWholeAudioAsync(
        ITranscriptionEngine engine,
        CapturedAudio audio,
        SpeechSegmenter? segmenter,
        int coveredSamples,
        CancellationToken cancellationToken,
        bool applyShortQuietFloorGate = true,
        bool allowDegradedLeadSalvage = true,
        bool singleAttemptForSalvage = false)
    {
        using var dictation = DictationScope.Begin(audio.SessionId.Value);
        var wholeCoverage = segmenter?.MeasureCoverage(audio.Samples.Span, 0, audio.Samples.Length)
            ?? default;
        using var wholeCorrelation = UatRuntimePhaseJournal.BeginRequestCorrelation(out var wholeRequestId);
        _phaseJournal?.Record(
            UatRuntimePhase.FinalWholeAudioDispatched,
            audio.SessionId.Value,
            requestId: wholeRequestId,
            startSample: 0,
            endSample: audio.Samples.Length,
            coveredSamples: Math.Clamp(coveredSamples, 0, audio.Samples.Length),
            remainingSamples: audio.Samples.Length,
            speechSamples: wholeCoverage.SpeechSamples,
            silenceSamples: wholeCoverage.SilenceSamples,
            sampleRate: audio.SampleRate > 0 ? audio.SampleRate : null);

        Transcript? transcript = null;
        TranscriptionEngineException? initialFailure = null;
        try
        {
            transcript = await TranscribePossiblyLongAudioAsync(
                    engine,
                    audio,
                    cancellationToken,
                    applyShortQuietFloorGate,
                    singleAttemptForSalvage,
                    language: new DictationLanguage(_clock))
                .ConfigureAwait(false);
        }
        catch (TranscriptionEngineException exception) when (
            allowDegradedLeadSalvage &&
            !cancellationToken.IsCancellationRequested &&
            exception.Error.Code != AppErrorCode.RuntimeResourceBusy &&
            !(singleAttemptForSalvage && engine is ISalvageableWorkerEngine salvage && salvage.IsRetryableWorkerDeath(exception)))
        {
            initialFailure = exception;
        }

        if (allowDegradedLeadSalvage &&
            !audio.Samples.IsEmpty &&
            !cancellationToken.IsCancellationRequested &&
            (transcript is null || string.IsNullOrWhiteSpace(transcript.Text)) &&
            // Nobody spoke is an answer, not a miss: a trimmed copy could slip past the check (#552).
            transcript?.NobodySpoke != true &&
            !(singleAttemptForSalvage && initialFailure is not null && engine is ISalvageableWorkerEngine salvageForLead && salvageForLead.IsRetryableWorkerDeath(initialFailure)))
        {
            var salvaged = await AttemptDegradedLeadSalvageAsync(engine, audio, cancellationToken)
                .ConfigureAwait(false);
            if (salvaged is not null)
            {
                transcript = initialFailure is not null && !salvaged.UsedFallback
                    ? salvaged with { UsedFallback = true, DegradedError = initialFailure.Error }
                    : salvaged;
            }
        }

        if (transcript is null)
        {
            throw initialFailure ?? new TranscriptionEngineException(new AppError(
                AppErrorCode.TranscriptionFailed,
                AppErrorStage.FinalAsr,
                CanRetry: true));
        }

        _phaseJournal?.Record(
            UatRuntimePhase.FinalWholeAudioReturned,
            audio.SessionId.Value,
            requestId: wholeCorrelation.RequestId,
            startSample: 0,
            endSample: audio.Samples.Length,
            coveredSamples: audio.Samples.Length,
            remainingSamples: 0,
            speechSamples: wholeCoverage.SpeechSamples,
            silenceSamples: wholeCoverage.SilenceSamples,
            sampleRate: audio.SampleRate > 0 ? audio.SampleRate : null);
        return transcript;
    }

    private static async Task<Transcript?> AttemptDegradedLeadSalvageAsync(
        ITranscriptionEngine engine,
        CapturedAudio audio,
        CancellationToken cancellationToken)
    {
        using var dictation = DictationScope.Begin(audio.SessionId.Value);
        var sampleRate = audio.SampleRate > 0 ? audio.SampleRate : AudioQuietCut.DefaultSampleRate;
        var candidates = AudioQuietCut.FindDegradedLeadTrimCandidates(audio.Samples.Span, sampleRate);
        if (candidates.Count == 0)
        {
            return null;
        }

        foreach (var trimOffset in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (trimOffset <= 0 || trimOffset >= audio.Samples.Length)
            {
                continue;
            }

            var trimmed = audio with { Samples = audio.Samples[trimOffset..] };
            try
            {
                var attempt = await TranscribePossiblyLongAudioAsync(
                        engine,
                        trimmed,
                        cancellationToken,
                        applyShortQuietFloorGate: false)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(attempt.Text))
                {
                    return attempt;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TranscriptionEngineException)
            {
                // Try the next ladder offset cleanly.
            }
        }

        return null;
    }

    private static async Task<Transcript> TranscribePossiblyLongAudioAsync(
        ITranscriptionEngine engine,
        CapturedAudio audio,
        CancellationToken cancellationToken,
        bool applyShortQuietFloorGate = false,
        bool singleAttemptForSalvage = false,
        Func<CapturedAudio, CancellationToken, Task<Transcript>>? pieceInvoker = null,
        DictationLanguage? language = null,
        ReadOnlyMemory<float>? endingOf = null)
    {
        using var dictation = DictationScope.Begin(audio.SessionId.Value);
        // One instance for one reading of one dictation: a reading of the whole take again starts its own.
        language ??= new DictationLanguage();
        Task<Transcript> ReadPieceAsync(CapturedAudio pieceAudio, CancellationToken token) =>
            DecodePieceAsync(engine, pieceAudio, singleAttemptForSalvage, pieceInvoker, token);
        var sampleRate = audio.SampleRate > 0 ? audio.SampleRate : AudioQuietCut.DefaultSampleRate;
        var maxPieceSamples = checked(sampleRate * AudioQuietCut.MaximumPieceSeconds);
        // THE LAST PIECE OF A DICTATION THAT ALREADY HAS WORDS: quiet against the whole of it, it is read only for
        // a clear voice, so Whisper writes no line over room tone or a breath (#609).
        CapturedAudio Ending(CapturedAudio last) =>
            endingOf is { } take && AudioQuietCut.IsQuietAgainst(last.Samples.Span, take.Span, sampleRate)
                ? last with { ClearVoiceOnly = true }
                : last;
        if (audio.Samples.Length <= maxPieceSamples)
        {
            if (applyShortQuietFloorGate &&
                !audio.Samples.IsEmpty &&
                AudioQuietCut.IsBelowVoicedFloor(audio.Samples.Span) &&
                !AudioQuietCut.EvaluateTailPreserve(audio.Samples.Span, sampleRate).ShouldPreserve)
            {
                return new Transcript(audio.SessionId, string.Empty, engine.EngineId);
            }

            return language.Stamp(await language.ReadAsync(Ending(audio), ReadPieceAsync, cancellationToken)
                .ConfigureAwait(false));
        }

        var assembled = new StreamingTranscriptAccumulator();
        Transcript? firstTranscript = null;
        var usedFallback = false;
        var nobodySpoke = true;
        AppError? degradedError = null;
        var offset = 0;

        while (offset < audio.Samples.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = audio.Samples.Span[offset..];
            var pieceLength = AudioQuietCut.NextPieceLength(remaining, atEnd: true, sampleRate);
            if (pieceLength <= 0)
            {
                break;
            }

            var piece = audio.Samples.Slice(offset, pieceLength);
            offset += pieceLength;
            if (AudioQuietCut.IsBelowVoicedFloor(piece.Span))
            {
                continue;
            }

            Transcript pieceTranscript;
            try
            {
                var next = audio with { Samples = piece };
                pieceTranscript = await language.ReadAsync(
                        offset == audio.Samples.Length ? Ending(next) : next, ReadPieceAsync, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TranscriptionEngineException exception) when (
                !singleAttemptForSalvage &&
                pieceInvoker is null &&
                !cancellationToken.IsCancellationRequested &&
                firstTranscript is not null &&
                !assembled.IsEmpty)
            {
                // Preserve all earlier transcribed pieces rather than losing up to an hour of dictation.
                return language.Stamp(new Transcript(
                    audio.SessionId,
                    assembled.ToString(),
                    firstTranscript.EngineId,
                    TokenTimings: firstTranscript.TokenTimings,
                    UsedFallback: true,
                    DegradedError: exception.Error,
                    DetectedLanguage: firstTranscript.DetectedLanguage,
                    RecognitionLanguage: firstTranscript.RecognitionLanguage));
            }

            firstTranscript ??= pieceTranscript;
            nobodySpoke &= pieceTranscript.NobodySpoke;
            usedFallback |= pieceTranscript.UsedFallback;
            degradedError ??= pieceTranscript.DegradedError;
            if (!string.IsNullOrWhiteSpace(pieceTranscript.Text))
            {
                assembled.Append(pieceTranscript.Text, PieceSeamCasing.For(pieceTranscript));
            }
        }

        if (firstTranscript is null)
        {
            return new Transcript(audio.SessionId, string.Empty, engine.EngineId);
        }

        return language.Stamp(new Transcript(
            audio.SessionId,
            assembled.ToString(),
            firstTranscript.EngineId,
            TokenTimings: firstTranscript.TokenTimings,
            UsedFallback: usedFallback,
            DegradedError: degradedError,
            DetectedLanguage: firstTranscript.DetectedLanguage,
            RecognitionLanguage: firstTranscript.RecognitionLanguage,
            NobodySpoke: nobodySpoke));
    }

    private bool CanPreserveCommittedHeadStart(
        CapturedAudio audio,
        string headStart,
        bool sameSession,
        ITranscriptionEngine engine,
        bool singleAttemptForSalvage,
        Exception exception,
        CancellationToken cancellationToken) =>
        exception is not (OperationCanceledException or StackOverflowException or OutOfMemoryException) &&
        !cancellationToken.IsCancellationRequested &&
        audio.Outcome != AudioCaptureOutcome.Cancelled &&
        !(singleAttemptForSalvage && engine is ISalvageableWorkerEngine salvage && salvage.IsRetryableWorkerDeath(exception)) &&
        !IsRunning &&
        sameSession &&
        _streamedThroughSample > 0 &&
        !string.IsNullOrWhiteSpace(headStart);

    private Transcript PreserveCommittedHeadStart(
        DictationSessionId sessionId,
        string headStart,
        string fallbackEngineId,
        Exception exception)
    {
        _usable = false;
        var error = (exception as TranscriptionEngineException)?.Error;
        _logger.Write(new AppLogEntry(
            _clock.GetUtcNow(),
            AppEventCode.StreamingHeadStartPreserved,
            error is null ? AppFailureCategory.Unknown : AppFailureCategories.For(error),
            ErrorCode: error?.Code));
        return _language.Stamp(new Transcript(
            sessionId,
            headStart,
            _lastCommittedTranscript?.EngineId ?? fallbackEngineId,
            TokenTimings: [],
            UsedFallback: true,
            DegradedError: error,
            DetectedLanguage: _lastCommittedTranscript?.DetectedLanguage,
            RecognitionLanguage: _lastCommittedTranscript?.RecognitionLanguage));
    }
}
