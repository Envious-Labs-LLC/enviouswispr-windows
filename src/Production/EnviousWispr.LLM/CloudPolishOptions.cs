using EnviousWispr.Core.Settings;

namespace EnviousWispr.LLM;

public sealed record CloudPolishOptions(
    PolishProvider Provider,
    string ModelId,
    TimeSpan? RequestTimeout = null,
    bool FasterPolish = false,
    OpenAiAuthMode OpenAiAuthMode = OpenAiAuthMode.ApiKey,
    Func<bool>? StillChosen = null)
{
    public TimeSpan EffectiveRequestTimeout => RequestTimeout ?? TimeSpan.FromSeconds(20);

    public static string DefaultModel(PolishProvider provider) =>
        DefaultModel(provider, OpenAiAuthMode.ApiKey);

    public static string DefaultModel(PolishProvider provider, OpenAiAuthMode openAiAuthMode) => provider switch
    {
        PolishProvider.OpenAI => openAiAuthMode == OpenAiAuthMode.ChatGptPlan
            ? ChatGptPlanModels.PreferredModelId
            : "gpt-4o-mini",
        PolishProvider.Anthropic => "claude-haiku-4-5",
        PolishProvider.Gemini => "gemini-3.8-flash",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Not a cloud provider."),
    };

    internal const string FineTunePrefix = "ft:";

    public static bool ModelIdLooksLikeProvider(string? modelId, PolishProvider provider)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var id = modelId.ToLowerInvariant();
        if (provider == PolishProvider.OpenAI && id.StartsWith(FineTunePrefix, StringComparison.Ordinal))
        {
            // "ft:gpt-4o-mini:team::id" carries colons like a name from this PC does, and is still OpenAI's.
            id = id[FineTunePrefix.Length..].Split(':')[0];
        }

        return provider switch
        {
            // "gpt-oss" and any name with a tag ("gpt-oss:20b") run on this PC, not at OpenAI (#665).
            PolishProvider.OpenAI =>
                !id.Contains(':', StringComparison.Ordinal) &&
                !id.StartsWith("gpt-oss", StringComparison.Ordinal) &&
                (id.StartsWith("gpt-", StringComparison.Ordinal) ||
                 id.StartsWith("o-", StringComparison.Ordinal) ||
                 id.StartsWith("o1", StringComparison.Ordinal) ||
                 id.StartsWith("o3", StringComparison.Ordinal) ||
                 id.StartsWith("o4", StringComparison.Ordinal) ||
                 id.StartsWith("chatgpt-", StringComparison.Ordinal)),
            PolishProvider.Anthropic => id.StartsWith("claude-", StringComparison.Ordinal),
            PolishProvider.Gemini => id.StartsWith("gemini-", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Not a cloud provider."),
        };
    }
}
