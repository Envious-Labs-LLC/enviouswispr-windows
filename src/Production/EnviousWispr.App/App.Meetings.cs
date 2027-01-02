using EnviousWispr.Core.Localization;
using EnviousWispr.App.Composition;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.LLM.EgM;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Shell;

namespace EnviousWispr.App;

/// <summary>EnviousMeet store, dual-track capture, dictation-first final pass, summary, and tray wiring.</summary>
public partial class App
{
    private MeetingStore? _meetingStore;
    private WasapiMeetingRecorder? _meetingRecorder;
    private MeetingCoordinator? _meetingCoordinator;
    private MeetingSummaryService? _meetingSummaryService;
    private MeetingAutoSummaryWriter? _autoSummaries;
    private MeetingExportService? _meetingExportService;
    private NoteSendService? _noteSendService;
    private ObsidianDestination? _obsidian;
    private NoteSendService? _notionSendService;
    private NotionDestination? _notion;
    private NoteSendService? _oneNoteSendService;
    private OneNoteDestination? _oneNote;
    private NoteClientStore? _noteClients;
    private NoteAutoSender? _noteAuto;
    private WindowsMeetingUiHost? _meetingUiHost;
    private System.Threading.Timer? _trayMeetingTimer;
    private readonly object _meetingHealthGate = new();
    private readonly object _egMServerGate = new();
    private EgMServerManager? _egMServerManager;
    private (string ServerExecutable, string ModelEntryPath, string? LoraPath)? _egMServerKey;
    private string? _cachedActiveEgMModelDir;
    private volatile bool _egMRemovalInProgress;
    private MeetingCaptureHealth _announcedMeetingHealth = MeetingCaptureHealth.Fine;
    private bool _saidNoSpeechEngine;
    private static readonly TimeSpan MeetingDeviceListLimit = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The History rows the saved meetings would have, for rebuilding a damaged history file. Read from
    /// the meeting folders by a reader of its own: the store asks before the meeting page exists.
    /// </summary>
    private List<DictationHistoryEntry> ReadSavedMeetingHistoryEntries()
    {
        using var meetings = new MeetingStore(Path.Combine(_dataDirectory, "Meetings"));
        return MeetingCoordinator.BuildSavedHistoryEntries(
            meetings.LoadAllAsync().GetAwaiter().GetResult(),
            id => meetings.LoadSummaryLineAsync(id).GetAwaiter().GetResult());
    }

