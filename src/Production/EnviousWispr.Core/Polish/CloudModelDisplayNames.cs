using System.Globalization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Polish;

/// <summary>
/// Port of macOS <c>ProviderModelID</c> and <c>ModelDisplayName</c> (#5407): formats stored model identifiers
/// into human-readable display names while keeping exact IDs for Ollama/custom models and never touching storage keys.
/// </summary>
public static class CloudModelDisplayNames
{
    private static readonly HashSet<string> LowercaseOpenAiQualifiers = new(StringComparer.Ordinal)
    {
        "mini",
        "nano",
        "pro",
    };

    /// <summary>
    /// Removes a trailing <c>-YYYY-MM-DD</c> or <c>-YYYYMMDD</c> Gregorian snapshot date suffix in 2000..2099,
    /// or returns <c>null</c> when none is present. Mixed separators and four-digit codes are left intact.
    /// </summary>
    public static string? StripDateSnapshot(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return null;
        }

        return StrippingDate(modelId, dashed: true) ?? StrippingDate(modelId, dashed: false);
    }

    /// <summary>
    /// Formats a stored speech or AI Polish model identifier for UI display.
    /// Ollama and slash/colon-tagged IDs are returned untouched.
    /// </summary>
    public static string Format(string? modelId, PolishProvider? provider = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return string.Empty;
        }

        var id = modelId.Trim();
        if (provider == PolishProvider.Ollama ||
            id.Contains(':', StringComparison.Ordinal) ||
            id.Contains('/', StringComparison.Ordinal))
        {
            return id;
        }

        if (EgOneDisplayName(id, provider) is { } egOneName)
        {
            return egOneName;
        }

        var baseId = StripDateSnapshot(id);
        var words = (baseId ?? id).Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return id;
        }

        var family = words[0];
        if (string.Equals(family, "gpt", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length <= 1 || !words.Any(static w => char.IsAsciiDigit(w[0])))
            {
                return id;
            }

            return char.IsAsciiDigit(words[1][0])
                ? FormatOpenAiName($"GPT-{words[1]}", words.AsSpan(2), id, baseId)
                : FormatOpenAiName("GPT", words.AsSpan(1), id, baseId);
        }

        if (string.Equals(family, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return FormatCapitalized(JoinVersionParts(words));
        }

        if (string.Equals(family, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            return FormatCapitalized(words);
        }

        if (family.Length > 1 &&
            (family[0] == 'o' || family[0] == 'O') &&
            family.AsSpan(1).ToString().All(char.IsAsciiDigit))
        {
            var head = family[0] == 'O' ? $"o{family[1..]}" : family;
            return FormatOpenAiName(head, words.AsSpan(1), id, baseId);
        }

        return id;
    }

    private static string? EgOneDisplayName(string id, PolishProvider? provider)
    {
        if ((EgMModelCatalog.IsModelId(id) || id.ToLowerInvariant() is "eg_m" or "egm") &&
            provider is null or PolishProvider.EgM)
        {
            return EgMModelCatalog.DisplayName;
        }

        // THE LICENCE FIXES THE SPELLING: "S1-mini", whatever id or provider name it came in under. Ref: #841.
        if (id.ToLowerInvariant() is EgOneModelCatalog.S1MiniId or "s1mini" &&
            provider is null or PolishProvider.S1Mini)
        {
            return "S1-mini";
        }

        if (provider == PolishProvider.EgOne && EgOneModelCatalog.TryNormalize(id, out var normalized))
        {
            return EgOneLabel(normalized);
        }

        var lowered = id.ToLowerInvariant();
        if (lowered is EgOneModelCatalog.FullId or "eg_one" or "eg-one")
        {
            return "EG-1";
        }

        if (lowered is EgOneModelCatalog.MiniId or "eg_1_mini")
        {
            return "EG-1 Mini";
        }

        if (lowered is EgOneModelCatalog.MicroId or "eg_1_micro")
        {
            return "EG-1 Micro";
        }

        return null;
    }

    private static string EgOneLabel(string normalizedId) => normalizedId switch
    {
        EgOneModelCatalog.MiniId => "EG-1 Mini",
        EgOneModelCatalog.MicroId => "EG-1 Micro",
        EgOneModelCatalog.S1MiniId => "S1-mini",
        _ => "EG-1",
    };

    private static string FormatOpenAiName(
        string head,
        ReadOnlySpan<string> rest,
        string id,
        string? baseId)
    {
        var parts = new List<string>(1 + rest.Length) { head };
        foreach (var word in rest)
        {
            parts.Add(LowercaseOpenAiQualifiers.Contains(word)
                ? word
                : CapitalizeWord(word));
        }

        var name = string.Join(' ', parts);
        if (baseId is null)
        {
            return name;
        }

        return $"{name} ({id[(baseId.Length + 1)..]})";
    }

    private static string FormatCapitalized(IEnumerable<string> words) =>
        string.Join(' ', words.Select(CapitalizeWord));

    private static string CapitalizeWord(string word)
    {
        if (string.Equals(word, "customtools", StringComparison.OrdinalIgnoreCase))
        {
            return "Custom Tools";
        }

        return word.Length == 0
            ? word
            : string.Concat(char.ToUpperInvariant(word[0]), word[1..]);
    }

    private static List<string> JoinVersionParts(string[] words)
    {
        var result = new List<string>(words.Length);
        foreach (var word in words)
        {
            if (result.Count > 0 && IsVersionPart(result[^1]) && IsVersionPart(word))
            {
                result[^1] = $"{result[^1]}.{word}";
            }
            else
            {
                result.Add(word);
            }
        }

        return result;
    }

    private static bool IsVersionPart(string word) =>
        word.Length is > 0 and <= 2 && word.All(char.IsAsciiDigit);

    private static string? StrippingDate(string id, bool dashed)
    {
        var suffixLength = dashed ? 11 : 9;
        if (id.Length <= suffixLength)
        {
            return null;
        }

        var prefixIndex = id.Length - suffixLength;
        if (id[prefixIndex] != '-')
        {
            return null;
        }

        var candidate = id.AsSpan(prefixIndex + 1);
        var format = dashed ? "yyyy-MM-dd" : "yyyyMMdd";
        if (!DateOnly.TryParseExact(
                candidate,
                format,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            return null;
        }

        return date.Year is >= 2000 and <= 2099
            ? id[..prefixIndex]
            : null;
    }
}
