using EnviousWispr.Core.Localization;
using EnviousWispr.ASR;
using EnviousWispr.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

/// <summary>EnviousMeet call-detection coordinator, Live Words runtime streaming, and UAT call hooks.</summary>
public partial class App
{
    private const float MeetingAudioActivityThreshold = 0.002f;
    private static readonly TimeSpan RecentMeetingAudioWindow = TimeSpan.FromSeconds(10);

    private MeetingLiveWordsController? _meetingLiveWordsController;
    private WindowsCaptureAudioSessionWatcher? _captureAudioSessionWatcher;
    private WindowsCallDetector? _callDetector;
    private WindowsCallMuteReader? _callMuteReader;
    private DetectedCallSignal? _callWithReadControls; // The call of this recording whose buttons the app could read.
    private MeetingMuteFollowCoordinator? _meetingMuteFollowerCoordinator;
    private WindowsGoogleVoiceCallerReader? _googleVoiceCallerReader;
    private MeetingCallerCoordinator? _meetingCallerCoordinator;
    private MeetingCallNamesCoordinator? _meetingCallNamesCoordinator;
    private string? _pendingCallAppName;
    private bool _pendingCallIsAddedApp;
    private bool _wasMeetingRecording;
    private bool _nextMeetingStartOwnedByCallDetector;
    private bool _activeMeetingIsGoogleVoiceCall;
    private bool _hasUatLiveWordsSeed;
    private bool _isMeetingAskCardVisibleOnOverlay;
    private int _callDecisionHandlingInProgress;
    private long _lastMeetingAudioActivityUtcTicks;
    private long _lastMeetingCallSoundUtcTicks;

