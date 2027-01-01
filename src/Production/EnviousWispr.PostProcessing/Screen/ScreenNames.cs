using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// The names of people, companies and products that a window shows, to write a spoken one as it is shown. Port of
/// macOS <c>ScreenNames</c>.
/// </summary>
/// <remarks>
/// Pure text rules, no model. The screen only supplies spellings: every change replaces words that the user said, so
/// nothing that was not said can enter the text. When two visible names fit, or the words read as ordinary speech, the
/// text stays as spoken.
/// </remarks>
internal sealed partial class ScreenNames
{
    /// <summary>Two words sound the same from here on.</summary>
    internal const double SameSound = 0.95;

    private readonly List<Name> _names = [];

    // Two visible words side by side, for a name that was heard as one word: "Timecraft" for "Thyme Kraft".
    private readonly List<Name> _pairs = [];

    // Visible dictionary words with a capital. Only a heard word that is no ordinary word can be one of them, and only
    // the name check can say so.
    private readonly List<Name> _labels = [];

    // Names with a digit, such as "n8n" and "Auth0", and how each one is said.
    private readonly Dictionary<string, string[]> _digitNames = new(StringComparer.Ordinal);

    // Which words stand next to a word in a visible full name, and which stand right after it.
    private readonly Dictionary<string, HashSet<string>> _neighbours = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _followers = new(StringComparer.Ordinal);
    private readonly List<(Name First, Name Last)> _fullNames = [];

    // Every visible word in small letters. A spoken spelling that is itself visible stays.
    private readonly HashSet<string> _visible = new(StringComparer.Ordinal);
    private readonly ScreenWordKnowledge _words;

    // The words of the receivers of a mail, plain. Empty in any other window.
    private readonly HashSet<string> _receivers;

    /// <param name="texts">The visible texts of the window.</param>
    /// <param name="receivers">The people a mail is written to.</param>
    internal ScreenNames(
        IEnumerable<string> texts, bool codingApp, ScreenWordKnowledge words, IEnumerable<string> receivers, bool isMail)
    {
        _words = words;
        // "Dr. Leigh Anne Roby" is Leigh Roby.
        var people = receivers
            .Select(name => ScreenText.Pieces(name).Select(piece => piece.Bare)
                .Where(bare => !Titles.Contains(bare.ToLowerInvariant())).ToList())
            .ToList();
        _receivers = isMail
            ? people.SelectMany(person => person).Select(ScreenNameSound.Plain).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in texts.SelectMany(text => text.Split(NewLines, StringSplitOptions.RemoveEmptyEntries)))
        {
            Read(line, codingApp);
        }

