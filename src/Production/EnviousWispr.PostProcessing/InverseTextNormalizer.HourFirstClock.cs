namespace EnviousWispr.PostProcessing;

// French, Spanish, Italian and Portuguese say the hour first ("a las siete y media"): the macOS
// LanguageHourFirstClockPass. Stricter here in one way: the half and the quarter are also amounts ("a las dos y
// media naranja"), so a time is written only when it ends the phrase or a word that follows a time comes next.
// Ref #735.
public static partial class InverseTextNormalizer
{
    private sealed record HourFirstClock(
        string Separator, string[][] HourAnchors, string[] GluedAnchors, Dictionary<string, int> Hours,
        string[] HourMarkers, string[] Noon, string[] Midnight, string[][] NoonAnchors, string Connector,
        (string[] Words, int Minutes)[] Fractions, string Minus, (string[] Words, int Minutes)[] MinusFractions,
        string? BeforeWord, string[] BeforeArticles, bool ArticleBeforeTime, string[][] MinuteFirstAnchors);

    // MayFollow: words that may stand after a written time. OfWords count only before a time of day ("de la tarde").
    // Joining words ("y") count unless a number comes next.
    private sealed record TimeFollowers(
        HashSet<string> MayFollow, string[] OfWords, string[] TimesOfDay, string[] Joining, string AdverbEnding,
        string[] MeansOfTravel);

    private static TimeFollowers Followers(
        string mayFollow, string ofWords, string timesOfDay, string joining, string adverbEnding, string travel = "") =>
        new(new(mayFollow.Split(' '), StringComparer.Ordinal), ofWords.Split(' '), timesOfDay.Split(' '),
            joining.Split(' '), adverbEnding, travel.Split(' '));

    private static readonly Dictionary<string, TimeFollowers> TimeFollowersByLanguage = new(StringComparer.Ordinal)
    {
        ["es"] = Followers(
            "en y e o u para pero con sin que hasta desde antes después hoy mañana ayer esta este el la los las no ya " +
            "si porque nos os me te se le les lo como cuando donde por ante frente junto delante detrás lunes martes " +
            "miércoles jueves viernes sábado domingo todos todas cada salvo excepto entre durante mientras pues " +
            "aunque también siempre",
            "de", "tarde mañana noche madrugada hoy", "y e o u", "mente"),
        ["fr"] = Followers(
            "et ou pour mais avec sans devant derrière chez dans au aux sur sous près demain hier aujourd'hui ce cet " +
            "cette le la les on nous vous je tu il elle ils elles si quand parce comme donc puis environ précises " +
            "pile tapantes à en lundi mardi mercredi jeudi vendredi samedi dimanche tous toutes chaque sauf depuis " +
            "après avant pendant puisque lorsque car s'il aussi alors sinon",
            "de du", "l'après-midi matin matinée soir soirée nuit journée midi", "et ou", "ment",
            "pied vélo cheval moto voiture train avion bus métro bateau transport transports tram tramway rer ter " +
            "tgv taxi ferry navette trottinette scooter car autobus nord sud est ouest large"),
        ["it"] = Followers(
            "e o in con per ma che a al alla da dal dalla sul sulla su domani ieri oggi stasera stamattina il lo la i " +
            "gli le noi voi io tu lui lei ci vi mi ti si non se perché quando come davanti dietro vicino presso circa " +
            "precise puntuali dopo prima lunedì martedì mercoledì giovedì venerdì sabato domenica tutti tutte ogni " +
            "tranne eccetto salvo durante mentre senza più questo questa nel nella nei anche sempre già",
            "di del della", "sera serata notte mattina mattino pomeriggio giorno", "e o", "mente"),
        ["pt"] = Followers(
            "e ou em no na nos nas com sem para mas que por pelo pela amanhã hoje ontem este esta o a os as eu tu ele " +
            "ela nós me te se não quando porque como perto junto frente atrás diante cerca aproximadamente sábado " +
            "domingo segunda-feira terça-feira quarta-feira quinta-feira sexta-feira todos todas cada exceto salvo " +
            "durante enquanto já ainda também sempre mesmo antes depois ao à aos às desta deste nesta neste pois",
            "de da do", "manhã tarde noite madrugada hoje", "e ou", "mente"),
    };