    private void InitializeMeetingsInfrastructure()
    {
        var meetingsDir = Path.Combine(_dataDirectory, "Meetings");
        _meetingStore = new MeetingStore(meetingsDir);
        _meetingRecorder = new WasapiMeetingRecorder();

        _meetingCoordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
            _meetingRecorder,
            _meetingStore,
            _historyStore,
            _resourceArbiter,
            () => _transcriptionEngine,
            () => _settings.Preferences.Dictation.FinalEngine,
            cancellationToken => InputDeviceResolver.ResolveDeviceToOpenAsync(
                _presentation is { Closing: false } presentation ? presentation.DeviceCatalog() : null,
                _settings.PreferredMicrophoneId,
                MeetingDeviceListLimit,
                cancellationToken),
            () => _settings.UserData.EffectiveCustomWords(),
            MeetingWaveMixer.ReadMono16KhzWav,
            IsDictationActive: () =>
                _sessionController?.CurrentSession is not null ||
                _sessionCoordinator?.IsProcessing == true,
            GetBackgroundPreemptionToken: () => _resourceArbiter.CurrentBackgroundToken,
            GetHistoryRetentionDays: () => _settings.Preferences.History.RetentionDays,
            TimeProvider.System,
            OnLiveSamples: OnMeetingLiveSamples,
            GetExternalStartBlocker: GetUpdateInstallMeetingStartBlocker,
            GetMeetingPreferences: () => _settings.Preferences.EffectiveMeetings,
            ResolvePassEngineAsync: ResolveMeetingEngineForPassAsync,
            IsSpeechEngineChanging: () => _engineReconfiguration.CurrentCount == 0,
            IsHistoryEnabled: () => _settings.Preferences.History.IsEnabled,
            DetectSpeakers: DetectSpeakersAsync,
            GetSavedMeetingPreferencesAsync: GetSavedMeetingPreferencesAsync,
            GetDictationLanguage: CurrentWhisperLanguage,
            GetSummaryOwedFor: () =>
            {
                var preferences = _settings.Preferences;
                var meetings = preferences.EffectiveMeetings;
                return meetings.WriteSummaryWhenMeetingEnds
                    ? MeetingSummaryProviderFactory.Destination(meetings, preferences.Polish)?.Key
                    : null;
            }));

        InitializeCallDetectionAndLiveWords();

        _meetingSummaryService = new MeetingSummaryService(
            _meetingStore,
            () => _settings.Preferences.EffectiveMeetings,
            prefs => ResolveSummaryProvider(prefs, automatic: false, out _),
            _meetingCoordinator.ApplySummaryHeaderAsync,
            TimeProvider.System,
            createAutomaticProvider: prefs => ResolveSummaryProvider(prefs, automatic: true, out _),
            onFault: RecordSummaryFault,
            resolveProvider: (prefs, automatic) =>
            {
                var provider = ResolveSummaryProvider(prefs, automatic, out var failureReason);
                return (provider, failureReason);
            },
            getCustomWords: () => _settings.UserData.EffectiveCustomWords(),
            isEgMDownloadingOrActivating: () => IsEgMDownloadOrActivationInFlight);

        _autoSummaries = new MeetingAutoSummaryWriter(
            new MeetingAutoSummaryEnvironment(
                _meetingStore,
                () => _settings.Preferences.EffectiveMeetings,
                meetings => MeetingSummaryProviderFactory.Destination(meetings, _settings.Preferences.Polish),
                IsDictationActive: () =>
                    _sessionController?.CurrentSession is not null ||
                    _sessionCoordinator?.IsProcessing == true,
                HasMeetingWork: () => _meetingCoordinator?.HasFinalPassWork == true,
                GetPreemptionToken: () => _resourceArbiter.CurrentBackgroundToken),
            run => !Leaving && _window is { } window
                ? window.WriteOwedMeetingSummaryAsync(run, RecordSummaryFault)
                : Task.FromResult(MeetingAutoSummaryResult.CannotWrite));
        // Raised when a meeting becomes ready and again when its speakers are named.
        _meetingCoordinator.MeetingUpdated += updated => _ = _autoSummaries.WakeAsync(updated);

        _meetingExportService = new MeetingExportService(_meetingStore, _meetingRecorder);
        // Obsidian's vault list is under Windows' roaming folder, read from the variable so a test run can move it.
        // Telemetry starts after this, so the count looks it up when a send finishes.
        _obsidian = new ObsidianDestination(
            _dataDirectory,
            Environment.GetEnvironmentVariable("APPDATA") ?? string.Empty,
            RecycleBin.TryRecycleCopy);
        _notion = new NotionDestination(_dataDirectory, _credentialStore.NotionSignInStore(), CurrentAppVersion());
        var noteOptions = new NoteSendOptions(_meetingStore, sent => _observabilityService?.RecordMeetingNoteSent(sent));
        _noteSendService = new NoteSendService(noteOptions, _obsidian);
        _notionSendService = new NoteSendService(noteOptions, _notion);
        _oneNote = new OneNoteDestination(_dataDirectory);
        _oneNoteSendService = new NoteSendService(noteOptions, _oneNote);
        _noteClients = new NoteClientStore(_dataDirectory);
        _noteAuto = new NoteAutoSender(new NoteAutoSendEnvironment(
            _meetingStore,
            (NoteSendService[])[_noteSendService, _notionSendService, _oneNoteSendService],
            _noteClients,
            // Before there is a window, nobody has typed anything.
            NotesAreSaved: id => _window?.MeetingNotes?.IsSaved(id) ?? true,
            OwnNames: () => _settings.Preferences.EffectiveMeetings.SummaryUserName is { } name &&
                !string.IsNullOrWhiteSpace(name) ? (string[])[name] : []));
        // The transcript, the title and a speaker's name all raise this one.
        _meetingCoordinator.MeetingUpdated += updated => WakeNoteSends(updated);
        _meetingUiHost = new WindowsMeetingUiHost(this);
        _meetingCoordinator.StateChanged += OnAppMeetingStateChanged;
        _meetingCoordinator.HistorySaveRefused += OnMeetingHistorySaveRefused;
        if (_historyStore is SqliteHistoryStore sqliteHistory)
        {
            sqliteHistory.MeetingIdsRemoved += OnHistoryMeetingIdsRemoved;
            sqliteHistory.Cleared += OnHistoryCleared;
        }
    }

    /// <summary>Looks at one meeting, or at all of the last days, for notes that go by themselves now.</summary>
    private void WakeNoteSends(Guid? meetingId = null)
    {
        if (!Leaving && _noteAuto is { } sender)
        {
            _ = meetingId is { } id ? sender.WakeAsync(id) : sender.WakeAsync();
        }
    }

    // The kind of error and never its message, which could carry words or an address.
    private void RecordSummaryFault(Exception exception) => _logger.Write(new AppLogEntry(
        DateTimeOffset.UtcNow,
        AppEventCode.MeetingSummaryFaulted,
        AppFailureCategory.Unknown,
        Fault: DeliveryFault.KindOf(exception)));

    /// <summary>The provider for one summary; <paramref name="automatic"/> when nobody pressed for it.</summary>
    private IPromptCompletionProvider? ResolveSummaryProvider(
        MeetingPreferences prefs,
        bool automatic,
        out MeetingSummaryFailureReason failureReason)
    {
        // ONE READ for the provider and for the question it asks, so they name the same place (#652).
        var polish = _settings.Preferences.Polish;
        double? installedRamGb = prefs.SummaryProvider == PolishProvider.EgM
            ? CurrentInstalledRamGb()
            : null;
        string? serverExe = null;
        EnviousWispr.LLM.EgM.EgMModelFiles? modelFiles = null;
        IEgMServerRuntime? egMRuntime = null;
        if (prefs.SummaryProvider == PolishProvider.EgM &&
            !_egMRemovalInProgress &&
            installedRamGb is { } ram &&
            EgMModelCatalog.IsRamSupported(ram))
        {
            serverExe = ResolveEgMServerExecutablePath();
            if (!string.IsNullOrWhiteSpace(serverExe) && File.Exists(serverExe))
            {
                modelFiles = ResolveEgMModelFilesSyncOrCached();
                if (modelFiles is not null && !_egMRemovalInProgress)
                {
                    egMRuntime = EnsureEgMServerRuntime(serverExe, modelFiles);
                }
            }
        }

        return MeetingSummaryProviderFactory.Create(
            prefs,
            polish.OpenAiAuthMode,
            _credentialStore,
            out failureReason,
            EnsureChatGptSessionStore(),
            polish.OllamaEndpoint,
            SummaryStillChosen(prefs, polish),
            // Read for each request: polish may be moved to this model while a long summary is being written.
            automatic
                ? () =>
                {
                    var now = _settings.Preferences.Polish;
                    return MeetingSummaryProviderFactory.AutomaticSummaryKeepAlive(
                        prefs,
                        polish.OllamaEndpoint,
                        EffectivePolishProvider(now) == PolishProvider.Ollama ? ConfiguredOllama(now) : null);
                }
                : null,
            installedRamGb: installedRamGb,
            resolveEgMServerExecutable: () => _egMRemovalInProgress ? null : (serverExe ?? ResolveEgMServerExecutablePath()),
            resolveEgMModelFiles: () => _egMRemovalInProgress ? null : (modelFiles ?? ResolveEgMModelFilesSyncOrCached()),
            egMServerRuntime: egMRuntime);
    }

    private static double CurrentInstalledRamGb() =>
        HardwareProfileSummary.GetCurrent().InstalledRamGb;

    private string ResolveEgMServerExecutablePath() =>
        EgMRuntimeLocator.ResolveServerExecutable(
            AppContext.BaseDirectory,
            _dataDirectory,
            _installOrigin.IsReleased(),
            Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_SERVER_EXE"));

    private async Task<(string? ModelDirectory, InstalledModelVersion? StoreInstalled)> ResolveEgMModelLocationAsync(
        CancellationToken cancellationToken = default)
    {
        var active = await Task.Run(
            () => OfflineModelStore.OpenActiveOfflineAsync(EgMModelCatalog.ModelId, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var storeInstalled = active.Succeeded ? active.Installed : null;
        var resolvedDirectory = InstalledModelLocator.Resolve(
            Environment.GetEnvironmentVariable("ENVIOUSWISPR_EGM_MODEL_DIR"),
            storeInstalled?.DirectoryPath,
            EgMRuntimeLocator.DefaultModelDirectory(_dataDirectory),
            DevelopmentModelDirectory(EgMModelCatalog.ModelId),
            dir => EgMRuntimeLocator.IsModelDirectoryReady(dir));
        Volatile.Write(ref _cachedActiveEgMModelDir, resolvedDirectory);
        return (resolvedDirectory, storeInstalled);
    }

    private EnviousWispr.LLM.EgM.EgMModelFiles? ResolveEgMModelFilesSyncOrCached()
    {
        if (_egMRemovalInProgress)
        {
            return null;
        }

        var envOverride = Environment.GetEnvironmentVariable("ENVIOUSWISPR_EGM_MODEL_DIR");
        var cachedDir = Volatile.Read(ref _cachedActiveEgMModelDir);
        var resolvedDir = string.IsNullOrWhiteSpace(envOverride) &&
            !string.IsNullOrWhiteSpace(cachedDir) &&
            EgMRuntimeLocator.IsModelDirectoryReady(cachedDir)
            ? cachedDir
            : Task.Run(() => ResolveEgMModelLocationAsync()).GetAwaiter().GetResult().ModelDirectory;
        var resolved = EgMRuntimeLocator.TryResolveInDirectory(resolvedDir);
        return resolved is null
            ? null
            : new EnviousWispr.LLM.EgM.EgMModelFiles(resolved.BaseEntryPath, resolved.LoraAdapterPath);
    }

    private EgMServerManager EnsureEgMServerRuntime(
        string serverExecutable,
        EnviousWispr.LLM.EgM.EgMModelFiles modelFiles)
    {
        var nextKey = (
            ServerExecutable: Path.GetFullPath(serverExecutable),
            ModelEntryPath: Path.GetFullPath(modelFiles.ModelEntryPath),
            LoraPath: string.IsNullOrWhiteSpace(modelFiles.LoraPath) ? null : Path.GetFullPath(modelFiles.LoraPath));

        EgMServerManager? previousToDispose = null;
        EgMServerManager current;
        lock (_egMServerGate)
        {
            if (_egMServerManager is not null && _egMServerKey == nextKey)
            {
                return _egMServerManager;
            }

            previousToDispose = _egMServerManager;
            var (decodeThreads, batchThreads) = HardwareProfileSummary.ChooseCpuThreadCounts();
            var options = new EgMServerOptions(
                ServerExecutable: nextKey.ServerExecutable,
                ModelEntryPath: nextKey.ModelEntryPath,
                LoraPath: nextKey.LoraPath,
                Threads: decodeThreads,
                BatchThreads: batchThreads,
                ResolveModelFiles: ct => Task.Run(
                    () => ResolveEgMModelFilesSyncOrCached()
                        ?? new EnviousWispr.LLM.EgM.EgMModelFiles(nextKey.ModelEntryPath, nextKey.LoraPath),
                    ct));
            current = new EgMServerManager(options);
            _egMServerManager = current;
            _egMServerKey = nextKey;
        }

        if (previousToDispose is not null)
        {
            try
            {
                Task.Run(() => previousToDispose.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
        }

        return current;
    }

    private async Task StopEgMServerBeforeDeleteAsync()
    {
        Volatile.Write(ref _cachedActiveEgMModelDir, null);
        EgMServerManager? manager;
        lock (_egMServerGate)
        {
            manager = _egMServerManager;
            _egMServerManager = null;
            _egMServerKey = null;
        }

        if (manager is not null)
        {
            await manager.StopAsync().ConfigureAwait(false);
            await manager.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void TerminateEgMRuntimeImmediately()
    {
        EgMServerManager? manager;
        lock (_egMServerGate)
        {
            manager = _egMServerManager;
        }

        manager?.TerminateImmediately();
    }

    private static string EgMBundleSizeText() =>
        EgOneBundleSizeText(EgMModelCatalog.ModelId)
        ?? WindowsSetupRules.FormatDownloadLabel(EgMModelCatalog.DownloadSizeBytes);

    private async Task<EgMModelState> ProbeEgMModelAsync()
    {
        var installedRamGb = CurrentInstalledRamGb();
        var isRamSupported = EgMModelCatalog.IsRamSupported(installedRamGb);
        var (resolvedDir, storeInstalled) = await ResolveEgMModelLocationAsync().ConfigureAwait(true);
        var storePackageInstalled = storeInstalled is not null;
        var legacyRoot = EgMRuntimeLocator.DefaultModelDirectory(_dataDirectory);
        var resolvedFiles = EgMRuntimeLocator.TryResolveInDirectory(resolvedDir);
        var isInstalled = resolvedFiles is not null;
        var canRemove = isInstalled &&
            (storePackageInstalled ||
             (EgMRuntimeLocator.IsModelDirectoryReady(legacyRoot) && Directory.Exists(legacyRoot)));
        var hasBundledManifest = BundledModelManifests.TryRead(EgMModelCatalog.ModelId) is not null;
        var hasServerExecutable = CheckEgOneServerExecutableExists();
        var bundleSizeText = EgMBundleSizeText();

        if (isInstalled)
        {
            var deliveryStage = _egMDelivery is { Stage: SpeechModelDelivery.Activating }
                ? SpeechModelDelivery.Activating
                : SpeechModelDelivery.Installed;
            if (deliveryStage == SpeechModelDelivery.Installed)
            {
                _egMDelivery = null;
            }

            return new EgMModelState(
                IsInstalled: true,
                CanRemove: canRemove,
                HasBundledManifest: hasBundledManifest,
                HasServerExecutable: hasServerExecutable,
                IsRamSupported: isRamSupported,
                InstalledRamGb: installedRamGb,
                DeliveryStage: deliveryStage,
                StatusDetail: deliveryStage == SpeechModelDelivery.Activating ? _egMDelivery?.Detail : null,
                BundleSizeText: bundleSizeText,
                InstalledVersion: storeInstalled?.Version);
        }

        if (_egMDelivery is { } transient)
        {
            return new EgMModelState(
                IsInstalled: false,
                CanRemove: false,
                HasBundledManifest: hasBundledManifest,
                HasServerExecutable: hasServerExecutable,
                IsRamSupported: isRamSupported,
                InstalledRamGb: installedRamGb,
                DeliveryStage: transient.Stage,
                DownloadPercent: transient.Percent,
                StatusDetail: transient.Detail,
                BundleSizeText: bundleSizeText);
        }

        return new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: hasBundledManifest,
            HasServerExecutable: hasServerExecutable,
            IsRamSupported: isRamSupported,
            InstalledRamGb: installedRamGb,
            DeliveryStage: SpeechModelDelivery.Missing,
            BundleSizeText: bundleSizeText);
    }

    private async Task RunScheduledDeliveryAsync(Func<Task> operation)
    {
        try
        {
            await operation().ConfigureAwait(true);
        }
        finally
        {
            RefreshEgMOtherDownloadInFlight();
        }
    }

    private void RefreshEgMOtherDownloadInFlight()
    {
        if (!Leaving)
        {
            var otherDownloadInFlight = _modelDownload is not null &&
                !EgMModelCatalog.IsModelId(_activeDownloadModelId);
            _window?.SetEgMOtherDownloadInFlight(otherDownloadInFlight);
        }
    }

    private bool IsEgMDownloadOrActivationInFlight =>
        _egMDelivery?.Stage is SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating ||
        (_modelDownload is not null && EgMModelCatalog.IsModelId(_activeDownloadModelId));

    private async Task RefreshEgMInventoryAsync()
    {
        var state = await ProbeEgMModelAsync().ConfigureAwait(true);
        var otherDownloadInFlight = _modelDownload is not null &&
            !EgMModelCatalog.IsModelId(_activeDownloadModelId);
        _window?.SetEgMModel(state, otherDownloadInFlight);
    }

    private void OnEgMModelDownloadRequested()
    {
        if (Leaving)
        {
            return;
        }

        if (!EgMModelCatalog.IsRamSupported(CurrentInstalledRamGb()))
        {
            _egMDelivery = new(
                SpeechModelDelivery.Missing,
                Detail: Loc.T("Requires 16 GB memory on this PC. Choose another summary engine."));
            _window?.ShowEgMNotice(Loc.T("Requires 16 GB memory"));
            _ = RefreshEgMInventoryAsync();
            return;
        }

        ScheduleModelDelivery(DeliverEgMModelAsync, busy => _window?.ShowEgMNotice(busy));
    }

    private async Task DeliverEgMModelAsync()
    {
        _window?.ShowEgMNotice(string.Empty);
        if (!EgMModelCatalog.IsRamSupported(CurrentInstalledRamGb()))
        {
            _egMDelivery = new(
                SpeechModelDelivery.Missing,
                Detail: Loc.T("Requires 16 GB memory on this PC. Choose another summary engine."));
            _window?.ShowEgMNotice(Loc.T("Requires 16 GB memory"));
            await RefreshEgMInventoryAsync().ConfigureAwait(true);
            return;
        }

        var existingState = await ProbeEgMModelAsync().ConfigureAwait(true);
        if (existingState.IsInstalled)
        {
            _egMDelivery = null;
            await RefreshEgMInventoryAsync().ConfigureAwait(true);
            _meetingUiHost?.NotifyStateChanged();
            return;
        }

        if (BundledModelManifests.TryRead(EgMModelCatalog.ModelId) is null)
        {
            var unavailable = Loc.T("EG-M cannot be downloaded in this build. Choose another summary engine.");
            _egMDelivery = new(SpeechModelDelivery.CannotDownload, Detail: unavailable);
            _window?.ShowEgMNotice(unavailable);
            await RefreshEgMInventoryAsync().ConfigureAwait(true);
            return;
        }

        using var download = new CancellationTokenSource();
        _modelDownload = download;
        _activeDownloadModelId = EgMModelCatalog.ModelId;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ModelDeliveryStarted));
        _egMDelivery = new(
            SpeechModelDelivery.Downloading,
            Percent: 0,
            Detail: Loc.Format("Downloading {0}…", EgMModelCatalog.DisplayName));
        await RefreshEgMInventoryAsync().ConfigureAwait(true);
        try
        {
            var result = await ProvisionWithUsageAsync(
                CreateBundledProvisioner(),
                EgMModelCatalog.ModelId,
                download.Token).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.ModelDeliveryFailed,
                    AppFailureCategory.ModelDelivery,
                    clock.ElapsedMilliseconds));
                _modelDownload = null;
                _activeDownloadModelId = null;
                var failureStage = result.Failure == ModelDeliveryFailure.Cancelled
                    ? SpeechModelDelivery.Cancelled
                    : SpeechModelDelivery.Failed;
                var failureSentence = FailureSentence(result);
                _egMDelivery = new(failureStage, Detail: failureSentence);
                _window?.ShowEgMNotice(failureSentence);
                await RefreshEgMInventoryAsync().ConfigureAwait(true);
                return;
            }

            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.ModelDeliveryCompleted,
                ElapsedMilliseconds: clock.ElapsedMilliseconds));
        }
        finally
        {
            _modelDownload = null;
            _activeDownloadModelId = null;
        }

        if (Leaving)
        {
            return;
        }

        _egMDelivery = new(
            SpeechModelDelivery.Activating,
            Detail: Loc.T("Verifying EG-M files on this PC."));
        await RefreshEgMInventoryAsync().ConfigureAwait(true);

        _egMDelivery = null;
        Volatile.Write(ref _cachedActiveEgMModelDir, null);
        await RefreshEgMInventoryAsync().ConfigureAwait(true);
        _meetingUiHost?.NotifyStateChanged();
        if (_autoSummaries is { } autoSummaries)
        {
            _ = autoSummaries.WakeAsync();
        }
    }

    private void OnEgMModelDownloadCancelRequested()
    {
        if (EgMModelCatalog.IsModelId(_activeDownloadModelId))
        {
            _modelDownload?.Cancel();
        }
    }

    private void OnEgMModelRemoveRequested() =>
        ScheduleModelDelivery(RemoveEgMModelAsync, busy => _window?.ShowEgMNotice(busy));

    private async Task RemoveEgMModelAsync()
    {
        _egMRemovalInProgress = true;
        _egMDelivery = null;
        try
        {
            if (Leaving)
            {
                return;
            }

            var removalOutcome = await ModelPackageCleaner.RemoveAsync(
                OfflineModelStore,
                EgMModelCatalog.ModelId,
                Path.Combine(ModelStoreRoot, EgMModelCatalog.ModelId),
                StopEgMServerBeforeDeleteAsync).ConfigureAwait(true);

            if (!removalOutcome.Succeeded)
            {
                _window?.ShowEgMNotice(
                    Loc.T("Could not remove all files for EG-M because another process is using them. Try again in a moment."));
            }

            if (Leaving)
            {
                return;
            }

            await RefreshEgMInventoryAsync().ConfigureAwait(true);
            _meetingUiHost?.NotifyStateChanged();
        }
        finally
        {
            _egMRemovalInProgress = false;
        }
    }

    /// <summary>
    /// A summary's transcript and notes are sent part by part, so each part asks whether the saved choice
    /// still names the place the first one went to. Null when nothing leaves this PC. Ref: #652.
    /// </summary>
    private Func<bool>? SummaryStillChosen(MeetingPreferences built, PolishPreferences builtPolish)
    {
        var destination = SummaryDestinationOf(built, builtPolish);
        if (destination is null)
        {
            return null;
        }

        return () =>
        {
            var now = _settings.Preferences;
            return SummaryDestinationOf(now.EffectiveMeetings, now.Polish) == destination;
        };
    }

    /// <summary>Read as the factory reads it, so a blank model and its default are one place.</summary>
    private static string? SummaryDestinationOf(MeetingPreferences meetings, PolishPreferences polish) =>
        PolishDestination.Of(
            meetings.SummaryProvider,
            meetings.SummaryProvider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
                ? MeetingSummaryProviderFactory.ResolveCloudModel(
                    meetings.SummaryProvider, meetings.SummaryModelId, polish.OpenAiAuthMode)
                : meetings.SummaryModelId?.Trim(),
            polish.OpenAiAuthMode,
            string.IsNullOrWhiteSpace(meetings.SummaryOllamaEndpoint)
                ? polish.OllamaEndpoint
                : meetings.SummaryOllamaEndpoint);

    private void OnHistoryMeetingIdsRemoved(IReadOnlyCollection<Guid> meetingIds)
    {
        if (Leaving || meetingIds.Count == 0 || _meetingCoordinator is null)
        {
            return;
        }

        foreach (var meetingId in meetingIds)
        {
            _ = DeleteRemovedMeetingAsync(_meetingCoordinator, meetingId);
        }
    }

    // A note being written for the meeting is let finish before its folder goes.
    private async Task DeleteRemovedMeetingAsync(MeetingCoordinator coordinator, Guid meetingId)
    {
        using var held = _noteSendService is { } notes
            ? await notes.HoldAsync(meetingId).ConfigureAwait(false)
            : null;
        using var heldNotion = _notionSendService is { } notion
            ? await notion.HoldAsync(meetingId).ConfigureAwait(false)
            : null;
        using var heldOneNote = _oneNoteSendService is { } oneNote
            ? await oneNote.HoldAsync(meetingId).ConfigureAwait(false)
            : null;
        await coordinator.DeleteMeetingFromHistoryRemovalAsync(meetingId).ConfigureAwait(false);
    }

    private void OnHistoryCleared() => _ = _meetingCoordinator?.ForgetOwedHistoryAsync();

    private void StartMeetingStartupInitialization()
    {
        _ = Task.Run(async () =>
        {
            if (Leaving || _meetingCoordinator is null)
            {
                return;
            }

            try
            {
                await _meetingCoordinator.RecoverInterruptedMeetingsAsync(_startupCancellation.Token)
                    .ConfigureAwait(false);
                await _meetingCoordinator.WriteOwedHistoryAsync(_startupCancellation.Token)
                    .ConfigureAwait(false);
                await ApplyMeetingUatFixtureIfConfiguredAsync(_startupCancellation.Token)
                    .ConfigureAwait(false);
                // Summaries a quit or a crash left unwritten.
                _ = _autoSummaries?.WakeAsync();
                WakeNoteSends();
            }
            catch (OperationCanceledException) when (_startupCancellation.IsCancellationRequested)
            {
            }
            catch
            {
            }
        });
    }

    private bool TryRefuseDictationDuringMeeting(PushToTalkSignal signal)
    {
        if (signal != PushToTalkSignal.Pressed ||
            !MeetingDictationPolicy.ShouldPauseDictation(
                _meetingCoordinator?.IsRecording == true,
                _settings.Preferences.EffectiveMeetings))
        {
            return false;
        }

        PostToLiveWindow(window =>
            window.SetSessionStatus(DictationStatus.Busy(MeetingDictationPolicy.DictationPausedNoticeText)));
        return true;
    }

    private async Task ToggleMeetingRecordingFromTrayAsync()
    {
        if (Leaving || _meetingCoordinator is null)
        {
            return;
        }

        try
        {
            var press = _meetingCoordinator.NextPress;
            if (press == MeetingPress.Nothing)
            {
                return;
            }

            if (press == MeetingPress.Stop)
            {
                var stopResult = await _meetingCoordinator.StopMeetingAsync().ConfigureAwait(false);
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

                return;
            }

            var startResult = await _meetingCoordinator.StartMeetingAsync().ConfigureAwait(false);
            if (!startResult.Succeeded)
            {
                NotifyMeetingActionNotice(
                    Loc.T("Meeting recording could not start"),
                    startResult.ErrorMessage ?? Loc.T("Check that your microphone is connected and allowed in Windows Privacy settings."),
                    isError: true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            NotifyMeetingActionNotice(
                Loc.T("Meeting action failed"),
                Loc.T("Could not change the meeting recording state cleanly. Check your audio and storage settings."),
                isError: true);
        }
    }

    private void NotifyMeetingActionNotice(string title, string message, bool isError)
    {
        if (Leaving)
        {
            return;
        }

        ShowTrayWarning(title, message);
        PostToLiveWindow(window => window.SetReliabilityNotice(title, message, isError));
    }

    private void ShowTrayWarning(string title, string message)
    {
        try
        {
            _trayIcon?.ShowWarningNotice(title, message);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnAppMeetingStateChanged()
    {
        AnnounceMeetingCaptureHealth();
        UpdateTrayMeetingState();
        OnMeetingStateChangedForCallsAndLiveWords();
        RefreshMeetingOverlay();
    }

    /// <summary>Says once, in the pill and as a Windows notice, what a meeting stops or starts recording, or cannot do.</summary>
    private void AnnounceMeetingCaptureHealth()
    {
        MeetingCaptureNotice? notice;
        lock (_meetingHealthGate)
        {
            var coordinator = _meetingCoordinator;
            var recording = coordinator?.IsRecording == true;
            var health = recording ? coordinator!.ActiveCaptureHealth : MeetingCaptureHealth.Fine;
            notice = recording
                ? MeetingCaptureCopy.Notice(_announcedMeetingHealth, health, coordinator!.ActiveCallSoundWanted)
                : null;
            _announcedMeetingHealth = health;
            // SAID AS THE RECORDING STARTS, by whichever route started it: with no speech engine there are no words.
            // Once a recording, and only once it is really said: the models may still be being looked for.
            _saidNoSpeechEngine &= recording;
            if (recording && !_saidNoSpeechEngine && notice is null && _speechModelsLooked &&
                _transcriptionEngine is null && _installedFinalEngines.Count == 0)
            {
                notice = MeetingCaptureCopy.NoSpeechEngine;
                _saidNoSpeechEngine = true;
            }
        }

        if (notice is null)
        {
            return;
        }

        PostToLiveWindow(window =>
        {
            // Only bad news carries a title.
            window.TryShowMeetingNotice(notice.Pill, warning: notice.Title is not null, notice.Action);
            if (notice is { Title: { } title, Body: { } body })
            {
                ShowTrayWarning(title, body);
            }
        });
    }

    private void OnMeetingHistorySaveRefused(Guid meetingId, bool stillListed) => PostToLiveWindow(window =>
    {
        var text = stillListed ? MeetingCaptureCopy.NotSaved : MeetingCaptureCopy.NotInHistory;
        window.TryShowMeetingNotice(text, warning: true);
        ShowTrayWarning(Loc.T("Meeting not saved to History"), text);
        // Its page is now the only way to it, and a stop from the tray icon opens and shows none.
        if (!stillListed)
        {
            window.BringToFront();
            _ = window.OpenMeetingDetailAsync(meetingId);
        }
    });

    private void UpdateTrayMeetingState()
    {
        if (_trayIcon is null || _meetingCoordinator is null)
        {
            return;
        }

        var isRecording = _meetingCoordinator.IsRecording;
        var elapsed = _meetingCoordinator.ActiveElapsed;
        try
        {
            _trayIcon.SetMeetingRecordingState(isRecording, elapsed);
        }
        catch (ObjectDisposedException)
        {
        }

        if (isRecording)
        {
            _trayMeetingTimer ??= new System.Threading.Timer(
                _ =>
                {
                    if (Leaving || _meetingCoordinator is null || _trayIcon is null || !_meetingCoordinator.IsRecording)
                    {
                        StopTrayMeetingTimer();
                        return;
                    }

                    try
                    {
                        _trayIcon.SetMeetingRecordingState(true, _meetingCoordinator.ActiveElapsed);
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    ShowMeetingOverlayTime();
                },
                null,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1));
        }
        else
        {
            StopTrayMeetingTimer();
        }
    }

    private void StopTrayMeetingTimer()
    {
        var timer = Interlocked.Exchange(ref _trayMeetingTimer, null);
        timer?.Dispose();
    }

    private async Task DisposeMeetingsAsync()
    {
        StopTrayMeetingTimer();
        // First: it reads the meetings, and nothing may leave once the app is closing.
        _noteAuto?.Dispose();
        await DisposeCallDetectionAndLiveWordsAsync().ConfigureAwait(false);
        if (_historyStore is SqliteHistoryStore sqliteHistory)
        {
            sqliteHistory.MeetingIdsRemoved -= OnHistoryMeetingIdsRemoved;
            sqliteHistory.Cleared -= OnHistoryCleared;
        }

        if (_meetingCoordinator is not null)
        {
            _meetingCoordinator.StateChanged -= OnAppMeetingStateChanged;
            _meetingCoordinator.HistorySaveRefused -= OnMeetingHistorySaveRefused;
            await _meetingCoordinator.DisposeAsync().ConfigureAwait(false);
        }

        await StopEgMServerBeforeDeleteAsync().ConfigureAwait(false);
        _meetingStore?.Dispose();
    }

    private async Task ApplyMeetingUatFixtureIfConfiguredAsync(CancellationToken cancellationToken)
    {
        var fixture = Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_MEETING_FIXTURE")?.Trim();
        if (string.IsNullOrEmpty(fixture) || _meetingStore is null || _meetingCoordinator is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var meetingId = Guid.NewGuid();
        var historyId = Guid.NewGuid();

        if (string.Equals(fixture, "active", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fixture, "google-voice-active", StringComparison.OrdinalIgnoreCase))
        {
            var isGoogleVoiceFixture = string.Equals(fixture, "google-voice-active", StringComparison.OrdinalIgnoreCase);
            await SaveMeetingPreferencesFromAppAsync(p => p with { PauseDictationDuringMeetings = true }, cancellationToken)
                .ConfigureAwait(false);
            var activeRecord = MeetingRecord.CreateNew(
                meetingId,
                historyId,
                now - TimeSpan.FromMinutes(2),
                _settings.Preferences.Dictation.FinalEngine,
                isGoogleVoiceFixture ? "Google Voice call" : "Weekly Product Sync (UAT Live)",
                hasCustomTitle: !isGoogleVoiceFixture) with
            {
                MicStatus = MeetingTrackStatus.Captured,
                SystemStatus = MeetingTrackStatus.Captured,
            };
            if (isGoogleVoiceFixture)
            {
                _activeMeetingIsGoogleVoiceCall = true;
            }

            await _meetingCoordinator.AttachSyntheticActiveSessionForUatAsync(
                activeRecord,
                new UatSyntheticMeetingRecordingSession(meetingId, activeRecord.CreatedAtUtc),
                cancellationToken).ConfigureAwait(false);
            if (_meetingCallerCoordinator is not null && WindowsGoogleVoiceCallerReader.TryReadUatOverride(out _))
            {
                await _meetingCallerCoordinator.PollOnceAsync(cancellationToken).ConfigureAwait(false);
            }

            SeedMeetingLiveWordsUatTranscript(meetingId);
            PostToLiveWindow(window => window.OpenPage("meetings"));
            return;
        }

        if (string.Equals(fixture, "detail", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fixture, "detail-fallback", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fixture, "compare", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fixture, "google-voice-detail", StringComparison.OrdinalIgnoreCase))
        {
            MeetingTranscriptTurn[] turns =
            [
                new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.Microphone, 0, 4200, "Let's finalize the Windows release notes today."),
                new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.System, 4800, 9600, "Sounds good, I will verify the installer checklist this afternoon."),
            ];
            var transcript = MeetingTextUtilities.ComposePlainTranscript(turns);
            var segFileName = MeetingAudioFormat.FormatSegmentFileName(MeetingTrackKind.Microphone, 1, 0);
            var segPath = Path.Combine(_meetingStore.GetMeetingDirectory(meetingId), segFileName);
            WriteUatSampleToneWav(segPath, durationSeconds: 2);
            MeetingSegmentInfo[] micSegments =
            [
                new MeetingSegmentInfo(1, segFileName, 0, MeetingAudioFormat.SampleRate * 2),
            ];

            var fixtureEngine = _settings.Preferences.Dictation.FinalEngine;
            var fixtureEngineId = FinalAsrEngineChoices.ToPersistedValue(fixtureEngine);
            var fallbackNote = string.Equals(fixture, "detail-fallback", StringComparison.OrdinalIgnoreCase)
                ? MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(
                    FinalAsrEngine.Parakeet,
                    FinalAsrEngine.Whisper,
                    notInstalled: true)
                : null;
            var isGoogleVoiceDetail = string.Equals(fixture, "google-voice-detail", StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<MeetingCallParty>? uatCallParties = null;
            var detailTitle = "EnviousMeet UAT Sample Call";
            if (isGoogleVoiceDetail)
            {
                detailTitle = "Google Voice call";
                if (WindowsGoogleVoiceCallerReader.TryReadUatOverride(out var uatCaller) &&
                    uatCaller.Status == GoogleVoiceCallerReadStatus.Ok &&
                    uatCaller.Parties.Count > 0)
                {
                    uatCallParties = uatCaller.Parties;
                    detailTitle = MeetingCallerFormatter.FormatAutoTitle(uatCallParties, uatCaller.IsMergedCall)
                        ?? detailTitle;
                }
            }

            var readyRecord = new MeetingRecord(
                MeetingRecord.CurrentFormatVersion,
                meetingId,
                historyId,
                detailTitle,
                now - TimeSpan.FromMinutes(15),
                now - TimeSpan.FromMinutes(14),
                MeetingLifecycleState.Ready,
                fixtureEngine,
                MeetingTrackStatus.Captured,
                MeetingTrackStatus.Captured,
                micSegments,
                Array.Empty<MeetingSegmentInfo>(),
                turns,
                transcript,
                transcript,
                AudioKept: true,
                EngineId: fixtureEngineId,
                TotalDurationMs: 12_000,
                NotesRevision: 1,
                TranscriptEngineId: fixtureEngineId,
                EngineFallbackNote: fallbackNote,
                CallParties: uatCallParties,
                HasCustomTitle: !isGoogleVoiceDetail);
            await _meetingStore.SaveRecordAsync(readyRecord, cancellationToken).ConfigureAwait(false);
            await _meetingStore.SaveNotesAsync(meetingId, "- Verify Windows installer\n- Check SRT export", cancellationToken)
                .ConfigureAwait(false);
            await _meetingStore.SaveSummaryAsync(
                meetingId,
                "## Overview\nSynced on the Windows release checklist.\n\n## Action items\n- Verify the installer checklist.",
                cancellationToken).ConfigureAwait(false);
            if (string.Equals(fixture, "compare", StringComparison.OrdinalIgnoreCase))
            {
                await _meetingStore.SaveSummaryCandidateAsync(
                    meetingId,
                    new MeetingSummaryCandidate(
                        "## Overview\nSynced on the Windows release checklist.\n\n## Action items\n- Verify the installer checklist.",
                        "## Overview\nReviewed the release notes and confirmed installer sign-off today.\n\n## Decisions\n- Ship EnviousMeet Phase 1 after checklist verification.",
                        "Windows Release Sign-off",
                        now),
                    cancellationToken).ConfigureAwait(false);
            }
            await _historyStore.AddAsync(
                new DictationHistoryEntry(
                    historyId,
                    readyRecord.CreatedAtUtc,
                    transcript,
                    FinalAsrEngineChoices.ToPersistedValue(readyRecord.Engine),
                    WasPolished: false,
                    WasDelivered: false,
                    AudioDurationMs: readyRecord.EffectiveDurationMs,
                    TargetAppName: readyRecord.Title,
                    MeetingId: meetingId,
                    SearchKeywords: MeetingCallerFormatter.BuildHistorySearchKeywords(readyRecord.CallParties),
                    SnippetMask: HistorySnippetMask.None),
                _settings.Preferences.History.RetentionDays,
                now,
                cancellationToken).ConfigureAwait(false);

            PostToLiveWindow(window =>
            {
                _ = window.NotifyHistoryChangedAsync();
                _ = window.OpenMeetingDetailAsync(meetingId);
            });
        }
    }

    private async Task<MeetingEnginePassResolution> ResolveMeetingEngineForPassAsync(
        MeetingRecord record,
        CancellationToken cancellationToken)
    {
        var dictationEngine = _settings.Preferences.Dictation.FinalEngine;
        var dictationLanguage = CurrentWhisperLanguage();
        var sharedEngine = _transcriptionEngine;
        var sharedEngineType = _configuredTranscription?.Engine ?? dictationEngine;

        // The record holds what was chosen when it was recorded; the settings of today are for the next one.
        var requestedEngine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(
            record.RequestedEngineId,
            record.Engine);
        var effectiveLanguage = MeetingTranscriptEngineCatalog.ResolveRequestedLanguageCode(
            record.TranscriptLanguageCode,
            dictationLanguage);

        string? fallbackNote = null;
        var targetEngine = requestedEngine;

        if (!string.Equals(effectiveLanguage, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase) &&
            !LanguageCatalog.IsSupported(requestedEngine, effectiveLanguage))
        {
            if (sharedEngine is not null &&
                sharedEngineType != requestedEngine &&
                LanguageCatalog.IsSupported(sharedEngineType, effectiveLanguage))
            {
                fallbackNote = MeetingTranscriptEngineCatalog.BuildUnsupportedLanguageFallbackNote(
                    sharedEngineType,
                    requestedEngine,
                    effectiveLanguage);
                targetEngine = sharedEngineType;
            }
            else if (requestedEngine != FinalAsrEngine.Whisper && _installedFinalEngines.Contains(FinalAsrEngine.Whisper))
            {
                fallbackNote = MeetingTranscriptEngineCatalog.BuildUnsupportedLanguageFallbackNote(
                    FinalAsrEngine.Whisper,
                    requestedEngine,
                    effectiveLanguage);
                targetEngine = FinalAsrEngine.Whisper;
            }
            else
            {
                effectiveLanguage = LanguageCatalog.EffectiveRecognitionCode(requestedEngine, effectiveLanguage);
            }
        }

        var targetRecognitionLanguage = LanguageCatalog.EffectiveRecognitionCode(targetEngine, effectiveLanguage);
        var sharedRecognitionLanguage = LanguageCatalog.EffectiveRecognitionCode(sharedEngineType, dictationLanguage);
        if (sharedEngine is not null &&
            sharedEngineType == targetEngine &&
            string.Equals(targetRecognitionLanguage, sharedRecognitionLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return new MeetingEnginePassResolution(
                Succeeded: true,
                Engine: sharedEngine,
                EffectiveEngine: targetEngine,
                EffectiveEngineId: sharedEngine.EngineId,
                RequestedEngineId: record.RequestedEngineId,
                FallbackNote: fallbackNote,
                DisposeEngineAfterPass: false,
                EffectiveLanguageCode: targetRecognitionLanguage);
        }

        var dedicated = await TryCreateDedicatedMeetingEngineAsync(
            targetEngine,
            targetRecognitionLanguage,
            cancellationToken).ConfigureAwait(false);
        if (dedicated.Succeeded && dedicated.Engine is not null)
        {
            return new MeetingEnginePassResolution(
                Succeeded: true,
                Engine: dedicated.Engine,
                EffectiveEngine: targetEngine,
                EffectiveEngineId: dedicated.Engine.EngineId,
                RequestedEngineId: record.RequestedEngineId,
                FallbackNote: fallbackNote,
                DisposeEngineAfterPass: true,
                EffectiveLanguageCode: targetRecognitionLanguage);
        }

        if (sharedEngine is not null)
        {
            return new MeetingEnginePassResolution(
                Succeeded: true,
                Engine: sharedEngine,
                EffectiveEngine: sharedEngineType,
                EffectiveEngineId: sharedEngine.EngineId,
                RequestedEngineId: record.RequestedEngineId,
                FallbackNote: fallbackNote ?? MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(
                    sharedEngineType,
                    targetEngine,
                    dedicated.ModelMissing),
                DisposeEngineAfterPass: false,
                EffectiveLanguageCode: sharedRecognitionLanguage);
        }

        foreach (var fallbackEngine in MeetingTranscriptEngineCatalog.FallbackEngines(targetEngine, dictationEngine))
        {
            var fallbackRecognitionLanguage = LanguageCatalog.EffectiveRecognitionCode(fallbackEngine, dictationLanguage);
            var fallbackDedicated = await TryCreateDedicatedMeetingEngineAsync(
                fallbackEngine,
                fallbackRecognitionLanguage,
                cancellationToken).ConfigureAwait(false);
            if (fallbackDedicated.Succeeded && fallbackDedicated.Engine is not null)
            {
                return new MeetingEnginePassResolution(
                    Succeeded: true,
                    Engine: fallbackDedicated.Engine,
                    EffectiveEngine: fallbackEngine,
                    EffectiveEngineId: fallbackDedicated.Engine.EngineId,
                    RequestedEngineId: record.RequestedEngineId,
                    FallbackNote: fallbackNote ?? MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(
                        fallbackEngine,
                        targetEngine,
                        dedicated.ModelMissing),
                    DisposeEngineAfterPass: true,
                    EffectiveLanguageCode: fallbackRecognitionLanguage);
            }
        }

        var noModelInstalled = true;
        foreach (var engine in Enum.GetValues<FinalAsrEngine>())
        {
            noModelInstalled &= await ResolveModelDirectoryAsync(SpeechModels.For(engine).ModelId).ConfigureAwait(false) is null;
        }

        return new MeetingEnginePassResolution(
            Succeeded: false,
            Engine: null,
            EffectiveEngine: targetEngine,
            EffectiveEngineId: FinalAsrEngineChoices.ToPersistedValue(targetEngine),
            RequestedEngineId: record.RequestedEngineId,
            FallbackNote: fallbackNote,
            DisposeEngineAfterPass: false,
            EffectiveLanguageCode: targetRecognitionLanguage,
            NoModelInstalled: noModelInstalled);
    }

    private async Task<bool> SetTranscriptEnginePreferencesFromAppAsync(
        string? transcriptEngineId,
        string? transcriptLanguageCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedEngineId = MeetingTranscriptEngineCatalog.NormalizePreferenceEngineId(transcriptEngineId);
        if (!MeetingTranscriptEngineCatalog.IsValidPreferenceEngineId(normalizedEngineId))
        {
            return false;
        }

        var effectiveEngine = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(
            normalizedEngineId,
            _settings.Preferences.Dictation.FinalEngine);
        var normalizedLanguage = MeetingTranscriptEngineCatalog.NormalizePreferenceLanguageCode(transcriptLanguageCode);
        if (!MeetingTranscriptEngineCatalog.IsValidPreferenceLanguageCode(normalizedLanguage))
        {
            normalizedLanguage = null;
        }
        else if (normalizedLanguage is not null &&
            !string.Equals(normalizedLanguage, LanguageCatalog.AutomaticCode, StringComparison.OrdinalIgnoreCase) &&
            !LanguageCatalog.IsSupported(effectiveEngine, normalizedLanguage))
        {
            normalizedLanguage = null;
        }

        await SaveMeetingPreferencesFromAppAsync(
            p => p with
            {
                TranscriptEngineId = normalizedEngineId,
                TranscriptLanguageCode = normalizedLanguage,
            },
            cancellationToken).ConfigureAwait(false);
        _meetingUiHost?.NotifyStateChanged();
        return true;
    }

    /// <summary>The meeting settings once every change made before this call is saved: an unchanged record is never
    /// written, it only waits its turn behind them.</summary>
    private async Task<MeetingPreferences> GetSavedMeetingPreferencesAsync()
    {
        if (_presentation is not { Closing: false } presentation)
        {
            return _settings.Preferences.EffectiveMeetings;
        }

        _ = await presentation.Settings.SaveAsync(current => current).ConfigureAwait(false);
        return presentation.Settings.Current.Preferences.EffectiveMeetings;
    }

    private async Task SaveMeetingPreferencesFromAppAsync(
        Func<MeetingPreferences, MeetingPreferences> update,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Leaving || _presentation is not { } presentation || !presentation.TryEnter(out var lease))
        {
            return;
        }

        using (lease)
        {
            var wroteByItself = _settings.Preferences.EffectiveMeetings.WriteSummaryWhenMeetingEnds;
            var result = await presentation.Settings.SaveAsync(
                current => current with
                {
                    Preferences = current.Preferences with
                    {
                        Meetings = update(current.Preferences.EffectiveMeetings),
                    },
                }).ConfigureAwait(false);
            if (result.Saved)
            {
                _settings = presentation.Settings.Current;
                _meetingLiveWordsController?.NotifyPreferencesChanged();
                RefreshMeetingOverlay();
                if (wroteByItself && !_settings.Preferences.EffectiveMeetings.WriteSummaryWhenMeetingEnds &&
                    _autoSummaries is { } queue)
                {
                    _ = Task.Run(queue.SwitchedOffAsync, CancellationToken.None);
                }
            }
            else if (result.Refusal is { } refusal)
            {
                PostToLiveWindow(window => window.ShowSettingsRefusal(refusal));
            }
        }
    }

    private sealed class WindowsMeetingUiHost : IMeetingUiHost
    {
        private readonly App _app;

        public NoteSendService? NoteSend => _app._noteSendService;
        public ObsidianDestination? Obsidian => _app._obsidian;
        public NoteSendService? NotionSend => _app._notionSendService;
        public NotionDestination? Notion => _app._notion;
        public NoteSendService? OneNoteSend => _app._oneNoteSendService;
        public OneNoteDestination? OneNote => _app._oneNote;
        public NoteClientStore? NoteClients => _app._noteClients;
        public NoteAutoSender? NoteAuto => _app._noteAuto;

        public WindowsMeetingUiHost(App app)
        {
            _app = app;
            if (_app._meetingCoordinator is { } coordinator)
            {
                coordinator.StateChanged += () => StateChanged?.Invoke();
                coordinator.MeetingUpdated += id => MeetingUpdated?.Invoke(id);
            }

            if (_app._meetingLiveWordsController is { } liveWords)
            {
                liveWords.LiveWordsUpdated += () => LiveWordsUpdated?.Invoke();
            }
        }

        public event Action? StateChanged;

        public string? TranscriptionCountFor(Guid meetingId) => _app._meetingCoordinator?.TranscriptionCountFor(meetingId);

        public event Action<Guid>? MeetingUpdated;

        public event Action? LiveWordsUpdated;

        public string GetLiveWordsText() =>
            _app._meetingLiveWordsController?.CurrentTranscript ?? string.Empty;

        public Guid? LiveWordsMeetingId => _app._meetingLiveWordsController?.TranscriptMeetingId;

        public MeetingRuntimeSnapshot GetRuntimeSnapshot()
        {
            var coordinator = _app._meetingCoordinator;
            return new MeetingRuntimeSnapshot(
                coordinator?.IsRecording ?? false,
                coordinator?.ActiveMeetingId,
                coordinator?.ActiveElapsed ?? TimeSpan.Zero,
                coordinator?.ActiveUsedMicOnlyFallback ?? false,
                _app._settings.Preferences.EffectiveMeetings,
                _app._meetingLiveWordsController?.CurrentTranscript ?? string.Empty,
                IsLiveWordsAvailable: _app.ResolveMeetingLiveWordsOptions() is not null || _app._hasUatLiveWordsSeed,
                HasPendingTranscriptWork: coordinator?.HasPendingWork ?? false,
                DictationEngine: _app._settings.Preferences.Dictation.FinalEngine,
                DictationLanguageCode: _app.CurrentWhisperLanguage(),
                InstalledEngines: _app._installedFinalEngines,
                CaptureHealth: coordinator?.ActiveCaptureHealth,
                CallSoundWanted: coordinator?.ActiveCallSoundWanted ?? false,
                NextPress: coordinator?.NextPress ?? MeetingPress.Nothing,
                DictationLivePreviewEngine: _app._settings.Preferences.LivePreviewEngine,
                HasSpeakerLabels: HasSpeakerModel);
        }

        internal void NotifyStateChanged() => StateChanged?.Invoke();

        public Task<MeetingStartResult> StartMeetingAsync(CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.StartMeetingAsync(cancellationToken: cancellationToken)
                : Task.FromResult(new MeetingStartResult(false, ErrorMessage: Loc.T("EnviousMeet is unavailable.")));

        public Task<MeetingStopResult> StopMeetingAsync(CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.StopMeetingAsync(cancellationToken)
                : Task.FromResult(new MeetingStopResult(false, ErrorMessage: Loc.T("EnviousMeet is unavailable.")));

        public async Task<MeetingDetailSnapshot?> LoadDetailAsync(
            Guid meetingId,
            CancellationToken cancellationToken = default)
        {
            if (_app._meetingStore is not { } store)
            {
                return null;
            }

            var record = await store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return null;
            }

            var notes = await LoadNotesAsync(meetingId, cancellationToken).ConfigureAwait(false);
            var summary = await store.LoadSummaryAsync(meetingId, cancellationToken).ConfigureAwait(false);
            var candidate = await store.LoadSummaryCandidateAsync(meetingId, cancellationToken).ConfigureAwait(false);
            var callLog = await store.LoadCallSpeakersAsync(meetingId, cancellationToken).ConfigureAwait(false);
            var summaryLine = await store.LoadSummaryLineAsync(meetingId, cancellationToken).ConfigureAwait(false);
            return new MeetingDetailSnapshot(record, notes, summary, candidate, callLog?.Names, summaryLine);
        }

        public Task<string?> LoadSummaryLineAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            _app._meetingStore is { } store
                ? store.LoadSummaryLineAsync(meetingId, cancellationToken)
                : Task.FromResult<string?>(null);

        public async Task<string?> LoadNotesAsync(Guid meetingId, CancellationToken cancellationToken = default)
        {
            try
            {
                return _app._meetingStore is { } store
                    ? await store.LoadNotesAsync(meetingId, cancellationToken).ConfigureAwait(false)
                    : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        public Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default) =>
            _app._meetingStore is { } store
                ? store.SaveNotesAsync(meetingId, notes, cancellationToken)
                : Task.FromResult(0);

        public Task<bool> NameSpeakerAsync(
            Guid meetingId,
            int voice,
            string? typed,
            Guid assignment,
            CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.NameSpeakerAsync(meetingId, voice, typed, assignment, cancellationToken)
                : Task.FromResult(false);

        public Task<bool> RenameMeetingAsync(
            Guid meetingId,
            string? newTitle,
            CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.RenameMeetingAsync(meetingId, newTitle, cancellationToken)
                : Task.FromResult(false);

        public Task<bool> TranscribeAgainAsync(
            Guid meetingId,
            string? engineIdOverride = null,
            CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.TranscribeAgainAsync(meetingId, engineIdOverride, cancellationToken)
                : Task.FromResult(false);

        public Task<bool> DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.DeleteAudioAsync(meetingId, cancellationToken)
                : Task.FromResult(false);

        public Task<bool> DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            _app._meetingCoordinator is { } c
                ? c.DeleteMeetingAsync(meetingId, cancellationToken)
                : Task.FromResult(false);

        public Task<MeetingSummaryOutcome> GenerateSummaryAsync(
            Guid meetingId,
            IProgress<bool>? waitsForTurn = null,
            MeetingAutoSummaryRun? automatic = null,
            CancellationToken cancellationToken = default) =>
            _app._meetingSummaryService is { } svc
                ? ThenWakeNoteSendsAsync(
                    meetingId, svc.GenerateSummaryAsync(meetingId, waitsForTurn, automatic, cancellationToken))
                : Task.FromResult(MeetingSummaryOutcome.Failed(MeetingSummaryFailureReason.Failed));

        public Task<string?> SetActionItemAsync(
            Guid meetingId, string shownSummary, int line, bool done, CancellationToken cancellationToken = default) =>
            _app._meetingStore is { } store
                ? ThenWakeNoteSendsAsync(
                    meetingId, store.SetActionItemAsync(meetingId, shownSummary, line, done, cancellationToken))
                : Task.FromResult<string?>(null);

        public void WakeAutoSummaries() => _ = _app._autoSummaries?.WakeAsync();

        public Task<bool> AcceptSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            _app._meetingSummaryService is { } svc
                ? ThenWakeNoteSendsAsync(meetingId, svc.AcceptCandidateAsync(meetingId, cancellationToken))
                : Task.FromResult(false);

        public Task KeepCurrentSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            _app._meetingSummaryService is { } svc
                ? ThenWakeNoteSendsAsync(meetingId, svc.KeepCurrentAsync(meetingId, cancellationToken))
                : Task.CompletedTask;

        // A changed summary raises no meeting update unless it changed the title too.
        private async Task<T> ThenWakeNoteSendsAsync<T>(Guid meetingId, Task<T> change)
        {
            await ThenWakeNoteSendsAsync(meetingId, (Task)change).ConfigureAwait(false);
            return await change.ConfigureAwait(false);
        }

        private async Task ThenWakeNoteSendsAsync(Guid meetingId, Task change)
        {
            try
            {
                await change.ConfigureAwait(false);
            }
            finally
            {
                _app.WakeNoteSends(meetingId);
            }
        }

        public Task<MeetingExportResult> ExportAsync(
            Guid meetingId,
            MeetingExportFormat format,
            string destinationPath,
            CancellationToken cancellationToken = default) =>
            _app._meetingExportService is { } svc
                ? svc.ExportAsync(meetingId, format, destinationPath, cancellationToken)
                : Task.FromResult(new MeetingExportResult(false, ErrorMessage: Loc.T("Export unavailable.")));

        public async Task<string?> EnsureMixedPlaybackWavAsync(
            Guid meetingId,
            CancellationToken cancellationToken = default)
        {
            if (_app._meetingStore is not { } store || _app._meetingRecorder is not { } recorder)
            {
                return null;
            }

            var record = await store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false);
            if (record is null || !record.HasAudioSegments)
            {
                return null;
            }

            var dir = store.GetMeetingDirectory(meetingId);
            var mixPath = Path.Combine(dir, MeetingAudioFormat.PlaybackMixFileName);
            if (File.Exists(mixPath))
            {
                return mixPath;
            }

            var mixed = await recorder.TryMixAudioToWavAsync(
                dir,
                record.MicSegments,
                record.SystemSegments,
                mixPath,
                cancellationToken).ConfigureAwait(false);
            return mixed ? mixPath : null;
        }

        public Task SaveMeetingPreferencesAsync(
            Func<MeetingPreferences, MeetingPreferences> update,
            CancellationToken cancellationToken = default) =>
            _app.SaveMeetingPreferencesFromAppAsync(update, cancellationToken);

        public Task<bool> SetTranscriptEnginePreferencesAsync(
            string? transcriptEngineId,
            string? transcriptLanguageCode,
            CancellationToken cancellationToken = default) =>
            _app.SetTranscriptEnginePreferencesFromAppAsync(transcriptEngineId, transcriptLanguageCode, cancellationToken);

        public Task StartDetectedMeetingFromPromptAsync(CancellationToken cancellationToken = default) =>
            _app.StartMeetingFromCallAskAsync(cancellationToken);

        public void DismissDetectedCallPrompt() =>
            _app.DismissCallAskFromUi();

        public Task StopDetectedMeetingFromCountdownAsync(CancellationToken cancellationToken = default) =>
            _app.StopMeetingFromCallEndAsync(cancellationToken);

        public void KeepDetectedMeetingRecording() =>
            _app.KeepRecordingFromCallEndUi();
    }

    private static void WriteUatSampleToneWav(string path, int durationSeconds)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var sampleCount = MeetingAudioFormat.SampleRate * durationSeconds;
        var dataBytes = sampleCount * MeetingAudioFormat.BytesPerSample;
        var bytes = new byte[MeetingAudioFormat.WavHeaderBytes + dataBytes];
        bytes[0] = (byte)'R';
        bytes[1] = (byte)'I';
        bytes[2] = (byte)'F';
        bytes[3] = (byte)'F';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), 36 + dataBytes);
        bytes[8] = (byte)'W';
        bytes[9] = (byte)'A';
        bytes[10] = (byte)'V';
        bytes[11] = (byte)'E';
        bytes[12] = (byte)'f';
        bytes[13] = (byte)'m';
        bytes[14] = (byte)'t';
        bytes[15] = (byte)' ';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16, 4), 16);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22, 2), MeetingAudioFormat.Channels);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24, 4), MeetingAudioFormat.SampleRate);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
            bytes.AsSpan(28, 4),
            MeetingAudioFormat.SampleRate * MeetingAudioFormat.Channels * MeetingAudioFormat.BytesPerSample);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(
            bytes.AsSpan(32, 2),
            MeetingAudioFormat.Channels * MeetingAudioFormat.BytesPerSample);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34, 2), MeetingAudioFormat.BitsPerSample);
        bytes[36] = (byte)'d';
        bytes[37] = (byte)'a';
        bytes[38] = (byte)'t';
        bytes[39] = (byte)'a';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40, 4), dataBytes);

        for (var i = 0; i < sampleCount; i++)
        {
            var pcm = (short)(Math.Sin(2 * Math.PI * 440.0 * i / MeetingAudioFormat.SampleRate) * 6_000);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(
                bytes.AsSpan(MeetingAudioFormat.WavHeaderBytes + (i * 2), 2),
                pcm);
        }

        File.WriteAllBytes(path, bytes);
    }

    private sealed class UatSyntheticMeetingRecordingSession(Guid meetingId, DateTimeOffset startedAtUtc)
        : IMeetingRecordingSession
    {
        public Guid MeetingId { get; } = meetingId;

        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;

        public MeetingTrackStatus MicStatus => MeetingTrackStatus.Captured;

        public MeetingTrackStatus SystemStatus => MeetingTrackStatus.Captured;

        public bool UsedMicOnlyFallback => false;

        public Task<MeetingRecordingStopResult> StopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MeetingRecordingStopResult(
                MeetingTrackStatus.Captured,
                MeetingTrackStatus.Captured,
                [],
                [],
                120_000,
                UsedMicOnlyFallback: false));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
