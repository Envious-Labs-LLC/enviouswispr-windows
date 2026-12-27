using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

// German clock times, percent and postcodes: the macOS LanguageNumberStylePass and LanguageClockIdiomPass (#1677
// there, #735 here). Both passes match whole words, so neither can reach into an address or into a number that is
// already written. A time left in words costs little; a changed ordinary sentence costs much.
public static partial class InverseTextNormalizer
{
    // One run of non-space characters. Start to End is the word without the punctuation around it.
    private readonly record struct GermanWord(
        string Chunk, int ChunkStart, int Start, string Core, string Folded, bool SameLineAfter)
    {
        public int End => Start + Core.Length;
        public bool Leads => Start > ChunkStart;
        public bool Trails => End < ChunkStart + Chunk.Length;
    }

    // Tokens come before the hour; a spoken minute comes before them when MinuteSign is not 0.
    private sealed record GermanClockTemplate(
        string[] Tokens, int HourOffset, int Minute, int FirstHour, int LastHour, int MinuteSign = 0, int LastMinute = 0);

    private const string GermanOpening = "([{\"'«„“‘";
    private const string GermanClosing = ".,;:!?)]}\"'»”’“‘";

    // Longest first. Hours that would need a choice between noon and midnight are left out.
    private static readonly GermanClockTemplate[] GermanClockTemplates =
    [
        new(["nach", "halb"], -1, 30, 2, 12, 1, 14),
        new(["vor", "halb"], -1, 30, 2, 12, -1, 14),
        new(["viertel", "nach"], 0, 15, 1, 11),
        new(["viertel", "vor"], -1, 45, 2, 12),
        new(["halb"], -1, 30, 2, 12),
        new(["nach"], 0, 0, 1, 11, 1, 29),
        new(["vor"], -1, 60, 2, 12, -1, 29),
    ];

    // A time is written only right after one of these.
    private static readonly HashSet<string> GermanClockAnchors = new(["um", "gegen", "bis", "ab", "für"], StringComparer.Ordinal);

    private static readonly HashSet<string> GermanStreetEndings = new(
    [
        "straße", "strasse", "str", "weg", "platz", "allee", "gasse", "ring", "damm", "ufer", "markt", "chaussee",
        "pfad", "steig", "stieg", "hof", "berg", "park", "brücke", "kai", "promenade", "zeile", "graben", "winkel",
        "feld", "garten", "tor", "anger", "weiler",
    ], StringComparer.Ordinal);

    // A unit or a currency after the hour makes the number a quantity, not a time.
    private static readonly HashSet<string> GermanUnitWords = new(
    [
        "%", "‰", "°", "°c", "°f", "prozent", "grad", "uhr", "km", "m", "cm", "mm", "kg", "g", "mg", "t", "l", "ml",
        "h", "min", "s", "ms", "sek", "std", "kb", "mb", "gb", "tb", "hz", "khz", "mhz", "ghz", "w", "kw", "kwh", "v",
        "meter", "kilometer", "zentimeter", "millimeter", "kilogramm", "gramm", "liter", "minute", "minuten",
        "sekunde", "sekunden", "stunde", "stunden", "tag", "tage", "tagen", "woche", "wochen", "monat", "monate",
        "monaten", "jahr", "jahre", "jahren", "€", "$", "£", "¥", "₹", "₽", "₩", "₺", "₪", "₫", "฿", "eur", "usd",
        "gbp", "chf", "jpy", "cny", "inr", "euro", "euros", "dollar", "cent", "franken", "rappen", "pfund",
    ], StringComparer.Ordinal);

    // Words that are counted, for the postcode rule: stricter than macOS.
    private static readonly HashSet<string> GermanCountedWords = new(
    [
        "einwohner", "einwohnern", "menschen", "personen", "leute", "besucher", "besuchern", "zuschauer",
        "zuschauern", "teilnehmer", "teilnehmern", "mitglieder", "mitgliedern", "kunden", "gäste", "gästen", "fans",
        "stück", "exemplare", "punkte", "punkten", "mal", "quadratmeter", "kubikmeter", "tonnen", "seiten",
    ], StringComparer.Ordinal);