    private readonly record struct SpokenHour(int First, int Start, int Next, int Value, bool Noon, bool Midnight);

    private static string HourFirstClockTimes(string text, string language)
    {
        var clock = HourFirstClocks[language];
        var words = ClockWords(text);
        var edits = new List<(int, int, string)>();
        var index = 0;
        while (index < words.Count)
        {
            var next = MinuteFirstTime(clock, language, words, index, text, edits) ??
                HourFirstTime(clock, language, words, index, edits);
            index = next ?? index + 1;
        }

        return ReplaceRanges(text, edits);
    }

    private static SpokenHour? HourAt(HourFirstClock clock, List<ClockWord> words, int index, string[][] anchors)
    {
        var word = words[index];
        var needsMarker = clock.HourMarkers.Length > 0;
        foreach (var glued in clock.GluedAnchors)
        {
            if (!word.Leads && !needsMarker && word.Folded.StartsWith(glued, StringComparison.Ordinal))
            {
                var rest = word.Folded[glued.Length..];
                if ((clock.Hours.TryGetValue(rest, out var said) ? said : SmallNumber(rest)) is { } hour and >= 1 and <= 23)
                {
                    return new(index, word.Start + glued.Length, index + 1, hour, false, false);
                }
            }
        }

        var noon = clock.Noon.Contains(word.Folded);
        if (noon || clock.Midnight.Contains(word.Folded))
        {
            return Anchored(words, index, clock.NoonAnchors)
                ? new(index, word.Start, index + 1, noon ? 12 : 0, noon, !noon)
                : null;
        }

        if (!Anchored(words, index, anchors))
        {
            return null;
        }

        var marked = index + 1 < words.Count && SaidTogether(words, index, 2, lastMayClose: false) &&
            clock.HourMarkers.Contains(words[index + 1].Folded);
        if (clock.Hours.TryGetValue(word.Folded, out var spelled))
        {
            return !needsMarker ? new(index, word.Start, index + 1, spelled, false, false)
                : marked ? new(index, word.Start, index + 2, spelled, false, false)
                : null;
        }

        // "8h" carries its own marker.
        var written = needsMarker && word.Folded.EndsWith('h');
        if (SmallNumber(written ? word.Folded[..^1] : word.Folded) is not ({ } digits and >= 1 and <= 23))
        {
            return null;
        }

        return !needsMarker || written ? new(index, word.Start, index + 1, digits, false, false)
            : marked ? new(index, word.Start, index + 2, digits, false, false)
            : null;
    }

    // The words of one of the fractions at `at`, with its minutes and width.
    private static (int Minutes, int Width)? FractionAt(
        List<ClockWord> words, int at, (string[] Words, int Minutes)[] fractions, bool lastMayClose)
    {
        foreach (var (said, minutes) in fractions.OrderByDescending(fraction => fraction.Words.Length))
        {
            if (SaidTogether(words, at, said.Length, lastMayClose) && Says(words, at, said))
            {
                return (minutes, said.Length);
            }
        }

        return null;
    }

    // "las siete y media", "8h moins le quart". Returns where reading goes on, or null when no time starts here.
    private static int? HourFirstTime(
        HourFirstClock clock, string language, List<ClockWord> words, int index, List<(int, int, string)> edits)
    {
        if (HourAt(clock, words, index, clock.HourAnchors) is not { } hour || hour.Next >= words.Count ||
            !SaidTogether(words, hour.First, hour.Next - hour.First + 1, lastMayClose: false) ||
            // Spanish "la" goes with one o'clock only: "es la seis y media" is a table, not a time.
            (hour.First > 0 && words[hour.First - 1].Folded == "la" && hour.Value != 1))
        {
            return null;
        }

        var joint = words[hour.Next].Folded;
        var tail = hour.Next + 1;
        if (tail >= words.Count || words[tail].Leads || !words[hour.Next].SameLineAfter ||
            (joint != clock.Connector && joint != clock.Minus))
        {
            return null;
        }

        var to = joint == clock.Minus;
        var fraction = FractionAt(words, tail, to ? clock.MinusFractions : clock.Fractions, lastMayClose: true);
        if (fraction is null && to && words[tail].Core.Length > 0 && SmallNumber(words[tail].Folded) is { } digits and >= 1 and <= 30)
        {
            fraction = (digits, 1);
        }

        if (fraction is not { } found)
        {
            return null;
        }

        var last = tail + found.Width - 1;
        WriteTime(clock, language, words, hour, to ? 60 - found.Minutes : found.Minutes, to, hour.Start, last, string.Empty, edits);
        return last + 1;
    }

