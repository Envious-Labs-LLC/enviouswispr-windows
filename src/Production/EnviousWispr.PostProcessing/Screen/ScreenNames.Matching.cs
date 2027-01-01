namespace EnviousWispr.PostProcessing.Screen;

/// <summary>Which visible name the spoken words are, and what the name check is asked about.</summary>
internal sealed partial class ScreenNames
{
    // The name check is asked about a visible name that sounds at least this much like the heard one. Below it the two
    // are mostly two people.
    private const double WorthAsking = 0.65;

    // The same for a dictionary word, and for a name of two words.
    private const double WorthAskingForLabel = 0.75;
    private const double WorthAskingForPair = 0.8;

    // The most questions for one text.
    private const int MostQuestions = 16;

    // How sure the check must be about a name with the same sound, and with another sound.
    private const double SureForSameSound = 0.7932;
    private const double SureForOtherSound = 0.9734;

    // How sure it must be when a second sign says yes: the other half of the full name was said ("North Mutual" for
    // "Northe Mutual"), or several words together sound like the name ("Zed if I" for "Zedify").
    private const double SureWithSecondSign = 0.5453;

    // How sure it must be about a receiver of the mail that was heard in pieces ("Zek Shaw" for Zeqja).
    private const double SureForReceiverInPieces = 0.95;
    private const double AlikeForReceiverInPieces = 0.8;

    // How sure it must be about a receiver of the mail when a title stands before an unknown word: "Miss Zexua".
    private const double SureForReceiverAfterTitle = 0.8;

    // One half of a full name was said right. The other half sounds at least this much like the visible one.
    private const double AlikeBesideOtherHalf = 0.8;

    // Each half of a full name sounds at least this much like the visible half.
    private const double AlikeForHalf = 0.7;

    // The two halves together: a weak half needs a nearly perfect other one.
    private const double AlikeForBothHalves = 1.7;

    // Another visible full name this near to the best one fits too, so neither is taken.
    private const double MarginForFullName = 0.1;

    // The same for one name.
    private const double MarginForName = 0.08;

    // How much a word that the dictionary knows must sound like a visible name: it was probably said.
    private const double AlikeForKnownWord = 0.94;

    // The same when the other half of the full name was said next to it.
    private const double AlikeForKnownWordInFullName = 0.91;

    // How much a word that no dictionary knows must sound like a visible name.
    private const double AlikeForUnknownWord = 0.82;

    // The same when the other half of the full name was said next to it: that half is the stronger sign.
    private const double AlikeForUnknownWordInFullName = 0.7;

    // The same for several words: they may be ordinary speech.
    private const double AlikeForUnknownWords = 0.88;

    // The same for a short visible name, which has few sounds to be sure about.
    private const double AlikeForShortName = 0.9;

    // The most letters of a short name.
    private const int ShortName = 4;

    /// <summary>A place that may be a visible name. Only a question: the name check decides.</summary>
    /// <param name="SureEnough">How sure the name check must be.</param>
    internal readonly record struct Likeness(ScreenSpan Span, string Shown, double Score, double SureEnough);

