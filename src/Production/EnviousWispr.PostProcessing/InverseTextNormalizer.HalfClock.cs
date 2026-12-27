namespace EnviousWispr.PostProcessing;

// German and Dutch count to the half hour ("halb sieben", "half acht"): the macOS LanguageClockIdiomPass, one rule
// set per language. A time left in words costs little; a changed ordinary sentence costs much. Ref #735.
public static partial class InverseTextNormalizer
{
    // Tokens come before the hour; a spoken minute comes before them when MinuteSign is not 0.
    private sealed record ClockTemplate(
        string[] Tokens, int HourOffset, int Minute, int FirstHour, int LastHour, int MinuteSign = 0, int LastMinute = 0);

    private sealed record HalfClock(
        string[][] Anchors, string Marker, string Separator, ClockTemplate[] Templates, Func<string, int?> Cardinal,
        Func<string, bool> IsOrdinal, Func<string, bool> IsCompoundHead, string[] Articles, string? Joint,
        string[] RangeWords, string[] ClockOpeners, bool NounGate, bool KeepFiveToTwelve,
        // Where set, a time with spoken minutes ends the phrase or one of these comes next: stricter than macOS.
        HashSet<string>? AfterMinutes = null);

    // Built on use: a stored one could be filled before the word tables of another file are.
    private static HalfClock DutchClock => new(
        DutchClockAnchors, DutchClockMarker, DutchClockSeparator, DutchClockTemplates, DutchCardinal,
        IsOrdinal: _ => false,
        IsCompoundHead: word => DutchCompoundUnits.ContainsKey(word),
        DutchArticleForms, Joint: null, RangeWords: ["tot", "of"], ClockOpeners: ["half", "kwart"],
        NounGate: false, KeepFiveToTwelve: false,
        // "om twee voor drie personen te koken" counts people. German sees that by the noun's capital.
        AfterMinutes: new(
            ("en of maar dus want omdat als dan dat die 's avonds morgens middags ochtends vanavond vanmiddag vanochtend " +
             "morgen vandaag bij in op aan naar met thuis precies ongeveer weer al nog ik we wij je jij hij zij ze u er " +
             "het de een maandag dinsdag woensdag donderdag vrijdag zaterdag zondag vanaf vanwege tot voor deze dit " +
             "elke iedere behalve tijdens na sinds recht weg nu").Split(' '),
            StringComparer.Ordinal));

    // A number from 0 to 99 written as one word: "zeven", "vijfentwintig".
    private static int? DutchCardinal(string word)
    {
        if (DutchStandaloneWords.TryGetValue(word, out var value))
        {
            return value;
        }

        foreach (var (tens, tensValue) in DutchTens)
        {
            if (word.EndsWith(tens, StringComparison.Ordinal) &&
                DutchCompoundUnits.TryGetValue(word[..^tens.Length], out var unit))
            {
                return tensValue + unit;
            }
        }

        return null;
    }

    // "um halb sieben" to "um 6:30". Only the spoken time is replaced.
    private static string HalfClockTimes(string text, HalfClock clock)
    {
        var words = ClockWords(text);
        var edits = new List<(int, int, string)>();
        var index = 0;
        while (index < words.Count)
        {
            var used = HalfClockAt(clock, words, index, out var edit);
            if (edit is { } found)
            {
                edits.Add(found);
            }

            index += Math.Max(used, 1);
        }

        return ReplaceRanges(text, edits);
    }

