using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Which AI polish model the app shows as chosen, and what it remembers. Ref: #665.</summary>
public sealed class PolishModelChoiceTests
{
    // Names each service published on 2026-12-26, with the dated name of the recommended one where it has one.
    [Theory]
    [InlineData(PolishProvider.OpenAI, "gpt-6.3-astra gpt-6-luna gpt-4o-mini-realtime gpt-4o-mini-2024-07-18", "gpt-4o-mini-2024-07-18")]
    [InlineData(PolishProvider.Anthropic, "claude-fable-5-2 claude-opus-5-6 claude-haiku-5-5 claude-haiku-4-5-20251001", "claude-haiku-4-5-20251001")]
    [InlineData(PolishProvider.Gemini, "gemini-4-carbon gemini-3.8-flash-lite-tts gemini-3.8-flash gemini-3.6-flash", "gemini-3.8-flash")]
    [InlineData(PolishProvider.Anthropic, "claude-fable-5-2 claude-haiku-5-5 claude-haiku-4-5-latest", null)]
    public void TheAppPicksTheRecommendedModelOrNone(PolishProvider provider, string listed, string? expected)
    {
        var choices = Presenter().Choose(Listed(provider, listed.Split(' ')), string.Empty, chooseDefault: true);

        Assert.Equal(expected, choices.ModelToApply);
    }

    [Fact]
    public void AModelChosenForOneProviderSurvivesALookAtAnother()
    {
        // As saved before the per-provider fields: the choice is in ModelId alone.
        var saved = new PolishPreferences(PolishProvider.OpenAI, "gpt-6-luna");

        var looked = new PolishPreferences(PolishProvider.Gemini, ModelId: null).Remembering(saved);

        Assert.Equal("gpt-6-luna", Presenter().RememberedSelection(PolishProvider.OpenAI, looked));
        Assert.Equal(string.Empty, Presenter().RememberedSelection(PolishProvider.Gemini, looked));
    }

    [Fact]
    public void ARememberedModelTheServiceNoLongerListsIsNotBroughtBack()
    {
        var choices = Presenter().Choose(
            Listed(PolishProvider.OpenAI, "gpt-4o-mini"), "gpt-gone", chooseDefault: true, restored: true);

        Assert.Equal((string.Empty, "gpt-gone", -1), (choices.ModelToApply, choices.GoneModelId, choices.SelectedIndex));
    }

    [Fact]
    public void SetupOffersTheModelUsedBeforeThenTheRecommendedOne()
    {
        var saved = new PolishPreferences(
            PolishProvider.None, ModelId: null, AnthropicModelId: "claude-opus-5-6", OllamaModelId: "llama3",
            OpenAiModelId: "gpt-6-luna", OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan);
        string? Suggested(PolishProvider provider) => Presenter().SuggestedModel(provider, OpenAiAuthMode.ApiKey, saved);

        // The OpenAI one was chosen under the ChatGPT plan, so it is not offered for a key.
        Assert.Equal("claude-opus-5-6", Suggested(PolishProvider.Anthropic));
        Assert.Equal(CloudPolishOptions.DefaultModel(PolishProvider.Gemini), Suggested(PolishProvider.Gemini));
        Assert.Equal(CloudPolishOptions.DefaultModel(PolishProvider.OpenAI), Suggested(PolishProvider.OpenAI));
        var setup = OnboardingFlow.WithEngineChoices(
            AppSettings.Default with { Preferences = AppSettings.Default.Preferences with { Polish = saved } },
            new OnboardingChoices(PolishChoice: OnboardingPolishChoiceKind.Ollama),
            (provider, mode) => Presenter().SuggestedModel(provider, mode, saved),
            openAiKeyStored: false,
            openAiKeyEntered: false);
        Assert.Equal("llama3", setup.Preferences.Polish.ModelId);
    }

    [Theory]
    [InlineData("gpt-4o-mini", false)]
    [InlineData("eg-1", false)]
    [InlineData("gpt-oss:20b", true)]
    [InlineData("llama3", true)]
    public void AnotherProvidersNameIsNotAnOllamaModel(string model, bool expected) =>
        Assert.Equal(expected, Presenter().CanBeModelOf(PolishProvider.Ollama, model));

    private static PolishModelListing Listed(PolishProvider provider, params string[] models) =>
        new(0, provider, models, new PolishModelDiscovery(PolishModelDiscoveryStatus.Ready, models));

    private static ProviderSettingsPresenter Presenter() => new(new NoKeys(), new RealNames());

    /// <summary>The app's own recommended names and naming rule, without its network clients.</summary>
    private sealed class RealNames : IPolishModelSource
    {
        public string? RecommendedModel(PolishProvider provider) =>
            ProviderSettingsPresenter.IsCloudProvider(provider) ? CloudPolishOptions.DefaultModel(provider) : null;

        public bool ModelIdBelongsTo(string? modelId, PolishProvider provider) =>
            ProviderSettingsPresenter.IsCloudProvider(provider) && CloudPolishOptions.ModelIdLooksLikeProvider(modelId, provider);

        public Task<PolishModelDiscovery> DiscoverAsync(PolishProvider provider, string? ollamaEndpoint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class NoKeys : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => throw new NotSupportedException();

        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }
}
