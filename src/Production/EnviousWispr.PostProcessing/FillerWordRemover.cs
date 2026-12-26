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

        // With no language at all, the take may be in any of them (#658). "Er kommt." keeps its "Er", and
        // only a sound the engine set off as a hesitation ("Um, yes.") still goes.
        var language = NormalizeLanguage(detectedLanguage);
        var unknown = language is null && !englishVetoed;
        var protectedWords = englishVetoed || unknown
            ? AllLanguageProtectedTokens
            : ProtectedByLanguage.GetValueOrDefault(language!);

        var result = FillerRegex().Replace(text, match =>
        {
            var word = match.Groups["filler"].Value;
            // Written wholly in capitals it is an abbreviation ("the ER", "UH"), not a hesitation (#566).
            return word.All(char.IsUpper) ||
                   (protectedWords is not null && protectedWords.Contains(word) && !(unknown && IsSetOff(text, match)))
                ? match.Value
                : WhatTheSoundLeaves(text.AsSpan(0, match.Index).TrimEnd(), word, match.Value);
        });

        // In this order: a mark with no sentence to end goes; else it takes the place of the comma
        // before it; then the word a removed sound had capitalised for is capitalised.
        result = MarkWithNothingToEndRegex().Replace(result, "$1$2");
        result = MarkKeptRegex().Replace(result, string.Empty);
        result = NextWordRegex().Replace(result, next => next.Groups[1].Value + next.Groups[2].Value.ToUpperInvariant());
        result = result.Replace(CapitaliseNext.ToString(), string.Empty, StringComparison.Ordinal);
        return RepeatedWhitespaceRegex().Replace(result, " ").Trim();
    }

    // Stand-ins that no transcript holds, settled once every sound has been taken out. Ref: #657.
    private const char EndMark = '\u0001';
    private const char CapitaliseNext = '\u0002';

    /// <summary>A removed sound keeps the . ! ? that ended its sentence, and passes on a capital it opened one with.</summary>
    private static string WhatTheSoundLeaves(ReadOnlySpan<char> before, string word, string matched)
    {
        var last = matched[^1];
        if (last is '!' or '?' || (last == '.' && !matched.EndsWith("..", StringComparison.Ordinal)))
        {
            return string.Concat(EndMark.ToString(), last.ToString());
        }

        var opensSentence = before.IsEmpty || before[^1] is '.' or '!' or '?' or '\u2026';
        return opensSentence && char.IsUpper(word[0]) ? CapitaliseNext.ToString() : string.Empty;
    }

    /// <summary>Followed by a comma or an ellipsis, with no word of the same clause before it.</summary>
    private static bool IsSetOff(string text, Match match)
    {
        var sound = match.Groups["filler"];
        var after = text.AsSpan(sound.Index + sound.Length, match.Index + match.Length - sound.Index - sound.Length);
        var before = text.AsSpan(0, match.Index).TrimEnd();
        return (after.Contains(',') || after.Contains('\u2026') || after.Contains("..", StringComparison.Ordinal)) &&
               (before.IsEmpty || char.IsPunctuation(before[^1]));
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

    // The whole run: "Um. Uh." is two sentences with nothing in them, and both marks go.
    [GeneratedRegex(@"(^|[.!?\u2026])([\s\u0002]*)\u0001[.!?](?:[\s\u0002]*\u0001[.!?])*", RegexOptions.CultureInvariant)]
    private static partial Regex MarkWithNothingToEndRegex();

    [GeneratedRegex(@"[,;:\u2014]?[\s\u0002]*\u0001", RegexOptions.CultureInvariant)]
    private static partial Regex MarkKeptRegex();

    [GeneratedRegex(@"\u0002(\s*)(\p{Ll})(?!\p{L}*\p{Lu})", RegexOptions.CultureInvariant)]
    private static partial Regex NextWordRegex();
}