    [GeneratedRegex(@"^(?:[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]+)(?:,[0-9]+)?$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex GermanWrittenNumber();

    [GeneratedRegex(@"^[0-9]{2}\.[0-9]{3}$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex GermanDottedPostcode();

    [GeneratedRegex(@"^[0-9]{1,4}\p{L}?$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex GermanHouseNumber();

    [GeneratedRegex(@"^(?:19|20)[0-9]{2}$", RegexOptions.CultureInvariant, RecognizerRegexTimeoutMilliseconds)]
    private static partial Regex GermanYear();

    private static string GermanNumberPasses(string text) => GermanClockTimes(GermanNumberStyle(text));

    private static List<GermanWord> GermanWords(string text)
    {
        var words = new List<GermanWord>();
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
            while (start < end && GermanOpening.Contains(text[start]))
            {
                start++;
            }

            while (end > start && GermanClosing.Contains(text[end - 1]))
            {
                end--;
            }

            var core = text[start..end];
            words.Add(new GermanWord(text[from..at], from, start, core, GermanFold(core), SameLineAfter: true));
        }

        return words;
    }

    private static string GermanFold(string word) => word.ToLowerInvariant().Normalize(NormalizationForm.FormC);

    private static string ReplaceRanges(string text, List<(int Start, int End, string Written)> edits)
    {
        for (var index = edits.Count - 1; index >= 0; index--)
        {
            var (start, end, written) = edits[index];
            text = string.Concat(text.AsSpan(0, start), written, text.AsSpan(end));
        }

        return text;
    }

    // "48 Prozent" to "48%", and "10.115 Berlin" after a street address to "10115 Berlin".
    private static string GermanNumberStyle(string text)
    {
        var words = GermanWords(text);
        var edits = new List<(int, int, string)>();
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            if (index + 1 < words.Count && word.SameLineAfter && !word.Trails && !words[index + 1].Leads &&
                words[index + 1].Folded == "prozent" && GermanWrittenNumber().IsMatch(word.Core))
            {
                edits.Add((word.Start, words[index + 1].End, word.Core + "%"));
                index++;
            }
            else if (IsGermanPostcode(words, index))
            {
                edits.Add((word.Start, word.End, word.Core.Replace(".", string.Empty, StringComparison.Ordinal)));
            }
        }

        return ReplaceRanges(text, edits);
    }

    private static bool IsGermanPostcode(List<GermanWord> words, int index)
    {
        var word = words[index];
        // No place has a round thousand as its code, so "25.000" is a count.
        if (word.Leads || !GermanDottedPostcode().IsMatch(word.Core) || word.Core.EndsWith("000", StringComparison.Ordinal) ||
            index == 0 || index + 1 >= words.Count || !word.SameLineAfter || !words[index - 1].SameLineAfter)
        {
            return false;
        }

        // A place name follows.
        var place = words[index + 1];
        if (place.Core.Length == 0 || !char.IsUpper(place.Core[0]) ||
            GermanUnitWords.Contains(place.Folded) || GermanCountedWords.Contains(place.Folded))
        {
            return false;
        }

        if (words[index - 1].Folded is "postleitzahl" or "plz")
        {
            return true;
        }

        // Otherwise a street name and a house number stand directly before it, and the place name ends the sentence or
        // the line: "12.400 Anmeldungen, ... liegen vor" is a count. A full stop after the house number ends the
        // sentence, so only a comma may follow it.
        if (place.SameLineAfter && index + 2 < words.Count &&
            place.Chunk.AsSpan(place.End - place.ChunkStart).IndexOfAny('.', '!', '?') < 0)
        {
            return false;
        }

        var house = words[index - 1].Core;
        return index >= 2 && words[index - 2].SameLineAfter && GermanHouseNumber().IsMatch(house) &&
            !GermanYear().IsMatch(house) && words[index - 1].Chunk.AsSpan(words[index - 1].End - words[index - 1].ChunkStart) is "" or "," &&
            GermanStreetEndings.Any(ending => words[index - 2].Folded.EndsWith(ending, StringComparison.Ordinal));
    }

    // "um halb sieben" to "um 6:30". Only the spoken time is replaced.
    private static string GermanClockTimes(string text)
    {
        var words = GermanWords(text);
        var edits = new List<(int, int, string)>();
        var index = 0;
        while (index < words.Count)
        {
            var used = GermanClockAt(words, index, out var edit);
            if (edit is { } found)
            {
                edits.Add(found);
            }

            index += Math.Max(used, 1);
        }

        return ReplaceRanges(text, edits);
    }

    // The number of words read as a time phrase at `first`, written or not.
    private static int GermanClockAt(List<GermanWord> words, int first, out (int, int, string)? edit)
    {
        edit = null;
        // An engine may glue the little word to the first word of the time: "bishalb sechs".
        foreach (var template in GermanClockTemplates)
        {
            if (template.MinuteSign != 0 || GluedAnchorLength(words[first], template.Tokens[0]) is not { } glued)
            {
                continue;
            }

            var width = template.Tokens.Length + 1;
            if (SaidTogether(words, first, width) && Says(words, first + 1, template.Tokens.AsSpan(1)) &&
                GermanHour(words[first + width - 1]) is { } hour)
            {
                edit = GermanClockEdit(words, first, first + width - 1, template, hour, template.Minute, glued);
                return width;
            }
        }

        foreach (var template in GermanClockTemplates)
        {
            var slot = template.MinuteSign == 0 ? 0 : 1;
            var width = slot + template.Tokens.Length + 1;
            if (!SaidTogether(words, first, width) || !Says(words, first + slot, template.Tokens) ||
                GermanHour(words[first + width - 1]) is not { } hour)
            {
                continue;
            }

            var minute = template.Minute;
            if (slot == 1)
            {
                if (GermanMinute(words[first]) is not { } spoken || spoken < 1 || spoken > template.LastMinute)
                {
                    continue;
                }

                // "Fünf vor zwölf" also means "almost too late", so it stays in words: stricter than macOS.
                if (spoken == 5 && hour == 12 && template.Tokens is ["vor"])
                {
                    return width;
                }

                minute += template.MinuteSign * spoken;
            }

            edit = GermanClockEdit(words, first, first + width - 1, template, hour, minute, gluedAnchor: 0);
            return width;
        }

        return 0;
    }

    private static (int, int, string)? GermanClockEdit(
        List<GermanWord> words, int first, int hourAt, GermanClockTemplate template, int hour, int minute, int gluedAnchor)
    {
        var anchored = gluedAnchor > 0 ||
            (first > 0 && !words[first].Leads && !words[first - 1].Trails && words[first - 1].SameLineAfter &&
             GermanClockAnchors.Contains(words[first - 1].Folded));
        if (!anchored || hour < template.FirstHour || hour > template.LastHour ||
            NumberGoesOn(words, hourAt) || UnitFollows(words, hourAt) ||
            (template.MinuteSign != 0 && NounFollows(words, hourAt)))
        {
            return null;
        }

        var space = gluedAnchor > 0 ? " " : string.Empty;
        return (words[first].Start + gluedAnchor, words[hourAt].End, $"{space}{hour + template.HourOffset}:{minute:00}");
    }

    private static int? GluedAnchorLength(GermanWord word, string token)
    {
        if (word.Leads || word.Core.Length > token.Length + 8 || !word.Folded.EndsWith(token, StringComparison.Ordinal))
        {
            return null;
        }

        for (var length = 1; length < word.Core.Length; length++)
        {
            if (!char.IsLowSurrogate(word.Core[length]) &&
                GermanClockAnchors.Contains(GermanFold(word.Core[..length])) &&
                GermanFold(word.Core[length..]) == token)
            {
                return length;
            }
        }

        return null;
    }

    // Words said in one go: one line, and punctuation only at the two ends.
    private static bool SaidTogether(List<GermanWord> words, int first, int width)
    {
        if (first + width > words.Count)
        {
            return false;
        }

        for (var offset = 0; offset < width; offset++)
        {
            var word = words[first + offset];
            if (word.Core.Length == 0 || (offset > 0 && word.Leads) ||
                (offset < width - 1 && (word.Trails || !word.SameLineAfter)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Says(List<GermanWord> words, int at, ReadOnlySpan<string> tokens)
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

    private static int? SmallNumber(string core) =>
        core.Length is 1 or 2 && core.All(char.IsAsciiDigit) ? int.Parse(core, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static int? GermanHour(GermanWord word) =>
        (SmallNumber(word.Core) ?? (GermanStandaloneWords.TryGetValue(word.Folded, out var value) ? value : null))
            is { } hour and >= 1 and <= 12 ? hour : null;

    private static int? GermanMinute(GermanWord word) => SmallNumber(word.Core) ?? GermanCardinal(word.Folded);

    // A number from 0 to 99 written as one word: "sieben", "fünfundzwanzig".
    private static int? GermanCardinal(string word)
    {
        if (GermanStandaloneWords.TryGetValue(word, out var value))
        {
            return value;
        }

        foreach (var (tens, tensValue) in GermanTens)
        {
            if (word.EndsWith(GermanNumberJoint + tens, StringComparison.Ordinal) &&
                GermanCompoundUnits.TryGetValue(word[..^(GermanNumberJoint.Length + tens.Length)], out var unit))
            {
                return tensValue + unit;
            }
        }

        return null;
    }

    private static bool IsGermanOrdinal(string word) =>
        GermanOrdinalEndings.Any(ending =>
        {
            if (!word.EndsWith(ending, StringComparison.Ordinal))
            {
                return false;
            }

            var stem = word[..^ending.Length];
            return GermanIrregularOrdinals.Contains(stem) ||
                (stem.EndsWith(GermanOrdinalSuffixFromTwenty, StringComparison.Ordinal) &&
                 GermanCardinal(stem[..^GermanOrdinalSuffixFromTwenty.Length]) >= 20) ||
                (stem.EndsWith(GermanOrdinalSuffix, StringComparison.Ordinal) &&
                 GermanCardinal(stem[..^GermanOrdinalSuffix.Length]) is >= 9 and < 20);
        });

    // The next word after the hour, past lone punctuation and "Uhr", and whether it is on the same line.
    private static (int At, bool SameLine)? AfterTheHour(List<GermanWord> words, int hourAt)
    {
        var sameLine = words[hourAt].SameLineAfter;
        for (var at = hourAt + 1; at < words.Count; at++)
        {
            if (!words[at].Chunk.All(char.IsPunctuation) && words[at].Folded != "uhr")
            {
                return (at, sameLine);
            }

            sameLine &= words[at].SameLineAfter;
        }

        return null;
    }

    // "um halb sieben und zwanzig" is one longer number, not a time followed by a word.
    private static bool NumberGoesOn(List<GermanWord> words, int hourAt)
    {
        if (AfterTheHour(words, hourAt) is not { At: var at })
        {
            return false;
        }

        if (words[at].Chunk.Any(char.IsDigit))
        {
            return true;
        }

        var next = words[at].Folded;
        // "um 5 nach 3 bis 4 Runden" and "bis zu vier" count something.
        if (next is "bis" or "oder" && NumberNearby(words, at + 1))
        {
            return true;
        }

        // "ein" and "eine" are also the article: alone they count nothing.
        if (GermanArticleForms.Contains(next))
        {
            for (var width = Math.Min(3, words.Count - at); width >= 2; width--)
            {
                var joined = string.Concat(words.Skip(at).Take(width).Select(word => word.Folded));
                if (SaidTogether(words, at, width) && (GermanCardinal(joined) is not null || IsGermanOrdinal(joined)))
                {
                    return true;
                }
            }

            return at + 1 < words.Count && words[at + 1].Folded == GermanNumberJoint;
        }

        return next == GermanNumberJoint || GermanCardinal(next) is not null || GermanCompoundUnits.ContainsKey(next) ||
            IsGermanOrdinal(next) ||
            (next.EndsWith(GermanNumberJoint, StringComparison.Ordinal) &&
             GermanCompoundUnits.ContainsKey(next[..^GermanNumberJoint.Length]));
    }

    // A number among the next three words, unless they open another clock time ("bis viertel vor vier").
    private static bool NumberNearby(List<GermanWord> words, int from)
    {
        for (var at = from; at < Math.Min(from + 3, words.Count); at++)
        {
            var word = words[at];
            if (word.Folded is "halb" or "viertel")
            {
                return false;
            }

            if (word.Chunk.Any(char.IsDigit) || GermanCardinal(word.Folded) is not null)
            {
                return true;
            }

            if (word.Trails)
            {
                return false;
            }
        }

        return false;
    }

    private static bool UnitFollows(List<GermanWord> words, int hourAt) =>
        AfterTheHour(words, hourAt) is { At: var at, SameLine: true } && GermanUnitWords.Contains(words[at].Folded);

    // "um 5 nach 3 Treffern" counts something: German writes nouns with a capital.
    private static bool NounFollows(List<GermanWord> words, int hourAt)
    {
        for (var at = hourAt; at + 1 < words.Count; at++)
        {
            var next = words[at + 1];
            if (words[at].Trails || !words[at].SameLineAfter || next.Leads || next.Core.Length == 0)
            {
                return false;
            }

            if (char.IsUpper(next.Core[0]))
            {
                return next.Folded != "uhr";
            }

            if (!char.IsLower(next.Core[0]) || !next.Folded.EndsWith("en", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return false;
    }
}
