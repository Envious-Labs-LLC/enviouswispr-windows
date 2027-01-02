using System.Globalization;
using System.Xml.Linq;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave11ASettingsControlsAndLibraryCraftTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void ApiKeyRemovalCopyNamesProviderAffectedFeaturesAndChatGptSignInReassurance()
    {
        Assert.Equal("Remove key...", ProviderKeyRemovalCopy.RemoveKeyButtonText);
        Assert.Equal("Remove key", ProviderKeyRemovalCopy.ConfirmButtonText);
        Assert.Equal("Cancel", ProviderKeyRemovalCopy.CancelButtonText);

        foreach (var provider in new[] { PolishProvider.OpenAI, PolishProvider.Anthropic, PolishProvider.Gemini })
        {
            var title = ProviderKeyRemovalCopy.ConfirmTitle(provider);
            var message = ProviderKeyRemovalCopy.ConfirmMessage(provider);
            var displayName = PolishProviderCopy.DisplayName(provider);

            Assert.Contains(displayName, title, StringComparison.Ordinal);
            Assert.Contains(displayName, message, StringComparison.Ordinal);
            Assert.Contains("AI Polish", message, StringComparison.Ordinal);
            Assert.Contains("Transcribe a File", message, StringComparison.Ordinal);
            Assert.Contains("meeting summaries", message, StringComparison.Ordinal);
            Assert.DoesNotContain('\u2014', title);
            Assert.DoesNotContain('\u2013', title);
            Assert.DoesNotContain('\u2014', message);
            Assert.DoesNotContain('\u2013', message);
        }

        Assert.Contains(
            "Your ChatGPT sign-in stays active.",
            ProviderKeyRemovalCopy.ConfirmMessage(PolishProvider.OpenAI),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ChatGPT sign-in",
            ProviderKeyRemovalCopy.ConfirmMessage(PolishProvider.Anthropic),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ChatGPT sign-in",
            ProviderKeyRemovalCopy.ConfirmMessage(PolishProvider.Gemini),
            StringComparison.Ordinal);

        var hits = SettingsSearchCatalog.Search("remove key");
        Assert.Contains(hits, hit => hit.Entry.Id == "ai-polish.api-key");
    }

    [Fact]
    public void SettingsMarkupAndCodeWireApiKeyRemovalConfirmation()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var removeBtn = FindNamed(settingsDoc, "RemoveApiKeyButton");
        Assert.NotNull(removeBtn);
        Assert.Equal("{l:T Text='Remove key...'}", (string?)removeBtn!.Attribute("Content"));
        Assert.Equal("{StaticResource BrandDestructiveButtonStyle}", (string?)removeBtn.Attribute("Style"));

        var aiPolishCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AiPolish.cs"));
        Assert.Contains("ProviderKeyRemovalCopy.ConfirmTitle(provider)", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("ProviderKeyRemovalCopy.ConfirmMessage(provider)", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("ProviderKeyRemovalCopy.ConfirmButtonText", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("ProviderKeyRemovalCopy.CancelButtonText", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("ProviderKeyRemovalCopy.RemoveKeyButtonText", aiPolishCode, StringComparison.Ordinal);
    }

    [Fact]
    public void PolishModelRowPresentationCoversEmptyKeySavedLoadedAndSavedModelDuringRefresh()
    {
        var savedKeyEmpty = PolishModelRowPresentation.Describe(
            PolishProvider.OpenAI,
            hasSavedCredential: true,
            isPlanMode: false,
            hasLoadedModels: false,
            hasSavedModelForProvider: false,
            isRefreshing: false,
            pickerHasItems: false);
        Assert.False(savedKeyEmpty.ShowPickerRow);
        Assert.True(savedKeyEmpty.ShowNotLoadedRow);
        Assert.Equal("Key saved. No models loaded.", savedKeyEmpty.NotLoadedMessage);
        Assert.True(savedKeyEmpty.ShowRefreshRow);
        Assert.Equal("Refresh models", savedKeyEmpty.RefreshButtonText);
        Assert.True(savedKeyEmpty.UsePrimaryRefreshButton);

        var savedKeyRefreshingEmpty = PolishModelRowPresentation.Describe(
            PolishProvider.OpenAI,
            hasSavedCredential: true,
            isPlanMode: false,
            hasLoadedModels: false,
            hasSavedModelForProvider: false,
            isRefreshing: true,
            pickerHasItems: false);
        Assert.False(savedKeyRefreshingEmpty.ShowPickerRow);
        Assert.True(savedKeyRefreshingEmpty.ShowNotLoadedRow);
        Assert.False(savedKeyRefreshingEmpty.RefreshEnabled);
        Assert.False(savedKeyRefreshingEmpty.UsePrimaryRefreshButton);

        var savedModelWhileRefreshing = PolishModelRowPresentation.Describe(
            PolishProvider.OpenAI,
            hasSavedCredential: true,
            isPlanMode: false,
            hasLoadedModels: false,
            hasSavedModelForProvider: true,
            isRefreshing: true,
            pickerHasItems: true);
        Assert.True(savedModelWhileRefreshing.ShowPickerRow);
        Assert.True(savedModelWhileRefreshing.PickerEnabled);
        Assert.False(savedModelWhileRefreshing.ShowNotLoadedRow);
        Assert.Equal("Refresh", savedModelWhileRefreshing.RefreshButtonText);
        Assert.False(savedModelWhileRefreshing.UsePrimaryRefreshButton);

        var loaded = PolishModelRowPresentation.Describe(
            PolishProvider.Anthropic,
            hasSavedCredential: true,
            isPlanMode: false,
            hasLoadedModels: true,
            hasSavedModelForProvider: false,
            isRefreshing: false,
            pickerHasItems: true);
        Assert.True(loaded.ShowPickerRow);
        Assert.True(loaded.PickerEnabled);
        Assert.False(loaded.ShowNotLoadedRow);
        Assert.Equal("Refresh", loaded.RefreshButtonText);
        Assert.False(loaded.UsePrimaryRefreshButton);

        var missingKey = PolishModelRowPresentation.Describe(
            PolishProvider.Gemini,
            hasSavedCredential: false,
            isPlanMode: false,
            hasLoadedModels: false,
            hasSavedModelForProvider: false,
            isRefreshing: false,
            pickerHasItems: false);
        Assert.False(missingKey.ShowPickerRow);
        Assert.True(missingKey.ShowKeyRequiredRow);
        Assert.False(missingKey.ShowNotLoadedRow);
        Assert.False(missingKey.ShowRefreshRow);

        var none = PolishModelRowPresentation.Describe(
            PolishProvider.None,
            hasSavedCredential: false,
            isPlanMode: false,
            hasLoadedModels: false,
            hasSavedModelForProvider: false,
            isRefreshing: false,
            pickerHasItems: false);
        Assert.False(none.ShowPickerRow);
        Assert.False(none.ShowKeyRequiredRow);
        Assert.False(none.ShowNotLoadedRow);
        Assert.False(none.ShowRefreshRow);

        var friendly = CloudModelDisplayNames.Format("gpt-5.4-mini", PolishProvider.OpenAI);
        Assert.False(PolishModelRowPresentation.IsRawModelId("gpt-5.4-mini", friendly));
        var rawCustom = CloudModelDisplayNames.Format("ft:gpt-4o-mini-org", PolishProvider.OpenAI);
        Assert.True(PolishModelRowPresentation.IsRawModelId("ft:gpt-4o-mini-org", rawCustom));
        Assert.True(PolishModelRowPresentation.IsRawModelId("qwen2.5:7b", CloudModelDisplayNames.Format("qwen2.5:7b", PolishProvider.Ollama)));
        Assert.False(PolishModelRowPresentation.IsRawModelId(string.Empty, "No models listed"));
    }

    [Fact]
    public void SettingsMarkupAndCodeWirePolishModelRowClarityAndMonospaceIds()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var notLoadedRow = FindNamed(settingsDoc, "CloudModelsNotLoadedRow");
        var notLoadedText = FindNamed(settingsDoc, "CloudModelsNotLoadedText");
        var picker = FindNamed(settingsDoc, "PolishModelPicker");
        Assert.NotNull(notLoadedRow);
        Assert.NotNull(notLoadedText);
        Assert.Equal("{l:T Text='Key saved. No models loaded.'}", (string?)notLoadedText!.Attribute("Text"));
        Assert.NotNull(picker);
        Assert.Equal("{StaticResource BrandTrimmedDisplayNameTemplate}", (string?)picker!.Attribute("ItemTemplate"));
        Assert.Equal("PolishModelPicker_DropDownOpened", (string?)picker.Attribute("DropDownOpened"));

        var aiPolishCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AiPolish.cs"));
        Assert.Contains("PolishModelRowPresentation.Describe", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("PolishModelRowPresentation.IsRawModelId", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("Cascadia Mono, Consolas, Courier New", aiPolishCode, StringComparison.Ordinal);
        Assert.Contains("CloudModelsNotLoadedRow.Visibility", aiPolishCode, StringComparison.Ordinal);
    }

    [Fact]
    public void HistorySearchScopesCopyPerTabAndKeepsNonShiftingClearSlot()
    {
        Assert.Equal("Search history", HistoryDiaryPresentation.SearchPlaceholder(HistoryKindFilter.Dictation));
        Assert.Equal("Search history", HistoryDiaryPresentation.SearchPlaceholder(HistoryKindFilter.All));
        Assert.Equal("Search transcripts", HistoryDiaryPresentation.SearchPlaceholder(HistoryKindFilter.TranscribeFile));
        Assert.Equal("Search meetings", HistoryDiaryPresentation.SearchPlaceholder(HistoryKindFilter.Meeting));
        Assert.Equal("Search transcripts", HistoryDiaryPresentation.SearchAccessibleName(HistoryKindFilter.TranscribeFile));
        Assert.Equal("Search meetings", HistoryDiaryPresentation.SearchAccessibleName(HistoryKindFilter.Meeting));

        var root = FindRepositoryRoot();
        var mainWindowDoc = LoadAppXaml(root, "MainWindow.xaml");
        var searchBox = FindNamed(mainWindowDoc, "HistorySearchBox");
        var inlineClear = FindNamed(mainWindowDoc, "InlineClearHistorySearchButton");
        Assert.NotNull(searchBox);
        Assert.Equal("{l:T Text='Search history'}", (string?)searchBox!.Attribute("PlaceholderText"));
        Assert.NotNull(inlineClear);
        Assert.Null(inlineClear!.Attribute("Visibility"));
        Assert.Equal("32", (string?)inlineClear.Attribute("Width"));
        Assert.Equal("0", (string?)inlineClear.Attribute("Opacity"));

        var historyCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.History.cs"));
        var historyCardsCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.History.Cards.cs"));
        Assert.Contains("HistoryDiaryPresentation.SearchPlaceholder(_historyKindFilter)", historyCardsCode, StringComparison.Ordinal);
        Assert.Contains("UpdateHistorySearchScopeUi();", historyCode, StringComparison.Ordinal);
        Assert.Contains("UpdateInlineClearHistorySearchState(hasText);", historyCode, StringComparison.Ordinal);

        var clearMethod = CSharpSyntaxTree.ParseText(historyCode)
            .GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ClearHistorySearchButton_Click");
        var clearText = clearMethod.Body!.ToFullString();
        Assert.DoesNotContain("_historyKindFilter =", clearText, StringComparison.Ordinal);
        Assert.DoesNotContain("_historyDateRangeFilter =", clearText, StringComparison.Ordinal);
    }

    private static readonly string[] ExpectedRemainingIds = ["word-1", "word-3"];

    [Fact]
    public void DictionarySelectionPresentationTracksHiddenIdsShowSelectedAndSelectMatches()
    {
        var w1 = new CustomWordEntry(["api"], "API", category: WordCategory.Acronym, id: "word-1");
        var w2 = new CustomWordEntry(["k8s"], "Kubernetes", category: WordCategory.Domain, id: "word-2");
        var w3 = new CustomWordEntry(["sarah"], "Sarah", category: WordCategory.Person, id: "word-3");

        var selected = new HashSet<string>(["word-1", "word-3", "deleted-word"], StringComparer.Ordinal);
        var pruned = DictionarySelectionPresentation.PruneSelectedIds(selected, [w1, w2, w3]);
        Assert.Equal(ExpectedRemainingIds, pruned.Order(StringComparer.Ordinal));

        var resolved = DictionarySelectionPresentation.FilterSelectedWords([w1, w2, w3], pruned);
        Assert.Equal(ExpectedRemainingIds, resolved.Select(w => w.Id));

        Assert.False(DictionarySelectionPresentation.IsNarrowed("all", string.Empty));
        Assert.True(DictionarySelectionPresentation.IsNarrowed("acronym", string.Empty));
        Assert.True(DictionarySelectionPresentation.IsNarrowed("all", "api"));

        var withHidden = DictionarySelectionPresentation.Describe(
            selectedCount: 3,
            visibleSelectedCount: 1,
            visibleRowCount: 1,
            totalWordCount: 5,
            isNarrowedBySearchOrFilter: true,
            showSelectedOnly: false);
        Assert.Equal(2, withHidden.HiddenSelectedCount);
        Assert.Equal("3 selected (2 hidden)", withHidden.SelectionSummaryText);
        Assert.True(withHidden.ShowSelectionSummary);
        Assert.True(withHidden.ShowSelectedToggleVisible);
        Assert.False(withHidden.IsShowSelectedActive);
        Assert.True(withHidden.AreSearchAndFiltersEnabled);
        Assert.Equal("Select matches", withHidden.SelectAllButtonText);
        Assert.True(withHidden.CanDeleteSelected);

        var showSelectedActive = DictionarySelectionPresentation.Describe(
            selectedCount: 3,
            visibleSelectedCount: 3,
            visibleRowCount: 3,
            totalWordCount: 5,
            isNarrowedBySearchOrFilter: true,
            showSelectedOnly: true);
        Assert.True(showSelectedActive.IsShowSelectedActive);
        Assert.True(showSelectedActive.ShowSelectedToggleVisible);
        Assert.False(showSelectedActive.AreSearchAndFiltersEnabled);
        Assert.True(showSelectedActive.SearchAndFiltersOpacity < 1.0);
        Assert.Equal("3 selected", showSelectedActive.SelectionSummaryText);
        Assert.Equal("Select all", showSelectedActive.SelectAllButtonText);
    }

    [Fact]
    public void DictionaryAndSnippetsAlignImportCopyAndWireShowSelectedBar()
    {
        var root = FindRepositoryRoot();
        var dictDoc = LoadAppXaml(root, "Pages", "DictionaryPageView.xaml");
        var snippetsDoc = LoadAppXaml(root, "Pages", "SnippetsPageView.xaml");

        Assert.Null(FindNamed(dictDoc, "BannerImportWordsButton"));
        var toolbarImport = FindNamed(dictDoc, "ImportWordsMenuButton");
        var showSelected = FindNamed(dictDoc, "ShowSelectedWordsButton");
        Assert.NotNull(toolbarImport);
        Assert.NotNull(showSelected);
        Assert.Equal("{l:T Text='Import...'}", (string?)toolbarImport!.Attribute("Content"));
        Assert.Equal("{l:T Text='Show selected'}", (string?)showSelected!.Attribute("Content"));

        var dictImports = dictDoc.Descendants(PresentationNs + "Button")
            .Where(b => ((string?)b.Attribute("Content"))?.StartsWith("{l:T Text='Import", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.Single(dictImports);

        var snippetsImports = snippetsDoc.Descendants(PresentationNs + "Button")
            .Where(b => ((string?)b.Attribute("Content"))?.StartsWith("{l:T Text='Import", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.Single(snippetsImports);
        Assert.Equal("{l:T Text='Import...'}", (string?)snippetsImports[0].Attribute("Content"));

        var dictCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        Assert.Contains("_selectedWordIds", dictCs, StringComparison.Ordinal);
        Assert.Contains("ShowSelectedWordsButton_Click", dictCs, StringComparison.Ordinal);
        Assert.Contains("DictionarySelectionPresentation.Describe", dictCs, StringComparison.Ordinal);
        Assert.Contains("ApplySearchAndFilterAvailability", dictCs, StringComparison.Ordinal);
    }

    [Fact]
    public void SoundsInstructionLeadsChimesSectionAndDropZoneHandlesHoverDragAndExit()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var soundSection = FindNamed(settingsDoc, "SoundSection")!;
        var elements = soundSection.Descendants().ToList();
        var chooseSoundHeading = elements.Single(e =>
            e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "{l:T Text='CHOOSE A CHIME'}");
        var chimeInstruction = FindNamed(settingsDoc, "ChimeInstructionText");
        Assert.NotNull(chimeInstruction);
        Assert.Null(settingsDoc.Descendants().FirstOrDefault(e => (string?)e.Attribute(XamlNs + "Name") == "ChimeSummaryHeaderCard"));

        var headingIndex = elements.IndexOf(chooseSoundHeading);
        var instructionIndex = elements.IndexOf(chimeInstruction!);
        Assert.Equal(headingIndex + 1, instructionIndex);

        // A file can be dropped anywhere on the file page, and the page answers while it is held over it.
        Assert.Equal("True", (string?)FindNamed(settingsDoc, "PageFrame")!.Attribute("AllowDrop"));
        var appDir = Path.Combine(root, "src", "Production", "EnviousWispr.App");
        Assert.Contains(
            "internal UIElement DropTarget => PageFrame;",
            File.ReadAllText(Path.Combine(appDir, "Pages", "TranscribeFile", "TranscribeFilePageView.xaml.cs")),
            StringComparison.Ordinal);
        Assert.Contains(
            "WireTranscribeFileDrop(page);",
            File.ReadAllText(Path.Combine(appDir, "MainWindow.TranscribeFile.cs")),
            StringComparison.Ordinal);
        var drop = File.ReadAllText(Path.Combine(appDir, "MainWindow.TranscribeFileDropZone.cs"));
        Assert.Contains("page.DropTarget.DragOver += TranscribeFile_DragOver;", drop, StringComparison.Ordinal);
        Assert.Contains("page.DropTarget.DragLeave += (_, _) => page.StartStep.SetDragOver(false);", drop, StringComparison.Ordinal);
        Assert.Contains("page.DropTarget.Drop += async (_, args) =>", drop, StringComparison.Ordinal);
        Assert.Contains("await TakeDroppedFileAsync(args.DataView)", drop, StringComparison.Ordinal);
        Assert.Contains("ReplaceFileAsync(file.Path, FileImportJourneySource.Drop)", drop, StringComparison.Ordinal);
    }

    [Fact]
    public void LockedClipboardSwitchesHideNormalDescriptionAndKeepAccessibleDisabledContrastAndPauseFormatIsExact()
    {
        Assert.Equal("1.5 s", AutoStopDurationFormatting.FormatSeconds(1.5, CultureInfo.InvariantCulture));
        Assert.Equal("2 s", AutoStopDurationFormatting.FormatSeconds(2.0, CultureInfo.InvariantCulture));
        Assert.Equal("1.5 s", AutoStopDurationFormatting.FormatSeconds(1.5000000000000002, CultureInfo.InvariantCulture));
        Assert.Equal("2.25 s", AutoStopDurationFormatting.FormatSeconds(2.254, CultureInfo.InvariantCulture));
        Assert.Equal("1,5 s", AutoStopDurationFormatting.FormatSeconds(1.5, CultureInfo.GetCultureInfo("fr-FR")));
        Assert.Equal(
            $"{DictationPreferences.Default.AutoStopSilenceSeconds.ToString("0.##", CultureInfo.InvariantCulture)} s",
            AutoStopDurationFormatting.FormatSeconds(double.NaN, CultureInfo.InvariantCulture));

        var root = FindRepositoryRoot();
        var controlsDoc = LoadAppXaml(root, "Theme", "Controls.xaml");
        var toggleStyle = controlsDoc.Descendants(PresentationNs + "Style")
            .Single(e => (string?)e.Attribute(XamlNs + "Key") == "BrandToggleSwitchStyle");
        var disabledState = toggleStyle.Descendants(PresentationNs + "VisualState")
            .Single(e => (string?)e.Attribute(XamlNs + "Name") == "Disabled");
        var outerBorderStrokeAnim = disabledState.Descendants(PresentationNs + "ObjectAnimationUsingKeyFrames")
            .Single(e => (string?)e.Attribute("Storyboard.TargetName") == "OuterBorder"
                && (string?)e.Attribute("Storyboard.TargetProperty") == "Stroke");
        var keyFrame = outerBorderStrokeAnim.Descendants(PresentationNs + "DiscreteObjectKeyFrame").Single();
        Assert.Equal("{ThemeResource BrandControlBorderBrush}", (string?)keyFrame.Attribute("Value"));

        // A {ThemeResource} colour in a key frame resolves against the Windows theme, not the theme the window
        // asks for (#502). The template sets whole brushes instead.
        Assert.DoesNotContain(
            toggleStyle.Descendants(),
            e => (e.Name.LocalName.Contains("ColorKeyFrame", StringComparison.Ordinal) || e.Name.LocalName == "ColorAnimation")
                && e.Attributes().Any(a => a.Value.StartsWith("{ThemeResource ", StringComparison.Ordinal)));

        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        foreach (var descName in new[]
        {
            "ReturnToStartWindowDescriptionText",
            "SmartInsertionDescriptionText",
            "RemoteDesktopDescriptionText",
        })
        {
            Assert.NotNull(FindNamed(settingsDoc, descName));
        }

        Assert.NotNull(FindNamed(settingsDoc, "AutoStopSecondsValueText"));

        var settingsCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        Assert.Contains("ReturnToStartWindowDescriptionText.Visibility = descriptionVisibility;", settingsCode, StringComparison.Ordinal);
        Assert.Contains("SmartInsertionDescriptionText.Visibility = descriptionVisibility;", settingsCode, StringComparison.Ordinal);
        Assert.Contains("RemoteDesktopDescriptionText.Visibility = descriptionVisibility;", settingsCode, StringComparison.Ordinal);

        var keybindsCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Keybinds.cs"));
        Assert.Contains("AutoStopDurationFormatting.FormatSeconds", keybindsCode, StringComparison.Ordinal);
        Assert.Contains("UpdateAutoStopDurationDisplay()", keybindsCode, StringComparison.Ordinal);

        Assert.Contains("AutoStopSecondsBox.NumberFormatter", settingsCode, StringComparison.Ordinal);
        Assert.Contains("Increment = 0.01", settingsCode, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowSelectedRefreshesImmediatelyWhenRowsAreUncheckedAndConsolidatesOnSelectedIds()
    {
        var oneRemaining = DictionarySelectionPresentation.Describe(
            selectedCount: 1,
            visibleSelectedCount: 1,
            visibleRowCount: 1,
            totalWordCount: 5,
            isNarrowedBySearchOrFilter: true,
            showSelectedOnly: true);
        Assert.True(oneRemaining.IsShowSelectedActive);
        Assert.Equal("1 selected", oneRemaining.SelectionSummaryText);
        Assert.True(oneRemaining.ShowSelectionSummary);

        var noneRemaining = DictionarySelectionPresentation.Describe(
            selectedCount: 0,
            visibleSelectedCount: 0,
            visibleRowCount: 0,
            totalWordCount: 5,
            isNarrowedBySearchOrFilter: true,
            showSelectedOnly: true);
        Assert.False(noneRemaining.IsShowSelectedActive);
        Assert.False(noneRemaining.ShowSelectedToggleVisible);

        var root = FindRepositoryRoot();
        var dictCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        var tree = CSharpSyntaxTree.ParseText(dictCs).GetRoot();

        var listSelectionChanged = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ListSelectionChanged");
        var showSelectedBranches = listSelectionChanged.Body!.DescendantNodes()
            .OfType<IfStatementSyntax>()
            .Where(s => s.Condition.ToString() == "_showSelectedWordsOnly")
            .ToArray();
        var showSelectedBranch = Assert.Single(showSelectedBranches);
        Assert.Contains("ScheduleRefresh(Host.CurrentCustomWords, debounce: false);", showSelectedBranch.ToString(), StringComparison.Ordinal);

        var selectAll = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "SelectAllWordsButton_Click");
        var selectAllClearRefresh = selectAll.Body!.DescendantNodes()
            .OfType<IfStatementSyntax>()
            .Single(s => s.Condition.ToString() == "_showSelectedWordsOnly");
        Assert.Contains("ScheduleRefresh(Host.CurrentCustomWords, debounce: false);", selectAllClearRefresh.ToString(), StringComparison.Ordinal);

        var updateUi = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "UpdateSelectionUi");
        Assert.Contains("var totalSelected = _isDictionaryMassEdit ? _selectedWordIds.Count : visibleSelected;", updateUi.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DiscoveredCloudModelCacheStaysScopedToApiKeyModeAndAvoidsUnusedRefreshState()
    {
        var root = FindRepositoryRoot();
        var aiPolishCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AiPolish.cs"));

        Assert.DoesNotContain("_polishModelRefreshGeneration", aiPolishCs, StringComparison.Ordinal);
        Assert.DoesNotContain("_activePolishModelRefreshToken", aiPolishCs, StringComparison.Ordinal);

        var tree = CSharpSyntaxTree.ParseText(aiPolishCs).GetRoot();
        var refreshMethod = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "RefreshPolishModelChoicesAsync");
        var refreshText = refreshMethod.Body!.ToString();

        Assert.Contains("!isPlanMode", refreshText, StringComparison.Ordinal);
        Assert.Contains("PopulatePolishModelPickerItems(provider, displayedChoices.Models, resolvedIndex);", refreshText, StringComparison.Ordinal);
        Assert.Contains("isCloudProvider && !isPlanMode && discoveryReady", refreshText, StringComparison.Ordinal);
        Assert.Contains("isCloudProvider && !isPlanMode && _discoveredCloudModelIds.TryGetValue", NormalizeWhitespace(refreshText), StringComparison.Ordinal);

        var fasterMethod = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "UpdateFasterPolishUi");
        Assert.Contains("!isPlanMode && _discoveredCloudModelIds.TryGetValue", fasterMethod.Body!.ToString(), StringComparison.Ordinal);

        var launchOutcomeMethod = tree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ApplyCloudKeyLaunchOutcome");
        Assert.Contains("!isPlanOutcome", launchOutcomeMethod.Body!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DictionaryPageViewDetachClearsSelectionAndMarksInactiveBeforeClearingRowsDuringShutdown()
    {
        var root = FindRepositoryRoot();
        var dictCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        var dictTree = CSharpSyntaxTree.ParseText(dictCs).GetRoot();

        var detach = dictTree.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Detach");
        var detachBody = detach.Body!.ToString();
        var detachPos = detachBody.IndexOf("_isDetached = true;", StringComparison.Ordinal);
        var clearSelectionPos = detachBody.IndexOf("DictionaryList.SelectedItems.Clear();", StringComparison.Ordinal);
        var modeNonePos = detachBody.IndexOf("DictionaryList.SelectionMode = ListViewSelectionMode.None;", StringComparison.Ordinal);
        var clearRowsPos = detachBody.IndexOf("_dictionaryRows.Clear();", StringComparison.Ordinal);
        Assert.True(detachPos >= 0 && clearSelectionPos > detachPos && modeNonePos > clearSelectionPos && clearRowsPos > modeNonePos);
        Assert.Contains("_isReconcilingDictionarySelection = true;", detachBody, StringComparison.Ordinal);

        foreach (var guardedMethod in new[] { "ListSelectionChanged", "ScheduleRefresh", "ApplyFilteredDictionaryRows", "UpdateSelectionUi" })
        {
            var method = dictTree.DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == guardedMethod);
            Assert.Contains("if (IsInactive)", method.Body!.ToString(), StringComparison.Ordinal);
        }

        var settingsCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        var updateButtons = CSharpSyntaxTree.ParseText(settingsCs).GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "UpdateSelectionDependentButtons");
        Assert.Contains("_shuttingDownProductWindows || _session.Closing", updateButtons.Body!.ToString(), StringComparison.Ordinal);

        var mainDictCs = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Dictionary.cs"));
        Assert.Contains("IsClosing => _session.Closing || _shuttingDownProductWindows;", mainDictCs, StringComparison.Ordinal);
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static XDocument LoadAppXaml(string root, params string[] relativeParts)
    {
        var path = Path.Combine(new[] { root, "src", "Production", "EnviousWispr.App" }.Concat(relativeParts).ToArray());
        return XDocument.Load(path);
    }

    private static XElement? FindNamed(XDocument doc, string name) =>
        doc.Descendants().FirstOrDefault(e => string.Equals((string?)e.Attribute(XamlNs + "Name"), name, StringComparison.Ordinal));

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
