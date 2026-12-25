using System.Globalization;
using System.Text.RegularExpressions;
using WeCantSpell.Hunspell;

namespace EnviousWispr.PostProcessing.Learning;

/// <summary>
/// Tells a changed fact from a mishearing (#588). Another day, month, number or person means the person
/// changed their mind; learned as a spelling, it would rewrite every later use of the old one. Likeness
/// cannot tell the two apart (Tuesday and Thursday are closer than many real mishearings), so this asks
/// what kind of word each side is. macOS has no such rule.
/// </summary>
internal static partial class ChangedFact
{
    // The languages the app has word lists for. Windows supplies their calendar names.
    private static readonly string[] CalendarLanguages =
        ["da", "de", "en", "es", "fi", "fr", "it", "nl", "pt", "ru", "sv", "tr"];

    private static readonly HashSet<string> CalendarNames = CalendarLanguages
        .Select(code => CultureInfo.GetCultureInfo(code).DateTimeFormat)
        .SelectMany(format => format.DayNames.Concat(format.MonthNames).Concat(format.MonthGenitiveNames))
        .Where(name => name.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <param name="englishWords">
    /// The English word list, or null when it is not in memory: names are then asked about like any other word.
    /// </param>
    public static bool Is(string original, string corrected, string? languageCode, WordList? englishWords)
    {
        var old = EditAlignment.SplitWords(original);
        var now = EditAlignment.SplitWords(corrected);
        if (old.Length == 0 || now.Length == 0)
        {
            return false;
        }

        if ((old.All(IsDayMonthOrNumber) && now.All(IsDayMonthOrNumber)) || OnlyDigitsDiffer(original, corrected))
        {
            return true;
        }

        // No language means the speech engine does not report one.
        return englishWords is not null &&
            SeamCasingPolicies.NormalizeBaseCode(languageCode) is null or "en" &&
            old.All(word => IsName(englishWords, word)) &&
            now.All(word => IsName(englishWords, word));
    }

    private static bool IsDayMonthOrNumber(string word) =>
        CalendarNames.Contains(word) ||
        CorrectionCandidateFilter.IsNumberWord(word) ||
        NumberAsWritten().IsMatch(word);

    // "GPT-4" to "GPT-5", "Q3" to "Q4": the same word with another number in it.
    private static bool OnlyDigitsDiffer(string original, string corrected) =>
        original.Any(char.IsAsciiDigit) &&
        string.Equals(
            Digits().Replace(original, "0"),
            Digits().Replace(corrected, "0"),
            StringComparison.OrdinalIgnoreCase);

    // A name the list knows only with its capital ("Joan"), never an ordinary word also used as one ("Will").
    private static bool IsName(WordList words, string word)
    {
        var lower = word.ToLowerInvariant();
        return !words.Check(lower) && words.Check(char.ToUpperInvariant(lower[0]) + lower[1..]);
    }

    // 12, 1,500, 3:30, 3rd, 5pm. Currency and percent signs are already off the word by now.
    [GeneratedRegex(
        @"^\d+([.,:/\-\u2013]\d+)*(st|nd|rd|th|am|pm|a\.m|p\.m|k|m|bn|h|s)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex NumberAsWritten();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Digits();
}
