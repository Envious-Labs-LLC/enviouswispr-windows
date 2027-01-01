using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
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

    /// <summary>Where a summary written with these choices would go, or null when none can be written.</summary>
    public static MeetingSummaryDestination? Destination(MeetingPreferences meetings, PolishPreferences polish)
    {
        ArgumentNullException.ThrowIfNull(meetings);
        ArgumentNullException.ThrowIfNull(polish);
        var provider = meetings.SummaryProvider;
        if (!IsSupportedSummaryProvider(provider, meetings.SummaryModelId))
        {
            return null;
        }

        if (provider != PolishProvider.Ollama)
        {
            var model = ResolveCloudModel(provider, meetings.SummaryModelId, polish.OpenAiAuthMode);
            // An API key and a ChatGPT subscription are two accounts, so a summary owed to one is not sent to the other.
            var route = provider == PolishProvider.OpenAI ? $"{provider}|{polish.OpenAiAuthMode}" : $"{provider}";
            return new MeetingSummaryDestination($"{route}|{model}", OnThisPc: false);
        }

        var chosen = meetings.SummaryModelId!.Trim();
        var address = string.IsNullOrWhiteSpace(meetings.SummaryOllamaEndpoint)
            ? polish.OllamaEndpoint
            : meetings.SummaryOllamaEndpoint;

        // Only the server itself: a name, password or query typed into the address is not kept with a meeting.
        var server = string.IsNullOrWhiteSpace(address) ? "local" : "unreadable";
        var loopback = string.IsNullOrWhiteSpace(address);
        if (Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri))
        {
            server = uri.GetLeftPart(UriPartial.Authority);
            if (uri.UserInfo.Length > 0)
            {
                server = server.Replace(uri.UserInfo + "@", string.Empty, StringComparison.Ordinal);
            }

            loopback = uri.IsLoopback;
        }

        return new MeetingSummaryDestination(
            $"{provider}|{chosen}|{server}",
            OnThisPc: loopback && !OllamaModelCatalog.LooksLikeHostedCloudModel(chosen));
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
