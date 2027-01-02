using System.Text.Json.Nodes;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class JsonSettingsStoreTests
{
    [Fact]
    public async Task SaveThenLoadRestoresCurrentSettingsAndLeavesNoTemporaryFile()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var store = new JsonSettingsStore(Path.Combine(directory, "settings.json"));
            var expected = CreatePopulatedSettings();

            await store.SaveAsync(expected);
            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
            Assert.Equal(expected, result.Settings);
            Assert.Null(result.Error);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        });
    }

    [Fact]
    public async Task LoadCorruptJsonReturnsTypedSafeDefaultsWithoutChangingSource()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string corruptJson = "not-json";
            await File.WriteAllTextAsync(path, corruptJson);
            var store = new JsonSettingsStore(path);

            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Invalid, result.Status);
            Assert.Equal(SettingsFailedReadTests.UnreadDefaults, result.Settings);
            Assert.Equal(AppErrorCode.InvalidData, result.Error?.Code);
            Assert.Equal(corruptJson, await File.ReadAllTextAsync(path));
        });
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task LoadInvalidLegacyLaunchCountReturnsSafeDefaults(int launchCount)
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            await File.WriteAllTextAsync(path, LegacyJson(launchCount, hasCompletedOnboarding: false));
            var store = new JsonSettingsStore(path);

            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Invalid, result.Status);
            Assert.Equal(SettingsFailedReadTests.UnreadDefaults, result.Settings);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseOneSchemaWithoutLosingKnownValues()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacyJson = LegacyJson(launchCount: 9, hasCompletedOnboarding: true);
            await File.WriteAllTextAsync(path, legacyJson);
            var store = new JsonSettingsStore(path);

            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(1, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.Equal(9, result.Settings.LaunchCount);
            Assert.True(result.Settings.HasCompletedOnboarding);
            Assert.Equal(
                UserPreferences.Default with
                {
                    Dictation = DictationPreferences.Default with { PushToTalkGesture = "F8", EscapeRecoveryEnabled = false },
                    Polish = PolishPreferences.Default with { OpenAiAuthMode = OpenAiAuthMode.ApiKey },
                },
                result.Settings.Preferences);
            Assert.Equal(ReusableUserData.Empty.WithSnippets(SnippetStarters.All).WithHasSeededStarterSnippets(true), result.Settings.UserData);

            var persisted = await store.ResetAsync(result.Settings);
            Assert.True(persisted.PreservedPreviousData);
            Assert.Equal(legacyJson, await File.ReadAllTextAsync(path + ".previous"));
            Assert.Equal(SettingsLoadStatus.Loaded, (await store.LoadAsync()).Status);
        });
    }

    /// <summary>Undo after Escape is on for a new install only: a saved profile keeps what it has (#635).</summary>
    [Fact]
    public async Task ANewProfileOffersUndoAfterEscapeAndASavedOffStaysOff()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var store = new JsonSettingsStore(Path.Combine(directory, "settings.json"));
            var fresh = (await store.LoadAsync()).Settings;
            Assert.True(fresh.Preferences.Dictation.EscapeRecoveryEnabled);

            var off = fresh.Preferences.Dictation with { EscapeRecoveryEnabled = false };
            await store.SaveAsync(fresh with { Preferences = fresh.Preferences with { Dictation = off } });

            Assert.False((await store.LoadAsync()).Settings.Preferences.Dictation.EscapeRecoveryEnabled);
        });
    }

    /// <summary>"Use what’s on screen" is on for a profile saved before it existed, and a saved choice stays (#810).</summary>
    [Fact]
    public async Task ScreenReadingIsOnForAnOlderFileAndASavedChoiceStays()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            await File.WriteAllTextAsync(path, LegacyJson(launchCount: 1, hasCompletedOnboarding: true));
            var store = new JsonSettingsStore(path);
            var older = (await store.LoadAsync()).Settings;
            Assert.True(older.Preferences.ScreenAwarenessEnabled);

            await store.SaveAsync(older with
            {
                Preferences = older.Preferences with { ScreenAwarenessEnabled = false, ScreenSkippedApps = ["notepad"] },
            });
            var saved = (await store.LoadAsync()).Settings.Preferences;

            Assert.False(saved.ScreenAwarenessEnabled);
            Assert.Equal(["notepad"], saved.ScreenSkippedApps);
        });
    }

    /// <summary>History deletes nothing by age until a time is chosen, and a time already saved stays (#727).</summary>
    [Fact]
    public async Task ANewProfileKeepsHistoryUntilDeletedAndASavedTimeStays()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var store = new JsonSettingsStore(Path.Combine(directory, "settings.json"));
            var fresh = (await store.LoadAsync()).Settings;
            Assert.Equal(0, fresh.Preferences.History.RetentionDays);

            var month = fresh.Preferences.History with { RetentionDays = 30 };
            await store.SaveAsync(fresh with { Preferences = fresh.Preferences with { History = month } });

            Assert.Equal(30, (await store.LoadAsync()).Settings.Preferences.History.RetentionDays);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseTwoSettingsAndAddsMacParityDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string legacyJson =
                """
                {
                  "schemaVersion": 2,
                  "launchCount": 12,
                  "hasCompletedOnboarding": true,
                  "preferences": {
                    "dictation": { "finalEngine": "Whisper", "pushToTalkGesture": "Ctrl+F8" },
                    "polish": { "provider": "None", "modelId": null },
                    "history": { "isEnabled": true, "retentionDays": 30 },
                    "theme": "Dark"
                  },
                  "userData": {
                    "customWords": [{ "spokenForm": "envy wisper", "replacement": "EnviousWispr" }],
                    "snippets": []
                  }
                }
                """;
            await File.WriteAllTextAsync(path, legacyJson);

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(2, result.SourceSchemaVersion);
            Assert.Equal(12, result.Settings.LaunchCount);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.True(result.Settings.Preferences.Dictation.WordCorrectionEnabled);
            Assert.True(result.Settings.Preferences.Dictation.FillerRemovalEnabled);
            Assert.True(result.Settings.Preferences.Dictation.EmojiFormatterEnabled);
            Assert.False(result.Settings.Preferences.Dictation.SpokenPunctuationEnabled);
            Assert.Single(result.Settings.UserData.CustomWords);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseElevenSettingsWithDefaultOllamaEndpoint()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string legacyJson =
                """
                {
                  "schemaVersion": 3,
                  "launchCount": 13,
                  "hasCompletedOnboarding": true,
                  "preferences": {
                    "dictation": {
                      "finalEngine": "Parakeet",
                      "pushToTalkGesture": "F8",
                      "wordCorrectionEnabled": true,
                      "fillerRemovalEnabled": true,
                      "emojiFormatterEnabled": true,
                      "spokenPunctuationEnabled": false
                    },
                    "polish": { "provider": "Ollama", "modelId": "llama3.2" },
                    "history": { "isEnabled": true, "retentionDays": 30 },
                    "theme": "System"
                  },
                  "userData": { "customWords": [], "snippets": [] }
                }
                """;
            await File.WriteAllTextAsync(path, legacyJson);

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(3, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.Equal("llama3.2", result.Settings.Preferences.Polish.ModelId);
            Assert.Null(result.Settings.Preferences.Polish.OllamaEndpoint);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseThirteenSettingsWithMachineLocalMicrophoneDefault()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string legacyJson =
                """
                {
                  "schemaVersion": 4,
                  "launchCount": 14,
                  "hasCompletedOnboarding": true,
                  "preferences": {
                    "dictation": {
                      "finalEngine": "Automatic",
                      "pushToTalkGesture": "F8",
                      "wordCorrectionEnabled": true,
                      "fillerRemovalEnabled": true,
                      "emojiFormatterEnabled": true,
                      "spokenPunctuationEnabled": false
                    },
                    "polish": { "provider": "None", "modelId": null, "ollamaEndpoint": null },
                    "history": { "isEnabled": true, "retentionDays": 30 },
                    "theme": "System"
                  },
                  "userData": { "customWords": [], "snippets": [] }
                }
                """;
            await File.WriteAllTextAsync(path, legacyJson);

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(4, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.Equal(FinalAsrEngine.Parakeet, result.Settings.Preferences.Dictation.FinalEngine);
            Assert.Null(result.Settings.PreferredMicrophoneId);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseFourteenSettingsWithAutomaticWhisperLanguage()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 5 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root["preferences"]!["dictation"]!.AsObject().Remove("whisperLanguage");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(5, result.SourceSchemaVersion);
            Assert.Equal(LanguageCatalog.AutomaticCode, result.Settings.Preferences.Dictation.WhisperLanguage);
        });
    }

    /// <summary>A version-15 file, written before English spelling could be chosen, loads as American.</summary>
    [Fact]
    public async Task LoadMigratesPhaseFifteenSettingsAsAmericanSpelling()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 15 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root["preferences"]!["dictation"]!.AsObject().Remove("englishSpelling"));
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(15, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.Equal(EnglishSpelling.American, result.Settings.Preferences.Dictation.EnglishSpelling);
        });
    }

    /// <summary>
    /// A file written before the snippet keyword could be chosen loads with "backslash", the only
    /// word every snippet ever needed, and keeps its snippets.
    /// </summary>
    [Fact]
    public async Task LoadMigratesPhaseSeventeenSettingsWithTheBackslashKeyword()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 17 };
            var json = System.Text.Json.JsonSerializer.Serialize(legacy, JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root["userData"]!.AsObject().Remove("snippetKeyword"));
            Assert.NotEmpty(root["userData"]!["snippets"]!.AsArray());
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(17, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            Assert.Equal("backslash", result.Settings.UserData.SnippetKeyword);
            Assert.Equal(legacy.UserData.Snippets, result.Settings.UserData.Snippets);
        });
    }

    /// <summary>A chosen keyword survives a save and a load, as a member of the file.</summary>
    [Fact]
    public async Task AChosenSnippetKeywordRoundTrips()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(path);
            var settings = AppSettings.Default with
            {
                UserData = new ReusableUserData([], [new SnippetEntry("my email", "sam@example.com")], "insert"),
            };

            await store.SaveAsync(settings);
            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
            Assert.Equal("insert", result.Settings.UserData.SnippetKeyword);
            Assert.Equal("insert", JsonNode.Parse(await File.ReadAllTextAsync(path))!["userData"]!["snippetKeyword"]!.GetValue<string>());
        });
    }

    /// <summary>British survives a save and a load at the current version.</summary>
    [Fact]
    public async Task BritishSpellingRoundTrips()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var store = new JsonSettingsStore(Path.Combine(directory, "settings.json"));
            var settings = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with
                {
                    Dictation = AppSettings.Default.Preferences.Dictation with { EnglishSpelling = EnglishSpelling.British },
                },
            };

            await store.SaveAsync(settings);
            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
            Assert.Equal(EnglishSpelling.British, result.Settings.Preferences.Dictation.EnglishSpelling);
        });
    }

    /// <summary>
    /// A settings file written before the release-notes mark existed still loads, and gains it.
    /// </summary>
    /// <remarks>
    /// A NEW FIELD IS A NEW SCHEMA EVEN WHEN IT HAS A DEFAULT, and the cost of getting that wrong is
    /// paid by somebody rolling BACK. This store refuses a file it does not recognise, so a
    /// version-11 app reading a version-11 file carrying lastSeenReleaseNotes would treat it as
    /// corruption and reset every choice the person had made. Bumping the number makes that older app
    /// refuse it politely instead, as a newer schema it cannot read.
    /// </remarks>
    [Fact]
    public async Task LoadMigratesASettingsFileWrittenBeforeTheReleaseNotesMark()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 11 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root.Remove("lastSeenReleaseNotes");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var store = new JsonSettingsStore(path);
            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(11, result.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
            // NULL IS THE ANSWER SOMEBODY UPGRADING SHOULD GET: they have not read this build's notes.
            Assert.Null(result.Settings.LastSeenReleaseNotes);

            // AND IT SURVIVES A ROUND TRIP, which is the half a migration test usually forgets.
            await store.SaveAsync(result.Settings with { LastSeenReleaseNotes = "EnviousWispr 9.9.9" });
            var reloaded = await new JsonSettingsStore(path).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.Equal("EnviousWispr 9.9.9", reloaded.Settings.LastSeenReleaseNotes);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseSeventeenSettingsWithPrivateObservabilityDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 6 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root.Remove("observability");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(6, result.SourceSchemaVersion);
            Assert.Equal(ObservabilityPreferences.Default, result.Settings.Observability);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseTwentyThreeSettingsWithMacAppearanceDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 7 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root["preferences"]!.AsObject().Remove("livePreviewEnabled");
            root["preferences"]!.AsObject().Remove("overlayPosition");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(7, result.SourceSchemaVersion);
            Assert.False(result.Settings.Preferences.LivePreviewEnabled);
            Assert.Equal(OverlayPillPosition.Top, result.Settings.Preferences.OverlayPosition);
        });
    }

    [Fact]
    public async Task LoadMigratesPhaseTwentyFourSettingsWithPillAndSoundDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 8 };
            var json = System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            var preferences = root["preferences"]!.AsObject();
            preferences.Remove("pillDesignWithoutWords");
            preferences.Remove("pillDesignWithWords");
            preferences.Remove("playRecordingSounds");
            preferences.Remove("recordingSoundPairing");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(8, result.SourceSchemaVersion);
            Assert.Equal(RecordingPillDesign.Classic, result.Settings.Preferences.PillDesignWithoutWords);
            Assert.Equal(RecordingPillDesign.ReadingWell, result.Settings.Preferences.PillDesignWithWords);
            Assert.True(result.Settings.Preferences.PlayRecordingSounds);
            Assert.Equal(RecordingSoundPairing.WhisperTick, result.Settings.Preferences.RecordingSoundPairing);
        });
    }

    [Fact]
    public async Task PlayRecordingSoundsDefaultsToTrueAndPreservesExplicitFalse()
    {
        Assert.True(UserPreferences.Default.PlayRecordingSounds);

        await WithTestDirectoryAsync(async directory =>
        {
            var missingKeyPath = Path.Combine(directory, "missing.json");
            await new JsonSettingsStore(missingKeyPath).SaveAsync(AppSettings.Default);
            var missingJson = await File.ReadAllTextAsync(missingKeyPath);
            var missingRoot = JsonNode.Parse(missingJson)!.AsObject();
            missingRoot["preferences"]!.AsObject().Remove("playRecordingSounds");
            await File.WriteAllTextAsync(missingKeyPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var loadedMissing = await new JsonSettingsStore(missingKeyPath).LoadAsync();
            Assert.True(loadedMissing.Settings.Preferences.PlayRecordingSounds);

            var explicitFalsePath = Path.Combine(directory, "explicit-false.json");
            var falseSettings = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with { PlayRecordingSounds = false },
            };
            await new JsonSettingsStore(explicitFalsePath).SaveAsync(falseSettings);

            var loadedFalse = await new JsonSettingsStore(explicitFalsePath).LoadAsync();
            Assert.False(loadedFalse.Settings.Preferences.PlayRecordingSounds);
        });
    }

    [Fact]
    public async Task LoadRejectsFutureSchemaWithoutChangingSource()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string futureJson = "{\"schemaVersion\":999,\"futureValue\":true}";
            await File.WriteAllTextAsync(path, futureJson);
            var store = new JsonSettingsStore(path);

            var result = await store.LoadAsync();

            Assert.Equal(SettingsLoadStatus.NewerVersion, result.Status);
            Assert.Equal(999, result.SourceSchemaVersion);
            Assert.Equal(AppErrorCode.NewerSchema, result.Error?.Code);
            Assert.Equal(futureJson, await File.ReadAllTextAsync(path));
        });
    }

    [Fact]
    public async Task ResetPreservesPreviousBytesAndWritesValidatedDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            const string corruptJson = "{broken";
            await File.WriteAllTextAsync(path, corruptJson);
            var store = new JsonSettingsStore(path);

            var expectedDefaultAfterReset = AppSettings.Default with
            {
                UserData = ReusableUserData.Empty.WithHasSeededStarterSnippets(true),
            };
            var reset = await store.ResetAsync(expectedDefaultAfterReset);

            Assert.True(reset.PreservedPreviousData);
            Assert.Equal(corruptJson, await File.ReadAllTextAsync(path + ".previous"));
            var loaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
            Assert.Equal(expectedDefaultAfterReset, loaded.Settings);
        });
    }

    [Fact]
    public async Task LoadMigratesPreviousSettingsWithMacKeybindDefaults()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "settings.json");
            var legacy = CreatePopulatedSettings() with { SchemaVersion = 9 };
            var root = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions))!.AsObject();
            var dictation = root["preferences"]!["dictation"]!.AsObject();
            dictation.Remove("recordingMode");
            dictation.Remove("cancelGesture");
            dictation.Remove("escapeRecoveryEnabled");
            dictation.Remove("quickAddGesture");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonSettingsStore(path).LoadAsync();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(9, result.SourceSchemaVersion);
            Assert.Equal(DictationRecordingMode.PushToTalk, result.Settings.Preferences.Dictation.RecordingMode);
            Assert.Equal("Escape", result.Settings.Preferences.Dictation.CancelGesture);
            Assert.False(result.Settings.Preferences.Dictation.EscapeRecoveryEnabled);
            Assert.Equal("Ctrl+Alt+W", result.Settings.Preferences.Dictation.QuickAddGesture);
        });
    }

    [Fact]
    public async Task LoadMigratesVersionThirtySmartInsertionDefaultWhilePreservingExplicitFalse()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "settings-v30-missing.json");
            var baseV30 = CreatePopulatedSettings() with { SchemaVersion = 30 };
            var missingRoot = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(
                baseV30,
                JsonSettingsStore.SerializerOptions))!.AsObject();
            missingRoot["preferences"]!.AsObject().Remove("smartInsertionEnabled");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var migratedMissing = await new JsonSettingsStore(missingPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedMissing.Status);
            Assert.Equal(30, migratedMissing.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedMissing.Settings.SchemaVersion);
            Assert.True(migratedMissing.Settings.Preferences.SmartInsertionEnabled);

            var explicitFalsePath = Path.Combine(directory, "settings-v30-false.json");
            var falseV30 = CreatePopulatedSettings() with
            {
                SchemaVersion = 30,
                Preferences = CreatePopulatedSettings().Preferences with { SmartInsertionEnabled = false },
            };
            await File.WriteAllTextAsync(
                explicitFalsePath,
                System.Text.Json.JsonSerializer.Serialize(falseV30, JsonSettingsStore.SerializerOptions));

            var migratedFalse = await new JsonSettingsStore(explicitFalsePath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedFalse.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedFalse.Settings.SchemaVersion);
            Assert.False(migratedFalse.Settings.Preferences.SmartInsertionEnabled);
        });
    }

    [Fact]
    public async Task LoadMigratesVersionThirtyOneOtherAudioDefaultWhilePreservingExplicitChoiceAndChannels()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "settings-v31-missing.json");
            var baseV31 = CreatePopulatedSettings() with { SchemaVersion = 31 };
            var missingRoot = System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(baseV31, JsonSettingsStore.SerializerOptions))!.AsObject();
            missingRoot["preferences"]!.AsObject().Remove("otherAudioBehavior");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var migratedMissing = await new JsonSettingsStore(missingPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedMissing.Status);
            Assert.Equal(31, migratedMissing.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedMissing.Settings.SchemaVersion);
            Assert.Equal(OtherAudioBehavior.Off, migratedMissing.Settings.Preferences.OtherAudioBehavior);

            var explicitPausePath = Path.Combine(directory, "settings-v31-pause.json");
            var pauseV31 = CreatePopulatedSettings() with
            {
                SchemaVersion = 31,
                Preferences = CreatePopulatedSettings().Preferences with
                {
                    OtherAudioBehavior = OtherAudioBehavior.Pause,
                    InputChannelByDeviceId = new Dictionary<string, int> { ["mic-2ch"] = 1 },
                },
            };
            await File.WriteAllTextAsync(
                explicitPausePath,
                System.Text.Json.JsonSerializer.Serialize(pauseV31, JsonSettingsStore.SerializerOptions));

            var migratedPause = await new JsonSettingsStore(explicitPausePath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedPause.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedPause.Settings.SchemaVersion);
            Assert.Equal(OtherAudioBehavior.Pause, migratedPause.Settings.Preferences.OtherAudioBehavior);
            Assert.Equal(1, migratedPause.Settings.Preferences.InputChannelByDeviceId!["mic-2ch"]);

            var invalidBehaviorPath = Path.Combine(directory, "settings-invalid-other-audio.json");
            var invalidRoot = System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(CreatePopulatedSettings(), JsonSettingsStore.SerializerOptions))!.AsObject();
            invalidRoot["preferences"]!.AsObject()["otherAudioBehavior"] = 999;
            await File.WriteAllTextAsync(invalidBehaviorPath, invalidRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var invalidResult = await new JsonSettingsStore(invalidBehaviorPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Invalid, invalidResult.Status);
        });
    }

    [Fact]
    public async Task LoadMigratesVersionThirtyThreePowerShortcutsDefaultsAndPreservesExplicitChoices()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "settings-v33-missing.json");
            var baseV33 = CreatePopulatedSettings() with { SchemaVersion = 33 };
            var missingRoot = System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(baseV33, JsonSettingsStore.SerializerOptions))!.AsObject();
            var dictationObject = missingRoot["preferences"]!["dictation"]!.AsObject();
            dictationObject.Remove("recordUnpolishedGesture");
            dictationObject.Remove("recordTranslateGesture");
            dictationObject.Remove("translationTargetLanguage");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var migratedMissing = await new JsonSettingsStore(missingPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedMissing.Status);
            Assert.Equal(33, migratedMissing.SourceSchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedMissing.Settings.SchemaVersion);
            Assert.Equal(string.Empty, migratedMissing.Settings.Preferences.Dictation.RecordUnpolishedGesture);
            Assert.Equal(string.Empty, migratedMissing.Settings.Preferences.Dictation.RecordTranslateGesture);
            Assert.Equal("en", migratedMissing.Settings.Preferences.Dictation.TranslationTargetLanguage);

            var explicitPath = Path.Combine(directory, "settings-v33-explicit.json");
            var explicitV33 = CreatePopulatedSettings() with
            {
                SchemaVersion = 33,
                Preferences = CreatePopulatedSettings().Preferences with
                {
                    Dictation = CreatePopulatedSettings().Preferences.Dictation with
                    {
                        RecordUnpolishedGesture = "F9",
                        RecordTranslateGesture = "Ctrl+Shift+T",
                        TranslationTargetLanguage = "es",
                    },
                },
            };
            await File.WriteAllTextAsync(
                explicitPath,
                System.Text.Json.JsonSerializer.Serialize(explicitV33, JsonSettingsStore.SerializerOptions));

            var migratedExplicit = await new JsonSettingsStore(explicitPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedExplicit.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedExplicit.Settings.SchemaVersion);
            Assert.Equal("F9", migratedExplicit.Settings.Preferences.Dictation.RecordUnpolishedGesture);
            Assert.Equal("Ctrl+Shift+T", migratedExplicit.Settings.Preferences.Dictation.RecordTranslateGesture);
            Assert.Equal("es", migratedExplicit.Settings.Preferences.Dictation.TranslationTargetLanguage);

            var invalidTargetPath = Path.Combine(directory, "settings-invalid-translate-target.json");
            var invalidTargetRoot = System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(CreatePopulatedSettings(), JsonSettingsStore.SerializerOptions))!.AsObject();
            invalidTargetRoot["preferences"]!["dictation"]!.AsObject()["translationTargetLanguage"] = "auto";
            await File.WriteAllTextAsync(invalidTargetPath, invalidTargetRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            Assert.Equal(SettingsLoadStatus.Invalid, (await new JsonSettingsStore(invalidTargetPath).LoadAsync()).Status);

            var clashPath = Path.Combine(directory, "settings-clash-unpolished.json");
            var clashRoot = System.Text.Json.Nodes.JsonNode.Parse(
                System.Text.Json.JsonSerializer.Serialize(CreatePopulatedSettings(), JsonSettingsStore.SerializerOptions))!.AsObject();
            clashRoot["preferences"]!["dictation"]!.AsObject()["recordUnpolishedGesture"] = "Ctrl+F8";
            await File.WriteAllTextAsync(clashPath, clashRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            Assert.Equal(SettingsLoadStatus.Invalid, (await new JsonSettingsStore(clashPath).LoadAsync()).Status);
        });
    }

    [Fact]
    public async Task MeetingSummaryEgMRoundTripsCleanlyWhileDictationPolishEgMIsRejected()
    {
        await WithTestDirectoryAsync(async directory =>
        {
            var validPath = Path.Combine(directory, "settings-egm-meeting.json");
            var store = new JsonSettingsStore(validPath);
            var settings = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with
                {
                    Meetings = new MeetingPreferences(
                        SummaryProvider: PolishProvider.EgM,
                        SummaryModelId: EgMModelCatalog.ModelId),
                },
            };

            await store.SaveAsync(settings);
            var loaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
            Assert.Equal(PolishProvider.EgM, loaded.Settings.Preferences.EffectiveMeetings.SummaryProvider);
            Assert.Equal(EgMModelCatalog.ModelId, loaded.Settings.Preferences.EffectiveMeetings.SummaryModelId);

            // Portable profile export/import roundtrip preserves MeetingSummary EgM.
            var profilePath = Path.Combine(directory, "profile-egm.json");
            var profileService = new JsonPortableProfileService();
            var exported = await profileService.ExportAsync(settings.ToPortableProfile(), profilePath);
            Assert.True(exported.Succeeded);
            var imported = await profileService.ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.Equal(PolishProvider.EgM, imported.Profile!.Preferences.EffectiveMeetings.SummaryProvider);

            // Dictation AI Polish must never accept PolishProvider.EgM.
            var invalidDictationSettings = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with
                {
                    Polish = new PolishPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId),
                },
            };
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(invalidDictationSettings));

            var tamperedJson = System.Text.Json.JsonSerializer.Serialize(
                invalidDictationSettings,
                JsonSettingsStore.SerializerOptions);
            var tamperedPath = Path.Combine(directory, "settings-egm-polish-tampered.json");
            await File.WriteAllTextAsync(tamperedPath, tamperedJson);

            var tamperedLoaded = await new JsonSettingsStore(tamperedPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Invalid, tamperedLoaded.Status);
            Assert.NotEqual(PolishProvider.EgM, tamperedLoaded.Settings.Preferences.Polish.Provider);
        });
    }

    internal static AppSettings CreatePopulatedSettings() => AppSettings.Default with
    {
        LaunchCount = 7,
        HasCompletedOnboarding = true,
        PreferredMicrophoneId = "synthetic-device-id",
        Observability = new ObservabilityPreferences(
            LocalDiagnosticsEnabled: false,
            DiagnosticRetentionDays: 7,
            ShareAnonymousTelemetry: true),
        Preferences = UserPreferences.Default with
        {
            Dictation = new DictationPreferences(
                FinalAsrEngine.Whisper,
                "Ctrl+F8",
                WordCorrectionEnabled: false,
                FillerRemovalEnabled: false,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: true,
                WhisperLanguage: "fr"),
            Polish = new PolishPreferences(
                PolishProvider.Ollama,
                "qwen3:4b",
                "http://127.0.0.1:11434",
                S1Control: new S1ControlSettings(S1Styling.Casual, S1Structure.Prose, S1Context.Email)),
            History = new HistoryPreferences(IsEnabled: false, RetentionDays: 14),
            Theme = AppTheme.Dark,
            LivePreviewEnabled = true,
            OverlayPosition = OverlayPillPosition.Bottom,
            PillDesignWithoutWords = RecordingPillDesign.LevelRail,
            PillDesignWithWords = RecordingPillDesign.ReadingWell,
            PlayRecordingSounds = true,
            RecordingSoundPairing = RecordingSoundPairing.AirGlint,
        },
        UserData = new ReusableUserData(
            [new CustomWordEntry("envy wisper", "EnviousWispr")],
            [new SnippetEntry("signature", "Kind regards")],
            // NOT THE DEFAULT, so a round trip that dropped the member would read back a different word.
            "insert",
            hasSeededStarterSnippets: true),
    };

    internal static async Task WithTestDirectoryAsync(Func<string, Task> test)
    {
        var path = Path.Combine(Path.GetTempPath(), "EnviousWispr.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            await test(path);
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static string LegacyJson(int launchCount, bool hasCompletedOnboarding) =>
        $$"""
        {
          "schemaVersion": 1,
          "launchCount": {{launchCount}},
          "hasCompletedOnboarding": {{hasCompletedOnboarding.ToString().ToLowerInvariant()}}
        }
        """;
}
