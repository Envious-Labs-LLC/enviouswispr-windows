using System.Collections.Concurrent;
using System.Security;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline.Meetings;

public sealed record MeetingEnginePassResolution(
    bool Succeeded,
    ITranscriptionEngine? Engine,
    FinalAsrEngine EffectiveEngine,
    string EffectiveEngineId,
    string? RequestedEngineId = null,
    string? FallbackNote = null,
    bool DisposeEngineAfterPass = false,
    string? EffectiveLanguageCode = null,
    bool NoModelInstalled = false);

public sealed record MeetingCoordinatorEnvironment(
    IMeetingRecorder Recorder,
    IMeetingStore Store,
    IHistoryStore HistoryStore,
    IRuntimeResourceAdmission ResourceAdmission,
    Func<ITranscriptionEngine?> GetTranscriptionEngine,
    Func<FinalAsrEngine> GetFinalEngine,
    Func<CancellationToken, Task<AudioDeviceId?>> ResolveMicrophoneAsync,
    Func<IReadOnlyList<CustomWordEntry>> GetCustomWords,
    Func<string, float[]?> ReadMono16KhzWav,
    Func<bool> IsDictationActive,
    Func<CancellationToken> GetBackgroundPreemptionToken,
    Func<int> GetHistoryRetentionDays,
    TimeProvider? TimeProvider = null,
    Action<MeetingTrackKind, ReadOnlyMemory<float>, long>? OnLiveSamples = null,
    Func<string?>? GetExternalStartBlocker = null,
    Func<MeetingPreferences>? GetMeetingPreferences = null,
    Func<MeetingRecord, CancellationToken, Task<MeetingEnginePassResolution>>? ResolvePassEngineAsync = null,
    Func<bool>? IsSpeechEngineChanging = null,
    Func<bool>? IsHistoryEnabled = null,
    // Who speaks when in one side's audio; null where this run cannot tell (Ref: #837).
    Func<IAudioSampleSource, IProgress<TimeSpan>, CancellationToken, Task<SpeakerDetectionResult>>? DetectSpeakers = null,
    // Where a meeting that ends now is owed an automatic summary to, or null when it is owed none. Ref: #904.
    Func<string?>? GetSummaryOwedFor = null,
    // The meeting settings once every change already made is saved; a recording that starts asks this one.
    Func<Task<MeetingPreferences>>? GetSavedMeetingPreferencesAsync = null,
    Func<string?>? GetDictationLanguage = null);

public sealed record MeetingStartResult(
    bool Succeeded,
    MeetingRecord? Record = null,
    string? ErrorMessage = null);

public sealed record MeetingStopResult(
    bool Succeeded,
    MeetingRecord? Record = null,
    bool UsedMicOnlyFallback = false,
    string? ErrorMessage = null);

/// <summary>
/// Single runtime owner for EnviousMeet capture, launch crash recovery, dictation-first
/// final transcription passes, Custom Words post-correction, and History linkage.
/// </summary>
public sealed class MeetingCoordinator : IAsyncDisposable
{
    private const string PendingTranscriptPlaceholder = "Transcribing meeting...";
    private const string EmptyTranscriptPlaceholder = "No speech captured during meeting.";

    private readonly MeetingCoordinatorEnvironment _env;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly CancellationTokenSource _historyCleared = new();
    private readonly SemaphoreSlim _workerGate = new(1, 1);
    private readonly ConcurrentQueue<Guid> _pendingQueue = new();
    private readonly HashSet<Guid> _enqueuedIds = [];
    private readonly HashSet<Guid> _deletedMeetingIds = [];
    private readonly object _queueLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private IMeetingRecordingSession? _activeSession;
    private MeetingRecord? _activeRecord;
    private Guid? _activeFinalPassId;
    private CancellationTokenSource? _activeFinalPassCts;
    private Task _processingTail = Task.CompletedTask;
    private int _isDictationYieldDelayMs = 150;
    private int _transitionCount;
    private int _drainingCount;
    private bool _disposed;

    public MeetingCoordinator(MeetingCoordinatorEnvironment environment)
    {
        _env = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = environment.TimeProvider ?? TimeProvider.System;
    }

    public event Action? StateChanged;

    /// <summary>"12 of 60 minutes" of the meeting being written out; its page reads it on a state change.</summary>
    public string? TranscriptionCount { get; private set; }

    /// <summary>The count, for the meeting it is of.</summary>
    public string? TranscriptionCountFor(Guid meetingId)
    {
        lock (_queueLock)
        {
            return _activeFinalPassId == meetingId ? TranscriptionCount : null;
        }
    }

    public event Action<Guid>? MeetingUpdated;

    /// <summary>History would not take a meeting's row; true when it still lists the meeting.</summary>
    public event Action<Guid, bool>? HistorySaveRefused;
    private readonly ConcurrentDictionary<Guid, byte> _historyRefusalsSaid = new();

    public bool IsRecording => _activeSession is not null;

    /// <summary>True while a meeting is actively recording OR inside start/stop finalization.</summary>
    public bool IsRecordingOrTransitioning => IsRecording || Volatile.Read(ref _transitionCount) > 0;

    /// <summary>What a press on a record or stop button does now: nothing while a start or stop is running.</summary>
    public MeetingPress NextPress =>
        Volatile.Read(ref _transitionCount) > 0 ? MeetingPress.Nothing : IsRecording ? MeetingPress.Stop : MeetingPress.Start;

    /// <summary>True while a meeting is queued for or in its final pass. A recording in progress does not count.</summary>
    public bool HasFinalPassWork
    {
        get
        {
            lock (_queueLock)
            {
                return _activeFinalPassId is not null || !_pendingQueue.IsEmpty || _drainingCount > 0;
            }
        }
    }

    /// <summary>True while a meeting is recording, transitioning, or queued/running final-pass transcription.</summary>
    public bool HasPendingWork
    {
        get
        {
            if (IsRecordingOrTransitioning)
            {
                return true;
            }

            lock (_queueLock)
            {
                return _activeFinalPassId is not null || !_pendingQueue.IsEmpty || _drainingCount > 0;
            }
        }
    }

    public Guid? ActiveMeetingId => _activeRecord?.Id;

    public DateTimeOffset? ActiveStartedAtUtc => _activeRecord?.CreatedAtUtc;

    /// <summary>The meeting being recorded and how far into it we are, on the recording's own clock.</summary>
    public MeetingMoment? ActiveMoment => _activeSession is { } session && _activeRecord is { } record
        ? new MeetingMoment(record.Id, _timeProvider.GetUtcNow() - session.StartedAtUtc)
        : null;

    public bool ActiveUsedMicOnlyFallback => _activeSession?.UsedMicOnlyFallback ?? false;

    /// <summary>What the meeting being recorded is not getting just now.</summary>
    public MeetingCaptureHealth ActiveCaptureHealth => _activeSession?.Health ?? MeetingCaptureHealth.Fine;

    public bool ActiveCallSoundWanted => _activeSession?.SystemStatus == MeetingTrackStatus.Captured;

    /// <summary>The running recording was started for the microphone alone. Call sound that failed is not Off.</summary>
    public bool ActiveRecordsOnlyMyVoice => _activeSession?.SystemStatus == MeetingTrackStatus.Off;

    internal int DictationYieldPollDelayMs
    {
        get => _isDictationYieldDelayMs;
        set => _isDictationYieldDelayMs = Math.Max(10, value);
    }

