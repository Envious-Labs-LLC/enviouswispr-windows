using System.Reflection;
using System.Xml.Linq;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The Summaries tab of EnviousMeet: which engine writes summaries, its key and its model. The keys are the ones
/// AI Polish uses; the engine and the model are the meetings' own.
/// </summary>
public sealed class MeetingSummariesTabTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void NoEngineStaysNoEngineAndIsNotAmongTheChoices()
    {
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);
        Assert.Null(MeetingSummaryEngineCatalog.Find(MeetingPreferences.Default.SummaryProvider));
        Assert.Equal(
            [PolishProvider.EgM, PolishProvider.Ollama, PolishProvider.OpenAI, PolishProvider.Gemini, PolishProvider.Anthropic],
            MeetingSummaryEngineCatalog.Choices.Select(choice => choice.Provider));

        var none = Describe(new(PolishProvider.None, null, IsOllamaEndpointValid: true, HasCloudCredential: true));
        Assert.Equal("No summary engine chosen", none.EngineTitle);
        Assert.Equal(string.Empty, none.StatusBadgeText);
    }

    [Fact]
    public void ChoosingAnEngineBringsBackItsOwnModelAndLeavesDictationAlone()
    {
        var saved = UserPreferences.Default with
        {
            Polish = new PolishPreferences(PolishProvider.Anthropic, "claude-dictation"),
            Meetings = new MeetingPreferences(SummaryProvider: PolishProvider.OpenAI, SummaryModelId: "gpt-meeting"),
        };

        var ollama = saved with { Meetings = Chosen(saved, PolishProvider.Ollama) };
        Assert.Equal(PolishProvider.Ollama, ollama.EffectiveMeetings.SummaryProvider);
        Assert.Null(ollama.EffectiveMeetings.SummaryModelId);

        var back = ollama with { Meetings = Chosen(ollama, PolishProvider.OpenAI) };
        Assert.Equal("gpt-meeting", back.EffectiveMeetings.SummaryModelId);
        Assert.Equal(saved.Polish, back.Polish);

        // Choosing the engine that is already chosen changes nothing.
        Assert.Same(back.EffectiveMeetings, MeetingSummaryEngineCatalog.Choose(back.EffectiveMeetings, PolishProvider.OpenAI));
    }

    [Fact]
    public async Task AKeySavedOnEitherPageIsTheKeyOfBoth()
    {
        await using var session = Session(new Keys());

        session.SummaryProvider.SaveKey(PolishProvider.Gemini, "from-summaries");
        session.Provider.SaveKey(PolishProvider.OpenAI, "from-polish");
        Assert.Equal(ApiKeyReadStatus.Found, session.Provider.KeyStatus(PolishProvider.Gemini));
        Assert.Equal(ApiKeyReadStatus.Found, session.SummaryProvider.KeyStatus(PolishProvider.OpenAI));

        session.Provider.RemoveKey(PolishProvider.Gemini);
        session.SummaryProvider.RemoveKey(PolishProvider.OpenAI);
        Assert.Equal(ApiKeyReadStatus.Missing, session.SummaryProvider.KeyStatus(PolishProvider.Gemini));
        Assert.Equal(ApiKeyReadStatus.Missing, session.Provider.KeyStatus(PolishProvider.OpenAI));
    }

    [Theory]
    [InlineData(false, MeetingSummaryKeyHealth.NotChecked, "Key needed")]
    [InlineData(true, MeetingSummaryKeyHealth.NotChecked, "Key saved")]
    [InlineData(true, MeetingSummaryKeyHealth.Checking, "Checking")]
    [InlineData(true, MeetingSummaryKeyHealth.Accepted, "Key valid")]
    [InlineData(true, MeetingSummaryKeyHealth.Rejected, "Key rejected")]
    [InlineData(true, MeetingSummaryKeyHealth.CouldNotCheck, "Could not check")]
    public void ACloudEngineSaysWhereItsKeyStands(bool stored, MeetingSummaryKeyHealth health, string expected)
    {
        foreach (var provider in new[] { PolishProvider.OpenAI, PolishProvider.Gemini, PolishProvider.Anthropic })
        {
            var card = Describe(new(
                provider,
                null,
                IsOllamaEndpointValid: true,
                HasCloudCredential: stored,
                IsCloudKeyRejected: health == MeetingSummaryKeyHealth.Rejected,
                KeyHealth: health));
            Assert.Equal(expected, card.StatusBadgeText);
        }
    }

    [Theory]
    [InlineData(null, false, "Checking")]
    [InlineData(OllamaServerState.NotListening, false, "Not running")]
    [InlineData(OllamaServerState.NotListening, true, "Not installed")]
    [InlineData(OllamaServerState.NoModels, false, "No model")]
    [InlineData(OllamaServerState.Ready, false, "Installed")]
    public void OllamaSaysWhetherItIsThereAndRunning(OllamaServerState? server, bool missing, string expected)
    {
        var card = Describe(new(
            PolishProvider.Ollama,
            "llama3.1:8b",
            IsOllamaEndpointValid: true,
            HasCloudCredential: false,
            Ollama: new MeetingSummaryOllamaState(server, IsOllamaMissing: missing, IsModelListed: server == OllamaServerState.Ready)));

        Assert.Equal(expected, card.StatusBadgeText);
    }

    [Fact]
    public void TheModelListKeepsTheSavedModelAndOffersTheDefaultOnlyWhereThereIsOne()
    {
        var cloud = MeetingSummaryModelChoices.Build(PolishProvider.OpenAI, ["gpt-a", "gpt-b"], "gpt-gone");
        Assert.Equal(["", "gpt-a", "gpt-b", "gpt-gone"], cloud);
        Assert.Equal(3, MeetingSummaryModelChoices.IndexOf(PolishProvider.OpenAI, cloud, "gpt-gone"));
        Assert.Equal(0, MeetingSummaryModelChoices.IndexOf(PolishProvider.OpenAI, cloud, null));

        var ollama = MeetingSummaryModelChoices.Build(PolishProvider.Ollama, ["llama3.1:8b"], null);
        Assert.Equal(["llama3.1:8b"], ollama);
        Assert.Equal(-1, MeetingSummaryModelChoices.IndexOf(PolishProvider.Ollama, ollama, null));
    }

    [Fact]
    public void AnEngineChoiceIsSavedAndClosesTheList()
    {
        // A source wiring check only: the press itself is seen in the running app.
        var code = File.ReadAllText(Path.Combine(AppDirectory(), "MainWindow.MeetingSummaries.cs"));
        var body = Method(code, "Task ChooseSummaryEngineAsync(");
        var save = body.IndexOf("MeetingSummaryEngineCatalog.Choose(p, provider)", StringComparison.Ordinal);
        Assert.True(save >= 0);
        Assert.Contains("CloseMeetingSummaryChoices();", body[save..], StringComparison.Ordinal);
        Assert.Contains("_isMeetingSummaryChoicesOpen = false", body, StringComparison.Ordinal);

        // The list stands inside the card that opens it on a tap. The tap of the click that closed the list reaches the
        // card too, so a tap from anywhere in the list must not open it again.
        var view = XDocument.Load(Path.Combine(AppDirectory(), "Pages", "MeetingSummariesView.xaml"));
        var card = Named(view, "MeetingSummarySection");
        var choices = Named(view, "MeetingSummaryChoicesPanel");
        Assert.Equal("MeetingSummarySection_Tapped", (string?)card.Attribute("Tapped"));
        Assert.Contains(choices, card.Descendants());
        Assert.Contains(Named(view, "MeetingSummaryEngineCards"), choices.Descendants());
        Assert.Contains(Named(view, "MeetingSummaryKeepEngineButton"), choices.Descendants());

        var tapped = Method(code, "void MeetingSummarySection_Tapped(");
        var guard = tapped.IndexOf("&& !IsTapFromSummaryChoices(e.OriginalSource))", StringComparison.Ordinal);
        Assert.True(guard >= 0);
        Assert.DoesNotContain("OpenMeetingSummaryChoices();", tapped[..guard], StringComparison.Ordinal);
        Assert.Contains("OpenMeetingSummaryChoices();", tapped[guard..], StringComparison.Ordinal);
        var fromList = Method(code, "bool IsTapFromSummaryChoices(");
        Assert.Contains("MeetingSummaries?.MeetingSummaryChoicesPanel;", fromList, StringComparison.Ordinal);
        Assert.Contains("VisualTreeHelper.GetParent(current)", fromList, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTabShowsSetupAndAboutYouWithoutOpeningTheEngineList()
    {
        var view = XDocument.Load(Path.Combine(AppDirectory(), "Pages", "MeetingSummariesView.xaml"));
        var choices = Named(view, "MeetingSummaryChoicesPanel");
        Assert.Equal("Collapsed", (string?)choices.Attribute("Visibility"));
        foreach (var name in new[] { "MeetingSummarySetupPanel", "MeetingSummaryKeyView", "MeetingSummaryModelView", "MeetingSummaryOllamaPanel", "MeetingSummaryEgMCard", "MeetingSummaryAboutYouFieldsPanel" })
        {
            Assert.DoesNotContain(Named(view, name), choices.Descendants());
        }

        // What a cloud service receives is said once, on the switch.
        var text = view.ToString();
        Assert.Equal(1, text.Split("names of the people").Length - 1);

        // Both pages are built from the same key, model and Ollama controls.
        var polish = File.ReadAllText(Path.Combine(AppDirectory(), "Pages", "Settings", "AiPolishSectionView.xaml"));
        foreach (var control in new[] { "controls:ProviderKeyView", "controls:ProviderModelView", "controls:OllamaModelsPanel", "controls:ProviderLogoTile" })
        {
            Assert.Contains(control, polish, StringComparison.Ordinal);
            Assert.Contains(control, text, StringComparison.Ordinal);
        }
    }

    // What the app's own save does: the change, then the model noted for the service before it.
    private static MeetingPreferences Chosen(UserPreferences settings, PolishProvider provider) =>
        MeetingSummaryEngineCatalog.Choose(settings.EffectiveMeetings, provider).Remembering(settings.EffectiveMeetings);

    private static MeetingSummarySettingsCardModel Describe(MeetingSummaryReadinessContext context) =>
        MeetingSummaryCardPresentation.DescribeSettings(context);

    private static string Method(string code, string signature)
    {
        var start = code.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        return code[start..code.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
    }

    private static XElement Named(XDocument view, string name) =>
        Assert.Single(view.Descendants(), element => (string?)element.Attribute(X + "Name") == name);

    private static string AppDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App");
    }

    private static WindowPresentationSession Session(IApiKeyStore keys) => new(
        new WindowPresentationParts(
            Unused<ISettingsStore>(),
            AppSettings.Default,
            Unused<IHistoryStore>(),
            Unused<IRecoveryTextStore>(),
            keys,
            Unused<IPolishModelSource>(),
            Unused<IPortableProfileService>(),
            Unused<IDiagnosticExportService>(),
            () => throw new NotSupportedException(),
            () => throw new NotSupportedException()));

    // The stores this test never reaches: any call fails it.
    private static T Unused<T>() where T : class => DispatchProxy.Create<T, Refuses>();

    public class Refuses : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class Keys : IApiKeyStore
    {
        private readonly Dictionary<PolishProvider, string> _stored = [];

        public ApiKeyReadResult Read(PolishProvider provider) =>
            _stored.TryGetValue(provider, out var value) ? ApiKeyReadResult.Found(value) : ApiKeyReadResult.Missing;

        public void Store(PolishProvider provider, string value) => _stored[provider] = value;

        public void Delete(PolishProvider provider) => _stored.Remove(provider);
    }
}
