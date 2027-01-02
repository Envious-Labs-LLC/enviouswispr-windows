using System.Text.RegularExpressions;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What the app says about data is what it does. Ref: #659.</summary>
public sealed class DataClaimTests
{
    [Fact]
    public void AUsageEventAsksThatNoPlaceIsLookedUp()
    {
        var identity = new WindowsObservabilityIdentity("1.0.0", "10.0.26100.0", "26100", "win-x64-stable", "msix", "production", Guid.NewGuid());

        var sent = PostHogTelemetryClient.ProcessBeforeSend("app.launched", null, Guid.NewGuid(), identity);

        Assert.Equal(true, sent!.GetValueOrDefault("$geoip_disable"));
    }

    [Fact]
    public void DeletingAllDataTurnsOffTheStartAtSignInAndSaysSo()
    {
        var method = Source("App.UserData.cs").Split("private async Task DeleteAllDataAndLeaveAsync()")[1].Split("private bool DeleteStoredCredentials()")[0];

        Assert.Matches(@"(?s)startAtSignInOff = _startupRegistration\.SetEnabledAsync\(enabled: false\).*_exitRequested = true.*Task\.Run\(EraseDataDirectory\).*await startAtSignInOff", method);
        Assert.Contains("when you sign in", MainWindow.Split("DeleteAllDataConfirmation =>")[1].Split(';')[0]);
    }

    [Fact]
    public void TheChatGptPlanPageNamesWhatARequestCarries()
    {
        var request = CloudPolishPrompt.BuildSystemPrompt("de", 20, "Slack");
        Assert.Contains("dictating in Slack", request);
        Assert.Contains("LANGUAGE: This transcript is in de", request);

        Assert.Contains("name of the app you dictate into", ChatGptSignInPresentation.PrivacyDetailsText);
        Assert.Contains("language", ChatGptSignInPresentation.PrivacyDetailsText);
        Assert.DoesNotContain("only your dictated text", ChatGptSignInPresentation.PrivacyDetailsText);
    }

    [Theory]
    [InlineData("Pages/MeetingsPageView.xaml", "names of the people", 1)]
    [InlineData("Pages/MeetingSummariesView.xaml", "names of the people", 1)]
    [InlineData("../EnviousWispr.Presentation/WhatsNewPresentation.cs", "names of the people", 1)]
    [InlineData("MainWindow.AiPolish.cs", "hosted ones send text to Ollama's servers", 1)]
    [InlineData("Pages/MeetingsPageView.xaml", "If it cannot tell that you are muted, your voice is recorded.", 1)]
    [InlineData("Pages/MeetingsPageView.xaml", "also when Call detection is off", 1)]
    public void APageSaysWhatHappens(string file, string sentence, int places) =>
        Assert.Equal(places, Regex.Count(Source(file), Regex.Escape(sentence)));

    [Fact]
    public void AHostedOllamaModelSaysTheMeetingLeavesThisPc()
    {
        var card = MeetingSummaryCardPresentation.DescribeSettings(
            new MeetingSummaryReadinessContext(PolishProvider.Ollama, "gpt-oss:120b-cloud", true, false, false, OpenAiAuthMode.ApiKey, null, false));

        Assert.Contains("Ollama's servers", card.DetailText);
    }

    [Fact]
    public void ReopeningSendFeedbackKeepsTheDiagnosticsSwitch() =>
        Assert.Matches(@"IncludeDiagnosticsToggle\.IsOn = [^;]*draft\.IncludeDiagnostics", Source("Controls/FeedbackPopoverView.xaml.cs"));

    [Fact]
    public void TheDiagnosticsPageNamesEveryKindOfThingALineHolds()
    {
        // A new field on a log line fails here until the page has words for it.
        var words = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Timestamp"] = "the time", ["Event"] = "event", ["Failure"] = "failure codes", ["ElapsedMilliseconds"] = "how long",
            ["Provider"] = "provider", ["ErrorCode"] = "failure codes", ["Engine"] = "engine", ["HardwareClass"] = "hardware class",
            ["Stage"] = "cleanup step", ["StageStatus"] = "cleanup step", ["Changed"] = "changed anything",
            ["RuntimeSelection"] = "why the processor or graphics card was chosen", ["DeliveryStage"] = "where a paste failed",
            ["Fault"] = "where a paste failed", ["DictationId"] = "a random number for each dictation",
            ["RecognitionLanguage"] = "language", ["SnippetImport"] = "counts from imports", ["WordImport"] = "counts from imports",
            ["CaseRepairDecision"] = "capital letter", ["TakeOutcome"] = "how a dictation ended",
            ["PasteKeys"] = "Windows error number", ["SpeechCheck"] = "speech check", ["SystemError"] = "Windows error number",
        };
        var page = Source("Pages/Settings/DiagnosticsSectionView.xaml");

        var fields = typeof(LocalDiagnosticLine).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal);
        Assert.Equal(words.Keys.Order(StringComparer.Ordinal), fields);
        Assert.All(words.Values, phrase => Assert.Contains(phrase, page));
    }

    private static string MainWindow => Source("MainWindow.YourData.cs");

    private static string Source(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(AppXamlSources.AppDirectory(directory.FullName), relative));
    }
}
