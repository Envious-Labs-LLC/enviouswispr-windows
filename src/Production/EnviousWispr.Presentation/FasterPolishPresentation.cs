using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Display state for the Faster polish switch in AI Polish cloud settings (#5393).</summary>
public sealed record FasterPolishRowPresentation(
    bool RowVisible,
    bool ToggleEnabled,
    bool ToggleOn,
    string SubtitleText,
    string HelpText);

/// <summary>
/// Canonical copy and visibility policy for Faster polish (#5393, macOS <c>FasterPolishCopy</c>).
/// Shown for OpenAI and Anthropic only; Gemini, Ollama, EG-1, and None hide the row.
/// </summary>
public static class FasterPolishPresentation
{
    public const string TitleText = "Faster polish";
    public const string FastLaneSubtitle = "Faster replies, at twice the price.";
    public const string NoFastModeSubtitle = "This model has no fast mode.";
    public const string FastModeMenuNote = "Fast mode";

    public static FasterPolishRowPresentation Describe(
        PolishProvider provider,
        string? selectedModelId,
        bool openAiFasterPolish,
        bool anthropicFasterPolish,
        IReadOnlyList<string>? listedModelIds = null) =>
        Describe(
            provider,
            selectedModelId,
            openAiFasterPolish,
            anthropicFasterPolish,
            OpenAiAuthMode.ApiKey,
            listedModelIds);

    public static FasterPolishRowPresentation Describe(
        PolishProvider provider,
        string? selectedModelId,
        bool openAiFasterPolish,
        bool anthropicFasterPolish,
        OpenAiAuthMode openAiAuthMode,
        IReadOnlyList<string>? listedModelIds = null)
    {
        if (!FastPolishCatalog.IsProviderSupported(provider) ||
            (provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan))
        {
            return new FasterPolishRowPresentation(
                RowVisible: false,
                ToggleEnabled: false,
                ToggleOn: false,
                SubtitleText: NoFastModeSubtitle,
                HelpText: string.Empty);
        }

        var hasFastMode = FastPolishCatalog.IsFastModel(provider, selectedModelId);
        var isOn = provider == PolishProvider.Anthropic ? anthropicFasterPolish : openAiFasterPolish;
        var company = CompanyName(provider);
        return new FasterPolishRowPresentation(
            RowVisible: true,
            ToggleEnabled: hasFastMode,
            ToggleOn: isOn,
            SubtitleText: hasFastMode ? FastLaneSubtitle : NoFastModeSubtitle,
            HelpText: BuildHelpText(provider, company, hasFastMode, listedModelIds));
    }

    public static string CompanyName(PolishProvider provider) =>
        provider == PolishProvider.Anthropic ? "Anthropic" : "OpenAI";

    public static string BuildHelpText(
        PolishProvider provider,
        string company,
        bool hasFastMode,
        IReadOnlyList<string>? listedModelIds = null)
    {
        if (hasFastMode)
        {
            return $"Faster polish asks {company} to put your cleanup in its fast lane. {company} charges "
                + "twice its usual price for it. When the fast lane is busy or slow, EnviousWispr polishes "
                + $"at normal speed instead. Your text still goes only to {company}.";
        }

        var fastModelIds = listedModelIds is { Count: > 0 }
            ? listedModelIds.Where(id => FastPolishCatalog.IsFastModel(provider, id)).ToArray()
            : FastPolishCatalog.KnownFastModelIds(provider);
        var displayNames = fastModelIds
            .Select(id => CloudModelDisplayNames.Format(id, provider))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (displayNames.Length == 0)
        {
            return $"This model has no fast mode. No {company} model has fast mode today.";
        }

        return $"This model has no fast mode. Models with fast mode today: {JoinListWithAnd(displayNames)}.";
    }

    private static string JoinListWithAnd(string[] items) => items.Length switch
    {
        0 => string.Empty,
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => $"{string.Join(", ", items, 0, items.Length - 1)}, and {items[^1]}",
    };
}
