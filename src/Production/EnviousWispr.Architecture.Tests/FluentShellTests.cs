using System.Xml.Linq;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Guards the Wave 2 native Windows 11 Fluent shell, right-aligned setting rows, real version
/// badge, accurate privacy/keybind copy, and dead HomePage cleanup (#318).
/// </summary>
public sealed class FluentShellTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void MainWindowDeclaresTwoCardFloatingFrameSidebarBrandHeaderAndAnnouncementGlyph()
    {
        var document = LoadMainWindow();
        var root = document.Root!;

        var backdrop = root.Element(XName.Get("Window.SystemBackdrop", PresentationNamespace))?
            .Element(XName.Get("MicaBackdrop", PresentationNamespace));
        Assert.NotNull(backdrop);
        Assert.Equal("Base", (string?)backdrop!.Attribute("Kind"));

        var twoCardGrid = FindNamed(document, "TwoCardShellGrid");
        Assert.Equal("{StaticResource BrandWindowFrameInset}", (string?)twoCardGrid.Attribute("Margin"));

        var sidebarCard = FindNamed(document, "SidebarFloatingCard");
        Assert.Equal("{StaticResource BrandWindowCardStyle}", (string?)sidebarCard.Attribute("Style"));

        var navigation = FindNamed(document, "ProductNavigation");
        Assert.Null(navigation.Attribute("Margin"));

        var navResources = navigation.Descendants()
            .Where(element => element.Attribute(XName.Get("Key", XamlNamespace)) is not null)
            .ToDictionary(
                element => (string)element.Attribute(XName.Get("Key", XamlNamespace))!,
                element => element,
                StringComparer.Ordinal);

        Assert.Equal("18", navResources["NavigationViewContentGridCornerRadius"].Value.Trim());
        Assert.Equal("1", navResources["NavigationViewContentGridBorderThickness"].Value.Trim());
        Assert.Equal("14,0,0,0", navResources["NavigationViewContentMargin"].Value.Trim());

        foreach (var paneKey in new[]
                 {
                     "NavigationViewDefaultPaneBackground",
                     "NavigationViewExpandedPaneBackground",
                 })
        {
            var brush = navResources[paneKey];
            Assert.Equal("{ThemeResource BrandSidebarBgColor}", (string?)brush.Attribute("Color"));
            Assert.Equal("0", (string?)brush.Attribute("Opacity"));
        }

        Assert.Equal("{ThemeResource BrandAccentSolidColor}", (string?)navResources["NavigationViewItemBackgroundSelected"].Attribute("Color"));
        Assert.Equal("{ThemeResource BrandOnAccentColor}", (string?)navResources["NavigationViewItemForegroundSelected"].Attribute("Color"));

        var whatsNewButton = FindNamed(document, "WhatsNewToolbarButton");
        var icon = whatsNewButton.Descendants(XName.Get("FontIcon", PresentationNamespace)).Single();
        Assert.Equal("\uE789", (string?)icon.Attribute("Glyph"));

        var titleBar = FindNamed(document, "AppTitleBar");
        Assert.Contains(
            titleBar.Descendants(XName.Get("Image", PresentationNamespace)),
            image => string.Equals((string?)image.Attribute("Source"), "Assets/Brand/EnviousWisprMark.svg", StringComparison.Ordinal));
        Assert.Contains(
            titleBar.Descendants(XName.Get("TextBlock", PresentationNamespace)),
            text => string.Equals((string?)text.Attribute("Text"), "EnviousWispr", StringComparison.Ordinal));

        var feedbackButton = FindNamed(document, "FeedbackToolbarButton");
        Assert.Contains(titleBar, feedbackButton.Ancestors());
        var feedbackIcon = feedbackButton.Descendants(XName.Get("FontIcon", PresentationNamespace)).Single();
        Assert.Equal("\uED15", (string?)feedbackIcon.Attribute("Glyph"));
        Assert.Empty(feedbackButton.Descendants(XName.Get("TextBlock", PresentationNamespace)));
        Assert.NotNull(FindNamed(titleBar, "ToolbarStatusBadge"));

        var paneHeader = navigation.Element(XName.Get("NavigationView.PaneHeader", PresentationNamespace));
        Assert.NotNull(paneHeader);
        Assert.Contains(paneHeader!.Descendants(), e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "SidebarSearchBox");
        Assert.Contains(
            paneHeader.Descendants(XName.Get("Image", PresentationNamespace)),
            image => string.Equals((string?)image.Attribute("Source"), "Assets/Brand/EnviousWisprMark.svg", StringComparison.Ordinal));
        Assert.Contains(
            paneHeader.Descendants(XName.Get("TextBlock", PresentationNamespace)),
            text => string.Equals((string?)text.Attribute("Text"), "EnviousWispr", StringComparison.Ordinal));
        Assert.Contains(
            paneHeader.Descendants(),
            e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "SidebarVersionText");
    }

    [Fact]
    public void SidebarVersionBadgeUsesRealAppVersionAndNeverHardcodesV260()
    {
        var root = FindRepositoryRoot();
        var markup = AppXamlSources.ReadMainWindowAndPagesText(root);
        var codeBehind = string.Join(
            "\n",
            Directory.EnumerateFiles(Path.Combine(root, "src", "Production", "EnviousWispr.App"), "MainWindow*.cs")
                .Order()
                .Select(File.ReadAllText));

        Assert.DoesNotContain("v2.6.0", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("v2.6.0", codeBehind, StringComparison.Ordinal);

        var document = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var navigation = FindNamed(document, "ProductNavigation");
        var versionBadge = FindNamed(document, "SidebarVersionBadge");
        Assert.Contains(navigation, versionBadge.Ancestors());
        Assert.Equal("{StaticResource BrandNeutralChipStyle}", (string?)versionBadge.Attribute("Style"));

        var badgeText = FindNamed(document, "SidebarVersionText");
        Assert.Equal("TextBlock", badgeText.Name.LocalName);
        Assert.Equal(string.Empty, (string?)badgeText.Attribute("Text") ?? string.Empty);
        Assert.Contains(navigation, badgeText.Ancestors());

        Assert.Contains("SidebarVersionText.Text = FormatTitleBarVersion(", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsRowsAndHistoryProvideContextualHelpFlyouts()
    {
        var document = LoadMainWindow();

        var historyPage = FindNamed(document, "HistoryPage");
        var historyHelpButton = FindNamed(historyPage, "HistoryHelpButton");
        Assert.Equal("{l:T Text='How History works'}", (string?)historyHelpButton.Attribute("AutomationProperties.Name"));
        Assert.NotNull(FindNamed(historyHelpButton, "HistoryHelpFlyout"));

        foreach (var sectionName in new[]
                 {
                     "MicrophoneSection",
                     "TranscriptionEngineSection",
                     "KeybindsSection",
                     "SoundSection",
                     "DeterministicCleanupSection",
                     "AiPolishSection",
                     "HistorySettingsSection",
                     "RecordingPillSection",
                     "AppearanceSection",
                     "LivePreviewSection",
                     "ClipboardSection",
                     "PrivacySection",
                     "UpdatesSection",
                     "DiagnosticsSection",
                     "YourDataSection",
                     "PermissionsSection",
                 })
        {
            var section = FindNamed(document, sectionName);
            var helpButtons = section.Descendants(XName.Get("Button", PresentationNamespace))
                .Where(button => string.Equals((string?)button.Attribute("Style"), "{StaticResource BrandHelpButtonStyle}", StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(helpButtons);

            foreach (var button in helpButtons)
            {
                var name = (string?)button.Attribute("AutomationProperties.Name");
                Assert.False(string.IsNullOrWhiteSpace(name));
                var glyph = button.Descendants(XName.Get("FontIcon", PresentationNamespace)).Single();
                Assert.Equal("\uE9CE", (string?)glyph.Attribute("Glyph"));
                var flyout = button.Descendants(XName.Get("Flyout", PresentationNamespace)).Single();
                Assert.Equal("{StaticResource BrandHelpFlyoutPresenterStyle}", (string?)flyout.Attribute("FlyoutPresenterStyle"));
                var helpText = flyout.Descendants(XName.Get("TextBlock", PresentationNamespace)).Single();
                // A sentence with a quote or an apostrophe carries its translation extension as a child element.
                Assert.False(string.IsNullOrWhiteSpace((string?)helpText.Attribute("Text")
                    ?? (string?)helpText.Descendants().SingleOrDefault(element => element.Name.LocalName == "T")?.Attribute("Text")));
            }
        }
    }

    [Fact]
    public void AllSettingsToggleRowsAreRightAlignedThreeColumnRowsWithHairlineDividers()
    {
        var document = LoadMainWindow();
        var toggleNames = new[]
        {
            "AutoStopToggle",
            "EscapeRecoveryToggle",
            "FillerRemovalToggle",
            "EmojiFormatterToggle",
            "SpokenPunctuationToggle",
            "CasualModeToggle",
            "PlayRecordingSoundsToggle",
            "StartAtLoginToggle",
            "LivePreviewToggle",
            "CopyInsteadOfPasteToggle",
            "ReturnToStartWindowToggle",
            "SmartInsertionToggle",
            "HistoryEnabledToggle",
            "LocalDiagnosticsToggle",
            "ShareUsageMetricsToggle",
            "SendCrashReportsToggle",
        };

        foreach (var toggleName in toggleNames)
        {
            var toggle = FindNamed(document, toggleName);
            Assert.Equal("Right", (string?)toggle.Attribute("HorizontalAlignment"));
            Assert.Equal("Center", (string?)toggle.Attribute("VerticalAlignment"));
            Assert.Equal(string.Empty, (string?)toggle.Attribute("OnContent"));
            Assert.Equal(string.Empty, (string?)toggle.Attribute("OffContent"));
            Assert.Equal("0", (string?)toggle.Attribute("MinWidth"));

            var row = toggle.Parent;
            Assert.NotNull(row);
            Assert.True(row!.Name.LocalName is "Grid" or "SettingRow", $"{toggleName} must sit in a setting row.");
            Assert.Equal("SettingRow_Tapped", (string?)row.Attribute("Tapped"));

            var columns = row.Element(XName.Get("Grid.ColumnDefinitions", PresentationNamespace))?
                .Elements(XName.Get("ColumnDefinition", PresentationNamespace))
                .Select(col => (string?)col.Attribute("Width") ?? string.Empty)
                .ToArray() ?? [];
            Assert.True(columns.Length >= 3, $"{toggleName} row must have at least 3 columns (icon | text | toggle).");
            Assert.Equal("Auto", columns[0]);
            Assert.Equal("*", columns[1]);
            Assert.Equal("Auto", columns[^1]);
        }

        // Every multi-row settings card separates its rows with hairlines. Sounds and Live Preview are not
        // listed: since the sections stopped being one card each, their cards hold a single toggle row and the
        // chime tiles and preview-engine cards sit on the page beside them, so there is no row to divide.
        foreach (var sectionName in new[]
                 {
                     "KeybindsSection",
                     "DeterministicCleanupSection",
                     "AppearanceSection",
                     "PermissionsSection",
                     "PrivacySection",
                     "UpdatesSection",
                     "ClipboardSection",
                     "HistorySettingsSection",
                     "DiagnosticsSection",
                 })
        {
            var section = FindNamed(document, sectionName);
            var hairlines = section.Descendants(XName.Get("Border", PresentationNamespace))
                .Where(b => (string?)b.Attribute("Height") == "1"
                    && (string?)b.Attribute("Background") == "{ThemeResource BrandDividerBrush}")
                .ToArray();
            Assert.NotEmpty(hairlines);
        }
    }

    [Fact]
    public void OnboardingAndPermissionsCopyReflectDefaultOnTelemetryAndImmediateKeybinds()
    {
        var root = FindRepositoryRoot();
        var markup = AppXamlSources.ReadMainWindowAndPagesText(root);
        var document = AppXamlSources.LoadMainWindowAndPagesDocument(root);

        Assert.DoesNotContain("Anonymous usage data is shared only if you turn it on.", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Anonymous sharing is off by default", markup, StringComparison.Ordinal);

        var onboarding = FindNamed(document, "OnboardingView");
        var onboardingTexts = onboarding.Descendants(XName.Get("TextBlock", PresentationNamespace))
            .Select(tb => (string?)tb.Attribute("Text"))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();

        Assert.Contains(
            "{l:T Text='Audio stays on this PC; dictated text stays local unless you turn on cloud polish. Anonymous usage metrics and crash reports are on by default to help us catch broken updates, and can be turned off anytime in Privacy.'}",
            onboardingTexts);
        Assert.Contains(
            "{l:T Text='Your chosen key applies immediately for practice and everyday dictation. Change it any time on the Keybinds page.'}",
            onboardingTexts);

        var permissions = FindNamed(document, "PermissionsSection");
        var permissionsTexts = permissions.Descendants(XName.Get("TextBlock", PresentationNamespace))
            .Select(tb => (string?)tb.Attribute("Text"))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();

        Assert.Contains(
            permissionsTexts,
            text => text!.Contains(
                "Anonymous usage metrics and crash reports are on by default and never include dictated text, audio, API keys, or file paths. You can turn either off anytime in Privacy.",
                StringComparison.Ordinal));
    }

    [Fact]
    public void OnboardingViewDeclaresAllThirteenScreensAndCoreControls()
    {
        var document = LoadMainWindow();
        var onboarding = FindNamed(document, "OnboardingView");

        foreach (var name in new[]
        {
            "OnboardingChromeBar",
            "OnboardingBackButton",
            "OnboardingProgressGrid",
            "OnboardingDownloadPillButton",
            "OnboardingWelcomePanel",
            "OnboardingRainbowLipsContainer",
            "OnboardingLanguagePanel",
            "OnboardingLanguageSearchBox",
            "OnboardingDetectAutoCard",
            "OnboardingSuggestedLanguageButton",
            "OnboardingLanguageListView",
            "OnboardingSpeechPickPanel",
            "OnboardingOpenSpeechCompareButton",
            "OnboardingSpeechComparePanel",
            "OnboardingParakeetCompareCard",
            "OnboardingWhisperCompareCard",
            "OnboardingPolishIntroPanel",
            "OnboardingPolishPickPanel",
            "OnboardingPolishLowSpecCard",
            "OnboardingOpenPolishSeeAllButton",
            "OnboardingPolishSeeAllPanel",
            "OnboardingSeeAllLocalPanel",
            "OnboardingSeeAllCloudPanel",
            "OnboardingCloudOpenAiButton",
            "OnboardingCloudGeminiButton",
            "OnboardingCloudClaudeButton",
            "OnboardingCloudApiKeyBox",
            "OnboardingCloudCheckKeyButton",
            "OnboardingCloudModelComboBox",
            "OnboardingDownloadsPanel",
            "OnboardingPermissionsPanel",
            "OnboardingOpenMicSettingsButton",
            "OnboardingKeyPanel",
            "OnboardingKeycapButton",
            "OnboardingRehearsalHoldCard",
            "OnboardingRehearsalDoubleTapCard",
            "OnboardingGettingReadyPanel",
            "OnboardingPracticePanel",
            "OnboardingPracticeBox",
            "OnboardingClosingPanel",
            "OnboardingClosingDotsPanel",
            "OnboardingClosingWatchAgainButton",
            "FinishOnboardingButton",
        })
        {
            Assert.NotNull(FindNamed(onboarding, name));
        }
    }

    [Fact]
    public void DeadHomePageAndLegacyStatusHandlersAreRemoved()
    {
        var root = FindRepositoryRoot();
        var markup = AppXamlSources.ReadMainWindowAndPagesText(root);
        var codeBehind = string.Join(
            "\n",
            Directory.EnumerateFiles(Path.Combine(root, "src", "Production", "EnviousWispr.App"), "MainWindow*.cs")
                .Order()
                .Select(File.ReadAllText));

        foreach (var removed in new[]
                 {
                     "HomePage",
                     "HotkeyStatusText",
                     "SessionStatusText",
                     "EngineReadinessText",
                     "MicrophoneReadinessText",
                     "MicrophonePrivacyFixButton",
                     "HistorySummaryText",
                     "LivePreviewText",
                     "OpenHistoryButton_Click",
                     "HelpNavItem",
                     "HelpPage",
                     "ConfigureHelpPage",
                     "HelpSections",
                 })
        {
            Assert.DoesNotContain(removed, markup, StringComparison.Ordinal);
            Assert.DoesNotContain(removed, codeBehind, StringComparison.Ordinal);
        }

        var doc = LoadMainWindow();
        Assert.Equal("{StaticResource BrandToolbarIconButtonStyle}", (string?)FindNamed(doc, "WhatsNewToolbarButton").Attribute("Style"));
        Assert.Equal("{StaticResource BrandToolbarIconButtonStyle}", (string?)FindNamed(doc, "FeedbackToolbarButton").Attribute("Style"));
        Assert.Equal("{StaticResource BrandRecordToolbarButtonStyle}", (string?)FindNamed(doc, "RecordToolbarButton").Attribute("Style"));
        Assert.NotNull(FindNamed(doc, "BuildInfoText"));

        Assert.Contains("\"home\" => (\"history\", null)", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void ResponsiveHeaderAndToolbarGridsWireTwoRowStackingHandlers()
    {
        var root = FindRepositoryRoot();
        var doc = LoadMainWindow();
        var shellCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Shell.cs"));

        Assert.Contains("ApplyResponsiveTwoClusterRowLayout(", shellCode, StringComparison.Ordinal);

        var specs = new[]
        {
            (GridName: "HistoryHeaderBarGrid", Handler: "HistoryHeaderBarGrid_SizeChanged", Primary: "HistoryFilterButtonsPanel", Secondary: "HistoryStatusChipsPanel"),
            (GridName: "WordListHeaderGrid", Handler: "WordListHeaderGrid_SizeChanged", Primary: "WordCountText", Secondary: "WordListActionButtonsPanel"),
            (GridName: "SnippetsToolbarGrid", Handler: "SnippetsToolbarGrid_SizeChanged", Primary: "SnippetSearchContainer", Secondary: "SnippetsToolbarActionsPanel"),
        };

        foreach (var spec in specs)
        {
            var grid = FindNamed(doc, spec.GridName);
            Assert.Equal("Grid", grid.Name.LocalName);
            Assert.Equal(spec.Handler, (string?)grid.Attribute("SizeChanged"));
            Assert.Contains(spec.Handler, shellCode, StringComparison.Ordinal);

            var rows = grid.Element(XName.Get("Grid.RowDefinitions", PresentationNamespace))?
                .Elements(XName.Get("RowDefinition", PresentationNamespace))
                .Select(r => (string?)r.Attribute("Height") ?? string.Empty)
                .ToArray() ?? [];
            Assert.Equal(["Auto", "Auto"], rows);

            var columns = grid.Element(XName.Get("Grid.ColumnDefinitions", PresentationNamespace))?
                .Elements(XName.Get("ColumnDefinition", PresentationNamespace))
                .Select(c => (string?)c.Attribute("Width") ?? string.Empty)
                .ToArray() ?? [];
            Assert.Equal(["*", "Auto"], columns);

            Assert.NotNull(FindNamed(grid, spec.Primary));
            var secondary = FindNamed(grid, spec.Secondary);
            Assert.Equal("1", (string?)secondary.Attribute("Grid.Column"));
        }

        Assert.Equal("NoWrap", (string?)FindNamed(doc, "WordCountText").Attribute("TextWrapping"));
        var snippetsActions = FindNamed(doc, "SnippetsToolbarActionsPanel");
        Assert.NotNull(FindNamed(snippetsActions, "ExportSnippetsButton"));
        Assert.NotNull(FindNamed(snippetsActions, "AddSnippetToolbarButton"));
    }

    private static XDocument LoadMainWindow() =>
        AppXamlSources.LoadMainWindowAndPagesDocument(FindRepositoryRoot());

    private static XElement FindNamed(XContainer container, string name) =>
        container.Descendants().Single(element =>
            string.Equals((string?)element.Attribute(XName.Get("Name", XamlNamespace)), name, StringComparison.Ordinal));

    // The other order compiles, passes every other test and closes the app at every start.
    [Fact]
    public void TheAppKnowsItsVersionBeforeMeetingsAsksForIt()
    {
        var app = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "App.xaml.cs"));

        var known = app.IndexOf("_updateService = ChooseUpdateService(", StringComparison.Ordinal);
        var asked = app.IndexOf("InitializeMeetingsInfrastructure();", StringComparison.Ordinal);

        Assert.True(known >= 0 && asked > known);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [Fact]
    public void SmartInsertionRowHasExpectedCopyHelpButtonAndAppWiring()
    {
        var root = FindRepositoryRoot();
        var document = LoadMainWindow();

        var label = FindNamed(document, "SmartInsertionToggleLabel");
        var toggle = FindNamed(document, "SmartInsertionToggle");
        Assert.Equal("internal", (string?)label.Attribute(XName.Get("FieldModifier", XamlNamespace)));
        Assert.Equal("internal", (string?)toggle.Attribute(XName.Get("FieldModifier", XamlNamespace)));
        Assert.Equal("{l:T Text='Smart insertion'}", (string?)label.Attribute("Text"));
        Assert.Equal("{StaticResource BrandToggleSwitchStyle}", (string?)toggle.Attribute("Style"));

        var headerGrid = label.Parent!;
        var helpButton = headerGrid.Element(XName.Get("Button", PresentationNamespace));
        Assert.NotNull(helpButton);
        Assert.Equal("{l:T Text='About Smart insertion'}", (string?)helpButton!.Attribute("AutomationProperties.Name"));

        var row = toggle.Parent!;
        var textStack = row.Elements(XName.Get("StackPanel", PresentationNamespace)).Single();
        var stackBlocks = textStack.Elements(XName.Get("TextBlock", PresentationNamespace)).ToArray();
        Assert.True(stackBlocks.Length >= 2);
        Assert.Equal("{l:T Text='Fits text to the spacing and capitals around your cursor.'}", (string?)stackBlocks[0].Attribute("Text"));
        var pausedNote = FindNamed(document, "SmartInsertionPausedText");
        Assert.Equal("{l:T Text='Paused while copy-only mode is on.'}", (string?)pausedNote.Attribute("Text"));

        var flyoutText = helpButton.Descendants(XName.Get("TextBlock", PresentationNamespace)).Single();
        Assert.Equal(
            "{l:T Text='Matches spacing and capitalization to the text around your cursor when you dictate into the middle of a sentence.'}",
            (string?)flyoutText.Attribute("Text"));

        var pageControls = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.PageControls.cs"));
        var settingsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        var appCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.xaml.cs"));
        var runtimeCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "App.DictationRuntime.cs"));

        Assert.Contains("SmartInsertionToggle => _settingsPageView?.ClipboardSectionView?.SmartInsertionToggle;", pageControls, StringComparison.Ordinal);
        Assert.Contains("SmartInsertionToggle.Toggled", settingsCs, StringComparison.Ordinal);
        Assert.Contains("SmartInsertionEnabled", settingsCs, StringComparison.Ordinal);
        Assert.Contains("SeamCasingOracleRuntime.Shared.Prewarm();", appCs, StringComparison.Ordinal);
        Assert.Contains("WindowsElsLanguageDetector", runtimeCs, StringComparison.Ordinal);
        Assert.Contains("osLanguageDetector: _elsLanguageDetector", runtimeCs, StringComparison.Ordinal);
    }
}
