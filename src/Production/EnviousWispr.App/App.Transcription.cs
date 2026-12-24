using EnviousWispr.App.Composition;
using EnviousWispr.ASR;
using EnviousWispr.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

/// <summary>Final speech-recognition engines, Live Preview configuration, and file transcription.</summary>
public partial class App
{
    // RESOLVED AT EACH CONFIGURATION, NOT ONCE AT CONSTRUCTION: the graphics runtime pack can arrive while
    // the app runs, and the next worker it starts must be given its folder.
    private string? _cudaRuntimeDirectory;
    private RuntimeWorkerTranscriptionEngine? _transcriptionEngine;
    private RuntimeWorkerLivePreviewEngine? _previewEngine;
    private RuntimeWorkerTranscriptionOptions? _livePreviewOptions;
    // Replaced, never changed in place, so a reader on another thread sees one whole set.
    private volatile HashSet<FinalAsrEngine> _installedFinalEngines = new HashSet<FinalAsrEngine>();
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

    private void BeginColdStartTranscriptionTracking()
    {
        lock (_coldStartTranscriptionGate)
        {
            if (_coldStartTranscriptionReady is { Task.IsCompleted: false })
            {
                return;
            }

            _coldStartTranscriptionReady = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void CompleteColdStartTranscriptionTracking()
    {
        lock (_coldStartTranscriptionGate)
        {
            _coldStartTranscriptionReady?.TrySetResult();
            _coldStartTranscriptionReady = null;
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
            $"{SpeechModels.For(chosen).Name} is not downloaded, so {SpeechModels.For(running).Name} is taking dictation",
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
        BeginColdStartTranscriptionTracking();
        try
        {
            await ConfigureTranscriptionCoreAsync(configuredEngine).ConfigureAwait(true);
        }
        finally
        {
            CompleteColdStartTranscriptionTracking();
        }
    }

    private async Task ConfigureTranscriptionCoreAsync(FinalAsrEngine configuredEngine)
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
            : ResolveModelDirectoryAsync(WhisperTranscriptionEngine.ModelId);
        var previewDirectoryTask = ResolveModelDirectoryAsync(
            WhisperTranscriptionEngine.PreviewModelId,
            "ENVIOUSWISPR_PREVIEW_MODEL_DIRECTORY");
        var cudaDirectoryTask = ResolveCudaRuntimeDirectoryAsync();

        await Task.WhenAll(
                modelDirectoryTask,
                parakeetDirectoryTask,
                whisperDirectoryTask,
                previewDirectoryTask,
                cudaDirectoryTask)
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
        _meetingUiHost?.NotifyStateChanged();
        _cudaRuntimeDirectory = cudaDirectoryTask.Result;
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
            RecordAppLaunchedOnce(hardware: null, hasParakeet: hasParakeet, hasWhisper: hasWhisper);
            SetStartupTranscriptionStatus(
                DictationStatus.Advisory(
                        "Local transcription model is not installed", StatusActions.OpenTranscription)
                    .AboutTheTranscriptionEngine());
            _window?.SetTranscriptionReadiness(SpeechEngineReadiness.NotInstalled, engine);
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.DictationTranscriptionFailed,
                AppFailureCategory.AsrUnavailable,
                ErrorCode: AppErrorCode.ModelPackUnavailable));
            return;
        }

