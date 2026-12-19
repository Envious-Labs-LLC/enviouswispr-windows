using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Polish;

/// <summary>
/// Canonical catalog facts for provider fast lanes (macOS #5393, synced to <c>cloud-models-v2.json</c>):
/// which cloud providers expose a fast polish switch and which of their models support fast mode.
/// </summary>
public static class FastPolishCatalog
{
    private static readonly string[] OpenAiFastModelIds =
    [
        "gpt-4.1",
        "gpt-4.1-mini",
        "gpt-4o",
        "gpt-4o-mini",
        "gpt-5.1",
        "gpt-5.2",
        "gpt-5.4",
        "gpt-5.4-mini",
        "gpt-5.5",
        "gpt-5.6-luna",
        "gpt-5.6-sol",
        "gpt-5.6-terra",
        "gpt-6-astra",
        "gpt-6-luna",
        "gpt-6-sol",
        "gpt-6.1-sol",
        "gpt-6.1-terra",
        "gpt-6.2-sol",
        "gpt-6.2-astra",
        "gpt-6.3-astra",
    ];

    private static readonly string[] AnthropicFastModelIds =
    [
        "claude-opus-5-5",
        "claude-fable-5-2",
    ];

    private static readonly HashSet<string> OpenAiFastModelSet = new(OpenAiFastModelIds, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AnthropicFastModelSet = new(AnthropicFastModelIds, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the provider has a Faster polish switch in settings (OpenAI and Anthropic only).</summary>
    public static bool IsProviderSupported(PolishProvider provider) =>
        provider is PolishProvider.OpenAI or PolishProvider.Anthropic;

    /// <summary>Visible cloud catalog models for the provider that support a fast lane, in catalog order.</summary>
    public static IReadOnlyList<string> KnownFastModelIds(PolishProvider provider) => provider switch
    {
        PolishProvider.OpenAI => OpenAiFastModelIds,
        PolishProvider.Anthropic => AnthropicFastModelIds,
        _ => [],
    };

    /// <summary>True when the selected model identifier (or its unsnapshotted base) has a fast lane.</summary>
    public static bool IsFastModel(PolishProvider provider, string? modelId)
    {
        if (!IsProviderSupported(provider) || string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var trimmed = modelId.Trim();
        var canonical = CloudModelDisplayNames.StripDateSnapshot(trimmed) ?? trimmed;
        return provider switch
        {
            PolishProvider.OpenAI => OpenAiFastModelSet.Contains(canonical),
            PolishProvider.Anthropic => AnthropicFastModelSet.Contains(canonical),
            _ => false,
        };
    }

    /// <summary>Human-readable names of visible fast-lane models for the provider's help text.</summary>
    public static IReadOnlyList<string> KnownFastModelDisplayNames(PolishProvider provider) =>
        KnownFastModelIds(provider)
            .Select(id => CloudModelDisplayNames.Format(id, provider))
            .ToArray();
}