    private void InitializeCallDetectionAndLiveWords()
    {
        _meetingLiveWordsController = new MeetingLiveWordsController(
            createEngine: CreateMeetingLiveWordsEngine,
            isEnabled: () => _settings.Preferences.EffectiveMeetings.LiveWordsEnabled,
            isDictationActive: () =>
                _sessionController?.CurrentSession is not null ||
                _sessionCoordinator?.IsProcessing == true,
            getBackgroundPreemptionToken: () => _resourceArbiter.CurrentBackgroundToken,
            timeProvider: TimeProvider.System,
            currentModel: () => ResolveMeetingLiveWordsOptions()?.ModelDirectory);

        var captureWatcher = new WindowsCaptureAudioSessionWatcher();
        _captureAudioSessionWatcher = captureWatcher;
        _callMuteReader = new WindowsCallMuteReader(captureWatcher, captureWatcher);

        _callDetector = new WindowsCallDetector(
            captureSource: captureWatcher,
            windowSource: new WindowsVisibleWindowSource(),
            getMode: () => _settings.Preferences.EffectiveMeetings.CallDetectionMode,
            isMeetingRecording: () => _meetingCoordinator?.IsRecording == true,
            isDictationActive: () =>
                _sessionController?.CurrentSession is not null ||
                _sessionCoordinator?.IsProcessing == true,
            hasRecentMeetingAudio: () => CallDetectionPolicy.HasRecentAudio(
                _meetingCoordinator?.ActiveRecordsOnlyMyVoice == true,
                HasRecentMeetingAudioActivity()),
            callSoundHeardAtUtc: () => CallDetectionPolicy.CallSoundHeardAt(
                _meetingCoordinator?.ActiveRecordsOnlyMyVoice == true,
                DateTimeOffset.UtcNow,
                MeetingCallSoundHeardAtUtc()),
            showsLeaveButton: _callMuteReader.ShowsLeaveButtonAsync,
            timeProvider: TimeProvider.System,
            addedApps: () => _settings.Preferences.EffectiveMeetings.EffectiveAddedCallApps,
            programs: new WindowsProgramReader(),
            callAppsOff: () => _settings.Preferences.EffectiveMeetings.EffectiveCallAppsOff);
        _callDetector.DecisionRaised += OnCallDetectorDecisionRaised;
        _callDetector.Start();

        _meetingMuteFollowerCoordinator = new MeetingMuteFollowCoordinator(
            muteReader: _callMuteReader,
            callSignalSource: _callDetector,
            isEnabled: () => _settings.Preferences.EffectiveMeetings.FollowCallMuteInMeetings,
            isMeetingRecording: () => _meetingCoordinator?.IsRecording == true,
            setMicMutedGate: muted => _meetingRecorder?.MuteGate.SetMicMutedByCallFollow(muted),
            timeProvider: TimeProvider.System);
        _meetingMuteFollowerCoordinator.StatusChanged += OnMeetingMuteFollowStatusChanged;

        _googleVoiceCallerReader = new WindowsGoogleVoiceCallerReader();
        _meetingCallerCoordinator = new MeetingCallerCoordinator(
            reader: _googleVoiceCallerReader,
            getActiveMeetingId: () => _meetingCoordinator?.ActiveMeetingId,
            shouldInspectCaller: ShouldInspectGoogleVoiceCallerForActiveMeeting,
            isDictationActive: () =>
                _sessionController?.CurrentSession is not null ||
                _sessionCoordinator?.IsProcessing == true,
            applyReadingAsync: ApplyGoogleVoiceCallerReadingAsync,
            onSessionObserved: RecordGoogleVoiceCallerTelemetry);

        // Who the call page shows talking, so a meeting can name its voices. Only while the call's sound is being
        // recorded: a name can go on nothing else. No name reaches the log. Ref: #837.
        _meetingCallNamesCoordinator = new MeetingCallNamesCoordinator(
            reader: new WindowsMeetCallReader(),
            moment: () => _meetingCoordinator is { ActiveCallSoundWanted: true } meetings ? meetings.ActiveMoment : null,
            isDictationActive: () =>
                _sessionController?.CurrentSession is not null ||
                _sessionCoordinator?.IsProcessing == true,
            save: (meetingId, log, cancellationToken) => _meetingStore!.SaveCallSpeakersAsync(meetingId, log, cancellationToken),
            onChange: read => _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                read.Status == CallPageStatus.Failed ? AppEventCode.MeetingCallPageFailed : AppEventCode.MeetingCallPageObserved,
                Changed: read.Status == CallPageStatus.Read)));
    }

    private bool ShouldInspectGoogleVoiceCallerForActiveMeeting() =>
        _activeMeetingIsGoogleVoiceCall ||
        string.Equals(_callDetector?.LatestSignal?.AppName, "Google Voice", StringComparison.Ordinal) ||
        WindowsGoogleVoiceCallerReader.TryReadUatOverride(out _);

    private async Task<bool> ApplyGoogleVoiceCallerReadingAsync(
        Guid meetingId,
        GoogleVoiceCallerReading reading,
        CancellationToken cancellationToken)
    {
        if (Leaving || _disposed || _meetingCoordinator is null)
        {
            return false;
        }

        var updated = await _meetingCoordinator
            .ApplyCallPartiesReadingAsync(meetingId, reading, cancellationToken)
            .ConfigureAwait(false);
        if (updated)
        {
            PostToLiveWindow(window =>
            {
                _ = window.NotifyHistoryChangedAsync();
            });
        }

        return updated;
    }

    private void RecordGoogleVoiceCallerTelemetry(bool callerRead, bool hasSpeakerNames)
    {
        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.MeetingCallerObserved,
            Changed: callerRead));
        _observabilityService?.RecordMeetingCallerObserved(callerRead, hasSpeakerNames);
    }

    private void OnMeetingMuteFollowStatusChanged(MeetingMuteFollowSnapshot snapshot)
    {
        if (Leaving || _disposed)
        {
            return;
        }

        if (snapshot.State is MeetingMuteFollowState.Muted or MeetingMuteFollowState.Unmuted &&
            _callDetector?.LatestSignal is { } call && (call.IsBrowser || call.IsTeamsApp) &&
            call.AppName == snapshot.AppName)
        {
            _callWithReadControls = call;
        }

        PostToLiveWindow(window => window.SetMeetingMuteFollowStatus(snapshot));
    }

    private void NotifyMeetingMuteFollowPreferencesChanged() =>
        _meetingMuteFollowerCoordinator?.NotifyPreferencesChanged();

    private static readonly bool HasSpeakerModel =
        File.Exists(Path.Combine(AppContext.BaseDirectory, SpeakerDetector.RelativeModelPath));

    /// <summary>The preview models on this PC, as the last look found them. An unusable one has no folder here.</summary>
    private string? _meetingParakeetPreviewDirectory;
    private string? _meetingWhisperPreviewDirectory;
    private HardwareSnapshot? _meetingLiveWordsHardware;

    private async Task RememberMeetingLiveWordsModelsAsync(string? parakeetDirectory, string? whisperDirectory)
    {
        _meetingParakeetPreviewDirectory = parakeetDirectory is not null &&
            new LocalParakeetModelProbe().Probe(parakeetDirectory).Int8Complete ? parakeetDirectory : null;
        _meetingWhisperPreviewDirectory = whisperDirectory is not null &&
            new LocalWhisperModelProbe().Probe(whisperDirectory).PreviewSmallComplete ? whisperDirectory : null;
        var runtimeDisabled = string.Equals(
            Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_DISABLE_LOCAL_RUNTIME"), "1", StringComparison.Ordinal);
        if (_lastHardwareSnapshot is null && _meetingLiveWordsHardware is null && !runtimeDisabled &&
            (_meetingParakeetPreviewDirectory ?? _meetingWhisperPreviewDirectory) is not null)
        {
            // Dictation reads the hardware only when it has a model of its own, and live words may have theirs first.
            _meetingLiveWordsHardware = await Task.Run(() => new WindowsHardwareDiscovery().ProbeAsync()).ConfigureAwait(true);
        }
    }

    private void ForgetMeetingLiveWordsModel(bool parakeet)
    {
        if (parakeet)
        {
            _meetingParakeetPreviewDirectory = null;
        }
        else
        {
            _meetingWhisperPreviewDirectory = null;
        }
    }

    private string CurrentMeetingLiveWordsLanguage() =>
        MeetingTranscriptionTab.EffectiveLiveLanguage(_settings.Preferences.EffectiveMeetings, CurrentWhisperLanguage());

    /// <summary>What shows words during a meeting: EnviousMeet's own engine and language, or dictation's where it has none.
    /// Nothing here asks whether dictation shows a preview. It stays on the processor, because it runs all meeting long.</summary>
    private RuntimeWorkerTranscriptionOptions? ResolveMeetingLiveWordsOptions()
    {
        if ((_lastHardwareSnapshot ?? _meetingLiveWordsHardware) is not { } hardware)
        {
            return null;
        }

        var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        var parakeet = _meetingParakeetPreviewDirectory;
        var whisper = _meetingWhisperPreviewDirectory;
        var language = CurrentMeetingLiveWordsLanguage();
        var plan = LivePreviewRuntimeResolver.Resolve(
            _settings.Preferences.EffectiveMeetings.LiveWordsEngine ?? _settings.Preferences.LivePreviewEngine,
            worker,
            hardware,
            parakeet,
            parakeet is not null,
            whisper,
            whisper is not null,
            language,
            CurrentMeetingLiveWordsLanguage);
        return plan is { Succeeded: true, EffectiveEngine: { } engine }
            ? BuildLivePreviewOptions(engine, worker, parakeet, whisper, hardware, language) with { CurrentLanguage = CurrentMeetingLiveWordsLanguage }
            : null;
    }

    private RuntimeWorkerLivePreviewEngine? CreateMeetingLiveWordsEngine()
    {
        var options = ResolveMeetingLiveWordsOptions();
        if (options is null)
        {
            return null;
        }

        var engine = new RuntimeWorkerLivePreviewEngine(options, _resourceArbiter);
        engine.WorkerStartFailed += () => QueueModelRecheck(options.ModelDirectory);
        return engine;
    }

    private void OnMeetingLiveSamples(MeetingTrackKind track, ReadOnlyMemory<float> samples, long elapsedMs)
    {
        if (track == MeetingTrackKind.Microphone && _meetingRecorder?.MuteGate.IsMicMuted == true)
        {
            return;
        }

        if (RecordMeetingAudioActivity(samples.Span) && track == MeetingTrackKind.System)
        {
            Interlocked.Exchange(ref _lastMeetingCallSoundUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        }

        _meetingLiveWordsController?.PushSamples(track, samples, elapsedMs);
    }

    private DateTimeOffset? MeetingCallSoundHeardAtUtc() =>
        Volatile.Read(ref _lastMeetingCallSoundUtcTicks) is > 0 and var ticks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;

    private bool RecordMeetingAudioActivity(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i += 8)
        {
            if (Math.Abs(samples[i]) >= MeetingAudioActivityThreshold)
            {
                Interlocked.Exchange(ref _lastMeetingAudioActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                return true;
            }
        }

        return false;
    }

    private bool HasRecentMeetingAudioActivity()
    {
        var ticks = Volatile.Read(ref _lastMeetingAudioActivityUtcTicks);
        if (ticks <= 0)
        {
            return false;
        }

        var lastUtc = new DateTimeOffset(ticks, TimeSpan.Zero);
        return DateTimeOffset.UtcNow - lastUtc <= RecentMeetingAudioWindow;
    }

    private void OnMeetingStateChangedForCallsAndLiveWords()
    {
        var coordinator = _meetingCoordinator;
        var isRecording = coordinator?.IsRecording == true;
        var activeId = coordinator?.ActiveMeetingId;

        if (isRecording && !_wasMeetingRecording)
        {
            _wasMeetingRecording = true;
            Interlocked.Exchange(ref _lastMeetingAudioActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (activeId.HasValue)
            {
                _meetingLiveWordsController?.BeginSession(activeId.Value);
            }

            if (_nextMeetingStartOwnedByCallDetector)
            {
                _nextMeetingStartOwnedByCallDetector = false;
            }
            else
            {
                _callDetector?.NotifyRecordingStartedManually();
                if (string.Equals(_callDetector?.LatestSignal?.AppName, "Google Voice", StringComparison.Ordinal))
                {
                    _activeMeetingIsGoogleVoiceCall = true;
                }
            }

            _callWithReadControls = null;
            _meetingMuteFollowerCoordinator?.StartSession();
            _meetingCallerCoordinator?.StartSession();
            _meetingCallNamesCoordinator?.StartSession();
            PostToLiveWindow(window => window.DismissMeetingCallCardIfVisible());
            return;
        }

        if (!isRecording && _wasMeetingRecording)
        {
            _wasMeetingRecording = false;
            _nextMeetingStartOwnedByCallDetector = false;
            _activeMeetingIsGoogleVoiceCall = false;
            _hasUatLiveWordsSeed = false;
            _ = _meetingCallerCoordinator?.StopSessionAsync();
            _ = _meetingCallNamesCoordinator?.StopSessionAsync();
            _ = _meetingMuteFollowerCoordinator?.StopSessionAsync(resetMuteGate: false);
            _callDetector?.NotifyRecordingStopped();
            _ = _meetingLiveWordsController?.StopSessionAsync();
            PostToLiveWindow(window => window.DismissMeetingCallCardIfVisible());
        }
    }

    private void SeedMeetingLiveWordsUatTranscript(Guid meetingId)
    {
        const string sampleLiveWords =
            "[00:08] Call audio: Let's double check that EnviousMeet captures both tracks cleanly.\n" +
            "[00:17] You: Call detection and live words are streaming locally while yielding to dictation.\n" +
            "[00:29] Call audio: Sounds great. Let's review the release checklist next.";
        _hasUatLiveWordsSeed = true;
        _meetingLiveWordsController?.SeedTranscriptForUat(meetingId, sampleLiveWords);
    }

    private void ApplyMeetingCallUatEventIfConfigured()
    {
        var requestedMute = Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_MEETING_MUTE")?.Trim();
        if (!string.IsNullOrEmpty(requestedMute) &&
            WindowsCallMuteReader.TryReadUatOverride("Zoom", DateTimeOffset.UtcNow, out var uatMuteReading))
        {
            var uatSnapshot = uatMuteReading.State switch
            {
                CallSelfMuteState.Muted => new MeetingMuteFollowSnapshot(MeetingMuteFollowState.Muted, ShouldMuteMicrophone: true, uatMuteReading.AppName),
                CallSelfMuteState.Unmuted => new MeetingMuteFollowSnapshot(MeetingMuteFollowState.Unmuted, ShouldMuteMicrophone: false, uatMuteReading.AppName),
                _ => new MeetingMuteFollowSnapshot(MeetingMuteFollowState.CannotSee, ShouldMuteMicrophone: false, uatMuteReading.AppName),
            };
            if (_meetingCoordinator?.IsRecording == true && _settings.Preferences.EffectiveMeetings.FollowCallMuteInMeetings)
            {
                _meetingRecorder?.MuteGate.SetMicMutedByCallFollow(uatSnapshot.ShouldMuteMicrophone);
            }

            PostToLiveWindow(window => window.ApplyUatMeetingMuteFollowStatus(uatSnapshot));
        }

        if (WindowsGoogleVoiceCallerReader.TryReadUatOverride(out _) &&
            _meetingCoordinator?.IsRecording == true &&
            _meetingCallerCoordinator is { } callerCoordinator)
        {
            _ = callerCoordinator.PollOnceAsync();
        }

        var requested = Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_CALL_EVENT")?.Trim();
        if (string.IsNullOrEmpty(requested))
        {
            return;
        }

        if (string.Equals(requested, "ask", StringComparison.OrdinalIgnoreCase))
        {
            _pendingCallAppName = "Zoom";
            PostToLiveWindow(window => window.TryShowMeetingCallAskCard("Zoom"));
        }
        else if (string.Equals(requested, "calling-site-ask", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(requested, "google-voice-ask", StringComparison.OrdinalIgnoreCase))
        {
            _pendingCallAppName = "Google Voice";
            PostToLiveWindow(window => window.TryShowMeetingCallAskCard("Google Voice"));
        }
        else if (string.Equals(requested, "hubspot-ask", StringComparison.OrdinalIgnoreCase))
        {
            _pendingCallAppName = "HubSpot";
            PostToLiveWindow(window => window.TryShowMeetingCallAskCard("HubSpot"));
        }
        else if (string.Equals(requested, "google-voice-autostart", StringComparison.OrdinalIgnoreCase))
        {
            var signal = CallAppCatalog.MatchActiveCall(
                new ActiveCaptureProcess[] { new(99999, "chrome", HasAudioSignal: true) },
                new OpenWindowInfo[] { new(99999, "chrome", "Calls - Google Voice", "https://voice.google.com/u/0/calls") });
            var uatDecision = new CallDetectionPolicy().Evaluate(
                DateTimeOffset.UtcNow,
                MeetingCallDetectionMode.AutoStart,
                signal,
                isMeetingRecording: false,
                isDictationActive: false);
            if (uatDecision.Action == CallDetectionActionKind.ShowAskPrompt)
            {
                _pendingCallAppName = uatDecision.AppName;
                PostToLiveWindow(window => window.TryShowMeetingCallAskCard(uatDecision.AppName));
            }
        }
        else if (string.Equals(requested, "end-countdown", StringComparison.OrdinalIgnoreCase))
        {
            PostToLiveWindow(window => window.TryShowMeetingCallEndCountdownCard("Zoom", remainingSeconds: 8));
        }
    }

    private void OnCallDetectorDecisionRaised(CallDetectionDecision decision)
    {
        if (Leaving || _disposed)
        {
            return;
        }

        switch (decision.Action)
        {
            case CallDetectionActionKind.ShowAskPrompt:
                _pendingCallAppName = decision.AppName;
                _pendingCallIsAddedApp = decision.IsAddedApp;
                PostToLiveWindow(window =>
                {
                    if (window.TryShowMeetingCallAskCard(decision.AppName))
                    {
                        _callDetector?.NotifyAskPromptShown();
                    }
                    else
                    {
                        _callDetector?.NotifyAskPromptDeferred();
                    }
                });
                break;

            case CallDetectionActionKind.DismissAskPrompt:
                PostToLiveWindow(window => window.DismissMeetingCallCardIfVisible());
                break;

            case CallDetectionActionKind.StartAutoRecording:
                if (Interlocked.CompareExchange(ref _callDecisionHandlingInProgress, 1, 0) == 0)
                {
                    _ = StartMeetingFromCallDetectorAsync(decision.AppName, isAutoStart: true);
                }

                break;

            case CallDetectionActionKind.ShowEndCountdown:
            case CallDetectionActionKind.UpdateEndCountdown:
                PostToLiveWindow(window =>
                {
                    if (window.TryShowMeetingCallEndCountdownCard(decision.AppName, decision.RemainingSeconds, decision.IsQuietCheck))
                    {
                        if (decision.Action == CallDetectionActionKind.ShowEndCountdown)
                        {
                            _callDetector?.NotifyEndCountdownShown();
                        }
                    }
                    else
                    {
                        _callDetector?.NotifyEndCountdownDeferred();
                    }
                });
                break;

            case CallDetectionActionKind.DismissEndCountdown:
                PostToLiveWindow(window => window.DismissMeetingCallCardIfVisible());
                break;

            case CallDetectionActionKind.AutoStopRecording:
                if (Interlocked.CompareExchange(ref _callDecisionHandlingInProgress, 1, 0) == 0)
                {
                    _ = StopMeetingFromCallDetectorAsync(decision.MicReleasedAtUtc, decision.AppName);
                }

                break;
        }
    }

    internal async Task StartMeetingFromCallAskAsync(CancellationToken cancellationToken = default)
    {
        _isMeetingAskCardVisibleOnOverlay = false;
        if (Leaving || _disposed)
        {
            return;
        }

        var appName = _pendingCallAppName;
        if (Interlocked.CompareExchange(ref _callDecisionHandlingInProgress, 1, 0) == 0)
        {
            await StartMeetingFromCallDetectorAsync(appName, isAutoStart: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal void DismissCallAskFromUi()
    {
        _isMeetingAskCardVisibleOnOverlay = false;
        _callDetector?.NotifyAskDismissed();
    }

    private void NotifyOverlayStatusChangedForCallPrompt(Core.Presentation.DictationStatus? status)
    {
        if (status is { State: Core.Presentation.DictationOverlayState.MeetingCallAsk })
        {
            _isMeetingAskCardVisibleOnOverlay = true;
            return;
        }

        if (!_isMeetingAskCardVisibleOnOverlay)
        {
            return;
        }

        _isMeetingAskCardVisibleOnOverlay = false;
        if (status.HasValue)
        {
            // Non-hidden status (e.g. Recording/Processing) displaced the Ask card -> re-offer once clear.
            _callDetector?.NotifyAskPromptDeferred();
        }
    }

    internal async Task StopMeetingFromCallEndAsync(CancellationToken cancellationToken = default)
    {
        if (Leaving || _disposed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _callDecisionHandlingInProgress, 1, 0) == 0)
        {
            await StopMeetingFromCallDetectorAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    internal void KeepRecordingFromCallEndUi()
    {
        _callDetector?.NotifyKeepRecording();
    }

    private async Task StartMeetingFromCallDetectorAsync(
        string? appName,
        bool isAutoStart,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Leaving || _meetingCoordinator is null || _meetingCoordinator.IsRecording)
            {
                return;
            }

            _nextMeetingStartOwnedByCallDetector = true;
            _activeMeetingIsGoogleVoiceCall = string.Equals(appName, "Google Voice", StringComparison.Ordinal);
            if (!isAutoStart)
            {
                _callDetector?.NotifyRecordingStartedFromAsk(appName);
            }

            // An added app's meeting is titled like one started by hand: the app keeps no name to recognise it by.
            var addedApp = !isAutoStart && _pendingCallIsAddedApp;
            var initialTitle = addedApp || string.IsNullOrWhiteSpace(appName) ? null : CallAppCatalog.DetectedCallTitle(appName);
            var startResult = await _meetingCoordinator
                .StartMeetingAsync(
                    captureSystemAudio: true,
                    initialTitle: initialTitle,
                    isDefaultCallTitle: !addedApp,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (startResult.Succeeded && isAutoStart)
            {
                // Nobody pressed anything, so the pill says what started.
                PostToLiveWindow(window => window.TryShowMeetingCallNote(appName));
            }
            else if (!startResult.Succeeded && _meetingCoordinator.IsRecording)
            {
                // Record was pressed in the same moment and won: that recording takes up the call.
                _nextMeetingStartOwnedByCallDetector = false;
                _callDetector?.NotifyRecordingStartedManually();
            }
            else if (!startResult.Succeeded)
            {
                _nextMeetingStartOwnedByCallDetector = false;
                _activeMeetingIsGoogleVoiceCall = false;
                _callDetector?.NotifyRecordingStopped();
                NotifyMeetingActionNotice(
                    Loc.T("Meeting recording could not start"),
                    startResult.ErrorMessage ?? Loc.T("Check that your microphone is connected and allowed in Windows Privacy settings."),
                    isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            _nextMeetingStartOwnedByCallDetector = false;
            _activeMeetingIsGoogleVoiceCall = false;
            _callDetector?.NotifyRecordingStopped();
        }
        catch
        {
            _nextMeetingStartOwnedByCallDetector = false;
            _activeMeetingIsGoogleVoiceCall = false;
            _callDetector?.NotifyRecordingStopped();
        }
        finally
        {
            Interlocked.Exchange(ref _callDecisionHandlingInProgress, 0);
        }
    }

    private async Task StopMeetingFromCallDetectorAsync(
        DateTimeOffset? micReleasedAtUtc = null,
        string? appName = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            PostToLiveWindow(window => window.DismissMeetingCallCardIfVisible());
            if (Leaving || _meetingCoordinator?.NextPress != MeetingPress.Stop)
            {
                return;
            }

            // Muting can let go of the microphone too. Only a call whose buttons were read before and whose leave
            // button is now seen to be gone is over; otherwise a late word may be somebody in the call: it is kept.
            var meetingId = _meetingCoordinator.ActiveMeetingId;
            if (micReleasedAtUtc is not null &&
                (_callWithReadControls is not { } call || call.AppName != appName || _callMuteReader is not { } reader ||
                 await reader.ReadLeaveButtonAsync(call, cancellationToken).ConfigureAwait(false) != false))
            {
                micReleasedAtUtc = null;
            }

            // The person may have stopped this meeting, and started another, while the button was looked for.
            if (_meetingCoordinator?.NextPress != MeetingPress.Stop || _meetingCoordinator.ActiveMeetingId != meetingId)
            {
                return;
            }

            var stopResult = await _meetingCoordinator.StopMeetingAsync(micReleasedAtUtc, cancellationToken).ConfigureAwait(false);
            if (!stopResult.Succeeded)
            {
                NotifyMeetingActionNotice(
                    Loc.T("Meeting recording could not stop cleanly"),
                    stopResult.ErrorMessage ?? Loc.T("Check your audio and storage settings."),
                    isError: true);
                return;
            }

            if (stopResult.UsedMicOnlyFallback)
            {
                NotifyMeetingActionNotice(
                    Loc.T("Recorded microphone only"),
                    Loc.T("Call audio capture was unavailable on this device. Your microphone track was saved and is being transcribed."),
                    isError: false);
            }

            if (stopResult.Record is { } stoppedRecord)
            {
                PostToLiveWindow(window =>
                {
                    _ = window.NotifyHistoryChangedAsync();
                    _ = window.OpenMeetingDetailAsync(stoppedRecord.Id);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _callDecisionHandlingInProgress, 0);
        }
    }

    private async Task DisposeCallDetectionAndLiveWordsAsync()
    {
        if (_meetingCallerCoordinator is { } callerCoordinator)
        {
            _meetingCallerCoordinator = null;
            await callerCoordinator.DisposeAsync().ConfigureAwait(false);
        }

        if (_meetingCallNamesCoordinator is { } callNames)
        {
            _meetingCallNamesCoordinator = null;
            await callNames.DisposeAsync().ConfigureAwait(false);
        }

        if (_meetingMuteFollowerCoordinator is { } muteFollower)
        {
            _meetingMuteFollowerCoordinator = null;
            muteFollower.StatusChanged -= OnMeetingMuteFollowStatusChanged;
            await muteFollower.DisposeAsync().ConfigureAwait(false);
        }

        _meetingRecorder?.MuteGate.Reset();

        if (_callDetector is { } detector)
        {
            _callDetector = null;
            detector.DecisionRaised -= OnCallDetectorDecisionRaised;
            await detector.DisposeAsync().ConfigureAwait(false);
        }

        if (_meetingLiveWordsController is { } liveWords)
        {
            _meetingLiveWordsController = null;
            await liveWords.DisposeAsync().ConfigureAwait(false);
        }

        _captureAudioSessionWatcher = null;
        _callMuteReader = null;
        _googleVoiceCallerReader = null;
    }
}