        var hardware = await new WindowsHardwareDiscovery(_cudaRuntimeDirectory)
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
        _transcriptionEngine = engine switch
        {
            FinalAsrEngine.Whisper => CreateWhisperEngine(
                workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
            FinalAsrEngine.Parakeet => CreateParakeetEngine(
                workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
            FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => CreateCohereEngine(
                engine, workerExecutable, modelDirectory, hardware, whisperLanguage, out selectionReason),
        };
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
                        "Local transcription is unavailable on this machine", StatusActions.OpenTranscription)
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
                DictationStatus.ColdStart("Getting dictation ready...", $"{engineName} is warming up")
                    .AboutTheTranscriptionEngine());
        }

        var started = await _transcriptionEngine.StartAsync().ConfigureAwait(true);
        if (!started.Succeeded)
        {
            // A CHECKED CARD THAT WILL NOT START IS NOT AN ERROR TO SHOW: the processor serves. Ref: #521.
            var checkedCardFailed = _transcriptionEngine.Provider == RuntimeProviderKind.Vulkan;
            if (checkedCardFailed)
            {
                ReportCardFailure(engine);
            }

            // Rechecked after the processor has had its turn, so the hash never delays the fallback.
            var startedOnGraphics = !checkedCardFailed && _transcriptionEngine.Provider != RuntimeProviderKind.Cpu;
            await _transcriptionEngine.DisposeAsync().ConfigureAwait(true);
            _transcriptionEngine = engine switch
            {
                FinalAsrEngine.Whisper => CreateCpuWhisperEngine(workerExecutable, modelDirectory, hardware, whisperLanguage),
                FinalAsrEngine.Parakeet => CreateCpuParakeetEngine(workerExecutable, modelDirectory, hardware, whisperLanguage),
                FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall =>
                    CreateCpuCohereEngine(engine, workerExecutable, modelDirectory, hardware, whisperLanguage),
            };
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
                RecheckModelAfterLoadFailure(modelDirectory);
                RecheckModelAfterLoadFailure(startedOnGraphics ? _cudaRuntimeDirectory : null);
                SetStartupTranscriptionStatus(
                    DictationStatus.Advisory(
                            "Local transcription could not start", StatusActions.OpenTranscription)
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
            RecheckModelAfterLoadFailure(modelDirectory);
            RecheckModelAfterLoadFailure(startedOnGraphics ? _cudaRuntimeDirectory : null);
            _configuredTranscription = _configuredTranscription with { ForcePreviewCpu = true };
            ConfigureLivePreview(workerExecutable, hardware, whisperLanguage, parakeetPreviewDirectory, previewModelDirectory, forceCpu: true);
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
            SetStartupTranscriptionStatus(
                (missingChoice is { } unavailable
                    ? StandInStatus(unavailable, engine)
                    : degradedReason == DiagnosticRuntimeSelectionReason.ProcessorSelectedAfterGpuFailedToStart && !checkedCardFailed
                    ? DictationStatus.Advisory(
                        "Your graphics card did not start, so dictation is slower", StatusActions.OpenTranscription)
                    : DictationStatus.Quiet("Local transcription ready on the processor"))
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

        ConfigureLivePreview(workerExecutable, hardware, whisperLanguage, parakeetPreviewDirectory, previewModelDirectory);
        SetStartupTranscriptionStatus(
            (missingChoice is { } absent
                ? StandInStatus(absent, engine)
                : announceReadiness && !Leaving
                    ? DictationStatus.EngineReady()
                    : DictationStatus.Quiet("Local transcription ready"))
            .AboutTheTranscriptionEngine());
        _window?.SetTranscriptionReadiness(SpeechEngineReadiness.Ready, engine);
        SignalPerformanceUatEvent("ENVIOUSWISPR_UAT_RUNTIME_READY_EVENT");
        _meetingUiHost?.NotifyStateChanged();

        // Serving from the processor until the card is ready: warm up, then start again on the faster.
        if (NeedsWarmUp(engine, hardware))
        {
            _transcriptionReconfigurePending = true;
            PostToLiveWindow(_ => TrySchedulePendingModelRefresh());
        }
    }

    private void ConfigureLivePreview(
        string workerExecutable,
        HardwareSnapshot hardware,
        string language,
        string? parakeetModelDirectory,
        string? modelDirectory,
        bool forceCpu = false)
    {
        var parakeetInt8Complete = parakeetModelDirectory is not null &&
            new LocalParakeetModelProbe().Probe(parakeetModelDirectory).Int8Complete;
        var whisperPreviewComplete = modelDirectory is not null &&
            new LocalWhisperModelProbe().Probe(modelDirectory).PreviewSmallComplete;
        // The preview follows this PC's check of the installed Whisper model, whichever engine dictates.
        var provider = WhisperPreviewRuntime.Select(
            hardware,
            forceCpu,
            vulkanAnswered: WantsVulkan(FinalAsrEngine.Whisper, hardware) &&
                CheckedCardProvider(FinalAsrEngine.Whisper) == RuntimeProviderKind.Vulkan);
        var plan = LivePreviewRuntimeResolver.Resolve(
            _settings.Preferences.LivePreviewEngine,
            workerExecutable,
            hardware,
            parakeetModelDirectory,
            parakeetInt8Complete,
            modelDirectory,
            whisperPreviewComplete,
            provider,
            language,
            CurrentWhisperLanguage,
            _cudaRuntimeDirectory);
        if (!plan.Succeeded || plan.EffectiveEngine is null)
        {
            _previewUnavailableReason = plan.UnavailableReason ?? AppErrorCode.ModelPackUnavailable;
            return;
        }

        var threads = LivePreviewRuntimeResolver.ChoosePreviewThreads(hardware);
        _previewUnavailableReason = null;
        var options = plan.EffectiveEngine == LivePreviewEngineChoice.Whisper
            ? new RuntimeWorkerTranscriptionOptions(
                workerExecutable,
                modelDirectory!,
                provider,
                ParakeetModelPack.Quantized,
                threads,
                CpuFallbackThreads: threads,
                StartupTimeout: TimeSpan.FromSeconds(15),
                TranscriptionTimeout: TimeSpan.FromSeconds(15),
                Engine: FinalAsrEngine.Whisper,
                WhisperPack: WhisperModelPack.PreviewSmall,
                Language: language,
                CurrentLanguage: CurrentWhisperLanguage,
                CudaRuntimeDirectory: _cudaRuntimeDirectory)
            : LivePreviewRuntimeResolver.CreateParakeetPreviewOptions(
                workerExecutable,
                parakeetModelDirectory!,
                hardware,
                language,
                CurrentWhisperLanguage);
        options = options with
        {
            ResourceProbe = options.ResourceProbe ?? _resourceProbe,
            IsSessionActive = options.IsSessionActive ?? (() => _sessionController?.CurrentSession is not null),
        };
        var previewModel = options.ModelDirectory;
        var sharesFinalAccelerator = _transcriptionEngine?.Provider is { } finalProvider &&
            finalProvider != RuntimeProviderKind.Cpu &&
            options.Provider != RuntimeProviderKind.Cpu;
        _previewEngine = new RuntimeWorkerLivePreviewEngine(
            options,
            _resourceArbiter,
            sharesAcceleratorWithFinalAsr: sharesFinalAccelerator);
        _previewEngine.WorkerStartFailed += () => QueueModelRecheck(previewModel);
        _livePreviewOptions = options;
    }

    private RuntimeWorkerTranscriptionEngine CreateCohereEngine(
        FinalAsrEngine engine,
        string workerExecutable,
        string modelDirectory,
        HardwareSnapshot hardware,
        string language,
        out DiagnosticRuntimeSelectionReason reason)
    {
        var selection = CohereRuntimeSelector.Select(hardware);
        var provider = CohereProvider(engine, selection);
        reason = provider == RuntimeProviderKind.Cpu
            ? DiagnosticRuntimeSelectionReason.ProcessorSelectedNoGpuAvailable
            : DiagnosticRuntimeSelectionReason.GpuSelected;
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
                CudaRuntimeDirectory: _cudaRuntimeDirectory,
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
        if (selection.Provider == RuntimeProviderKind.Vulkan &&
            CheckedCardProvider(FinalAsrEngine.Whisper) != RuntimeProviderKind.Vulkan)
        {
            selection = cpuSelection;
        }

        reason = DiagnosticRuntimeSelectionReasons.From(selection);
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
            CudaRuntimeDirectory: _cudaRuntimeDirectory,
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
        bool ModelMissing);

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

        var cudaDirectory = _cudaRuntimeDirectory ?? await ResolveCudaRuntimeDirectoryAsync().ConfigureAwait(false);
        var hardware = _lastHardwareSnapshot ?? await new WindowsHardwareDiscovery(cudaDirectory)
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
            var provider = CohereProvider(engine, selection);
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
                CudaRuntimeDirectory: null,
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
            if (primary.Provider == RuntimeProviderKind.Vulkan &&
                CheckedCardProvider(FinalAsrEngine.Whisper) != RuntimeProviderKind.Vulkan)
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
                    CudaRuntimeDirectory: cudaDirectory,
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
                    CudaRuntimeDirectory: cudaDirectory,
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

        var started = await MeetingTranscriptionWorkerFactory
            .TryStartDedicatedAsync(spec, cancellationToken)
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
            : new MeetingDedicatedEngineCreationResult(false, null, ModelMissing: false);
    }

    /// <summary>Transcribes a chosen audio file for the Transcribe a File page. Ref: #211, macOS #2648.</summary>
    /// <remarks>
    /// ADMITTED LIKE THE WINDOW'S OTHER OPERATIONS, because it borrows the final engine the exit disposes. THE SESSION
    /// IS HELD FOR THE WHOLE FILE, taken before the file is opened and given back after the job returns, inside the
    /// presentation lease so the exit cancels the job and then waits for the hold: a record press meanwhile is refused
    /// at once and the pill says why (macOS, founder decision 2026-09-04). A start refused because the session is in
    /// use says so; with no engine ready the job refuses at once rather than waiting for one that is not coming. Content-free log: the outcome and how long
    /// it took, never a path, a file name or a word.
    /// </remarks>
    private async Task<FileTranscriptionResult> TranscribeFileAsync(
        string path,
        FileTranscriptionPolishConsent polishConsent,
        IProgress<FileTranscriptionProgress> progress,
        CancellationToken cancellationToken)
    {
        static FileTranscriptionResult Refused() =>
            new(FileTranscriptionOutcome.Failed, string.Empty, Pieces: 0, TimeSpan.Zero);

        if (Leaving || _transcriptionEngine is null ||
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
            FileTranscriptionResult result;
            var cloudChunkAttempted = false;
            string? attemptedCloudProviderId = null;
            string? attemptedCloudModelId = null;
            try
            {
                var (source, failure) = await Task.Run(
                    () =>
                    {
                        var opened = AudioFileSource.TryOpen(path, out var why);
                        return (opened, why);
                    },
                    run.Token).ConfigureAwait(false);
                if (source is null)
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow,
                        AppEventCode.FileTranscriptionFailed,
                        failure == AudioFileOpenFailure.NotAudio ? AppFailureCategory.InvalidData : AppFailureCategory.StorageUnavailable,
                        timer.ElapsedMilliseconds,
                        ErrorCode: failure == AudioFileOpenFailure.NotAudio
                            ? AppErrorCode.AudioFormatUnsupported
                            : AppErrorCode.StorageUnavailable));
                    return Refused();
                }

                using (source)
                {
                    var customWords = _settings.UserData.EffectiveCustomWords();
                    var fileTextOptions = _deterministicTextOptions with { CasualModeEnabled = false };
                    var enabledPackIds = _settings.UserData.EnabledVocabularyPackIds;
                    var packOverrides = _settings.UserData.VocabularyPackOverrides;
                    var filePolisher = polishConsent.Enabled
                        ? new FileTranscriptionPolishPostProcessor(_runtime.PolishExecutor, _deterministicTextPipeline)
                        : null;
                    Transcript? lastFinishedTranscript = null;
                    DeterministicTextResult? lastDeterministicResult = null;
                    var environment = new FileTranscriptionEnvironment(
                        Transcribe: (audio, token) => (_transcriptionEngine
                                ?? throw new TranscriptionEngineException(new AppError(
                                    AppErrorCode.RuntimeProviderUnavailable,
                                    AppErrorStage.FinalAsr,
                                    CanRetry: true)))
                            .TranscribeAsync(audio, token),
                        Finish: async (transcript, token) =>
                        {
                            var processed = await _deterministicTextPipeline.ProcessAsync(
                                new DeterministicTextRequest(
                                    transcript,
                                    customWords,
                                    fileTextOptions,
                                    EnabledVocabularyPackIds: enabledPackIds,
                                    VocabularyPackOverrides: packOverrides),
                                token).ConfigureAwait(false);
                            lastFinishedTranscript = transcript;
                            lastDeterministicResult = processed;
                            var text = processed.Output.Text;
                            if (fileTextOptions.WordCorrectionEnabled &&
                                fileTextOptions.FixLearnedWordsEnabled &&
                                !string.IsNullOrWhiteSpace(text))
                            {
                                var checkOutcome = await EnsureLearnedWordCheckStep().ProcessAsync(
                                    text,
                                    customWords,
                                    transcript.DetectedLanguage ?? transcript.RecognitionLanguage,
                                    processed.HardSwapSpans,
                                    LearnedWordCandidates.ExtractKnownSpellings(customWords),
                                    token).ConfigureAwait(false);
                                if (checkOutcome.Flagged > 0)
                                {
                                    _logger.Write(new AppLogEntry(
                                        DateTimeOffset.UtcNow,
                                        AppEventCode.LearnedWordChecked,
                                        ElapsedMilliseconds: checkOutcome.ElapsedMilliseconds,
                                        Provider: DiagnosticProviderIds.FromProviderId(checkOutcome.ProviderId),
                                        Changed: checkOutcome.Applied > 0));
                                }

                                text = checkOutcome.Text;
                            }

                            return text;
                        },
                        Polish: filePolisher is null
                            ? null
                            : async (deterministicText, detectedLanguage, token) =>
                            {
                                var activeProvider = EffectivePolishProvider(_settings.Preferences.Polish);
                                var polishSetup = CurrentPolishSetup();
                                if (polishSetup?.Provider is OllamaPolishProvider && polishSetup.UsesLocalRuntime)
                                {
                                    if (_polishWarmup is { IsCompleted: false } warmup)
                                    {
                                        using var warmupWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                        warmupWaitCts.CancelAfter(TimeSpan.FromSeconds(3));
                                        try
                                        {
                                            await warmup.WaitAsync(warmupWaitCts.Token).ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                        {
                                        }
                                        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                                        {
                                        }

                                        polishSetup = CurrentPolishSetup();
                                    }

                                    if (polishSetup?.Provider is OllamaPolishProvider ollamaProvider && polishSetup.UsesLocalRuntime)
                                    {
                                        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                        probeCts.CancelAfter(TimeSpan.FromSeconds(2));
                                        try
                                        {
                                            var probe = await ollamaProvider.ProbeModelAsync(probeCts.Token).ConfigureAwait(false);
                                            if (probe?.Model is { IsRemote: true })
                                            {
                                                polishSetup = polishSetup with { UsesLocalRuntime = false };
                                            }
                                        }
                                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                        {
                                        }
                                        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
                                        {
                                        }
                                    }
                                }

                                if (polishSetup is null)
                                {
                                    return new FileTranscriptionPolishOutcome(
                                        deterministicText,
                                        deterministicText,
                                        WasPolished: false);
                                }

                                if (!FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
                                        polishConsent,
                                        activeProvider,
                                        polishSetup.ModelId,
                                        polishSetup.UsesLocalRuntime))
                                {
                                    return new FileTranscriptionPolishOutcome(
                                        deterministicText,
                                        deterministicText,
                                        WasPolished: false,
                                        FallbackReason: !polishSetup.UsesLocalRuntime
                                            ? "AI Polish was skipped because this destination sends text off this PC and was not opted in."
                                            : "AI Polish was skipped because the active provider changed after starting.");
                                }

                                var effectiveTranscript = lastFinishedTranscript is not null
                                    ? lastFinishedTranscript with
                                    {
                                        Text = deterministicText,
                                        DetectedLanguage = detectedLanguage ?? lastFinishedTranscript.DetectedLanguage,
                                    }
                                    : new Transcript(
                                        DictationSessionId.Create(),
                                        deterministicText,
                                        _transcriptionEngine?.EngineId ?? string.Empty,
                                        [],
                                        DetectedLanguage: detectedLanguage);
                                var effectiveLanguage = detectedLanguage
                                    ?? lastDeterministicResult?.TextLanguage
                                    ?? lastDeterministicResult?.CleanupLanguage
                                    ?? lastFinishedTranscript?.RecognitionLanguage;
                                var polishRequest = new DeterministicTextRequest(
                                    effectiveTranscript,
                                    customWords,
                                    fileTextOptions,
                                    EnabledVocabularyPackIds: enabledPackIds,
                                    VocabularyPackOverrides: packOverrides);
                                return await filePolisher.PolishAsync(
                                    deterministicText,
                                    effectiveLanguage,
                                    polishSetup,
                                    polishRequest,
                                    cancellationToken: token,
                                    deterministicMetadata: lastDeterministicResult,
                                    onRemoteDispatch: (providerId, modelId) =>
                                    {
                                        cloudChunkAttempted = true;
                                        attemptedCloudProviderId ??= providerId;
                                        attemptedCloudModelId ??= modelId;
                                    }).ConfigureAwait(false);
                            });
                    result = await Task.Run(
                        () => FileTranscriptionJob.RunAsync(source, environment, progress, run.Token),
                        run.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                result = new FileTranscriptionResult(
                    FileTranscriptionOutcome.Cancelled,
                    string.Empty,
                    Pieces: 0,
                    TimeSpan.Zero,
                    PolishProviderId: cloudChunkAttempted ? attemptedCloudProviderId : null,
                    PolishModelId: cloudChunkAttempted ? attemptedCloudModelId : null,
                    PolishUsedCloud: cloudChunkAttempted);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                result = Refused();
            }

            if (cloudChunkAttempted && !result.PolishUsedCloud)
            {
                result = result with
                {
                    PolishUsedCloud = true,
                    PolishProviderId = result.PolishProviderId ?? attemptedCloudProviderId,
                    PolishModelId = result.PolishModelId ?? attemptedCloudModelId,
                };
            }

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
                        originalText: originalText,
                        languageCode: result.DetectedLanguage,
                        polishProviderId: wasPolished ? result.PolishProviderId : null,
                        polishModelId: wasPolished ? result.PolishModelId : null,
                        sourceFilePath: Path.GetFullPath(path),
                        timingSidecar: result.TimingSidecar,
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
                result.Outcome == FileTranscriptionOutcome.Failed ? AppFailureCategory.AsrUnavailable : AppFailureCategory.None,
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