    // Spanish and Portuguese may say the minutes first: "a un cuarto para las ocho".
    private static int? MinuteFirstTime(
        HourFirstClock clock, string language, List<ClockWord> words, int index, string text,
        List<(int, int, string)> edits)
    {
        if (clock.BeforeWord is not { } before || !Anchored(words, index, clock.MinuteFirstAnchors))
        {
            return null;
        }

        var fraction = FractionAt(words, index, clock.MinusFractions, lastMayClose: false) ??
            (SmallNumber(words[index].Folded) is { } digits and >= 1 and <= 30 ? (digits, 1) : null);
        if (fraction is not { } found)
        {
            return null;
        }

        var at = index + found.Width;
        if (at + 2 >= words.Count || !SaidTogether(words, index, at - index + 2, lastMayClose: false) ||
            words[at].Folded != before || !clock.BeforeArticles.Contains(words[at + 1].Folded) ||
            HourAt(clock, words, at + 2, [[words[at + 1].Folded]]) is not { } hour ||
            hour.First != at + 2 || hour.Next != hour.First + 1)
        {
            return null;
        }

        var article = words[at + 1];
        var prefix = clock.ArticleBeforeTime ? text[article.Start..article.End] + " " : string.Empty;
        WriteTime(clock, language, words, hour, 60 - found.Minutes, to: true, words[index].Start, hour.First, prefix, edits);
        return hour.First + 1;
    }

    private static void WriteTime(
        HourFirstClock clock, string language, List<ClockWord> words, SpokenHour hour, int minutes, bool to, int start,
        int last, string prefix, List<(int, int, string)> edits)
    {
        var word = words[last];
        if (!word.Trails && word.SameLineAfter && last + 1 < words.Count &&
            !MayFollowTime(clock, TimeFollowersByLanguage[language], words, last + 1))
        {
            return;
        }

        var written = hour.Value;
        if (to)
        {
            // "One o'clock minus a quarter" needs a choice between noon and midnight, so it stays.
            if (!hour.Noon && !hour.Midnight && hour.Value <= 1)
            {
                return;
            }

            written = hour.Noon ? 11 : hour.Midnight ? 23 : hour.Value - 1;
        }

        edits.Add((start, word.End, $"{prefix}{written}{clock.Separator}{minutes:00}"));
    }

    private static bool StartsAnHour(HourFirstClock clock, List<ClockWord> words, int at) =>
        clock.HourAnchors.Any(anchor => at + anchor.Length < words.Count && Says(words, at, anchor) &&
            HourAt(clock, words, at + anchor.Length, clock.HourAnchors) is not null);

    private static bool IsAdverb(TimeFollowers followers, string word) =>
        word.Length >= 8 && word.EndsWith(followers.AdverbEnding, StringComparison.Ordinal);

    private static bool MayFollowTime(HourFirstClock clock, TimeFollowers followers, List<ClockWord> words, int at)
    {
        var next = words[at];
        if (next.Leads || (next.Chunk.All(char.IsPunctuation) && next.Chunk != "%"))
        {
            return true;
        }

        // "de la tarde", "du matin".
        if (followers.OfWords.Contains(next.Folded))
        {
            return words.Skip(at + 1).Take(2).Any(word => followers.TimesOfDay.Contains(word.Folded));
        }

        // "de las ocho y media a las nueve": a second time is a follower too.
        if (StartsAnHour(clock, words, at))
        {
            return true;
        }

        if (!followers.MayFollow.Contains(next.Folded) && !IsAdverb(followers, next.Folded))
        {
            return false;
        }

        if (at + 1 >= words.Count)
        {
            return true;
        }

        var after = words[at + 1];
        // "y cinco" goes on counting; "en voiture" says how far something is.
        return !(followers.Joining.Contains(next.Folded) &&
                 (after.Chunk.Any(char.IsDigit) || clock.Hours.ContainsKey(after.Folded))) &&
            !(next.Folded is "à" or "en" or "au" && followers.MeansOfTravel.Contains(after.Folded));
    }
}
