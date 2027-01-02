using System.Xml.Linq;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave13CEnviousMeetCraftTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly PolishProvider[] CloudProviders =
    [
        PolishProvider.OpenAI,
        PolishProvider.Anthropic,
        PolishProvider.Gemini,
    ];

    private static readonly MeetingLifecycleState[] ActiveOrPendingStates =
    [
        MeetingLifecycleState.Recording,
        MeetingLifecycleState.Stopping,
        MeetingLifecycleState.Interrupted,
        MeetingLifecycleState.Queued,
        MeetingLifecycleState.Processing,
    ];

    [Fact]
    public void SettingsSummaryCardPresentationCoversNoneNeedsSetupAndReady()
    {
        var noneClosed = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.None,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false));

        Assert.Equal(MeetingSummaryCardState.None, noneClosed.State);
        Assert.Equal("No summary engine chosen", noneClosed.EngineTitle);
        Assert.Equal(string.Empty, noneClosed.StatusBadgeText);
        Assert.Equal("BrandNeutralChipStyle", noneClosed.ChipStyleKey);
        Assert.Equal("BrandNeutralChipTextStyle", noneClosed.ChipTextStyleKey);
        Assert.False(noneClosed.ShowCredentialLink);

        var egOne = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.EgOne,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, egOne.State);
        Assert.Equal("Needs setup", egOne.StatusBadgeText);
        Assert.Equal("BrandWarningChipStyle", egOne.ChipStyleKey);
        Assert.False(egOne.ShowCredentialLink);

        foreach (var provider in CloudProviders)
        {
            var missingKey = MeetingSummaryCardPresentation.DescribeSettings(
                new MeetingSummaryReadinessContext(
                    SummaryProvider: provider,
                    SummaryModelId: null,
                    IsOllamaEndpointValid: false,
                    HasCloudCredential: false));
            Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, missingKey.State);
            Assert.Equal("Key needed", missingKey.StatusBadgeText);
            Assert.Equal("BrandWarningChipStyle", missingKey.ChipStyleKey);
            Assert.False(missingKey.ShowCredentialLink);
            Assert.Contains(PolishProviderCopy.DisplayName(provider), missingKey.DetailText, StringComparison.Ordinal);

            var rejectedKey = MeetingSummaryCardPresentation.DescribeSettings(
                new MeetingSummaryReadinessContext(
                    SummaryProvider: provider,
                    SummaryModelId: null,
                    IsOllamaEndpointValid: false,
                    HasCloudCredential: true,
                    IsCloudKeyRejected: true));
            Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, rejectedKey.State);
            Assert.Equal("Key rejected", rejectedKey.StatusBadgeText);
            Assert.Equal("BrandErrorChipStyle", rejectedKey.ChipStyleKey);
            Assert.False(rejectedKey.ShowCredentialLink);

            var ready = MeetingSummaryCardPresentation.DescribeSettings(
                new MeetingSummaryReadinessContext(
                    SummaryProvider: provider,
                    SummaryModelId: null,
                    IsOllamaEndpointValid: false,
                    HasCloudCredential: true));
            Assert.Equal(MeetingSummaryCardState.Ready, ready.State);
            Assert.Equal("Key saved", ready.StatusBadgeText);
            Assert.Equal("BrandNeutralChipStyle", ready.ChipStyleKey);
            Assert.False(ready.ShowCredentialLink);
        }

        var chatGptNotSignedIn = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.OpenAI,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false,
                OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan,
                ChatGptSession: ChatGptSessionSnapshot.Empty));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, chatGptNotSignedIn.State);
        Assert.Equal("Sign in", chatGptNotSignedIn.StatusBadgeText);
        Assert.True(chatGptNotSignedIn.ShowCredentialLink);

        var chatGptLimitReached = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.OpenAI,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false,
                OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan,
                ChatGptSession: new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    Block: ChatGptPlanBlock.LimitReached)));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, chatGptLimitReached.State);
        Assert.Equal("Limit reached", chatGptLimitReached.StatusBadgeText);
        Assert.True(chatGptLimitReached.ShowCredentialLink);

        var chatGptReady = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.OpenAI,
                SummaryModelId: "gpt-5.4-mini",
                IsOllamaEndpointValid: false,
                HasCloudCredential: false,
                OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan,
                ChatGptSession: new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    Email: "user@example.com",
                    PlanType: "Plus",
                    Block: null)));
        Assert.Equal(MeetingSummaryCardState.Ready, chatGptReady.State);
        Assert.Equal("Ready", chatGptReady.StatusBadgeText);
        Assert.False(chatGptReady.ShowCredentialLink);
        Assert.Contains("ChatGPT plan", chatGptReady.DetailText, StringComparison.Ordinal);

        var ollamaInvalidEndpoint = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Ollama,
                SummaryModelId: "llama3.2",
                IsOllamaEndpointValid: false,
                HasCloudCredential: false));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, ollamaInvalidEndpoint.State);
        Assert.Equal("Error", ollamaInvalidEndpoint.StatusBadgeText);

        var ollamaMissingModel = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Ollama,
                SummaryModelId: null,
                IsOllamaEndpointValid: true,
                HasCloudCredential: false,
                Ollama: new MeetingSummaryOllamaState(OllamaServerState.Ready)));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, ollamaMissingModel.State);
        Assert.Equal("No model", ollamaMissingModel.StatusBadgeText);

        var ollamaUnsupported = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Ollama,
                SummaryModelId: "s1-mini",
                IsOllamaEndpointValid: true,
                HasCloudCredential: false,
                Ollama: new MeetingSummaryOllamaState(OllamaServerState.Ready)));
        Assert.Equal(MeetingSummaryCardState.SelectedNeedsSetup, ollamaUnsupported.State);
        Assert.Equal("No model", ollamaUnsupported.StatusBadgeText);

        var ollamaConfigured = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Ollama,
                SummaryModelId: "llama3.2",
                IsOllamaEndpointValid: true,
                HasCloudCredential: false,
                Ollama: new MeetingSummaryOllamaState(OllamaServerState.Ready, IsModelListed: true)));
        Assert.Equal(MeetingSummaryCardState.Ready, ollamaConfigured.State);
        Assert.Equal("Installed", ollamaConfigured.StatusBadgeText);
        Assert.Equal("BrandSuccessChipStyle", ollamaConfigured.ChipStyleKey);
        Assert.Equal("BrandSuccessChipTextStyle", ollamaConfigured.ChipTextStyleKey);
        Assert.StartsWith("Model: llama3.2. Local models stay on this PC", ollamaConfigured.DetailText, StringComparison.Ordinal);
    }

    [Fact]
    public void DetailSummaryCardPresentationProducesSingleCrispReadinessAndActionPerState()
    {
        var readyOpenAi = new MeetingSummaryReadinessContext(
            SummaryProvider: PolishProvider.OpenAI,
            SummaryModelId: null,
            IsOllamaEndpointValid: false,
            HasCloudCredential: true);

        foreach (var activeState in ActiveOrPendingStates)
        {
            var pending = MeetingSummaryCardPresentation.DescribeDetail(
                activeState,
                transcriptText: null,
                notesText: null,
                hasExistingSummary: false,
                readyOpenAi);
            Assert.False(pending.IsReady);
            Assert.False(pending.CanWriteSummary);
            Assert.Equal("Write summary", pending.ButtonText);
            Assert.True(pending.ShowReadinessExplanation);
            Assert.Equal("Finish transcribing the meeting first.", pending.ExplanationText);
            Assert.False(pending.ShowSettingsAction);
        }

        var emptyReady = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "   ",
            notesText: null,
            hasExistingSummary: false,
            readyOpenAi);
        Assert.False(emptyReady.IsReady);
        Assert.False(emptyReady.CanWriteSummary);
        Assert.True(emptyReady.ShowReadinessExplanation);
        Assert.Contains("Nothing to summarize", emptyReady.ExplanationText, StringComparison.Ordinal);
        Assert.False(emptyReady.ShowSettingsAction);

        // Deterministic UAT detail fixture: default MeetingPreferences has SummaryProvider == None.
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);
        var uatOffDetail = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "[00:00] You: Let's finalize the Windows release notes today.",
            notesText: "- Verify Windows installer",
            hasExistingSummary: true,
            new MeetingSummaryReadinessContext(
                SummaryProvider: MeetingPreferences.Default.SummaryProvider,
                SummaryModelId: MeetingPreferences.Default.SummaryModelId,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false));
        Assert.False(uatOffDetail.IsReady);
        Assert.False(uatOffDetail.CanWriteSummary);
        Assert.Equal("Write again", uatOffDetail.ButtonText);
        Assert.True(uatOffDetail.ShowReadinessExplanation);
        Assert.Equal("Choose an AI Summary provider in EnviousMeet settings.", uatOffDetail.ExplanationText);
        Assert.True(uatOffDetail.ShowSettingsAction);
        Assert.Equal("EnviousMeet settings", uatOffDetail.SettingsActionText);
        Assert.Equal(MeetingSummarySettingsTarget.MeetingsSummarySettings, uatOffDetail.SettingsTarget);

        var missingAnthropicKey = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "Discussed Q1 deliverables.",
            notesText: null,
            hasExistingSummary: false,
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Anthropic,
                SummaryModelId: null,
                IsOllamaEndpointValid: false,
                HasCloudCredential: false));
        Assert.False(missingAnthropicKey.IsReady);
        Assert.False(missingAnthropicKey.CanWriteSummary);
        Assert.Equal("Write summary", missingAnthropicKey.ButtonText);
        Assert.Equal("Add an API key for Anthropic to write summaries.", missingAnthropicKey.ExplanationText);
        Assert.True(missingAnthropicKey.ShowSettingsAction);
        Assert.Equal("EnviousMeet settings", missingAnthropicKey.SettingsActionText);
        Assert.Equal(MeetingSummarySettingsTarget.MeetingsSummarySettings, missingAnthropicKey.SettingsTarget);

        var ollamaNeedsModel = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "Discussed Q1 deliverables.",
            notesText: null,
            hasExistingSummary: false,
            new MeetingSummaryReadinessContext(
                SummaryProvider: PolishProvider.Ollama,
                SummaryModelId: null,
                IsOllamaEndpointValid: true,
                HasCloudCredential: false));
        Assert.False(ollamaNeedsModel.IsReady);
        Assert.False(ollamaNeedsModel.CanWriteSummary);
        Assert.Equal(MeetingSummarySettingsTarget.MeetingsSummarySettings, ollamaNeedsModel.SettingsTarget);

        var readyDetail = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: "Discussed Q1 deliverables.",
            notesText: null,
            hasExistingSummary: false,
            readyOpenAi);
        Assert.True(readyDetail.IsReady);
        Assert.True(readyDetail.CanWriteSummary);
        Assert.Equal("Write summary", readyDetail.ButtonText);
        Assert.False(readyDetail.ShowReadinessExplanation);
        Assert.False(readyDetail.ShowSettingsAction);

        var readyNotesOnly = MeetingSummaryCardPresentation.DescribeDetail(
            MeetingLifecycleState.Ready,
            transcriptText: null,
            notesText: "Action item: ship parity build",
            hasExistingSummary: true,
            readyOpenAi);
        Assert.True(readyNotesOnly.IsReady);
        Assert.True(readyNotesOnly.CanWriteSummary);
        Assert.Equal("Write again", readyNotesOnly.ButtonText);
    }

    [Fact]
    public void MeetingsPageAndDetailViewWireClosedSummaryDisclosureReadinessCardAndPreserveSearchNames()
    {
        var root = FindRepositoryRoot();
        var presentationPath = Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "MeetingPresentation.cs");
        var meetingsXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingsPageView.xaml");
        var meetingsCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingsPageView.xaml.cs");
        var detailXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingDetailView.xaml");
        var detailCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingDetailView.xaml.cs");
        var mainMeetingsCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Meetings.cs");
        var summariesXamlPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingSummariesView.xaml");
        var summariesCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "MeetingSummariesView.xaml.cs");
        var mainSummariesCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.MeetingSummaries.cs");
        var mainEngineCsPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.MeetingEngine.cs");

        foreach (var path in new[]
                 {
                     presentationPath,
                     meetingsXamlPath,
                     meetingsCsPath,
                     summariesXamlPath,
                     summariesCsPath,
                     mainSummariesCsPath,
                     detailXamlPath,
                     detailCsPath,
                     mainEngineCsPath,
                 })
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain('\u2014', text);
            Assert.DoesNotContain('\u2013', text);
        }

        var meetingsDoc = AppXamlSources.LoadMeetingsPageDocument(root);
        var meetingsNamed = meetingsDoc.Descendants()
            .Where(e => e.Attribute(XamlNamespace + "Name") is not null)
            .ToDictionary(e => (string)e.Attribute(XamlNamespace + "Name")!, e => e, StringComparer.Ordinal);

        Assert.True(meetingsNamed.TryGetValue("MeetingSummarySection", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryCurrentRow", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryCurrentEngineText", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryCurrentDetailText", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryCredentialLinkButton", out var credLink));
        Assert.Equal("Collapsed", (string?)meetingsNamed["MeetingSummaryPlanRow"].Attribute("Visibility"));
        Assert.Contains(credLink, meetingsNamed["MeetingSummaryPlanRow"].Descendants());
        Assert.Equal("{StaticResource BrandHyperlinkButtonStyle}", (string?)credLink.Attribute("Style"));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryStatusChip", out var statusChip));
        Assert.Equal("{StaticResource BrandNeutralChipStyle}", (string?)statusChip.Attribute("Style"));
        Assert.Null(statusChip.Attribute("CornerRadius"));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryChangeButton", out var changeBtn));
        Assert.Equal("{l:T Text='Change'}", (string?)changeBtn.Attribute("Content"));
        Assert.Equal("MeetingSummaryChangeButton_Click", (string?)changeBtn.Attribute("Click"));

        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryChoicesPanel", out var choicesPanel));
        Assert.Equal("Collapsed", (string?)choicesPanel.Attribute("Visibility"));
        var choicesDescendants = choicesPanel.Descendants()
            .Select(e => (string?)e.Attribute(XamlNamespace + "Name"))
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("MeetingSummaryEngineCards", choicesDescendants);
        Assert.Contains("MeetingSummaryKeepEngineButton", choicesDescendants);

        // What the chosen engine needs, and About you, stay on the page while the engine list is closed.
        Assert.DoesNotContain("MeetingSummaryKeyView", choicesDescendants);
        Assert.DoesNotContain("MeetingSummaryModelRow", choicesDescendants);
        Assert.DoesNotContain("MeetingSummaryOllamaEndpointRow", choicesDescendants);
        Assert.DoesNotContain("MeetingSummaryOllamaPanel", choicesDescendants);
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryAboutYouFieldsPanel", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryUserNameBox", out _));
        Assert.True(meetingsNamed.TryGetValue("MeetingSummaryUserContextBox", out _));
        Assert.DoesNotContain("MeetingSummaryUserNameBox", choicesDescendants);
        Assert.DoesNotContain("MeetingSummaryUserContextBox", choicesDescendants);

        // Page title uses BrandPageTitleStyle + BrandBodyStyle without duplicate brand logo rows.
        var pageTitles = meetingsDoc.Descendants()
            .Where(e => e.Name.LocalName == "TextBlock" &&
                        (string?)e.Attribute("Style") == "{StaticResource BrandPageTitleStyle}")
            .ToArray();
        var titleElement = Assert.Single(pageTitles);
        Assert.Equal("EnviousMeet", (string?)titleElement.Attribute("Text"));

        var detailDoc = XDocument.Load(detailXamlPath);
        var detailNamed = detailDoc.Descendants()
            .Where(e => e.Attribute(XamlNamespace + "Name") is not null)
            .ToDictionary(e => (string)e.Attribute(XamlNamespace + "Name")!, e => e, StringComparer.Ordinal);

        Assert.True(detailNamed.TryGetValue("MeetingGenerateSummaryButton", out var genBtn));
        Assert.Equal("False", (string?)genBtn.Attribute("IsEnabled"));
        Assert.True(detailNamed.TryGetValue("MeetingSummaryReadinessPanel", out var readinessPanel));
        Assert.Equal("Collapsed", (string?)readinessPanel.Attribute("Visibility"));
        Assert.Equal("{StaticResource BrandButtonRadius}", (string?)readinessPanel.Attribute("CornerRadius"));
        Assert.True(detailNamed.TryGetValue("MeetingSummaryReadinessText", out _));
        Assert.True(detailNamed.TryGetValue("MeetingSummarySettingsLinkButton", out var linkBtn));
        Assert.Equal("{StaticResource BrandHyperlinkButtonStyle}", (string?)linkBtn.Attribute("Style"));
        Assert.Equal("MeetingSummarySettingsLinkButton_Click", (string?)linkBtn.Attribute("Click"));

        var meetingsCs = File.ReadAllText(meetingsCsPath);
        Assert.Contains("MeetingSummaryChangeButton_Click", File.ReadAllText(summariesCsPath), StringComparison.Ordinal);
        Assert.Contains("ResetMeetingSummaryChoicesDisclosure", meetingsCs, StringComparison.Ordinal);

        var detailCs = File.ReadAllText(detailCsPath);
        Assert.Contains("MeetingSummarySettingsLinkButton_Click", detailCs, StringComparison.Ordinal);
        Assert.Contains("RefreshActiveMeetingDetailSummaryCard", detailCs, StringComparison.Ordinal);

        var mainMeetingsCs = File.ReadAllText(mainMeetingsCsPath);
        Assert.Contains("RefreshActiveMeetingDetailSummaryCard()", mainMeetingsCs, StringComparison.Ordinal);
        Assert.DoesNotContain("MeetingGenerateSummaryButton.IsEnabled = true", mainMeetingsCs, StringComparison.Ordinal);

        var engineCs = File.ReadAllText(mainEngineCsPath);
        var summariesCs = File.ReadAllText(mainSummariesCsPath);
        Assert.Contains("MeetingSummaryCardPresentation.DescribeSettings", summariesCs, StringComparison.Ordinal);
        Assert.Contains("MeetingSummaryCardPresentation.DescribeDetail", engineCs, StringComparison.Ordinal);
        Assert.Contains("OpenPage(\"meetings\")", engineCs, StringComparison.Ordinal);
        Assert.Contains("OpenPage(\"settings-ai-polish\")", engineCs, StringComparison.Ordinal);
        Assert.Contains("detail.Record.Id != _activeDetailMeetingId", engineCs, StringComparison.Ordinal);
        var mutatorStart = summariesCs.IndexOf("return preferences => preferences with", StringComparison.Ordinal);
        Assert.True(mutatorStart >= 0);
        var mutatorEnd = summariesCs.IndexOf("};", mutatorStart, StringComparison.Ordinal);
        Assert.True(mutatorEnd > mutatorStart);
        var mutatorBody = summariesCs[mutatorStart..mutatorEnd];
        // A name or an address leaves the engine and its model alone.
        Assert.DoesNotContain("SummaryProvider", mutatorBody, StringComparison.Ordinal);
        Assert.DoesNotContain("SummaryModelId", mutatorBody, StringComparison.Ordinal);
        Assert.Contains("SummaryUserContext = userContext", mutatorBody, StringComparison.Ordinal);
        Assert.DoesNotContain("view.", mutatorBody, StringComparison.Ordinal);
        Assert.DoesNotContain("_pendingMeetingSummaryScroll", engineCs, StringComparison.Ordinal);
        Assert.DoesNotContain("COMException", engineCs, StringComparison.Ordinal);

        Assert.True(File.ReadAllLines(mainMeetingsCsPath).Length <= 910);
        Assert.True(File.ReadAllLines(mainEngineCsPath).Length < 950);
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
