using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave6ABluetoothPracticeAndSettingsCraftTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string[] AllBluetoothCopy =
    [
        BluetoothTipsCopy.TipTiming,
        BluetoothTipsCopy.TipReadiness,
        BluetoothTipsCopy.TipHeadphones,
        BluetoothTipsCopy.SettingsHeader,
        BluetoothTipsCopy.SettingsSubtitle,
        BluetoothTipsCopy.SettingsIntro,
        BluetoothTipsCopy.MicOrder,
        BluetoothTipsCopy.SettingsPostscript,
        BluetoothTipsCopy.ShowTipsToggle,
        BluetoothTipsCopy.LearnMore,
    ];

    [Fact]
    public void Wave2BPolishTestsHardenScriptedHandlerCancellationAndTimeouts()
    {
        var root = FindRepositoryRoot();
        var testSource = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Production",
            "EnviousWispr.Architecture.Tests",
            "Wave2BPolishNamesHealthAndPunctuationTests.cs"));

        Assert.Contains("ReadAsStringAsync(CancellationToken.None)", testSource, StringComparison.Ordinal);
        Assert.DoesNotContain(".Register(", testSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FromMilliseconds(450)", testSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FromMilliseconds(240)", testSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BluetoothTipsCopyHasNoDashesAndMatchesOverlayCardAndSettingsGuide()
    {
        foreach (var line in AllBluetoothCopy)
        {
            Assert.False(string.IsNullOrWhiteSpace(line));
            Assert.DoesNotContain('\u2014', line);
            Assert.DoesNotContain('\u2013', line);
        }

        var root = FindRepositoryRoot();
        var overlayXaml = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Overlay", "BluetoothAwarenessCardView.xaml"));
        Assert.Contains(BluetoothTipsCopy.TipTiming, overlayXaml, StringComparison.Ordinal);
        Assert.Contains(BluetoothTipsCopy.TipReadiness, overlayXaml, StringComparison.Ordinal);
        Assert.Contains(BluetoothTipsCopy.TipHeadphones, overlayXaml, StringComparison.Ordinal);

        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var micSection = settingsDoc.Descendants().Single(e => NameOf(e) == "MicrophoneSection");
        var guideRow = Assert.Single(micSection.Descendants(), e => NameOf(e) == "BluetoothGuideRow");
        var guideButton = Assert.Single(guideRow.Descendants(), e => NameOf(e) == "BluetoothGuideButton");
        Assert.Equal($"{{l:T Text='{BluetoothTipsCopy.LearnMore}'}}", (string?)guideButton.Attribute("Content"));

        var guideFlyout = Assert.Single(guideButton.Descendants(), e => NameOf(e) == "BluetoothGuideFlyout");
        Assert.Equal("{StaticResource BrandGuideFlyoutPresenterStyle}", (string?)guideFlyout.Attribute("FlyoutPresenterStyle"));
        var flyoutPanel = Assert.Single(guideFlyout.Elements(), e => e.Name.LocalName == "StackPanel");
        Assert.Equal("{StaticResource BrandGuideFlyoutContentWidth}", (string?)flyoutPanel.Attribute("MaxWidth"));

        var controlsDoc = XDocument.Parse(File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Theme", "Controls.xaml")));
        var helpFlyoutStyle = controlsDoc.Descendants()
            .Single(e => (string?)e.Attribute(XamlNs + "Key") == "BrandHelpFlyoutPresenterStyle");
        Assert.Contains(helpFlyoutStyle.Elements(), e =>
            (string?)e.Attribute("Property") == "ScrollViewer.HorizontalScrollMode" &&
            (string?)e.Attribute("Value") == "Disabled");
        Assert.Contains(helpFlyoutStyle.Elements(), e =>
            (string?)e.Attribute("Property") == "ScrollViewer.HorizontalScrollBarVisibility" &&
            (string?)e.Attribute("Value") == "Disabled");
        var flyoutTexts = guideFlyout.Descendants()
            .Select(e => (string?)e.Attribute("Text"))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!.Replace("{l:T Text='", string.Empty, StringComparison.Ordinal).Replace("'}", string.Empty, StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(BluetoothTipsCopy.SettingsHeader, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.SettingsIntro, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.TipTiming, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.TipReadiness, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.TipHeadphones, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.MicOrder, flyoutTexts);
        Assert.Contains(BluetoothTipsCopy.SettingsPostscript, flyoutTexts);

        var toggle = Assert.Single(guideFlyout.Descendants(), e => NameOf(e) == "ShowBluetoothTipsToggle");
        var label = Assert.Single(guideFlyout.Descendants(), e => NameOf(e) == "ShowBluetoothTipsToggleLabel");
        Assert.Equal($"{{l:T Text='{BluetoothTipsCopy.ShowTipsToggle}'}}", (string?)label.Attribute("Text"));
        Assert.Equal("Raw", (string?)label.Attribute("AutomationProperties.AccessibilityView"));
        Assert.Equal("SettingRow_Tapped", (string?)toggle.Parent?.Attribute("Tapped"));

        var settingsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        Assert.Contains("SaveShowBluetoothTipsAsync", settingsSource, StringComparison.Ordinal);

        var runtimeSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.DictationRuntime.cs"));
        Assert.Contains("_settings.Preferences.ShowBluetoothTips", runtimeSource, StringComparison.Ordinal);
        Assert.Contains("_bluetoothMicDetectedPending =", runtimeSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowBluetoothTipsMigratesCleanlyFromV37AndPersistsThroughSettingsPresenter()
    {
        Assert.True(UserPreferences.Default.ShowBluetoothTips);
        Assert.True(AppSettings.CurrentSchemaVersion >= 38);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 31);

        await WithTemporaryDirectoryAsync(async directory =>
        {
            var settingsPath = Path.Combine(directory, "settings-v37-missing.json");
            var legacyV37 = JsonSettingsStoreTests.CreatePopulatedSettings() with { SchemaVersion = 37 };
            var json = JsonSerializer.Serialize(legacyV37, JsonSettingsStore.SerializerOptions);
            var root = JsonNode.Parse(json)!.AsObject();
            root["preferences"]!.AsObject().Remove("showBluetoothTips");
            await File.WriteAllTextAsync(settingsPath, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var loaded = await new JsonSettingsStore(settingsPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, loaded.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.Settings.SchemaVersion);
            Assert.True(loaded.Settings.Preferences.ShowBluetoothTips);

            var explicitFalsePath = Path.Combine(directory, "settings-v37-false.json");
            var falseV37 = legacyV37 with
            {
                Preferences = legacyV37.Preferences with { ShowBluetoothTips = false },
            };
            await File.WriteAllTextAsync(
                explicitFalsePath,
                JsonSerializer.Serialize(falseV37, JsonSettingsStore.SerializerOptions));
            var loadedFalse = await new JsonSettingsStore(explicitFalsePath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, loadedFalse.Status);
            Assert.False(loadedFalse.Settings.Preferences.ShowBluetoothTips);

            var profilePath = Path.Combine(directory, "profile-v30-missing.json");
            var legacyProfile = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile() with
            {
                SchemaVersion = 30,
            };
            var profileRoot = JsonNode.Parse(
                JsonSerializer.Serialize(legacyProfile, JsonSettingsStore.SerializerOptions))!.AsObject();
            profileRoot["preferences"]!.AsObject().Remove("showBluetoothTips");
            await File.WriteAllTextAsync(profilePath, profileRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var imported = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, imported.Profile?.SchemaVersion);
            Assert.True(imported.Profile?.Preferences.ShowBluetoothTips);
        });

        var store = new InMemorySettingsStore();
        using var presenter = new SettingsPresenter(store, AppSettings.Default);
        var input = new GeneralSettingsInput(
            RecordingShortcut: DictationPreferences.Default.PushToTalkGesture,
            CancelShortcut: DictationPreferences.Default.CancelGesture,
            QuickAddShortcut: DictationPreferences.Default.QuickAddGesture,
            FinalEngineIndex: 0,
            WordCorrection: true,
            FillerRemoval: true,
            EmojiFormatter: true,
            SpokenPunctuation: true,
            WhisperLanguage: "en",
            EnglishSpellingIndex: 0,
            RecordingModeIndex: 0,
            EscapeRecovery: true,
            AutoStop: false,
            AutoStopSeconds: 3,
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
            PasteLastShortcut: DictationPreferences.Default.PasteLastGesture,
            CopyLastShortcut: DictationPreferences.Default.CopyLastGesture,
            ShowBluetoothTips: false);

        var outcome = await presenter.SaveGeneralAsync(input);
        Assert.Equal(GeneralSaveStatus.Saved, outcome.Status);
        Assert.NotNull(store.Saved);
        Assert.False(store.Saved!.Preferences.ShowBluetoothTips);
    }

    [Fact]
    public void OnboardingPracticeLinesCoverAll101PickerEntriesWithoutDashes()
    {
        Assert.Equal(101, LanguageCatalog.PickerEntries.Count);
        Assert.Equal(SetupLanguageMetadata.EnglishPracticeLine, OnboardingCopy.PracticePrompt);

        foreach (var entry in LanguageCatalog.PickerEntries)
        {
            Assert.True(
                SetupLanguageMetadata.HasPracticeLineFor(entry.Code),
                $"Missing practice line for picker entry '{entry.Code}' ({entry.EnglishName}).");
            var line = SetupLanguageMetadata.GetPracticeLine(entry.Code);
            Assert.False(string.IsNullOrWhiteSpace(line));
            Assert.DoesNotContain('\u2014', line);
            Assert.DoesNotContain('\u2013', line);
        }
    }

    [Theory]
    [InlineData("en", null, "Um, I think we should, uh, meet tomorrow morning.")]
    [InlineData("en-gb", null, "Um, I think we should, uh, meet tomorrow morning.")]
    [InlineData("fr", null, "«\u00A0Hum, je pense qu’on devrait, euh, se retrouver demain matin.\u00A0»")]
    [InlineData("fr-CA", null, "«\u00A0Hum, je pense qu’on devrait, euh, se retrouver demain matin.\u00A0»")]
    [InlineData("de", null, "„Ähm, ich glaube, wir sollten uns, äh, morgen früh treffen.“")]
    [InlineData("de-AT", null, "„Ähm, ich glaube, wir sollten uns, äh, morgen früh treffen.“")]
    [InlineData("es", null, "«Eh, creo que deberíamos, eh, reunirnos mañana por la mañana.»")]
    [InlineData("ja", null, "「えーと、明日の朝、あのー、会ったほうがいいと思います。」")]
    [InlineData("fil", null, "“Ah, sa tingin ko, ano, dapat tayong magkita bukas ng umaga.”")]
    [InlineData("jv", null, "“Emm, miturutku apike awake dhewe, eee, ketemu sesuk esuk.”")]
    [InlineData("nb", null, "«Eh, jeg tror vi burde, ehm, møtes i morgen tidlig.»")]
    [InlineData("zh-HK", null, "「嗯，我覺得我哋，呃，聽朝見面好啲。」")]
    [InlineData("auto", "fr-FR", "«\u00A0Hum, je pense qu’on devrait, euh, se retrouver demain matin.\u00A0»")]
    [InlineData("auto", "fil-PH", "“Ah, sa tingin ko, ano, dapat tayong magkita bukas ng umaga.”")]
    [InlineData("auto", "nb-NO", "«Eh, jeg tror vi burde, ehm, møtes i morgen tidlig.»")]
    [InlineData("auto", "en-US", "Um, I think we should, uh, meet tomorrow morning.")]
    [InlineData(null, "de-DE", "„Ähm, ich glaube, wir sollten uns, äh, morgen früh treffen.“")]
    public void OnboardingPracticeLineResolvesLanguageAliasesAndAutoCulture(
        string? languageCode,
        string? fallbackCultureName,
        string expectedLine)
    {
        var fallbackCulture = fallbackCultureName is null
            ? CultureInfo.InvariantCulture
            : CultureInfo.GetCultureInfo(fallbackCultureName);

        var actual = SetupLanguageMetadata.GetPracticeLine(languageCode, fallbackCulture);
        Assert.Equal(expectedLine, actual);
    }

    [Fact]
    public void OnboardingRenderingUsesLocalizedPracticePromptForPracticeStepAndSilenceRetry()
    {
        var root = FindRepositoryRoot();
        var renderingSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.Onboarding.Rendering.cs"));
        Assert.Contains("SetupLanguageMetadata.GetPracticeLine", renderingSource, StringComparison.Ordinal);
        Assert.Contains("_onboarding.Choices.LanguageCode", renderingSource, StringComparison.Ordinal);

        var frenchLine = SetupLanguageMetadata.GetPracticeLine("fr");
        var localizedSubhead = OnboardingCopy.PracticeSubhead(
            OnboardingPracticeState.SaidNothing,
            succeeded: false,
            shortcut: "Ctrl+Win",
            mode: DictationRecordingMode.PushToTalk,
            missedTo: OnboardingTakeDelivery.None,
            polishSkippedOrFailed: false,
            practicePrompt: frenchLine);
        Assert.Contains(frenchLine, localizedSubhead, StringComparison.Ordinal);

        var fallbackSubhead = OnboardingCopy.PracticeSubhead(
            OnboardingPracticeState.SaidNothing,
            succeeded: false,
            shortcut: "Ctrl+Win",
            mode: DictationRecordingMode.PushToTalk,
            missedTo: OnboardingTakeDelivery.None);
        Assert.Contains(OnboardingCopy.PracticePrompt, fallbackSubhead, StringComparison.Ordinal);

        var languageSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.Language.cs"));
        Assert.Contains("_onboardingPracticeLanguageOverride", languageSource, StringComparison.Ordinal);
        Assert.Contains("_settings.Preferences.Dictation.WhisperLanguage", languageSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DictationRecordingMode.PushToTalk, "Ctrl+Win", "Hold Ctrl+Win to record. Release to stop.")]
    [InlineData(DictationRecordingMode.Toggle, "Right Ctrl", "Press Right Ctrl to start recording. Press again to stop.")]
    [InlineData(DictationRecordingMode.PushToTalk, "   ", "Click the shortcut to choose the keys you use.")]
    [InlineData(DictationRecordingMode.Toggle, null, "Click the shortcut to choose the keys you use.")]
    public void RecordingGuideCopyFormatsLiveModeAndGestureGuidance(
        DictationRecordingMode mode,
        string? gesture,
        string expected)
    {
        Assert.Equal(expected, RecordingGuideCopy.DescribeRecordingShortcut(mode, gesture));
        Assert.DoesNotContain('\u2014', RecordingGuideCopy.MouseButtonTipBody);
        Assert.DoesNotContain('\u2013', RecordingGuideCopy.MouseButtonTipBody);
    }

    [Fact]
    public void KeybindsAndDictionaryCraftWireLiveSummaryMouseButtonHelpAndFilterReset()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var keybindsSection = settingsDoc.Descendants().Single(e => NameOf(e) == "KeybindsSection");

        Assert.NotNull(Assert.Single(keybindsSection.Descendants(), e => NameOf(e) == "RecordingShortcutSummaryText"));
        var mouseHelpButton = Assert.Single(keybindsSection.Descendants(), e => NameOf(e) == "MouseButtonHelpButton");
        Assert.Equal($"{{l:T Text='{RecordingGuideCopy.MouseButtonTipLabel}'}}", (string?)mouseHelpButton.Attribute("Content"));
        var mouseHelpTextBlock = Assert.Single(mouseHelpButton.Descendants(), e => e.Name.LocalName == "TextBlock");
        Assert.Null((string?)mouseHelpTextBlock.Attribute("MaxWidth"));
        Assert.Equal($"{{l:T Text='{RecordingGuideCopy.MouseButtonTipBody}'}}", (string?)mouseHelpTextBlock.Attribute("Text"));

        var keybindsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.Keybinds.cs"));
        Assert.Contains("UpdateRecordingShortcutSummary", keybindsSource, StringComparison.Ordinal);
        Assert.Contains("RecordingGuideCopy.DescribeRecordingShortcut", keybindsSource, StringComparison.Ordinal);

        var dictionaryDoc = XDocument.Parse(File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml")));
        var noMatchState = Assert.Single(dictionaryDoc.Descendants(), e => NameOf(e) == "DictionaryNoMatchState");
        var clearButton = Assert.Single(noMatchState.Descendants(), e => NameOf(e) == "ClearDictionaryFiltersButton");
        Assert.Equal("{l:T Text='Clear filters'}", (string?)clearButton.Attribute("Content"));

        var dictionaryCodeBehind = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        Assert.Contains("ClearDictionaryFiltersButton_Click", dictionaryCodeBehind, StringComparison.Ordinal);
        Assert.Contains("SelectWordFilterCategory(\"all\"", dictionaryCodeBehind, StringComparison.Ordinal);
    }

    private static string? NameOf(XElement element) => (string?)element.Attribute(XamlNs + "Name");

    private static async Task WithTemporaryDirectoryAsync(Func<string, Task> action)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "enviouswispr-wave6a-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await action(directory);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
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

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Saved = settings;
            return Task.CompletedTask;
        }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
