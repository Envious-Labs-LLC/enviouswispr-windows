using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

// German clock times, percent and postcodes: the macOS LanguageNumberStylePass and the German table of its clock
// pass (#1677 there, #735 here). Every pass matches whole words, so none can reach into an address or into a number
// that is already written. A time left in words costs little; a changed ordinary sentence costs much.
public static partial class InverseTextNormalizer
{
    // Built on use: a stored one could be filled before the word tables of another file are.
    private static HalfClock GermanClock => new(
        // A time is written only right after one of these.
        Anchors: [["um"], ["gegen"], ["bis"], ["ab"], ["für"]],
        Marker: "uhr",
        Separator: ":",
        // Longest first. Hours that would need a choice between noon and midnight are left out.
        Templates:
        [
            new(["nach", "halb"], -1, 30, 2, 12, 1, 14),
            new(["vor", "halb"], -1, 30, 2, 12, -1, 14),
            new(["viertel", "nach"], 0, 15, 1, 11),
            new(["viertel", "vor"], -1, 45, 2, 12),
            new(["halb"], -1, 30, 2, 12),
            new(["nach"], 0, 0, 1, 11, 1, 29),
            new(["vor"], -1, 60, 2, 12, -1, 29),
        ],
        Cardinal: GermanCardinal,
        IsOrdinal: IsGermanOrdinal,
        IsCompoundHead: word => GermanCompoundUnits.ContainsKey(word) ||
            (word.EndsWith(GermanNumberJoint, StringComparison.Ordinal) &&
             GermanCompoundUnits.ContainsKey(word[..^GermanNumberJoint.Length])),
        Articles: GermanArticleForms,
        Joint: GermanNumberJoint,
        RangeWords: ["bis", "oder"],
        ClockOpeners: ["halb", "viertel"],
        NounGate: true,
        KeepFiveToTwelve: true);

    private static readonly HashSet<string> GermanStreetEndings = new(
    [
        "straße", "strasse", "str", "weg", "platz", "allee", "gasse", "ring", "damm", "ufer", "markt", "chaussee",
        "pfad", "steig", "stieg", "hof", "berg", "park", "brücke", "kai", "promenade", "zeile", "graben", "winkel",
        "feld", "garten", "tor", "anger", "weiler",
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

    private static string GermanNumberPasses(string text) => HalfClockTimes(GermanNumberStyle(text), GermanClock);

    // "48 Prozent" to "48%", and "10.115 Berlin" after a street address to "10115 Berlin".
    private static string GermanNumberStyle(string text)
    {
        var words = ClockWords(text);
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

    private static bool IsGermanPostcode(List<ClockWord> words, int index)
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
            ClockUnitWords.Contains(place.Folded) || GermanCountedWords.Contains(place.Folded))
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
}
