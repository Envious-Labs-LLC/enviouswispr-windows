using System.Buffers.Binary;
using System.Text.Json;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave5BEnviousMeetPhase1Tests
{
    [Fact]
    public async Task SettingsSchemaV35MigratesCleanlyToV36AndValidatorAcceptsMeetingPreferences()
    {
        Assert.Equal(36, AppSettings.CurrentSchemaVersion);
        Assert.Equal(29, PortableProfile.CurrentSchemaVersion);
        Assert.False(MeetingPreferences.Default.PauseDictationDuringMeetings);
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);
        Assert.Equal(MeetingPreferences.Default, UserPreferences.Default.EffectiveMeetings);

        await WithTempDirAsync(async dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var v35 = JsonSerializer.Serialize(AppSettings.Default with { SchemaVersion = 35 }, JsonSettingsStore.SerializerOptions);
            await File.WriteAllTextAsync(path, v35);

            var store = new JsonSettingsStore(path);
            var migrated = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(35, migrated.SourceSchemaVersion);
            Assert.Equal(36, migrated.Settings.SchemaVersion);
            Assert.Equal(MeetingPreferences.Default, migrated.Settings.Preferences.EffectiveMeetings);

            var withMeetings = migrated.Settings with
            {
                Preferences = migrated.Settings.Preferences with
                {
                    Meetings = new MeetingPreferences(
                        PolishProvider.OpenAI,
                        "gpt-4o",
                        PauseDictationDuringMeetings: true,
                        SummaryUserName: "Alex",
                        SummaryUserContext: "Staff Engineer at Contoso",
                        ShowOnboardingIntro: false),
                },
            };

            Assert.Null(AppSettingsValidator.Validate(withMeetings, AppErrorStage.SettingsSave));
            await store.SaveAsync(withMeetings);
            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.True(reloaded.Settings.Preferences.EffectiveMeetings.PauseDictationDuringMeetings);
            Assert.Equal(PolishProvider.OpenAI, reloaded.Settings.Preferences.EffectiveMeetings.SummaryProvider);
            Assert.Equal("Alex", reloaded.Settings.Preferences.EffectiveMeetings.SummaryUserName);
            Assert.Equal("Staff Engineer at Contoso", reloaded.Settings.Preferences.EffectiveMeetings.SummaryUserContext);

            var invalid = withMeetings with
            {
                Preferences = withMeetings.Preferences with
                {
                    Meetings = withMeetings.Preferences.EffectiveMeetings with
                    {
                        SummaryUserName = new string('a', 200),
                    },
                },
            };
            Assert.NotNull(AppSettingsValidator.Validate(invalid, AppErrorStage.SettingsSave));
        });
    }

    [Fact]
    public async Task SettingsPresenterSaveGeneralPreservesExistingMeetingPreferences()
    {
        await WithTempDirAsync(async dir =>
        {
            var store = new JsonSettingsStore(Path.Combine(dir, "settings.json"));
            var initialMeetings = new MeetingPreferences(
                PolishProvider.Anthropic,
                "claude-sonnet-4-5",
                PauseDictationDuringMeetings: true,
                SummaryUserName: "Jordan",
                SummaryUserContext: "PM",
                ShowOnboardingIntro: false);
            var seeded = AppSettings.Default with
            {
                Preferences = UserPreferences.Default with { Meetings = initialMeetings },
            };
            await store.SaveAsync(seeded);
            using var writer = new SerialSettingsWriter(store);
            await writer.InitializeAsync();
            var presenter = new SettingsPresenter(writer);

            var outcome = await presenter.SaveGeneralAsync(new GeneralSettingsInput(
                RecordingShortcut: "Ctrl+Win",
                CancelShortcut: "Escape",
                QuickAddShortcut: "Ctrl+Alt+W",
                FinalEngineIndex: 0,
                WordCorrection: true,
                FillerRemoval: true,
                EmojiFormatter: true,
                SpokenPunctuation: false,
                WhisperLanguage: LanguageCatalog.AutomaticCode,
                EnglishSpellingIndex: 0,
                RecordingModeIndex: 0,
                EscapeRecovery: false,
                AutoStop: false,
                AutoStopSeconds: 2.0,
                PolishProviderIndex: 0,
                PolishModel: null,
                OllamaEndpoint: null,
                HistoryEnabled: true,
                HistoryRetentionDays: 30,
                ThemeIndex: 0,
                LivePreview: false,
                OverlayPositionIndex: 0,
                LevelRailPill: false,
                PlayRecordingSounds: true,
                RecordingSoundPairing: RecordingSoundPairing.WhisperTick,
                CopyInsteadOfPaste: false));

            Assert.Equal(GeneralSaveStatus.Saved, outcome.Status);
            Assert.Equal(initialMeetings, writer.Current.Preferences.EffectiveMeetings);
        });
    }

    [Fact]
    public async Task WasapiMeetingRecorderWritesAtomicSegmentsSupportsLoopbackFallbackAndMixesWav()
    {
        await WithTempDirAsync(async dir =>
        {
            var meetingId = Guid.NewGuid();
            var meetingDir = Path.Combine(dir, meetingId.ToString("D"));
            var factory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(factory, TimeProvider.System);

            await using var session = await recorder.StartAsync(
                new MeetingStartOptions(meetingId, meetingDir, PreferredMicrophoneId: null, CaptureSystemAudio: true));
            Assert.Equal(MeetingTrackStatus.Captured, session.MicStatus);
            Assert.Equal(MeetingTrackStatus.Captured, session.SystemStatus);
            Assert.False(session.UsedMicOnlyFallback);

            factory.Mic!.EmitTone(16_000, amplitude: 0.4f);
            factory.System!.EmitTone(16_000, amplitude: 0.3f);

            var stop = await session.StopAsync();
            Assert.Single(stop.MicSegments);
            Assert.Single(stop.SystemSegments);
            Assert.Empty(Directory.GetFiles(meetingDir, "*.partial"));
            Assert.True(File.Exists(Path.Combine(meetingDir, stop.MicSegments[0].FileName)));
            Assert.True(File.Exists(Path.Combine(meetingDir, stop.SystemSegments[0].FileName)));

            var mixPath = Path.Combine(meetingDir, "export-mix.wav");
            var mixed = await recorder.TryMixAudioToWavAsync(meetingDir, stop.MicSegments, stop.SystemSegments, mixPath);
            Assert.True(mixed);
            var mixedSamples = MeetingWaveMixer.ReadMono16KhzWav(mixPath);
            Assert.NotNull(mixedSamples);
            Assert.Equal(16_000, mixedSamples!.Length);
            Assert.True(mixedSamples.Max(Math.Abs) > 0.5f);

            // Verify graceful mic-only fallback when loopback throws on open.
            var fallbackDir = Path.Combine(dir, "fallback");
            var failingLoopbackFactory = new FakeTrackCaptureFactory(throwOnLoopbackCreate: true);
            var fallbackRecorder = new WasapiMeetingRecorder(failingLoopbackFactory, TimeProvider.System);
            await using var fallbackSession = await fallbackRecorder.StartAsync(
                new MeetingStartOptions(Guid.NewGuid(), fallbackDir, null, CaptureSystemAudio: true));
            Assert.Equal(MeetingTrackStatus.Captured, fallbackSession.MicStatus);
            Assert.Equal(MeetingTrackStatus.Failed, fallbackSession.SystemStatus);
            Assert.True(fallbackSession.UsedMicOnlyFallback);

            failingLoopbackFactory.Mic!.EmitTone(8_000, amplitude: 0.25f);
            var fallbackStop = await fallbackSession.StopAsync();
            Assert.True(fallbackStop.UsedMicOnlyFallback);
            Assert.Single(fallbackStop.MicSegments);
            Assert.Empty(fallbackStop.SystemSegments);
        });
    }

    [Fact]
    public async Task MeetingStoreRepairsOrphanedPartialWavsProtectsNotesAndSummaryAndDeletesAudioCleanly()
    {
        await WithTempDirAsync(async dir =>
        {
            var meetingsRoot = Path.Combine(dir, "Meetings");
            using var store = new MeetingStore(meetingsRoot);
            var meetingId = Guid.NewGuid();
            var historyId = Guid.NewGuid();
            var record = MeetingRecord.CreateNew(meetingId, historyId, DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet, "Kickoff")
                with
                {
                    MicStatus = MeetingTrackStatus.Captured,
                };
            await store.SaveRecordAsync(record);

            var notesRev1 = await store.SaveNotesAsync(meetingId, "Action item 1");
            Assert.Equal(1, notesRev1);
            await store.SaveSummaryAsync(meetingId, "## Overview\nDone.");

            // Simulate a crash leaving an unsealed .wav.partial behind.
            var meetingDir = store.GetMeetingDirectory(meetingId);
            var partialFile = Path.Combine(
                meetingDir,
                MeetingAudioFormat.FormatSegmentFileName(MeetingTrackKind.Microphone, 1, 0, partial: true));
            WriteUnfinalizedPartialWav(partialFile, sampleCount: 16_000);

            var recovered = await store.RecoverInterruptedOnLaunchAsync(DateTimeOffset.UtcNow);
            Assert.Single(recovered);
            Assert.True(recovered[0].WasInterrupted);
            Assert.Equal(MeetingLifecycleState.Queued, recovered[0].State);
            Assert.Single(recovered[0].MicSegments);
            Assert.Equal(16_000, recovered[0].MicSegments[0].FrameCount);
            Assert.Empty(Directory.GetFiles(meetingDir, "*.partial"));

            var repairedSamples = MeetingWaveMixer.ReadMono16KhzWav(
                Path.Combine(meetingDir, recovered[0].MicSegments[0].FileName));
            Assert.NotNull(repairedSamples);
            Assert.Equal(16_000, repairedSamples!.Length);

            // DeleteAudio removes WAV files while keeping meeting.json, notes, and summary intact.
            await store.DeleteAudioAsync(meetingId);
            var afterAudioDelete = await store.TryGetAsync(meetingId);
            Assert.NotNull(afterAudioDelete);
            Assert.False(afterAudioDelete!.AudioKept);
            Assert.Empty(Directory.GetFiles(meetingDir, "*.wav"));
            Assert.Equal("Action item 1", await store.LoadNotesAsync(meetingId));
            Assert.Equal("## Overview\nDone.", await store.LoadSummaryAsync(meetingId));
        });
    }

    [Fact]
    public async Task SqliteHistoryStoreFiltersMeetingsSeparatelyFromDictationsAndFiles()
    {
        await WithTempDirAsync(async dir =>
        {
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            var now = DateTimeOffset.UtcNow;

            var dictation = DictationHistoryEntry.Create(now.AddMinutes(-3), "Regular dictation", "parakeet", false, true);
            var file = DictationHistoryEntry.Create(now.AddMinutes(-2), "Transcribed audio file", "parakeet", false, true, sourceFilePath: @"C:\audio.wav");
            var meetingId = Guid.NewGuid();
            var meeting = DictationHistoryEntry.Create(now.AddMinutes(-1), "[00:00] You: Let's ship.", "Parakeet", false, false, targetAppName: "Sprint Sync", meetingId: meetingId);

            await historyStore.AddAsync(dictation, 30, now);
            await historyStore.AddAsync(file, 30, now);
            await historyStore.AddAsync(meeting, 30, now);

            var meetingPage = await historyStore.QueryPageAsync(new HistoryPageQuery(30, now, 20, "", HistoryEntryKindFilter.Meeting));
            Assert.Single(meetingPage.Entries);
            Assert.Equal(meeting.Id, meetingPage.Entries[0].Id);
            Assert.Equal(meetingId, meetingPage.Entries[0].MeetingId);

            var dictationPage = await historyStore.QueryPageAsync(new HistoryPageQuery(30, now, 20, "", HistoryEntryKindFilter.Dictation));
            Assert.Single(dictationPage.Entries);
            Assert.Equal(dictation.Id, dictationPage.Entries[0].Id);

            var filePage = await historyStore.QueryPageAsync(new HistoryPageQuery(30, now, 20, "", HistoryEntryKindFilter.TranscribeFile));
            Assert.Single(filePage.Entries);
            Assert.Equal(file.Id, filePage.Entries[0].Id);

            // Presentation Filter() mirrors the same split cleanly.
            DictationHistoryEntry[] allEntries = [dictation, file, meeting];
            Assert.Equal([meeting.Id], HistoryPresenter.Filter(allEntries, "", HistoryKindFilter.Meeting).Select(e => e.Id).ToArray());
            Assert.Equal([dictation.Id], HistoryPresenter.Filter(allEntries, "", HistoryKindFilter.Dictation).Select(e => e.Id).ToArray());
            Assert.Equal([file.Id], HistoryPresenter.Filter(allEntries, "", HistoryKindFilter.TranscribeFile).Select(e => e.Id).ToArray());
        });
    }

    [Fact]
    public async Task MeetingCoordinatorTranscribesYieldsToDictationAppliesCustomWordsAndSupportsTranscribeAgain()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var dictationActive = false;
            var customWords = new List<CustomWordEntry> { new("wispr", "EnviousWispr") };
            var fakeEngine = new FakeMeetingTranscriptionEngine();

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => fakeEngine,
                () => FinalAsrEngine.Parakeet,
                () => null,
                () => customWords,
                MeetingWaveMixer.ReadMono16KhzWav,
                () => dictationActive,
                () => arbiter.CurrentBackgroundToken,
                () => 30));
            coordinator.DictationYieldPollDelayMs = 15;

            var start = await coordinator.StartMeetingAsync("Design Review");
            Assert.True(start.Succeeded);
            Assert.True(coordinator.IsRecording);

            // Emit audible audio (> silent RMS threshold) on both mic and system tracks.
            captureFactory.Mic!.EmitTone(16_000, amplitude: 0.35f);
            captureFactory.System!.EmitTone(16_000, amplitude: 0.30f);

            // Hold dictation active during initial stop so Final Pass must yield until idle.
            dictationActive = true;
            var stop = await coordinator.StopMeetingAsync();
            Assert.True(stop.Succeeded);
            Assert.False(coordinator.IsRecording);
            await Task.Delay(50);
            Assert.Equal(0, fakeEngine.CallCount);

            // Release dictation; Final Pass runs, applies Custom Words, and saves History entry.
            dictationActive = false;
            await coordinator.WaitForIdleAsync();
            Assert.True(fakeEngine.CallCount >= 2);

            var ready = await store.TryGetAsync(start.Record!.Id);
            Assert.NotNull(ready);
            Assert.Equal(MeetingLifecycleState.Ready, ready!.State);
            Assert.Contains("EnviousWispr", ready.TranscriptText, StringComparison.Ordinal);

            var linkedHistory = await historyStore.GetAsync(ready.HistoryEntryId);
            Assert.NotNull(linkedHistory);
            Assert.Equal(ready.Id, linkedHistory!.MeetingId);
            Assert.Contains("EnviousWispr", linkedHistory.Text, StringComparison.Ordinal);

            // Update Custom Words and run Transcribe again.
            customWords.Add(new("review", "Audit"));
            Assert.True(await coordinator.TranscribeAgainAsync(ready.Id));
            await coordinator.WaitForIdleAsync();
            var retranscribed = await store.TryGetAsync(ready.Id);
            Assert.Contains("Audit", retranscribed!.TranscriptText, StringComparison.Ordinal);

            // Delete audio disables Transcribe again, while DeleteMeeting removes linked History.
            Assert.True(await coordinator.DeleteAudioAsync(ready.Id));
            Assert.False(await coordinator.TranscribeAgainAsync(ready.Id));
            Assert.True(await coordinator.DeleteMeetingAsync(ready.Id));
            Assert.Null(await store.TryGetAsync(ready.Id));
            Assert.Null(await historyStore.GetAsync(ready.HistoryEntryId));
        });
    }

    [Fact]
    public async Task MeetingSummaryServiceHandlesEmptyAboutYouCompareAndErrors()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var prefs = new MeetingPreferences(
                PolishProvider.OpenAI,
                "gpt-4o",
                PauseDictationDuringMeetings: false,
                SummaryUserName: "Taylor",
                SummaryUserContext: "Lead Designer");

            var provider = new FakePromptCompletionProvider();
            var service = new MeetingSummaryService(store, () => prefs, _ => provider);

            var emptyId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(emptyId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { State = MeetingLifecycleState.Ready, TranscriptText = string.Empty });

            var emptyResult = await service.GenerateSummaryAsync(emptyId);
            Assert.False(emptyResult.Succeeded);
            Assert.Equal(MeetingSummaryFailureReason.EmptyTranscript, emptyResult.FailureReason);
            Assert.Equal(MeetingSummaryCopy.NothingToSummarize, MeetingSummaryCopy.FailureMessage(emptyResult));
            Assert.Empty(provider.Calls);

            // First summary saves directly and sets title if untitled.
            var meetingId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(meetingId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { State = MeetingLifecycleState.Ready, TranscriptText = "[00:00] You: Let's launch Tuesday." });
            await store.SaveNotesAsync(meetingId, "Confirm launch time.");
            provider.NextResult = new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                "Title: Tuesday Launch Sync\n\n## Overview\nAgreed to launch Tuesday.");

            var first = await service.GenerateSummaryAsync(meetingId);
            Assert.True(first.Succeeded);
            Assert.False(first.RequiresCompareConfirmation);
            Assert.Equal("Tuesday Launch Sync", first.SuggestedTitle);
            Assert.Contains("Taylor", provider.Calls[0].UserMessage, StringComparison.Ordinal);
            Assert.Contains("Lead Designer", provider.Calls[0].UserMessage, StringComparison.Ordinal);
            Assert.Equal("## Overview\nAgreed to launch Tuesday.", await store.LoadSummaryAsync(meetingId));
            Assert.Equal("Tuesday Launch Sync", (await store.TryGetAsync(meetingId))!.Title);

            // Second summary triggers Compare mode without overwriting summary.md until KeepNew.
            provider.NextResult = new PromptCompletionResult(
                PromptCompletionStatus.Succeeded,
                "Title: Updated Sync\n\n## Overview\nMoved launch to Wednesday.");
            var second = await service.GenerateSummaryAsync(meetingId);
            Assert.True(second.Succeeded);
            Assert.True(second.RequiresCompareConfirmation);
            Assert.Equal("## Overview\nAgreed to launch Tuesday.", await store.LoadSummaryAsync(meetingId));
            var candidate = await store.LoadSummaryCandidateAsync(meetingId);
            Assert.NotNull(candidate);
            Assert.Equal("## Overview\nMoved launch to Wednesday.", candidate!.ProposedSummary);

            await service.AcceptCandidateAsync(meetingId);
            Assert.Equal("## Overview\nMoved launch to Wednesday.", await store.LoadSummaryAsync(meetingId));
            Assert.Null(await store.LoadSummaryCandidateAsync(meetingId));

            // Truncated error surfaces cleanly.
            provider.NextResult = new PromptCompletionResult(PromptCompletionStatus.OutputTruncated);
            var truncated = await service.GenerateSummaryAsync(meetingId);
            Assert.False(truncated.Succeeded);
            Assert.Equal(MeetingSummaryFailureReason.OutputTruncated, truncated.FailureReason);
        });
    }

    [Fact]
    public async Task MeetingExportServiceExportsMixedWavSrtVttAndMarkdown()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var recorder = new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System);
            var exporter = new MeetingExportService(store, recorder);

            var meetingId = Guid.NewGuid();
            MeetingTranscriptTurn[] turns =
            [
                new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.Microphone, 0, 2_000, "Hello everyone on the call."),
                new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.System, 2_200, 4_500, "Hi there, ready to review the checklist."),
            ];
            var record = MeetingRecord.CreateNew(
                meetingId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet,
                "Release Checklist") with
            {
                State = MeetingLifecycleState.Ready,
                MicStatus = MeetingTrackStatus.Captured,
                Turns = turns,
                TranscriptText = MeetingTextUtilities.ComposePlainTranscript(turns),
                TotalDurationMs = 5_000,
            };
            await store.SaveRecordAsync(record);
            await store.SaveNotesAsync(meetingId, "- Check installers");
            await store.SaveSummaryAsync(meetingId, "## Overview\nReviewed the release checklist.");

            var srtPath = Path.Combine(dir, "out.srt");
            var srtResult = await exporter.ExportAsync(meetingId, MeetingExportFormat.Srt, srtPath);
            Assert.True(srtResult.Succeeded);
            var srt = await File.ReadAllTextAsync(srtPath);
            Assert.Contains("You:", srt, StringComparison.Ordinal);
            Assert.Contains("Call audio:", srt, StringComparison.Ordinal);

            var vttPath = Path.Combine(dir, "out.vtt");
            var vttResult = await exporter.ExportAsync(meetingId, MeetingExportFormat.Vtt, vttPath);
            Assert.True(vttResult.Succeeded);
            Assert.StartsWith("WEBVTT", await File.ReadAllTextAsync(vttPath), StringComparison.Ordinal);

            var mdPath = Path.Combine(dir, "out.md");
            var mdResult = await exporter.ExportAsync(meetingId, MeetingExportFormat.Markdown, mdPath);
            Assert.True(mdResult.Succeeded);
            var md = await File.ReadAllTextAsync(mdPath);
            Assert.Contains("# Release Checklist", md, StringComparison.Ordinal);
            Assert.Contains("## AI Summary", md, StringComparison.Ordinal);
            Assert.Contains("## Notes", md, StringComparison.Ordinal);
            Assert.Contains("## Transcript", md, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void NavigationShellAndMeetingViewsFollowDesignContracts()
    {
        Assert.False(MeetingDictationPolicy.ShouldPauseDictation(isMeetingRecording: true, new MeetingPreferences(PauseDictationDuringMeetings: false)));
        Assert.True(MeetingDictationPolicy.ShouldPauseDictation(isMeetingRecording: true, new MeetingPreferences(PauseDictationDuringMeetings: true)));

        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var mainDoc = XDocument.Load(Path.Combine(appRoot, "MainWindow.xaml"));
        var meetingsDoc = XDocument.Load(Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml"));
        var detailDoc = XDocument.Load(Path.Combine(appRoot, "Pages", "MeetingDetailView.xaml"));

        var xaml = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        Assert.Contains(mainDoc.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "MeetingsNavItem" && (string?)e.Attribute("Tag") == "meetings");
        Assert.Contains(mainDoc.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "HistoryFilterMeetingButton" && (string?)e.Attribute("Tag") == "Meeting");
        Assert.Contains(mainDoc.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "HistoryRecordMeetingButton");
        Assert.Contains(meetingsDoc.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "PauseDictationDuringMeetingsToggle");
        Assert.Contains(detailDoc.Descendants(), e => (string?)e.Attribute(xaml + "Name") == "MeetingCompareKeepNewButton");
    }

    private static void WriteUnfinalizedPartialWav(string path, int sampleCount)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Span<byte> badHeader = stackalloc byte[MeetingAudioFormat.WavHeaderBytes];
        MeetingWaveHeader.WriteHeader(badHeader, dataBytes: 0);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(badHeader);
        var payload = new byte[sampleCount * MeetingAudioFormat.BytesPerSample];
        for (var i = 0; i < sampleCount; i++)
        {
            var pcm = (short)(Math.Sin(i * 0.1) * 8_000);
            BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(i * 2, 2), pcm);
        }

        stream.Write(payload);
    }

    private static async Task WithTempDirAsync(Func<string, Task> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ew-wave5b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await body(dir);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find repository root.");
    }

    private sealed class FakeTrackCaptureFactory(bool throwOnLoopbackCreate = false) : IMeetingTrackCaptureFactory
    {
        public FakeTrackCapture? Mic { get; private set; }

        public FakeTrackCapture? System { get; private set; }

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(AudioDeviceId? preferredDeviceId, CancellationToken cancellationToken)
        {
            Mic = new FakeTrackCapture();
            return Task.FromResult<IMeetingTrackCapture>(Mic);
        }

        public Task<IMeetingTrackCapture> CreateLoopbackAsync(CancellationToken cancellationToken)
        {
            if (throwOnLoopbackCreate)
            {
                throw new InvalidOperationException("Loopback unavailable.");
            }

            System = new FakeTrackCapture();
            return Task.FromResult<IMeetingTrackCapture>(System);
        }
    }

    private sealed class FakeTrackCapture : IMeetingTrackCapture
    {
        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start()
        {
        }

        public void Stop() => Stopped?.Invoke(this, null);

        public void EmitTone(int sampleCount, float amplitude)
        {
            var data = new float[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                data[i] = MathF.Sin(i * 0.08f) * amplitude;
            }

            SamplesAvailable?.Invoke(this, data);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeMeetingTranscriptionEngine : ITranscriptionEngine
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);

        public string EngineId => "parakeet-tdt-0.6b-v3:cpu:in-process";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref _calls);
            var text = count % 2 == 1
                ? "Let's test wispr during review."
                : "Sounds good for review.";
            return Task.FromResult(new Transcript(audio.SessionId, text, EngineId));
        }
    }

    private sealed class FakePromptCompletionProvider : IPromptCompletionProvider
    {
        public string ProviderId => "fake";

        public List<(string SystemPrompt, string UserMessage)> Calls { get; } = [];

        public PromptCompletionResult NextResult { get; set; } =
            new(PromptCompletionStatus.Empty);

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((systemPrompt, userMessage));
            return Task.FromResult(NextResult);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
