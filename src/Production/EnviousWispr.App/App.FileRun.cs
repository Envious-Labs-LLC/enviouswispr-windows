using EnviousWispr.ASR;
using EnviousWispr.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Runtime;

namespace EnviousWispr.App;

public partial class App
{
    /// <summary>
    /// The engine for one file run. Dictation's engine is borrowed for its own model; any other model starts in a
    /// temporary engine whose language is fixed at launch. Ref: #522.
    /// </summary>
    /// <param name="ownLanguage">Set for a History rerun: the run's own language, which dictation's engine does not hold.</param>
    /// <param name="notLoaded">Told why a second engine could not be started.</param>
    private Task<FileRunEngine?> AcquireFileRunEngineAsync(
        FinalAsrEngine? model,
        string? ownLanguage,
        Action<AppErrorCode> notLoaded,
        CancellationToken cancellationToken) =>
        FileRunEngine.AcquireAsync(
            model,
            ownLanguage is null ? _transcriptionEngine?.Engine : null,
            () => _transcriptionEngine,
            async (engine, token) =>
            {
                var created = await TryCreateDedicatedMeetingEngineAsync(engine, ownLanguage ?? CurrentWhisperLanguage(), token)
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
        string path,
        FinalAsrEngine? model,
        FileTranscriptionPolishConsent polishConsent,
        IProgress<FileTranscriptionProgress> progress,
        CancellationToken run,
        string? ownLanguage = null,
        bool findSpeakers = true)
    {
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
                var oneTime = model is { } asked && (ownLanguage is not null || asked != _transcriptionEngine?.Engine);
                if (oneTime)
                {
                    // A second model's first load takes seconds, and the page says what it is waiting for.
                    progress.Report(new FileTranscriptionProgress(0, TimeSpan.Zero, source.Duration, LoadingModel: model));
                }

                var whyNotLoaded = AppErrorCode.RuntimeProviderUnavailable;
                await using var engine = await AcquireFileRunEngineAsync(model, ownLanguage, code => whyNotLoaded = code, run)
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
                var filePolisher = polishConsent.Enabled
                    ? new FileTranscriptionPolishPostProcessor(_runtime.PolishExecutor, _deterministicTextPipeline)
                    : null;
                Transcript? lastFinishedTranscript = null;
                DeterministicTextResult? lastDeterministicResult = null;
                // Who polishes this run, asked when the words are ready. Null with no reason means polish is off.
                async Task<(PolishSetup? Setup, string? Skipped)> ChoosePolishAsync(CancellationToken token)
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
                        return (null, null);
                    }

                    if (!FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
                            polishConsent,
                            activeProvider,
                            polishSetup.ModelId,
                            polishSetup.UsesLocalRuntime))
                    {
                        return (null, !polishSetup.UsesLocalRuntime
                            ? Loc.T("AI Polish was skipped because this destination sends text off this PC and was not opted in.")
                            : Loc.T("AI Polish was skipped because the active provider changed after starting."));
                    }

                    return (polishSetup, null);
                }

                (string? Language, DeterministicTextRequest Request) PolishContext(string text, string? detectedLanguage)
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
                    return (language, new DeterministicTextRequest(
                        transcript,
                        customWords,
                        fileTextOptions,
                        EnabledVocabularyPackIds: enabledPackIds,
                        VocabularyPackOverrides: packOverrides));
                }

                void NoteCloudSend(string providerId, string? modelId)
                {
                    cloudChunkAttempted = true;
                    attemptedCloudProviderId ??= providerId;
                    attemptedCloudModelId ??= modelId;
                }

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
                    Polish: filePolisher is null
                        ? null
                        : async (deterministicText, detectedLanguage, token) =>
                        {
                            var (setup, skipped) = await ChoosePolishAsync(token).ConfigureAwait(false);
                            if (setup is null)
                            {
                                return new FileTranscriptionPolishOutcome(
                                    deterministicText,
                                    deterministicText,
                                    WasPolished: false,
                                    FallbackReason: skipped);
                            }

                            var (language, request) = PolishContext(deterministicText, detectedLanguage);
                            return await filePolisher.PolishAsync(
                                deterministicText,
                                language,
                                setup,
                                request,
                                cancellationToken: token,
                                deterministicMetadata: lastDeterministicResult,
                                onRemoteDispatch: NoteCloudSend).ConfigureAwait(false);
                        },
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
                    PolishTurns: filePolisher is null
                        ? null
                        : async (turns, detectedLanguage, token) =>
                        {
                            var asHeard = string.Join(SpeakerLabels.TurnSeparator, turns);
                            var (setup, skipped) = await ChoosePolishAsync(token).ConfigureAwait(false);
                            if (setup is null)
                            {
                                return new FileTranscriptionPolishOutcome(
                                    asHeard,
                                    asHeard,
                                    WasPolished: false,
                                    FallbackReason: skipped,
                                    Turns: turns);
                            }

                            var (language, request) = PolishContext(asHeard, detectedLanguage);
                            return await filePolisher.PolishTurnsAsync(
                                FileTranscriptionPolishPostProcessor.PlanTurns(turns, setup, language),
                                language,
                                setup,
                                request,
                                deterministicMetadata: lastDeterministicResult,
                                onRemoteDispatch: NoteCloudSend,
                                cancellationToken: token).ConfigureAwait(false);
                        });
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

        return result;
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