        foreach (var person in people.Where(person => person.Count > 1))
        {
            AddFullName(new Name(person[0]), new Name(person[^1]));
        }
    }

    internal bool IsEmpty => _names.Count == 0 && _labels.Count == 0 && _digitNames.Count == 0 && _fullNames.Count == 0;

    private static readonly char[] NewLines = ['\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029'];

    [GeneratedRegex(@"<[^<>\s]+@[^<>\s]+>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex AngleAddress();

    [GeneratedRegex(@"[\w)]\(|\(\)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex CallBrackets();

    [GeneratedRegex("^([A-Za-z]+[0-9][A-Za-z]+|[A-Za-z]{3,}[0-9])$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex DigitName();

    private void Read(string line, bool codingApp)
    {
        // "Aurélie Fontaine <aurelie@example.com>" is a person, not code.
        var text = AngleAddress().Replace(line, "");
        var tokens = ScreenText.Pieces(text);
        foreach (var token in tokens)
        {
            _visible.Add(token.Bare.ToLowerInvariant());
            if (!codingApp && !_digitNames.ContainsKey(token.Bare) && IsDigitName(token.Bare))
            {
                _digitNames[token.Bare] = Spoken(token.Bare);
            }
        }

        // Code lines name things, not people. "Mona Feld (mona@example.com)" is a person.
        if (text.IndexOfAny(['{', '}', ';', '=', '<', '>']) >= 0 || CallBrackets().IsMatch(text))
        {
            return;
        }

        var about = new Line(_words.NameWords(text).All, text.Any(char.IsLower), codingApp);
        var fullName = new List<Name>();
        string? before = null;
        foreach (var token in tokens)
        {
            var kind = KindOf(token.Bare, about);
            if (kind is Kind.Name or Kind.Brand)
            {
                var name = new Name(token.Bare, isBrand: kind == Kind.Brand);
                // "Thyme Kraft": a dictionary word in front of a name belongs to it. Other words may stand between.
                if (fullName.Count == 0 && before is not null)
                {
                    AddPair(new Name(before), name);
                }

                before = null;
                fullName.Add(name);
                if (!token.EndsPhrase)
                {
                    continue;
                }
            }

            Add(fullName);
            fullName = [];
            if (kind == Kind.Label)
            {
                before = token.EndsPhrase ? null : token.Bare;
                if (ScreenNameSound.Plain(token.Bare).Length > ShortName && !_labels.Any(label => label.Shown == token.Bare))
                {
                    _labels.Add(new Name(token.Bare, isLabel: true));
                }
            }
        }

        Add(fullName);
    }

    private readonly record struct Line(IReadOnlySet<string> Tagged, bool HasSmallLetters, bool IsCode);

    private enum Kind
    {
        Name,
        Brand,
        Label,
        Other,
    }

    private Kind KindOf(string word, Line line)
    {
        var small = word.ToLowerInvariant();
        var hasSmallLetters = word.Any(char.IsLower);
        var isBrand = hasSmallLetters && word.Skip(1).Any(char.IsUpper);
        // "COROS" among small letters, "n8n": written in a way of its own.
        var isCapitals = !line.IsCode && line.HasSmallLetters && word.Length >= 4 && word.All(ScreenText.IsLetter) &&
            !_words.IsOrdinary(small);
        var hasDigitInside = !line.IsCode && word.Length is >= 3 and <= 8 && char.IsLetter(word[0]) &&
            char.IsLetter(word[^1]) && word.Count(char.IsNumber) == 1;
        var plain = ScreenNameSound.Plain(word);
        if (plain.Length < 2 || word.IndexOfAny(['.', '_', '/']) >= 0 ||
            !(char.IsUpper(word[0]) || isBrand || hasDigitInside) || !(hasSmallLetters || isCapitals))
        {
            return Kind.Other;
        }

        if (isBrand && (IsCodeWord(word, line) || IsHeadingCompound(word)))
        {
            return Kind.Other;
        }

        var isGivenName = ScreenGivenNames.Contains(word);
        if (!isGivenName && Calendar.Contains(plain))
        {
            return Kind.Other;
        }

        if (isBrand)
        {
            return Kind.Brand;
        }

        return isGivenName || hasDigitInside || line.Tagged.Contains(word) || !_words.IsOrdinary(small)
            ? Kind.Name
            : Kind.Label;
    }

    // "retryQueue" is code, "iPhone" and "QuickBooks" are products.
    private bool IsCodeWord(string word, Line line)
    {
        if (word.TakeWhile(char.IsLower).Count() > 1)
        {
            return true;
        }

        // "Mei-Ling" is a person in a coding app too: code writes such words in small letters.
        var isDouble = word.Contains('-') &&
            word.Split('-', StringSplitOptions.RemoveEmptyEntries).All(part => char.IsUpper(part[0]));
        var parts = Parts(word);
        return (parts.Count > 2 || (line.IsCode && !isDouble)) && parts.All(_words.IsOrdinary);
    }

    // "Follow-Up" in a subject is ordinary words written as a heading: the spoken word keeps its own capitals. The
    // macOS app copies the heading's capitals here.
    private bool IsHeadingCompound(string word)
    {
        var parts = word.Split('-');
        return parts.Length > 1 && parts.All(part => part.Length > 0 && char.IsUpper(part[0]) &&
            !part.Skip(1).Any(char.IsUpper) && _words.IsOrdinary(part.ToLowerInvariant()) &&
            !ScreenGivenNames.Contains(part));
    }

    // Names side by side are one full name.
    private void Add(List<Name> fullName)
    {
        foreach (var name in fullName)
        {
            if (!_names.Any(seen => seen.Shown == name.Shown))
            {
                _names.Add(name);
            }
        }

        for (var i = 0; i + 1 < fullName.Count; i++)
        {
            var (first, last) = (fullName[i], fullName[i + 1]);
            Put(_neighbours, first.Plain, last.Plain);
            Put(_neighbours, last.Plain, first.Plain);
            Put(_followers, first.Plain, last.Plain);
            AddFullName(first, last);
            AddPair(first, last);
        }

        static void Put(Dictionary<string, HashSet<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var set))
            {
                map[key] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(value);
        }
    }

    private void AddFullName(Name first, Name last)
    {
        if (!_fullNames.Any(seen => seen.First.Shown == first.Shown && seen.Last.Shown == last.Shown))
        {
            _fullNames.Add((first, last));
        }
    }

    private void AddPair(Name first, Name last)
    {
        var pair = new Name(first, last);
        if (!_pairs.Any(seen => seen.Shown == pair.Shown))
        {
            _pairs.Add(pair);
        }
    }

    /// <summary>A visible name: one word, or two words side by side.</summary>
    private sealed class Name
    {
        private readonly List<ScreenNameSound.Reading> _readings;

        // How somebody says it who does not know the name.
        private readonly ScreenNameSound.Reading? _misread;

        public Name(string shown, bool isBrand = false, bool isLabel = false)
        {
            Shown = shown;
            Plain = ScreenNameSound.Plain(shown);
            _readings = ScreenNameSound.Readings(shown);
            _misread = ScreenNameSound.Misread(shown);
            IsBrand = isBrand;
            IsLabel = isLabel;
        }

        public Name(Name first, Name last)
        {
            Shown = first.Shown + " " + last.Shown;
            Plain = first.Plain + last.Plain;
            _readings = [.. first._readings.Take(3).SelectMany(a => last._readings.Take(3).Select(b => a + b))];
        }

        public string Shown { get; }

        public string Plain { get; }

        /// <summary>It has a capital inside: "QuickBooks".</summary>
        public bool IsBrand { get; }

        /// <summary>It is a dictionary word with a capital: "Kestrel".</summary>
        public bool IsLabel { get; }

        public IReadOnlyList<ScreenNameSound.Reading> Readings => _readings;

        /// <summary>The ways to say it, against the word said. A real first name was not misread: "Kemal" is not Cemal.</summary>
        public List<ScreenNameSound.Reading> ReadingsFor(string said) =>
            _misread is { } misread && !ScreenGivenNames.Contains(said) ? [.. _readings, misread] : _readings;

        /// <summary>Are the two about as long?</summary>
        public bool IsNear(string said) => Math.Abs(Plain.Length - said.Length) <= Math.Max(3, Plain.Length / 2);
    }

    /// <summary>
    /// The words the user added. Another name on screen never replaces one, also when it was heard with another
    /// spelling or with its numbers as words. A saved word that is itself on screen is written like any other visible
    /// name: a name the app learned from the screen must not stop the same name from being written. Port of macOS #5772.
    /// </summary>
    internal sealed class Saved
    {
        // Two words that sound this much alike are the same saved word.
        private const double SameWord = 0.9;

        // The plain form of each word. It holds "" when a saved word has no letters ("1099").
        private readonly HashSet<string> _plain;
        private readonly List<(string Word, string Spoken, List<ScreenNameSound.Reading> Readings)> _words;

        internal Saved(IReadOnlyCollection<string> words)
        {
            _plain = words.Select(ScreenNameSound.Plain).ToHashSet(StringComparer.Ordinal);
            _words = [.. words.Select(word => (word, SpokenKey(Parts(word)), ScreenNameSound.Readings(word)))];
        }

        /// <summary>Where a text has a saved word or phrase. No name changes any part of these places.</summary>
        internal List<ScreenSpan> Places(string text) => ScreenText.Places(_plain, text);

        /// <summary>Do these words say a saved one that is not <paramref name="shown"/>? "K nine s" is the saved "K9s".</summary>
        internal bool IsSaid(IReadOnlyList<ScreenText.Piece> said, string shown)
        {
            if (_words.Count == 0)
            {
                return false;
            }

            var key = SpokenKey([.. said.SelectMany(piece => Parts(piece.Text)).Where(part => part != "dot")]);
            return _words.Any(saved => saved.Word != shown && saved.Spoken == key) ||
                SoundsLike(string.Concat(said.Select(piece => piece.Bare)), shown);
        }

        /// <summary>Does this sound like a saved word that is not <paramref name="shown"/>?</summary>
        internal bool SoundsLike(string heard, string shown)
        {
            if (_words.Count == 0)
            {
                return false;
            }

            var sounds = ScreenNameSound.Readings(heard);
            return _words.Any(saved => saved.Word != shown && saved.Readings.Count > 0 &&
                ScreenNameSound.Similarity(sounds, saved.Readings, SameWord) >= SameWord);
        }
    }

    /// <summary>A place in a text and the visible spelling for it.</summary>
    internal readonly record struct Change(ScreenSpan Span, string Shown);

    /// <summary>The changes that need no question, in no order.</summary>
    /// <param name="kept">Places that stay as they are.</param>
    /// <param name="onlySameSound">Names that replace a word only when it sounds the same.</param>
    internal List<Change> Changes(
        string text, Saved saved, IReadOnlyList<ScreenSpan> kept, IReadOnlySet<string> onlySameSound)
    {
        var changes = new List<Change>();
        if (_names.Count == 0 && _digitNames.Count == 0)
        {
            return changes;
        }

        var tokens = ScreenText.Pieces(text);
        var plain = tokens.Select(token => ScreenNameSound.Plain(token.Bare)).ToArray();
        var (tagged, places) = _words.NameWords(text);
        var taken = tokens.Select(token => kept.Any(span => new ScreenSpan(token.Start, token.End).Overlaps(span))).ToArray();

        void Apply(int first, int count, string shown)
        {
            for (var i = first; i < first + count; i++)
            {
                taken[i] = true;
            }

            var span = ScreenText.Span(tokens, first, first + count - 1);
            var heard = text[span.Start..span.End];
            if (heard == shown ||
                (!heard.Contains(' ') && ScreenGivenNames.IsAnother(heard, shown)) ||
                (onlySameSound.Contains(shown) && ScreenNameSound.Similarity(heard, shown) < SameSound))
            {
                return;
            }

            changes.Add(new Change(span, shown));
        }

        bool IsOpen(int first, int count) => !taken.AsSpan(first, count).Contains(true) &&
            !ScreenText.HoldsLineBreak(text, ScreenText.Span(tokens, first, first + count - 1));

        // The longest places first.
        void ApplyAll(int longest, Func<int, int, string?> match)
        {
            for (var count = longest; count >= 1; count--)
            {
                for (var first = 0; first + count <= tokens.Count; first++)
                {
                    if (IsOpen(first, count) && match(first, count) is { } shown &&
                        !saved.IsSaid(tokens.GetRange(first, count), shown))
                    {
                        Apply(first, count, shown);
                    }
                }
            }
        }

        if (_digitNames.Count > 0)
        {
            ApplyAll(4, (first, count) => SaidDigitName(tokens.GetRange(first, count)));
        }

        for (var first = 0; first + 1 < tokens.Count; first++)
        {
            if (IsOpen(first, 2) && FullName(tokens[first], tokens[first + 1]) is { } shown &&
                !saved.IsSaid(tokens.GetRange(first, 2), $"{shown.First} {shown.Last}"))
            {
                Apply(first, 1, shown.First);
                Apply(first + 1, 1, shown.Last);
            }
        }

        ApplyAll(3, (first, count) =>
            VisibleName(tokens, first, count, string.Concat(plain.Skip(first).Take(count)), tagged, places));
        return changes;
    }

    /// <summary>Are these only ordinary words? "care of" is, "Kerov" is not.</summary>
    internal bool IsOrdinary(string text) =>
        ScreenText.Pieces(text).All(piece => _words.IsOrdinary(piece.Bare.ToLowerInvariant()));

    private static bool IsDigitName(string word) => word.Length is >= 3 and <= 10 && DigitName().IsMatch(word);

    // The sounds of a text, piece by piece. "n8n", "En8N" and "N 8 N" are all "en eight en": letters without a vowel
    // are said one by one, the others as a word.
    private static string[] Spoken(string text)
    {
        var said = new List<string>();
        var run = "";
        void EndRun()
        {
            var isWord = run.Length > 1 && run.IndexOfAny(['a', 'e', 'i', 'o', 'u', 'y']) >= 0;
            if (isWord)
            {
                said.Add(run);
            }
            else
            {
                said.AddRange(run.Select(letter => Letters.TryGetValue(letter, out var name) ? name : letter.ToString()));
            }

            run = "";
        }

        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetter(c))
            {
                run += c;
                continue;
            }

            EndRun();
            if (char.IsAsciiDigit(c))
            {
                said.Add(Digits[c - '0']);
            }
        }

        EndRun();
        return [.. said.Select(word => ScreenNameSound.Readings(word) is { Count: > 0 } readings ? readings[0].Text : "")];
    }

    // The visible name with a digit that these words say. One of them must be a digit, a letter or a word that is not
    // ordinary.
    private string? SaidDigitName(List<ScreenText.Piece> said)
    {
        if (said.Take(said.Count - 1).Any(piece => piece.EndsPhrase))
        {
            return null;
        }

        var heard = said.Select(piece => piece.Bare).ToList();
        var isOdd = heard.Any(word => word.Any(char.IsNumber) || (word.Length == 1 && word is not ("a" or "I")) ||
            !_words.IsOrdinary(word.ToLowerInvariant()));
        if (!isOdd || heard.Any(_digitNames.ContainsKey))
        {
            return null;
        }

        var sounds = Spoken(string.Join(' ', heard));
        var fits = _digitNames.Where(entry => entry.Value.SequenceEqual(sounds, StringComparer.Ordinal)).Take(2).ToList();
        return fits.Count == 1 ? fits[0].Key : null;
    }
}
