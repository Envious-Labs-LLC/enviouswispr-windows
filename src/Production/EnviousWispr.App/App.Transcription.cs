using EnviousWispr.App.Composition;
using EnviousWispr.ASR;
using EnviousWispr.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

/// <summary>Final speech-recognition engines, Live Preview configuration, and file transcription.</summary>
public partial class App
{
    private RuntimeWorkerTranscriptionEngine? _transcriptionEngine;
    private RuntimeWorkerLivePreviewEngine? _previewEngine;
    private RuntimeWorkerTranscriptionOptions? _livePreviewOptions;
    // A preview on the card failed to start: the processor until the app restarts. Ref: #557.
    private bool _previewCardSetAside;
    // Replaced, never changed in place, so a reader on another thread sees one whole set.
    private volatile HashSet<FinalAsrEngine> _installedFinalEngines = new HashSet<FinalAsrEngine>();

    // An empty set before the models were looked for says nothing about what is installed.
    private volatile bool _speechModelsLooked;
    private readonly Lock _installedFinalEnginesGate = new();
    /// <summary>Why <see cref="_previewEngine"/> could not be built, or null when it was.</summary>
    /// <remarks>
    /// HELD RATHER THAN LOGGED WHERE IT IS DISCOVERED. Configuration runs on every launch,
    /// including the overwhelming majority where Live Preview is switched off, so writing the
    /// failure there would file a complaint on behalf of a user who never asked for the
    /// feature - once per launch, on every machine without the optional pack. The reason is
    /// kept here and reported at the moment somebody actually turns Live Preview on.
    /// </remarks>
    private AppErrorCode? _previewUnavailableReason;
    private readonly Lock _coldStartTranscriptionGate = new();
    private TaskCompletionSource? _coldStartTranscriptionReady;

    private TaskCompletionSource BeginColdStartTranscriptionTracking()
    {
        lock (_coldStartTranscriptionGate)
        {
            if (_coldStartTranscriptionReady is { Task.IsCompleted: false } pending)
            {
                return pending;
            }

            return _coldStartTranscriptionReady = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void CompleteColdStartTranscriptionTracking(TaskCompletionSource ready)
    {
        lock (_coldStartTranscriptionGate)
        {
            ready.TrySetResult();
            // Only its own: a configuration may end its wait early, and a newer one may be waiting by now.
            if (ReferenceEquals(_coldStartTranscriptionReady, ready))
            {
                _coldStartTranscriptionReady = null;
            }
        }
    }

    internal bool IsColdStartTranscriptionPending
    {
        get
        {
            lock (_coldStartTranscriptionGate)
            {
                return _coldStartTranscriptionReady is { Task.IsCompleted: false };
            }
        }
    }

    private static DictationStatus StandInStatus(FinalAsrEngine chosen, FinalAsrEngine running) =>
        DictationStatus.Advisory(
            Loc.Format("{0} is not downloaded, so {1} is taking dictation", SpeechModels.For(chosen).Name, SpeechModels.For(running).Name),
            StatusActions.OpenTranscription);

    private bool HasActiveOrStartingDictation() =>
        _sessionCoordinator?.IsStartingOrRecording == true ||
        _sessionController?.CurrentSession is not null;

    private void SetStartupTranscriptionStatus(DictationStatus engineStatus)
    {
        if (Leaving || HasActiveOrStartingDictation())
        {
            return;
        }

        _window?.SetSessionStatus(engineStatus.AboutTheTranscriptionEngine());
    }

    internal Task WaitForColdStartTranscriptionAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? current;
        lock (_coldStartTranscriptionGate)
        {
            current = _coldStartTranscriptionReady;
        }

        return current is null || current.Task.IsCompleted
            ? Task.CompletedTask
            : current.Task.WaitAsync(cancellationToken);
    }

    private async Task ConfigureTranscriptionAsync(FinalAsrEngine configuredEngine)
    {
        var speechReady = BeginColdStartTranscriptionTracking();
        try
        {
            await ConfigureTranscriptionCoreAsync(configuredEngine, speechReady).ConfigureAwait(true);
        }
        finally
        {
            CompleteColdStartTranscriptionTracking(speechReady);
        }
    }

    private async Task ConfigureTranscriptionCoreAsync(FinalAsrEngine configuredEngine, TaskCompletionSource speechReady)
    {
        EnviousWispr.Audio.AudioInputChannelRegistry.Configure(_settings.Preferences.InputChannelByDeviceId);
        // WHAT THE GRAPHICS RUNTIME OFFER READS, reset first so a configuration that stops early offers nothing.
        _configuredTranscription = null;
        _livePreviewOptions = null;
        // THE FIRST-RUN GATE READS THIS, NOT THE SENTENCES BELOW: every return from here says which it was.
        _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Preparing, configuredEngine);
        if (string.Equals(
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_DISABLE_LOCAL_RUNTIME"),
                "1",
                StringComparison.Ordinal))
        {
            SetStartupTranscriptionStatus(DictationStatus
                .Quiet("Local transcription disabled for performance UAT")
                .AboutTheTranscriptionEngine());
            _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Unavailable, configuredEngine);
            return;
        }

        var environmentEngine = Environment.GetEnvironmentVariable("ENVIOUSWISPR_ASR_ENGINE");
        if (FinalAsrEngineChoices.TryParse(environmentEngine, out var parsedEngine))
        {
            configuredEngine = parsedEngine;
        }

        var engine = configuredEngine;
        // THE LANGUAGE TO LOAD WITH ONLY: every take reads it again (CurrentWhisperLanguage), #241.
        var whisperLanguage = CurrentWhisperLanguage();

