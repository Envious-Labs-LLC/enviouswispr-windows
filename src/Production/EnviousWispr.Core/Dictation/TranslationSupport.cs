using System.Collections.Frozen;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Dictation;

/// <summary>What AI Polish / translation behavior a dictation recording session was started to perform.</summary>
public enum DictationPolishIntent
{
    /// <summary>Use the user's configured AI Polish setting.</summary>
    Configured = 0,

    /// <summary>Skip AI Polish and AI translation for this take; deterministic cleanup still runs.</summary>
    SkipPolish = 1,

    /// <summary>Translate this take into the frozen target language using an eligible cloud model.</summary>
    Translate = 2,
}

/// <summary>Concrete output language for "Record and translate".</summary>
public sealed record DictationTranslationTarget(
    string Code,
    string DisplayName,
    string PromptName)
{
    /// <summary>
    /// Whether the dictated spoken language already matches this target language
    /// so translation should be skipped and cleaned in the spoken language instead.
    /// </summary>
    public bool MatchesSpokenLanguage(string? spokenLanguage) =>
        TranslationTargetCatalog.AreEquivalentLanguages(Code, spokenLanguage);

    /// <summary>The list's row, in the app's language. A combo box types ahead by <see cref="ToString"/>.</summary>
    public string ScreenName => LanguageCatalog.TryGetEntry(Code, out var entry)
        ? LanguageScreenNames.InList(entry)
        : DisplayName;

    public override string ToString() => ScreenName;
}

/// <summary>Supported translation targets for "Record and translate", reusing the app's canonical Whisper language catalog.</summary>
public static class TranslationTargetCatalog
{
    public const string DefaultCode = "en";

    private static readonly DictationTranslationTarget[] AllTargets = BuildAllTargets();
    private static readonly FrozenDictionary<string, DictationTranslationTarget> TargetsByCode =
        AllTargets.ToFrozenDictionary(entry => entry.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>The list as it is shown: by English name in English, else by the shown name.</summary>
    public static IReadOnlyList<DictationTranslationTarget> All => Loc.Language == LocCatalog.English.Language
        ? AllTargets
        : InScreenOrder(Loc.Current);

    public static IReadOnlyList<DictationTranslationTarget> InScreenOrder(LocCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (catalog.Language == LocCatalog.English.Language)
        {
            return AllTargets;
        }

        var entries = LanguageScreenNames.InScreenOrder(LanguageCatalog.All, catalog);
        return entries.Select(entry => TargetsByCode[entry.Code]).ToArray();
    }

    public static DictationTranslationTarget Default => TargetsByCode[DefaultCode];

    public static bool IsSupported(string? code) =>
        !string.IsNullOrWhiteSpace(code) &&
        TargetsByCode.ContainsKey(code.Trim());

    public static bool TryResolve(string? code, out DictationTranslationTarget? target)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            target = null;
            return false;
        }

        var normalized = NormalizeLookupCode(code);
        if (normalized is null)
        {
            target = null;
            return false;
        }

