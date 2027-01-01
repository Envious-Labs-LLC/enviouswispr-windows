using System.Globalization;

namespace EnviousWispr.Core.Localization;

/// <summary>The culture a date is written in on screen once the app has a language of its own (#834).</summary>
/// <remarks>
/// THE DATE IS THE APP LANGUAGE'S, THE CLOCK IS WINDOWS': a German app on an American Windows says
/// "Donnerstag, 31. Dezember 2026" and keeps the twelve-hour clock. A Windows set to the app's own language, such as
/// de-AT for German, is left as it is.
/// <para/>
/// ENGLISH HAS TWO ORDERS. Where the region's short date starts with the day, as in the Netherlands or Denmark, an
/// English app writes the day first; elsewhere it writes the month first.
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

        var own = CultureInfo.GetCultureInfo(OwnCulture(windows, language)).DateTimeFormat;
        var mixed = (CultureInfo)windows.Clone();
        var format = mixed.DateTimeFormat;
        format.DayNames = own.DayNames;
        format.AbbreviatedDayNames = own.AbbreviatedDayNames;
        format.ShortestDayNames = own.ShortestDayNames;
        format.MonthNames = own.MonthNames;
        format.MonthGenitiveNames = own.MonthGenitiveNames;
        format.AbbreviatedMonthNames = own.AbbreviatedMonthNames;
        format.AbbreviatedMonthGenitiveNames = own.AbbreviatedMonthGenitiveNames;
        format.LongDatePattern = own.LongDatePattern;
        format.ShortDatePattern = own.ShortDatePattern;
        format.MonthDayPattern = own.MonthDayPattern;
        format.YearMonthPattern = own.YearMonthPattern;

        // A "/" in a pattern is written as this.
        format.DateSeparator = own.DateSeparator;
        return mixed;
    }

    private static string OwnCulture(CultureInfo windows, string language) => language switch
    {
        "de" => "de-DE",
        "fr" => "fr-FR",
        "es" => "es-ES",
        _ => windows.DateTimeFormat.ShortDatePattern.StartsWith('d') ? "en-GB" : "en-US",
    };
}
