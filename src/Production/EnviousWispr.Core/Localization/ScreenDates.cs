using System.Globalization;

namespace EnviousWispr.Core.Localization;

/// <summary>The culture a date is written in on screen once the app has a language of its own (#834).</summary>
/// <remarks>
/// WINDOWS DECIDES THE ORDER AND THE CLOCK, THE APP'S LANGUAGE DECIDES THE WORDS: a German app on an American
/// Windows says "Donnerstag, Dezember 31" with a twelve-hour clock. Where Windows' own long date has words in it,
/// such as the Spanish "de", the app language's order is used instead: those words would be in the wrong language.
/// <para/>
/// ONLY FOR THE SCREEN. Files, logs and program inputs never use it.
/// </remarks>
public static class ScreenDates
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
        if (format.LongDatePattern.Contains('\'', StringComparison.Ordinal))
        {
            format.LongDatePattern = words.LongDatePattern;
            format.MonthDayPattern = words.MonthDayPattern;
        }

        return mixed;
    }
}