        var targetModelId = SpeechModels.For(engine).ModelId;
        var modelDirectoryTask = ResolveModelDirectoryAsync(targetModelId);
        var parakeetDirectoryTask = engine == FinalAsrEngine.Parakeet
            ? modelDirectoryTask
            : ResolveModelDirectoryAsync(ParakeetTranscriptionEngine.ModelId);
        var whisperDirectoryTask = engine == FinalAsrEngine.Whisper
            ? modelDirectoryTask
            : ResolveModelDirectoryAsync(WhisperModelIds.Final);
        var previewDirectoryTask = ResolveModelDirectoryAsync(
            WhisperModelIds.Preview,
            "ENVIOUSWISPR_PREVIEW_MODEL_DIRECTORY");

        await Task.WhenAll(
                modelDirectoryTask,
                parakeetDirectoryTask,
                whisperDirectoryTask,
                previewDirectoryTask)
            .ConfigureAwait(true);

        var modelDirectory = modelDirectoryTask.Result;
        var parakeetPreviewDirectory = parakeetDirectoryTask.Result;
        var whisperFinalDirectory = whisperDirectoryTask.Result;
        var previewModelDirectory = previewDirectoryTask.Result;
        var hasParakeet = parakeetPreviewDirectory is not null;
        var hasWhisper = whisperFinalDirectory is not null || previewModelDirectory is not null;
        RecordInstalled(FinalAsrEngine.Parakeet, parakeetPreviewDirectory is not null);
        RecordInstalled(FinalAsrEngine.Whisper, whisperFinalDirectory is not null);
        if (whisperFinalDirectory is not null)
        {
            _whisperPackOnDisk = new LocalWhisperModelProbe().Probe(whisperFinalDirectory).QuantizedComplete
                ? WhisperModelPack.Quantized
                : WhisperModelPack.FullPrecision;
        }

        var cohereLargeDirectory = await ResolveModelDirectoryAsync(CohereModelIds.Large).ConfigureAwait(true);
        var cohereSmallDirectory = await ResolveModelDirectoryAsync(CohereModelIds.Small).ConfigureAwait(true);
        RecordInstalled(FinalAsrEngine.CohereLarge, cohereLargeDirectory is not null);
        RecordInstalled(FinalAsrEngine.CohereSmall, cohereSmallDirectory is not null);
        await RememberMeetingLiveWordsModelsAsync(parakeetPreviewDirectory, previewModelDirectory).ConfigureAwait(true);
        _speechModelsLooked = true;
        AnnounceMeetingCaptureHealth(); // A recording that started during the look hears it now.
        _meetingUiHost?.NotifyStateChanged();
        // A model picked and never downloaded (cancelled, no network, app closed) must not leave
        // dictation off: another one runs, and the choice stays so the chooser still offers it.
        FinalAsrEngine? missingChoice = null;
        if (modelDirectory is null &&
            _settings.HasCompletedOnboarding &&
            string.IsNullOrWhiteSpace(environmentEngine) &&
            _removedSpeechChoice != engine)
        {
            var installed = new Dictionary<FinalAsrEngine, string?>
            {
                [FinalAsrEngine.Parakeet] = parakeetPreviewDirectory,
                [FinalAsrEngine.Whisper] = whisperFinalDirectory,
                [FinalAsrEngine.CohereLarge] = cohereLargeDirectory,
                [FinalAsrEngine.CohereSmall] = cohereSmallDirectory,
            };
            if (StartupSpeechModel.Choose(
                    engine,
                    candidate => installed[candidate] is not null,
                    candidate => LanguageCatalog.IsSupported(candidate, whisperLanguage)) is { } standIn)
            {
                missingChoice = engine;
                engine = standIn;
                modelDirectory = installed[standIn];
            }
        }

