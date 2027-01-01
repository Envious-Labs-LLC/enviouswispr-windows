using System.Xml.Linq;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave14BSettingsCapsAndNamesTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] ExpectedLanguageDialogEyebrows = ["{l:T Text='RECENT'}", "{l:T Text='ALL LANGUAGES'}", "{l:T Text='NEEDS ANOTHER MODEL'}"];

    [Fact]
    public void DictionaryLanguageDialogAndSectionEyebrowsEnforceUppercaseAcrossPages()
    {
        var root = FindRepositoryRoot();
        var pagesCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Pages.cs"));
        var shellCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Shell.cs"));
        var dictionaryCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        var languageDialogCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "LanguagePickerDialog.xaml.cs"));
        var languageDialogDoc = LoadAppXaml(root, "LanguagePickerDialog.xaml");

        Assert.Contains("UppercaseEyebrowsIn(DictionaryPage);", pagesCode, StringComparison.Ordinal);
        Assert.Contains("UppercaseEyebrowsIn(SnippetsPage);", pagesCode, StringComparison.Ordinal);
        Assert.Contains("UppercaseEyebrowsIn(HistoryPage);", pagesCode, StringComparison.Ordinal);
        Assert.Contains("UppercaseEyebrowsIn(", shellCode, StringComparison.Ordinal);
        Assert.DoesNotContain("UppercaseSectionEyebrows();", pagesCode, StringComparison.Ordinal);

        var settingsSectionsDir = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "Settings");
        var settingsSectionFiles = Directory.GetFiles(settingsSectionsDir, "*.xaml", SearchOption.AllDirectories);
        Assert.NotEmpty(settingsSectionFiles);
        foreach (var sectionFile in settingsSectionFiles)
        {
            var sectionDoc = XDocument.Load(sectionFile);
            foreach (var eyebrow in sectionDoc.Descendants().Where(el =>
                el.Name.LocalName == "TextBlock"
                && ((string?)el.Attribute("Style") is "{StaticResource BrandSectionEyebrowStyle}" or "{StaticResource BrandSubsectionEyebrowStyle}")))
            {
                var text = (string?)eyebrow.Attribute("Text");
                if (text is not null && text.StartsWith("{l:T Text='", StringComparison.Ordinal))
                {
                    text = text["{l:T Text='".Length..^2];
                }

                if (!string.IsNullOrWhiteSpace(text) && !text.StartsWith('{'))
                {
                    Assert.True(
                        string.Equals(text, text.ToUpperInvariant(), StringComparison.Ordinal),
                        $"Eyebrow '{text}' in {Path.GetFileName(sectionFile)} must be authored uppercase in XAML.");
                }
            }
        }

        Assert.Contains("\"SHOWING {1} OF {0} WORD\", \"SHOWING {1} OF {0} WORDS\", rows.Length", dictionaryCode, StringComparison.Ordinal);

        var eyebrowTexts = languageDialogDoc.Descendants()
            .Where(el => el.Name.LocalName == "TextBlock"
                && (string?)el.Attribute("Style") == "{StaticResource BrandSubsectionEyebrowStyle}")
            .Select(el => (string?)el.Attribute("Text"))
            .ToArray();
        Assert.Equal(ExpectedLanguageDialogEyebrows, eyebrowTexts);
        Assert.Contains("\"MATCHING LANGUAGES\"", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("\"EUROPEAN LANGUAGES (25)\"", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("\"ALL LANGUAGES\"", languageDialogCode, StringComparison.Ordinal);
    }

    [Fact]
    public void ConciseSettingsCopyAndSearchCatalogMatchAcrossXamlAndCore()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var settingsText = AppXamlSources.ReadMainWindowAndPagesText(root);
        var dictionaryDoc = LoadAppXaml(root, "Pages", "DictionaryPageView.xaml");
        var languageDialogDoc = LoadAppXaml(root, "LanguagePickerDialog.xaml");
        var languageDialogText = string.Concat(
            languageDialogDoc.Descendants()
                .Where(el => el.Name.LocalName == "TextBlock")
                .Select(el => (string?)el.Attribute("Text") ?? string.Empty));

        Assert.Contains("{l:T Text='Choose spoken language'}", languageDialogText, StringComparison.Ordinal);

        var settingsTextValues = settingsDoc.Descendants()
            .Where(el => el.Name.LocalName == "TextBlock")
            .Select(el => (string?)el.Attribute("Text"))
            .OfType<string>()
            .ToArray();
        Assert.Contains("{l:T Text='Remove filler words'}", settingsTextValues);
        Assert.Contains("{l:T Text='Drops um, uh and hmm from your text.'}", settingsTextValues);
        Assert.Contains("{l:T Text='Spoken emoji'}", settingsTextValues);
        Assert.Contains("{l:T Text='Say \"thumbs up emoji\" to type \U0001F44D.'}", settingsTextValues);
        Assert.Contains("{l:T Text='Spoken language'}", settingsTextValues);

        Assert.DoesNotContain("Format spoken emoji", settingsText, StringComparison.Ordinal);
        Assert.DoesNotContain("Dictation language", settingsText, StringComparison.Ordinal);

        var languageButton = FindNamed(settingsDoc, "WhisperLanguageButton");
        Assert.Equal(
            "{l:T Text='Spoken language'}",
            (string?)languageButton.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name"));

        var forgetButton = FindNamed(dictionaryDoc, "ForgetLearnMemoryButton");
        Assert.Equal("{l:T Text='Reset learning memory...'}", (string?)forgetButton.Attribute("Content"));

        var fillerEntry = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "dictation.cleanup.filler");
        var emojiEntry = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "dictation.cleanup.emoji");
        var languageEntry = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == "dictation.engine.language");

        Assert.Equal("Remove filler words", fillerEntry.DisplayName);
        Assert.Equal("Spoken emoji", emojiEntry.DisplayName);
        Assert.Equal("Spoken language", languageEntry.DisplayName);

        Assert.Equal("dictation.engine.language", SettingsSearchCatalog.Search("spoken language")[0].Entry.Id);
        Assert.Equal("dictation.engine.language", SettingsSearchCatalog.Search("dictation language")[0].Entry.Id);
        Assert.Equal("dictation.cleanup.filler", SettingsSearchCatalog.Search("filler word removal")[0].Entry.Id);
        Assert.Equal("dictation.cleanup.emoji", SettingsSearchCatalog.Search("spoken emoji")[0].Entry.Id);
        Assert.Equal("dictation.cleanup.emoji", SettingsSearchCatalog.Search("emoji formatting")[0].Entry.Id);
    }

    [Fact]
    public void EgOneMiniTaglineAndMoreButtonsAreUnifiedAcrossSettingsAndOnboarding()
    {
        var root = FindRepositoryRoot();
        var miniFacts = EnginePolishPresentation.DescribeEgOneTier(EgOneModelCatalog.MiniId);
        Assert.Equal("Balanced speed and quality", miniFacts.Tagline);

        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var settingsRaw = AppXamlSources.ReadMainWindowAndPagesText(root);
        var onboardingDoc = LoadAppXaml(root, "Pages", "OnboardingPageView.xaml");
        var onboardingRaw = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "OnboardingPageView.xaml"));
        var presentationRaw = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "EnginePolishPresentation.cs"));

        Assert.DoesNotContain("Fast all-rounder", settingsRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("Fast all-rounder", onboardingRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("Fast all-rounder", presentationRaw, StringComparison.Ordinal);

        Assert.Equal(
            "{l:T Text='Balanced speed and quality'}",
            (string?)FindNamed(settingsDoc, "EgOneMiniTaglineText").Attribute("Text"));
        Assert.Equal(
            "{l:T Text='EG-1 Mini. Balanced speed and quality.'}",
            (string?)FindNamed(settingsDoc, "EgOneSizeMiniCard").Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name"));
        Assert.Equal(
            "{l:T Text='Balanced speed and quality'}",
            (string?)FindNamed(onboardingDoc, "OnboardingSeeAllMiniTaglineText").Attribute("Text"));

        foreach (var buttonName in new[]
        {
            "EgOneFullMoreButton",
            "EgOneMiniMoreButton",
            "EgOneMicroMoreButton",
            "LivePreviewWhisperMoreButton",
        })
        {
            var button = FindNamed(settingsDoc, buttonName);
            Assert.Equal("{StaticResource BrandQuietButtonStyle}", (string?)button.Attribute("Style"));
            var toolTip = (string?)button.Attributes().FirstOrDefault(a => a.Name.LocalName == "ToolTipService.ToolTip");
            Assert.Equal(
                "More actions",
                toolTip?.Replace("{l:T Text='", string.Empty, StringComparison.Ordinal).Replace("'}", string.Empty, StringComparison.Ordinal));
            var glyphIcon = button.Elements().FirstOrDefault(el => el.Name.LocalName == "FontIcon");
            Assert.NotNull(glyphIcon);
            Assert.Equal("\uE712", (string?)glyphIcon!.Attribute("Glyph"));
        }
    }

    [Fact]
    public void ChatGptWhyUseOpenAiStartsOpenAndHidesPrivacyDetailsButtonWhileOpen()
    {
        var root = FindRepositoryRoot();
        var authCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.OpenAiAuth.cs"));
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);

        Assert.Contains("private bool _chatGptPrivacyExpanded = true;", authCode, StringComparison.Ordinal);
        Assert.Contains("ChatGptPrivacyDetailsButton.Content = _chatGptPrivacyExpanded ? Loc.T(\"Hide privacy details\") : Loc.T(\"Privacy details\");", authCode, StringComparison.Ordinal);
        Assert.DoesNotContain("ChatGptPrivacyHideButton", authCode, StringComparison.Ordinal);

        var privacyPanel = FindNamed(settingsDoc, "ChatGptPrivacyPanel");
        var detailsText = FindNamed(settingsDoc, "ChatGptPrivacyDetailsText");
        var detailsButton = FindNamed(settingsDoc, "ChatGptPrivacyDetailsButton");
        var descendants = privacyPanel.Descendants().ToList();

        Assert.True(descendants.IndexOf(detailsText) < descendants.IndexOf(detailsButton), "ChatGptPrivacyDetailsButton must follow ChatGptPrivacyDetailsText.");
        Assert.Equal("Visible", (string?)detailsText.Attribute("Visibility"));
        Assert.Equal("{l:T Text='Hide privacy details'}", (string?)detailsButton.Attribute("Content"));
        Assert.Null(settingsDoc.Descendants().FirstOrDefault(el => (string?)el.Attribute(XamlNs + "Name") == "ChatGptPrivacyHideButton"));
    }

    [Fact]
    public void SummaryCardsSupportWholeCardClickHoverAndLanguageDialogScrollsToSelected()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var shellCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Shell.cs"));
        var speechCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.SpeechEngine.cs"));
        var polishCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AiPolish.cs"));
        var setupGuardsCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.SetupLeaveGuards.cs"));
        var languageDialogCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "LanguagePickerDialog.xaml.cs"));

        foreach (var cardName in new[] { "ActiveEngineSummaryCard", "ActivePolishProviderSummaryCard" })
        {
            var card = FindNamed(settingsDoc, cardName);
            Assert.Equal("{StaticResource BrandSettingsCardStyle}", (string?)card.Attribute("Style"));
            Assert.Equal($"{cardName}_Tapped", (string?)card.Attribute("Tapped"));
            Assert.Equal($"{cardName}_PointerEntered", (string?)card.Attribute("PointerEntered"));
            Assert.Equal($"{cardName}_PointerExited", (string?)card.Attribute("PointerExited"));
            Assert.Equal($"{cardName}_PointerCaptureLost", (string?)card.Attribute("PointerCaptureLost"));
        }

        var engineChooserPanel = FindNamed(settingsDoc, "EngineChooserPanel");
        var noticeBanner = FindNamed(settingsDoc, "SpeechEngineNoticeBanner");
        var optionsCard = FindNamed(settingsDoc, "SpeechEngineOptionsCard");
        Assert.Equal("Collapsed", (string?)engineChooserPanel.Attribute("Visibility"));
        Assert.False(engineChooserPanel.Descendants().Contains(noticeBanner), "SpeechEngineNoticeBanner must live outside collapsed EngineChooserPanel.");
        var engineSiblings = engineChooserPanel.Parent!.Elements().ToList();
        Assert.True(engineSiblings.IndexOf(engineChooserPanel) < engineSiblings.IndexOf(noticeBanner), "SpeechEngineNoticeBanner must follow EngineChooserPanel.");
        Assert.True(engineSiblings.IndexOf(noticeBanner) < engineSiblings.IndexOf(optionsCard), "SpeechEngineNoticeBanner must precede SpeechEngineOptionsCard.");

        Assert.Equal("Collapsed", (string?)FindNamed(settingsDoc, "PolishProviderChooserPanel").Attribute("Visibility"));
        Assert.Equal("{l:T Text='Change'}", (string?)FindNamed(settingsDoc, "ChangeEngineButton").Attribute("Content"));
        Assert.Equal("{l:T Text='Change'}", (string?)FindNamed(settingsDoc, "ChangePolishProviderButton").Attribute("Content"));
        Assert.Equal("{l:T Text='Change'}", (string?)FindNamed(settingsDoc, "ChangeLivePreviewEngineButton").Attribute("Content"));

        Assert.Contains("SetDisclosureChooserOpen", shellCode, StringComparison.Ordinal);
        Assert.Contains("ApplyDisclosureSummaryCardVisual", shellCode, StringComparison.Ordinal);
        Assert.Contains("TryOpenDisclosureSummaryCard", shellCode, StringComparison.Ordinal);
        Assert.Contains("IsTapFromNestedActionButton", shellCode, StringComparison.Ordinal);
        Assert.Contains("if (!isOpen && isPointerOver)", shellCode, StringComparison.Ordinal);

        Assert.Contains("SetEngineChooserOpen", speechCode, StringComparison.Ordinal);
        Assert.Contains("ActiveEngineSummaryCard_Tapped", speechCode, StringComparison.Ordinal);
        Assert.Contains("ChangeEngineButton_Click", speechCode, StringComparison.Ordinal);
        Assert.Contains("SetPolishProviderChooserOpen", polishCode, StringComparison.Ordinal);
        Assert.Contains("ActivePolishProviderSummaryCard_Tapped", polishCode, StringComparison.Ordinal);
        Assert.Contains("SetPolishProviderChooserOpen(true);", setupGuardsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("private static bool IsTapFromNestedActionButton", speechCode, StringComparison.Ordinal);

        Assert.Contains("_hasScrolledInitialSelection", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("DispatcherQueuePriority.Low", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("AllLanguagesListView.ScrollIntoView(selected, ScrollIntoViewAlignment.Leading);", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("AllLanguagesListView.UpdateLayout();", languageDialogCode, StringComparison.Ordinal);
        Assert.Contains("TransformToVisual(AllLanguagesListView)", languageDialogCode, StringComparison.Ordinal);

        foreach (var id in new[] { "dictation.engine", "dictation.engine.parakeet", "dictation.engine.whisper" })
        {
            var entry = Assert.Single(SettingsSearchCatalog.Entries, e => e.Id == id);
            Assert.Equal("ChangeEngineButton", entry.FallbackElementName);
        }
    }

    [Fact]
    public void EnterInTheLanguageSearchNeverClosesThePickerWithNothingChosen()
    {
        var root = FindRepositoryRoot();
        var picker = LoadAppXaml(root, "LanguagePickerDialog.xaml");

        // With a default button, Enter on an unfinished search presses it: Cancel, and the picker is gone.
        Assert.Equal("None", (string?)picker.Root!.Attribute("DefaultButton"));
    }

    [Fact]
    public void ADialogWithOnlyTextToReadCanBeScrolledFromTheKeyboard()
    {
        var root = FindRepositoryRoot();
        var code = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Controls", "BrandDialog.cs"));

        // The template leaves the scroller out of the Tab order; it joins only when nothing inside can take focus.
        Assert.Contains("var reachable = more && scroller.Content is DependencyObject content && !HasTabStop(content);", code, StringComparison.Ordinal);
        Assert.Contains("scroller.IsTabStop = reachable;", code, StringComparison.Ordinal);
    }

    private static XDocument LoadAppXaml(string root, params string[] parts)
    {
        var fullParts = new string[parts.Length + 4];
        fullParts[0] = root;
        fullParts[1] = "src";
        fullParts[2] = "Production";
        fullParts[3] = "EnviousWispr.App";
        Array.Copy(parts, 0, fullParts, 4, parts.Length);
        return XDocument.Load(Path.Combine(fullParts));
    }

    private static XElement FindNamed(XDocument document, string name)
    {
        var element = document.Descendants()
            .FirstOrDefault(node => (string?)node.Attribute(XamlNs + "Name") == name);
        Assert.True(element is not null, $"Expected element '{name}'.");
        return element!;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
