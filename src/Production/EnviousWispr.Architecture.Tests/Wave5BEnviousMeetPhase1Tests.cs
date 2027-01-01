using System.Buffers.Binary;
using System.Text.Json;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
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
    public async Task SettingsSchemaV36MigratesCleanlyToV37AndValidatorAcceptsMeetingPreferences()
    {
        Assert.True(AppSettings.CurrentSchemaVersion >= 37);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 30);
        Assert.False(MeetingPreferences.Default.PauseDictationDuringMeetings);
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);
        Assert.Equal(MeetingPreferences.Default, UserPreferences.Default.EffectiveMeetings);

        await WithTempDirAsync(async dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var v36 = JsonSerializer.Serialize(AppSettings.Default with { SchemaVersion = 36 }, JsonSettingsStore.SerializerOptions);
            await File.WriteAllTextAsync(path, v36);

            var store = new JsonSettingsStore(path);
            var migrated = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(36, migrated.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migrated.Settings.SchemaVersion);
            Assert.Equal(MeetingPreferences.Default, migrated.Settings.Preferences.EffectiveMeetings);
            Assert.Equal(RemoteDesktopPasteMode.Off, migrated.Settings.Preferences.RemoteDesktopPasteMode);

            var profilePath = Path.Combine(dir, "profile-v29.json");
            var v29Profile = AppSettings.Default.ToPortableProfile() with { SchemaVersion = 29 };
            await File.WriteAllTextAsync(profilePath, JsonSerializer.Serialize(v29Profile, JsonSettingsStore.SerializerOptions));
            var importedProfile = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedProfile.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedProfile.Profile?.SchemaVersion);
            Assert.Equal(MeetingPreferences.Default, importedProfile.Profile?.Preferences.EffectiveMeetings);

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
            using var presenter = new SettingsPresenter(store, seeded);

            var outcome = await presenter.SaveGeneralAsync(new GeneralSettingsInput(
                RecordingShortcut: "F8",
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
                PolishModel: string.Empty,
                OllamaEndpoint: string.Empty,
                HistoryEnabled: true,
                HistoryRetentionDays: 30,
                ThemeIndex: 0,
                LivePreview: false,
                OverlayPositionIndex: 0,
                LevelRailPill: false,
                PlayRecordingSounds: true,
                RecordingSoundPairing: RecordingSoundPairing.WhisperTick,
                CopyInsteadOfPaste: false,
                LocalDiagnostics: true,
                DiagnosticRetentionDays: 14,
                ShareTelemetry: false,
                TelemetryAvailable: false,
                PasteLastShortcut: "Alt+Shift+Z",
                CopyLastShortcut: "Ctrl+Shift+F9"));

            Assert.Equal(GeneralSaveStatus.Saved, outcome.Status);
            Assert.Equal(initialMeetings, presenter.Current.Preferences.EffectiveMeetings);
            var reloaded = await store.LoadAsync();
            Assert.Equal(initialMeetings, reloaded.Settings.Preferences.EffectiveMeetings);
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
            var recorder = new WasapiMeetingRecorder(factory, new FrozenMeetingClock(DateTimeOffset.UtcNow));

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
                _ => Task.FromResult<AudioDeviceId?>(null),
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
            var service = new MeetingSummaryService(store, () => prefs, _ => provider, async (id, title, _, _, ct) =>
                await store.SaveRecordAsync((await store.TryGetAsync(id, ct))! with { Title = title }, ct));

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

    [Fact]
    public async Task LastDictationExcludesMeetingTranscriptsFromPeekPasteAndCopy()
    {
        await WithTempDirAsync(async dir =>
        {
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            var now = DateTimeOffset.UtcNow;
            var dictation = DictationHistoryEntry.Create(now.AddMinutes(-5), "Dictated sentence.", "parakeet", false, true);
            var meeting = DictationHistoryEntry.Create(
                now.AddMinutes(-1),
                "[00:00] You: Full meeting transcript.",
                "parakeet",
                false,
                false,
                targetAppName: "Planning Sync",
                meetingId: Guid.NewGuid());

            await historyStore.AddAsync(dictation, 30, now);
            await historyStore.AddAsync(meeting, 30, now);

            Assert.True(LastDictation.IsReusable(dictation, now));
            Assert.False(LastDictation.IsReusable(meeting, now));
            Assert.Equal(dictation.Id, LastDictation.Pick([dictation, meeting], now)?.Id);
            Assert.Null(LastDictation.Find([dictation, meeting], meeting.Id, now));

            var delivery = new FakeTextDelivery();
            var reuse = new LastDictationReuse(new LastDictationEnvironment(
                LoadHistory: async (_, ct) => (await historyStore.LoadAsync(30, now, ct)).Entries,
                Now: () => now,
                IsDictationActive: () => false,
                IsOwnWindow: _ => false,
                Delivery: delivery,
                DeliveryOptions: () => TextDeliveryOptions.Default,
                Reacquire: (window, _) => Task.FromResult<TargetWindowId?>(window with { FocusedElementId = "42" })));

            var peeked = await reuse.PeekAsync();
            Assert.Equal(dictation.Id, peeked?.Id);

            var pasted = await reuse.PasteAsync(
                new TargetWindowId(1234, FocusedElementId: "42"),
                LastDictationSource.Menu,
                meeting.Id);
            Assert.Equal(LastDictationOutcome.NothingToReuse, pasted.Outcome);
            Assert.Empty(delivery.Requests);

            var copied = await reuse.CopyAsync(LastDictationSource.Menu);
            Assert.Equal(LastDictationOutcome.Copied, copied.Outcome);
            Assert.Equal(dictation.Text, Assert.Single(delivery.Requests).Text.Text);
        });
    }

    [Fact]
    public async Task MeetingCoordinatorDoesNotSelfPreemptAndYieldsToExternalFinalAsr()
    {
        Assert.True(typeof(IBackgroundTranscriptionEngine).IsAssignableFrom(typeof(RuntimeWorkerTranscriptionEngine)));

        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var firstPieceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preemptingEngine = new FakePreemptableBackgroundEngine(arbiter, firstPieceStarted);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => preemptingEngine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(new AudioDeviceId("resolved-mic")),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));
            coordinator.DictationYieldPollDelayMs = 15;

            var start = await coordinator.StartMeetingAsync("Accelerator Sync");
            Assert.True(start.Succeeded);
            Assert.Equal(new AudioDeviceId("resolved-mic"), captureFactory.MicrophoneAskedFor);
            captureFactory.Mic!.EmitTone(16_000, amplitude: 0.35f);
            await coordinator.StopMeetingAsync();

            await firstPieceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Simulate real live dictation claiming FinalAsr while background meeting transcription runs.
            var fgAcquire = await arbiter.AcquireAsync(RuntimeResourceKind.Accelerator, RuntimeWorkloadKind.FinalAsr, TimeSpan.FromSeconds(5));
            Assert.True(fgAcquire.Succeeded);
            await fgAcquire.Lease!.DisposeAsync();

            await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var ready = await store.TryGetAsync(start.Record!.Id);
            Assert.NotNull(ready);
            Assert.Equal(MeetingLifecycleState.Ready, ready!.State);
            Assert.Equal(0, preemptingEngine.ForegroundCalls);
            Assert.True(preemptingEngine.BackgroundCalls >= 2);
            Assert.True(preemptingEngine.YieldCount >= 1);
            Assert.Contains("Background piece", ready.TranscriptText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MeetingCoordinatorTruncatesOversizedTranscriptForHistoryAndPreservesFullTranscript()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var engine = new FakeOversizedEngine();

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => engine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var start = await coordinator.StartMeetingAsync("Long Call");
            captureFactory.Mic!.EmitTone(16_000, amplitude: 0.35f);
            captureFactory.System!.EmitTone(16_000, amplitude: 0.35f);
            await coordinator.StopMeetingAsync();
            await coordinator.WaitForIdleAsync();

            var ready = await store.TryGetAsync(start.Record!.Id);
            Assert.NotNull(ready);
            Assert.True(ready!.TranscriptText.Length > DictationHistoryEntry.MaximumTextLength);

            var historyEntry = await historyStore.GetAsync(ready.HistoryEntryId);
            Assert.NotNull(historyEntry);
            Assert.InRange(historyEntry!.Text.Length, DictationHistoryEntry.MaximumTextLength - 16, DictationHistoryEntry.MaximumTextLength);
            Assert.EndsWith("...", historyEntry.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Transcribing meeting...", historyEntry.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task DeleteMeetingCancelsInFlightFinalPassAndDoesNotResurrectDirectoryOrHistory()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingEngine = new FakeBlockingEngine(inFlight);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => blockingEngine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var start = await coordinator.StartMeetingAsync("Cancelled Sync");
            var meetingId = start.Record!.Id;
            var historyId = start.Record.HistoryEntryId;
            captureFactory.Mic!.EmitTone(16_000, amplitude: 0.35f);
            await coordinator.StopMeetingAsync();

            await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await coordinator.DeleteMeetingAsync(meetingId));
            await coordinator.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(Directory.Exists(store.GetMeetingDirectory(meetingId)));
            Assert.Null(await store.TryGetAsync(meetingId));
            Assert.Null(await historyStore.GetAsync(historyId));

            // Summary generation racing deletion must also fail without recreating the directory.
            var deletedDuringSummaryId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(deletedDuringSummaryId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet)
                with { State = MeetingLifecycleState.Ready, TranscriptText = "Hello world." });
            var blockingProvider = new FakeBlockingPromptProvider(async () =>
            {
                await store.DeleteMeetingAsync(deletedDuringSummaryId);
                return new PromptCompletionResult(PromptCompletionStatus.Succeeded, "Title: Gone\n\n## Overview\nShould not write.");
            });
            var summaryService = new MeetingSummaryService(
                store,
                () => new MeetingPreferences(PolishProvider.OpenAI, "gpt-4o"),
                _ => blockingProvider,
                (_, _, _, _, _) => Task.CompletedTask);

            var outcome = await summaryService.GenerateSummaryAsync(deletedDuringSummaryId);
            Assert.False(outcome.Succeeded);
            Assert.False(Directory.Exists(store.GetMeetingDirectory(deletedDuringSummaryId)));
        });
    }

    [Fact]
    public async Task SqliteHistoryDeleteAndClearCleanLinkedMeetingDirectoriesAndRetentionLeavesThem()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();
            var recorder = new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => new FakeMeetingTranscriptionEngine(),
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var deletions = new List<Task>();
            historyStore.MeetingIdsRemoved += ids =>
            {
                foreach (var id in ids)
                {
                    deletions.Add(coordinator.DeleteMeetingFromHistoryRemovalAsync(id));
                }
            };

            var now = DateTimeOffset.UtcNow;
            var m1 = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-2), FinalAsrEngine.Parakeet, "M1") with { State = MeetingLifecycleState.Ready };
            var m2 = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-40), FinalAsrEngine.Parakeet, "M2") with { State = MeetingLifecycleState.Ready };
            var m3 = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddHours(-1), FinalAsrEngine.Parakeet, "M3") with { State = MeetingLifecycleState.Ready };

            foreach (var m in new[] { m1, m2, m3 })
            {
                await store.SaveRecordAsync(m);
                await historyStore.AddAsync(
                    new DictationHistoryEntry(m.HistoryEntryId, m.CreatedAtUtc, $"Transcript {m.Title}", "parakeet", false, false, TargetAppName: m.Title, MeetingId: m.Id),
                    retentionDays: 365,
                    now: now);
            }

            // 1. Delete single History entry -> deletes M1 meeting folder.
            Assert.True((await historyStore.DeleteAsync(m1.HistoryEntryId)).Succeeded);
            await Task.WhenAll(deletions);
            deletions.Clear();
            Assert.False(Directory.Exists(store.GetMeetingDirectory(m1.Id)));
            Assert.True(Directory.Exists(store.GetMeetingDirectory(m2.Id)));

            // 2. Retention (30 days) on LoadAsync leaves M2 (40 days old): a meeting goes only when the person deletes it.
            await historyStore.LoadAsync(retentionDays: 30, now: now);
            Assert.Empty(deletions);
            Assert.True(Directory.Exists(store.GetMeetingDirectory(m2.Id)));
            Assert.True(Directory.Exists(store.GetMeetingDirectory(m3.Id)));

            // 3. ClearAsync -> deletes the remaining M2 and M3 meeting folders.
            Assert.True((await historyStore.ClearAsync()).Succeeded);
            await Task.WhenAll(deletions);
            Assert.False(Directory.Exists(store.GetMeetingDirectory(m2.Id)));
            Assert.False(Directory.Exists(store.GetMeetingDirectory(m3.Id)));
        });
    }

    [Fact]
    public async Task MeetingExportServiceReturnsFailedResultOnUnwritableDestinationPath()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var recorder = new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System);
            var exporter = new MeetingExportService(store, recorder);

            var meetingId = Guid.NewGuid();
            MeetingTranscriptTurn[] turns =
            [
                new MeetingTranscriptTurn(Guid.NewGuid(), MeetingTrackKind.Microphone, 0, 2_000, "Hello everyone."),
            ];
            await store.SaveRecordAsync(MeetingRecord.CreateNew(
                meetingId,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                FinalAsrEngine.Parakeet,
                "Blocked Export") with
            {
                State = MeetingLifecycleState.Ready,
                Turns = turns,
                TranscriptText = MeetingTextUtilities.ComposePlainTranscript(turns),
                TotalDurationMs = 2_000,
            });

            // Writing onto an existing directory triggers IOException / UnauthorizedAccessException reliably across OSes.
            var directoryCollision = Path.Combine(dir, "existing-dir");
            Directory.CreateDirectory(directoryCollision);

            var srt = await exporter.ExportAsync(meetingId, MeetingExportFormat.Srt, directoryCollision);
            Assert.False(srt.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(srt.ErrorMessage));

            var vtt = await exporter.ExportAsync(meetingId, MeetingExportFormat.Vtt, directoryCollision);
            Assert.False(vtt.Succeeded);

            var md = await exporter.ExportAsync(meetingId, MeetingExportFormat.Markdown, directoryCollision);
            Assert.False(md.Succeeded);
        });
    }

    [Fact]
    public async Task AFailedMeetingExportTakesTheSaveWindowsEmptyFileAway()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            var exporter = new MeetingExportService(store, new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System));
            var meetingId = Guid.NewGuid();
            await store.SaveRecordAsync(MeetingRecord.CreateNew(meetingId, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet));
            var picked = Path.Combine(dir, "out.srt");

            // Windows' save window makes the empty file before anything is written to it.
            File.WriteAllBytes(picked, []);
            Assert.False((await exporter.ExportAsync(meetingId, MeetingExportFormat.Srt, picked)).Succeeded);
            Assert.False(File.Exists(picked));

            File.WriteAllText(picked, "kept");
            Assert.False((await exporter.ExportAsync(meetingId, MeetingExportFormat.Srt, picked)).Succeeded);
            Assert.Equal("kept", File.ReadAllText(picked));
        });
    }

    [Fact]
    public void TheNoSpeechEngineWarningAndTheMarkedSidebarEntryBothLeadSomewhere()
    {
        Assert.Equal(PillActionKind.OpenTranscriptionSettings, MeetingCaptureCopy.NoSpeechEngine.Action?.Kind);
        // The entry already marked raises no change of selection, so only ItemInvoked hears the click.
        var window = File.ReadAllText(Path.Combine(AppXamlSources.AppDirectory(FindRepositoryRoot()), "MainWindow.xaml"));
        Assert.Contains("ItemInvoked=\"ProductNavigation_ItemInvoked\"", window, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqliteHistoryQueryPageAndMatchingIdsPastRetentionKeepLinkedMeetingDirectories()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();
            var recorder = new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => new FakeMeetingTranscriptionEngine(),
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var deletions = new List<Task>();
            historyStore.MeetingIdsRemoved += ids =>
            {
                foreach (var id in ids)
                {
                    deletions.Add(coordinator.DeleteMeetingFromHistoryRemovalAsync(id));
                }
            };

            var now = DateTimeOffset.UtcNow;
            var expiredForPage = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-45), FinalAsrEngine.Parakeet, "Page Expired")
                with { State = MeetingLifecycleState.Ready };
            var expiredForIds = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-12), FinalAsrEngine.Parakeet, "Ids Expired")
                with { State = MeetingLifecycleState.Ready };
            var recent = MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), now.AddHours(-2), FinalAsrEngine.Parakeet, "Recent")
                with { State = MeetingLifecycleState.Ready };

            foreach (var m in new[] { expiredForPage, expiredForIds, recent })
            {
                await store.SaveRecordAsync(m);
                await historyStore.AddAsync(
                    new DictationHistoryEntry(m.HistoryEntryId, m.CreatedAtUtc, $"Transcript {m.Title}", "parakeet", false, false, TargetAppName: m.Title, MeetingId: m.Id),
                    retentionDays: 365,
                    now: now);
            }

            // Opening History at a 30-day keep time, then at 7 days, shows every meeting and touches no folder.
            var page = await historyStore.QueryPageAsync(new HistoryPageQuery(30, now, 20, "", HistoryEntryKindFilter.Meeting));
            Assert.Equal(3, page.Entries.Count);
            var ids = await historyStore.QueryMatchingIdsAsync(new HistoryPageQuery(7, now, 20, "", HistoryEntryKindFilter.Meeting));
            Assert.Equal([recent.HistoryEntryId, expiredForIds.HistoryEntryId, expiredForPage.HistoryEntryId], ids);
            Assert.Empty(deletions);
            Assert.All(
                new[] { expiredForPage, expiredForIds, recent },
                m => Assert.True(Directory.Exists(store.GetMeetingDirectory(m.Id))));
        });
    }

    [Fact]
    public async Task StartAndStopMeetingHandleStorageFailuresWithoutLeakingCaptureOrThrowing()
    {
        await WithTempDirAsync(async dir =>
        {
            using var realStore = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var failingStartStore = new InterceptingSaveMeetingStore(realStore, failSavePredicate: _ => true);
            await using var startFailCoordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                new WasapiMeetingRecorder(new FakeTrackCaptureFactory(), TimeProvider.System),
                failingStartStore,
                historyStore,
                arbiter,
                () => new FakeMeetingTranscriptionEngine(),
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var failedStart = await startFailCoordinator.StartMeetingAsync("Unwritable Start");
            Assert.False(failedStart.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(failedStart.ErrorMessage));
            Assert.False(startFailCoordinator.IsRecording);

            var captureFactory = new FakeTrackCaptureFactory();
            var failingFinalStopStore = new InterceptingSaveMeetingStore(
                realStore,
                failSavePredicate: r => r.State is MeetingLifecycleState.Queued or MeetingLifecycleState.Ready);
            await using var stopFailCoordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                new WasapiMeetingRecorder(captureFactory, TimeProvider.System),
                failingFinalStopStore,
                historyStore,
                arbiter,
                () => new FakeMeetingTranscriptionEngine(),
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30));

            var started = await stopFailCoordinator.StartMeetingAsync("Disk Full Stop");
            Assert.True(started.Succeeded);
            captureFactory.Mic!.EmitTone(16_000, amplitude: 0.35f);

            var failedStop = await stopFailCoordinator.StopMeetingAsync();
            Assert.False(failedStop.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(failedStop.ErrorMessage));
            Assert.False(stopFailCoordinator.IsRecording);
            Assert.True(captureFactory.Mic!.WasStopped);
            Assert.True(captureFactory.Mic.WasDisposed);
            Assert.NotEmpty(Directory.GetFiles(realStore.GetMeetingDirectory(started.Record!.Id), "*.wav"));
        });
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

        public AudioDeviceId? MicrophoneAskedFor { get; private set; }

        public Task<IMeetingTrackCapture> CreateMicrophoneAsync(AudioDeviceId? preferredDeviceId, CancellationToken cancellationToken)
        {
            MicrophoneAskedFor = preferredDeviceId;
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
        public bool WasStopped { get; private set; }

        public bool WasDisposed { get; private set; }

        public event EventHandler<ReadOnlyMemory<float>>? SamplesAvailable;

        public event EventHandler<Exception?>? Stopped;

        public void Start()
        {
        }

        public void Stop()
        {
            WasStopped = true;
            Stopped?.Invoke(this, null);
        }

        public void EmitTone(int sampleCount, float amplitude)
        {
            var data = new float[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                data[i] = MathF.Sin(i * 0.08f) * amplitude;
            }

            SamplesAvailable?.Invoke(this, data);
        }

        public ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeMeetingTranscriptionEngine : ITranscriptionEngine
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);

        public string EngineId => $"{ParakeetModelIds.Final}:cpu:in-process";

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

    private sealed class FakePreemptableBackgroundEngine(
        RuntimeResourceArbiter arbiter,
        TaskCompletionSource firstStarted) : IBackgroundTranscriptionEngine, IRuntimeResourceScoped
    {
        private int _backgroundCalls;
        private int _foregroundCalls;
        private int _yieldCount;

        public string EngineId => "fake-gpu-worker";

        public RuntimeResourceKind ResourceKind => RuntimeResourceKind.Accelerator;

        public int BackgroundCalls => Volatile.Read(ref _backgroundCalls);

        public int ForegroundCalls => Volatile.Read(ref _foregroundCalls);

        public int YieldCount => Volatile.Read(ref _yieldCount);

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _foregroundCalls);
            arbiter.PreemptBackgroundWork();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new Transcript(audio.SessionId, "Foreground piece", EngineId));
        }

        public async Task<Transcript> TranscribePreAdmittedBackgroundAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _backgroundCalls);
            if (attempt == 1)
            {
                firstStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _yieldCount);
                    throw;
                }
            }

            return new Transcript(audio.SessionId, "Background piece", EngineId);
        }
    }

    private sealed class FakeOversizedEngine : IBackgroundTranscriptionEngine
    {
        public string EngineId => "fake-oversized";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            TranscribePreAdmittedBackgroundAsync(audio, cancellationToken);

        public Task<Transcript> TranscribePreAdmittedBackgroundAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Transcript(audio.SessionId, new string('x', 1_100_000), EngineId));
    }

    private sealed class FakeBlockingEngine(TaskCompletionSource inFlight) : IBackgroundTranscriptionEngine
    {
        public string EngineId => "fake-blocking";

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            TranscribePreAdmittedBackgroundAsync(audio, cancellationToken);

        public async Task<Transcript> TranscribePreAdmittedBackgroundAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            inFlight.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new Transcript(audio.SessionId, "Late transcript", EngineId);
        }
    }

    private sealed class FakeBlockingPromptProvider(Func<Task<PromptCompletionResult>> handler) : IPromptCompletionProvider
    {
        public string ProviderId => "blocking-fake";

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt,
            string userMessage,
            CancellationToken cancellationToken = default) =>
            handler();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTextDelivery : ITextDelivery
    {
        public List<TextDeliveryRequest> Requests { get; } = [];

        public Task<DeliveryResult> DeliverAsync(
            TextDeliveryRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new DeliveryResult(
                DictationSessionId.Create(),
                Delivered: true,
                ClipboardFallback: false,
                Route: request.Options.CopyInsteadOfPaste ? TextDeliveryRoute.ClipboardOnly : TextDeliveryRoute.ClipboardPaste,
                DeliveredText: request.Text.Text));
        }
    }

    internal sealed class InterceptingSaveMeetingStore(
        IMeetingStore inner,
        Func<MeetingRecord, bool> failSavePredicate) : IMeetingStore
    {
        public string MeetingsRootDirectory => inner.MeetingsRootDirectory;

        public string GetMeetingDirectory(Guid meetingId) => inner.GetMeetingDirectory(meetingId);

        public Task<IReadOnlyList<MeetingRecord>> LoadAllAsync(CancellationToken cancellationToken = default) =>
            inner.LoadAllAsync(cancellationToken);

        public Task<MeetingRecord?> TryGetAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.TryGetAsync(meetingId, cancellationToken);

        public Task SaveRecordAsync(MeetingRecord record, CancellationToken cancellationToken = default) =>
            failSavePredicate(record)
                ? throw new IOException("Simulated disk write failure.")
                : inner.SaveRecordAsync(record, cancellationToken);

        public Task<MeetingRecord?> UpdateAsync(
            Guid meetingId,
            Func<MeetingRecord, MeetingRecord?> change,
            CancellationToken cancellationToken = default) =>
            inner.UpdateAsync(
                meetingId,
                record =>
                {
                    var updated = change(record);
                    return updated is not null && failSavePredicate(updated)
                        ? throw new IOException("Simulated disk write failure.")
                        : updated;
                },
                cancellationToken);

        public Task<string> LoadNotesAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.LoadNotesAsync(meetingId, cancellationToken);

        public Task<int> SaveNotesAsync(Guid meetingId, string notes, CancellationToken cancellationToken = default) =>
            inner.SaveNotesAsync(meetingId, notes, cancellationToken);

        public Task<string?> TryLoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.TryLoadSummaryAsync(meetingId, cancellationToken);

        public Task<string> LoadSummaryAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.LoadSummaryAsync(meetingId, cancellationToken);

        public Task SaveSummaryAsync(Guid meetingId, string summary, CancellationToken cancellationToken = default) =>
            inner.SaveSummaryAsync(meetingId, summary, cancellationToken);

        public Task<string?> SetActionItemAsync(
            Guid meetingId, string shownSummary, int line, bool done, CancellationToken cancellationToken = default) =>
            inner.SetActionItemAsync(meetingId, shownSummary, line, done, cancellationToken);

        public Task<string?> LoadSummaryLineAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.LoadSummaryLineAsync(meetingId, cancellationToken);

        public Task<bool> SaveSummaryLineAsync(Guid meetingId, string? line, string summary, CancellationToken cancellationToken = default) =>
            inner.SaveSummaryLineAsync(meetingId, line, summary, cancellationToken);

        public Task<MeetingSummaryCandidate?> LoadSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.LoadSummaryCandidateAsync(meetingId, cancellationToken);

        public Task SaveSummaryCandidateAsync(Guid meetingId, MeetingSummaryCandidate candidate, CancellationToken cancellationToken = default) =>
            inner.SaveSummaryCandidateAsync(meetingId, candidate, cancellationToken);

        public Task ClearSummaryCandidateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.ClearSummaryCandidateAsync(meetingId, cancellationToken);

        public Task DeleteAudioAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.DeleteAudioAsync(meetingId, cancellationToken);

        public Task DeleteMeetingAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
            inner.DeleteMeetingAsync(meetingId, cancellationToken);
    }

    private sealed class FrozenMeetingClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override long TimestampFrequency => 10_000_000L;

        public override long GetTimestamp() => 1_000_000L;
    }
}