    // The number of words read as a time phrase at `first`, written or not.
    private static int HalfClockAt(HalfClock clock, List<ClockWord> words, int first, out (int, int, string)? edit)
    {
        edit = null;
        // An engine may glue the little word to the first word of the time: "bishalb sechs".
        foreach (var template in clock.Templates)
        {
            if (template.MinuteSign != 0 || GluedAnchorLength(clock, words[first], template.Tokens[0]) is not { } glued)
            {
                continue;
            }

            var width = template.Tokens.Length + 1;
            if (SaidTogether(words, first, width) && Says(words, first + 1, template.Tokens.AsSpan(1)) &&
                HalfClockHour(clock, words[first + width - 1]) is { } hour)
            {
                edit = HalfClockEdit(clock, words, first, first + width - 1, template, hour, template.Minute, glued);
                return width;
            }
        }

        foreach (var template in clock.Templates)
        {
            var slot = template.MinuteSign == 0 ? 0 : 1;
            var width = slot + template.Tokens.Length + 1;
            if (!SaidTogether(words, first, width) || !Says(words, first + slot, template.Tokens) ||
                HalfClockHour(clock, words[first + width - 1]) is not { } hour)
            {
                continue;
            }

            var minute = template.Minute;
            if (slot == 1)
            {
                if ((SmallNumber(words[first].Core) ?? clock.Cardinal(words[first].Folded)) is not { } spoken ||
                    spoken < 1 || spoken > template.LastMinute)
                {
                    continue;
                }

                // "Fünf vor zwölf" also means "almost too late", so it stays in words: stricter than macOS.
                if (clock.KeepFiveToTwelve && spoken == 5 && hour == 12 && template.Tokens is ["vor"])
                {
                    return width;
                }

                minute += template.MinuteSign * spoken;
            }

            edit = HalfClockEdit(clock, words, first, first + width - 1, template, hour, minute, gluedAnchor: 0);
            return width;
        }

        return 0;
    }

    private static int? HalfClockHour(HalfClock clock, ClockWord word) =>
        (SmallNumber(word.Core) ?? clock.Cardinal(word.Folded)) is { } hour and >= 1 and <= 12 ? hour : null;

    private static (int, int, string)? HalfClockEdit(
        HalfClock clock, List<ClockWord> words, int first, int hourAt, ClockTemplate template, int hour, int minute,
        int gluedAnchor)
    {
        if ((gluedAnchor == 0 && !Anchored(words, first, clock.Anchors)) ||
            hour < template.FirstHour || hour > template.LastHour ||
            // An hour that is also the article ("een") counts only at the end of the phrase.
            (clock.Articles.Contains(words[hourAt].Folded) && !EndsPhrase(clock, words, hourAt)) ||
            NumberGoesOn(clock, words, hourAt) || UnitFollows(clock, words, hourAt) ||
            (template.MinuteSign != 0 && CountFollows(clock, words, hourAt)))
        {
            return null;
        }

        var space = gluedAnchor > 0 ? " " : string.Empty;
        return (words[first].Start + gluedAnchor, words[hourAt].End,
            $"{space}{hour + template.HourOffset}{clock.Separator}{minute:00}");
    }

    private static bool EndsPhrase(HalfClock clock, List<ClockWord> words, int hourAt) =>
        hourAt + 1 >= words.Count || words[hourAt].Trails || !words[hourAt].SameLineAfter ||
        words[hourAt + 1].Folded == clock.Marker;

    private static int? GluedAnchorLength(HalfClock clock, ClockWord word, string token)
    {
        if (word.Leads || word.Core.Length > token.Length + 8 || !word.Folded.EndsWith(token, StringComparison.Ordinal))
        {
            return null;
        }

        for (var length = 1; length < word.Core.Length; length++)
        {
            if (!char.IsLowSurrogate(word.Core[length]) && ClockFold(word.Core[length..]) == token &&
                clock.Anchors.Any(anchor => anchor.Length == 1 && anchor[0] == ClockFold(word.Core[..length])))
            {
                return length;
            }
        }

        return null;
    }

