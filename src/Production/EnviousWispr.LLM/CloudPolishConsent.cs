using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed record CloudPolishConsent(
    PolishProvider Provider,
    string ProviderName,
    string ApiHost,
    string Notice)
{
    public static CloudPolishConsent For(PolishProvider provider) =>
        For(provider, OpenAiAuthMode.ApiKey);

    public static CloudPolishConsent For(
        PolishProvider provider,
        OpenAiAuthMode openAiAuthMode)
    {
        var (name, host) = provider switch
        {
            PolishProvider.OpenAI => ("OpenAI", "api.openai.com"),
            PolishProvider.Anthropic => ("Anthropic", "api.anthropic.com"),
            PolishProvider.Gemini => ("Google Gemini", "generativelanguage.googleapis.com"),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Not a cloud provider."),
        };
        // Two whole sentences: a translation cannot be built from pieces.
        var notice = provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan
            ? Loc.Format("{0} polish sends your transcribed text directly to {0} using your ChatGPT plan. Audio never leaves this PC, and Envious Labs never receives the request.", name)
            : Loc.Format("{0} polish sends your transcribed text directly to {0} using your API key. Audio never leaves this PC, and Envious Labs never receives the request.", name);
        return new CloudPolishConsent(
            provider,
            name,
            host,
            notice);
    }

    public static CloudPolishConsent ForOllamaHosted(string? modelId = null) =>
        new(
            PolishProvider.Ollama,
            "Ollama Cloud",
            "ollama.com",
            string.IsNullOrWhiteSpace(modelId)
                ? Loc.T("Hosted Ollama polish sends your transcribed text to Ollama's servers. Audio never leaves this PC, and Envious Labs never receives the request.")
                : Loc.Format("Hosted Ollama polish ({0}) sends your transcribed text to Ollama's servers. Audio never leaves this PC, and Envious Labs never receives the request.", modelId.Trim()));
}
