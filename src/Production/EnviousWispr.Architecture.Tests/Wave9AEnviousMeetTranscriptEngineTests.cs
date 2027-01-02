using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.History;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave9AEnviousMeetTranscriptEngineTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public async Task SettingsSchemaV41AndProfileV34MigrateToMeetingTranscriptEngineDefaultsAndRoundTrip()
    {
        Assert.True(AppSettings.CurrentSchemaVersion >= 42);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 35);
        Assert.Null(MeetingPreferences.Default.TranscriptEngineId);
        Assert.Null(MeetingPreferences.Default.TranscriptLanguageCode);

        await WithTempDirAsync(async dir =>
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var v41Node = JsonSerializer.SerializeToNode(
                AppSettings.Default with { SchemaVersion = 41 },
                JsonSettingsStore.SerializerOptions)!.AsObject();
            var prefsNode = v41Node["preferences"]!.AsObject();
            prefsNode["installUpdatesAutomatically"] = false;
            prefsNode["meetings"] = new JsonObject
            {
                ["summaryProvider"] = (int)PolishProvider.OpenAI,
                ["pauseDictationDuringMeetings"] = true,
                ["showOnboardingIntro"] = false,
                ["callDetectionMode"] = (int)MeetingCallDetectionMode.Ask,
                ["liveWordsEnabled"] = false,
                ["followCallMuteInMeetings"] = false,
            };
            await File.WriteAllTextAsync(settingsPath, v41Node.ToJsonString());

            var store = new JsonSettingsStore(settingsPath);
            var migrated = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migrated.Status);
            Assert.Equal(41, migrated.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migrated.Settings.SchemaVersion);

            var meetings = migrated.Settings.Preferences.EffectiveMeetings;
            Assert.Equal(PolishProvider.OpenAI, meetings.SummaryProvider);
            Assert.False(meetings.FollowCallMuteInMeetings);
            Assert.Null(meetings.TranscriptEngineId);
            Assert.Null(meetings.TranscriptLanguageCode);

            var updated = migrated.Settings with
            {
                Preferences = migrated.Settings.Preferences with
                {
                    Meetings = meetings with
                    {
                        TranscriptEngineId = FinalAsrEngineChoices.WhisperPersistedValue,
                        TranscriptLanguageCode = "es",
                    },
                },
            };
            Assert.Null(AppSettingsValidator.Validate(updated, AppErrorStage.SettingsSave));
            await store.SaveAsync(updated);

            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.Equal(
                FinalAsrEngineChoices.WhisperPersistedValue,
                reloaded.Settings.Preferences.EffectiveMeetings.TranscriptEngineId);
            Assert.Equal("es", reloaded.Settings.Preferences.EffectiveMeetings.TranscriptLanguageCode);

            var invalidEngineSettings = updated with
            {
                Preferences = updated.Preferences with
                {
                    Meetings = meetings with { TranscriptEngineId = "invalid-engine" },
                },
            };
            Assert.NotNull(AppSettingsValidator.Validate(invalidEngineSettings, AppErrorStage.SettingsSave));

            var invalidLanguageSettings = updated with
            {
                Preferences = updated.Preferences with
                {
                    Meetings = meetings with { TranscriptLanguageCode = "xx-not-a-lang" },
                },
            };
            Assert.NotNull(AppSettingsValidator.Validate(invalidLanguageSettings, AppErrorStage.SettingsSave));

            // Portable profile v34 migrates cleanly to v35 and preserves explicit engine/language on export->import.
            var profileV34Path = Path.Combine(dir, "profile-v34.json");
            var profileV34Node = JsonSerializer.SerializeToNode(
                AppSettings.Default.ToPortableProfile() with { SchemaVersion = 34 },
                JsonSettingsStore.SerializerOptions)!.AsObject();
            profileV34Node["preferences"]!.AsObject()["meetings"] = new JsonObject
            {
                ["summaryProvider"] = (int)PolishProvider.Gemini,
                ["transcriptEngineId"] = "match",
                ["transcriptLanguageCode"] = "Spanish",
            };
            await File.WriteAllTextAsync(profileV34Path, profileV34Node.ToJsonString());

            var profileService = new JsonPortableProfileService();
            var migratedProfile = await profileService.ImportAsync(profileV34Path);
            Assert.Equal(PortableProfileImportStatus.Imported, migratedProfile.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, migratedProfile.Profile?.SchemaVersion);
            Assert.Null(migratedProfile.Profile?.Preferences.EffectiveMeetings.TranscriptEngineId);
            Assert.Equal("es", migratedProfile.Profile?.Preferences.EffectiveMeetings.TranscriptLanguageCode);

            var exportedExplicitPath = Path.Combine(dir, "profile-explicit.json");
            await File.WriteAllTextAsync(
                exportedExplicitPath,
                JsonSerializer.Serialize(updated.ToPortableProfile(), JsonSettingsStore.SerializerOptions));
            var reimported = await profileService.ImportAsync(exportedExplicitPath);
            Assert.Equal(PortableProfileImportStatus.Imported, reimported.Status);
            Assert.Equal(
                FinalAsrEngineChoices.WhisperPersistedValue,
                reimported.Profile?.Preferences.EffectiveMeetings.TranscriptEngineId);
            Assert.Equal("es", reimported.Profile?.Preferences.EffectiveMeetings.TranscriptLanguageCode);
        });
    }

    [Fact]
    public async Task LegacyMeetingRecordJsonWithoutTranscriptEngineFieldsDeserializesAndFormatsCleanly()
    {
        await WithTempDirAsync(async dir =>
        {
            var meetingsDir = Path.Combine(dir, "Meetings");
            using var store = new MeetingStore(meetingsDir);
            var id = Guid.NewGuid();
            var historyId = Guid.NewGuid();
            var recordDir = store.GetMeetingDirectory(id);
            Directory.CreateDirectory(recordDir);

            var legacyJson = $$"""
                {
                  "formatVersion": 1,
                  "id": "{{id:D}}",
                  "historyEntryId": "{{historyId:D}}",
                  "title": "Legacy Team Sync",
                  "createdAtUtc": "2026-12-01T10:00:00+00:00",
                  "endedAtUtc": "2026-12-01T10:05:00+00:00",
                  "state": "Ready",
                  "engine": "Parakeet",
                  "micStatus": "Captured",
                  "systemStatus": "Captured",
                  "micSegments": [],
                  "systemSegments": [],
                  "turns": [],
                  "transcriptText": "Shipped the build.",
                  "audioKept": false,
                  "engineId": "{{ParakeetModelIds.Final}}:cuda",
                  "totalDurationMs": 300000
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(recordDir, "meeting.json"), legacyJson);

            var loaded = await store.TryGetAsync(id);
            Assert.NotNull(loaded);
            Assert.Null(loaded!.TranscriptEngineId);
            Assert.Null(loaded.RequestedEngineId);
            Assert.Null(loaded.EngineFallbackNote);
            Assert.Null(loaded.TranscriptLanguageCode);
            Assert.Equal($"{ParakeetModelIds.Final}:cuda", loaded.EffectiveEngineId);
            Assert.Contains(TranscriptionEngineNames.Parakeet, MeetingFormatters.FormatDetailMetadata(loaded), StringComparison.Ordinal);
            Assert.DoesNotContain(ParakeetModelIds.Final, MeetingFormatters.FormatDetailMetadata(loaded), StringComparison.Ordinal);
            Assert.Null(MeetingFormatters.FormatTrackWarning(loaded));
        });
    }

    [Fact]
    public async Task MeetingCoordinatorFallsBackWithNoteAndTranscribeAgainWithOverrideUpdatesRecordAndHistory()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var dictationEngine = new FakeEngine($"{ParakeetModelIds.Final}:cpu:in-process", "Parakeet draft transcript.");
            FakeDisposableEngine? dedicatedWhisper = null;
            var whisperAvailable = false;
            var preferences = new MeetingPreferences(
                TranscriptEngineId: FinalAsrEngineChoices.WhisperPersistedValue);

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => dictationEngine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30,
                GetMeetingPreferences: () => preferences,
                ResolvePassEngineAsync: (record, _) =>
                {
                    var requested = MeetingTranscriptEngineCatalog.ResolveRequestedEngine(
                        record.RequestedEngineId ?? preferences.TranscriptEngineId,
                        FinalAsrEngine.Parakeet);
                    if (requested == FinalAsrEngine.Whisper)
                    {
                        if (whisperAvailable)
                        {
                            dedicatedWhisper = new FakeDisposableEngine($"{WhisperModelIds.Final}:cpu", "Whisper high accuracy transcript.");
                            return Task.FromResult(new MeetingEnginePassResolution(
                                true,
                                dedicatedWhisper,
                                FinalAsrEngine.Whisper,
                                dedicatedWhisper.EngineId,
                                record.RequestedEngineId,
                                FallbackNote: null,
                                DisposeEngineAfterPass: true));
                        }

                        var note = MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(
                            FinalAsrEngine.Parakeet,
                            FinalAsrEngine.Whisper,
                            notInstalled: true);
                        return Task.FromResult(new MeetingEnginePassResolution(
                            true,
                            dictationEngine,
                            FinalAsrEngine.Parakeet,
                            dictationEngine.EngineId,
                            record.RequestedEngineId,
                            note,
                            DisposeEngineAfterPass: false));
                    }

                    return Task.FromResult(new MeetingEnginePassResolution(
                        true,
                        dictationEngine,
                        FinalAsrEngine.Parakeet,
                        dictationEngine.EngineId,
                        record.RequestedEngineId,
                        FallbackNote: null,
                        DisposeEngineAfterPass: false));
                },
                GetSummaryOwedFor: () => "owed-here"));
            coordinator.DictationYieldPollDelayMs = 15;

            var start = await coordinator.StartMeetingAsync("Architecture Sync");
            Assert.True(start.Succeeded);
            captureFactory.Mic!.EmitTone(16_000, 0.35f);
            captureFactory.System!.EmitTone(16_000, 0.30f);

            var stop = await coordinator.StopMeetingAsync();
            Assert.True(stop.Succeeded);
            Assert.Equal(FinalAsrEngineChoices.WhisperPersistedValue, stop.Record!.RequestedEngineId);

            await coordinator.WaitForIdleAsync();
            var fallbackReady = await store.TryGetAsync(stop.Record.Id);
            Assert.NotNull(fallbackReady);
            Assert.Equal(MeetingLifecycleState.Ready, fallbackReady!.State);
            Assert.Equal(FinalAsrEngine.Parakeet, fallbackReady.Engine);
            Assert.Equal(dictationEngine.EngineId, fallbackReady.TranscriptEngineId);
            Assert.Equal(dictationEngine.EngineId, fallbackReady.EngineId);
            // Its first transcript leaves it owed a summary, to the place chosen then (#904).
            Assert.Equal((true, "owed-here"), (fallbackReady.SummaryPending, fallbackReady.SummaryPendingFor));
            Assert.Contains("Whisper is not installed on this PC", fallbackReady.EngineFallbackNote, StringComparison.Ordinal);
            Assert.Contains("Used Parakeet", MeetingFormatters.FormatTrackWarning(fallbackReady), StringComparison.Ordinal);
            Assert.Contains(TranscriptionEngineNames.Parakeet, MeetingFormatters.FormatDetailMetadata(fallbackReady), StringComparison.Ordinal);

            var initialHistory = await historyStore.GetAsync(fallbackReady.HistoryEntryId);
            Assert.NotNull(initialHistory);
            Assert.Equal(dictationEngine.EngineId, initialHistory!.EngineId);

            // Install Whisper and re-transcribe explicitly with Whisper override: fallback note clears and History updates.
            whisperAvailable = true;
            Assert.True(await coordinator.TranscribeAgainAsync(fallbackReady.Id, FinalAsrEngineChoices.WhisperPersistedValue));
            await coordinator.WaitForIdleAsync();

            var whisperReady = await store.TryGetAsync(fallbackReady.Id);
            Assert.NotNull(whisperReady);
            Assert.Equal(MeetingLifecycleState.Ready, whisperReady!.State);
            Assert.Equal(FinalAsrEngine.Whisper, whisperReady.Engine);
            Assert.Equal($"{WhisperModelIds.Final}:cpu", whisperReady.TranscriptEngineId);
            Assert.Equal($"{WhisperModelIds.Final}:cpu", whisperReady.EngineId);
            // Transcribing again owes nothing by itself.
            Assert.Equal((false, null), (whisperReady.SummaryPending, whisperReady.SummaryPendingFor));
            Assert.Null(whisperReady.EngineFallbackNote);
            Assert.Null(MeetingFormatters.FormatTrackWarning(whisperReady));
            Assert.Contains("Whisper high accuracy transcript.", whisperReady.TranscriptText, StringComparison.Ordinal);
            Assert.Contains(TranscriptionEngineNames.Whisper, MeetingFormatters.FormatDetailMetadata(whisperReady), StringComparison.Ordinal);
            Assert.NotNull(dedicatedWhisper);
            Assert.True(dedicatedWhisper!.WasDisposed);

            var updatedHistory = await historyStore.GetAsync(whisperReady.HistoryEntryId);
            Assert.NotNull(updatedHistory);
            Assert.Equal($"{WhisperModelIds.Final}:cpu", updatedHistory!.EngineId);
            Assert.Contains("Whisper high accuracy transcript.", updatedHistory.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task DedicatedEngineYieldsToDictationAndTheMeetingCountsAsBusyUntilItIsWritten()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var dictationActive = false;
            var resolveCallCount = 0;
            var dedicatedEngine = new FakeDisposableEngine($"{WhisperModelIds.Final}:cpu", "Dedicated Whisper text.");

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => null,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => dictationActive,
                () => arbiter.CurrentBackgroundToken,
                () => 30,
                GetMeetingPreferences: () => new MeetingPreferences(TranscriptEngineId: FinalAsrEngineChoices.WhisperPersistedValue),
                ResolvePassEngineAsync: (record, _) =>
                {
                    Interlocked.Increment(ref resolveCallCount);
                    return Task.FromResult(new MeetingEnginePassResolution(
                        true,
                        dedicatedEngine,
                        FinalAsrEngine.Whisper,
                        dedicatedEngine.EngineId,
                        record.RequestedEngineId,
                        DisposeEngineAfterPass: true));
                }));
            coordinator.DictationYieldPollDelayMs = 15;

            var start = await coordinator.StartMeetingAsync("Yield Test");
            Assert.True(start.Succeeded);
            Assert.True(coordinator.HasPendingWork);
            captureFactory.Mic!.EmitTone(16_000, 0.35f);

            dictationActive = true;
            var stop = await coordinator.StopMeetingAsync();
            Assert.True(stop.Succeeded);
            Assert.True(coordinator.HasPendingWork);
            await Task.Delay(50);
            Assert.Equal(0, resolveCallCount);
            Assert.Equal(0, dedicatedEngine.CallCount);

            dictationActive = false;
            await coordinator.WaitForIdleAsync();
            Assert.False(coordinator.HasPendingWork);
            Assert.Equal(1, resolveCallCount);
            Assert.True(dedicatedEngine.CallCount >= 1);
            Assert.True(dedicatedEngine.WasDisposed);
        });
    }

    // When this fails, somebody who changes a model during a call gets that call written by the wrong one.
    [Theory]
    [InlineData(FinalAsrEngineChoices.WhisperPersistedValue, "de", FinalAsrEngine.Whisper, "de")]
    [InlineData(null, null, FinalAsrEngine.Parakeet, "fr")]
    public async Task ARecordingKeepsTheEngineAndLanguageItStartedWith(
        string? chosenEngine, string? chosenLanguage, FinalAsrEngine expectedEngine, string expectedLanguage)
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();
            var captureFactory = new FakeTrackCaptureFactory();
            var engine = new FakeEngine("test:cpu", "Words.");
            var preferences = new MeetingPreferences(TranscriptEngineId: chosenEngine, TranscriptLanguageCode: chosenLanguage);
            var dictation = (Engine: FinalAsrEngine.Parakeet, Language: "fr");
            MeetingRecord? heard = null;

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                new WasapiMeetingRecorder(captureFactory, TimeProvider.System),
                store,
                historyStore,
                arbiter,
                () => engine,
                () => dictation.Engine,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => arbiter.CurrentBackgroundToken,
                () => 30,
                GetMeetingPreferences: () => preferences,
                ResolvePassEngineAsync: (record, _) =>
                {
                    heard = record;
                    return Task.FromResult(new MeetingEnginePassResolution(
                        true, engine, record.Engine, engine.EngineId, record.RequestedEngineId));
                },
                GetDictationLanguage: () => dictation.Language));

            Assert.True((await coordinator.StartMeetingAsync("Kept")).Succeeded);
            captureFactory.Mic!.EmitTone(16_000, 0.35f);
            preferences = new MeetingPreferences(
                TranscriptEngineId: FinalAsrEngineChoices.ToPersistedValue(FinalAsrEngine.CohereSmall),
                TranscriptLanguageCode: "es");
            dictation = (FinalAsrEngine.CohereLarge, "it");
            Assert.True((await coordinator.StopMeetingAsync()).Succeeded);
            await coordinator.WaitForIdleAsync();

            Assert.Equal(
                (expectedEngine, chosenEngine, expectedLanguage),
                (heard!.Engine, heard.RequestedEngineId, heard.TranscriptLanguageCode));
        });
    }

    [Fact]
    public async Task CoordinatorPreAdmitsWorkerStartupPinsSharedEngineAndUpdatesHistoryLanguageOnFallbackAndMatchDictation()
    {
        await WithTempDirAsync(async dir =>
        {
            using var store = new MeetingStore(Path.Combine(dir, "Meetings"));
            using var historyStore = new SqliteHistoryStore(Path.Combine(dir, "history.db"));
            using var arbiter = new RuntimeResourceArbiter();

            var captureFactory = new FakeTrackCaptureFactory();
            var recorder = new WasapiMeetingRecorder(captureFactory, TimeProvider.System);
            var dictationActive = false;
            var resolveAttempt = 0;
            var parakeetEngine = new FakeEngine($"{ParakeetModelIds.Final}:cpu:in-process", "Parakeet text.");
            var whisperEngine = new FakeEngine($"{WhisperModelIds.Final}:cpu", "Swapped whisper text.");
            ITranscriptionEngine currentDictationEngine = parakeetEngine;
            var prefs = new MeetingPreferences(
                TranscriptEngineId: FinalAsrEngineChoices.WhisperPersistedValue,
                TranscriptLanguageCode: "ja");

            await using var coordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                recorder,
                store,
                historyStore,
                arbiter,
                () => currentDictationEngine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => dictationActive,
                () => arbiter.CurrentBackgroundToken,
                () => 30,
                GetMeetingPreferences: () => prefs,
                ResolvePassEngineAsync: (record, ct) =>
                {
                    var attempt = Interlocked.Increment(ref resolveAttempt);
                    if (attempt == 1 && !ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    // Simulate Whisper+Japanese falling back to Parakeet (Auto): EffectiveLanguageCode must be "auto", not "ja".
                    var effectiveLang = string.IsNullOrEmpty(record.RequestedEngineId)
                        ? record.TranscriptLanguageCode ?? "auto"
                        : LanguageCatalog.EffectiveRecognitionCode(FinalAsrEngine.Parakeet, record.TranscriptLanguageCode);
                    return Task.FromResult(new MeetingEnginePassResolution(
                        true,
                        currentDictationEngine,
                        FinalAsrEngine.Parakeet,
                        currentDictationEngine.EngineId,
                        record.RequestedEngineId,
                        FallbackNote: MeetingTranscriptEngineCatalog.BuildUnsupportedLanguageFallbackNote(
                            FinalAsrEngine.Parakeet,
                            FinalAsrEngine.Whisper,
                            "ja"),
                        DisposeEngineAfterPass: false,
                        EffectiveLanguageCode: effectiveLang));
                }));
            coordinator.DictationYieldPollDelayMs = 15;

            var start = await coordinator.StartMeetingAsync("Codex R1 Parity");
            Assert.True(start.Succeeded);
            captureFactory.Mic!.EmitTone(16_000, 0.35f);

            // Dictation active holds ResolvePassEngineAsync at 0 attempts before startup even begins.
            dictationActive = true;
            var stop = await coordinator.StopMeetingAsync();
            Assert.True(stop.Succeeded);
            await Task.Delay(50);
            Assert.Equal(0, resolveAttempt);

            // Release dictation: attempt 1 preempted+retried, attempt 2 succeeds with Parakeet + post-fallback "auto".
            dictationActive = false;
            await coordinator.WaitForIdleAsync();
            Assert.Equal(2, resolveAttempt);

            var ready = await store.TryGetAsync(stop.Record!.Id);
            Assert.NotNull(ready);
            Assert.Equal("auto", ready!.TranscriptLanguageCode);

            var history = await historyStore.GetAsync(ready.HistoryEntryId);
            Assert.NotNull(history);
            Assert.Null(history!.LanguageCode);

            // Reset preference to Match dictation ("null" engine and language) and re-transcribe:
            // TranscribeAgainAsync must clear old pinned language and accept null cleanly.
            prefs = new MeetingPreferences(TranscriptEngineId: null, TranscriptLanguageCode: null);
            Assert.True(await coordinator.TranscribeAgainAsync(ready.Id));
            await coordinator.WaitForIdleAsync();

            var matched = await store.TryGetAsync(ready.Id);
            Assert.NotNull(matched);
            Assert.Null(matched!.RequestedEngineId);
            Assert.Equal("auto", matched.TranscriptLanguageCode);

            // Switching shared dictation engine mid-pass fails instead of mixing Whisper under Parakeet metadata.
            using var swapStore = new MeetingStore(Path.Combine(dir, "SwapMeetings"));
            using var swapHistory = new SqliteHistoryStore(Path.Combine(dir, "swap-history.db"));
            using var swapArbiter = new RuntimeResourceArbiter();
            var swapFactory = new FakeTrackCaptureFactory();
            var swapRecorder = new WasapiMeetingRecorder(swapFactory, TimeProvider.System);
            ITranscriptionEngine? swapActiveEngine = null;
            var callbackParakeet = new FakeCallbackEngine(
                $"{ParakeetModelIds.Final}:cpu:in-process",
                "Parakeet piece.",
                () => swapActiveEngine = whisperEngine);
            swapActiveEngine = callbackParakeet;
            await using var swapCoordinator = new MeetingCoordinator(new MeetingCoordinatorEnvironment(
                swapRecorder,
                swapStore,
                swapHistory,
                swapArbiter,
                () => swapActiveEngine,
                () => FinalAsrEngine.Parakeet,
                _ => Task.FromResult<AudioDeviceId?>(null),
                () => [],
                MeetingWaveMixer.ReadMono16KhzWav,
                () => false,
                () => swapArbiter.CurrentBackgroundToken,
                () => 30));
            swapCoordinator.DictationYieldPollDelayMs = 15;
            var swapStart = await swapCoordinator.StartMeetingAsync("Mid-pass engine swap guard");
            Assert.True(swapStart.Succeeded);
            swapFactory.Mic!.EmitTone(16_000, 0.35f);
            swapFactory.System!.EmitTone(16_000, 0.35f);
            var swapStop = await swapCoordinator.StopMeetingAsync();
            Assert.True(swapStop.Succeeded);
            await swapCoordinator.WaitForIdleAsync();
            var swapResult = await swapStore.TryGetAsync(swapStop.Record!.Id);
            Assert.NotNull(swapResult);
            Assert.Equal(MeetingLifecycleState.Failed, swapResult!.State);

            using var cancelledCts = new CancellationTokenSource();
            await cancelledCts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MeetingTranscriptionWorkerFactory.TryStartCandidateForTestAsync(
                    new RuntimeWorkerTranscriptionOptions(
                        Path.Combine(dir, "MissingWorker.exe"),
                        dir,
                        RuntimeProviderKind.Cpu,
                        ParakeetModelPack.Quantized,
                        2,
                        CpuFallbackThreads: 2),
                    cancelledCts.Token));
        });
    }

    [Fact]
    public void PresentationOptionsAndFallbackCopyUseCleanLabelsWithoutRawIdsOrDashes()
    {
        Assert.Equal(
            [FinalAsrEngine.Parakeet, FinalAsrEngine.CohereLarge, FinalAsrEngine.CohereSmall, FinalAsrEngine.Whisper],
            MeetingTranscriptEngineCatalog.AllEngines);

        var parakeetLangs = MeetingTranscriptEngineOptions.BuildLanguageOptions(FinalAsrEngine.Parakeet);
        var whisperLangs = MeetingTranscriptEngineOptions.BuildLanguageOptions(FinalAsrEngine.Whisper);
        Assert.Equal(27, parakeetLangs.Count); // Match + Auto + 25 European languages
        Assert.True(whisperLangs.Count > parakeetLangs.Count);
        Assert.Null(parakeetLangs[0].LanguageCode);
        Assert.Equal(LanguageCatalog.AutomaticCode, parakeetLangs[1].LanguageCode);

        var missingHelper = MeetingTranscriptEngineOptions.FormatEngineHelperText(
            new MeetingPreferences(TranscriptEngineId: FinalAsrEngineChoices.WhisperPersistedValue),
            FinalAsrEngine.Parakeet,
            installedEngines: [FinalAsrEngine.Parakeet]);
        Assert.Equal("Whisper is not installed on this PC yet. Meetings will use Parakeet until downloaded.", missingHelper);

        var sampleRecord = MeetingRecord.CreateNew(
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            FinalAsrEngine.Parakeet,
            "Sample") with
        {
            State = MeetingLifecycleState.Ready,
            EngineId = $"{ParakeetModelIds.Final}:cuda",
            TranscriptEngineId = $"{ParakeetModelIds.Final}:cuda",
        };
        var transcribeAgainChoices = MeetingTranscriptEngineOptions.BuildTranscribeAgainChoices(
            sampleRecord,
            new MeetingPreferences(TranscriptEngineId: FinalAsrEngineChoices.WhisperPersistedValue),
            FinalAsrEngine.Parakeet,
            installedEngines: [FinalAsrEngine.Parakeet]);
        Assert.Equal(4, transcribeAgainChoices.Count);
        Assert.Equal(FinalAsrEngine.Whisper, transcribeAgainChoices[0].Engine);
        Assert.False(transcribeAgainChoices[0].IsInstalled);
        Assert.Contains("Not installed", transcribeAgainChoices[0].Label, StringComparison.Ordinal);
        Assert.Equal(FinalAsrEngine.Parakeet, transcribeAgainChoices[1].Engine);
        Assert.True(transcribeAgainChoices[1].IsCurrent);
        Assert.Equal("Parakeet (current)", transcribeAgainChoices[1].Label);

        var languageFallback = MeetingTranscriptEngineCatalog.BuildUnsupportedLanguageFallbackNote(
            FinalAsrEngine.Whisper,
            FinalAsrEngine.Parakeet,
            "ja");
        Assert.Contains("Whisper", languageFallback, StringComparison.Ordinal);
        Assert.Contains("Parakeet", languageFallback, StringComparison.Ordinal);
        Assert.Contains("Japanese", languageFallback, StringComparison.Ordinal);

        foreach (var text in new[]
                 {
                     missingHelper,
                     languageFallback,
                     MeetingFormatters.FormatDetailMetadata(sampleRecord),
                 })
        {
            Assert.DoesNotContain('\u2014', text);
            Assert.DoesNotContain('\u2013', text);
        }
    }

    [Fact]
    public void MeetingsPageAndDetailViewXamlExposeTranscriptEngineControlsWithinLineLimits()
    {
        var root = FindRepositoryRoot();
        var meetingsXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingTranscriptionView.xaml");
        var detailXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingDetailView.xaml");
        var mainMeetingsCs = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Meetings.cs");
        var mainMeetingEngineCs = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.MeetingEngine.cs");

        var meetingsDoc = XDocument.Load(meetingsXamlPath);
        var meetingsNames = meetingsDoc.Descendants()
            .Attributes(XamlNamespace + "Name")
            .Select(a => a.Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MeetingTranscriptEngineChangeButton", meetingsNames);
        Assert.Contains("MeetingTranscriptEngineHelperText", meetingsNames);
        Assert.Contains("MeetingTranscriptLanguageRow", meetingsNames);
        Assert.Contains("MeetingTranscriptLanguageComboBox", meetingsNames);
        Assert.Contains("MeetingTranscriptLanguageHelperText", meetingsNames);

        var detailDoc = XDocument.Load(detailXamlPath);
        var detailNames = detailDoc.Descendants()
            .Attributes(XamlNamespace + "Name")
            .Select(a => a.Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MeetingDetailTranscribeAgainButton", detailNames);
        Assert.Contains("MeetingTranscribeAgainFlyout", detailNames);

        Assert.True(File.Exists(mainMeetingEngineCs));
        Assert.True(File.ReadAllLines(mainMeetingsCs).Length < 950);
        Assert.True(File.ReadAllLines(mainMeetingEngineCs).Length < 950);
    }

    private static async Task WithTempDirAsync(Func<string, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"enviouswispr-wave9a-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await action(dir);
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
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

    private sealed class FakeTrackCaptureFactory : IMeetingTrackCaptureFactory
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

    private sealed class FakeEngine(string engineId, string transcriptText) : ITranscriptionEngine
    {
        public string EngineId => engineId;

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Transcript(audio.SessionId, transcriptText, EngineId));
    }

    private sealed class FakeCallbackEngine(string engineId, string transcriptText, Action onTranscribe) : ITranscriptionEngine
    {
        public string EngineId => engineId;

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            onTranscribe();
            return Task.FromResult(new Transcript(audio.SessionId, transcriptText, EngineId));
        }
    }

    private sealed class FakeDisposableEngine(string engineId, string transcriptText) : ITranscriptionEngine, IAsyncDisposable
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);

        public bool WasDisposed { get; private set; }

        public string EngineId => engineId;

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new Transcript(audio.SessionId, transcriptText, EngineId));
        }

        public ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
