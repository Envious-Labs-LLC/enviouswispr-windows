using System.Globalization;
using System.Numerics;
using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// The parts of Python that the model's training scripts read text with, on Unicode scalars. .NET's
/// own text functions work on UTF-16 units or follow other rules, and a model that learned on one
/// reading gives other answers on another. A port of the macOS <c>PythonText</c>.
/// </summary>
internal static class PythonText
{
    public static Rune[] Scalars(string text) => [.. text.EnumerateRunes()];

    public static string Join(IReadOnlyList<Rune> scalars)
    {
        var builder = new StringBuilder(scalars.Count);
        Span<char> units = stackalloc char[2];
        for (var index = 0; index < scalars.Count; index++)
        {
            var written = scalars[index].EncodeToUtf16(units);
            builder.Append(units[..written]);
        }

        return builder.ToString();
    }

    /// <summary><c>str.isalnum</c> for one character.</summary>
    public static bool IsAlphanumeric(Rune scalar) => Rune.IsLetter(scalar) || Rune.IsNumber(scalar);

    /// <summary><c>str.isspace</c> for one character: what <c>split</c>, <c>strip</c> and <c>rstrip</c> cut at.</summary>
    public static bool IsSpace(Rune scalar) => Rune.IsWhiteSpace(scalar) || scalar.Value is >= 0x1C and <= 0x1F;

    /// <summary><c>str.split()</c>.</summary>
    public static List<Rune[]> Words(IReadOnlyList<Rune> text) => Split(text, IsSpace);

    public static List<Rune[]> Split(IReadOnlyList<Rune> text, Func<Rune, bool> cuts)
    {
        var words = new List<Rune[]>();
        var word = new List<Rune>();
        foreach (var scalar in text)
        {
            if (!cuts(scalar))
            {
                word.Add(scalar);
                continue;
            }

            if (word.Count > 0)
            {
                words.Add([.. word]);
                word.Clear();
            }
        }

        if (word.Count > 0)
        {
            words.Add([.. word]);
        }

        return words;
    }

    /// <summary><c>str.lower()</c>: a Greek capital sigma that ends a word becomes ς.</summary>
    public static Rune[] Lower(IReadOnlyList<Rune> text)
    {
        var output = new List<Rune>(text.Count);
        for (var index = 0; index < text.Count; index++)
        {
            var scalar = text[index];
            switch (scalar.Value)
            {
                case 0x03A3:
                    output.Add(new Rune(IsFinal(text, index) ? 'ς' : 'σ'));
                    break;
                case 0x0130:
                    // The one letter whose full lower case form is two characters.
                    output.Add(new Rune('i'));
                    output.Add(new Rune(0x0307));
                    break;
                default:
                    output.Add(Rune.ToLowerInvariant(scalar));
                    break;
            }
        }

        return [.. output];
    }

    /// <summary>Unicode's Final_Sigma: a cased letter before, none after, both past case-ignorable signs.</summary>
    private static bool IsFinal(IReadOnlyList<Rune> text, int index)
    {
        var before = index - 1;
        while (before >= 0 && IsCaseIgnorable(text[before]))
        {
            before--;
        }

        var after = index + 1;
        while (after < text.Count && IsCaseIgnorable(text[after]))
        {
            after++;
        }

        return before >= 0 && IsCased(text[before]) && !(after < text.Count && IsCased(text[after]));
    }

    private static bool IsCased(Rune scalar) =>
        Rune.GetUnicodeCategory(scalar) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
        || Rune.ToLowerInvariant(scalar) != scalar
        || Rune.ToUpperInvariant(scalar) != scalar;

    private static bool IsCaseIgnorable(Rune scalar) =>
        Rune.GetUnicodeCategory(scalar) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format or UnicodeCategory.ModifierLetter or UnicodeCategory.ModifierSymbol
        || scalar.Value is '\'' or '.' or ':' or 0x00B7 or 0x0387 or 0x05F4 or 0x2018 or 0x2019 or 0x2024
            or 0x2027 or 0xFE13 or 0xFE52 or 0xFE55 or 0xFF07 or 0xFF0E or 0xFF1A;

    /// <summary><c>str.isupper</c> for one character.</summary>
    public static bool IsUppercase(Rune scalar) =>
        Rune.IsUpper(scalar)
        || scalar.Value is >= 0x2160 and <= 0x216F or >= 0x24B6 and <= 0x24CF
            or >= 0x1F130 and <= 0x1F149 or >= 0x1F150 and <= 0x1F169 or >= 0x1F170 and <= 0x1F189;

    /// <summary>Whether the character has a decimal or digit value, as <c>str.isdigit</c> answers.</summary>
    public static bool IsDigit(Rune scalar) => Rune.IsDigit(scalar) || CharUnicodeInfo.GetDigitValue(scalar.ToString(), 0) >= 0;

    /// <summary>
    /// <c>difflib.SequenceMatcher(None, a, b, autojunk=False).ratio()</c>, and 1 for two empty texts.
    /// Not an edit distance.
    /// </summary>
    public static double Ratio(Rune[] a, Rune[] b)
    {
        var total = a.Length + b.Length;
        return total == 0 ? 1 : (double)(2 * Matched(a, b)) / total;
    }

    /// <summary>The longest common block (the leftmost of equals), then the same left and right of it.</summary>
    private static int Matched(ReadOnlySpan<Rune> a, ReadOnlySpan<Rune> b)
    {
        var length = 0;
        var startA = 0;
        var startB = 0;
        // The length of the common block that ends at this letter of b and the last letter of a.
        var ending = new int[b.Length];
        for (var i = 0; i < a.Length; i++)
        {
            var diagonal = 0;
            for (var j = 0; j < b.Length; j++)
            {
                var above = ending[j];
                ending[j] = a[i] == b[j] ? diagonal + 1 : 0;
                diagonal = above;
                if (ending[j] > length)
                {
                    length = ending[j];
                    startA = i - length + 1;
                    startB = j - length + 1;
                }
            }
        }

        return length == 0
            ? 0
            : length + Matched(a[..startA], b[..startB]) + Matched(a[(startA + length)..], b[(startB + length)..]);
    }

    /// <summary>
    /// Python's <c>round(value, digits)</c>: decided on the exact binary value, half to even on a true
    /// tie. <see cref="Math.Round(double, int, MidpointRounding)"/> scales first and can land elsewhere.
    /// </summary>
    public static double Round(double value, int digits)
    {
        if (!double.IsFinite(value) || value == 0)
        {
            return value;
        }

        var bits = BitConverter.DoubleToInt64Bits(value);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0x000F_FFFF_FFFF_FFFF;
        if (exponent == 0)
        {
            exponent = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        exponent -= 1075;
        if (exponent >= 0)
        {
            return value;
        }

        var scale = BigInteger.Pow(10, digits);
        var scaled = (BigInteger)mantissa * scale;
        var divisor = BigInteger.One << -exponent;
        var quotient = BigInteger.DivRem(scaled, divisor, out var remainder);
        var twice = remainder * 2;
        if (twice > divisor || (twice == divisor && !quotient.IsEven))
        {
            quotient++;
        }

        var rounded = (double)quotient / (double)scale;
        return bits < 0 ? -rounded : rounded;
    }
}