    // The next word after the hour, past lone punctuation and the clock word, and whether it is on the same line.
    private static (int At, bool SameLine)? AfterTheHour(HalfClock clock, List<ClockWord> words, int hourAt)
    {
        var sameLine = words[hourAt].SameLineAfter;
        for (var at = hourAt + 1; at < words.Count; at++)
        {
            if (!words[at].Chunk.All(char.IsPunctuation) && words[at].Folded != clock.Marker)
            {
                return (at, sameLine);
            }

            sameLine &= words[at].SameLineAfter;
        }

        return null;
    }

    // "um halb sieben und zwanzig" is one longer number, not a time followed by a word.
    private static bool NumberGoesOn(HalfClock clock, List<ClockWord> words, int hourAt)
    {
        if (AfterTheHour(clock, words, hourAt) is not { At: var at })
        {
            return false;
        }

        if (words[at].Chunk.Any(char.IsDigit))
        {
            return true;
        }

        var next = words[at].Folded;
        // "um 5 nach 3 bis 4 Runden" and "bis zu vier" count something.
        if (clock.RangeWords.Contains(next) && NumberNearby(clock, words, at + 1))
        {
            return true;
        }

        // The article ("ein", "een") alone counts nothing.
        if (clock.Articles.Contains(next))
        {
            for (var width = Math.Min(3, words.Count - at); width >= 2; width--)
            {
                var joined = string.Concat(words.Skip(at).Take(width).Select(word => word.Folded));
                if (SaidTogether(words, at, width) && (clock.Cardinal(joined) is not null || clock.IsOrdinal(joined)))
                {
                    return true;
                }
            }

            return at + 1 < words.Count && words[at + 1].Folded == clock.Joint;
        }

        return next == clock.Joint || clock.Cardinal(next) is not null || clock.IsCompoundHead(next) ||
            clock.IsOrdinal(next);
    }

    // A number among the next three words, unless they open another clock time ("bis viertel vor vier").
    private static bool NumberNearby(HalfClock clock, List<ClockWord> words, int from)
    {
        for (var at = from; at < Math.Min(from + 3, words.Count); at++)
        {
            var word = words[at];
            if (clock.ClockOpeners.Contains(word.Folded) || StartsWithMinutes(clock, words, at))
            {
                return false;
            }

            if (word.Chunk.Any(char.IsDigit) || clock.Cardinal(word.Folded) is not null)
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

    // "tot tien voor acht" is a second time, not a count of ten.
    private static bool StartsWithMinutes(HalfClock clock, List<ClockWord> words, int at) =>
        (SmallNumber(words[at].Core) ?? clock.Cardinal(words[at].Folded)) is { } minute and >= 1 &&
        clock.Templates.Any(template => minute <= template.LastMinute &&
            SaidTogether(words, at, template.Tokens.Length + 2) && Says(words, at + 1, template.Tokens) &&
            HalfClockHour(clock, words[at + 1 + template.Tokens.Length]) is not null);

    private static bool UnitFollows(HalfClock clock, List<ClockWord> words, int hourAt) =>
        AfterTheHour(clock, words, hourAt) is { At: var at, SameLine: true } && ClockUnitWords.Contains(words[at].Folded);

    // After a time with spoken minutes: is something being counted?
    private static bool CountFollows(HalfClock clock, List<ClockWord> words, int hourAt)
    {
        if (clock.NounGate)
        {
            return NounFollows(clock, words, hourAt);
        }

        var next = hourAt + 1;
        return clock.AfterMinutes is { } follow && !words[hourAt].Trails && words[hourAt].SameLineAfter &&
            next < words.Count && !words[next].Leads && !words[next].Chunk.All(char.IsPunctuation) &&
            words[next].Folded != clock.Marker && !follow.Contains(words[next].Folded);
    }

    // "um 5 nach 3 Treffern" counts something: German writes nouns with a capital.
    private static bool NounFollows(HalfClock clock, List<ClockWord> words, int hourAt)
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
                return next.Folded != clock.Marker;
            }

            if (!char.IsLower(next.Core[0]) || !next.Folded.EndsWith("en", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return false;
    }
}
