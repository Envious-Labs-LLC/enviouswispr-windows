using System.Xml.Linq;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave2DictionarySnippetsMeetingsTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly string[] ExpectedDictionaryTitles = ["{l:T Text='Dictionary'}"];
    private static readonly string[] ExpectedDictionaryTabTags = ["your-words", "packs", "learn-from", "quick-add"];
    private static readonly string[] ExpectedDictionaryTabLabels = ["{l:T Text='Your Words'}", "{l:T Text='Vocabulary Packs'}", "{l:T Text='Learn from...'}", "{l:T Text='Quick Add'}"];
    private static readonly string[] ExpectedMeetingTabTags = ["general", "models", "summaries", "call-apps", "note-apps", "permissions"];
    private static readonly string[] ExpectedMeetingTabLabels = ["{l:T Text='General'}", "{l:T Text='Transcription'}", "{l:T Text='Summaries'}", "{l:T Text='Call Apps'}", "{l:T Text='Note Apps'}", "{l:T Text='Permissions'}"];
    private static readonly string[] ExpectedQuickAddAlias = ["envy wisper"];
    private static readonly string[] ExpectedMergedAliases = ["nvs wispr", "envy wisper"];
    private static readonly string[] ExpectedBuiltinAlias = ["air podz"];
    private static readonly string[] ExpectedCompetingAlias = ["other mishear"];

    [Fact]
    public void DictionaryAlignsHeaderTabsFlatCardsSingleImportAndQuickAddGuide()
    {
        var root = FindRepositoryRoot();
        var dictXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml");
        var dictDoc = XDocument.Load(dictXamlPath);
        var navCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Navigation.cs"));
        var dictCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Dictionary.cs"));

        var titles = dictDoc.Descendants(PresentationNamespace + "TextBlock")
            .Where(t => (string?)t.Attribute("Style") == "{StaticResource BrandPageTitleStyle}")
            .Select(t => (string?)t.Attribute("Text") ?? string.Empty)
            .ToArray();
        Assert.Equal(ExpectedDictionaryTitles, titles);

        var tabStrip = FindNamed(dictDoc, "DictionaryTabStrip");
        Assert.NotNull(tabStrip);
        var tabs = tabStrip!.Elements(PresentationNamespace + "Button").ToArray();
        Assert.Equal(4, tabs.Length);
        var tabTags = tabs.Select(t => (string?)t.Attribute("Tag") ?? string.Empty).ToArray();
        Assert.Equal(ExpectedDictionaryTabTags, tabTags);
        var tabLabels = tabs
            .Select(t => t.Descendants(PresentationNamespace + "TextBlock").Select(tb => (string?)tb.Attribute("Text") ?? string.Empty).Single())
            .ToArray();
        Assert.Equal(ExpectedDictionaryTabLabels, tabLabels);
        Assert.Null(FindNamed(dictDoc, "DictTabHelp"));
        Assert.Null(FindNamed(dictDoc, "DictPanelHelp"));

        var importButtons = dictDoc.Descendants(PresentationNamespace + "Button")
            .Where(b => string.Equals((string?)b.Attribute("Content"), "{l:T Text='Import...'}", StringComparison.Ordinal))
            .ToArray();
        var toolbarImport = Assert.Single(importButtons);
        Assert.Equal("ImportWordsMenuButton", NameOf(toolbarImport));

        var learnFrom = FindNamed(dictDoc, "DictPanelLearnFrom");
        var quickAdd = FindNamed(dictDoc, "DictPanelQuickAdd");
        Assert.NotNull(learnFrom);
        Assert.NotNull(quickAdd);
        Assert.DoesNotContain(
            learnFrom!.Descendants(PresentationNamespace + "Border"),
            b => (string?)b.Attribute("Style") == "{StaticResource BrandSectionCardStyle}");
        Assert.DoesNotContain(
            quickAdd!.Descendants(PresentationNamespace + "Border"),
            b => (string?)b.Attribute("Style") == "{StaticResource BrandSectionCardStyle}");

        Assert.Null(FindNamed(dictDoc, "SpokenFormBox"));
        Assert.Null(FindNamed(dictDoc, "ReplacementBox"));
        Assert.Null(FindNamed(dictDoc, "WordStrictnessComboBox"));
        Assert.NotNull(FindNamed(dictDoc, "QuickAddStep1Card"));
        Assert.NotNull(FindNamed(dictDoc, "QuickAddStep2Card"));
        Assert.NotNull(FindNamed(dictDoc, "QuickAddStep3Card"));
        Assert.NotNull(FindNamed(dictDoc, "QuickAddCurrentShortcutText"));
        Assert.NotNull(FindNamed(dictDoc, "QuickAddOpenDialogButton"));

        Assert.Contains("HandleOpenQuickAdd(selection, message)", navCs, StringComparison.Ordinal);
        Assert.Contains("initialWord: trimmedSelection", dictCs, StringComparison.Ordinal);
        Assert.Contains("initialAlias: trimmedSelection", dictCs, StringComparison.Ordinal);
        Assert.Contains("OpenPage(\"dictionary\", \"quick-add\")", dictCs, StringComparison.Ordinal);
        var wordsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.WordsAndSnippets.cs"));
        Assert.Contains("mergeDuplicateCanonical: isQuickAdd", wordsCs, StringComparison.Ordinal);
        Assert.DoesNotContain("DictTabHelp", dictCs, StringComparison.Ordinal);
        Assert.DoesNotContain("DictPanelHelp", dictCs, StringComparison.Ordinal);
    }

    [Fact]
    public void SnippetsRemovesGiantHeaderDuplicateImportFlowBoxAndInlineEditButton()
    {
        var root = FindRepositoryRoot();
        var snippetsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "SnippetsPageView.xaml");
        var snippetsDoc = XDocument.Load(snippetsPath);

        Assert.DoesNotContain(
            snippetsDoc.Descendants(PresentationNamespace + "TextBlock"),
            t => (string?)t.Attribute("Style") == "{StaticResource BrandPageTitleStyle}");
        Assert.Null(FindNamed(snippetsDoc, "SnippetFlowKeywordChipText"));
        Assert.Null(FindNamed(snippetsDoc, "SnippetFlowTriggerChipText"));
        Assert.Null(FindNamed(snippetsDoc, "SnippetFlowExpansionText"));

        var importButtons = snippetsDoc.Descendants(PresentationNamespace + "Button")
            .Where(b => string.Equals((string?)b.Attribute("Content"), "{l:T Text='Import...'}", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(importButtons);

        var snippetList = FindNamed(snippetsDoc, "SnippetList");
        Assert.NotNull(snippetList);
        Assert.Equal("SnippetList_ItemClick", (string?)snippetList!.Attribute("ItemClick"));
        Assert.Equal("True", (string?)snippetList.Attribute("IsItemClickEnabled"));
        Assert.DoesNotContain("EditSnippetRowButton_Click", snippetList.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EnviousMeetUsesSixSegmentedTabsBetaBadgeIconsHelpFlyoutsDividersAndIdleCollapsedLiveBanner()
    {
        var root = FindRepositoryRoot();
        var appRoot = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        var meetingsXamlPath = Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml");
        var meetingsDoc = AppXamlSources.LoadMeetingsPageDocument(root);
        var noteAppsXamlPath = Path.Combine(appRoot, "Pages", "NoteAppsView.xaml");
        var navCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Navigation.cs"));
        var engineCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingEngine.cs"));
        var callsCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.MeetingCalls.cs"));
        var meetingsCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Meetings.cs"));

        var betaChip = meetingsDoc.Descendants(PresentationNamespace + "Border")
            .FirstOrDefault(b => (string?)b.Attribute("Style") == "{StaticResource BrandAccentChipStyle}" &&
                b.Descendants(PresentationNamespace + "TextBlock").Any(t => (string?)t.Attribute("Text") == "{l:T Text='BETA'}"));
        Assert.NotNull(betaChip);

        var tabStrip = FindNamed(meetingsDoc, "MeetingsTabStrip");
        Assert.NotNull(tabStrip);
        var tabButtons = tabStrip!.Elements(PresentationNamespace + "Button").ToArray();
        Assert.Equal(6, tabButtons.Length);
        Assert.Equal(
            ExpectedMeetingTabTags,
            tabButtons.Select(b => (string?)b.Attribute("Tag") ?? string.Empty).ToArray());
        Assert.Equal(
            ExpectedMeetingTabLabels,
            tabButtons.Select(b => b.Descendants(PresentationNamespace + "TextBlock").Select(t => (string?)t.Attribute("Text") ?? string.Empty).Single()).ToArray());

        foreach (var panelName in new[]
                 {
                     "MeetingsPanelGeneral",
                     "MeetingsPanelModels",
                     "MeetingsPanelSummaries",
                     "MeetingsPanelCallApps",
                     "MeetingsPanelNoteApps",
                     "MeetingsPanelPermissions",
                 })
        {
            Assert.NotNull(FindNamed(meetingsDoc, panelName));
        }

        Assert.Null(FindNamed(meetingsDoc, "MeetingsRecordToggleButton"));
        Assert.NotNull(FindNamed(meetingsDoc, "MeetingsViewHistoryButton"));
        var activeBanner = FindNamed(meetingsDoc, "MeetingsActiveRecordingBanner");
        Assert.NotNull(activeBanner);
        Assert.Equal("Collapsed", (string?)activeBanner!.Attribute("Visibility"));

        // The Transcription and Note Apps tabs have their own files.
        var meetingsPage = new XElement(
            "page",
            meetingsDoc.Root,
            XDocument.Load(Path.Combine(Path.GetDirectoryName(meetingsXamlPath)!, "MeetingTranscriptionView.xaml")).Root,
            XDocument.Load(noteAppsXamlPath).Root);
        var helpButtons = meetingsPage.Descendants(PresentationNamespace + "Button")
            .Where(b => (string?)b.Attribute("Style") == "{StaticResource BrandHelpButtonStyle}")
            .ToArray();
        Assert.True(helpButtons.Length >= 10, $"Expected consistent ? help buttons across EnviousMeet, found {helpButtons.Length}.");

        var accentIcons = meetingsPage.Descendants(PresentationNamespace + "FontIcon")
            .Where(i => (string?)i.Attribute("Foreground") == "{ThemeResource BrandAccentBrush}" &&
                (string?)i.Attribute("Width") == "{StaticResource BrandRowIconColumnWidth}")
            .ToArray();
        Assert.True(accentIcons.Length >= 12, $"Expected consistent BrandAccentBrush row icons, found {accentIcons.Length}.");

        var dividers = meetingsPage.Descendants(PresentationNamespace + "Border")
            .Where(b => (string?)b.Attribute("Height") == "1" &&
                (string?)b.Attribute("Background") == "{ThemeResource BrandDividerBrush}")
            .ToArray();
        Assert.True(dividers.Length >= 8, $"Expected 1px row dividers across EnviousMeet settings cards, found {dividers.Length}.");

        Assert.Contains("SelectMeetingsTab(targetTab)", navCs, StringComparison.Ordinal);
        Assert.Contains("SelectMeetingsTab(\"summaries\")", engineCs, StringComparison.Ordinal);

        foreach (var path in new[]
                 {
                     Path.Combine(appRoot, "Pages", "DictionaryPageView.xaml"),
                     Path.Combine(appRoot, "Pages", "DictionaryPageView.xaml.cs"),
                     Path.Combine(appRoot, "MainWindow.Dictionary.cs"),
                     Path.Combine(appRoot, "Pages", "SnippetsPageView.xaml"),
                     Path.Combine(appRoot, "Pages", "SnippetsPageView.xaml.cs"),
                     Path.Combine(appRoot, "MainWindow.Snippets.cs"),
                     meetingsXamlPath,
                     Path.Combine(appRoot, "Pages", "MeetingSummariesView.xaml"),
                     Path.Combine(appRoot, "MainWindow.MeetingSummaries.cs"),
                     Path.Combine(appRoot, "Pages", "MeetingsPageView.xaml.cs"),
                     noteAppsXamlPath,
                     Path.Combine(appRoot, "Pages", "NoteAppsView.xaml.cs"),
                     Path.Combine(appRoot, "MainWindow.NoteClients.cs"),
                     Path.Combine(appRoot, "MainWindow.Meetings.cs"),
                     Path.Combine(appRoot, "MainWindow.MeetingCalls.cs"),
                     Path.Combine(appRoot, "MainWindow.MeetingEngine.cs"),
                 })
        {
            var content = File.ReadAllText(path);
            Assert.DoesNotContain('\u2014', content);
            Assert.DoesNotContain('\u2013', content);
        }

        var meetingEntries = SettingsSearchCatalog.Entries.Where(e => e.PageTag == "meetings").ToArray();
        Assert.Contains(meetingEntries, e => e.TabKey == "call-apps");
        Assert.Contains(meetingEntries, e => e.TabKey == "permissions");
        Assert.All(meetingEntries, e => Assert.NotNull(e.TabKey));
        var summaryProvider = Assert.Single(meetingEntries, e => e.Id == "meetings.summary-provider");
        Assert.Equal("MeetingSummaryChangeButton", summaryProvider.FallbackElementName);
        var summaryModel = Assert.Single(meetingEntries, e => e.Id == "meetings.summary-model");
        Assert.Contains(summaryModel.EnumerateFallbackSteps(), step => step.ElementName == "MeetingSummaryChangeButton");
        var audioCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.AudioAndChimes.cs"));
        Assert.Contains("RefreshMeetingsPermissionsUi();", audioCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MeetingsRecordToggleButton", callsCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MeetingsRecordToggleButton", meetingsCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuickAddMergeSaveAppendsMishearingToExistingUserAndBuiltinWordsAndRejectsCompetingAlias()
    {
        var store = new MemorySettingsStore();
        var existingUserWord = new CustomWordEntry(
            ["nvs wispr"],
            "EnviousWispr",
            MatchStrictness.Default,
            WordCategory.Brand,
            id: "word-1");
        var otherUserWord = new CustomWordEntry(
            ["other mishear"],
            "OtherTerm",
            MatchStrictness.Default,
            WordCategory.General,
            id: "word-2");
        var settings = AppSettings.Default with
        {
            UserData = new ReusableUserData([existingUserWord, otherUserWord], []),
        };
        var presenter = new VocabularyPresenter(new SettingsPresenter(store, settings));

        // 1. Default non-QuickAdd save refuses duplicate canonical word.
        var nonMerge = await presenter.AddMultiAliasWordAsync(
            ExpectedQuickAddAlias,
            "EnviousWispr",
            MatchStrictness.Default,
            WordCategory.Brand);
        Assert.True(nonMerge.Saved);
        Assert.Equal(WordEditRefusal.DuplicateReplacement, nonMerge.Value.Refusal);

        // 2. Quick Add merge save appends new mishearing onto existing user word without losing prior aliases.
        var mergedUser = await presenter.AddMultiAliasWordAsync(
            ExpectedQuickAddAlias,
            "EnviousWispr",
            MatchStrictness.Default,
            WordCategory.General,
            mergeDuplicateCanonical: true);
        Assert.True(mergedUser.Saved);
        Assert.Null(mergedUser.Value.Refusal);
        var updatedWord = Assert.Single(store.Saved!.UserData.CustomWords, w => w.Id == "word-1");
        Assert.Equal(ExpectedMergedAliases, updatedWord.Aliases);

        // 3. Quick Add merge save promotes and merges onto an existing built-in pack word.
        var mergedBuiltin = await presenter.AddMultiAliasWordAsync(
            ExpectedBuiltinAlias,
            "AirPods",
            MatchStrictness.Default,
            WordCategory.General,
            mergeDuplicateCanonical: true);
        Assert.True(mergedBuiltin.Saved);
        Assert.Null(mergedBuiltin.Value.Refusal);
        var promotedBuiltin = Assert.Single(store.Saved.UserData.CustomWords, w => w.Replacement == "AirPods");
        Assert.Contains("air podz", promotedBuiltin.Aliases, StringComparer.OrdinalIgnoreCase);

        // 4. Quick Add still refuses stealing an alias already bound to another word.
        var clash = await presenter.AddMultiAliasWordAsync(
            ExpectedCompetingAlias,
            "EnviousWispr",
            MatchStrictness.Default,
            WordCategory.General,
            mergeDuplicateCanonical: true);
        Assert.True(clash.Saved);
        Assert.Equal(WordEditRefusal.DuplicateSpokenForm, clash.Value.Refusal);
    }

    private sealed class MemorySettingsStore : ISettingsStore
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

    private static string? NameOf(XElement element) => (string?)element.Attribute(XamlNamespace + "Name");

    private static XElement? FindNamed(XDocument doc, string name) =>
        doc.Descendants().SingleOrDefault(e => string.Equals(NameOf(e), name, StringComparison.Ordinal));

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

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
