using System.Globalization;
using System.Text;

namespace EnviousWispr.Core.Learning;

/// <summary>
/// Bounded look-alike similarity check for cross-dictation auto-learning (#5281).
/// Scores normalised Latin letters and digits preserving accents (casefolded), using
/// 0.70 bar (0.80 when either side has 4 or fewer normalised runes) across max length 40.
/// </summary>
public static class LookAlikeMisheard
{
    public const double Bar = 0.70;
    public const double ShortBar = 0.80;
    public const int ShortLength = 4;
    public const int MaxLength = 40;
    public const int ComparisonBudget = 32;

    public readonly record struct Prepared(string Normalised, bool IsShort);

    public static Prepared? TryPrepare(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var rawRuneCount = 0;
        foreach (var rawRune in raw.EnumerateRunes())
        {
            rawRuneCount++;
            if (rawRuneCount > MaxLength)
            {
                return null;
            }
        }

        var builder = new StringBuilder(raw.Length);
        var normCount = 0;
        foreach (var rune in raw.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                if (!IsLatinLetter(rune))
                {
                    return null;
                }

                var lower = rune.ToString().ToLowerInvariant();
                builder.Append(lower);
                foreach (var lowerRune in lower.EnumerateRunes())
                {
                    normCount++;
                    if (normCount > MaxLength)
                    {
                        return null;
                    }
                }
            }
            else if (Rune.IsDigit(rune))
            {
                builder.Append(rune.ToString());
                normCount++;
                if (normCount > MaxLength)
                {
                    return null;
                }
            }
        }

        if (normCount == 0)
        {
            return null;
        }

        return new Prepared(builder.ToString(), normCount <= ShortLength);
    }

    public static double? Score(Prepared first, Prepared second)
    {
        if (string.Equals(first.Normalised, second.Normalised, StringComparison.Ordinal))
        {
            return null;
        }

        return TextSimilarity.CompositeWordScore(first.Normalised, second.Normalised);
    }

    public static bool IsLookAlike(Prepared first, Prepared second)
    {
        var score = Score(first, second);
        if (score is not { } value)
        {
            return false;
        }

        var threshold = first.IsShort || second.IsShort ? ShortBar : Bar;
        return value >= threshold;
    }

    private static bool IsLatinLetter(Rune rune)
    {
        if (rune.IsAscii)
        {
            return char.IsAsciiLetter((char)rune.Value);
        }

        if (IsLatinCodePoint(rune.Value))
        {
            return true;
        }

        var decomposed = rune.ToString().Normalize(NormalizationForm.FormD);
        var hasLatinBase = false;
        foreach (var ch in decomposed)
        {
            if (char.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (!IsLatinCodePoint(ch))
            {
                return false;
            }

            hasLatinBase = true;
        }

        return hasLatinBase;
    }

    private static bool IsLatinCodePoint(int cp) =>
        cp is (>= 0x0041 and <= 0x005A) or
        (>= 0x0061 and <= 0x007A) or
        (>= 0x00C0 and <= 0x00D6) or
        (>= 0x00D8 and <= 0x00F6) or
        (>= 0x00F8 and <= 0x024F) or
        (>= 0x1E00 and <= 0x1EFF);
}