        if (modelDirectory is null)
        {
            // Before setup is finished the model is not missing: setup is about to fetch it.
            if (_settings.HasCompletedOnboarding)
            {
                SetStartupTranscriptionStatus(
                    DictationStatus.Advisory(
                            Loc.T("Local transcription model is not installed"), StatusActions.OpenTranscription)
                        .AboutTheTranscriptionEngine());
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.DictationTranscriptionFailed,
                    AppFailureCategory.AsrUnavailable,
                    ErrorCode: AppErrorCode.ModelPackUnavailable));
            }

            _window?.SetTranscriptionReadiness(SpeechEngineReadiness.NotInstalled, engine);
            _ = RecordAppLaunchedWithHardwareAsync(hasParakeet, hasWhisper);
            return;
        }

        var hardware = await new WindowsHardwareDiscovery()
            .ProbeAsync()
            .ConfigureAwait(true);
        _lastHardwareSnapshot = hardware;
        _configuredTranscription = new ConfiguredTranscription(engine, modelDirectory, hardware);
        var workerExecutable = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        RecordAppLaunchedOnce(
            hardware,
            hasParakeet: hasParakeet,
            hasWhisper: hasWhisper);
        // THE SELECTION IS MADE BEFORE IT IS OBSERVED. This line used to be written above the two
        // Create calls, so it could only ever report the hardware and never what the hardware was
        // used FOR - which is why a machine transcribing on the processor beside an idle graphics
        // card had nothing anywhere saying whether the card was absent, refused, or chosen and
        // broken. Ref: #102.
        DiagnosticRuntimeSelectionReason selectionReason;
        FollowGraphicsMemoryModel(engine);
        if (IsMovedForMemory(engine))
        {
            selectionReason = DiagnosticRuntimeSelectionReason.ProcessorSelectedCardShortOfMemory;
            _transcriptionEngine = CreateCpuEngine(engine, workerExecutable, modelDirectory, hardware, whisperLanguage);
        }
        else
        {
            _transcriptionEngine = engine switch
            {
                FinalAsrEngine.Whisper => CreateWhisperEngine(
                    workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
                FinalAsrEngine.Parakeet => CreateParakeetEngine(
                    workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
                FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => CreateCohereEngine(
                    engine, workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
            };
        }

        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.RuntimeSelectionObserved,
            Engine: engine switch
            {
                FinalAsrEngine.Whisper => DiagnosticEngineChoice.Whisper,
                FinalAsrEngine.Parakeet => DiagnosticEngineChoice.Parakeet,
                FinalAsrEngine.CohereLarge => DiagnosticEngineChoice.CohereLarge,
                FinalAsrEngine.CohereSmall => DiagnosticEngineChoice.CohereSmall,
            },
            HardwareClass: DiagnosticHardwareClassFor(hardware),
            RuntimeSelection: selectionReason));
        if (_transcriptionEngine is null)
        {
            SetStartupTranscriptionStatus(
                DictationStatus.Advisory(
                        Loc.T("Local transcription is unavailable on this machine"), StatusActions.OpenTranscription)
                    .AboutTheTranscriptionEngine());
            _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Unavailable, engine);
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.DictationTranscriptionFailed,
                AppFailureCategory.AsrUnavailable,
                ErrorCode: selectionReason switch
                {
                    DiagnosticRuntimeSelectionReason.SelectionFailedModelPackMissing => AppErrorCode.ModelPackUnavailable,
                    DiagnosticRuntimeSelectionReason.SelectionFailedProviderUnavailable => AppErrorCode.RuntimeProviderUnavailable,
                    DiagnosticRuntimeSelectionReason.SelectionFailedUnsupportedProcessorArchitecture => AppErrorCode.RuntimeProviderIncompatible,
                    _ => AppErrorCode.TranscriptionFailed,
                }));
            return;
        }

        var announceReadiness = !HasActiveOrStartingDictation() &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_OVERLAY_STATE"));
        if (announceReadiness && !Leaving)
        {
            var engineName = SpeechModels.For(engine).Name;
            SetStartupTranscriptionStatus(
                DictationStatus.ColdStart(Loc.T("Getting dictation ready..."), Loc.Format("{0} is warming up", engineName))
                    .AboutTheTranscriptionEngine());
        }

        var started = await _transcriptionEngine.StartAsync().ConfigureAwait(true);
        if (!started.Succeeded)
        {
            // A CHECKED CARD THAT WILL NOT START IS NOT AN ERROR TO SHOW: the processor serves. Ref: #521.
            var checkedCardFailed = _transcriptionEngine.Provider == RuntimeProviderKind.Vulkan;

            // Rechecked after the processor has had its turn, so the hash never delays the fallback.
            var startedOnGraphics = !checkedCardFailed && _transcriptionEngine.Provider != RuntimeProviderKind.Cpu;
            await _transcriptionEngine.DisposeAsync().ConfigureAwait(true);
            _transcriptionEngine = CreateCpuEngine(engine, workerExecutable, modelDirectory, hardware, whisperLanguage);
            started = _transcriptionEngine is null
                ? new RuntimeWorkerResult(false, RuntimeWorkerState.Faulted)
                : await _transcriptionEngine.StartAsync().ConfigureAwait(true);
            if (!started.Succeeded)
            {
                if (_transcriptionEngine is not null)
                {
                    await _transcriptionEngine.DisposeAsync().ConfigureAwait(true);
                }

                _transcriptionEngine = null;
                if (checkedCardFailed)
                {
                    await RecordCardFailureUnlessShortAsync(engine).ConfigureAwait(true);

                    // Neither device started, so nothing is left on the processor on memory's account.
                    _graphicsMemoryPolicy.Reset();
                    ShowGraphicsMemory(engine);
                }

                RecheckModelAfterLoadFailure(modelDirectory);
                SetStartupTranscriptionStatus(
                    DictationStatus.Advisory(
                            Loc.T("Local transcription could not start"), StatusActions.OpenTranscription)
                        .AboutTheTranscriptionEngine());
                _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Unavailable, engine);
                _logger.Write(new AppLogEntry(
                    DateTimeOffset.UtcNow,
                    AppEventCode.DictationTranscriptionFailed,
                    AppFailureCategory.RuntimeWorker,
                    ErrorCode: AppErrorCode.RuntimeWorkerFailed));
                return;
            }

            WatchForLoadFailure(_transcriptionEngine!, modelDirectory);
            // After the processor has started, so the reading never delays it.
            if (checkedCardFailed)
            {
                await RecordCardFailureUnlessShortAsync(engine).ConfigureAwait(true);
            }
            else if (startedOnGraphics)
            {
                // No check to count against, but a full card still says so and brings speech back later.
                await MoveOffShortCardAsync(engine).ConfigureAwait(true);
            }

            RecheckModelAfterLoadFailure(modelDirectory);
            await ConfigureLivePreviewAsync(engine, workerExecutable, hardware, whisperLanguage, parakeetPreviewDirectory, previewModelDirectory, speechReady).ConfigureAwait(true);
            // THE MEMBER NO SELECTOR CAN PRODUCE. Getting here means the selection SUCCEEDED and the
            // runtime then refused to start, which the selector cannot see and therefore cannot
            // report. Measured on the development machine: the graphics libraries were missing, the
            // card was chosen, the start failed, the processor took over, and dictation ran about a
            // hundred times slower for days with nothing saying so. Ref: #102.
            var degradedReason =
                selectionReason == DiagnosticRuntimeSelectionReason.GpuSelected
                    ? DiagnosticRuntimeSelectionReason.ProcessorSelectedAfterGpuFailedToStart
                    : selectionReason;
            // ADVISORY, NOT QUIET, AND ONLY WHERE THE CARD IS ACTUALLY THE STORY. This is the user's
            // setup needing attention rather than the app breaking, so it takes the advisory pill and
            // carries the consequence rather than the mechanism - a person who reads "ready on the
            // processor" has been told a fact about our plumbing and nothing they can act on. Where
            // the run was never going to be on a card, there is no consequence to report and the
            // quiet line stands.
            WatchGraphicsMemory(engine);
            SetStartupTranscriptionStatus(
                (missingChoice is { } unavailable
                    ? StandInStatus(unavailable, engine)
                    : IsMovedForMemory(engine) && GraphicsMemoryStatus(engine) is { } shortOfMemory
                    ? shortOfMemory
                    : degradedReason == DiagnosticRuntimeSelectionReason.ProcessorSelectedAfterGpuFailedToStart && !checkedCardFailed
                    ? DictationStatus.Advisory(
                        Loc.T("Your graphics card did not start, so dictation is slower"), StatusActions.OpenTranscription)
                    : DictationStatus.Quiet(Loc.T("Local transcription ready on the processor")))
                    .AboutTheTranscriptionEngine());
            _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Ready, engine);
            SignalPerformanceUatEvent("ENVIOUSWISPR_UAT_RUNTIME_READY_EVENT");
            _meetingUiHost?.NotifyStateChanged();
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.DictationTranscriptionDegraded,
                AppFailureCategory.RuntimeProvider,
                ErrorCode: AppErrorCode.RuntimeProviderUnavailable,
                RuntimeSelection: degradedReason));
            return;
        }

        WatchForLoadFailure(_transcriptionEngine, modelDirectory);
        if (_transcriptionEngine.Provider != RuntimeProviderKind.Cpu)
        {
            var onCheckedCard = _transcriptionEngine.Provider == RuntimeProviderKind.Vulkan;
            _transcriptionEngine.WithCpuFallbackFactory(() =>
            {
                if (onCheckedCard)
                {
                    ReportCardFailure(engine);
                }

                return engine switch
                {
                    FinalAsrEngine.Whisper => CreateCpuWhisperEngine(workerExecutable, modelDirectory, hardware, CurrentWhisperLanguage() ?? "auto"),
                    FinalAsrEngine.Parakeet => CreateCpuParakeetEngine(workerExecutable, modelDirectory, hardware, CurrentWhisperLanguage() ?? "auto"),
                    FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
                        CreateCpuCohereEngine(engine, workerExecutable, modelDirectory, hardware, CurrentWhisperLanguage() ?? "auto"),
                };
            });
        }

        await ConfigureLivePreviewAsync(engine, workerExecutable, hardware, whisperLanguage, parakeetPreviewDirectory, previewModelDirectory, speechReady).ConfigureAwait(true);
        SetStartupTranscriptionStatus(
            (missingChoice is { } absent
                ? StandInStatus(absent, engine)
                : IsMovedForMemory(engine) && GraphicsMemoryStatus(engine) is { } moved
                ? moved
                : announceReadiness && !Leaving
                    ? DictationStatus.EngineReady()
                    : DictationStatus.Quiet(Loc.T("Local transcription ready")))
            .AboutTheTranscriptionEngine());
        _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Ready, engine);
        SignalPerformanceUatEvent("ENVIOUSWISPR_UAT_RUNTIME_READY_EVENT");
        _meetingUiHost?.NotifyStateChanged();
        WatchGraphicsMemory(engine);

        // Serving from the processor until the card is ready: warm up, then start again on the faster.
        if (NeedsWarmUp(engine, hardware))
        {
            AskForGraphicsCheckWhenFree(afterInterruption: false);
        }
    }

    private async Task ConfigureLivePreviewAsync(
        FinalAsrEngine finalEngine,
        string workerExecutable,
        HardwareSnapshot hardware,
        string language,
        string? parakeetModelDirectory,
        string? modelDirectory,
        TaskCompletionSource? speechReady)
    {
        var parakeetInt8Complete = parakeetModelDirectory is not null &&
            new LocalParakeetModelProbe().Probe(parakeetModelDirectory).Int8Complete;
        var whisperPreviewComplete = modelDirectory is not null &&
            new LocalWhisperModelProbe().Probe(modelDirectory).PreviewSmallComplete;
        var plan = LivePreviewRuntimeResolver.Resolve(
            _settings.Preferences.LivePreviewEngine,
            workerExecutable,
            hardware,
            parakeetModelDirectory,
            parakeetInt8Complete,
            modelDirectory,
            whisperPreviewComplete,
            language,
            CurrentWhisperLanguage);
        if (!plan.Succeeded || plan.EffectiveEngine is null)
        {
            _previewUnavailableReason = plan.UnavailableReason ?? AppErrorCode.ModelPackUnavailable;
            return;
        }

        _previewUnavailableReason = null;
        var options = BuildLivePreviewOptions(
            plan.EffectiveEngine.Value,
            workerExecutable,
            parakeetModelDirectory,
            modelDirectory,
            hardware,
            language);
        var previewModel = options.ModelDirectory;
        var speech = _transcriptionEngine;
        var onCard = false;
        if (options.Engine == FinalAsrEngine.Whisper && speech?.Provider == RuntimeProviderKind.Vulkan)
        {
            // The speech engine is ready by now: reading the card must not hold a first dictation's final text.
            if (speechReady is not null)
            {
                CompleteColdStartTranscriptionTracking(speechReady);
            }

            onCard = await PreviewMayUseCardAsync(finalEngine).ConfigureAwait(true);
        }
        // Engines rebuilt while the card was being read: that rebuild makes its own preview.
        if (Leaving || _previewEngine is not null || !ReferenceEquals(speech, _transcriptionEngine))
        {
            return;
        }

        var dictationOptions = onCard ? options with { Provider = RuntimeProviderKind.Vulkan } : options;
        _previewEngine = new RuntimeWorkerLivePreviewEngine(dictationOptions, _resourceArbiter);
        _previewEngine.WorkerStartFailed += () =>
        {
            QueueModelRecheck(previewModel);
            if (onCard)
            {
                SetPreviewCardAside();
            }
        };
        // Which model the dictation's preview holds, for removing one. Meetings build their own options.
        _livePreviewOptions = options;
    }

    private RuntimeWorkerTranscriptionOptions BuildLivePreviewOptions(
        LivePreviewEngineChoice engine,
        string workerExecutable,
        string? parakeetModelDirectory,
        string? whisperModelDirectory,
        HardwareSnapshot hardware,
        string language)
    {
        var threads = LivePreviewRuntimeResolver.ChoosePreviewThreads(hardware);
        var options = engine == LivePreviewEngineChoice.Whisper
            ? new RuntimeWorkerTranscriptionOptions(
                workerExecutable,
                whisperModelDirectory!,
                // The processor, as LivePreviewRuntimeResolver says for the same engine. Only the dictation's
                // preview may move to the card, and its caller decides that.
                RuntimeProviderKind.Cpu,
                ParakeetModelPack.Quantized,
                threads,
                CpuFallbackThreads: threads,
                StartupTimeout: TimeSpan.FromSeconds(15),
                TranscriptionTimeout: TimeSpan.FromSeconds(15),
                Engine: FinalAsrEngine.Whisper,
                WhisperPack: WhisperModelPack.PreviewSmall,
                Language: language,
                CurrentLanguage: CurrentWhisperLanguage)
            : LivePreviewRuntimeResolver.CreateParakeetPreviewOptions(
                workerExecutable,
                parakeetModelDirectory!,
                hardware,
                language,
                CurrentWhisperLanguage);
        return options with
        {
            ResourceProbe = options.ResourceProbe ?? _resourceProbe,
            IsSessionActive = options.IsSessionActive ?? (() => _sessionController?.CurrentSession is not null),
        };
    }

    /// <summary>Asks the card what it has room for, then <see cref="LivePreviewRuntimeResolver.MayPreviewOnCard"/>.</summary>
    private async Task<bool> PreviewMayUseCardAsync(FinalAsrEngine finalEngine)
    {
        var provider = _transcriptionEngine?.Provider;
        GraphicsMemoryReading? reading = null;
        try
        {
            reading = await ReadGraphicsMemoryAsync(finalEngine, _startupCancellation.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A card that cannot be read has no known room: the processor.
            NoteGraphicsMemoryFailure(exception);
        }

        // Asked with the preview counted once: an older one that is still standing must not be added again.
        var need = GraphicsMemoryNeeds.Together(
            GraphicsMemoryNeeds.Speech(finalEngine, _whisperPackOnDisk), PolishShare(), previewOnCard: true);
        return LivePreviewRuntimeResolver.MayPreviewOnCard(
            provider,
            CheckedCardProvider(finalEngine) == RuntimeProviderKind.Vulkan,
            _previewCardSetAside,
            GraphicsMemoryNeeds.Fit(reading, need));
    }

    /// <summary>A card preview that will not start gives way to the processor; rebuilt when no take is running.</summary>
    private void SetPreviewCardAside() => PostToLiveWindow(_ =>
    {
        _previewCardSetAside = true;
        _livePreviewReconfigurePending = true;
        TrySchedulePendingModelRefresh();
    });

    /// <summary>The model on the processor: the fallback behind a card, and where a short card sends it.</summary>
    private RuntimeWorkerTranscriptionEngine? CreateCpuEngine(
        FinalAsrEngine engine,
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language) => engine switch
        {
            FinalAsrEngine.Whisper => CreateCpuWhisperEngine(workerExecutable, modelDirectory, hardware, language),
            FinalAsrEngine.Parakeet => CreateCpuParakeetEngine(workerExecutable, modelDirectory, hardware, language),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
                CreateCpuCohereEngine(engine, workerExecutable, modelDirectory, hardware, language),
        };

    private RuntimeWorkerTranscriptionEngine CreateCohereEngine(
        FinalAsrEngine engine,
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language,
        out DiagnosticRuntimeSelectionReason reason)
    {
        var selection = CohereRuntimeSelector.Select(hardware);
        // One read, so a check that ends meanwhile cannot name a reason this engine did not have.
        RuntimeProviderKind? checkedProvider =
            selection.Provider == RuntimeProviderKind.Cpu ? null : CardCheck(engine);
        var provider = checkedProvider ?? RuntimeProviderKind.Cpu;
        reason = provider != RuntimeProviderKind.Cpu
            ? DiagnosticRuntimeSelectionReason.GpuSelected
            : selection.Provider == RuntimeProviderKind.Cpu
                ? DiagnosticRuntimeSelectionReason.ProcessorSelectedNoGpuAvailable
                : DiagnosticRuntimeSelectionReasons.CardNotUsed(checkedProvider);
        return CohereWorker(engine, workerExecutable, modelDirectory, provider, selection, language);
    }

    private RuntimeWorkerTranscriptionEngine CreateCpuCohereEngine(
        FinalAsrEngine engine,
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language)
    {
        var selection = CohereRuntimeSelector.Select(hardware);
        return CohereWorker(engine, workerExecutable, modelDirectory, RuntimeProviderKind.Cpu, selection, language);
    }

    private RuntimeWorkerTranscriptionEngine CohereWorker(
        FinalAsrEngine engine,
        string workerExecutable,
        string modelDirectory,
        RuntimeProviderKind provider,
        CohereRuntimeSelection selection,
        string language) =>
        new(new RuntimeWorkerTranscriptionOptions(
            workerExecutable,
            modelDirectory,
            provider,
            // Parakeet's two settings; a Cohere worker reads neither.
            ParakeetModelPack.Quantized,
            provider == RuntimeProviderKind.Cpu ? selection.ProcessorFallbackThreads : selection.ThreadCount,
            CpuFallbackThreads: selection.ProcessorFallbackThreads,
            Engine: engine,
            Language: language,
            CurrentLanguage: CurrentWhisperLanguage,
            ResourceAdmission: _resourceArbiter,
            ResourceProbe: _resourceProbe,
            IsSessionActive: () => _sessionController?.CurrentSession is not null,
            Logger: _logger));

    private RuntimeWorkerTranscriptionEngine? CreateParakeetEngine(
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language,
        out DiagnosticRuntimeSelectionReason reason)
    {
        var models = new LocalParakeetModelProbe().Probe(modelDirectory);
        var selection = ParakeetRuntimeSelector.Select(hardware, models);
        var cpuSelection = ParakeetRuntimeSelector.Select(
            hardware,
            models,
            RuntimeProviderPreference.Cpu);
        // REPORTED ON BOTH EXITS, WHICH IS THE POINT OF THE OUT PARAMETER. The failing path is the
        // one nobody could read: returning null told the caller only that there was no engine.
        reason = DiagnosticRuntimeSelectionReasons.From(selection);
        if (!selection.Succeeded ||
            selection.Provider is null ||
            selection.ModelPack is null ||
            !cpuSelection.Succeeded)
        {
            return null;
        }

        return new RuntimeWorkerTranscriptionEngine(
            new RuntimeWorkerTranscriptionOptions(
                workerExecutable,
                modelDirectory,
                selection.Provider.Value,
                selection.ModelPack.Value,
                selection.IntraOpThreads,
                selection.InterOpThreads,
                CpuFallbackThreads: cpuSelection.IntraOpThreads,
                Language: language,
                CurrentLanguage: CurrentWhisperLanguage,
                ResourceAdmission: _resourceArbiter,
                ResourceProbe: _resourceProbe,
                IsSessionActive: () => _sessionController?.CurrentSession is not null,
                Logger: _logger));
    }

    private RuntimeWorkerTranscriptionEngine? CreateCpuParakeetEngine(
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language)
    {
        var models = new LocalParakeetModelProbe().Probe(modelDirectory);
        var selection = ParakeetRuntimeSelector.Select(
            hardware,
            models,
            RuntimeProviderPreference.Cpu);
        if (!selection.Succeeded ||
            selection.Provider is not RuntimeProviderKind.Cpu ||
            selection.ModelPack is null)
        {
            return null;
        }

        return new RuntimeWorkerTranscriptionEngine(
            new RuntimeWorkerTranscriptionOptions(
                workerExecutable,
                modelDirectory,
                RuntimeProviderKind.Cpu,
                selection.ModelPack.Value,
                selection.IntraOpThreads,
                selection.InterOpThreads,
                CpuFallbackThreads: selection.IntraOpThreads,
                Language: language,
                CurrentLanguage: CurrentWhisperLanguage,
                ResourceAdmission: _resourceArbiter,
                ResourceProbe: _resourceProbe,
                IsSessionActive: () => _sessionController?.CurrentSession is not null,
                Logger: _logger));
    }

    private RuntimeWorkerTranscriptionEngine? CreateWhisperEngine(
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language,
        out DiagnosticRuntimeSelectionReason reason)
    {
        var models = new LocalWhisperModelProbe().Probe(modelDirectory);
        var selection = WhisperRuntimeSelector.Select(hardware, models);
        var cpuSelection = WhisperRuntimeSelector.Select(
            hardware,
            models,
            RuntimeProviderPreference.Cpu);
        // A card that has not passed its check, or lost it, leaves the processor's selection standing.
        RuntimeProviderKind? checkedProvider =
            selection.Provider == RuntimeProviderKind.Vulkan ? CardCheck(FinalAsrEngine.Whisper) : null;
        var cardPassedOver = selection.Provider == RuntimeProviderKind.Vulkan &&
            checkedProvider != RuntimeProviderKind.Vulkan;
        if (cardPassedOver)
        {
            selection = cpuSelection;
        }

        // The processor's selection was made as if asked for; nobody asked, so the card's state is the reason.
        reason = cardPassedOver && selection.Succeeded
            ? DiagnosticRuntimeSelectionReasons.CardNotUsed(checkedProvider)
            : DiagnosticRuntimeSelectionReasons.From(selection);
        if (!selection.Succeeded ||
            selection.Provider is null ||
            selection.ModelPack is null ||
            !cpuSelection.Succeeded)
        {
            return null;
        }

        return new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
            workerExecutable,
            modelDirectory,
            selection.Provider.Value,
            ParakeetModelPack.Quantized,
            selection.ThreadCount,
            CpuFallbackThreads: cpuSelection.ThreadCount,
            Engine: FinalAsrEngine.Whisper,
            WhisperPack: selection.ModelPack.Value,
            Language: language,
            CurrentLanguage: CurrentWhisperLanguage,
            ResourceAdmission: _resourceArbiter,
            ResourceProbe: _resourceProbe,
            IsSessionActive: () => _sessionController?.CurrentSession is not null,
            Logger: _logger));
    }

    private RuntimeWorkerTranscriptionEngine? CreateCpuWhisperEngine(
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language)
    {
        var models = new LocalWhisperModelProbe().Probe(modelDirectory);
        var selection = WhisperRuntimeSelector.Select(
            hardware,
            models,
            RuntimeProviderPreference.Cpu);
        if (!selection.Succeeded ||
            selection.Provider is not RuntimeProviderKind.Cpu ||
            selection.ModelPack is null)
        {
            return null;
        }

        return new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
            workerExecutable,
            modelDirectory,
            RuntimeProviderKind.Cpu,
            ParakeetModelPack.Quantized,
            selection.ThreadCount,
            CpuFallbackThreads: selection.ThreadCount,
            Engine: FinalAsrEngine.Whisper,
            WhisperPack: selection.ModelPack.Value,
            Language: language,
            CurrentLanguage: CurrentWhisperLanguage,
            ResourceAdmission: _resourceArbiter,
            ResourceProbe: _resourceProbe,
            IsSessionActive: () => _sessionController?.CurrentSession is not null,
            Logger: _logger));
    }

    private void RecordInstalled(FinalAsrEngine engine, bool installed)
    {
        // Meetings and the window both report, so the copy and the swap are one step.
        lock (_installedFinalEnginesGate)
        {
            var next = new HashSet<FinalAsrEngine>(_installedFinalEngines);
            _ = installed ? next.Add(engine) : next.Remove(engine);
            _installedFinalEngines = next;
        }
    }

    /// <summary>A worker that cannot be started has its model hashed in full (#530).</summary>
    private void WatchForLoadFailure(RuntimeWorkerTranscriptionEngine engine, string modelDirectory) =>
        engine.WorkerStartFailed += () => QueueModelRecheck(modelDirectory);

    internal sealed record MeetingDedicatedEngineCreationResult(
        bool Succeeded,
        RuntimeWorkerTranscriptionEngine? Engine,
        bool ModelMissing,
        AppError? StartError = null);

    internal async Task<MeetingDedicatedEngineCreationResult> TryCreateDedicatedMeetingEngineAsync(
        FinalAsrEngine engine,
        string languageCode,
        CancellationToken cancellationToken)
    {
        var modelId = SpeechModels.For(engine).ModelId;
        var modelDirectory = await ResolveModelDirectoryAsync(modelId).ConfigureAwait(false);
        RecordInstalled(engine, modelDirectory is not null);

        if (modelDirectory is null)
        {
            return new MeetingDedicatedEngineCreationResult(false, null, ModelMissing: true);
        }

        var hardware = _lastHardwareSnapshot ?? await new WindowsHardwareDiscovery()
            .ProbeAsync(cancellationToken)
            .ConfigureAwait(false);
        var workerExecutable = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");

        var spec = engine switch
        {
            FinalAsrEngine.Whisper => WhisperSpec(),
            FinalAsrEngine.Parakeet => ParakeetSpec(),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => CohereSpec(),
        };

        MeetingDedicatedWorkerSpec? CohereSpec()
        {
            // The card's check holds for meetings too: a worker of their own runs where dictation would.
            var selection = CohereRuntimeSelector.Select(hardware);
            var provider = IsMovedForMemory(engine) ? RuntimeProviderKind.Cpu : CohereProvider(engine, selection);
            return new MeetingDedicatedWorkerSpec(
                workerExecutable,
                modelDirectory,
                engine,
                provider,
                ParakeetModelPack.Quantized,
                WhisperModelPack.Quantized,
                provider == RuntimeProviderKind.Cpu ? selection.ProcessorFallbackThreads : selection.ThreadCount,
                PrimaryInterOpThreads: 1,
                HasCpuFallback: true,
                CpuParakeetPack: ParakeetModelPack.Quantized,
                CpuWhisperPack: WhisperModelPack.Quantized,
                CpuIntraOpThreads: selection.ProcessorFallbackThreads,
                CpuInterOpThreads: 1,
                EffectiveLanguageCode: languageCode,
                ResourceAdmission: _resourceArbiter,
                ResourceProbe: _resourceProbe,
                IsSessionActive: () => _sessionController?.CurrentSession is not null,
                Logger: _logger,
                OnCardFailed: () => ReportCardFailure(engine));
        }

        MeetingDedicatedWorkerSpec? WhisperSpec()
        {
            var models = new LocalWhisperModelProbe().Probe(modelDirectory);
            var primary = WhisperRuntimeSelector.Select(hardware, models);
            var cpu = WhisperRuntimeSelector.Select(hardware, models, RuntimeProviderPreference.Cpu);
            if ((primary.Provider == RuntimeProviderKind.Vulkan &&
                    CheckedCardProvider(FinalAsrEngine.Whisper) != RuntimeProviderKind.Vulkan) ||
                IsMovedForMemory(FinalAsrEngine.Whisper))
            {
                primary = cpu;
            }

            if (primary.Succeeded && primary.Provider is not null && primary.ModelPack is not null)
            {
                return new MeetingDedicatedWorkerSpec(
                    workerExecutable,
                    modelDirectory,
                    FinalAsrEngine.Whisper,
                    primary.Provider.Value,
                    ParakeetModelPack.Quantized,
                    primary.ModelPack.Value,
                    primary.ThreadCount,
                    PrimaryInterOpThreads: 1,
                    HasCpuFallback: cpu.Succeeded && cpu.Provider is RuntimeProviderKind.Cpu && cpu.ModelPack is not null,
                    CpuParakeetPack: ParakeetModelPack.Quantized,
                    CpuWhisperPack: cpu.ModelPack ?? primary.ModelPack.Value,
                    CpuIntraOpThreads: cpu.ThreadCount,
                    CpuInterOpThreads: 1,
                    EffectiveLanguageCode: languageCode,
                    ResourceAdmission: _resourceArbiter,
                    ResourceProbe: _resourceProbe,
                    IsSessionActive: () => _sessionController?.CurrentSession is not null,
                    Logger: _logger,
                    OnCardFailed: () => ReportCardFailure(FinalAsrEngine.Whisper));
            }

            return null;
        }

        MeetingDedicatedWorkerSpec? ParakeetSpec()
        {
            var models = new LocalParakeetModelProbe().Probe(modelDirectory);
            var primary = ParakeetRuntimeSelector.Select(hardware, models);
            var cpu = ParakeetRuntimeSelector.Select(hardware, models, RuntimeProviderPreference.Cpu);
            if (primary.Succeeded && primary.Provider is not null && primary.ModelPack is not null)
            {
                return new MeetingDedicatedWorkerSpec(
                    workerExecutable,
                    modelDirectory,
                    FinalAsrEngine.Parakeet,
                    primary.Provider.Value,
                    primary.ModelPack.Value,
                    WhisperModelPack.Quantized,
                    primary.IntraOpThreads,
                    primary.InterOpThreads,
                    HasCpuFallback: cpu.Succeeded && cpu.Provider is RuntimeProviderKind.Cpu && cpu.ModelPack is not null,
                    CpuParakeetPack: cpu.ModelPack ?? primary.ModelPack.Value,
                    CpuWhisperPack: WhisperModelPack.Quantized,
                    CpuIntraOpThreads: cpu.IntraOpThreads,
                    CpuInterOpThreads: cpu.InterOpThreads,
                    EffectiveLanguageCode: languageCode,
                    ResourceAdmission: _resourceArbiter,
                    ResourceProbe: _resourceProbe,
                    IsSessionActive: () => _sessionController?.CurrentSession is not null,
                    Logger: _logger);
            }

            return null;
        }

        if (spec is null)
        {
            return new MeetingDedicatedEngineCreationResult(false, null, ModelMissing: false);
        }

        // Kept for the caller's log: the worker says why it could not start.
        AppError? startError = null;
        var started = await MeetingTranscriptionWorkerFactory
            .TryStartDedicatedAsync(spec with { StartFailed = error => startError = error }, cancellationToken)
            .ConfigureAwait(false);
        if (started is null)
        {
            QueueModelRecheck(modelDirectory);
        }
        else
        {
            WatchForLoadFailure(started, modelDirectory);
        }

        return started is not null
            ? new MeetingDedicatedEngineCreationResult(true, started, ModelMissing: false)
            : new MeetingDedicatedEngineCreationResult(false, null, ModelMissing: false, startError);
    }

    /// <summary>Transcribes a chosen audio file for the Transcribe a File page. Ref: #211, macOS #2648.</summary>
    /// <remarks>
    /// ADMITTED LIKE THE WINDOW'S OTHER OPERATIONS, because it borrows the final engine the exit disposes. THE SESSION
    /// IS HELD FOR THE WHOLE FILE, taken before the file is opened and given back after the job returns, inside the
    /// presentation lease so the exit cancels the job and then waits for the hold: a record press meanwhile is refused
    /// at once and the pill says why (macOS, founder decision 2026-09-04). A start refused because the session is in
    /// use says so; with no engine ready the job refuses at once rather than waiting for one that is not coming. A
    /// model other than dictation's runs in an engine of its own, gone when the run ends. Content-free log: the outcome and how long
    /// it took, never a path, a file name or a word.
    /// </remarks>
    private async Task<FileTranscriptionResult> TranscribeFileAsync(
        FileRunRequest request,
        IProgress<FileTranscriptionProgress> progress,
        CancellationToken cancellationToken)
    {
        static FileTranscriptionResult Refused() =>
            new(FileTranscriptionOutcome.Failed, string.Empty, Pieces: 0, TimeSpan.Zero);

        if (Leaving || (request is { Model: null, Language: null } && _transcriptionEngine is null) ||
            _presentation is not { } presentation ||
            !presentation.TryEnter(out var lease))
        {
            return Refused();
        }

        using (lease)
        {
            var attempt = _sessionCoordinator?.TryHold(SessionHolder.FileTranscription)
                ?? new SessionHoldAttempt(NoScope.Instance);
            if (attempt.Hold is null)
            {
                _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.FileTranscriptionRefused));
                return new FileTranscriptionResult(
                    FileTranscriptionOutcome.Refused, string.Empty, Pieces: 0, TimeSpan.Zero, Refusal: attempt);
            }

            try
            {
                try
                {
            // THE PAGE HEARS THE JOB HAS STARTED before the file is even opened, so it can clear the last result.
            progress.Report(new FileTranscriptionProgress(0, TimeSpan.Zero, null));
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.FileTranscriptionStarted));
            var result = await RunFileTranscriptionAsync(request, progress, run.Token)
                .ConfigureAwait(false);

            Guid? savedHistoryEntryId = null;
            var historySaveAttempted = false;
            if (result.Outcome == FileTranscriptionOutcome.Completed &&
                !string.IsNullOrWhiteSpace(result.Text) &&
                _settings.Preferences.History.IsEnabled)
            {
                historySaveAttempted = true;
                try
                {
                    var wasPolished = result.WasPolished;
                    var originalText = result.UnpolishedText ?? result.Text;
                    var fileTranscript = new Transcript(
                        DictationSessionId.Create(),
                        result.Text,
                        string.IsNullOrWhiteSpace(result.EngineId) ? "file-transcription" : result.EngineId,
                        [],
                        DetectedLanguage: result.DetectedLanguage);
                    savedHistoryEntryId = await _sessionPersistence.SaveHistoryAsync(
                        fileTranscript,
                        result.Text,
                        HistoryWriteIntent.FileTranscription(wasPolished),
                        HistorySnippetMask.None,
                        originalText: originalText,
                        languageCode: result.DetectedLanguage,
                        polishProviderId: wasPolished ? result.PolishProviderId : null,
                        polishModelId: wasPolished ? result.PolishModelId : null,
                        sourceFilePath: Path.GetFullPath(request.Path),
                        timingSidecar: result.TimingSidecar,
                        speakers: result.Speakers,
                        cancellationToken: CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                {
                    savedHistoryEntryId = null;
                }
            }

            result = result with
            {
                SavedHistoryEntryId = savedHistoryEntryId,
                HistorySaveAttempted = historySaveAttempted,
            };

            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                result.Outcome switch
                {
                    FileTranscriptionOutcome.Completed => AppEventCode.FileTranscriptionCompleted,
                    FileTranscriptionOutcome.Empty => AppEventCode.FileTranscriptionEmpty,
                    FileTranscriptionOutcome.Cancelled => AppEventCode.FileTranscriptionCancelled,
                    _ => AppEventCode.FileTranscriptionFailed,
                },
                result.LogCategory,
                timer.ElapsedMilliseconds,
                ErrorCode: result.Error?.Code));
            return result;
                }
                finally
                {
                    attempt.Hold.Dispose();
                }
            }
            finally
            {
                TrySchedulePendingModelRefresh();
            }
        }
    }
}
