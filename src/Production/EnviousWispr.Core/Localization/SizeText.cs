using System.Globalization;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Localization;

/// <summary>A size such as "1.4 GB" the way the app's language writes it (#834).</summary>
/// <remarks>
/// FOR SHOWING ONLY. The labels themselves stay English, because the setup rules and the download code
/// read them back.
/// </remarks>
public static partial class SizeText
{
    /// <param name="label">An English size label, or a line that holds one.</param>
    /// <param name="language">The app's language by its two letters: <see cref="Loc.Language"/>.</param>
    public static string Shown(string label, string language)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (language is not ("de" or "es" or "fr"))
        {
            return label;
        }

        return Size().Replace(label, size =>
        {
            var unit = size.Groups["unit"].Value;
            // French counts in octets.
            return $"{size.Groups["number"].Value.Replace('.', ',')} {(language == "fr" ? $"{unit[0]}o" : unit)}";
        });
    }

    /// <summary>A measured size. English keeps the number as Windows writes it.</summary>
    public static string Measured(double value, string format, string unit, string language) =>
        language is "de" or "es" or "fr"
            ? Shown($"{value.ToString(format, CultureInfo.InvariantCulture)} {unit}", language)
            : $"{value.ToString(format, CultureInfo.CurrentCulture)} {unit}";

    [GeneratedRegex(@"(?<number>\d+(?:\.\d+)?) (?<unit>[MG]B)\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Size();
}
