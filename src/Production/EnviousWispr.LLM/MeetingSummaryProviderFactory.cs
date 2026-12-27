using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

/// <summary>
/// Builds a dedicated <see cref="IPromptCompletionProvider"/> for EnviousMeet AI summaries
/// from <see cref="MeetingPreferences"/>, independent of dictation's active AI Polish provider.
/// </summary>
public static class MeetingSummaryProviderFactory
{
    private static readonly TimeSpan SummaryRequestTimeout = TimeSpan.FromSeconds(120);

    // A model on this PC writes far more slowly than a cloud service; the Mac allows the same (#700).
    private static readonly TimeSpan OllamaSummaryRequestTimeout = TimeSpan.FromSeconds(300);

    public static bool IsSupportedSummaryProvider(PolishProvider provider, string? modelId)
    {
        return provider switch
        {
            PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini => true,
            PolishProvider.Ollama => !string.IsNullOrWhiteSpace(modelId) &&
                                     !IsSmallDictationOnlyModel(modelId),
            _ => false,
        };
    }

    public static IPromptCompletionProvider? Create(
        MeetingPreferences meetingPreferences,
        OpenAiAuthMode openAiAuthMode,
        IApiKeyStore apiKeyStore,
        IChatGptSessionTokenSource? chatGptSessionSource = null,
        string? defaultOllamaEndpoint = null,
        Func<bool>? stillChosen = null)
    {
        ArgumentNullException.ThrowIfNull(meetingPreferences);
        ArgumentNullException.ThrowIfNull(apiKeyStore);

        if (!IsSupportedSummaryProvider(meetingPreferences.SummaryProvider, meetingPreferences.SummaryModelId))
        {
            return null;
        }

        return meetingPreferences.SummaryProvider switch
        {
            PolishProvider.OpenAI => new OpenAiPolishProvider(
                apiKeyStore,
                new CloudPolishOptions(
                    PolishProvider.OpenAI,
                    ResolveCloudModel(PolishProvider.OpenAI, meetingPreferences.SummaryModelId, openAiAuthMode),
                    SummaryRequestTimeout,
                    FasterPolish: false,
                    openAiAuthMode,
                    stillChosen),
                chatGptSessionSource),
            PolishProvider.Anthropic => new AnthropicPolishProvider(
                apiKeyStore,
                new CloudPolishOptions(
                    PolishProvider.Anthropic,
                    ResolveCloudModel(PolishProvider.Anthropic, meetingPreferences.SummaryModelId, OpenAiAuthMode.ApiKey),
                    SummaryRequestTimeout,
                    StillChosen: stillChosen)),
            PolishProvider.Gemini => new GeminiPolishProvider(
                apiKeyStore,
                new CloudPolishOptions(
                    PolishProvider.Gemini,
                    ResolveCloudModel(PolishProvider.Gemini, meetingPreferences.SummaryModelId, OpenAiAuthMode.ApiKey),
                    SummaryRequestTimeout,
                    StillChosen: stillChosen)),
            PolishProvider.Ollama => new OllamaPolishProvider(
                new OllamaPolishOptions(
                    string.IsNullOrWhiteSpace(meetingPreferences.SummaryOllamaEndpoint)
                        ? defaultOllamaEndpoint
                        : meetingPreferences.SummaryOllamaEndpoint,
                    meetingPreferences.SummaryModelId!.Trim(),
                    OllamaSummaryRequestTimeout,
                    stillChosen)),
            _ => null,
        };
    }

    /// <summary>The cloud model a summary choice means: the one named, or the provider's default.</summary>
    public static string ResolveCloudModel(
        PolishProvider provider,
        string? configuredModel,
        OpenAiAuthMode openAiAuthMode) =>
        string.IsNullOrWhiteSpace(configuredModel)
            ? CloudPolishOptions.DefaultModel(provider, openAiAuthMode)
            : configuredModel.Trim();

    private static bool IsSmallDictationOnlyModel(string modelId)
    {
        var lower = modelId.Trim().ToLowerInvariant();
        return lower.StartsWith("eg-1", StringComparison.Ordinal) ||
               lower.StartsWith("eg1", StringComparison.Ordinal) ||
               lower.Contains("s1-mini", StringComparison.Ordinal);
    }
}
