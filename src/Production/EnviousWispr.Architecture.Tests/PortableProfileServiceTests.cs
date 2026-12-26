using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class PortableProfileServiceTests
{
    /// <summary>A profile with a keyless cancel or Add-a-word key is refused before anything is applied. Ref: #66.</summary>
    /// <remarks>
    /// THE HOOK REFUSES BOTH, AND WITH THEM THE WHOLE HOOK, so importing one would leave dictation dead at the next
    /// launch. The recording key may be a set; the other two may not.
    /// </remarks>
    [Theory]
    [InlineData("Ctrl+Shift", "Ctrl+Alt+W", PortableProfileImportStatus.Invalid)]
    [InlineData("Escape", "Shift+Win", PortableProfileImportStatus.Invalid)]
    [InlineData("Escape", "Ctrl+Alt+W", PortableProfileImportStatus.Imported)]
    public async Task AProfileCannotBringInAKeylessCancelOrAddAWordKey(string cancel, string quickAdd, PortableProfileImportStatus expected)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var settings = JsonSettingsStoreTests.CreatePopulatedSettings();
            settings = settings with
            {
                Preferences = settings.Preferences with
                {
                    Dictation = settings.Preferences.Dictation with
                    {
                        PushToTalkGesture = "Ctrl+Win",
                        CancelGesture = cancel,
                        QuickAddGesture = quickAdd,
                    },
                },
            };
            var service = new JsonPortableProfileService();

            Assert.True((await service.ExportAsync(settings.ToPortableProfile(), path)).Succeeded);
            Assert.Equal(expected, (await service.ImportAsync(path)).Status);
        });
    }

    [Fact]
    public async Task ExportThenImportRoundTripsPortableDataOnly()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var settings = JsonSettingsStoreTests.CreatePopulatedSettings();
            var service = new JsonPortableProfileService();

            var exportResult = await service.ExportAsync(settings.ToPortableProfile(), path);
            var importResult = await service.ImportAsync(path);

            Assert.True(exportResult.Succeeded);
            Assert.Equal(PortableProfileImportStatus.Imported, importResult.Status);
            Assert.Equal(settings.ToPortableProfile(), importResult.Profile);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var propertyNames = DescendantPropertyNames(document.RootElement).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("launchCount", propertyNames);
            Assert.DoesNotContain("hasCompletedOnboarding", propertyNames);
            Assert.DoesNotContain("preferredMicrophoneId", propertyNames);
            Assert.DoesNotContain("credential", propertyNames);
            Assert.DoesNotContain("apiKey", propertyNames);
            Assert.DoesNotContain("secret", propertyNames);
            Assert.DoesNotContain("transcript", propertyNames);
            Assert.DoesNotContain("historyEntries", propertyNames);
            Assert.DoesNotContain("clipboard", propertyNames);
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        });
    }

    [Fact]
    public async Task ImportRejectsUnknownFieldsAndFutureVersions()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var service = new JsonPortableProfileService();
            var invalidPath = Path.Combine(directory, "invalid.json");
            await File.WriteAllTextAsync(
                invalidPath,
                "{\"schemaVersion\":1,\"apiKey\":\"must-not-import\"}");
            var futurePath = Path.Combine(directory, "future.json");
            await File.WriteAllTextAsync(futurePath, "{\"schemaVersion\":999}");

            var invalid = await service.ImportAsync(invalidPath);
            var future = await service.ImportAsync(futurePath);

            Assert.Equal(PortableProfileImportStatus.Invalid, invalid.Status);
            Assert.Equal(AppErrorCode.InvalidData, invalid.Error?.Code);
            Assert.Equal(PortableProfileImportStatus.NewerVersion, future.Status);
            Assert.Equal(AppErrorCode.NewerSchema, future.Error?.Code);
        });
    }

    [Fact]
    public async Task ImportMigratesPhaseTwoPortableProfileDefaults()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            const string legacyJson =
                """
                {
                  "schemaVersion": 1,
                  "preferences": {
                    "dictation": { "finalEngine": "Parakeet", "pushToTalkGesture": "F8" },
                    "polish": { "provider": "None", "modelId": null },
                    "history": { "isEnabled": true, "retentionDays": 30 },
                    "theme": "System"
                  },
                  "userData": { "customWords": [], "snippets": [] }
                }
                """;
            await File.WriteAllTextAsync(path, legacyJson);

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.True(result.Profile?.Preferences.Dictation.WordCorrectionEnabled);
            Assert.True(result.Profile?.Preferences.Dictation.FillerRemovalEnabled);
            Assert.True(result.Profile?.Preferences.Dictation.EmojiFormatterEnabled);
            Assert.False(result.Profile?.Preferences.Dictation.SpokenPunctuationEnabled);
        });
    }

    [Fact]
    public async Task ImportMigratesPhaseElevenProfileWithDefaultOllamaEndpoint()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            const string legacyJson =
                """
                {
                  "schemaVersion": 2,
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

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.Equal("llama3.2", result.Profile?.Preferences.Polish.ModelId);
            Assert.Null(result.Profile?.Preferences.Polish.OllamaEndpoint);
        });
    }

    [Fact]
    public async Task ImportMigratesPhaseFourteenProfileWithAutomaticWhisperLanguage()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(
                current with { SchemaVersion = 3 },
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root["preferences"]!["dictation"]!.AsObject().Remove("whisperLanguage");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(LanguageCatalog.AutomaticCode, result.Profile?.Preferences.Dictation.WhisperLanguage);
        });
    }

    /// <summary>A profile carries the snippet keyword with the snippets it belongs to.</summary>
    [Fact]
    public async Task AProfileCarriesTheSnippetKeyword()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var profile = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            Assert.Equal("insert", profile.UserData.SnippetKeyword);
            var service = new JsonPortableProfileService();

            Assert.True((await service.ExportAsync(profile, path)).Succeeded);
            var imported = await service.ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.Equal("insert", imported.Profile?.UserData.SnippetKeyword);
            Assert.Equal("insert", AppSettings.Default.Apply(imported.Profile!).UserData.SnippetKeyword);
        });
    }

    /// <summary>A version-11 profile, exported before the keyword could be chosen, imports with "backslash".</summary>
    [Fact]
    public async Task ImportMigratesVersionElevenProfileWithTheBackslashKeyword()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(current with { SchemaVersion = 11 }, JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root["userData"]!.AsObject().Remove("snippetKeyword"));
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.Equal("backslash", result.Profile?.UserData.SnippetKeyword);
            Assert.Equal(current.UserData.Snippets, result.Profile?.UserData.Snippets);
        });
    }

    [Fact]
    public async Task ImportMigratesVersionTwelveProfileWithDefaultCasualMode()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(current with { SchemaVersion = 12 }, JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root["preferences"]!["dictation"]!.AsObject().Remove("casualModeEnabled"));
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.False(result.Profile?.Preferences.Dictation.CasualModeEnabled);
        });
    }

    /// <summary>A version-9 profile, exported before English spelling existed, imports as American.</summary>
    [Fact]
    public async Task ImportMigratesVersionNineProfileAsAmericanSpelling()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(
                current with { SchemaVersion = 9 },
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root["preferences"]!["dictation"]!.AsObject().Remove("englishSpelling"));
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.Equal(EnglishSpelling.American, result.Profile?.Preferences.Dictation.EnglishSpelling);
        });
    }

    [Fact]
    public async Task ImportMigratesPhaseTwentyThreeProfileWithMacAppearanceDefaults()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(
                current with { SchemaVersion = 4 },
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root["preferences"]!.AsObject().Remove("livePreviewEnabled");
            root["preferences"]!.AsObject().Remove("overlayPosition");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.False(result.Profile?.Preferences.LivePreviewEnabled);
            Assert.Equal(OverlayPillPosition.Top, result.Profile?.Preferences.OverlayPosition);
        });
    }

    [Fact]
    public async Task ImportMigratesPhaseTwentyFourProfileWithPillAndSoundDefaults()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var current = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();
            var json = JsonSerializer.Serialize(
                current with { SchemaVersion = 5 },
                JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            var preferences = root["preferences"]!.AsObject();
            preferences.Remove("pillDesignWithoutWords");
            preferences.Remove("pillDesignWithWords");
            preferences.Remove("playRecordingSounds");
            preferences.Remove("recordingSoundPairing");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.Equal(RecordingPillDesign.Classic, result.Profile?.Preferences.PillDesignWithoutWords);
            Assert.Equal(RecordingPillDesign.ReadingWell, result.Profile?.Preferences.PillDesignWithWords);
            Assert.True(result.Profile?.Preferences.PlayRecordingSounds);
            Assert.Equal(RecordingSoundPairing.WhisperTick, result.Profile?.Preferences.RecordingSoundPairing);
        });
    }

    [Fact]
    public async Task ImportDefaultsPlayRecordingSoundsToTrueWhenMissingAndPreservesExplicitFalse()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var service = new JsonPortableProfileService();
            var missingPath = Path.Combine(directory, "missing-sound.enviouswispr-profile.json");
            await service.ExportAsync(AppSettings.Default.ToPortableProfile(), missingPath);
            var root = JsonNode.Parse(await File.ReadAllTextAsync(missingPath))!.AsObject();
            root["preferences"]!.AsObject().Remove("playRecordingSounds");
            await File.WriteAllTextAsync(path: missingPath, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var importedMissing = await service.ImportAsync(missingPath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedMissing.Status);
            Assert.True(importedMissing.Profile?.Preferences.PlayRecordingSounds);

            var falsePath = Path.Combine(directory, "false-sound.enviouswispr-profile.json");
            var falseSettings = AppSettings.Default with
            {
                Preferences = AppSettings.Default.Preferences with { PlayRecordingSounds = false },
            };
            await service.ExportAsync(falseSettings.ToPortableProfile(), falsePath);

            var importedFalse = await service.ImportAsync(falsePath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedFalse.Status);
            Assert.False(importedFalse.Profile?.Preferences.PlayRecordingSounds);
        });
    }

    [Fact]
    public void ApplyingImportedProfilePreservesMachineLocalLifecycleState()
    {
        var current = AppSettings.Default with
        {
            LaunchCount = 42,
            HasCompletedOnboarding = true,
            PreferredMicrophoneId = "machine-local-microphone",
            Observability = new ObservabilityPreferences(
                LocalDiagnosticsEnabled: false,
                DiagnosticRetentionDays: 3,
                ShareAnonymousTelemetry: false),
        };
        var imported = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile();

        // The imported keep time is shorter than this PC's; the person has said yes to it (#651).
        var applied = current.Apply(imported, shorterKeepTimeAccepted: true);

        Assert.Equal(42, applied.LaunchCount);
        Assert.True(applied.HasCompletedOnboarding);
        Assert.Equal("machine-local-microphone", applied.PreferredMicrophoneId);
        Assert.Equal(current.Observability, applied.Observability);
        Assert.Equal(imported.Preferences, applied.Preferences);
        Assert.Equal(imported.UserData, applied.UserData);
    }

    [Fact]
    public async Task ImportMigratesPreviousProfileWithMacKeybindDefaults()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var legacy = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile() with
            {
                SchemaVersion = 6,
            };
            var root = JsonNode.Parse(JsonSerializer.Serialize(
                legacy,
                JsonSettingsStore.SerializerOptions))!.AsObject();
            var dictation = root["preferences"]!["dictation"]!.AsObject();
            dictation.Remove("recordingMode");
            dictation.Remove("cancelGesture");
            dictation.Remove("escapeRecoveryEnabled");
            dictation.Remove("quickAddGesture");
            await File.WriteAllTextAsync(path, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var result = await new JsonPortableProfileService().ImportAsync(path);

            Assert.Equal(PortableProfileImportStatus.Imported, result.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, result.Profile?.SchemaVersion);
            Assert.Equal("Escape", result.Profile?.Preferences.Dictation.CancelGesture);
            Assert.Equal("Ctrl+Alt+W", result.Profile?.Preferences.Dictation.QuickAddGesture);
        });
    }

    [Fact]
    public async Task ImportPreservesEmptySnippetsFromOlderProfileAcrossRestart()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var profilePath = Path.Combine(directory, "legacy-empty-snippets.json");
            var legacy = (AppSettings.Default with
            {
                UserData = ReusableUserData.Empty,
            }).ToPortableProfile() with
            {
                SchemaVersion = 21,
            };
            var root = JsonNode.Parse(JsonSerializer.Serialize(legacy, JsonSettingsStore.SerializerOptions))!.AsObject();
            root["userData"]!.AsObject().Remove("hasSeededStarterSnippets");
            await File.WriteAllTextAsync(profilePath, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var imported = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.NotNull(imported.Profile);
            Assert.True(imported.Profile!.UserData.HasSeededStarterSnippets);
            Assert.Empty(imported.Profile.UserData.Snippets);

            var applied = AppSettings.Default.Apply(imported.Profile);
            var settingsPath = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(settingsPath);
            await store.SaveAsync(applied);

            var reloaded = await store.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
            Assert.True(reloaded.Settings.UserData.HasSeededStarterSnippets);
            Assert.Empty(reloaded.Settings.UserData.Snippets);
        });
    }

    [Fact]
    public async Task ImportMigratesVersionTwentyThreeSmartInsertionDefaultWhilePreservingExplicitFalse()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "profile-v23-missing.json");
            var legacy = AppSettings.Default.ToPortableProfile() with { SchemaVersion = 23 };
            var missingRoot = JsonNode.Parse(JsonSerializer.Serialize(legacy, JsonSettingsStore.SerializerOptions))!.AsObject();
            missingRoot["preferences"]!.AsObject().Remove("smartInsertionEnabled");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var importedMissing = await new JsonPortableProfileService().ImportAsync(missingPath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedMissing.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedMissing.Profile?.SchemaVersion);
            Assert.True(importedMissing.Profile?.Preferences.SmartInsertionEnabled);

            var explicitFalsePath = Path.Combine(directory, "profile-v23-false.json");
            var legacyFalse = (AppSettings.Default with
            {
                Preferences = UserPreferences.Default with { SmartInsertionEnabled = false },
            }).ToPortableProfile() with
            {
                SchemaVersion = 23,
            };
            await File.WriteAllTextAsync(
                explicitFalsePath,
                JsonSerializer.Serialize(legacyFalse, JsonSettingsStore.SerializerOptions));

            var importedFalse = await new JsonPortableProfileService().ImportAsync(explicitFalsePath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedFalse.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedFalse.Profile?.SchemaVersion);
            Assert.False(importedFalse.Profile?.Preferences.SmartInsertionEnabled);
        });
    }

    [Fact]
    public async Task ImportMigratesVersionTwentyFourOtherAudioDefaultWhilePreservingExplicitChoice()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "profile-v24-missing.json");
            var legacy = AppSettings.Default.ToPortableProfile() with { SchemaVersion = 24 };
            var missingRoot = JsonNode.Parse(JsonSerializer.Serialize(legacy, JsonSettingsStore.SerializerOptions))!.AsObject();
            missingRoot["preferences"]!.AsObject().Remove("otherAudioBehavior");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var importedMissing = await new JsonPortableProfileService().ImportAsync(missingPath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedMissing.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedMissing.Profile?.SchemaVersion);
            Assert.Equal(OtherAudioBehavior.Off, importedMissing.Profile?.Preferences.OtherAudioBehavior);

            var explicitMutePath = Path.Combine(directory, "profile-v24-mute.json");
            var legacyMute = (AppSettings.Default with
            {
                Preferences = UserPreferences.Default with { OtherAudioBehavior = OtherAudioBehavior.Mute },
            }).ToPortableProfile() with
            {
                SchemaVersion = 24,
            };
            await File.WriteAllTextAsync(
                explicitMutePath,
                JsonSerializer.Serialize(legacyMute, JsonSettingsStore.SerializerOptions));

            var importedMute = await new JsonPortableProfileService().ImportAsync(explicitMutePath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedMute.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedMute.Profile?.SchemaVersion);
            Assert.Equal(OtherAudioBehavior.Mute, importedMute.Profile?.Preferences.OtherAudioBehavior);
        });
    }

    [Fact]
    public async Task ImportMigratesVersionTwentySixPowerShortcutsDefaultsAndPreservesExplicitValues()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var missingPath = Path.Combine(directory, "profile-v26-missing.json");
            var legacy = AppSettings.Default.ToPortableProfile() with { SchemaVersion = 26 };
            var missingRoot = JsonNode.Parse(JsonSerializer.Serialize(legacy, JsonSettingsStore.SerializerOptions))!.AsObject();
            var dictationObject = missingRoot["preferences"]!["dictation"]!.AsObject();
            dictationObject.Remove("recordUnpolishedGesture");
            dictationObject.Remove("recordTranslateGesture");
            dictationObject.Remove("translationTargetLanguage");
            await File.WriteAllTextAsync(missingPath, missingRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var importedMissing = await new JsonPortableProfileService().ImportAsync(missingPath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedMissing.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedMissing.Profile?.SchemaVersion);
            Assert.Equal(string.Empty, importedMissing.Profile?.Preferences.Dictation.RecordUnpolishedGesture);
            Assert.Equal(string.Empty, importedMissing.Profile?.Preferences.Dictation.RecordTranslateGesture);
            Assert.Equal("en", importedMissing.Profile?.Preferences.Dictation.TranslationTargetLanguage);

            var explicitPath = Path.Combine(directory, "profile-v26-explicit.json");
            var explicitProfile = (AppSettings.Default with
            {
                Preferences = UserPreferences.Default with
                {
                    Dictation = DictationPreferences.Default with
                    {
                        RecordUnpolishedGesture = "Alt+Win",
                        RecordTranslateGesture = "RightShift",
                        TranslationTargetLanguage = "ja",
                    },
                },
            }).ToPortableProfile() with { SchemaVersion = 26 };
            await File.WriteAllTextAsync(explicitPath, JsonSerializer.Serialize(explicitProfile, JsonSettingsStore.SerializerOptions));

            var importedExplicit = await new JsonPortableProfileService().ImportAsync(explicitPath);
            Assert.Equal(PortableProfileImportStatus.Imported, importedExplicit.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedExplicit.Profile?.SchemaVersion);
            Assert.Equal("Alt+Win", importedExplicit.Profile?.Preferences.Dictation.RecordUnpolishedGesture);
            Assert.Equal("RightShift", importedExplicit.Profile?.Preferences.Dictation.RecordTranslateGesture);
            Assert.Equal("ja", importedExplicit.Profile?.Preferences.Dictation.TranslationTargetLanguage);

            var invalidTargetPath = Path.Combine(directory, "profile-invalid-translate.json");
            var invalidTargetProfile = (AppSettings.Default with
            {
                Preferences = UserPreferences.Default with
                {
                    Dictation = DictationPreferences.Default with { TranslationTargetLanguage = "auto" },
                },
            }).ToPortableProfile();
            await File.WriteAllTextAsync(invalidTargetPath, JsonSerializer.Serialize(invalidTargetProfile, JsonSettingsStore.SerializerOptions));

            var rejected = await new JsonPortableProfileService().ImportAsync(invalidTargetPath);
            Assert.Equal(PortableProfileImportStatus.Invalid, rejected.Status);
        });
    }

    [Fact]
    public async Task AProfileWrittenBeforeTheRememberedModelsIsStillRead()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "profile.enviouswispr.json");
            var service = new JsonPortableProfileService();
            await service.ExportAsync(AppSettings.Default.ToPortableProfile(), path);
            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            root["schemaVersion"] = 36;
            var polish = root["preferences"]!["polish"]!.AsObject();
            Assert.True(polish.Remove("openAiModelId") && polish.Remove("anthropicModelId") &&
                polish.Remove("geminiModelId") && polish.Remove("ollamaModelId"));
            await File.WriteAllTextAsync(path, root.ToJsonString());

            Assert.Equal(PortableProfileImportStatus.Imported, (await service.ImportAsync(path)).Status);
        });
    }

    private static IEnumerable<string> DescendantPropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                yield return property.Name;
                foreach (var descendant in DescendantPropertyNames(property.Value))
                {
                    yield return descendant;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var descendant in DescendantPropertyNames(item))
                {
                    yield return descendant;
                }
            }
        }
    }
}
