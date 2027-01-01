using System.Globalization;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Localization;

/// <summary>The culture a date is written in on screen once the app has a language of its own (#834).</summary>
/// <remarks>
/// WINDOWS DECIDES THE ORDER AND THE CLOCK, THE APP'S LANGUAGE DECIDES THE WORDS: a German app on an American
/// Windows says "Donnerstag, Dezember 31" with a twelve-hour clock. Where Windows' own date has words in it, such
/// as the Spanish "de", they are left out: they would be in the wrong language, and the order stays.
/// <para/>
/// ONLY FOR THE SCREEN. Files, logs and program inputs never use it.
/// </remarks>
public static partial class ScreenDates
{
    /// <param name="windows">The person's Windows format culture.</param>
    /// <param name="language">The app's language.</param>
    public static CultureInfo For(CultureInfo windows, string language)
    {
        ArgumentNullException.ThrowIfNull(windows);

        // Another calendar has other months: its names are left as they are.
        if (windows.TwoLetterISOLanguageName == language || windows.DateTimeFormat.Calendar is not GregorianCalendar)
        {
            return windows;
        }

        var words = CultureInfo.GetCultureInfo(language).DateTimeFormat;
        var mixed = (CultureInfo)windows.Clone();
        var format = mixed.DateTimeFormat;
        format.DayNames = words.DayNames;
        format.AbbreviatedDayNames = words.AbbreviatedDayNames;
        format.ShortestDayNames = words.ShortestDayNames;
        format.MonthNames = words.MonthNames;
        format.MonthGenitiveNames = words.MonthGenitiveNames;
        format.AbbreviatedMonthNames = words.AbbreviatedMonthNames;
        format.AbbreviatedMonthGenitiveNames = words.AbbreviatedMonthGenitiveNames;
        format.LongDatePattern = WithoutWords(format.LongDatePattern);
        format.MonthDayPattern = WithoutWords(format.MonthDayPattern);
        return mixed;
    }

    // The letters that stand for a part of the date or the time. Any other letter outside quotes is written as it
    // is, such as the Hebrew prefix before a month, so it is a word too.
    private const string PatternLetters = "dfFghHKmMstyz";

    private static string WithoutWords(string pattern)
    {
        var unquoted = QuotedWords().Replace(pattern, " ");
        var kept = string.Concat(unquoted.Where(c => !char.IsLetter(c) || PatternLetters.Contains(c, StringComparison.Ordinal)));
        return kept == pattern ? pattern : Spaces().Replace(kept, " ").Trim();
    }

    // A quoted word of a date pattern, or one escaped letter, with the period that abbreviates it. The escaped
    // letter goes with its backslash: a backslash left alone is not a pattern.
    [GeneratedRegex(@"'[^']*'\.?|\\\p{L}\.?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex QuotedWords();

    [GeneratedRegex(" {2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Spaces();
}