    /// <summary>
    /// Every place that sounds a little like a visible name, the best sound first. The kept places are never asked
    /// about, and a saved word only when it is one of the names: then the others count too, because two names that fit
    /// decide nothing.
    /// </summary>
    internal List<Likeness> Alike(string text, Saved saved, IReadOnlyList<ScreenSpan> kept)
    {
        var tokens = ScreenText.Pieces(text);
        var present = tokens.Select(token => token.Bare).ToHashSet(StringComparer.Ordinal);
        List<Name> forOneWord =
        [
            .. _names,
            .. _pairs.Where(pair => !text.Contains(pair.Shown, StringComparison.Ordinal)),
            .. _labels.Where(label => !present.Contains(label.Shown)),
        ];
        if (forOneWord.Count == 0)
        {
            return [];
        }

        var plain = tokens.Select(token => ScreenNameSound.Plain(token.Bare)).ToArray();
        var all = new List<Likeness>();
        for (var start = 0; start < tokens.Count; start++)
        {
            // "Hi Yosung" for Hyosung: the greeting is no piece of the name.
            var longest = Greetings.Contains(tokens[start].Text.ToLowerInvariant()) ? 1 : 3;
            for (var count = 1; count <= longest && start + count <= tokens.Count; count++)
            {
                // "Page 90, so": a yes for "Paige" replaces all these words, so a number is never one of them.
                if (tokens.Skip(start).Take(count - 1).Any(piece => piece.EndsPhrase) ||
                    plain.AsSpan(start, count).Contains(""))
                {
                    break;
                }

                var span = ScreenText.Span(tokens, start, start + count - 1);
                if (ScreenText.HoldsLineBreak(text, span))
                {
                    break;
                }

                if (kept.Any(place => place.Overlaps(span)) || (count == 1 && !CanBeName(tokens[start], plain[start])))
                {
                    continue;
                }

                var found = AlikeTo(count == 1 ? forOneWord : _names, tokens, start, count, plain, span);
                var said = string.Concat(plain.Skip(start).Take(count));
                if (found.Any(like => !saved.SoundsLike(said, like.Shown)))
                {
                    all.AddRange(found);
                }
            }
        }

        // Places of one name that overlap count once.
        var best = new List<Likeness>();
        foreach (var like in all.OrderByDescending(like => like.Score).ThenBy(like => like.Span.Start))
        {
            if (best.Any(seen => seen.Shown == like.Shown && seen.Span.Overlaps(like.Span)))
            {
                continue;
            }

            best.Add(like);
            if (best.Count == MostQuestions)
            {
                break;
            }
        }

        return best;
    }

    // The visible names that the words at this place sound a little like.
    private List<Likeness> AlikeTo(
        List<Name> names, List<ScreenText.Piece> tokens, int start, int count, string[] plain, ScreenSpan span)
    {
        var words = plain.AsSpan(start, count).ToArray();
        var said = string.Concat(words);
        if (said.Length < 2)
        {
            return [];
        }

        // "My new Hokas" are more than one HOKA, and "our standard rate" already holds "Standard".
        var near = names.Where(name =>
            name.IsNear(said) && said != name.Plain + "s" && (count == 1 || !words.Contains(name.Plain, StringComparer.Ordinal)))
            .ToList();
        if (near.Count == 0)
        {
            return [];
        }

        var heard = ScreenNameSound.Readings(said);
        // Two first names in a row are one name, cut in two: "Anna Lisa" for "Anneliese".
        var givenNames = words.Count(ScreenGivenNames.Contains);
        var isGivenName = givenNames > 0 && !(count == 2 && givenNames == 2);
        var isSpeech = IsOrdinarySpeech(tokens.GetRange(start, count));
        var found = new List<Likeness>();
        foreach (var name in near)
        {
            var score = name.Plain == said
                ? 1
                : ScreenNameSound.Similarity(heard, name.ReadingsFor(said), WorthAsking);
            var isSame = score >= SameSound;
            // A real first name with another sound is somebody else: "Daniela" is not "Danielle".
            if (score < WorthAsking || (!isSame && isGivenName))
            {
                continue;
            }

            // "The calendar bridge" is not "CalendarBridge", but "the torrent shell" may be "Torrentshell".
            if ((isSpeech && name.IsBrand && name.Plain == said) ||
                (name.Shown.Contains(' ') && score < WorthAskingForPair) ||
                (name.IsLabel && (score < WorthAskingForLabel || _words.IsOrdinary(said) ||
                                  !char.IsUpper(tokens[start].Text[0]))))
            {
                continue;
            }

            found.Add(new Likeness(span, name.Shown, score, SureEnough(name, score, tokens, start, count, said)));
        }

        return found;
    }

