using System.Xml.Linq;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Wave 8A: Transcribe a File AI Polish chunking, fallback safety, presentation, and parity invariants. Ref: #219.</summary>
public sealed class Wave8ATranscribeFilePolishTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"EnviousWisprWave8A-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SplitIntoChunksPreservesParagraphsSentencesAndWordLimitsAcrossModels()
    {
        Assert.Equal(500, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(setup: null));

        var cloudSetup = new PolishSetup(
            new ScriptedPolishProvider("openai", (req, _) => Task.FromResult(Polished(req, req.Input.Text))),
            UsesLocalRuntime: false,
            RuntimeResourceKind.Cpu,
            "gpt-5-mini");
        Assert.Equal(500, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(cloudSetup));

        var egOneMicro = new PolishSetup(
            new ScriptedPolishProvider("eg-one", (req, _) => Task.FromResult(Polished(req, req.Input.Text))),
            UsesLocalRuntime: true,
            RuntimeResourceKind.Cpu,
            EgOneModelCatalog.MicroId);
        Assert.Equal(200, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(egOneMicro));

        var egOneFull = egOneMicro with { ModelId = EgOneModelCatalog.FullId };
        Assert.Equal(300, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(egOneFull));

        var egOneMini = egOneMicro with { ModelId = EgOneModelCatalog.MiniId };
        Assert.Equal(500, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(egOneMini));

        var ollamaLocal = egOneMicro with
        {
            Provider = new ScriptedPolishProvider("ollama", (req, _) => Task.FromResult(Polished(req, req.Input.Text))),
            ModelId = "qwen2.5:3b",
        };
        Assert.Equal(300, FileTranscriptionPolishPostProcessor.ChunkWordLimitForSetup(ollamaLocal));

        Assert.Empty(FileTranscriptionPolishPostProcessor.SplitIntoChunks("   \r\n  "));

        const string sample =
            "First sentence has five words. Second sentence keeps six words total.\r\n\r\n" +
            "Third paragraph has words one two three four five six seven eight nine ten eleven twelve.";
        var chunks = FileTranscriptionPolishPostProcessor.SplitIntoChunks(sample, maxWordsPerChunk: 8);

        Assert.True(chunks.Count >= 3);
        Assert.Contains(chunks, c => c.TrailingSeparator == "\n\n");
        var rebuilt = string.Concat(chunks.Select(c => c.Text + c.TrailingSeparator));
        Assert.Contains("First sentence has five words.", rebuilt, StringComparison.Ordinal);
        Assert.Contains("twelve.", rebuilt, StringComparison.Ordinal);

        var runOn = string.Join(' ', Enumerable.Range(1, 25).Select(i => $"word{i}"));
        var oversized = FileTranscriptionPolishPostProcessor.SplitIntoChunks(runOn, maxWordsPerChunk: 10);
        Assert.Equal(3, oversized.Count);
        var rebuiltRunOn = string.Join(' ', oversized.Select(c => c.Text));
        Assert.Equal(runOn, rebuiltRunOn);

        const string singleBreaks = "Line one\nline two. Second sentence.\n\nThird line\nfourth line.";
        var breakChunks = FileTranscriptionPolishPostProcessor.SplitIntoChunks(singleBreaks, maxWordsPerChunk: 6);
        var rebuiltBreaks = string.Concat(breakChunks.Select(c => c.Text + c.TrailingSeparator));
        Assert.Equal(singleBreaks, rebuiltBreaks);
        Assert.Contains(breakChunks, c => c.Text.Contains('\n'));

        // Long unspaced CJK text still splits cleanly by character budget without breaking surrogate pairs.
        var unspacedCjk = string.Concat(Enumerable.Repeat("\u4ECA\u65E5\u306F\u826F\u3044\u5929\u6C17", 25)) +
            char.ConvertFromUtf32(0x1F600) +
            string.Concat(Enumerable.Repeat("\u660E\u65E5\u3082\u6674\u308C", 15));
        var cjkChunks = FileTranscriptionPolishPostProcessor.SplitIntoChunks(
            unspacedCjk,
            maxWordsPerChunk: 10,
            maxCharactersPerChunk: 40);
        Assert.True(cjkChunks.Count >= 4);
        Assert.All(cjkChunks, chunk =>
        {
            Assert.True(chunk.Text.Length <= 40, $"Chunk exceeded char budget: {chunk.Text.Length}");
            Assert.False(char.IsHighSurrogate(chunk.Text[^1]), "Chunk ended on split surrogate.");
            Assert.False(char.IsLowSurrogate(chunk.Text[0]), "Chunk started on split surrogate.");
        });
        Assert.Equal(unspacedCjk, string.Concat(cjkChunks.Select(c => c.Text + c.TrailingSeparator)));
    }

    [Fact]
    public async Task PolishAsyncAppliesCustomWordsAndFallsBackSafelyAcrossFailureModes()
    {
        var deterministic = PatientPipeline.Create();
        var customWords = new[]
        {
            new CustomWordEntry(["kuber netes"], "Kubernetes"),
        };

        // 1. Happy path forwards eligible CustomWords vocabulary and applies post-polish British spelling/emoji normalization.
        IReadOnlyList<string>? seenVocabulary = null;
        var happyProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) =>
            {
                seenVocabulary = req.Vocabulary;
                return Task.FromResult(Polished(req, "We should deploy Kubernetes with color."));
            });
        var happySetup = new PolishSetup(happyProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu, "gpt-5-mini");
        var happyProcessor = new FileTranscriptionPolishPostProcessor(
            new PolishExecutor(new AllowAllAdmission(), new NullPolishEffects(), () => customWords),
            deterministic);

        const string rawInput = "we should deploy Kubernetes cleanly";
        var request = new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), rawInput, "parakeet", DetectedLanguage: "en"),
            customWords,
            DeterministicTextOptions.From(DictationPreferences.Default) with { EnglishSpelling = EnglishSpelling.British });
        var happyOutcome = await happyProcessor.PolishAsync(
            rawInput,
            detectedLanguage: "en",
            happySetup,
            deterministicContext: request);

        Assert.True(happyOutcome.WasPolished);
        Assert.Null(happyOutcome.FallbackReason);
        Assert.Equal(rawInput, happyOutcome.OriginalText);
        Assert.NotNull(seenVocabulary);
        Assert.Contains("Kubernetes", seenVocabulary!, StringComparer.Ordinal);
        Assert.Contains("Kubernetes", happyOutcome.DisplayText, StringComparison.Ordinal);
        Assert.Contains("colour", happyOutcome.DisplayText, StringComparison.Ordinal);
        Assert.Equal("openai", happyOutcome.ProviderId);
        Assert.Equal("gpt-5-mini", happyOutcome.ModelId);
        Assert.True(happyOutcome.UsedCloud);

        // 1b. Parakeet transcript with null DetectedLanguage still retains Finish resolved metadata for UK spelling after polish.
        var parakeetRequest = new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "check color please", "parakeet", DetectedLanguage: null),
            [],
            DeterministicTextOptions.From(DictationPreferences.Default) with
            {
                EnglishSpelling = EnglishSpelling.British,
                CasualModeEnabled = false,
            });
        var parakeetDeterministic = await deterministic.ProcessAsync(parakeetRequest);
        var parakeetOutcome = await happyProcessor.PolishAsync(
            parakeetDeterministic.Output.Text,
            detectedLanguage: null,
            new PolishSetup(
                new ScriptedPolishProvider("eg-one", (req, _) => Task.FromResult(Polished(req, "Check color please."))),
                UsesLocalRuntime: true,
                RuntimeResourceKind.Cpu,
                EgOneModelCatalog.FullId),
            deterministicContext: parakeetRequest,
            deterministicMetadata: parakeetDeterministic);
        Assert.True(parakeetOutcome.WasPolished);
        Assert.Contains("colour", parakeetOutcome.DisplayText, StringComparison.Ordinal);

        // 2. PolishOutputGuard question-flip refusal falls back without losing words and preserves cloud dispatch disclosure.
        var guardProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(Polished(req, "Yes, I will send the file right away.")));
        var guardProcessor = new FileTranscriptionPolishPostProcessor(
            new PolishExecutor(new AllowAllAdmission(), new NullPolishEffects(), () => []));
        var guardOutcome = await guardProcessor.PolishAsync(
            "Can you send the file right away?",
            detectedLanguage: "en",
            happySetup with { Provider = guardProvider });

        Assert.False(guardOutcome.WasPolished);
        Assert.Equal("Can you send the file right away?", guardOutcome.DisplayText);
        Assert.False(string.IsNullOrWhiteSpace(guardOutcome.FallbackReason));
        Assert.True(guardOutcome.UsedCloud);
        Assert.Equal("openai", guardOutcome.ProviderId);
        AssertNoTypographicDashes(guardOutcome.FallbackReason!);

        // 3. Partial timeout keeps chunk 1 polished and preserves chunk 2 deterministic wording including single \n breaks.
        var chunkCalls = 0;
        var multiParagraph =
            string.Join(' ', Enumerable.Range(1, 220).Select(i => $"alpha{i}")) +
            "\n\n" +
            string.Join(' ', Enumerable.Range(1, 110).Select(i => $"beta{i}")) +
            "\n" +
            string.Join(' ', Enumerable.Range(111, 110).Select(i => $"beta{i}"));
        var partialProvider = new ScriptedPolishProvider(
            "eg-one",
            async (req, ct) =>
            {
                var call = Interlocked.Increment(ref chunkCalls);
                if (call == 1)
                {
                    return Polished(req, req.Input.Text + " [polished]");
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return Polished(req, "unreachable");
            });
        var egOneMicro = new PolishSetup(partialProvider, UsesLocalRuntime: true, RuntimeResourceKind.Cpu, EgOneModelCatalog.MicroId);
        var partialProcessor = new FileTranscriptionPolishPostProcessor(
            new PolishExecutor(new AllowAllAdmission(), new NullPolishEffects(), () => []));
        var partialOutcome = await partialProcessor.PolishAsync(
            multiParagraph,
            detectedLanguage: "en",
            egOneMicro,
            perChunkTimeout: TimeSpan.FromMilliseconds(250));

        Assert.True(partialOutcome.WasPolished);
        Assert.Contains("[polished]", partialOutcome.DisplayText, StringComparison.Ordinal);
        Assert.Contains("beta110\nbeta111", partialOutcome.DisplayText, StringComparison.Ordinal);
        Assert.Contains("beta220", partialOutcome.DisplayText, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(partialOutcome.FallbackReason));
        AssertNoTypographicDashes(partialOutcome.FallbackReason!);

        // 4. Terminal setup and quota/plan errors short-circuit remaining cloud chunks immediately.
        var cloudMultiParagraph =
            string.Join(' ', Enumerable.Range(1, 300).Select(i => $"gamma{i}")) +
            "\n\n" +
            string.Join(' ', Enumerable.Range(1, 300).Select(i => $"delta{i}"));
        foreach (var terminalCode in new[]
        {
            AppErrorCode.PolishCredentialMissing,
            AppErrorCode.PolishQuotaExceeded,
            AppErrorCode.PolishRateLimited,
            AppErrorCode.PolishChatGptPlanLimitReached,
        })
        {
            var terminalProvider = new ScriptedPolishProvider(
                "openai",
                (req, _) => Task.FromResult(new PolishResult(
                    req.Input,
                    PolishAttemptStatus.Unavailable,
                    new AppError(terminalCode, AppErrorStage.CloudPolish, CanRetry: false))));
            var terminalOutcome = await partialProcessor.PolishAsync(
                cloudMultiParagraph,
                detectedLanguage: "en",
                new PolishSetup(terminalProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu, "gpt-5-mini"));

            Assert.False(terminalOutcome.WasPolished);
            Assert.Equal(1, terminalProvider.CallCount);
            Assert.Equal(cloudMultiParagraph, terminalOutcome.DisplayText);
            Assert.NotNull(terminalOutcome.FallbackReason);
            if (terminalCode == AppErrorCode.PolishCredentialMissing)
            {
                Assert.False(terminalOutcome.UsedCloud);
            }
            else
            {
                Assert.True(terminalOutcome.UsedCloud);
                Assert.Equal("openai", terminalOutcome.ProviderId);
            }
        }

        // 4b. Cloud dispatch disclosure callback still fires if caller cancels in-flight HTTP call.
        using var cancelCts = new CancellationTokenSource();
        var dispatchedCloud = false;
        var cancelCloudProvider = new ScriptedPolishProvider(
            "anthropic",
            async (req, ct) =>
            {
                cancelCts.Cancel();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return Polished(req, "unreachable");
            });
        await Assert.ThrowsAsync<TaskCanceledException>(() => partialProcessor.PolishAsync(
            "Cloud take cancelled mid-flight.",
            "en",
            new PolishSetup(cancelCloudProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu, "claude-haiku-4-5"),
            cancellationToken: cancelCts.Token,
            onRemoteDispatch: (_, _) => dispatchedCloud = true));
        Assert.True(dispatchedCloud);

        // 5. PolishAttemptStatus.Unchanged succeeds cleanly without triggering any false failure banner.
        var unchangedProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(new PolishResult(req.Input, PolishAttemptStatus.Unchanged)));
        var unchangedOutcome = await partialProcessor.PolishAsync(
            multiParagraph,
            detectedLanguage: "en",
            happySetup with { Provider = unchangedProvider });
        Assert.False(unchangedOutcome.WasPolished);
        Assert.Null(unchangedOutcome.FallbackReason);
        Assert.Equal(multiParagraph, unchangedOutcome.DisplayText);
        Assert.True(unchangedOutcome.UsedCloud);

        var mixedCalls = 0;
        var mixedUnchangedProvider = new ScriptedPolishProvider(
            "eg-one",
            (req, _) =>
            {
                var call = Interlocked.Increment(ref mixedCalls);
                return Task.FromResult(call == 1
                    ? new PolishResult(req.Input, PolishAttemptStatus.Unchanged)
                    : Polished(req, req.Input.Text + " [edited]"));
            });
        var mixedOutcome = await partialProcessor.PolishAsync(
            multiParagraph,
            detectedLanguage: "en",
            egOneMicro with { Provider = mixedUnchangedProvider });
        Assert.True(mixedOutcome.WasPolished);
        Assert.Null(mixedOutcome.FallbackReason);
        Assert.Contains("beta110\nbeta111", mixedOutcome.DisplayText, StringComparison.Ordinal);
        Assert.Contains("[edited]", mixedOutcome.DisplayText, StringComparison.Ordinal);

        // 6. Identical response suppresses WasPolished so Cleaned/Original tabs do not show duplicate text.
        var echoProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(Polished(req, req.Input.Text)));
        var echoOutcome = await partialProcessor.PolishAsync(
            "Keep this sentence intact.",
            detectedLanguage: "en",
            happySetup with { Provider = echoProvider });
        Assert.False(echoOutcome.WasPolished);
        Assert.Null(echoOutcome.FallbackReason);
        Assert.Equal("Keep this sentence intact.", echoOutcome.DisplayText);

        // 7. Null setup is an immediate no-op fallback.
        var nullSetupOutcome = await partialProcessor.PolishAsync("Keep this sentence intact.", "en", setup: null);
        Assert.False(nullSetupOutcome.WasPolished);
        Assert.Equal("Keep this sentence intact.", nullSetupOutcome.DisplayText);
    }

    [Fact]
    public async Task FileTranscriptionJobReportsPolishingProgressPreservesStopAndExportsBothSubtitleModes()
    {
        var seenProgress = new List<FileTranscriptionProgress>();
        var audioSamples = BuildTone(seconds: 6);
        var tokens = new[]
        {
            new TranscriptTokenTiming("hello", TimeSpan.Zero, TimeSpan.FromMilliseconds(1500)),
            new TranscriptTokenTiming("windows", TimeSpan.FromMilliseconds(1600), TimeSpan.FromMilliseconds(3200)),
            new TranscriptTokenTiming("team", TimeSpan.FromMilliseconds(3300), TimeSpan.FromMilliseconds(5000)),
        };

        var result = await FileTranscriptionJob.RunAsync(
            new SampleArraySource(audioSamples),
            new FileTranscriptionEnvironment(
                (audio, _) => Task.FromResult(new Transcript(audio.SessionId, "hello windows team", "parakeet", tokens, DetectedLanguage: "en")),
                (transcript, _) => Task.FromResult(transcript.Text + "."),
                (text, lang, _) => Task.FromResult(new FileTranscriptionPolishOutcome(
                    "Hello, Windows team!",
                    text,
                    WasPolished: true,
                    ProviderId: "eg-one",
                    ModelId: EgOneModelCatalog.FullId))),
            new SynchronousProgress(seenProgress.Add),
            CancellationToken.None);

        Assert.Equal(FileTranscriptionOutcome.Completed, result.Outcome);
        Assert.Contains(seenProgress, p => !p.IsPolishing);
        Assert.Contains(seenProgress, p => p.IsPolishing);
        Assert.True(seenProgress[^1].IsPolishing);

        Assert.True(result.WasPolished);
        Assert.Equal("Hello, Windows team!", result.Text);
        Assert.Equal("hello windows team.", result.UnpolishedText);
        Assert.Equal("eg-one", result.PolishProviderId);
        Assert.Equal(EgOneModelCatalog.FullId, result.PolishModelId);
        Assert.NotNull(result.TimingSidecar);
        Assert.Equal(TranscriptTimingSidecar.ComputeTextSha256(result.UnpolishedText!), result.TimingSidecar!.TextSha256);

        var cleanedSrt = SubtitleExporter.Export(
            result.UnpolishedText,
            result.Text,
            result.TimingSidecar,
            SubtitleTextMode.Cleaned,
            SubtitleFormat.Srt);
        Assert.True(cleanedSrt.Succeeded);
        var joinedCleanedCues = string.Join(' ', cleanedSrt.Value!.Cues.SelectMany(c => c.Lines));
        Assert.Contains("Hello,", joinedCleanedCues, StringComparison.Ordinal);
        Assert.Contains("Windows team!", joinedCleanedCues, StringComparison.Ordinal);

        var originalVtt = SubtitleExporter.Export(
            result.UnpolishedText,
            cleanedText: null,
            result.TimingSidecar,
            SubtitleTextMode.Original,
            SubtitleFormat.Vtt);
        Assert.True(originalVtt.Succeeded);
        var joinedOriginalCues = string.Join(' ', originalVtt.Value!.Cues.SelectMany(c => c.Lines));
        Assert.Contains("hello windows team.", joinedOriginalCues, StringComparison.Ordinal);

        // Caller cancellation during AI Polish still preserves deterministic finished text (#211).
        using var cancel = new CancellationTokenSource();
        var cancelledResult = await FileTranscriptionJob.RunAsync(
            new SampleArraySource(audioSamples),
            new FileTranscriptionEnvironment(
                (audio, _) => Task.FromResult(new Transcript(audio.SessionId, "hello windows team", "parakeet", tokens, DetectedLanguage: "en")),
                (transcript, _) => Task.FromResult(transcript.Text + "."),
                (_, _, ct) =>
                {
                    cancel.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new FileTranscriptionPolishOutcome("unreachable", "hello windows team.", false));
                }),
            progress: null,
            cancel.Token);

        Assert.Equal(FileTranscriptionOutcome.Completed, cancelledResult.Outcome);
        Assert.Equal("hello windows team.", cancelledResult.Text);
        Assert.Equal("hello windows team.", cancelledResult.UnpolishedText);
        Assert.False(cancelledResult.WasPolished);
    }

    [Fact]
    public async Task SessionPersistenceStoresPolishedAndOriginalTranscriptsWithSidecarAgainstOriginalText()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "history.db");
        var timingsDir = Path.Combine(_tempDir, "timings");
        var timingStore = new TranscriptTimingStore(timingsDir);
        using var sqliteStore = new SqliteHistoryStore(
            dbPath,
            recordingsDirectory: Path.Combine(_tempDir, "rec"),
            timingsDirectory: timingsDir);
        var persistence = new SessionPersistence(
            new NullRecoveryTextStore(),
            sqliteStore,
            NullAppLogger.Instance,
            TimeProvider.System,
            () => HistoryPreferences.Default,
            new NullPersistenceEffects());

        const string originalDeterministic = "we should ship file polish on friday";
        const string polishedDisplay = "We should ship file polish on Friday.";
        var sidecar = TranscriptTimingSidecarBuilder.BuildFromTokenTimings(
            originalDeterministic,
            [new TranscriptTokenTiming(originalDeterministic, TimeSpan.Zero, TimeSpan.FromSeconds(3))],
            3000)!;

        var entryId = await persistence.SaveHistoryAsync(
            new Transcript(DictationSessionId.Create(), "we should ship file polish on friday", "parakeet", DetectedLanguage: "en"),
            polishedDisplay,
            HistoryWriteIntent.FileTranscription(wasPolished: true),
            HistorySnippetMask.None,
            originalText: originalDeterministic,
            languageCode: "en",
            polishProviderId: "eg-one",
            polishModelId: EgOneModelCatalog.FullId,
            sourceFilePath: Path.Combine(_tempDir, "notes.wav"),
            timingSidecar: sidecar);

        Assert.NotNull(entryId);
        var saved = await sqliteStore.GetAsync(entryId!.Value);
        Assert.NotNull(saved);
        Assert.True(saved!.WasPolished);
        Assert.Equal(polishedDisplay, saved.Text);
        Assert.Equal(originalDeterministic, saved.OriginalText);
        Assert.Equal("eg-one", saved.PolishProviderId);
        Assert.Equal(EgOneModelCatalog.FullId, saved.PolishModelId);

        var loadedSidecar = await timingStore.LoadAsync(entryId.Value, saved.OriginalText!);
        Assert.NotNull(loadedSidecar);
        Assert.True(SubtitleExporter.Export(saved.OriginalText, saved.Text, loadedSidecar, SubtitleTextMode.Cleaned, SubtitleFormat.Srt).Succeeded);
        Assert.True(SubtitleExporter.Export(saved.OriginalText, null, loadedSidecar, SubtitleTextMode.Original, SubtitleFormat.Vtt).Succeeded);
    }

    [Fact]
    public void FileTranscriptionPolishPresentationCoversReadinessBannersAndUatMockModes()
    {
        var off = FileTranscriptionPolishPresentation.DescribeToggleState(
            new HistoryPolishReadiness(PolishProvider.None, "Off", IsEnabled: false, IsReady: false),
            userPreference: null);
        Assert.False(off.IsEnabled);
        Assert.False(off.IsChecked);
        AssertNoTypographicDashes(off.HelperText);

        var egOnePending = FileTranscriptionPolishPresentation.DescribeToggleState(
            new HistoryPolishReadiness(PolishProvider.EgOne, "EG-1 - Setup needed", IsEnabled: true, IsReady: false),
            userPreference: true);
        Assert.False(egOnePending.IsEnabled);
        Assert.False(egOnePending.IsChecked);
        Assert.Contains("AI Polish settings", egOnePending.HelperText, StringComparison.Ordinal);

        var ollamaInvalid = FileTranscriptionPolishPresentation.DescribeToggleState(
            new HistoryPolishReadiness(PolishProvider.Ollama, "Ollama - Check endpoint", IsEnabled: true, IsReady: false),
            userPreference: true);
        Assert.False(ollamaInvalid.IsEnabled);
        Assert.Contains("Ollama", ollamaInvalid.HelperText, StringComparison.Ordinal);

        var readyReadiness = new HistoryPolishReadiness(PolishProvider.EgOne, "EG-1", IsEnabled: true, IsReady: true);
        var defaultOn = FileTranscriptionPolishPresentation.DescribeToggleState(readyReadiness, userPreference: null);
        Assert.True(defaultOn.IsEnabled);
        Assert.True(defaultOn.IsChecked);
        Assert.False(defaultOn.IsCloudProvider);

        var userOptOut = FileTranscriptionPolishPresentation.DescribeToggleState(readyReadiness, userPreference: false);
        Assert.True(userOptOut.IsEnabled);
        Assert.False(userOptOut.IsChecked);

        // Cloud and hosted Ollama providers must remain opted-out by default and disclose destination cleanly.
        var openAiReady = new HistoryPolishReadiness(PolishProvider.OpenAI, "OpenAI", IsEnabled: true, IsReady: true);
        var cloudDefaultOff = FileTranscriptionPolishPresentation.DescribeToggleState(openAiReady, userPreference: null);
        Assert.True(cloudDefaultOff.IsEnabled);
        Assert.False(cloudDefaultOff.IsChecked);
        Assert.True(cloudDefaultOff.IsCloudProvider);
        Assert.Equal("OpenAI", cloudDefaultOff.DestinationLabel);
        Assert.Contains("Off by default", cloudDefaultOff.HelperText, StringComparison.Ordinal);
        Assert.Contains("OpenAI", cloudDefaultOff.HelperText, StringComparison.Ordinal);
        AssertNoTypographicDashes(cloudDefaultOff.HelperText);

        var cloudOptedIn = FileTranscriptionPolishPresentation.DescribeToggleState(openAiReady, userPreference: true);
        Assert.True(cloudOptedIn.IsChecked);
        Assert.True(cloudOptedIn.IsCloudProvider);

        var hostedOllamaReady = new HistoryPolishReadiness(PolishProvider.Ollama, "Ollama", IsEnabled: true, IsReady: true);
        var hostedOllamaOff = FileTranscriptionPolishPresentation.DescribeToggleState(hostedOllamaReady, userPreference: null, isOllamaHosted: true);
        Assert.False(hostedOllamaOff.IsChecked);
        Assert.True(hostedOllamaOff.IsCloudProvider);
        Assert.Contains("Ollama's servers", hostedOllamaOff.HelperText, StringComparison.Ordinal);

        var localOllamaOn = FileTranscriptionPolishPresentation.DescribeToggleState(hostedOllamaReady, userPreference: null, isOllamaHosted: false);
        Assert.True(localOllamaOn.IsChecked);
        Assert.False(localOllamaOn.IsCloudProvider);

        var localPrivacy = FileTranscriptionPolishPresentation.DescribePrivacyNotice(defaultOn, resultUsedCloud: false);
        Assert.True(localPrivacy.IsLocalOnly);
        Assert.Equal("Secure. Private. Local.", localPrivacy.Title);
        Assert.Contains("stay on this PC", localPrivacy.Body, StringComparison.Ordinal);

        var optedInPrivacy = FileTranscriptionPolishPresentation.DescribePrivacyNotice(cloudOptedIn, resultUsedCloud: false);
        Assert.False(optedInPrivacy.IsLocalOnly);
        Assert.DoesNotContain("text both stay on this PC", optedInPrivacy.Body, StringComparison.Ordinal);
        Assert.Contains("OpenAI", optedInPrivacy.Body, StringComparison.Ordinal);

        var cloudResultPrivacy = FileTranscriptionPolishPresentation.DescribePrivacyNotice(off, resultUsedCloud: true, resultCloudProviderId: "anthropic");
        Assert.False(cloudResultPrivacy.IsLocalOnly);
        Assert.DoesNotContain("text both stay on this PC", cloudResultPrivacy.Body, StringComparison.Ordinal);
        Assert.Contains("Anthropic", cloudResultPrivacy.Body, StringComparison.Ordinal);

        var mockToggle = FileTranscriptionPolishPresentation.DescribeToggleState(
            new HistoryPolishReadiness(PolishProvider.None, "Off", IsEnabled: false, IsReady: false),
            userPreference: null,
            isMockMode: true);
        Assert.True(mockToggle.IsEnabled);
        Assert.True(mockToggle.IsChecked);

        Assert.False(FileTranscriptionPolishPresentation.HasAlternateOriginalView(false, "a", "b"));
        Assert.False(FileTranscriptionPolishPresentation.HasAlternateOriginalView(true, "Same.", "Same."));
        Assert.True(FileTranscriptionPolishPresentation.HasAlternateOriginalView(true, "Cleaned.", "raw"));

        var cleanedBanner = FileTranscriptionPolishPresentation.DescribeResultBanner(
            true,
            "Cleaned.",
            "raw",
            FileTranscriptionResultViewMode.Cleaned,
            fallbackReason: null);
        Assert.True(cleanedBanner.ShowViewTabs);
        Assert.True(cleanedBanner.IsSuccessChip);
        Assert.Equal("Cleaned with AI Polish", cleanedBanner.StatusChipText);
        Assert.False(cleanedBanner.ShowFallbackBanner);

        var originalBanner = FileTranscriptionPolishPresentation.DescribeResultBanner(
            true,
            "Cleaned.",
            "raw",
            FileTranscriptionResultViewMode.Original,
            fallbackReason: null);
        Assert.True(originalBanner.ShowViewTabs);
        Assert.False(originalBanner.IsSuccessChip);
        Assert.Equal("Viewing original transcript", originalBanner.StatusChipText);

        var fallbackBanner = FileTranscriptionPolishPresentation.DescribeResultBanner(
            false,
            "raw",
            "raw",
            FileTranscriptionResultViewMode.Cleaned,
            "AI Polish could not run, so your original transcript was kept.");
        Assert.False(fallbackBanner.ShowViewTabs);
        Assert.True(fallbackBanner.ShowFallbackBanner);
        AssertNoTypographicDashes(fallbackBanner.FallbackMessage!);

        Assert.Null(FileTranscriptionPolishPresentation.TryCreateUatMock(null));
        Assert.Null(FileTranscriptionPolishPresentation.TryCreateUatMock("   "));
        Assert.Null(FileTranscriptionPolishPresentation.TryCreateUatMock("bogus"));

        var stagedMock = FileTranscriptionPolishPresentation.TryCreateUatMock("staged");
        Assert.NotNull(stagedMock);
        Assert.True(stagedMock!.ShowStagedViewOnly);

        var resultMock = FileTranscriptionPolishPresentation.TryCreateUatMock("1");
        Assert.NotNull(resultMock);
        Assert.False(resultMock!.ShowStagedViewOnly);
        Assert.True(resultMock.WasPolished);
        Assert.True(SubtitleExporter.GetImportCapabilities(resultMock.OriginalText, resultMock.CleanedText, resultMock.TimingSidecar, SubtitleTextMode.Cleaned).CanExport);
        Assert.True(SubtitleExporter.GetImportCapabilities(resultMock.OriginalText, null, resultMock.TimingSidecar, SubtitleTextMode.Original).CanExport);

        var fallbackMock = FileTranscriptionPolishPresentation.TryCreateUatMock("fallback");
        Assert.NotNull(fallbackMock);
        Assert.False(fallbackMock!.WasPolished);
        Assert.False(string.IsNullOrWhiteSpace(fallbackMock.FallbackReason));
        AssertNoTypographicDashes(fallbackMock.FallbackReason!);

        // Structured consent binding blocks unapproved cloud/hosted Ollama flips, model swaps, and provider drift.
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            FileTranscriptionPolishConsent.Disabled,
            PolishProvider.EgOne,
            EgOneModelCatalog.FullId,
            setupUsesLocalRuntime: true));
        Assert.True(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: false, PolishProvider.EgOne, EgOneModelCatalog.FullId),
            PolishProvider.EgOne,
            EgOneModelCatalog.FullId,
            setupUsesLocalRuntime: true));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: false, PolishProvider.Ollama, "qwen2.5:3b"),
            PolishProvider.Ollama,
            "qwen2.5:3b",
            setupUsesLocalRuntime: false));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: true, PolishProvider.Ollama, "deepseek-v3"),
            PolishProvider.Ollama,
            "other-remote-model",
            setupUsesLocalRuntime: false));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: true, PolishProvider.OpenAI, "gpt-5-mini"),
            PolishProvider.Anthropic,
            "claude-haiku-4-5",
            setupUsesLocalRuntime: false));
        Assert.True(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: true, PolishProvider.OpenAI, "gpt-5-mini"),
            PolishProvider.OpenAI,
            "gpt-5-mini",
            setupUsesLocalRuntime: false));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: true, PolishProvider.OpenAI, "gpt-5-mini"),
            PolishProvider.OpenAI,
            "gpt-5",
            setupUsesLocalRuntime: false));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: false, PolishProvider.EgOne, EgOneModelCatalog.FullId),
            PolishProvider.EgOne,
            EgOneModelCatalog.MiniId,
            setupUsesLocalRuntime: true));
        Assert.False(FileTranscriptionPolishPresentation.IsConsentAuthorizedForSetup(
            new FileTranscriptionPolishConsent(Enabled: true, AllowCloud: true, PolishProvider.Ollama, "qwen2.5:3b"),
            PolishProvider.Ollama,
            "qwen2.5:3b",
            setupUsesLocalRuntime: true));
    }

    [Fact]
    public void TranscribeFileSaveGuardTracksPolishedHistoryPresenceAndDeletion()
    {
        var guard = new FileTranscriptionSaveGuard();
        var historyId = Guid.NewGuid();
        guard.RecordResult(
            isCompleted: true,
            isCancelled: false,
            displayedText: "Cleaned text.",
            savedHistoryEntryId: historyId,
            rawTranscriptText: "Cleaned text.",
            cleanedVersionSaved: true);
        Assert.True(guard.IsSavedToHistory);
        Assert.Equal(FileTranscriptionSaveGuard.ReadyHeading, guard.DoneHeading);
        Assert.Null(guard.HistorySaveNotice);

        guard.UpdateHistoryPresence(null);
        Assert.True(guard.HasUnsavedDocument);
        Assert.Equal(FileTranscriptionSaveGuard.DeletedRowNotice, guard.HistorySaveNotice);

        var rawSavedGuard = new FileTranscriptionSaveGuard();
        rawSavedGuard.RecordResult(
            isCompleted: true,
            isCancelled: false,
            displayedText: "Cleaned text.",
            savedHistoryEntryId: historyId,
            rawTranscriptText: "raw text",
            cleanedVersionSaved: false);
        Assert.True(rawSavedGuard.RawIsSavedToHistory);
        Assert.False(rawSavedGuard.IsSavedToHistory);
        Assert.Equal(FileTranscriptionSaveGuard.ReadyHeading, rawSavedGuard.DoneHeading);
        Assert.Equal(FileTranscriptionSaveGuard.OnlyOriginalSavedNotice, rawSavedGuard.HistorySaveNotice);
        Assert.Equal(FileTranscriptionSaveGuard.CleanedVersionUnsavedWarning, rawSavedGuard.DiscardWarning);
    }

    [Fact]
    public void TranscribeFilePolishXamlAndAppWiringRespectTokensContractsAndLineCeilings()
    {
        var root = FindRepositoryRoot();
        var doc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var xamlNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var byName = doc.Descendants()
            .Where(el => el.Attribute(xamlNs + "Name") is not null)
            .ToDictionary(el => (string)el.Attribute(xamlNs + "Name")!, StringComparer.Ordinal);

        string[] requiredNames =
        [
            "TranscribeFilePolishCard",
            "TranscribeFileCleanWithPolishLabel",
            "TranscribeFileCleanWithPolishHelperText",
            "TranscribeFileCleanWithPolishToggle",
            "TranscribeFileResultViewControls",
            "TranscribeFileResultCleanedTab",
            "TranscribeFileResultOriginalTab",
            "TranscribeFilePolishStatusChip",
            "TranscribeFilePolishStatusText",
            "TranscribeFilePolishNoticeBanner",
            "TranscribeFilePolishNoticeText",
            "TranscribeFilePrivacyBanner",
            "TranscribeFilePrivacyIcon",
            "TranscribeFilePrivacyTitleText",
            "TranscribeFilePrivacyBodyText",
        ];
        foreach (var name in requiredNames)
        {
            Assert.True(byName.ContainsKey(name), $"Missing SettingsPageView.xaml x:Name='{name}'.");
        }

        // Toggle card sits outside TranscribeFileStagedPanel so Choose a file / Drop cannot bypass cloud opt-in.
        var stagedPanel = byName["TranscribeFileStagedPanel"];
        Assert.DoesNotContain(stagedPanel.Descendants(), el => (string?)el.Attribute(xamlNs + "Name") == "TranscribeFilePolishCard");

        var toggle = byName["TranscribeFileCleanWithPolishToggle"];
        Assert.Equal("ToggleSwitch", toggle.Name.LocalName);
        Assert.Contains("TranscribeFileCleanWithPolishLabel", (string?)toggle.Attribute("AutomationProperties.LabeledBy") ?? string.Empty, StringComparison.Ordinal);
        Assert.Null(toggle.Attribute("Header"));
        Assert.Null(toggle.Attribute("AutomationProperties.Name"));

        var label = byName["TranscribeFileCleanWithPolishLabel"];
        Assert.Equal("Raw", (string?)label.Attribute("AutomationProperties.AccessibilityView"));

        var transcribeFileCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.TranscribeFile.cs"));
        Assert.Contains("TranscribeFileCleanWithPolishToggle_Toggled", transcribeFileCs, StringComparison.Ordinal);
        Assert.Contains("TranscribeFileResultCleanedTab_Click", transcribeFileCs, StringComparison.Ordinal);
        Assert.Contains("TranscribeFileResultOriginalTab_Click", transcribeFileCs, StringComparison.Ordinal);
        Assert.Contains("ApplyTranscribeFilePolishUatMock", transcribeFileCs, StringComparison.Ordinal);
        Assert.Contains("GetCurrentSubtitleTarget", transcribeFileCs, StringComparison.Ordinal);
        Assert.True(transcribeFileCs.Split('\n').Length < 950, "MainWindow.TranscribeFile.cs must stay under 950 lines.");

        var pagesCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Pages.cs"));
        Assert.Contains("UpdateTranscribeFilePolishToggleUi()", pagesCs, StringComparison.Ordinal);
        Assert.True(pagesCs.Split('\n').Length < 950, "MainWindow.Pages.cs must stay under 950 lines.");

        var appDiagnosticsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.DiagnosticsAndUat.cs"));
        Assert.Contains("ENVIOUSWISPR_UAT_FILE_POLISH_MOCK", appDiagnosticsCs, StringComparison.Ordinal);

        // The file page's run is App.Transcription.cs; the job it shares with every file run is App.FileRun.cs.
        var appTranscriptionCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.Transcription.cs")) +
            File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.FileRun.cs"));
        Assert.Contains("FileTranscriptionPolishPostProcessor", appTranscriptionCs, StringComparison.Ordinal);
        Assert.Contains("polishConsent", appTranscriptionCs, StringComparison.Ordinal);
        Assert.Contains("IsConsentAuthorizedForSetup", appTranscriptionCs, StringComparison.Ordinal);
        Assert.Contains("HistoryWriteIntent.FileTranscription(", appTranscriptionCs, StringComparison.Ordinal);

        string[] wave8AFiles =
        [
            Path.Combine(root, "src", "Production", "EnviousWispr.Pipeline", "FileTranscriptionPolishPostProcessor.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "FileTranscriptionPolishPresentation.cs"),
        ];
        foreach (var filePath in wave8AFiles)
        {
            AssertNoTypographicDashes(File.ReadAllText(filePath));
        }
    }

    private static PolishResult Polished(PolishRequest request, string output) =>
        new(new ProcessedText(request.Input.SessionId, output), PolishAttemptStatus.Polished);

    private static void AssertNoTypographicDashes(string text)
    {
        Assert.DoesNotContain("\u2014", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2013", text, StringComparison.Ordinal);
    }

    private static float[] BuildTone(double seconds)
    {
        const int sampleRate = AudioPieceCutter.SampleRate;
        var count = (int)(seconds * sampleRate);
        var samples = new float[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = 0.25f * MathF.Sin(i * 0.05f);
        }

        return samples;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Production", "EnviousWispr.App", "MainWindow.xaml")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private sealed class ScriptedPolishProvider(
        string providerId,
        Func<PolishRequest, CancellationToken, Task<PolishResult>> respond) : IPolishProvider
    {
        private int _callCount;

        public string ProviderId => providerId;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            return respond(request, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AllowAllAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(Succeeded: true, new NoopLease()));

        private sealed class NoopLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NullPolishEffects : IPolishAttemptEffects
    {
        public void RecordPolishStarted(string providerId)
        {
        }

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds)
        {
        }
    }

    private sealed class SampleArraySource(float[] samples) : IAudioSampleSource
    {
        private int _position;

        public TimeSpan? Duration { get; } = TimeSpan.FromSeconds(samples.Length / (double)AudioPieceCutter.SampleRate);

        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, samples.Length - _position);
            samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class SynchronousProgress(Action<FileTranscriptionProgress> report) : IProgress<FileTranscriptionProgress>
    {
        public void Report(FileTranscriptionProgress value) => report(value);
    }

    private sealed class NullAppLogger : IAppLogger
    {
        public static NullAppLogger Instance { get; } = new();

        public void Write(AppLogEntry entry)
        {
        }
    }

    private sealed class NullRecoveryTextStore : IRecoveryTextStore
    {
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing));

        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class NullPersistenceEffects : ISessionPersistenceEffects
    {
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered)
        {
        }

        public void ClearRecoveredText()
        {
        }

        public void NotifyHistoryChanged()
        {
        }
    }
}
