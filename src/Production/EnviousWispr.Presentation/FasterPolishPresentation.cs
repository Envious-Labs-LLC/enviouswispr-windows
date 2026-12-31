using EnviousWispr.Core.Localization;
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
    public static string TitleText => Loc.T("Faster polish");
    public static string FastLaneSubtitle => Loc.T("Faster replies, at twice the price.");
    public static string NoFastModeSubtitle => Loc.T("This model has no fast mode.");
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
            return Loc.Format("Faster polish asks {0} to put your cleanup in its fast lane. {0} charges twice its usual price for it. When the fast lane is busy or slow, EnviousWispr polishes at normal speed instead. Your text still goes only to {0}.", company);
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
            return Loc.Format("This model has no fast mode. No {0} model has fast mode today.", company);
        }

        return Loc.Format("This model has no fast mode. Models with fast mode today: {0}.", JoinListWithAnd(displayNames));
    }

    private static string JoinListWithAnd(string[] items) => items.Length switch
    {
        0 => string.Empty,
        1 => items[0],
        2 => Loc.Format("{0} and {1}", items[0], items[1]),
        _ => Loc.Format("{0}, and {1}", string.Join(", ", items, 0, items.Length - 1), items[^1]),
    };
}