    // How sure the name check must be that the words at this place, which sound this much like the name, are it.
    private double SureEnough(Name name, double score, List<ScreenText.Piece> tokens, int start, int count, string said)
    {
        var isSame = score >= SameSound;
        if ((count > 1 && isSame) || IsBeside(name, tokens, start, count))
        {
            return SureWithSecondSign;
        }

        var limit = isSame ? SureForSameSound : SureForOtherSound;
        if (!_receivers.Contains(name.Plain))
        {
            return limit;
        }

        if (score >= AlikeForUnknownWord && !_words.IsKnownSpelling(char.ToUpperInvariant(said[0]) + said[1..]) &&
            OnlyTitleAllows(name, tokens, start, count) &&
            // "I miss Zexua" has no title.
            char.IsUpper(tokens[start - 1].Text[0]))
        {
            return Math.Min(limit, SureForReceiverAfterTitle);
        }

        if (count > 1 && score >= AlikeForReceiverInPieces &&
            // "to Kipolina": the first word is no piece of the name.
            !IsOrdinarySpeech([tokens[start]]))
        {
            return Math.Min(limit, SureForReceiverInPieces);
        }

        return limit;
    }

    // Can this one word be a name that was heard wrong? Not when the window shows this very word, and not when it is a
    // normal word in small letters.
    private bool CanBeName(ScreenText.Piece word, string plain) =>
        !(plain.Length > 2 && _visible.Contains(word.Bare.ToLowerInvariant())) && !IsOrdinarySpeech([word]);

    /// <summary>Does a dictionary have all these words? One it does not have was made up by the speech engine.</summary>
    internal bool IsKnownSpelling(string text) =>
        ScreenText.Pieces(text).All(piece => _words.IsKnownSpelling(piece.Bare));

    // Normal words in small letters.
    private bool IsOrdinarySpeech(List<ScreenText.Piece> said) =>
        said.All(piece => char.IsLower(piece.Text[0]) && _words.IsOrdinary(piece.Bare.ToLowerInvariant()));

    /// <summary>
    /// Every word that stands next to the right half of a visible full name and sounds like the other half: "Sean" in
    /// "Sean Hervey" for the visible "Shaun Hervey". When two visible people fit, or another saved word was said, the
    /// word stays.
    /// </summary>
    internal List<Change> OtherHalves(string text, Saved saved, IReadOnlyList<ScreenSpan> kept)
    {
        if (_fullNames.Count == 0)
        {
            return [];
        }

        var tokens = ScreenText.Pieces(text);
        var found = new List<(Change Change, bool IsOtherSaved)>();
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var (first, last) = (tokens[i], tokens[i + 1]);
            var said = (First: ScreenNameSound.Plain(first.Bare), Last: ScreenNameSound.Plain(last.Bare));
            if (text[first.End..last.Start] != " " || IsPossessive(first) ||
                said.First.Length < 2 || said.Last.Length < 2 ||
                !char.IsUpper(first.Bare[0]) || !char.IsUpper(last.Bare[0]) ||
                Greetings.Contains(first.Text.ToLowerInvariant()) || Titles.Contains(last.Text.ToLowerInvariant()) ||
                // This very name is visible.
                _fullNames.Any(name => name.First.Plain == said.First && name.Last.Plain == said.Last) ||
                _words.IsFamous(first.Bare, last.Bare) ||
                // "Can Reyes come?", "Will Dada come?": the capital that opens a sentence says nothing.
                (_words.IsOrdinary(first.Bare.ToLowerInvariant()) && MayOpenSentence(i, tokens, text)))
            {
                continue;
            }

            var both = tokens.GetRange(i, 2);
            var firsts = _fullNames.Where(name => name.Last.Plain == said.Last).Select(name => name.First).ToList();
            found.AddRange(OtherHalf(first, firsts, kept).Select(change => (change,
                saved.SoundsLike(first.Bare, change.Shown) || saved.IsSaid(both, $"{change.Shown} {last.Bare}"))));
            var lasts = _fullNames.Where(name => name.First.Plain == said.First).Select(name => name.Last).ToList();
            found.AddRange(OtherHalf(last, lasts, kept).Select(change => (change,
                saved.SoundsLike(last.Bare, change.Shown) || saved.IsSaid(both, $"{first.Bare} {change.Shown}"))));
        }

