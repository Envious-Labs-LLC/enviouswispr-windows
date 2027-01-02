using EnviousWispr.App.Composition;
using EnviousWispr.ASR;
using EnviousWispr.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Services.Shell;

namespace EnviousWispr.App;

public partial class App
{
    /// <summary>
    /// The engine for one file run. Dictation's engine is borrowed for its own model; any other model starts in a
    /// temporary engine whose language is fixed at launch. Ref: #522.
    /// </summary>
    /// <param name="notLoaded">Told why a second engine could not be started.</param>
    private Task<FileRunEngine?> AcquireFileRunEngineAsync(
        FileRunSpeech speech,
        Action<AppErrorCode> notLoaded,
        CancellationToken cancellationToken) =>
        FileRunEngine.AcquireAsync(
            speech.Model,
            speech.Borrowable(_transcriptionEngine?.Engine),
            () => _transcriptionEngine,
            async (engine, token) =>
            {
                var created = await TryCreateDedicatedMeetingEngineAsync(engine, speech.Language ?? CurrentWhisperLanguage(), token)
                    .ConfigureAwait(false);
                if (created.Engine is null)
                {
                    notLoaded(created.ModelMissing
                        ? AppErrorCode.ModelPackUnavailable
                        : created.StartError?.Code ?? AppErrorCode.RuntimeWorkerFailed);
                }

                return created.Engine;
            },
            cancellationToken,
            exception => _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.FileSpeechEngineCloseFailed,
                AppFailureCategory.RuntimeWorker)));

    /// <summary>
    /// One file through decode, speech engine, word cleanup and optional AI Polish. It saves nothing: what happens to
    /// the words is the caller's. The caller holds the session for the whole call.
    /// </summary>
    private async Task<FileTranscriptionResult> RunFileTranscriptionAsync(
        FileRunRequest request,
        IProgress<FileTranscriptionProgress> page,
        CancellationToken run,
        bool findSpeakers = true)
    {
        var path = request.Path;
        var speech = FileRunSpeech.For(
            request.Model, request.Language, _transcriptionEngine?.Engine ?? RequestedFinalEngine());
        var model = speech.Model;
        var running = model ?? _transcriptionEngine?.Engine;
        var polishConsent = FreezeFilePolish(request.Polish);
        var progress = new FileRunProgress(page);

        static FileTranscriptionResult Refused() =>
            new(FileTranscriptionOutcome.Failed, string.Empty, Pieces: 0, TimeSpan.Zero);

        FileTranscriptionResult result;
        var cloudChunkAttempted = false;
        string? attemptedCloudProviderId = null;
        string? attemptedCloudModelId = null;
        try
        {
            // The file is opened first: nobody waits for a model to load only to hear the file is no good.
            var (source, failure) = await Task.Run(
                () =>
                {
                    var opened = AudioFileSource.TryOpen(path, out var why);
                    return (opened, why);
                },
                run).ConfigureAwait(false);
            if (source is null)
            {
                var notAudio = failure == AudioFileOpenFailure.NotAudio;
                return Refused() with
                {
                    FailureCategory = notAudio ? AppFailureCategory.InvalidData : AppFailureCategory.StorageUnavailable,
                    Error = new AppError(
                        notAudio ? AppErrorCode.AudioFormatUnsupported : AppErrorCode.StorageUnavailable,
                        AppErrorStage.FinalAsr,
                        CanRetry: false),
                };
            }

            using (source)
            {
                var oneTime = model is { } asked && asked != speech.Borrowable(_transcriptionEngine?.Engine);
                if (oneTime)
                {
                    // A second model's first load takes seconds, and the page says what it is waiting for.
                    progress.Report(new FileTranscriptionProgress(0, TimeSpan.Zero, source.Duration, LoadingModel: model));
                }

                var whyNotLoaded = AppErrorCode.RuntimeProviderUnavailable;
                await using var engine = await AcquireFileRunEngineAsync(speech, code => whyNotLoaded = code, run)
                    .ConfigureAwait(false);
                if (engine is null)
                {
                    return model is null
                        ? Refused()
                        : Refused() with
                        {
                            UnloadableModel = model,
                            FailureCategory = AppFailureCategory.RuntimeWorker,
                            Error = new AppError(
                                whyNotLoaded,
                                AppErrorStage.FinalAsr,
                                CanRetry: true),
                        };
                }

                if (oneTime)
                {
                    progress.Report(new FileTranscriptionProgress(0, TimeSpan.Zero, source.Duration));
                }

                var customWords = _settings.UserData.EffectiveCustomWords();
                var fileTextOptions = _deterministicTextOptions with { CasualModeEnabled = false };
                var enabledPackIds = _settings.UserData.EnabledVocabularyPackIds;
                var packOverrides = _settings.UserData.VocabularyPackOverrides;
                Transcript? lastFinishedTranscript = null;
                DeterministicTextResult? lastDeterministicResult = null;
                FilePolishContext PolishContext(string text, string? detectedLanguage)
                {
                    var transcript = lastFinishedTranscript is not null
                        ? lastFinishedTranscript with
                        {
                            Text = text,
                            DetectedLanguage = detectedLanguage ?? lastFinishedTranscript.DetectedLanguage,
                        }
                        : new Transcript(
                            DictationSessionId.Create(),
                            text,
                            engine.Current?.EngineId ?? string.Empty,
                            [],
                            DetectedLanguage: detectedLanguage);
                    var language = detectedLanguage
                        ?? lastDeterministicResult?.TextLanguage
                        ?? lastDeterministicResult?.CleanupLanguage
                        ?? lastFinishedTranscript?.RecognitionLanguage;
                    return new FilePolishContext(
                        language,
                        new DeterministicTextRequest(
                            transcript,
                            customWords,
                            fileTextOptions,
                            EnabledVocabularyPackIds: enabledPackIds,
                            VocabularyPackOverrides: packOverrides),
                        lastDeterministicResult);
                }

                void NoteCloudSend(string providerId, string? modelId)
                {
                    cloudChunkAttempted = true;
                    attemptedCloudProviderId ??= providerId;
                    attemptedCloudModelId ??= modelId;
                }

                var polishSteps = polishConsent.Shown.Enabled
                    ? BuildFilePolishSteps(polishConsent, PolishContext, progress, NoteCloudSend)
                    : null;
                var environment = new FileTranscriptionEnvironment(
                    Transcribe: (audio, token) => (engine.Current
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
                    Polish: polishSteps?.Whole,
                    Speakers: !findSpeakers
                        ? null
                        : async (heard, token) =>
                        {
                            // Read a second time from the start: the speech engine's reader is at its end.
                            using var again = AudioFileSource.TryOpen(path, out _);
                            return again is null
                                ? new SpeakerDetectionResult(SpeakerDetectionOutcome.Failed, [])
                                : await DetectSpeakersAsync(again, heard, token).ConfigureAwait(false);
                        },
                    PolishTurns: polishSteps?.ByTurn,
                    CountWords: WindowsWordCount.Count);
                result = await Task.Run(
                    () => FileTranscriptionJob.RunAsync(source, environment, progress, run),
                    run).ConfigureAwait(false);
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

        return result with { SpeechModel = running };
    }

    /// <summary>The measured lengths of a run, for the next estimate. Null unless the run went all the way.</summary>
    internal static FilePaceSample? PaceSampleOf(FileTranscriptionResult result) =>
        result is { Outcome: FileTranscriptionOutcome.Completed, Times: { } times, SpeechModel: { } model }
            ? new FilePaceSample(model, result.AudioDone, times.Transcribing, times.FindingSpeakers, times.Polishing)
            : null;

    /// <summary>The AI polish a run was started with, and the address or account its words would go to.</summary>
    private sealed record FrozenFilePolish(FileTranscriptionPolishConsent Shown, string? Place);

    private sealed record FilePolishContext(
        string? Language,
        DeterministicTextRequest Request,
        DeterministicTextResult? Metadata);

    /// <summary>The two ways AI Polish cleans a file: as one text, or turn by turn.</summary>
    private sealed record FilePolishSteps(
        Func<string, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>> Whole,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<FileTranscriptionPolishOutcome>> ByTurn);

    /// <summary>
    /// The page names the model as it is saved. A saved name the provider cannot run stands for the model the app runs
    /// in its place, so that is the one held on to.
    /// </summary>
    private FrozenFilePolish FreezeFilePolish(FileTranscriptionPolishConsent shown)
    {
        var preferences = _settings.Preferences.Polish;
        var provider = shown.ApprovedProvider;
        var model = provider switch
        {
            PolishProvider.EgOne when !EgOneModelCatalog.IsSize(shown.ApprovedModelId) => ConfiguredLocalModelId(preferences),
            PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
                when !CloudPolishOptions.ModelIdLooksLikeProvider(shown.ApprovedModelId, provider) =>
                ProviderConfiguredCloudModelId(preferences, provider),
            _ => shown.ApprovedModelId,
        };
        return new FrozenFilePolish(shown with { ApprovedModelId = model }, FilePolishPlace(provider));
    }

    // The model is compared on its own, by each provider's rule for two names of one model.
    private string? FilePolishPlace(PolishProvider provider)
    {
        var preferences = _settings.Preferences.Polish;
        return PolishDestination.Of(provider, null, preferences.OpenAiAuthMode, ConfiguredOllama(preferences).Endpoint);
    }

    private bool IsFrozenPlace(FrozenFilePolish frozen)
    {
        var active = EffectivePolishProvider(_settings.Preferences.Polish);
        return active == frozen.Shown.ApprovedProvider && FilePolishPlace(active) == frozen.Place;
    }

    private bool IsFrozenAi(FrozenFilePolish frozen, string? modelId, bool usesLocalRuntime) =>
        IsFrozenPlace(frozen) &&
        FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            frozen.Shown, frozen.Shown.ApprovedProvider, modelId, usesLocalRuntime);

    // For a saved transcript, whose clean-up History runs: it asks this before anything is sent.
    private Func<string?, bool, bool> HoldFilePolish(FileTranscriptionPolishConsent shown)
    {
        var frozen = FreezeFilePolish(shown);
        return (modelId, usesLocalRuntime) => IsFrozenAi(frozen, modelId, usesLocalRuntime);
    }

    private FilePolishSteps BuildFilePolishSteps(
        FrozenFilePolish frozen,
        Func<string, string?, FilePolishContext> context,
        FileRunProgress progress,
        Action<string, string?> noteCloudSend)
    {
        var polisher = new FileTranscriptionPolishPostProcessor(_runtime.PolishExecutor, _deterministicTextPipeline);
        return new FilePolishSteps(
            async (text, heardLanguage, token) =>
            {
                var (setup, skipped) = await ChooseFilePolishAsync(frozen, token).ConfigureAwait(false);
                if (setup is null)
                {
                    return new FileTranscriptionPolishOutcome(text, text, WasPolished: false, FallbackReason: skipped);
                }

                var (language, request, metadata) = context(text, heardLanguage);
                return await polisher.PolishAsync(
                    text,
                    language,
                    setup,
                    request,
                    deterministicMetadata: metadata,
                    onRemoteDispatch: noteCloudSend,
                    onSections: progress.ReportSections,
                    cancellationToken: token).ConfigureAwait(false);
            },
            async (turns, heardLanguage, token) =>
            {
                var asHeard = string.Join(SpeakerLabels.TurnSeparator, turns);
                var (setup, skipped) = await ChooseFilePolishAsync(frozen, token).ConfigureAwait(false);
                if (setup is null)
                {
                    return new FileTranscriptionPolishOutcome(
                        asHeard, asHeard, WasPolished: false, FallbackReason: skipped, Turns: turns);
                }

                var (language, request, metadata) = context(asHeard, heardLanguage);
                return await polisher.PolishTurnsAsync(
                    FileTranscriptionPolishPostProcessor.PlanTurns(turns, setup, language),
                    language,
                    setup,
                    request,
                    deterministicMetadata: metadata,
                    onRemoteDispatch: noteCloudSend,
                    onSections: progress.ReportSections,
                    cancellationToken: token).ConfigureAwait(false);
            });
    }

    /// <summary>Who polishes, asked when the words are ready. Without a setup, why nothing is sent.</summary>
    private async Task<(PolishSetup? Setup, string? Skipped)> ChooseFilePolishAsync(
        FrozenFilePolish frozen,
        CancellationToken token)
    {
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
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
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
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
                {
                }
            }
        }

        // Read after the waits above: the choice may have moved during them.
        if (!IsFrozenPlace(frozen) ||
            (polishSetup is not null && !IsFrozenAi(frozen, polishSetup.ModelId, polishSetup.UsesLocalRuntime)) ||
            (polishSetup is null && _polishProvider is not null))
        {
            return (null, Loc.T("AI Polish did not run because the AI changed after this started. Your words were kept."));
        }

        return polishSetup is null
            ? (null, Loc.T("AI Polish could not run, so your original transcript was kept."))
            : (polishSetup, null);
    }

    /// <summary>AI Polish again over a transcript that is not in History, from its words before AI Polish. Ref: #924.</summary>
    /// <remarks>
    /// UNDER THE LEASE HISTORY'S RE-POLISH TAKES: a new dictation stops it when they would share this PC's processor, and
    /// a change of AI waits for it to let go. It holds no session, so dictation stays free, and it saves nothing.
    /// </remarks>
    private async Task<FileCleanAgainResult> CleanFileTranscriptAgainAsync(
        FileTranscriptionResult given,
        FileTranscriptionPolishConsent shown,
        IProgress<FileTranscriptionProgress> page,
        CancellationToken cancellationToken)
    {
        if (!shown.Enabled)
        {
            return new(given, FileCleanAgainStatus.NotCleaned);
        }

        FileCleanAgainResult Interrupted() => new(
            given, FileCleanAgainStatus.NotCleaned, Loc.T("AI Polish was interrupted, so nothing changed."));

        if (Leaving || _presentation is not { } presentation || !presentation.TryEnter(out var lease))
        {
            return Interrupted();
        }

        using (lease)
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Closing);
            using var execution = BeginHistoryRepolishExecution(run.Token);
            if (execution is null)
            {
                return Interrupted();
            }

            var sentToCloud = false;
            var frozen = FreezeFilePolish(shown);
            var progress = new FileRunProgress(page);
            var textOptions = _deterministicTextOptions with { CasualModeEnabled = false };
            var customWords = _settings.UserData.EffectiveCustomWords();
            var enabledPackIds = _settings.UserData.EnabledVocabularyPackIds;
            var packOverrides = _settings.UserData.VocabularyPackOverrides;
            var steps = BuildFilePolishSteps(
                frozen,
                (text, language) => new FilePolishContext(
                    language,
                    new DeterministicTextRequest(
                        new Transcript(
                            DictationSessionId.Create(), text, given.EngineId ?? string.Empty, [], DetectedLanguage: language),
                        customWords,
                        textOptions,
                        EnabledVocabularyPackIds: enabledPackIds,
                        VocabularyPackOverrides: packOverrides),
                    Metadata: null),
                progress,
                (_, _) => sentToCloud = true);
            var token = execution.Token;
            var result = await Task.Run(
                () => FileCleanAgain.RunAsync(given, steps.Whole, steps.ByTurn, progress, token),
                CancellationToken.None).ConfigureAwait(false);

            // The lease ends it too, for a dictation or a change of AI, and the person pressed nothing then.
            return (result.Status == FileCleanAgainStatus.Stopped && !cancellationToken.IsCancellationRequested
                ? Interrupted()
                : result) with { SentToCloud = sentToCloud };
        }
    }

    /// <summary>Who speaks when, worked out on this PC by a worker of its own, for a file or a meeting. Ref: #836, #837.</summary>
    private static Task<SpeakerDetectionResult> DetectSpeakersAsync(
        IAudioSampleSource audio,
        IProgress<TimeSpan>? heard,
        CancellationToken cancellationToken) =>
        SpeakerDetection.RunAsync(
            Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe"),
            new string[] { "--speaker-model", Path.Combine(AppContext.BaseDirectory, SpeakerDetector.RelativeModelPath) },
            audio,
            heard,
            cancellationToken);
}
