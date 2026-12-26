using System.Text.RegularExpressions;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.PostProcessing;

/// <summary>Removes hesitation sounds, and nothing a person said as a word.</summary>
/// <remarks>
/// REPEATED WORDS STAY (#566). Collapsing them turned "twenty twenty seven" into "27" and lost doubled
/// digits, grammar ("had had") and names. A stutter is still a word somebody said, so this step does not
/// judge it. AI polish may, when the person has turned it on.
/// </remarks>
public static partial class FillerWordRemover
{
    // Each row is a language in which the listed sound is also an ordinary word, so it stays there.
    private static readonly Dictionary<string, HashSet<string>> ProtectedByLanguage =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["br"] = new(["er"], StringComparer.OrdinalIgnoreCase), // in the
            ["bs"] = new(["um"], StringComparer.OrdinalIgnoreCase), // mind
            ["cs"] = new(["um"], StringComparer.OrdinalIgnoreCase), // skill
            ["cy"] = new(["er"], StringComparer.OrdinalIgnoreCase), // since, although
            ["da"] = new(["er"], StringComparer.OrdinalIgnoreCase), // is
            ["de"] = new(["er", "um"], StringComparer.OrdinalIgnoreCase), // he; at, in order to
            ["fo"] = new(["er", "um"], StringComparer.OrdinalIgnoreCase), // is; about, whether
            ["hr"] = new(["um"], StringComparer.OrdinalIgnoreCase), // mind
            ["is"] = new(["er", "um"], StringComparer.OrdinalIgnoreCase), // is; about
            ["lb"] = new(["um"], StringComparer.OrdinalIgnoreCase), // on the
            ["nl"] = new(["er"], StringComparer.OrdinalIgnoreCase), // there
            ["no"] = new(["er"], StringComparer.OrdinalIgnoreCase), // is
            ["pt"] = new(["um"], StringComparer.OrdinalIgnoreCase), // a, one
            ["sk"] = new(["um"], StringComparer.OrdinalIgnoreCase), // mind
            ["sl"] = new(["um"], StringComparer.OrdinalIgnoreCase), // mind
            ["so"] = new(["ah"], StringComparer.OrdinalIgnoreCase), // to be
            ["sq"] = new(["ah"], StringComparer.OrdinalIgnoreCase), // beech
            ["sr"] = new(["um"], StringComparer.OrdinalIgnoreCase), // mind
            ["sv"] = new(["er"], StringComparer.OrdinalIgnoreCase), // your
            ["tr"] = new(["er"], StringComparer.OrdinalIgnoreCase), // man, soldier; early
            ["uz"] = new(["er"], StringComparer.OrdinalIgnoreCase), // man, husband
        };

    // What a take keeps when its language is unsure but not English. Such a take comes from an engine
    // that does not report its language, and none of those transcribes Somali or Albanian, so their
    // "ah" stays out and "ah" keeps being removed there.
    private static readonly HashSet<string> AllLanguageProtectedTokens =
        ProtectedByLanguage
            .Where(static row => row.Key is not ("so" or "sq"))
            .SelectMany(static row => row.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string Remove(string text, string? detectedLanguage) =>
        Remove(text, detectedLanguage, englishVetoed: false);

    public static string Remove(string text, string? detectedLanguage, bool englishVetoed)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }

        var protectedWords = englishVetoed
            ? AllLanguageProtectedTokens
            : NormalizeLanguage(detectedLanguage) is { } baseCode &&
              ProtectedByLanguage.TryGetValue(baseCode, out var tokens)
                ? tokens
                : null;

        var result = FillerRegex().Replace(text, match =>
        {
            var word = match.Groups["filler"].Value;
            // Written wholly in capitals it is an abbreviation ("the ER", "UH"), not a hesitation (#566).
            return word.All(char.IsUpper) || (protectedWords is not null && protectedWords.Contains(word))
                ? match.Value
                : string.Empty;
        });

        return RepeatedWhitespaceRegex().Replace(result, " ").Trim();
    }

    private static string? NormalizeLanguage(string? language)
    {
        var baseCode = SpokenPunctuationRules.BaseCode(language);
        if (baseCode is null)
        {
            return null;
        }

        return baseCode is "nb" or "nn" ? "no" : baseCode;
    }

    // Two alternatives (#2728): mm/ah are refused after digits (bare, space, or hyphen) so "10 mm",
    // "10mm", "5-mm", and "200 ah" stay intact while "give me 3 um copies" still strips "um".
    // A sound after a letter and a hyphen is part of that word, so "Mm-hmm" and "uh-uh" stay (#597).
    [GeneratedRegex(
        @"(?:^|\s*)(?<!\p{L}-)(?<filler>\b(?:um|umm|uh|uhh|hmm|mhm|mmm|er)\b|(?<![0-9])(?<![0-9] )(?<![0-9]-)\b(?:mm|ah)\b)[-.,!?\u2026:;\u2014]*(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FillerRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedWhitespaceRegex();
}