    /// <summary>Attaches a pre-built active meeting session for automated UAT verification.</summary>
    public async Task AttachSyntheticActiveSessionForUatAsync(
        MeetingRecord record,
        IMeetingRecordingSession syntheticSession,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(syntheticSession);
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);
            _activeRecord = record;
            _activeSession = syntheticSession;
        }
        finally
        {
            _sessionGate.Release();
        }

        NotifyStateChanged();
    }

    public TimeSpan ActiveElapsed =>
        _activeRecord is { State: MeetingLifecycleState.Recording } active
            ? MaxZero(_timeProvider.GetUtcNow() - active.CreatedAtUtc)
            : TimeSpan.Zero;

    public Task<MeetingStartResult> StartMeetingAsync(
        string? initialTitle = null,
        CancellationToken cancellationToken = default) =>
        StartMeetingAsync(captureSystemAudio: true, initialTitle, isDefaultCallTitle: false, cancellationToken);

    public Task<MeetingStartResult> StartMeetingAsync(
        bool captureSystemAudio,
        string? initialTitle = null,
        CancellationToken cancellationToken = default) =>
        StartMeetingAsync(captureSystemAudio, initialTitle, isDefaultCallTitle: false, cancellationToken);

    public async Task<MeetingStartResult> StartMeetingAsync(
        bool captureSystemAudio,
        string? initialTitle,
        bool isDefaultCallTitle,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref _transitionCount);
        var enteredGate = false;
        try
        {
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;
            if (_activeSession is not null)
            {
                return new MeetingStartResult(false, _activeRecord, Loc.T("A meeting is already recording."));
            }

            if (_env.GetExternalStartBlocker?.Invoke() is { } externalBlocker)
            {
                return new MeetingStartResult(false, ErrorMessage: externalBlocker);
            }

            // Every way to start a meeting comes through here, so this is the one place the setting is read. A switch
            // that was just turned on may still be on its way to disk, so this waits for it. A change made while a
            // meeting records is for the next one.
            var atStart = _env.GetSavedMeetingPreferencesAsync is { } saved
                ? await saved().WaitAsync(cancellationToken).ConfigureAwait(false)
                : _env.GetMeetingPreferences?.Invoke();
            captureSystemAudio &= atStart?.RecordOnlyMyVoice != true;

            var meetingId = Guid.NewGuid();
            var historyId = Guid.NewGuid();
            var now = _timeProvider.GetUtcNow();
            var directory = _env.Store.GetMeetingDirectory(meetingId);
            // The transcript keeps the engine and the language chosen when the recording starts. What matches dictation is
            // settled here too, so changing dictation during the call changes nothing either.
            var configuredEngineId = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(atStart?.TranscriptEngineId);
            var engine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(configuredEngineId, _env.GetFinalEngine());

            var record = MeetingRecord.CreateNew(
                meetingId,
                historyId,
                now,
                engine,
                string.IsNullOrWhiteSpace(initialTitle) ? null : initialTitle.Trim(),
                hasCustomTitle: !isDefaultCallTitle) with
            {
                RequestedEngineId = configuredEngineId,
                TranscriptLanguageCode =
                    MeetingTranscriptEngineCatalog.NormalizePreferenceLanguageCode(atStart?.TranscriptLanguageCode) ??
                    _env.GetDictationLanguage?.Invoke(),
            };
            try
            {
                await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return new MeetingStartResult(false, ErrorMessage: Loc.T("Could not create local storage for this meeting."));
            }

            IMeetingRecordingSession session;
            try
            {
                var microphone = await _env.ResolveMicrophoneAsync(cancellationToken).ConfigureAwait(false);
                session = await _env.Recorder.StartAsync(
                    new MeetingStartOptions(
                        meetingId,
                        directory,
                        microphone,
                        captureSystemAudio,
                        _env.OnLiveSamples),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                try
                {
                    await _env.Store.DeleteMeetingAsync(meetingId, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                return new MeetingStartResult(false, ErrorMessage: Loc.T("Could not start microphone capture for the meeting."));
            }

            record = record with
            {
                MicStatus = session.MicStatus,
                SystemStatus = session.SystemStatus,
            };
            try
            {
                await _env.Store.SaveRecordAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                try
                {
                    await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    await _env.Store.DeleteMeetingAsync(meetingId, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }

                return new MeetingStartResult(false, ErrorMessage: Loc.T("Could not save local meeting state."));
            }

            _activeSession = session;
            _activeRecord = record;
            session.CaptureChanged += OnCaptureChanged;

            // A side lost while the other was still opening was reported before anybody listened.
            if (session.MissingParts.Count > 0)
            {
                OnCaptureChanged(session, EventArgs.Empty);
            }

            NotifyStateChanged();
            return new MeetingStartResult(true, record);
        }
        finally
        {
            if (enteredGate)
            {
                _sessionGate.Release();
            }

            if (Interlocked.Decrement(ref _transitionCount) == 0)
            {
                NotifyStateChanged();
            }
        }
    }

    public Task<MeetingStopResult> StopMeetingAsync(CancellationToken cancellationToken = default) =>
        StopMeetingAsync(micReleasedAtUtc: null, cancellationToken);

    /// <param name="micReleasedAtUtc">Only for the call-end countdown: when the call let go of the microphone.</param>
    public async Task<MeetingStopResult> StopMeetingAsync(
        DateTimeOffset? micReleasedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MeetingRecord? finalRecord;
        bool usedMicOnlyFallback;

        Interlocked.Increment(ref _transitionCount);
        var enteredGate = false;
        try
        {
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;
            var session = _activeSession;
            var record = _activeRecord;
            if (session is null || record is null)
            {
                return new MeetingStopResult(false, ErrorMessage: Loc.T("No meeting recording is currently active."));
            }

            _activeSession = null;
            _activeRecord = null;
            NotifyStateChanged();

            var stoppingRecord = record with
            {
                State = MeetingLifecycleState.Stopping,
                EndedAtUtc = _timeProvider.GetUtcNow(),
                MissingParts = OrNone(session.MissingParts) ?? record.MissingParts,
                MicReleasedMs = micReleasedAtUtc is { } released
                    ? Math.Max(0, (long)(released - session.StartedAtUtc).TotalMilliseconds)
                    : null,
            };

            MeetingRecordingStopResult stopResult;
            try
            {
                try
                {
                    await _env.Store.SaveRecordAsync(stoppingRecord, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Always stop and dispose the capture session even if persisting the intermediate stopping state fails.
                }

                stopResult = await session.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            usedMicOnlyFallback = stopResult.UsedMicOnlyFallback;

            var hasAudio = stopResult.MicSegments.Count > 0 || stopResult.SystemSegments.Count > 0;
            finalRecord = stoppingRecord with
            {
                State = hasAudio ? MeetingLifecycleState.Queued : MeetingLifecycleState.Ready,
                MicStatus = stopResult.MicStatus,
                SystemStatus = stopResult.SystemStatus,
                MicSegments = stopResult.MicSegments,
                SystemSegments = stopResult.SystemSegments,
                TotalDurationMs = stopResult.TotalDurationMs,
                TranscriptText = string.Empty,
                EngineFallbackNote = null,
                MissingParts = OrNone(stopResult.MissingParts) ?? stoppingRecord.MissingParts,
            };

            try
            {
                await _env.Store.SaveRecordAsync(finalRecord, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Audio WAV segments remain finalized in the meeting directory for launch recovery.
                return new MeetingStopResult(
                    false,
                    finalRecord,
                    usedMicOnlyFallback,
                    Loc.T("Could not save meeting metadata to disk. Captured audio segments were preserved for recovery."));
            }

            if (hasAudio)
            {
                EnqueueFinalPassLocked(finalRecord.Id);
            }

            try
            {
                await UpsertHistoryEntryAsync(finalRecord, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }

            MeetingUpdated?.Invoke(finalRecord.Id);
            return new MeetingStopResult(true, finalRecord, usedMicOnlyFallback);
        }
        finally
        {
            if (enteredGate)
            {
                _sessionGate.Release();
            }

            if (Interlocked.Decrement(ref _transitionCount) == 0)
            {
                NotifyStateChanged();
            }
        }
    }

    public async Task<IReadOnlyList<MeetingRecord>> RecoverInterruptedMeetingsAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var itemsToQueue = await _env.Store
            .RecoverInterruptedOnLaunchAsync(_timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (itemsToQueue.Count == 0)
        {
            var all = await _env.Store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
            var queued = all
                .Where(r => r.State is MeetingLifecycleState.Interrupted or MeetingLifecycleState.Queued or MeetingLifecycleState.Processing)
                .ToList();
            foreach (var item in queued)
            {
                if (item.HasAudioSegments)
                {
                    EnqueueFinalPassLocked(item.Id);
                }
            }

            await EnqueueOwedSpeakersAsync(cancellationToken).ConfigureAwait(false);
            return queued;
        }

        foreach (var item in itemsToQueue)
        {
            await UpsertHistoryEntryAsync(item, cancellationToken).ConfigureAwait(false);
            EnqueueFinalPassLocked(item.Id);
            MeetingUpdated?.Invoke(item.Id);
        }

        await EnqueueOwedSpeakersAsync(cancellationToken).ConfigureAwait(false);
        return itemsToQueue;
    }

    /// <summary>Meetings whose words were written and whose speakers the app closed before naming. Ref: #837.</summary>
    private async Task EnqueueOwedSpeakersAsync(CancellationToken cancellationToken)
    {
        foreach (var record in await _env.Store.LoadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (record is { State: MeetingLifecycleState.Ready, SpeakerState: MeetingSpeakerState.Pending, HasAudioSegments: true })
            {
                EnqueueFinalPassLocked(record.Id);
            }
        }
    }

    /// <summary>
    /// Calls a voice, or the user's own side, what was typed; nothing typed puts the number back. False when it
    /// could not be saved, so the page does not show a name the meeting does not have.
    /// </summary>
    public async Task<bool> NameSpeakerAsync(
        Guid meetingId,
        int voice,
        string? typed,
        Guid assignment,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var name = SpeakerLabels.CleanName(typed);
        MeetingRecord? written;
        try
        {
            written = await ChangeSavedAsync(
                meetingId,
                record => voice != MeetingSpeakerLabel.You && MeetingSpeakers.Assignment(record) != assignment
                    ? null
                    : MeetingSpeakers.WithName(record, voice, name),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }

        if (written is null)
        {
            return false;
        }

        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    /// <summary>
    /// A saved meeting changed and then listed in History, one such change at a time, so History never ends with an
    /// older copy than the meeting's file.
    /// </summary>
    private async Task<MeetingRecord?> ChangeSavedAsync(
        Guid meetingId,
        Func<MeetingRecord, MeetingRecord?> change,
        CancellationToken cancellationToken)
    {
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsMeetingDeleted(meetingId))
            {
                return null;
            }

            var written = await _env.Store.UpdateAsync(meetingId, change, cancellationToken).ConfigureAwait(false);
            if (written is not null)
            {
                await UpsertHistoryEntryAsync(written, cancellationToken).ConfigureAwait(false);
            }

            return written;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<bool> TranscribeAgainAsync(
        Guid meetingId,
        string? engineIdOverride = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record is null ||
            !record.HasAudioSegments ||
            record.State is MeetingLifecycleState.Recording
                or MeetingLifecycleState.Stopping
                or MeetingLifecycleState.Processing
                or MeetingLifecycleState.Queued)
        {
            return false;
        }

        // Asking again for a finished meeting means hearing it again: no piece of the last pass is reused.
        if (record.State == MeetingLifecycleState.Ready)
        {
            await _env.Store.ClearProgressAsync(meetingId, cancellationToken).ConfigureAwait(false);
        }

        var prefs = _env.GetMeetingPreferences?.Invoke();
        var effectiveRequestedEngineId = !string.IsNullOrWhiteSpace(engineIdOverride)
            ? MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(engineIdOverride)
            : MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(prefs?.TranscriptEngineId);
        var queuedEngine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(
            effectiveRequestedEngineId,
            _env.GetFinalEngine());
        var configuredLanguage = _env.GetMeetingPreferences is not null
            ? MeetingTranscriptEngineCatalog.NormalizePreferenceLanguageCode(prefs?.TranscriptLanguageCode)
            : record.TranscriptLanguageCode;

        // Its speakers are still being worked out from the last pass: that finishes first.
        if (record.SpeakerState == MeetingSpeakerState.Pending && IsInFinalPassQueue(meetingId))
        {
            return false;
        }

        var queued = await _env.Store.UpdateAsync(
            meetingId,
            latest => latest with
            {
                State = MeetingLifecycleState.Queued,
                FailureCode = null,
                Engine = queuedEngine,
                RequestedEngineId = effectiveRequestedEngineId,
                TranscriptLanguageCode = configuredLanguage,
                EngineFallbackNote = null,
                SpeakerState = null,
                // A summary still owed over the old words is not written over them, and new words owe none.
                SummaryPending = false,
                SummaryPendingFor = null,
                SummaryFailure = null,
                SummaryFailureProvider = null,
            },
            cancellationToken).ConfigureAwait(false);
        if (queued is null)
        {
            return false;
        }

        EnqueueFinalPassLocked(queued.Id);
        NotifyStateChanged();
        MeetingUpdated?.Invoke(queued.Id);
        return true;
    }

    private bool IsInFinalPassQueue(Guid meetingId)
    {
        lock (_queueLock)
        {
            return _activeFinalPassId == meetingId || _enqueuedIds.Contains(meetingId);
        }
    }

    public Task<bool> RenameMeetingAsync(
        Guid meetingId,
        string? newTitle,
        CancellationToken cancellationToken = default) =>
        SetTitleAsync(meetingId, newTitle, cancellationToken);

    /// <summary>
    /// What a saved summary brings with it. The name it suggests is taken only where the meeting has none, or only
    /// the app's own name for a detected call, so a typed name stays. The line that says what the meeting was about
    /// is kept beside the summary it was written with.
    /// </summary>
    public async Task ApplySummaryHeaderAsync(
        Guid meetingId,
        string? suggestedTitle,
        string? line,
        string summary,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var title = string.IsNullOrWhiteSpace(suggestedTitle) ? null : suggestedTitle.Trim();
        MeetingRecord? Retitled(MeetingRecord record) =>
            !string.IsNullOrWhiteSpace(record.Title)
                && (record.HasCustomTitle || !CallAppCatalog.IsDetectedCallTitle(record.Title))
                ? null
                : record with { Title = title, HasCustomTitle = false };

        var enteredGate = false;
        var lineChanged = false;
        MeetingRecord? retitled = null;
        try
        {
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;
            if (IsMeetingDeleted(meetingId))
            {
                return;
            }

            if (title is not null)
            {
                retitled = await ChangeUnderGateAsync(meetingId, Retitled, cancellationToken).ConfigureAwait(false);
            }

            lineChanged = await _env.Store.SaveSummaryLineAsync(meetingId, line, summary, cancellationToken)
                .ConfigureAwait(false);
            if (retitled is not null)
            {
                await RelabelHistoryEntryAsync(retitled, cancellationToken).ConfigureAwait(false);
            }
            // The line alone, which a search finds, never adds a row History no longer lists.
            else if (lineChanged &&
                await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false) is { } record &&
                await HistoryListsAsync(record.HistoryEntryId).ConfigureAwait(false))
            {
                await RelabelHistoryEntryAsync(record, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (enteredGate)
            {
                _sessionGate.Release();
            }
        }

        if (retitled is not null || lineChanged)
        {
            MeetingUpdated?.Invoke(meetingId);
        }
    }

    private async Task<bool> SetTitleAsync(
        Guid meetingId,
        string? newTitle,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalized = string.IsNullOrWhiteSpace(newTitle) ? null : newTitle.Trim();
        MeetingRecord Retitled(MeetingRecord record) =>
            record with { Title = normalized, HasCustomTitle = normalized is not null };

        var enteredGate = false;
        try
        {
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;
            if (IsMeetingDeleted(meetingId))
            {
                return false;
            }

            var updated = await ChangeUnderGateAsync(meetingId, Retitled, cancellationToken).ConfigureAwait(false);
            if (updated is null)
            {
                return false;
            }

            await RelabelHistoryEntryAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (enteredGate)
            {
                _sessionGate.Release();
            }
        }

        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    /// <summary>For a caller holding the session gate: the meeting being recorded is changed from its live copy.</summary>
    private async Task<MeetingRecord?> ChangeUnderGateAsync(
        Guid meetingId,
        Func<MeetingRecord, MeetingRecord?> change,
        CancellationToken cancellationToken)
    {
        if (_activeRecord is not { } live || live.Id != meetingId)
        {
            return await _env.Store.UpdateAsync(meetingId, change, cancellationToken).ConfigureAwait(false);
        }

        if (change(live) is not { } updated)
        {
            return null;
        }

        await _env.Store.SaveRecordAsync(updated, cancellationToken).ConfigureAwait(false);
        _activeRecord = updated;
        return updated;
    }

    public async Task<bool> ApplyCallPartiesReadingAsync(
        Guid meetingId,
        GoogleVoiceCallerReading reading,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (meetingId == Guid.Empty ||
            reading.Status != GoogleVoiceCallerReadStatus.Ok ||
            IsMeetingDeleted(meetingId))
        {
            return false;
        }

        var changed = false;
        var titleChanged = false;
        var enteredGate = false;
        try
        {
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            enteredGate = true;

            if (IsMeetingDeleted(meetingId))
            {
                return false;
            }

            var updated = await ChangeUnderGateAsync(
                meetingId,
                record =>
                {
                    var mergedParties = MeetingCallerFormatter.MergeParties(record.CallParties, reading.Parties);
                    var nextTitle = MeetingCallerFormatter.ResolveAutoTitleForCallerUpdate(
                        record,
                        mergedParties,
                        reading.IsMergedCall);

                    var persistedParties = mergedParties.Count == 0 ? null : mergedParties;
                    var partiesChanged = !MeetingCallerFormatter.AreEquivalent(record.CallParties, persistedParties);
                    titleChanged = !string.Equals(record.Title, nextTitle, StringComparison.Ordinal);
                    return partiesChanged || titleChanged
                        ? record with { CallParties = persistedParties, Title = nextTitle }
                        : null;
                },
                cancellationToken).ConfigureAwait(false);
            if (updated is null)
            {
                return false;
            }

            await UpsertHistoryEntryAsync(updated, cancellationToken).ConfigureAwait(false);
            changed = true;
        }
        finally
        {
            if (enteredGate)
            {
                _sessionGate.Release();
            }
        }

        if (changed)
        {
            if (titleChanged)
            {
                NotifyStateChanged();
            }

            MeetingUpdated?.Invoke(meetingId);
        }

        return changed;
    }

    public async Task<bool> DeleteAudioAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // The words are made from the audio, so it stays while the meeting waits for them or gets them.
        lock (_queueLock)
        {
            if (_activeFinalPassId == meetingId || _enqueuedIds.Contains(meetingId))
            {
                return false;
            }
        }

        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (record?.State is not (MeetingLifecycleState.Ready or MeetingLifecycleState.Failed))
        {
            return false;
        }

        await _env.Store.DeleteAudioAsync(meetingId, cancellationToken).ConfigureAwait(false);
        // Nothing is left to hear the speakers in.
        await _env.Store.UpdateAsync(
            meetingId,
            latest => latest.SpeakerState == MeetingSpeakerState.Pending ? latest with { SpeakerState = null } : null,
            cancellationToken).ConfigureAwait(false);
        // A failed meeting's card says why it has no words, and without the audio that changes.
        if (record.State == MeetingLifecycleState.Failed &&
            await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false) is { } kept)
        {
            await UpsertHistoryEntryAsync(kept, cancellationToken).ConfigureAwait(false);
        }

        MeetingUpdated?.Invoke(meetingId);
        return true;
    }

    public Task<bool> DeleteMeetingAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default) =>
        DeleteMeetingCoreAsync(meetingId, deleteHistoryEntry: true, cancellationToken);

    /// <summary>
    /// Deletes the stored meeting artifacts and cancels any in-flight background final pass after
    /// the linked row was already deleted from History (without re-entering HistoryStore).
    /// </summary>
    public Task<bool> DeleteMeetingFromHistoryRemovalAsync(
        Guid meetingId,
        CancellationToken cancellationToken = default) =>
        DeleteMeetingCoreAsync(meetingId, deleteHistoryEntry: false, cancellationToken);

    private async Task<bool> DeleteMeetingCoreAsync(
        Guid meetingId,
        bool deleteHistoryEntry,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (meetingId == Guid.Empty)
        {
            return false;
        }

        if (Volatile.Read(ref _activeRecord)?.Id == meetingId)
        {
            return false;
        }

        CancellationTokenSource? activePassToCancel = null;
        lock (_queueLock)
        {
            _deletedMeetingIds.Add(meetingId);
            if (_activeFinalPassId == meetingId)
            {
                activePassToCancel = _activeFinalPassCts;
            }
        }

        if (activePassToCancel is not null)
        {
            try
            {
                await activePassToCancel.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
        await _env.Store.DeleteMeetingAsync(meetingId, cancellationToken).ConfigureAwait(false);
        if (deleteHistoryEntry && record is { HistoryEntryId: var historyId } && historyId != Guid.Empty)
        {
            await _env.HistoryStore.DeleteAsync(historyId, cancellationToken).ConfigureAwait(false);
        }

        NotifyStateChanged();
        MeetingUpdated?.Invoke(meetingId);
        return record is not null;
    }

    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task tail;
        lock (_queueLock)
        {
            tail = _processingTail;
        }

        await tail.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnqueueFinalPassLocked(Guid meetingId)
    {
        lock (_queueLock)
        {
            if (_disposed || _deletedMeetingIds.Contains(meetingId) || !_enqueuedIds.Add(meetingId))
            {
                return;
            }

            _pendingQueue.Enqueue(meetingId);
            _drainingCount++;
            _processingTail = _processingTail.ContinueWith(
                _ => DrainQueueAsync(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task DrainQueueAsync()
    {
        var enteredWorkerGate = false;
        try
        {
            await _workerGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            enteredWorkerGate = true;
            while (true)
            {
                Guid nextId;
                lock (_queueLock)
                {
                    if (!_pendingQueue.TryDequeue(out nextId))
                    {
                        return;
                    }

                    _enqueuedIds.Remove(nextId);
                }

                await ProcessFinalPassAsync(nextId, _disposeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
        finally
        {
            if (enteredWorkerGate)
            {
                _workerGate.Release();
            }

            var becameIdle = false;
            lock (_queueLock)
            {
                _drainingCount = Math.Max(0, _drainingCount - 1);
                becameIdle = !_disposed && _drainingCount == 0 && _pendingQueue.IsEmpty && _activeFinalPassId is null;
            }

            if (becameIdle)
            {
                NotifyStateChanged();
            }
        }
    }

    private async Task ProcessFinalPassAsync(Guid meetingId, CancellationToken disposeToken)
    {
        using var passCts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
        lock (_queueLock)
        {
            if (_deletedMeetingIds.Contains(meetingId))
            {
                return;
            }

            _activeFinalPassId = meetingId;
            _activeFinalPassCts = passCts;
        }

        try
        {
            var cancellationToken = passCts.Token;
            var record = await _env.Store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
            if (record is null || record.DeletionRequested || IsMeetingDeleted(meetingId))
            {
                return;
            }

            // A written meeting is only ever here for the speakers it is still owed.
            if (record.State == MeetingLifecycleState.Ready)
            {
                if (record.SpeakerState == MeetingSpeakerState.Pending)
                {
                    await AddSpeakersAsync(record, passCts, disposeToken).ConfigureAwait(false);
                }

                return;
            }

            if (!record.HasAudioSegments)
            {
                await SaveFailedPassAsync(meetingId, AppErrorCode.InvalidData).ConfigureAwait(false);
                return;
            }

            var processingRecord = await _env.Store.UpdateAsync(
                meetingId,
                latest => latest with
                {
                    State = MeetingLifecycleState.Processing,
                    FailureCode = null,
                    SpeakerState = null,
                },
                cancellationToken).ConfigureAwait(false);
            if (processingRecord is null)
            {
                return;
            }

            MeetingUpdated?.Invoke(meetingId);
            MeetingRecord? speakersOwed = null;

            var pass = new MeetingPass(processingRecord);
            try
            {
                try
                {
                    var resolution = await ResolvePassEngineYieldingToDictationAsync(processingRecord, cancellationToken)
                        .ConfigureAwait(false);
                    pass.Resolution = resolution;
                    if (!resolution.Succeeded || resolution.Engine is null)
                    {
                        // An installed engine that would not start is not a missing download.
                        pass.Failure = resolution.NoModelInstalled ? AppErrorCode.ModelPackUnavailable : AppErrorCode.TranscriptionFailed;
                        throw new InvalidOperationException("No transcription engine is available for meeting final pass.");
                    }

                    await LoadFinishedPiecesAsync(pass, cancellationToken).ConfigureAwait(false);

                    var directory = _env.Store.GetMeetingDirectory(meetingId);
                    var turns = new List<MeetingTranscriptTurn>();
                    string? usedEngineId = null;

                    await TranscribeTrackSegmentsAsync(
                        directory,
                        MeetingTrackKind.Microphone,
                        processingRecord.MicSegments,
                        pass,
                        turns,
                        id => usedEngineId ??= id,
                        cancellationToken).ConfigureAwait(false);

                    await TranscribeTrackSegmentsAsync(
                        directory,
                        MeetingTrackKind.System,
                        processingRecord.SystemSegments,
                        pass,
                        turns,
                        id => usedEngineId ??= id,
                        cancellationToken).ConfigureAwait(false);

                    if (!pass.ReadAudio)
                    {
                        await SaveFailedPassAsync(meetingId, AppErrorCode.InvalidData).ConfigureAwait(false);
                        return;
                    }

                    resolution = pass.Resolution;

                    turns.Sort(static (a, b) =>
                    {
                        var cmp = a.StartMs.CompareTo(b.StartMs);
                        return cmp != 0 ? cmp : a.Track.CompareTo(b.Track);
                    });

                    // Before the text and the speakers are made, so neither ever holds it.
                    LateCallSound.LeaveOut(turns, processingRecord.MicReleasedMs);

                    var rawTranscript = MeetingTextUtilities.ComposePlainTranscript(turns);
                    var correctedTurns = MeetingTextUtilities.ApplyCustomWordsToTurns(turns, _env.GetCustomWords());

                    var actualEngineId = usedEngineId ?? resolution.EffectiveEngineId;
                    var actualEngine = MeetingTranscriptEngineCatalog.TryParseEngine(actualEngineId, out var parsedUsed)
                        ? parsedUsed
                        : resolution.EffectiveEngine;

                    // A meeting that already had speakers keeps its old words up until the new ones have theirs.
                    var hadSpeakers = processingRecord.Turns.Any(turn => turn.Voice is not null);
                    var division = hadSpeakers
                        ? await TellApartAgainAsync(processingRecord, correctedTurns, cancellationToken).ConfigureAwait(false)
                        : null;
                    var owesSpeakers = !hadSpeakers && _env.DetectSpeakers is not null &&
                        MeetingSpeakers.SideToTellApart(correctedTurns) is not null;

                    var callLog = hadSpeakers
                        ? await _env.Store.LoadCallSpeakersAsync(meetingId, cancellationToken).ConfigureAwait(false)
                        : null;

                    // Decided now and saved with the meeting becoming ready, so a quit right after loses nothing.
                    var summaryOwedFor = _env.GetSummaryOwedFor?.Invoke();

                    // Over the latest record, so a title, notes or a typed name from meanwhile stay, and a
                    // deleted meeting is never brought back.
                    var ready = await ChangeSavedAsync(
                        meetingId,
                        latest =>
                        {
                            var finalTurns = division?.Turns ?? correctedTurns;
                            // Only a meeting's first words owe a summary: transcribing it again never does.
                            var firstWords = string.IsNullOrWhiteSpace(latest.TranscriptText) && latest.Turns.Count == 0;
                            var owedFor = firstWords && finalTurns.Count > 0 ? summaryOwedFor : null;
                            var (carried, unplaced) = MeetingSpeakers.CarryNames(
                                latest.Turns, latest.SpeakerNames, latest.UnplacedSpeakerNames, finalTurns);
                            var names = MeetingSpeakers.WithCallNames(
                                carried, latest.DismissedCallNames, CallSpeakerNamer.Propose(callLog, finalTurns));
                            return latest with
                            {
                                State = MeetingLifecycleState.Ready,
                                Engine = actualEngine,
                                Turns = finalTurns,
                                TranscriptText = MeetingTextUtilities.ComposePlainTranscript(finalTurns, names),
                                RawTranscriptText = division?.Turns is null
                                    ? rawTranscript
                                    : MeetingTextUtilities.ComposePlainTranscript(MeetingTextUtilities.AsHeard(finalTurns), names),
                                EngineId = actualEngineId,
                                TranscriptEngineId = actualEngineId,
                                EngineFallbackNote = resolution.FallbackNote,
                                TranscriptLanguageCode = resolution.EffectiveLanguageCode ?? latest.TranscriptLanguageCode,
                                FailureCode = null,
                                SpeakerNames = names,
                                UnplacedSpeakerNames = unplaced,
                                // A summary written with a name the new transcript no longer shows is out of date.
                                SpeakerRevision = latest.SpeakerRevision +
                                    (NamesShown(latest.SpeakerNames).SequenceEqual(NamesShown(names)) ? 0 : 1),
                                SpeakerState = owesSpeakers ? MeetingSpeakerState.Pending : division?.Problem,
                                SummaryPending = firstWords ? owedFor is not null : latest.SummaryPending,
                                SummaryPendingFor = firstWords ? owedFor : latest.SummaryPendingFor,
                            };
                        },
                        cancellationToken).ConfigureAwait(false);
                    if (ready is null || IsMeetingDeleted(meetingId))
                    {
                        return;
                    }

                    await _env.Store.ClearProgressAsync(meetingId, CancellationToken.None).ConfigureAwait(false);
                    MeetingUpdated?.Invoke(meetingId);
                    speakersOwed = owesSpeakers ? ready : null;
                }
                finally
                {
                    await DisposePassEngineAsync(pass.Resolution).ConfigureAwait(false);
                }

                // The words are saved and readable; the speech engine is let go before the voices are heard.
                if (speakersOwed is not null)
                {
                    await AddSpeakersAsync(speakersOwed, passCts, disposeToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (disposeToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (passCts.IsCancellationRequested || IsMeetingDeleted(meetingId))
            {
                return;
            }
            catch
            {
                await SaveFailedPassAsync(meetingId, pass.Failure).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_queueLock)
            {
                if (_activeFinalPassId == meetingId)
                {
                    _activeFinalPassId = null;
                    _activeFinalPassCts = null;
                    TranscriptionCount = null;
                }
            }
        }
    }

    private static IEnumerable<string> NamesShown(IReadOnlyDictionary<int, string>? names) =>
        names is null ? [] : names.Values.Order(StringComparer.Ordinal);

    /// <summary>A pass that could not write the meeting out says so on its page and its History card.</summary>
    private async Task SaveFailedPassAsync(Guid meetingId, AppErrorCode failure)
    {
        var failed = await ChangeSavedAsync(
            meetingId,
            latest => latest with { State = MeetingLifecycleState.Failed, FailureCode = failure.ToString() },
            CancellationToken.None).ConfigureAwait(false);
        if (failed is not null)
        {
            MeetingUpdated?.Invoke(meetingId);
        }
    }

    /// <summary>
    /// Tells the people of a written meeting apart. Whatever goes wrong leaves the words as they are; a close
    /// leaves them owed, and the next start takes it up. Ref: #837.
    /// </summary>
    private async Task AddSpeakersAsync(
        MeetingRecord record,
        CancellationTokenSource passCts,
        CancellationToken disposeToken)
    {
        try
        {
            var division = await TellApartAsync(record, record.Turns, passCts.Token).ConfigureAwait(false);
            var callLog = await _env.Store.LoadCallSpeakersAsync(record.Id, passCts.Token).ConfigureAwait(false);
            var written = await ChangeSavedAsync(
                record.Id,
                latest => latest is not { State: MeetingLifecycleState.Ready, SpeakerState: MeetingSpeakerState.Pending }
                    ? null
                    : division.Turns is not { } turns
                        ? latest with { SpeakerState = division.Problem }
                        : WithSpeakers(latest, turns, callLog),
                passCts.Token).ConfigureAwait(false);
            if (written is not null)
            {
                MeetingUpdated?.Invoke(record.Id);
            }
        }
        catch (OperationCanceledException) when (passCts.IsCancellationRequested && !disposeToken.IsCancellationRequested)
        {
            // The meeting was deleted.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // The meeting could not be written: the speakers stay owed, and the next start tries again.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException &&
            !passCts.IsCancellationRequested && !disposeToken.IsCancellationRequested)
        {
            // The words are already written, so nothing here may mark the meeting as failed.
            await SaveSpeakerFailureAsync(record.Id).ConfigureAwait(false);
        }
    }

    private static MeetingRecord WithSpeakers(
        MeetingRecord latest,
        IReadOnlyList<MeetingTranscriptTurn> turns,
        CallSpeakerLog? callLog)
    {
        var names = MeetingSpeakers.WithCallNames(
            latest.SpeakerNames, latest.DismissedCallNames, CallSpeakerNamer.Propose(callLog, turns));
        return latest with
        {
            Turns = turns,
            TranscriptText = MeetingTextUtilities.ComposePlainTranscript(turns, names),
            RawTranscriptText = MeetingTextUtilities.ComposePlainTranscript(MeetingTextUtilities.AsHeard(turns), names),
            SpeakerNames = names,
            SpeakerRevision = latest.SpeakerRevision +
                (NamesShown(latest.SpeakerNames).SequenceEqual(NamesShown(names)) ? 0 : 1),
            SpeakerState = null,
        };
    }

    private async Task SaveSpeakerFailureAsync(Guid meetingId)
    {
        try
        {
            var written = await ChangeSavedAsync(
                meetingId,
                latest => latest.SpeakerState == MeetingSpeakerState.Pending
                    ? latest with { SpeakerState = MeetingSpeakerState.Failed }
                    : null,
                CancellationToken.None).ConfigureAwait(false);
            if (written is not null)
            {
                MeetingUpdated?.Invoke(meetingId);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Still owed: the next start tries again.
        }
    }

    /// <summary>The voices of one side of a meeting, and its lines divided between them.</summary>
    private async Task<MeetingSpeakerDivision> TellApartAsync(
        MeetingRecord record,
        IReadOnlyList<MeetingTranscriptTurn> turns,
        CancellationToken cancellationToken)
    {
        if (_env.DetectSpeakers is not { } detect || !record.HasAudioSegments ||
            MeetingSpeakers.SideToTellApart(turns) is not { } side)
        {
            return new(null, null);
        }

        try
        {
            await WaitUntilDictationIdleAsync(cancellationToken).ConfigureAwait(false);
            // The words' count is over; this step counts its own minutes.
            TranscriptionCount = null;
            NotifyStateChanged();
            var audio = MeetingSpeakers.SideAudio(
                _env.Store.GetMeetingDirectory(record.Id),
                side == MeetingTrackKind.System ? record.SystemSegments : record.MicSegments,
                _env.ReadMono16KhzWav,
                () => HoldForDictation(cancellationToken));
            var heard = await detect(audio, new SpeakerProgress(this, audio.Duration), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (heard.Outcome != SpeakerDetectionOutcome.Completed)
            {
                return new(null, heard.Outcome == SpeakerDetectionOutcome.Stalled
                    ? MeetingSpeakerState.DidNotFinish
                    : MeetingSpeakerState.Failed);
            }

            return MeetingSpeakers.Divide(turns, side, heard.Segments, CorrectWords());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Whatever broke, the words stand as they are and the page says the speakers could not be added.
            return new(null, MeetingSpeakerState.Failed);
        }
    }

    /// <summary>
    /// The speakers of a new transcript of a meeting that had them. Where the voices cannot be heard again, the
    /// old ones are laid over the new words.
    /// </summary>
    private async Task<MeetingSpeakerDivision> TellApartAgainAsync(
        MeetingRecord before,
        IReadOnlyList<MeetingTranscriptTurn> turns,
        CancellationToken cancellationToken)
    {
        await _env.Store.UpdateAsync(
            before.Id,
            latest => latest with { SpeakerState = MeetingSpeakerState.Pending },
            cancellationToken).ConfigureAwait(false);
        MeetingUpdated?.Invoke(before.Id);
        var division = await TellApartAsync(before, turns, cancellationToken).ConfigureAwait(false);
        if (division.Turns is not null || division.Problem == MeetingSpeakerState.NoWordTimes ||
            MeetingSpeakers.SideToTellApart(turns) is not { } side)
        {
            return division;
        }

        try
        {
            var earlier = MeetingSpeakers.Divide(turns, side, MeetingSpeakers.Stretches(before.Turns, side), CorrectWords());
            return earlier.Turns is null ? division : earlier;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // The new words are still saved, without speakers.
            return new(null, MeetingSpeakerState.Failed);
        }
    }

    private Func<string, string> CorrectWords()
    {
        var words = _env.GetCustomWords();
        return said => MeetingTextUtilities.ApplyCustomWords(said, words).Trim();
    }

    /// <summary>The speaker step is given no more audio while a dictation is running.</summary>
    private void HoldForDictation(CancellationToken cancellationToken)
    {
        while (_env.IsDictationActive())
        {
            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(_isDictationYieldDelayMs);
        }
    }

    private sealed class SpeakerProgress(MeetingCoordinator coordinator, TimeSpan? length) : IProgress<TimeSpan>
    {
        public void Report(TimeSpan value)
        {
            var total = (long)(length?.TotalMinutes ?? 0);
            var count = total > 0 ? Loc.Plural(total, "{1} of {0} minute", "{1} of {0} minutes", Math.Min(total, (long)value.TotalMinutes)) : null;
            if (count != coordinator.TranscriptionCount)
            {
                coordinator.TranscriptionCount = count;
                coordinator.NotifyStateChanged();
            }
        }
    }

    /// <summary>What one pass carries from piece to piece.</summary>
    private sealed class MeetingPass(MeetingRecord record)
    {
        public MeetingRecord Record { get; } = record;

        public MeetingEnginePassResolution? Resolution { get; set; }

        /// <summary>What each piece already written out said: no turn when the engine heard no words.</summary>
        public Dictionary<string, IReadOnlyList<MeetingTranscriptTurn>> Pieces { get; } = new(StringComparer.Ordinal);

        public bool ReadAudio { get; set; }

        public long HeardSamples { get; set; }

        public AppErrorCode Failure { get; set; } = AppErrorCode.TranscriptionFailed;
    }

    /// <summary>The two sides are heard one after the other, so they share the meeting's minutes.</summary>
    private void CountHeard(MeetingPass pass, int samples)
    {
        pass.HeardSamples += samples;
        var length = pass.Record.EffectiveDurationMs;
        var total = length / 60_000;
        var all = Math.Max(1, pass.Record.MicSegments.Concat(pass.Record.SystemSegments).Sum(segment => segment.FrameCount));
        // The whole length is shared out before it is cut to minutes, so 1:59 does not stay at 0 until the end.
        var count = total > 0 ? Loc.Plural(total, "{1} of {0} minute", "{1} of {0} minutes", Math.Min(total, length * pass.HeardSamples / all / 60_000)) : null;
        if (count != TranscriptionCount)
        {
            TranscriptionCount = count;
            NotifyStateChanged();
        }
    }

    /// <summary>A pass cut short by a close goes on from its finished pieces, with the same engine and language.</summary>
    private async Task LoadFinishedPiecesAsync(MeetingPass pass, CancellationToken cancellationToken)
    {
        try
        {
            var kept = await _env.Store.LoadProgressAsync(pass.Record.Id, cancellationToken).ConfigureAwait(false);
            if (kept?.Pieces is not null &&
                kept.Engine == pass.Resolution!.EffectiveEngine &&
                string.Equals(kept.LanguageCode, pass.Resolution.EffectiveLanguageCode, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var piece in kept.Pieces)
                {
                    pass.Pieces[piece.Key] = piece.Value;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unreadable pieces are done again.
        }
    }

    private async Task KeepFinishedPiecesAsync(MeetingPass pass)
    {
        try
        {
            var progress = new MeetingTranscriptProgress(
                pass.Resolution!.EffectiveEngine,
                pass.Resolution.EffectiveLanguageCode,
                pass.Pieces);
            await _env.Store.SaveProgressAsync(pass.Record.Id, progress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keeping the pieces only saves time after a close; it never fails the meeting.
        }
    }

    /// <summary>
    /// Dictation's engine, which this pass was borrowing, was changed or its model removed. The meeting keeps the
    /// engine it started with, on one of its own, so one transcript comes from one engine.
    /// </summary>
    private async Task KeepPassEngineAsync(MeetingPass pass, CancellationToken cancellationToken)
    {
        var mine = pass.Resolution!;
        var next = await ResolvePassEngineYieldingToDictationAsync(
            pass.Record with
            {
                RequestedEngineId = FinalAsrEngineChoices.ToPersistedValue(mine.EffectiveEngine),
                TranscriptLanguageCode = mine.EffectiveLanguageCode,
            },
            cancellationToken).ConfigureAwait(false);
        if (next.Succeeded && next.Engine is not null && next.EffectiveEngine == mine.EffectiveEngine &&
            string.Equals(next.EffectiveLanguageCode, mine.EffectiveLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            pass.Resolution = next with { FallbackNote = mine.FallbackNote };
            return;
        }

        pass.Failure = next.NoModelInstalled ? AppErrorCode.ModelPackUnavailable : AppErrorCode.TranscriptionFailed;
        await DisposePassEngineAsync(next).ConfigureAwait(false);
        throw new InvalidOperationException("The meeting's speech engine is no longer available.");
    }

    private bool SharedEngineReplaced(MeetingEnginePassResolution resolution) =>
        !resolution.DisposeEngineAfterPass &&
        (_env.IsSpeechEngineChanging?.Invoke() == true ||
            !ReferenceEquals(_env.GetTranscriptionEngine(), resolution.Engine));

    private static async Task DisposePassEngineAsync(MeetingEnginePassResolution? resolution)
    {
        if (resolution is not { DisposeEngineAfterPass: true, Engine: not null })
        {
            return;
        }

        try
        {
            if (resolution.Engine is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (resolution.Engine is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch
        {
        }
    }

    private bool IsMeetingDeleted(Guid meetingId)
    {
        lock (_queueLock)
        {
            return _deletedMeetingIds.Contains(meetingId);
        }
    }

    private async Task<MeetingEnginePassResolution> ResolvePassEngineYieldingToDictationAsync(
        MeetingRecord record,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitUntilDictationIdleAsync(cancellationToken).ConfigureAwait(false);
            var preemptionToken = _env.GetBackgroundPreemptionToken();
            if (_env.IsDictationActive() || preemptionToken.IsCancellationRequested)
            {
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preemptionToken);
            try
            {
                return await ResolvePassEngineAsync(record, resolveCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<MeetingEnginePassResolution> ResolvePassEngineAsync(
        MeetingRecord record,
        CancellationToken cancellationToken)
    {
        if (_env.ResolvePassEngineAsync is not null)
        {
            return await _env.ResolvePassEngineAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var sharedEngine = _env.GetTranscriptionEngine();
        var fallbackEngine = _env.GetFinalEngine();
        var effectiveId = sharedEngine?.EngineId is { Length: > 0 } id
            ? id
            : FinalAsrEngineChoices.ToPersistedValue(fallbackEngine);
        var effectiveEngine = MeetingTranscriptEngineCatalog.TryParseEngine(effectiveId, out var parsed)
            ? parsed
            : fallbackEngine;
        return new MeetingEnginePassResolution(
            Succeeded: sharedEngine is not null,
            Engine: sharedEngine,
            EffectiveEngine: effectiveEngine,
            EffectiveEngineId: effectiveId,
            RequestedEngineId: record.RequestedEngineId,
            FallbackNote: null,
            DisposeEngineAfterPass: false,
            EffectiveLanguageCode: record.TranscriptLanguageCode,
            NoModelInstalled: sharedEngine is null);
    }

    private async Task TranscribeTrackSegmentsAsync(
        string meetingDirectory,
        MeetingTrackKind track,
        IReadOnlyList<MeetingSegmentInfo> segments,
        MeetingPass pass,
        List<MeetingTranscriptTurn> destination,
        Action<string> reportEngineId,
        CancellationToken cancellationToken)
    {
        foreach (var segment in segments)
        {
            var wavPath = Path.Combine(meetingDirectory, segment.FileName);
            var samples = _env.ReadMono16KhzWav(wavPath);
            if (samples is null || samples.Length == 0)
            {
                continue;
            }

            pass.ReadAudio = true;
            var offsetSamples = 0;
            while (offsetSamples < samples.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = samples.AsSpan(offsetSamples);
                var pieceLen = AudioPieceCutter.NextPieceLength(
                    remaining,
                    atEnd: remaining.Length <= AudioPieceCutter.MaximumPieceSamples,
                    sampleRate: MeetingAudioFormat.SampleRate);
                if (pieceLen <= 0)
                {
                    break;
                }

                var piece = samples.AsSpan(offsetSamples, pieceLen);
                if (!AudioPieceCutter.IsSilent(piece))
                {
                    foreach (var part in PartsToSend(piece, pass.Resolution!.EffectiveEngine))
                    {
                        var from = offsetSamples + part.From;
                        long At(int inPiece) => segment.StartMs + (long)Math.Round((offsetSamples + inPiece) * 1000.0 / MeetingAudioFormat.SampleRate);

                        // Where the speech is not all of the audio, its place is part of the name, so a piece kept
                        // from before pieces were cut, stamped with the whole piece's time, is not taken for it.
                        var key = part.SpeechStart == part.From && part.SpeechEnd == part.From + part.Length
                            ? $"{segment.FileName}:{from}:{part.Length}"
                            : $"{segment.FileName}:{from}:{part.Length}:{part.SpeechStart}-{part.SpeechEnd}";
                        if (!pass.Pieces.TryGetValue(key, out var heard))
                        {
                            var transcript = await TranscribePieceYieldingToDictationAsync(
                                samples.AsMemory(from, part.Length),
                                pass,
                                reportEngineId,
                                cancellationToken).ConfigureAwait(false);
                            var text = transcript.Text.Trim();
                            var (startMs, endMs) = TimeFor(text, At(part.SpeechStart), At(part.SpeechEnd), At(part.From), At(part.From + part.Length));
                            heard = text.Length == 0
                                ? []
                                : MeetingTextUtilities.SplitAtPauses(track, text, transcript.TokenTimings, startMs, endMs);
                            pass.Pieces[key] = heard;
                            await KeepFinishedPiecesAsync(pass).ConfigureAwait(false);
                        }

                        destination.AddRange(heard);
                    }
                }

                offsetSamples += pieceLen;
                CountHeard(pass, pieceLen);
            }
        }
    }

    /// <summary>
    /// What one piece sends to the engine, in samples, and where the speech in it starts and ends. Cohere Small
    /// gives no word times, so its piece is cut in the middle of each pause and every part is sent, quiet and all:
    /// a stretch judged quiet is still heard. The time of the speech in a part is its turn's. The other engines
    /// get the piece whole; Cohere Large got more German words wrong when cut. Ref: #661.
    /// </summary>
    private static List<(int From, int Length, int SpeechStart, int SpeechEnd)> PartsToSend(
        ReadOnlySpan<float> piece,
        FinalAsrEngine engine)
    {
        var pause = TimeSpan.FromMilliseconds(MeetingTextUtilities.TurnSplitPauseMs);
        var speech = engine == FinalAsrEngine.CohereSmall
            ? new SpeechSegmenter(MeetingAudioFormat.SampleRate, pause).Segment(piece).Where(stretch => stretch.IsSpeech).ToList()
            : [];
        if (speech.Count == 0)
        {
            return [(0, piece.Length, 0, piece.Length)];
        }

        var parts = new List<(int, int, int, int)>(speech.Count);
        for (int i = 0, from = 0; i < speech.Count; i++)
        {
            var to = i == speech.Count - 1 ? piece.Length : (speech[i].EndSample + speech[i + 1].StartSample) / 2;
            parts.Add((from, to - from, speech[i].StartSample, speech[i].EndSample));
            from = to;
        }

        return parts;
    }

    /// <summary>
    /// The time a part's text is shown at: its speech's. Speech too short to have held the words (under 200 ms
    /// each) was not where they were, so they get that much time inside the part, or their subtitle lines flash by.
    /// </summary>
    private static (long StartMs, long EndMs) TimeFor(string text, long speechStartMs, long speechEndMs, long partStartMs, long partEndMs)
    {
        var needed = 200L * text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (speechEndMs - speechStartMs >= needed)
        {
            return (speechStartMs, speechEndMs);
        }

        var end = Math.Max(speechEndMs, Math.Min(partEndMs, speechStartMs + needed));
        return (Math.Min(speechStartMs, Math.Max(partStartMs, end - needed)), end);
    }

    private async Task<Transcript> TranscribePieceYieldingToDictationAsync(
        ReadOnlyMemory<float> pieceSamples,
        MeetingPass pass,
        Action<string> reportEngineId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitUntilDictationIdleAsync(cancellationToken).ConfigureAwait(false);

            if (SharedEngineReplaced(pass.Resolution!))
            {
                await KeepPassEngineAsync(pass, cancellationToken).ConfigureAwait(false);
            }

            var engine = pass.Resolution!.Engine
                ?? throw new InvalidOperationException("No transcription engine is available for meeting final pass.");
            var resourceKind = engine is IRuntimeResourceScoped scoped
                ? scoped.ResourceKind
                : RuntimeResourceKind.Cpu;

            var preemptionToken = _env.GetBackgroundPreemptionToken();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, preemptionToken);

            try
            {
                var acquire = await _env.ResourceAdmission.AcquireAsync(
                    resourceKind,
                    RuntimeWorkloadKind.LocalPolishBackground,
                    TimeSpan.FromMilliseconds(250),
                    linkedCts.Token).ConfigureAwait(false);

                if (!acquire.Succeeded || acquire.Lease is null)
                {
                    await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await using (acquire.Lease.ConfigureAwait(false))
                {
                    IAsyncDisposable? cpuFallbackLease = null;
                    try
                    {
                        if (resourceKind == RuntimeResourceKind.Accelerator)
                        {
                            var cpuAcquire = await _env.ResourceAdmission.AcquireAsync(
                                RuntimeResourceKind.Cpu,
                                RuntimeWorkloadKind.LocalPolishBackground,
                                TimeSpan.FromMilliseconds(250),
                                linkedCts.Token).ConfigureAwait(false);
                            if (!cpuAcquire.Succeeded || cpuAcquire.Lease is null)
                            {
                                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            cpuFallbackLease = cpuAcquire.Lease;
                        }

                        if (_env.IsDictationActive() || preemptionToken.IsCancellationRequested)
                        {
                            continue;
                        }

                        var requestAudio = new CapturedAudio(
                            DictationSessionId.Create(),
                            pieceSamples,
                            MeetingAudioFormat.SampleRate,
                            MeetingAudioFormat.Channels,
                            WantsWordTimes: true);
                        var transcript = engine is IBackgroundTranscriptionEngine backgroundEngine
                            ? await backgroundEngine.TranscribePreAdmittedBackgroundAsync(requestAudio, linkedCts.Token).ConfigureAwait(false)
                            : await engine.TranscribeAsync(requestAudio, linkedCts.Token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(transcript.EngineId))
                        {
                            reportEngineId(transcript.EngineId);
                        }

                        return transcript;
                    }
                    finally
                    {
                        if (cpuFallbackLease is not null)
                        {
                            await cpuFallbackLease.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Yielded due to live dictation preemption during resource wait or worker run; wait for dictation to finish and retry this piece cleanly.
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && SharedEngineReplaced(pass.Resolution!))
            {
                // The change took the engine away under this piece: do it again on the meeting's own.
                await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task WaitUntilDictationIdleAsync(CancellationToken cancellationToken)
    {
        // Speech engines being swapped count as busy: a piece sent into the swap would fail with it.
        while (_env.IsDictationActive() || _env.IsSpeechEngineChanging?.Invoke() == true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(_isDictationYieldDelayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// At start: writes the finished meetings History is still owed, because it refused one or the app ended
    /// first. One it listed and no longer does was removed by the person, and stays removed.
    /// </summary>
    public async Task WriteOwedHistoryAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_env.IsHistoryEnabled?.Invoke() == false)
        {
            return;
        }

        // "Delete all history" ends this: a write still waiting for History is cancelled, and none follows.
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _historyCleared.Token);
        try
        {
            foreach (var listed in await _env.Store.LoadAllAsync(writing.Token).ConfigureAwait(false))
            {
                if (_env.Store.ReadHistoryMark(listed.Id) is not
                    (MeetingHistoryMark.NeverListed or MeetingHistoryMark.Behind))
                {
                    continue;
                }

                // The gate a start and a stop take: a start waits for this one write, and none is made while a
                // meeting records.
                await _sessionGate.WaitAsync(writing.Token).ConfigureAwait(false);
                try
                {
                    if (_activeSession is not null)
                    {
                        return;
                    }

                    // READ AGAIN UNDER THE GATE: a rename or a removal may have come since the list was read.
                    var record = await _env.Store.TryGetAsync(listed.Id, writing.Token).ConfigureAwait(false);
                    var mark = _env.Store.ReadHistoryMark(listed.Id);
                    if (record?.State is MeetingLifecycleState.Ready or MeetingLifecycleState.Failed &&
                        (mark == MeetingHistoryMark.NeverListed ||
                            (mark == MeetingHistoryMark.Behind &&
                                await HistoryListsAsync(record.HistoryEntryId).ConfigureAwait(false))))
                    {
                        // Said when it was refused; a start does not say it again.
                        await UpsertHistoryEntryAsync(record, writing.Token, sayRefusal: false).ConfigureAwait(false);
                        MeetingUpdated?.Invoke(record.Id);
                    }
                }
                finally
                {
                    _sessionGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (
            _historyCleared.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// After "Delete all history": a meeting History never listed was not in the question's count, and it is
    /// not added later either. Its folder is left as it is.
    /// </summary>
    public async Task ForgetOwedHistoryAsync(CancellationToken cancellationToken = default)
    {
        // Before the first await, so it happens while History is still clearing.
        _historyCleared.Cancel();
        foreach (var record in await _env.Store.LoadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (record.State is MeetingLifecycleState.Ready or MeetingLifecycleState.Failed &&
                _env.Store.ReadHistoryMark(record.Id) == MeetingHistoryMark.NeverListed)
            {
                _env.Store.SetHistoryMark(record.Id, MeetingHistoryMark.Settled);
            }
        }
    }

    /// <summary>
    /// A new name or summary line on the meeting's row. Text that AI polish wrote again and the person kept lives only
    /// in the row, so only its labels change; any other row is written from the meeting.
    /// </summary>
    private async Task RelabelHistoryEntryAsync(MeetingRecord record, CancellationToken cancellationToken)
    {
        // Again for a row that changed in between. A row that keeps changing keeps its old name, never the old text.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await _env.HistoryStore.GetAsync(record.HistoryEntryId, cancellationToken).ConfigureAwait(false)
                is not { WasPolished: true } kept)
            {
                // Only as it was found first: a row deleted or written again meanwhile is left alone.
                if (attempt == 0)
                {
                    await UpsertHistoryEntryAsync(record, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var labels = BuildHistoryEntry(
                record,
                await _env.Store.LoadSummaryLineAsync(record.Id, cancellationToken).ConfigureAwait(false));
            var saved = await _env.HistoryStore.ReplaceAsync(
                kept,
                kept with { TargetAppName = labels.TargetAppName, SearchKeywords = labels.SearchKeywords },
                cancellationToken).ConfigureAwait(false);
            if (saved.Status != HistoryRepolishUpdateStatus.Stale)
            {
                return;
            }
        }
    }

    private async Task UpsertHistoryEntryAsync(
        MeetingRecord record,
        CancellationToken cancellationToken,
        bool sayRefusal = true)
    {
        if (record.HistoryEntryId == Guid.Empty || IsMeetingDeleted(record.Id))
        {
            return;
        }

        var entry = BuildHistoryEntry(
            record,
            await _env.Store.LoadSummaryLineAsync(record.Id, cancellationToken).ConfigureAwait(false));
        if (!entry.IsValid)
        {
            return;
        }

        var (_, _, sidecar) = record.Turns.Count > 0 && !string.IsNullOrWhiteSpace(record.TranscriptText)
            ? MeetingTextUtilities.BuildSubtitleInputs(record.Turns, record.EffectiveDurationMs, record.SpeakerNames)
            : (string.Empty, (IReadOnlyList<SubtitleSpeakerSegment>)[], (TranscriptTimingSidecar?)null);
        var retentionDays = _env.GetHistoryRetentionDays();
        var timingSidecar = string.Equals(entry.Text, record.TranscriptText, StringComparison.Ordinal)
            ? sidecar
            : null;
        // MARKED BEFORE THE WRITE, so a write that is refused or cut short is still owed at the next start.
        // A meeting saved before there were marks has none; the change to its row is owed all the same.
        var mark = _env.Store.ReadHistoryMark(record.Id);
        if (mark == MeetingHistoryMark.Settled ||
            (mark == MeetingHistoryMark.None && await HistoryListsAsync(entry.Id).ConfigureAwait(false)))
        {
            _env.Store.SetHistoryMark(record.Id, MeetingHistoryMark.Behind);
        }

        var saved = await _env.HistoryStore
            .AddAsync(entry, retentionDays, _timeProvider.GetUtcNow(), timingSidecar, cancellationToken)
            .ConfigureAwait(false);
        if (saved.Succeeded)
        {
            _env.Store.SetHistoryMark(record.Id, MeetingHistoryMark.Settled);
        }
        // SAID ONCE FOR A MEETING: its row is written again after the final pass, and on a rename, and a History
        // that refused it then will most likely refuse it again.
        else if (sayRefusal && _historyRefusalsSaid.TryAdd(record.Id, 0))
        {
            HistorySaveRefused?.Invoke(record.Id, await HistoryListsAsync(entry.Id).ConfigureAwait(false));
        }
    }

    private async Task<bool> HistoryListsAsync(Guid entryId)
    {
        try
        {
            return await _env.HistoryStore.GetAsync(entryId, CancellationToken.None).ConfigureAwait(false) is not null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A History that cannot be read cannot promise the meeting is there.
            return false;
        }
    }

    /// <summary>The rows the saved meetings have. One still being recorded writes its own when it stops.</summary>
    public static List<DictationHistoryEntry> BuildSavedHistoryEntries(
        IEnumerable<MeetingRecord> records,
        Func<Guid, string?>? summaryLine = null) =>
        records
            .Where(record => record.State is not (MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping)
                && record.HistoryEntryId != Guid.Empty)
            .Select(record => BuildHistoryEntry(record, summaryLine?.Invoke(record.Id)))
            .Where(entry => entry.IsValid)
            .ToList();

    /// <summary>The History row a saved meeting has. Check <see cref="DictationHistoryEntry.IsValid"/> before saving it.</summary>
    public static DictationHistoryEntry BuildHistoryEntry(MeetingRecord record, string? summaryLine = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var fullDisplayText = record.State switch
        {
            MeetingLifecycleState.Queued or MeetingLifecycleState.Processing or MeetingLifecycleState.Recording or MeetingLifecycleState.Stopping =>
                PendingTranscriptPlaceholder,
            _ when !string.IsNullOrWhiteSpace(record.TranscriptText) =>
                record.TranscriptText,
            MeetingLifecycleState.Failed => record.FailedTranscriptText,
            _ => EmptyTranscriptPlaceholder,
        };
        var displayText = TruncateForHistory(fullDisplayText, DictationHistoryEntry.MaximumTextLength);
        var originalText = record.RawTranscriptText is { Length: > 0 } raw &&
            !string.Equals(raw, displayText, StringComparison.Ordinal)
                ? TruncateForHistory(raw, DictationHistoryEntry.MaximumTextLength)
                : null;
        if (string.Equals(originalText, displayText, StringComparison.Ordinal))
        {
            originalText = null;
        }

        var targetAppName = TruncateForHistory(
            string.IsNullOrWhiteSpace(record.Title) ? MeetingRecord.UntitledHistoryName : record.Title.Trim(),
            256);
        var searchKeywords = MeetingCallerFormatter.BuildHistorySearchKeywords(record.CallParties);
        if (summaryLine is not null)
        {
            // A search finds the meeting by the line its card shows. The line first, so that the limit costs a
            // caller's word and never one the card shows.
            searchKeywords = TruncateForHistory(
                searchKeywords is null ? summaryLine : $"{summaryLine} | {searchKeywords}",
                2048);
        }

        var historyEngineId = record.TranscriptEngineId
            ?? record.EngineId
            ?? FinalAsrEngineChoices.ToPersistedValue(record.Engine);
        var historyLanguageCode = string.IsNullOrWhiteSpace(record.TranscriptLanguageCode) ||
            string.Equals(record.TranscriptLanguageCode, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase)
            ? null
            : record.TranscriptLanguageCode;

        return new DictationHistoryEntry(
            record.HistoryEntryId,
            record.CreatedAtUtc,
            displayText,
            historyEngineId,
            WasPolished: false,
            WasDelivered: false,
            ExpiresAt: null,
            OriginalText: originalText,
            LanguageCode: historyLanguageCode,
            PolishProviderId: null,
            PolishModelId: null,
            AudioFileName: null,
            AudioDurationMs: record.EffectiveDurationMs,
            TargetAppName: targetAppName,
            SourceFilePath: null,
            MeetingId: record.Id,
            SearchKeywords: searchKeywords,
            SnippetMask: HistorySnippetMask.None);
    }

    private static string TruncateForHistory(string value, int maximumLength)
    {
        if (value.Length <= maximumLength)
        {
            return value;
        }

        const string Ellipsis = "...";
        var limit = Math.Max(1, maximumLength - Ellipsis.Length);
        if (char.IsHighSurrogate(value[limit - 1]) && limit > 1)
        {
            limit--;
        }

        var prefix = value[..limit].TrimEnd();
        return prefix.Length == 0
            ? value[..maximumLength]
            : string.Concat(prefix, Ellipsis);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();

    private static IReadOnlyList<MeetingMissingPart>? OrNone(IReadOnlyList<MeetingMissingPart>? parts) =>
        parts is { Count: > 0 } ? parts : null;

    /// <summary>Tells the views, and saves the missing stretches so that a crash keeps them.</summary>
    private void OnCaptureChanged(object? sender, EventArgs args)
    {
        if (sender is IMeetingRecordingSession session)
        {
            _ = SaveMissingPartsAsync(session);
        }

        NotifyStateChanged();
    }

    private async Task SaveMissingPartsAsync(IMeetingRecordingSession session)
    {
        try
        {
            // Under the session gate, as every other write of the active record, so an older copy cannot
            // come after a newer one.
            await _sessionGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_activeSession, session) || _activeRecord is not { } record)
                {
                    return;
                }

                var updated = record with { MissingParts = OrNone(session.MissingParts) };
                await _env.Store.SaveRecordAsync(updated, CancellationToken.None).ConfigureAwait(false);
                _activeRecord = updated;
                MeetingUpdated?.Invoke(updated.Id);
            }
            finally
            {
                _sessionGate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            SecurityException or ObjectDisposedException or OperationCanceledException)
        {
            // A full disk or a closing app: the stop result carries the stretches again.
        }
    }

    private static TimeSpan MaxZero(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_activeSession is not null)
        {
            try
            {
                await StopRecordingOnShutdownAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _disposeCts.Cancel();
        try
        {
            await _processingTail.ConfigureAwait(false);
        }
        catch
        {
        }

        _disposeCts.Dispose();
        _sessionGate.Dispose();
        _historyCleared.Dispose();
        _workerGate.Dispose();
    }

    public async Task StopRecordingOnShutdownAsync()
    {
        await _sessionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var session = _activeSession;
            var record = _activeRecord;
            if (session is null || record is null)
            {
                return;
            }

            _activeSession = null;
            _activeRecord = null;
            var stopResult = await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);

            var hasAudio = stopResult.MicSegments.Count > 0 || stopResult.SystemSegments.Count > 0;
            var updated = record with
            {
                EndedAtUtc = _timeProvider.GetUtcNow(),
                State = hasAudio ? MeetingLifecycleState.Queued : MeetingLifecycleState.Ready,
                MicStatus = stopResult.MicStatus,
                SystemStatus = stopResult.SystemStatus,
                MicSegments = stopResult.MicSegments,
                SystemSegments = stopResult.SystemSegments,
                TotalDurationMs = stopResult.TotalDurationMs,
                MissingParts = OrNone(stopResult.MissingParts) ?? record.MissingParts,
            };
            await _env.Store.SaveRecordAsync(updated, CancellationToken.None).ConfigureAwait(false);
            await UpsertHistoryEntryAsync(updated, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }
}