        return TargetsByCode.TryGetValue(normalized, out target);
    }

    public static string NormalizeOrDefault(string? code) =>
        TryResolve(code, out var target) && target is not null
            ? target.Code
            : DefaultCode;

    public static DictationTranslationTarget ResolveOrDefault(string? code) =>
        TryResolve(code, out var target) && target is not null
            ? target
            : Default;

    public static string DisplayNameFor(string? code) =>
        ResolveOrDefault(code).DisplayName;

    public static int IndexOf(string? code)
    {
        var normalized = NormalizeOrDefault(code);
        var shown = All;
        for (var i = 0; i < shown.Count; i++)
        {
            if (string.Equals(shown[i].Code, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// Compares two language codes by their primary base language while keeping Cantonese (<c>yue</c>),
    /// Norwegian Nynorsk (<c>nn</c>), and Javanese (<c>jw</c>) distinct from Mandarin (<c>zh</c>),
    /// Norwegian (<c>no</c>), and Indonesian (<c>id</c>).
    /// </summary>
    public static bool AreEquivalentLanguages(string? targetCode, string? spokenCode)
    {
        var target = NormalizeComparisonBase(targetCode);
        var spoken = NormalizeComparisonBase(spokenCode);
        return target is not null &&
               spoken is not null &&
               string.Equals(target, spoken, StringComparison.Ordinal);
    }

    private static string? NormalizeLookupCode(string raw)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is "" or LanguageCatalog.AutomaticCode or "automatic")
        {
            return null;
        }

        trimmed = trimmed switch
        {
            "jv" => "jw",
            _ => trimmed,
        };

        if (TargetsByCode.ContainsKey(trimmed))
        {
            return trimmed;
        }

        var separator = trimmed.IndexOfAny(['-', '_']);
        if (separator > 0)
        {
            var primary = trimmed[..separator] switch
            {
                "jv" => "jw",
                var code => code,
            };
            if (TargetsByCode.ContainsKey(primary))
            {
                return primary;
            }
        }

        if (LanguageCatalog.TryNormalizeStoredCode(raw, out var stored) &&
            stored != LanguageCatalog.AutomaticCode &&
            TargetsByCode.ContainsKey(stored))
        {
            return stored;
        }

        return null;
    }

    private static string? NormalizeComparisonBase(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is "" or LanguageCatalog.AutomaticCode or "automatic")
        {
            return null;
        }

        if (trimmed is "yue" or "zh-yue")
        {
            return "yue";
        }

        if (trimmed is "nn" or "nn-no")
        {
            return "nn";
        }

        if (trimmed is "jw" or "jv" or "jw-id" or "jv-id")
        {
            return "jw";
        }

        var separator = trimmed.IndexOfAny(['-', '_']);
        var primary = separator > 0 ? trimmed[..separator] : trimmed;
        return primary switch
        {
            "yue" => "yue",
            "nn" => "nn",
            "jw" or "jv" => "jw",
            "cmn" => "zh",
            "nb" => "no",
            _ when TargetsByCode.ContainsKey(primary) => primary,
            _ when LanguageCatalog.TryNormalizeStoredCode(raw, out var stored) &&
                   stored != LanguageCatalog.AutomaticCode => stored,
            _ => primary,
        };
    }

    private static DictationTranslationTarget[] BuildAllTargets() =>
        LanguageCatalog.All
            .OrderBy(entry => entry.EnglishName, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new DictationTranslationTarget(
                entry.Code,
                entry.DisplayName,
                entry.EnglishName))
            .ToArray();
}

/// <summary>Evaluates whether "Record and translate" is eligible under the active AI Polish configuration.</summary>
public sealed record TranslationAvailability(
    bool IsAvailable,
    string? UnavailableReason = null)
{
    public static string UnavailableReasonCopy => Loc.T("To turn this on, choose a cloud model in AI Polish.");

    public static TranslationAvailability Available { get; } = new(IsAvailable: true);

    public static TranslationAvailability Unavailable(string? reason = null) =>
        new(IsAvailable: false, UnavailableReason: reason ?? UnavailableReasonCopy);

    public static TranslationAvailability Evaluate(
        PolishPreferences? polish,
        bool? ollamaModelIsRemote = null)
    {
        if (polish is null)
        {
            return Unavailable();
        }

        return polish.Provider switch
        {
            PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini =>
                !string.IsNullOrWhiteSpace(polish.ModelId) &&
                !EgOneModelCatalog.IsKnown(polish.ModelId)
                    ? Available
                    : Unavailable(),
            PolishProvider.Ollama =>
                !string.IsNullOrWhiteSpace(polish.ModelId) &&
                (ollamaModelIsRemote ?? OllamaModelCatalog.LooksLikeHostedCloudModel(polish.ModelId))
                    ? Available
                    : Unavailable(),
            _ => Unavailable(),
        };
    }
}
