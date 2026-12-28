using System.Buffers;
using System.Globalization;
using System.Text;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>A place in a text: from <paramref name="Start"/> up to, not including, <paramref name="End"/>.</summary>
public readonly record struct ScreenSpan(int Start, int End)
{
    public bool Overlaps(ScreenSpan other) => Start < other.End && other.Start < End;
}

/// <summary>One changed place: what stands at <paramref name="Span"/> is written as <paramref name="Shown"/>.</summary>
public sealed record ScreenEdit(ScreenSpan Span, string Shown);

/// <summary>Words and letters, as the on-screen spelling rules read them. Port of macOS <c>ScreenNames.pieces</c>.</summary>
internal static class ScreenText
{
    /// <summary>A word without the punctuation around it.</summary>
    internal readonly record struct Piece(string Text, string Bare, int Start, int End, bool EndsPhrase, bool EndsSentence);

    internal static bool IsLetter(char c) =>
        char.IsLetter(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static readonly SearchValues<char> LineBreaks = SearchValues.Create("\n\r\v\f\u0085\u2028\u2029");

    /// <summary>True when the place covers more than one line. A change there would delete a line break the user said
    /// (on Windows every spoken break is kept, #788).</summary>
    internal static bool HoldsLineBreak(string text, ScreenSpan span) =>
        text.AsSpan(span.Start, span.End - span.Start).ContainsAny(LineBreaks);

    private static bool IsWordCharacter(char c) => IsLetter(c) || char.IsNumber(c) || c is '_' or '$';

    internal static List<Piece> Pieces(string text)
    {
        var found = new List<Piece>();
        var start = 0;
        while (start < text.Length)
        {
            if (char.IsWhiteSpace(text[start]))
            {
                start++;
                continue;
            }

            var end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            var (lower, upper) = (start, end);
            while (lower < upper && !IsWordCharacter(text[lower]))
            {
                // ".zshrc": with its dot this word is no name.
                if (text[lower] == '.' && lower + 1 < upper && IsWordCharacter(text[lower + 1]))
                {
                    break;
                }

                lower++;
            }

            while (upper > lower && !IsWordCharacter(text[upper - 1]))
            {
                upper--;
            }

            if (lower < upper)
            {
                var word = text[lower..upper];
                found.Add(new Piece(
                    word, Bare(word), lower, upper, upper < end, text.AsSpan(upper, end - upper).IndexOfAny(".?!:") >= 0));
            }

            start = end;
        }

        return found;
    }

    /// <summary>Where these words stand, without a "'s" at the end.</summary>
    internal static ScreenSpan Span(IReadOnlyList<Piece> pieces, int first, int last) =>
        new(pieces[first].Start, pieces[last].End + pieces[last].Bare.Length - pieces[last].Text.Length);

    internal static string Bare(string word) =>
        word.EndsWith("'s", StringComparison.Ordinal) || word.EndsWith("’s", StringComparison.Ordinal) ? word[..^2] : word;

    /// <summary>Every place where one of <paramref name="phrases"/> (each as <see cref="Plain"/>) stands.</summary>
    internal static List<ScreenSpan> Places(IReadOnlySet<string> phrases, string text)
    {
        var places = new List<ScreenSpan>();
        var longest = phrases.Count == 0 ? 0 : phrases.Max(phrase => phrase.Length);
        if (longest == 0)
        {
            return places;
        }

        var tokens = Pieces(text);
        var said = tokens.Select(token => Plain(token.Bare)).ToArray();
        for (var first = 0; first < tokens.Count; first++)
        {
            if (said[first].Length == 0)
            {
                continue;
            }

            var joined = new StringBuilder();
            for (var last = first; last < tokens.Count; last++)
            {
                // A word without letters, such as a number, is passed over and stays inside the place.
                if (said[last].Length == 0)
                {
                    continue;
                }

                joined.Append(said[last]);
                if (joined.Length > longest)
                {
                    break;
                }

                if (phrases.Contains(joined.ToString()))
                {
                    places.Add(Span(tokens, first, last));
                }
            }
        }

        return places;
    }

    /// <summary>Lowercase ASCII letters only: accents are dropped and a few letters are spelled out.</summary>
    internal static string Plain(string word)
    {
        var result = new StringBuilder(word.Length);
        foreach (var c in Fold(word))
        {
            switch (c)
            {
                case 'ø':
                    result.Append('o');
                    break;
                case 'ł':
                    result.Append('l');
                    break;
                case 'æ':
                    result.Append("ae");
                    break;
                case 'œ':
                    result.Append("oe");
                    break;
                case 'đ' or 'ð':
                    result.Append('d');
                    break;
                case 'þ':
                    result.Append("th");
                    break;
                case >= 'a' and <= 'z':
                    result.Append(c);
                    break;
            }
        }

        return result.ToString();
    }

    /// <summary>Lower case without accents, "ß" as "ss".</summary>
    internal static string Fold(string word)
    {
        var decomposed = word.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(c);
            if (lower == 'ß')
            {
                result.Append("ss");
            }
            else
            {
                result.Append(lower);
            }
        }

        return result.ToString();
    }
}
