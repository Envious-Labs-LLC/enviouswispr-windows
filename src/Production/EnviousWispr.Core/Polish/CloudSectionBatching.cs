using System.Collections.Frozen;

namespace EnviousWispr.Core.Polish;

/// <summary>Which cloud models may be sent several sections in one request. Ref: #836.</summary>
/// <remarks>
/// ONLY A MODEL THE macOS APP QUALIFIED (its cloud model list, allowsFileBatch). GPT-4o mini lost words and Claude
/// Haiku 4.5 changed them in grouped requests, and a model nobody has tried gets one request per section. A dated
/// name is judged by the name without its date.
/// </remarks>
public static class CloudSectionBatching
{
    private static readonly FrozenDictionary<string, FrozenSet<string>> Qualified =
        new Dictionary<string, string>
        {
            ["openai"] =
                "chatgpt-4o-latest gpt-4 gpt-4-turbo gpt-4.1 gpt-4.1-mini gpt-4.1-nano gpt-4o gpt-5 gpt-5-mini gpt-5-nano " +
                "gpt-5-pro gpt-5.1 gpt-5.2 gpt-5.2-pro gpt-5.4 gpt-5.4-mini gpt-5.4-nano gpt-5.4-pro gpt-5.5 gpt-5.5-pro " +
                "gpt-5.6-luna gpt-5.6-sol gpt-5.6-terra gpt-6-astra gpt-6-luna gpt-6-sol gpt-6.1-sol gpt-6.1-terra " +
                "gpt-6.2-sol gpt-6.2-astra gpt-6.3-astra gpt-6.3-astra-healthcare gpt-6-luna-healthcare " +
                "gpt-6.1-terra-healthcare gpt-6.2-sol-healthcare gpt-6.2-astra-healthcare gpt-6.1-sol-healthcare " +
                "gpt-6-astra-healthcare o1 o1-mini o1-preview o3 o3-mini o4-mini",
            ["gemini"] =
                "gemini-1.5-flash gemini-1.5-flash-8b gemini-1.5-pro gemini-2.0-flash gemini-2.0-flash-lite " +
                "gemini-2.5-flash gemini-2.5-flash-lite gemini-2.5-pro gemini-3-flash-preview gemini-3.1-flash-lite " +
                "gemini-3.1-flash-lite-preview gemini-3.1-pro-preview gemini-3.1-pro-preview-customtools " +
                "gemini-3.5-flash gemini-3.5-flash-lite gemini-3.6-flash gemini-3.7-flash gemini-3.8-flash " +
                "gemini-4-argon gemini-4-hydrogen gemini-4-carbon gemini-4-neon",
            ["anthropic"] =
                "claude-fable-5 claude-fable-5-1 claude-fable-5-2 claude-opus-4-1 claude-opus-4-5 claude-opus-4-6 " +
                "claude-opus-4-7 claude-opus-4-8 claude-opus-5 claude-opus-5-5 claude-sonnet-4-5 claude-sonnet-4-6 " +
                "claude-sonnet-5 claude-sonnet-5-5 claude-haiku-5-5",
        }.ToFrozenDictionary(
            provider => provider.Key,
            provider => provider.Value.Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    public static bool Allows(string providerId, string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        Qualified.TryGetValue(providerId, out var models) &&
        (models.Contains(modelId) ||
            (CloudModelDisplayNames.StripDateSnapshot(modelId) is { } undated && models.Contains(undated)));
}
