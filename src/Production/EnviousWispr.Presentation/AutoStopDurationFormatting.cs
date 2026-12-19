using System.Globalization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Formats pause-on-silence duration values cleanly up to two locale decimal places.</summary>
public static class AutoStopDurationFormatting
{
    /// <summary>Formats seconds as e.g. "1.5 s" or "2 s" using the supplied culture, trimming noisy float tails.</summary>
    public static string FormatSeconds(double seconds, CultureInfo? culture = null)
    {
        var numeric = NormalizeNumber(seconds);
        var formatted = numeric.ToString("0.##", culture ?? CultureInfo.CurrentCulture);
        return $"{formatted} s";
    }

    /// <summary>Formats the numeric portion alone (up to two decimals, no trailing zeros) for comparison and accessibility.</summary>
    public static double NormalizeNumber(double seconds)
    {
        var candidate = double.IsNaN(seconds) || double.IsInfinity(seconds)
            ? DictationPreferences.Default.AutoStopSilenceSeconds
            : seconds;
        var rounded = Math.Round(candidate, 2, MidpointRounding.AwayFromZero);
        return rounded == 0d ? 0d : rounded;
    }
}