        return [.. found.GroupBy(fit => fit.Change.Span)
            .Where(fits => fits.All(fit => !fit.IsOtherSaved && fit.Change.Shown == fits.First().Change.Shown))
            .Select(fits => fits.First().Change)];
    }

    // A comma, a dash or a new line can come before a sentence too: "Hi Angela, will Dada come?".
    private static bool MayOpenSentence(int i, List<ScreenText.Piece> tokens, string text)
    {
        if (i == 0)
        {
            return true;
        }

        var gap = text[tokens[i - 1].End..tokens[i].Start];
        return tokens[i - 1].EndsPhrase || gap.Any(c => NewLines.Contains(c) || char.IsPunctuation(c));
    }

    // The visible halves that a word sounds like.
    private List<Change> OtherHalf(ScreenText.Piece word, List<Name> halves, IReadOnlyList<ScreenSpan> kept)
    {
        var span = ScreenText.Span([word], 0, 0);
        // The heard spelling is itself on screen: the user may mean exactly that.
        if (halves.Count == 0 || _visible.Contains(word.Bare.ToLowerInvariant()) ||
            kept.Any(place => place.Overlaps(span)))
        {
            return [];
        }

        var said = ScreenNameSound.Plain(word.Bare);
        var heard = ScreenNameSound.Readings(word.Bare);
        var isRealName = ScreenGivenNames.Contains(word.Bare);
        return halves
            .Where(half =>
                // "Shane Keller" is not Shawn Keller.
                !(isRealName && ScreenGivenNames.Contains(half.Shown) &&
                  !ScreenGivenNames.SoundTheSame(word.Bare, half.Shown)) &&
                !DiffersByS(said, half.Plain) &&
                ScreenNameSound.Similarity(heard, half.ReadingsFor(said), AlikeBesideOtherHalf) >= AlikeBesideOtherHalf)
            .Select(half => new Change(span, half.Shown))
            .ToList();
    }

    // One heard half of a full name.
    private sealed class Half(string word, bool isKnown)
    {
        private readonly string _plain = ScreenNameSound.Plain(word);
        private readonly List<ScreenNameSound.Reading> _readings = ScreenNameSound.Readings(word);

        public bool IsKnown { get; } = isKnown;

        public double LikenessTo(Name name)
        {
            if (name.Plain == _plain)
            {
                return 1;
            }

            if (DiffersByS(_plain, name.Plain) ||
                (IsKnown && !ScreenNameSound.SameConsonants([.. _readings.Take(1)], name.Readings)))
            {
                return 0;
            }

            return ScreenNameSound.Similarity(_readings, name.Readings, AlikeForHalf);
        }
    }

    // "Isabel McLeod" for the visible "Isobel MacLeod". Both halves must fit.
    private (string First, string Last)? FullName(ScreenText.Piece first, ScreenText.Piece last)
    {
        // "Anirudh Sir" is not Anirudh Sear.
        if (first.EndsPhrase || IsPossessive(first) || Titles.Contains(last.Text.ToLowerInvariant()) ||
            !IsCapitalised(first.Bare) || !IsCapitalised(last.Bare) || _words.IsFamous(first.Bare, last.Bare))
        {
            return null;
        }

        var start = new Half(first.Bare, _words.IsKnownSpelling(first.Bare));
        var end = new Half(last.Bare, _words.IsKnownSpelling(last.Bare));
        // Two well known words that are both spelled right: "Carrie Fisher", "Greta Thunberg".
        if (start.IsKnown && end.IsKnown)
        {
            return null;
        }

        var found = new List<(double Score, string First, string Last)>();
        foreach (var one in _names)
        {
            if (!_followers.TryGetValue(one.Plain, out var after))
            {
                continue;
            }

            var a = start.LikenessTo(one);
            if (a < AlikeForHalf)
            {
                continue;
            }

            foreach (var other in _names.Where(name => after.Contains(name.Plain)))
            {
                var b = end.LikenessTo(other);
                if (b >= AlikeForHalf && a + b >= AlikeForBothHalves)
                {
                    found.Add((a + b, one.Shown, other.Shown));
                }
            }
        }

        if (found.Count == 0)
        {
            return null;
        }

        var best = found.MaxBy(fit => fit.Score);
        // Two visible full names fit.
        return found.Any(fit => fit.Score >= best.Score - MarginForFullName && (fit.First, fit.Last) != (best.First, best.Last))
            ? null
            : (best.First, best.Last);

        static bool IsCapitalised(string word) => char.IsUpper(word[0]) && word.Any(char.IsLower);
    }

    // "Torvalds" is not "Thorvald", "Roberts" is not "Robert".
    private static bool DiffersByS(string a, string b) =>
        a.EndsWith('s') != b.EndsWith('s') && !EndsLikeAnS(a) && !EndsLikeAnS(b);

    private static readonly string[] EndsOfTheSameSound = ["x", "z", "ce", "se"];

    private static bool EndsLikeAnS(string word) =>
        EndsOfTheSameSound.Any(end => word.EndsWith(end, StringComparison.Ordinal));

    // The visible name for the words at this place, which are joined together.
    private string? VisibleName(
        List<ScreenText.Piece> tokens,
        int start,
        int count,
        string joined,
        IReadOnlySet<string> tagged,
        IReadOnlySet<string> places)
    {
        if (joined.Length < 2 || tokens.Skip(start).Take(count - 1).Any(piece => piece.EndsPhrase))
        {
            return null;
        }

        var said = tokens.Skip(start).Take(count).Select(piece => piece.Bare).ToList();
        if (!said.All(word => word.Any(ScreenText.IsLetter) && !word.Contains('.')))
        {
            return null;
        }

        var same = _names.Where(name => name.Plain == joined).ToList();
        if (same.Count > 0)
        {
            return SameLetters(same, tokens, start, count);
        }

        // The spoken spelling is itself on screen: the user may mean exactly that.
        if (said.Any(word => _visible.Contains(word.ToLowerInvariant())))
        {
            return null;
        }

        var standing = StandingOf(said, tokens, start, count, tagged, places);
        if (standing == Standing.NoName)
        {
            return null;
        }

        var isKnown = standing == Standing.Known;
        var readings = ScreenNameSound.Readings(joined);
        // A well known name is said as it is normally said, an unknown one may be anything.
        var heard = isKnown ? [.. readings.Take(1)] : readings;
        var fits = new List<(double Score, Name Name)>();
        foreach (var name in _names)
        {
            if (!name.IsNear(joined) || DiffersByS(joined, name.Plain) ||
                (isKnown && !IsBeside(name, tokens, start, count) &&
                 !ScreenNameSound.SameConsonants(heard, name.ReadingsFor(joined))))
            {
                continue;
            }

            fits.Add((ScreenNameSound.Similarity(heard, name.ReadingsFor(joined), AlikeForUnknownWordInFullName - MarginForName), name));
        }

        if (fits.Count == 0)
        {
            return null;
        }

        var ordered = fits.OrderByDescending(fit => fit.Score).ToList();
        var best = ordered[0];
        // "Mister Zaina" beside a visible Jinho: a title says that a name follows, not whose.
        if ((best.Score < SameSound && OnlyTitleAllows(best.Name, tokens, start, count)) ||
            LeastLikeness(isKnown, best.Name, tokens, start, count) is not { } least || best.Score < least ||
            // Two visible names fit.
            ordered.Any(fit => fit.Name.Plain != best.Name.Plain && fit.Score >= best.Score - MarginForName))
        {
            return null;
        }

        return best.Name.Shown;
    }

    // Only spaces, capitals or accents differ from the visible names that share these letters.
    private string? SameLetters(List<Name> same, List<ScreenText.Piece> tokens, int start, int count)
    {
        var said = tokens.Skip(start).Take(count).Select(piece => piece.Bare).ToList();
        var shown = same[0].Shown;
        if (!same.All(name => name.Shown == shown) || string.Join(' ', said) == shown)
        {
            return null;
        }

        // "Joan Miró" is not the visible "Miro": never take accents away.
        static bool HasAccent(string word) => word.Any(c => ScreenText.IsLetter(c) && !char.IsAscii(c));
        if (said.Any(HasAccent) && !HasAccent(shown))
        {
            return null;
        }

        var isOrdinary = said.All(word => _words.IsOrdinary(word.ToLowerInvariant()));
        var hasSmallWord = said.Any(word => char.IsLower(word[0]));
        if (count == 1)
        {
            // "notion" the idea against "Notion" the app, and "the webhook": such a word stays. "The near-pod
            // lessons": the hyphen says that these two words are one name.
            var isWord = !said[0].Contains('-') && (isOrdinary || FollowsDeterminer(tokens, start));
            return hasSmallWord && (isWord || same[0].Plain.Length < 3) ? null : shown;
        }

        if (!isOrdinary)
        {
            return shown;
        }

        if (!same.Any(name => name.IsBrand))
        {
            return null;
        }

        if (!hasSmallWord)
        {
            return shown;
        }

        var last = said[^1].ToLowerInvariant();
        // "fresh books", "one drive left", "the service now": ordinary words need capitals or a name's place.
        return last.EndsWith('s') || Particles.Contains(last) || Connectors.Contains(last) || Adverbs.Contains(last) ||
            Determiners.Contains(said[0].ToLowerInvariant()) || FollowsDeterminer(tokens, start) ||
            _words.IsOrdinaryPhrase(string.Join(' ', said).ToLowerInvariant())
                ? null
                : shown;
    }

    private enum Standing
    {
        /// <summary>Ordinary speech, or a place or company that was said as itself.</summary>
        NoName,

        /// <summary>A name whose spelling the dictionary has.</summary>
        Known,

        /// <summary>No dictionary has it: the engine may have made it of any name.</summary>
        Unknown,
    }

    private Standing StandingOf(
        List<string> said,
        List<ScreenText.Piece> tokens,
        int start,
        int count,
        IReadOnlySet<string> tagged,
        IReadOnlySet<string> places)
    {
        var hasCapitals = said.All(word => char.IsUpper(word[0]));
        var isOrdinary = said.All(word => _words.IsOrdinary(word.ToLowerInvariant()));
        if (isOrdinary)
        {
            // An ordinary word counts only where it reads as a name: "Gale" in "ask Gale".
            var opensSentence = start == 0 || tokens[start - 1].EndsSentence;
            if (!hasCapitals || (opensSentence && !said.Any(tagged.Contains)))
            {
                return Standing.NoName;
            }
        }
        else
        {
            if (said.Count > 1 && !hasCapitals)
            {
                return Standing.NoName;
            }

            if (!hasCapitals || !said.All(_words.IsKnownSpelling))
            {
                return Standing.Unknown;
            }
        }

        // "in Milan", "the Sydney office", "ends in April": a place or a month, not the person with that sound.
        var before = start > 0 ? tokens[start - 1].Text.ToLowerInvariant() : "";
        var firstWord = said[0].ToLowerInvariant();
        if (said.Any(places.Contains) || Calendar.Contains(firstWord) || Planets.Contains(firstWord) ||
            BeforePlaces.Contains(before))
        {
            return Standing.NoName;
        }

        // "Kroger", "Target", "Jupiter": a well known word that is no first name was said as itself.
        var isPerson = !isOrdinary && tagged.Contains(said[0]);
        return count > 1 || isPerson || Titles.Contains(before) || ScreenGivenNames.Contains(said[0])
            ? Standing.Known
            : Standing.NoName;
    }

    // Was the other half of the same visible full name said next to it?
    private bool IsBeside(Name name, List<ScreenText.Piece> tokens, int start, int count)
    {
        if (!_neighbours.TryGetValue(name.Plain, out var near))
        {
            return false;
        }

        return new[] { start - 1, start + count }.Any(i =>
        {
            if (i < 0 || i >= tokens.Count)
            {
                return false;
            }

            var plain = ScreenNameSound.Plain(tokens[i].Bare);
            return plain.Length >= 3 && near.Contains(plain);
        });
    }

    // How much the heard words must sound like the name. Null when somebody else was named.
    private double? LeastLikeness(bool isKnown, Name name, List<ScreenText.Piece> tokens, int start, int count)
    {
        if (IsFamousAround(tokens, start, count))
        {
            return null;
        }

        var isBeside = IsBeside(name, tokens, start, count);
        // "Mark Twain" is not the visible "Marc", "Linus Torvalds" is not "Thorvald".
        if ((isKnown || !isBeside) && IsInOtherFullName(tokens, start, count))
        {
            return null;
        }

        if (isBeside)
        {
            return isKnown ? AlikeForKnownWordInFullName : AlikeForUnknownWordInFullName;
        }

        if (isKnown)
        {
            return AlikeForKnownWord;
        }

        if (count > 1)
        {
            return AlikeForUnknownWords;
        }

        return name.Plain.Length <= ShortName ? AlikeForShortName : AlikeForUnknownWord;
    }

    // Does only the title before these words say that they are a name? "Mr." ends a phrase, as ever.
    private bool OnlyTitleAllows(Name name, List<ScreenText.Piece> tokens, int start, int count) =>
        start > 0 && !tokens[start - 1].EndsPhrase && Titles.Contains(tokens[start - 1].Text.ToLowerInvariant()) &&
        !IsBeside(name, tokens, start, count);

    private bool IsFamousAround(List<ScreenText.Piece> tokens, int start, int count)
    {
        var end = Math.Min(tokens.Count, start + count + 1);
        for (var i = Math.Max(0, start - 1); i + 1 < end; i++)
        {
            if (!tokens[i].EndsPhrase && _words.IsFamous(tokens[i].Bare, tokens[i + 1].Bare))
            {
                return true;
            }
        }

        return false;
    }

    // Does another name stand right before or after these words?
    private bool IsInOtherFullName(List<ScreenText.Piece> tokens, int start, int count)
    {
        var last = tokens[start + count - 1];
        if (start + count < tokens.Count && !last.EndsPhrase && !IsPossessive(last))
        {
            var after = tokens[start + count].Bare;
            if (after.Length > 1 && !Calendar.Contains(after.ToLowerInvariant()) && char.IsUpper(after[0]) &&
                after.Any(char.IsLower))
            {
                return true;
            }
        }

        if (start == 0 || tokens[start - 1].EndsPhrase)
        {
            return false;
        }

        var before = tokens[start - 1].Text;
        // "Miss Zeqja": a title is nobody's first name.
        if (Titles.Contains(before.ToLowerInvariant()) || !char.IsUpper(before[0]) || !before.Any(char.IsLower))
        {
            return false;
        }

        // The first word of a sentence has a capital anyway: "Ask Shivon".
        var opensSentence = start == 1 || tokens[start - 2].EndsSentence;
        return !opensSentence || ScreenGivenNames.Contains(before) || !_words.IsOrdinary(before.ToLowerInvariant());
    }

    // "the webhook", "my old notion": a word that speaks of a thing stands before, with at most one word between.
    private static bool FollowsDeterminer(List<ScreenText.Piece> tokens, int start)
    {
        for (var i = start - 1; i >= Math.Max(0, start - 2); i--)
        {
            if (tokens[i].EndsPhrase)
            {
                return false;
            }

            var word = tokens[i].Text.ToLowerInvariant();
            // "it's Notion": here the "'s" is "is".
            if (Contractions.Contains(word))
            {
                return false;
            }

            if (word == "the" || Determiners.Contains(word) || ScreenText.Bare(word) != word || char.IsNumber(word[0]))
            {
                return true;
            }

            if (Connectors.Contains(word) || IsVerb(word))
            {
                return false;
            }
        }

        return false;
    }
}
