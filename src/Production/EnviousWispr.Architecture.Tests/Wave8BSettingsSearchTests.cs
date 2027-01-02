using System.Xml.Linq;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave8BSettingsSearchTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void CatalogCoversEveryPageAndWave1Through7BSettingWithUniqueIdsAndCanonicalRoutes()
    {
        var entries = SettingsSearchCatalog.Entries;
        Assert.True(entries.Count >= 55, $"Expected rich settings catalog, found {entries.Count} entries.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validDictationTabs = new HashSet<string>(StringComparer.Ordinal)
        {
            "engine", "microphone", "live-preview", "pill", "chimes", "clipboard",
        };
        var validAppTabs = new HashSet<string>(StringComparer.Ordinal)
        {
            "appearance", "permissions", "privacy", "recordings", "backup", "updates-licenses",
        };
        var validDictionaryTabs = new HashSet<string>(StringComparer.Ordinal)
        {
            "your-words", "packs", "learn-from", "quick-add",
        };
        var validMeetingsTabs = new HashSet<string>(StringComparer.Ordinal)
        {
            "general", "models", "summaries", "call-apps", "note-apps", "permissions",
        };
        var validPageTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "settings-dictation", "settings-keybinds", "settings-transcribe-file", "meetings",
            "settings-ai-polish", "dictionary", "snippets", "settings-app",
            "settings-diagnostics", "history", "whats-new",
        };

        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Id));
            Assert.True(ids.Add(entry.Id), $"Duplicate catalog entry id '{entry.Id}'.");
            Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(entry.SectionTitle));
            Assert.False(string.IsNullOrWhiteSpace(entry.TargetElementName));
            Assert.False(string.IsNullOrWhiteSpace(entry.FallbackElementName));
            Assert.False(string.IsNullOrWhiteSpace(entry.Keywords));
            Assert.DoesNotContain('\u2014', entry.DisplayName);
            Assert.DoesNotContain('\u2013', entry.DisplayName);
            Assert.DoesNotContain('\u2014', entry.SectionTitle);
            Assert.DoesNotContain('\u2013', entry.SectionTitle);
            foreach (var step in entry.EnumerateFallbackSteps())
            {
                if (!string.IsNullOrWhiteSpace(step.RevealHint))
                {
                    Assert.DoesNotContain('\u2014', step.RevealHint!);
                    Assert.DoesNotContain('\u2013', step.RevealHint!);
                }
            }

            Assert.Contains(entry.PageTag, validPageTags);

            switch (entry.PageTag)
            {
                case "settings-dictation":
                    Assert.NotNull(entry.TabKey);
                    Assert.Contains(entry.TabKey!, validDictationTabs);
                    break;
                case "settings-app":
                    Assert.NotNull(entry.TabKey);
                    Assert.Contains(entry.TabKey!, validAppTabs);
                    break;
                case "dictionary":
                    Assert.NotNull(entry.TabKey);
                    Assert.Contains(entry.TabKey!, validDictionaryTabs);
                    break;
                case "meetings":
                    Assert.NotNull(entry.TabKey);
                    Assert.Contains(entry.TabKey!, validMeetingsTabs);
                    break;
                default:
                    Assert.Null(entry.TabKey);
                    break;
            }
        }

        // Verify representation across every major Wave 1-7B page and feature area.
        foreach (var pageTag in validPageTags)
        {
            Assert.Contains(entries, entry => entry.PageTag == pageTag);
        }

        Assert.Contains(entries, e => e.DisplayName.Contains("Other audio", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("input channel", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Faster polish", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("ChatGPT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Record without AI Polish", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.DisplayName.Contains("Record and translate", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.DisplayName.Contains("Blocked words", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Remote desktop", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Install updates automatically", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Leave my voice out when I'm muted", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("About you", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.DisplayName.Contains("Record only my voice", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EverySearchEntryTargetAndFallbackExistsInRealPageXaml()
    {
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");

        var namesByRelativePath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["MainWindow.xaml"] = LoadNamedElements(Path.Combine(appRoot, "MainWindow.xaml")),
            ["Pages/SettingsPageView.xaml"] = LoadSettingsNamedElements(appRoot),
            ["Pages/MeetingsPageView.xaml"] = LoadMeetingsNamedElements(appRoot),
            ["Pages/DictionaryPageView.xaml"] = LoadNamedElements(Path.Combine(appRoot, "Pages", "DictionaryPageView.xaml")),
            ["Pages/SnippetsPageView.xaml"] = LoadNamedElements(Path.Combine(appRoot, "Pages", "SnippetsPageView.xaml")),
            ["Pages/WhatsNewPageView.xaml"] = LoadNamedElements(Path.Combine(appRoot, "Pages", "WhatsNewPageView.xaml")),
        };

        foreach (var entry in SettingsSearchCatalog.Entries)
        {
            var ownerFile = entry.PageTag switch
            {
                "history" => "MainWindow.xaml",
                "meetings" => "Pages/MeetingsPageView.xaml",
                "dictionary" => "Pages/DictionaryPageView.xaml",
                "snippets" => "Pages/SnippetsPageView.xaml",
                "whats-new" => "Pages/WhatsNewPageView.xaml",
                _ => "Pages/SettingsPageView.xaml",
            };

            var names = namesByRelativePath[ownerFile];
            Assert.True(
                names.Contains(entry.TargetElementName),
                $"Entry '{entry.Id}' targets '{entry.TargetElementName}', which does not exist in {ownerFile}.");
            Assert.True(
                names.Contains(entry.FallbackElementName),
                $"Entry '{entry.Id}' falls back to '{entry.FallbackElementName}', which does not exist in {ownerFile}.");
            foreach (var step in entry.EnumerateFallbackSteps())
            {
                Assert.True(
                    names.Contains(step.ElementName),
                    $"Entry '{entry.Id}' fallback step '{step.ElementName}' does not exist in {ownerFile}.");
            }
        }
    }

    [Fact]
    public void SearchRanksExactPrefixSynonymsAndTieBreaksCleanly()
    {
        Assert.Empty(SettingsSearchCatalog.Search(null));
        Assert.Empty(SettingsSearchCatalog.Search("   "));
        Assert.Empty(SettingsSearchCatalog.Search("...---!!!"));

        AssertTopHit("Follow call mute", "Leave my voice out when I'm muted", "meetings", "general", "FollowCallMuteRow");
        AssertTopHit("duck spotify music", "Other audio during dictation", "settings-dictation", "microphone", "OtherAudioRow");
        AssertTopHit("mute spotify while recording", "Other audio during dictation", "settings-dictation", "microphone", "OtherAudioRow");
        Assert.Equal("dictation.mic.other-audio", SettingsSearchCatalog.Search("mute spotify while recording")[0].Entry.Id);
        AssertTopHit("chatgpt", "ChatGPT sign-in", "settings-ai-polish", null, "ChatGptPrimaryTitleText");
        Assert.Contains("ai-polish.eg1", SettingsSearchCatalog.Search("mini").Select(hit => hit.Entry.Id));
        Assert.Contains("ai-polish.eg1", SettingsSearchCatalog.Search("micro").Select(hit => hit.Entry.Id));
        AssertTopHit("api key", "API key", "settings-ai-polish", null, "ApiKeyPasswordBoxRow");
        AssertTopHit("polish", "AI Polish", "settings-ai-polish", null, "EnableAiPolishToggle");
        AssertTopHit("polish model", "Polish model", "settings-ai-polish", null, "PolishModelPickerRow");
        AssertTopHit("faster polish", "Faster polish", "settings-ai-polish", null, "FasterPolishRow");
        AssertTopHit("without polish", "Record without AI Polish", "settings-keybinds", null, "ChangeRecordUnpolishedHotkeyButton");
        AssertTopHit("shortcut", "Dictation shortcut", "settings-keybinds", null, "ChangeHotkeyButton");
        AssertTopHit("keybinds", "Keybinds", "settings-keybinds", null, "KeybindsSection");
        var providerEntry = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "ai-polish.provider");
        Assert.Equal("ChangePolishProviderButton", providerEntry.FallbackElementName);
        Assert.DoesNotContain(
            SettingsSearchCatalog.Entries,
            e => e.TargetElementName.EndsWith("HotkeyTextBox", StringComparison.Ordinal));
        AssertTopHit("subtitles srt", "Export subtitles", "settings-transcribe-file", null, "DoneStep");
        AssertTopHit("clean up with ai polish", "Clean up with AI Polish", "settings-transcribe-file", null, "SetupStep");
        AssertTopHit("cleaned original review", "Cleaned & Original file review", "settings-transcribe-file", null, "DoneViewStrip");
        AssertTopHit("meeting transcript engine", "Meeting transcript engine", "meetings", "models", "MeetingTranscriptEngineChangeButton");
        AssertTopHit("meeting transcript language", "Meeting transcript language", "meetings", "models", "MeetingTranscriptLanguageComboBox");
        AssertTopHit("pause duration", "Seconds of silence before stopping", "settings-dictation", "engine", "AutoStopSecondsBox");
        AssertTopHit("ollama endpoint", "Ollama endpoint", "settings-ai-polish", null, "OllamaEndpointTextBoxRow");
        AssertTopHit("ollama models", "Ollama models", "settings-ai-polish", null, "OllamaModelsRow");
        AssertTopHit("blocked words", "Blocked words", "dictionary", "learn-from", "ManageBlockedWordsButton");
        AssertTopHit("manage storage", "Recorded meetings", "meetings", "general", "MeetingRecordingsHelpButton");
        AssertTopHit("overlay", "Live recording overlay", "meetings", "general", "LiveRecordingOverlayRow");
        AssertTopHit("stealth", "Live recording overlay", "meetings", "general", "LiveRecordingOverlayRow");
        AssertTopHit("floating pill", "Live recording overlay", "meetings", "general", "LiveRecordingOverlayRow");
        AssertTopHit("only my voice", "Record only my voice", "meetings", "general", "RecordOnlyMyVoiceRow");
        AssertTopHit("clients", "Clients", "meetings", "note-apps", "NoteClientsCard");
        AssertTopHit("everyone else", "Everyone else", "meetings", "note-apps", "NoteEveryoneElseRow");
        AssertTopHit("live preview while recording", "Show Live Preview while recording", "meetings", "models", "LiveWordsDuringMeetingsToggle");
        AssertTopHit("install updates automatically", "Install updates automatically", "settings-app", "updates-licenses", "InstallUpdatesAutomaticallyToggle");
        AssertTopHit("input channel", "Microphone input channel", "settings-dictation", "microphone", "MicrophoneInputChannelRow");
        AssertTopHit("closing film", "Closing film & Guided setup", "settings-diagnostics", null, "RunSetupAgainButton");
        AssertTopHit("subtitls", "Export subtitles", "settings-transcribe-file", null, "DoneStep");

        var capped = SettingsSearchCatalog.Search("dictation", maxResults: 5);
        Assert.Equal(5, capped.Count);
    }

    [Fact]
    public void SearchNormalizesInvisibleCharactersVariationSelectorsDiacriticsAndNeverThrows()
    {
        Assert.Equal("follow call mute", SettingsSearchCatalog.NormalizeText("f\u200Bollow\uFE0F  \u200Ccall\u200D m\uFEFFute\u00AD"));
        Assert.Equal("strasse cafe", SettingsSearchCatalog.NormalizeText("Straße Café"));
        Assert.Equal(string.Empty, SettingsSearchCatalog.NormalizeText("\u200B\uFE0F\u200D"));

        AssertTopHit("f\u200Bollow\uFE0F \u200Ccall\u200D m\uFEFFute", "Leave my voice out when I'm muted", "meetings", "general", "FollowCallMuteRow");
        AssertTopHit("p\u00ADolish\uFE0F", "AI Polish", "settings-ai-polish", null, "EnableAiPolishToggle");
        AssertTopHit("àbout yôu", "About you", "meetings", "summaries", "MeetingSummaryAboutYouFieldsPanel");

        var stressInputs = new[]
        {
            "\U000E0100\uFE0E\u2060",
            new string('?', 256),
            "🎤",
            "x y z qqqqqqqqqqqqq",
        };
        foreach (var query in stressInputs)
        {
            var results = SettingsSearchCatalog.Search(query);
            Assert.NotNull(results);
        }
    }

    [Theory]
    [InlineData("de", "Mikrofon")]
    [InlineData("de", "microphone")]
    [InlineData("es", "micrófono")]
    [InlineData("es", "microphone")]
    [InlineData("fr", "micro")]
    [InlineData("fr", "microphone")]
    public void SearchFindsASettingByItsWordInTheAppsLanguageAndInEnglish(string language, string query)
    {
        var words = LocCatalog.Load(language);

        var match = SettingsSearchCatalog.SearchIn(words, query)[0];

        Assert.Equal("dictation.mic.device", match.Entry.Id);
        Assert.Equal(words.T("Microphone"), match.Entry.DisplayName);
        Assert.Equal(words.T("Microphone · Dictation Settings"), match.Entry.SectionTitle);
    }

    [Theory]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    public void SearchForAButtonsOwnNameOpensItsSetting(string language)
    {
        var words = LocCatalog.Load(language);

        var match = SettingsSearchCatalog.SearchIn(words, words.T("Push to Talk"))[0];

        Assert.Equal(words.T("Recording mode"), match.Entry.DisplayName);
    }

    [Fact]
    public void SearchShowsTheRevealHintInTheAppsLanguage()
    {
        var words = LocCatalog.Load("de");

        var match = SettingsSearchCatalog.SearchIn(words, "Untertitel")[0];

        Assert.Equal("transcribe-file.subtitles", match.Entry.Id);
        Assert.Equal(words.T("Transcribe a file to show Export subtitles."), match.Entry.FallbackRevealHint);
        Assert.NotEqual("Transcribe a file to show Export subtitles.", match.Entry.FallbackRevealHint);
    }

    [Fact]
    public void MainWindowSearchWiringUsesKeyboardAcceleratorSuggestionTemplateAndHighlightCleanup()
    {
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var mainXamlPath = Path.Combine(appRoot, "MainWindow.xaml");
        var mainCsPath = Path.Combine(appRoot, "MainWindow.xaml.cs");
        var searchCsPath = Path.Combine(appRoot, "MainWindow.SettingsSearch.cs");
        var leaveGuardsCsPath = Path.Combine(appRoot, "MainWindow.SetupLeaveGuards.cs");
        var catalogCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "SettingsSearchCatalog.cs");

        var xamlText = File.ReadAllText(mainXamlPath);
        var doc = XDocument.Parse(xamlText);
        var nav = doc.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "ProductNavigation");
        var paneHeader = nav.Element(PresentationNamespace + "NavigationView.PaneHeader");
        Assert.NotNull(paneHeader);

        var searchBox = paneHeader!.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "SidebarSearchBox");
        Assert.Equal("SidebarSearchBox_TextChanged", (string?)searchBox.Attribute("TextChanged"));
        Assert.Equal("SidebarSearchBox_QuerySubmitted", (string?)searchBox.Attribute("QuerySubmitted"));
        Assert.Null(searchBox.Attribute("SuggestionChosen"));
        Assert.Null(searchBox.Attribute("KeyDown"));
        Assert.Equal("{StaticResource SettingsSearchSuggestionTemplate}", (string?)searchBox.Attribute("ItemTemplate"));
        Assert.Equal("DisplayName", (string?)searchBox.Attribute("TextMemberPath"));

        var ctrlFAccelerator = nav.Descendants(PresentationNamespace + "KeyboardAccelerator")
            .FirstOrDefault(a => (string?)a.Attribute("Key") == "F" && (string?)a.Attribute("Modifiers") == "Control");
        Assert.NotNull(ctrlFAccelerator);
        Assert.Equal("SettingsSearchAccelerator_Invoked", (string?)ctrlFAccelerator!.Attribute("Invoked"));

        var canvas = doc.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "SettingsSearchHighlightCanvas");
        Assert.Equal("False", (string?)canvas.Attribute("IsHitTestVisible"));
        var ring = doc.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "SettingsSearchHighlightRing");
        Assert.Equal("Collapsed", (string?)ring.Attribute("Visibility"));
        Assert.Equal("False", (string?)ring.Attribute("IsHitTestVisible"));
        var hintBanner = doc.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "SettingsSearchRevealHintBanner");
        Assert.Equal("Collapsed", (string?)hintBanner.Attribute("Visibility"));
        Assert.Equal("False", (string?)hintBanner.Attribute("IsHitTestVisible"));
        var hintText = doc.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "SettingsSearchRevealHintText");
        Assert.Equal("Polite", (string?)hintText.Attribute("AutomationProperties.LiveSetting"));

        var mainCs = File.ReadAllText(mainCsPath);
        Assert.DoesNotContain("SearchableSettings", mainCs, StringComparison.Ordinal);
        Assert.Contains("InitializeSettingsSearch();", mainCs, StringComparison.Ordinal);
        Assert.Contains("ClearPendingSettingsSearchNavigation();", mainCs, StringComparison.Ordinal);
        Assert.Contains("StopSettingsSearchHighlight();", mainCs, StringComparison.Ordinal);

        var searchCs = File.ReadAllText(searchCsPath);
        var lineCount = File.ReadAllLines(searchCsPath).Length;
        Assert.True(lineCount < 950, $"MainWindow.SettingsSearch.cs has {lineCount} lines.");
        Assert.DoesNotContain("SidebarSearchBox_SuggestionChosen", searchCs, StringComparison.Ordinal);
        Assert.Contains("args.ChosenSuggestion is SearchSuggestionRow", searchCs, StringComparison.Ordinal);
        Assert.Contains("handledEventsToo: true", searchCs, StringComparison.Ordinal);
        Assert.Contains("CompletePendingSettingsSearchNavigation", searchCs, StringComparison.Ordinal);
        Assert.Contains("SettingsSearchCatalog.Search", searchCs, StringComparison.Ordinal);
        Assert.Contains("ShouldYieldSearchShortcutToFocusedElement", searchCs, StringComparison.Ordinal);
        Assert.Contains("StartBringIntoView", searchCs, StringComparison.Ordinal);
        Assert.Contains("target is not TextBox", searchCs, StringComparison.Ordinal);
        Assert.Contains("WaitForSearchElementLoadedAndRetry", searchCs, StringComparison.Ordinal);
        Assert.Contains("DetachPendingSearchLoadWaiter", searchCs, StringComparison.Ordinal);
        Assert.Contains("PositionSearchRevealHintBanner", searchCs, StringComparison.Ordinal);
        Assert.Contains("TryPromoteRevealedFallbackTarget", searchCs, StringComparison.Ordinal);
        Assert.Contains("SetLiveText(SettingsSearchRevealHintText", searchCs, StringComparison.Ordinal);
        Assert.Contains("ResolveRevealHint", searchCs, StringComparison.Ordinal);
        Assert.Contains("UpdateLayout();", searchCs, StringComparison.Ordinal);
        Assert.Contains("_animationsEnabled", searchCs, StringComparison.Ordinal);

        var leaveGuardsCs = File.ReadAllText(leaveGuardsCsPath);
        Assert.Contains("CompletePendingSettingsSearchNavigation(route);", leaveGuardsCs, StringComparison.Ordinal);
        Assert.Contains("ClearPendingSettingsSearchNavigation();", leaveGuardsCs, StringComparison.Ordinal);

        var catalogCs = File.ReadAllText(catalogCsPath);
        Assert.DoesNotContain('\u2014', catalogCs);
        Assert.DoesNotContain('\u2013', catalogCs);
        Assert.DoesNotContain('\u2014', searchCs);
        Assert.DoesNotContain('\u2013', searchCs);
    }

    [Fact]
    public void RevealHintsStayQuietOnVisibleTargetsAndExplainCollapsedFallbacks()
    {
        var apiKey = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "ai-polish.api-key");
        Assert.Null(apiKey.ResolveRevealHint("ApiKeyPasswordBoxRow", landedOnTarget: true));
        Assert.Contains("API key", apiKey.ResolveRevealHint("OpenAiApiKeyAuthCard", landedOnTarget: false)!, StringComparison.Ordinal);
        Assert.Contains("OpenAI", apiKey.ResolveRevealHint("ChangePolishProviderButton", landedOnTarget: false)!, StringComparison.Ordinal);
        Assert.Contains("Enable AI Polish", apiKey.ResolveRevealHint("EnableAiPolishToggle", landedOnTarget: false)!, StringComparison.Ordinal);

        var pauseDuration = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "keybinds.auto-stop-seconds");
        Assert.Null(pauseDuration.ResolveRevealHint("AutoStopSecondsBox", landedOnTarget: true));
        Assert.Contains("Stop recording when I stop speaking", pauseDuration.ResolveRevealHint("AutoStopToggle", landedOnTarget: false)!, StringComparison.Ordinal);

        var meetingLang = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "meetings.transcript-language");
        Assert.Null(meetingLang.ResolveRevealHint("MeetingTranscriptLanguageComboBox", landedOnTarget: true));
        Assert.Equal("MeetingTranscriptEngineChangeButton", meetingLang.FallbackElementName);
        Assert.Null(meetingLang.ResolveRevealHint("MeetingTranscriptEngineChangeButton", landedOnTarget: false));

        var polishModel = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "ai-polish.model");
        Assert.Null(polishModel.ResolveRevealHint("PolishModelPickerRow", landedOnTarget: true));
        Assert.Equal("CloudModelsKeyRequiredRow", polishModel.FallbackElementName);
        Assert.Contains("API key", polishModel.ResolveRevealHint("CloudModelsKeyRequiredRow", landedOnTarget: false)!, StringComparison.Ordinal);
        Assert.Contains("Ollama", polishModel.ResolveRevealHint("ChangePolishProviderButton", landedOnTarget: false)!, StringComparison.Ordinal);

        var aboutYou = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "meetings.about-you");
        Assert.Null(aboutYou.ResolveRevealHint("MeetingSummaryAboutYouFieldsPanel", landedOnTarget: true));
        Assert.Equal("MeetingsPage", aboutYou.FallbackElementName);

        var summaryModel = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "meetings.summary-model");
        Assert.Null(summaryModel.ResolveRevealHint("MeetingSummaryModelRow", landedOnTarget: true));
        Assert.Contains("Ollama", summaryModel.ResolveRevealHint("MeetingSummaryChangeButton", landedOnTarget: false)!, StringComparison.Ordinal);

        var fileReview = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "transcribe-file.review");
        Assert.Null(fileReview.ResolveRevealHint("DoneViewStrip", landedOnTarget: true));
        Assert.Equal("TranscribeFilePage", fileReview.FallbackElementName);
        Assert.Contains("AI Polish changes", fileReview.ResolveRevealHint("TranscribeFilePage", landedOnTarget: false)!, StringComparison.Ordinal);
        Assert.Contains("Clean up with AI Polish", fileReview.ResolveRevealHint("TranscribeFileSection", landedOnTarget: false)!, StringComparison.Ordinal);
    }

    private static void AssertTopHit(
        string query,
        string expectedDisplayName,
        string expectedPageTag,
        string? expectedTabKey,
        string expectedTargetElement)
    {
        var results = SettingsSearchCatalog.Search(query);
        Assert.NotEmpty(results);
        var top = results[0].Entry;
        Assert.Equal(expectedDisplayName, top.DisplayName);
        Assert.Equal(expectedPageTag, top.PageTag);
        Assert.Equal(expectedTabKey, top.TabKey);
        Assert.Equal(expectedTargetElement, top.TargetElementName);
    }

    private static HashSet<string> LoadSettingsNamedElements(string appRoot)
    {
        var names = LoadNamedElements(Path.Combine(appRoot, "Pages", "SettingsPageView.xaml"));
        var settingsDir = Path.Combine(appRoot, "Pages", "Settings");
        foreach (var path in Directory.EnumerateFiles(settingsDir, "*.xaml", SearchOption.AllDirectories))
        {
            names.UnionWith(LoadNamedElements(path));
        }

        // FindNamedInLoadedSections looks inside the file page and its last step too.
        names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Pages", "TranscribeFile", "TranscribeFilePageView.xaml")));
        names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Pages", "TranscribeFile", "TranscribeFileDoneView.xaml")));

        // And inside the key, model and Ollama rows of AI Polish.
        foreach (var control in new[] { "ProviderKeyView", "ProviderModelView", "OllamaModelsPanel" })
        {
            names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Controls", control + ".xaml")));
        }

        return names;
    }

    // The search looks inside the Summaries tab too, which is a view of its own.
    private static HashSet<string> LoadMeetingsNamedElements(string appRoot)
    {
        var names = LoadNamedElements(Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml"));
        names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Pages", "MeetingSummariesView.xaml")));
        names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Pages", "MeetingTranscriptionView.xaml")));
        names.UnionWith(LoadNamedElements(Path.Combine(appRoot, "Pages", "NoteAppsView.xaml")));
        return names;
    }

    private static HashSet<string> LoadNamedElements(string xamlPath)
    {
        var doc = XDocument.Load(xamlPath);
        return doc.Descendants()
            .Select(element => (string?)element.Attribute(XamlNamespace + "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.Ordinal)!;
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

        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
