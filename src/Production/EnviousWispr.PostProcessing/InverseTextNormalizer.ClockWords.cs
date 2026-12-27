using System.Globalization;
using System.Text;

namespace EnviousWispr.PostProcessing;

// What every clock-time rule shares: the words of a text, the little words before a time, and what makes a number
// after it a quantity. One owner for German, Dutch, French, Spanish, Italian and Portuguese (#735).
public static partial class InverseTextNormalizer
{
    // One run of non-space characters. Start to End is the word without the punctuation around it.
    private readonly record struct ClockWord(
        string Chunk, int ChunkStart, int Start, string Core, string Folded, bool SameLineAfter)
    {
        public int End => Start + Core.Length;
        public bool Leads => Start > ChunkStart;
        public bool Trails => End < ChunkStart + Chunk.Length;
    }

    private const string ClockOpening = "([{\"'«„“‘¿¡";
    private const string ClockClosing = ".,;:!?)]}\"'»”’“‘";

    // A unit or a currency after the hour makes the number a quantity, not a time.
    private static readonly HashSet<string> ClockUnitWords = new(
    [
        "%", "‰", "°", "°c", "°f", "prozent", "grad", "uhr", "km", "m", "cm", "mm", "kg", "g", "mg", "t", "l", "ml",
        "h", "min", "s", "ms", "sek", "std", "kb", "mb", "gb", "tb", "hz", "khz", "mhz", "ghz", "w", "kw", "kwh", "v",
        "meter", "kilometer", "zentimeter", "millimeter", "kilogramm", "gramm", "liter", "minute", "minuten",
        "sekunde", "sekunden", "stunde", "stunden", "tag", "tage", "tagen", "woche", "wochen", "monat", "monate",
        "monaten", "jahr", "jahre", "jahren", "minuut", "seconden", "uren", "dag", "dagen", "week", "weken", "maand",
        "maanden", "jaar", "jaren", "€", "$", "£", "¥", "₹", "₽", "₩", "₺", "₪", "₫", "฿", "eur", "usd", "gbp", "chf",
        "jpy", "cny", "inr", "euro", "euros", "dollar", "cent", "franken", "rappen", "pfund",
        // Scale words: stricter than macOS.
        "million", "millionen", "mio", "milliarde", "milliarden", "mrd", "tausend", "hundert", "miljoen", "miljard",
        "duizend", "honderd",
    ], StringComparer.Ordinal);

    private static List<ClockWord> ClockWords(string text)
    {
        var words = new List<ClockWord>();
        var at = 0;
        while (at < text.Length)
        {
            var lineBroke = false;
            while (at < text.Length && char.IsWhiteSpace(text[at]))
            {
                lineBroke |= text[at] is '\n' or '\v' or '\f' or '\r' or '\u0085' or '\u2028' or '\u2029';
                at++;
            }

            if (lineBroke && words.Count > 0)
            {
                words[^1] = words[^1] with { SameLineAfter = false };
            }

            var from = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at]))
            {
                at++;
            }

            if (at == from)
            {
                break;
            }

            var start = from;
            var end = at;
            while (start < end && ClockOpening.Contains(text[start]))
            {
                start++;
            }

            while (end > start && ClockClosing.Contains(text[end - 1]))
            {
                end--;
            }

            var core = text[start..end];
            words.Add(new ClockWord(text[from..at], from, start, core, ClockFold(core), SameLineAfter: true));
        }

        return words;
    }

    private static string ClockFold(string word) =>
        word.ToLowerInvariant().Normalize(NormalizationForm.FormC).Replace('’', '\'');

    private static string ReplaceRanges(string text, List<(int Start, int End, string Written)> edits)
    {
        for (var index = edits.Count - 1; index >= 0; index--)
        {
            var (start, end, written) = edits[index];
            text = string.Concat(text.AsSpan(0, start), written, text.AsSpan(end));
        }

        return text;
    }

    // Words said in one go: one line, and punctuation only at the two ends (at the last one only when it may close).
    private static bool SaidTogether(List<ClockWord> words, int first, int width, bool lastMayClose = true)
    {
        if (width == 0 || first < 0 || first + width > words.Count)
        {
            return false;
        }

        for (var offset = 0; offset < width; offset++)
        {
            var word = words[first + offset];
            var last = offset == width - 1;
            if (word.Core.Length == 0 || (offset > 0 && word.Leads) ||
                (!last && (word.Trails || !word.SameLineAfter)) || (last && !lastMayClose && word.Trails))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Says(List<ClockWord> words, int at, ReadOnlySpan<string> tokens)
    {
        for (var offset = 0; offset < tokens.Length; offset++)
        {
            if (words[at + offset].Folded != tokens[offset])
            {
                return false;
            }
        }

        return true;
    }

    // One of the little phrases stands directly before the word at `first`.
    private static bool Anchored(List<ClockWord> words, int first, string[][] anchors)
    {
        if (first == 0 || words[first].Leads || !words[first - 1].SameLineAfter)
        {
            return false;
        }

        foreach (var anchor in anchors)
        {
            var start = first - anchor.Length;
            if (SaidTogether(words, start, anchor.Length, lastMayClose: false) && Says(words, start, anchor))
            {
                return true;
            }
        }

        return false;
    }

    private static int? SmallNumber(string core) =>
        core.Length is 1 or 2 && core.All(char.IsAsciiDigit) ? int.Parse(core, CultureInfo.InvariantCulture) : null;
}
