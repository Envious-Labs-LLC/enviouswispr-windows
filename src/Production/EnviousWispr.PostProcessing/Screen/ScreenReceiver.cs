using System.Text.RegularExpressions;
using EnviousWispr.Core.Screen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// Who the message goes to, and the name that the user greets or speaks to in it. Port of macOS <c>ScreenReceiver</c>.
/// </summary>
/// <remarks>
/// A greeted name that sounds a little like a receiver's first name IS that receiver, so it takes the receiver's
/// spelling ("Hi Daniela" to Danielle). Another real name stays as said when the speech engine can write the
/// receiver's name by itself. Everything uncertain leaves the text as spoken.
/// </remarks>
internal sealed partial class ScreenReceiver
{
    // A greeted name sounds at least this much like the receiver's first name.
    private const double Alike = 0.55;

    // The same for a word that is no real first name: then it is hardly somebody else.
    private const double AlikeForStrangeWord = 0.5;

    // The same for a real name that the speech engine writes right by itself: it was probably said.
    private const double AlikeForWritableName = 0.8;

    // The same for the people who wrote in a chat. They are a weaker sign than one receiver.
    private const double AlikeForWriter = 0.75;

    // The same for two or three words between two marks. Nothing else says that they are a name.
    private const double AlikeForPieces = 0.85;

    // A match below Alike also loses against another visible first name that fits this much less.
    private const double MarginForWeakMatch = 0.1;

    // Better than every sound: the same letters.
    private const double SameLetters = 1.01;

    private readonly List<Person> _receivers;

    // The people who wrote in a chat that has no person in its title.
    private readonly List<Person> _writers;

    // Every word of the window with a capital, as written.
    private readonly HashSet<string> _visible;
    private readonly ScreenWordKnowledge _words;

    internal ScreenReceiver(IReadOnlyList<ScreenItem> items, ScreenWordKnowledge words)
    {
        _words = words;
        IsMail = items.Any(item => item.Part == ScreenPart.To);
        var found = NamesIn(items);
        Names = IsMail ? found : [.. found.Where(name => !IsGroupName(name, words))];
        var isChat = items.Any(item => item.Part == ScreenPart.Header ||
            (item.Part == ScreenPart.Title &&
                (IsChannel(item.Text) || item.Text.StartsWith("Chat | ", StringComparison.Ordinal) ||
                 item.Text.EndsWith(" - Discord", StringComparison.Ordinal))));
        _receivers = People(Names);
        _writers = isChat && !IsMail && Names.Count == 0 ? People(Writers(items, words)) : [];
        _visible = _receivers.Count == 0 && _writers.Count == 0
            ? []
            : items.SelectMany(item => ScreenText.Pieces(item.Text)).Select(piece => piece.Bare)
                .Where(word => word.Length > 0 && char.IsUpper(word[0]))
                .ToHashSet(StringComparer.Ordinal);
        OnlyWhenGreeted = IsMail ? [] : _receivers.Select(person => person.First).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Full names. Empty when the window does not say who the message goes to.</summary>
    internal IReadOnlyList<string> Names { get; }

    internal bool IsMail { get; }

    internal bool IsEmpty => _receivers.Count == 0 && _writers.Count == 0;

    /// <summary>
    /// First names that replace a word with another sound only in a greeting. A mail can go to several people, and
    /// its text speaks about them too, so it has none.
    /// </summary>
    internal IReadOnlySet<string> OnlyWhenGreeted { get; }

    private sealed class Person(string first)
    {
        public string First { get; } = first;

        public string Plain { get; } = ScreenNameSound.Plain(first);

        public List<ScreenNameSound.Reading> Readings { get; } = ScreenNameSound.Readings(first);
    }

    private static List<Person> People(IEnumerable<string> names) =>
    [
        .. names
            .Select(name => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(part =>
                !ScreenNames.IsAnyTitle(string.Concat(part.ToLowerInvariant().Where(ScreenText.IsLetter))) &&
                ScreenNameSound.Plain(part).Length >= 2))
            .OfType<string>()
            .Select(first => new Person(first)),
    ];

    // The title of a Slack channel.
    private static bool IsChannel(string title) => title.Contains(" (Channel) - ", StringComparison.Ordinal);

    private static List<string> NamesIn(IReadOnlyList<ScreenItem> items)
    {
        var found = new List<string>();

        void Add(string text)
        {
            var name = text.Trim();
            if (IsPersonName(name) && !found.Contains(name))
            {
                found.Add(name);
            }
        }

        void AddEach(string text, params char[] separators)
        {
            foreach (var piece in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                Add(piece);
            }
        }

        var isChannel = items.Any(item => item.Part == ScreenPart.Title && IsChannel(item.Text));
        foreach (var item in items)
        {
            var text = item.Text;
            switch (item.Part)
            {
                case ScreenPart.To:
                    // "Danielle Brooks, danielle@example.com", "Danielle Brooks (danielle@example.com)".
                    AddEach(text, ',', ';', '<', '>', '(', ')', '\n');
                    break;
                case ScreenPart.Title:
                    // Slack: "Danielle Brooks (DM) - Fernway - Slack". Teams: "Chat | Danielle Brooks". Discord:
                    // "@Danielle Brooks - Discord".
                    var end = text.IndexOf(" (DM) - ", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        AddEach(text[..end], ',');
                    }
                    else if (text.StartsWith("Chat | ", StringComparison.Ordinal))
                    {
                        var rest = text["Chat | ".Length..]
                            .Split('|', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                        AddEach(rest, ',');
                    }
                    else if (text.StartsWith('@') && text.EndsWith(" - Discord", StringComparison.Ordinal) &&
                             text.Length > " - Discord".Length + 1)
                    {
                        Add(text[1..^" - Discord".Length]);
                    }

                    break;
                case ScreenPart.BoxLabel:
                    if (text.StartsWith("Message @", StringComparison.Ordinal))
                    {
                        Add(text["Message @".Length..]);
                    }

                    if (!isChannel && text.StartsWith("Message to ", StringComparison.Ordinal))
                    {
                        AddEach(text["Message to ".Length..], ',');
                    }

                    break;
                case ScreenPart.Header:
                    Add(text);
                    break;
            }
        }

        return found;
    }

    private static bool IsPersonName(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is >= 1 and <= 4 && name.Length > 0 && char.IsUpper(name[0]) &&
            name.IndexOfAny(NotInAName) < 0 && name.Any(char.IsLower);
    }

    private static readonly char[] NotInAName = [.. "@/_#0123456789"];

    private static readonly char[] GroupMarks = ['&', '+', '/'];

    // "Launch Team", "Family", "Mia's party", "Chris & Sam": a title that is no person. So is one ordinary word that
    // is no first name, or a first name with two or more ordinary words after it.
    private static bool IsGroupName(string name, ScreenWordKnowledge words)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ScreenText.Bare)
            .Where(part => part.Length > 0).ToList();
        if (parts.Count == 0 || name.IndexOfAny(GroupMarks) >= 0 ||
            parts.Any(part => GroupWords.Contains(part.ToLowerInvariant())))
        {
            return true;
        }

        var first = parts[0];
        if (ScreenGivenNames.Contains(first))
        {
            return parts.Count > 2 &&
                parts.Skip(1).All(part => char.IsLower(part[0]) || words.IsOrdinary(part.ToLowerInvariant()));
        }

        return words.IsOrdinary(first.ToLowerInvariant()) || parts.Skip(1).Any(part => char.IsLower(part[0]));
    }

    // "Daniela Reyes: the draft is up", or else a text of its own that is only a person's name.
    private static List<string> Writers(IReadOnlyList<ScreenItem> items, ScreenWordKnowledge words)
    {
        bool IsPerson(string text)
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return IsPersonName(text) && parts.All(part => char.IsUpper(part[0])) && parts.Length < 4 &&
                !IsGroupName(text, words) && text != "You";
        }

        var texts = items.Where(item => item.Part == ScreenPart.Text).Select(item => item.Text).ToList();
        var found = new List<string>();
        foreach (var text in texts)
        {
            var colon = text.IndexOf(':');
            if (colon < 0 || colon + 1 >= text.Length || text[colon + 1] != ' ')
            {
                continue;
            }

            var name = text[..colon];
            if (IsPerson(name) && !found.Contains(name))
            {
                found.Add(name);
            }
        }

        if (found.Count == 0)
        {
            found.AddRange(texts.Where(IsPerson).Distinct(StringComparer.Ordinal));
        }

        return found;
    }

    /// <summary>
    /// The place of the greeted name and its spelling. The change holds the text as it is there when the name stays
    /// as said: nothing else may change it then.
    /// </summary>
    internal ScreenNames.Change? Greeted(string text)
    {
        var people = _receivers.Count == 0 ? _writers : _receivers;
        if (people.Count == 0)
        {
            return null;
        }

        var tokens = ScreenText.Pieces(text);
        if ((Addressed(text, tokens) ?? CutInPieces(tokens, people)) is not var (first, count))
        {
            return null;
        }

        var said = tokens.GetRange(first, count);
        // "Hi Miss Brown" to James Price: the name step decides about the name, and the title stays.
        if (said.Any(piece => ScreenNames.IsTitle(piece.Text)))
        {
            return null;
        }

        var found = _receivers.Count == 0 ? GreetedWriter(text, said) : GreetedReceiver(text, said);
        return found is { } change && ScreenText.HoldsLineBreak(text, change.Span) ? null : found;
    }

    // `said` are the words of the greeted name.
    private ScreenNames.Change? GreetedReceiver(string text, List<ScreenText.Piece> said)
    {
        // "Hi Daniela Brooks": the last name follows the greeted first name.
        (int Words, Person Person, double Score)? best = null;
        var isTie = false;
        for (var count = 1; count <= said.Count; count++)
        {
            var heardWords = string.Concat(said.Take(count).Select(piece => piece.Bare));
            var plain = ScreenNameSound.Plain(heardWords);
            var readings = ScreenNameSound.Readings(heardWords);
            foreach (var person in _receivers)
            {
                var score = person.Plain == plain
                    ? SameLetters
                    : ScreenNameSound.Similarity(readings, person.Readings);
                if (score == best?.Score && person.Plain != best?.Person.Plain)
                {
                    isTie = true;
                }

                if (score > (best?.Score ?? 0))
                {
                    (best, isTie) = ((count, person, score), false);
                }
            }
        }

        if (best is not var (words, match, likeness))
        {
            return null;
        }

        // "Hi Daniela Reyes" to Danielle Brooks is somebody else.
        if (words < said.Count)
        {
            var last = ScreenNameSound.Readings(said[words].Bare);
            var lastNames = LastNames().ToList();
            if (lastNames.Count > 0 &&
                !lastNames.Any(name => ScreenNameSound.Similarity(last, ScreenNameSound.Readings(name)) >= Alike))
            {
                return null;
            }
        }

        if (likeness < ScreenNames.SameSound && IsLastName(said, likeness))
        {
            return null;
        }

        var span = ScreenText.Span(said, 0, words - 1);
        var heard = text[span.Start..span.End];
        var asSaid = new ScreenNames.Change(span, heard);
        var shown = match.First;
        if (ScreenGivenNames.IsAnother(heard, shown))
        {
            return asSaid;
        }

        if (ScreenGivenNames.Contains(heard))
        {
            if (likeness < LeastLikenessOfRealName(heard))
            {
                return asSaid;
            }
        }
        else if (likeness < AlikeForStrangeWord)
        {
            return null;
        }

        // Somebody else with exactly this name is in the window: "Hi Devon" in the chat with Devin.
        if (_visible.Contains(heard))
        {
            return asSaid;
        }

        // "Hi Shawn" to Sean Keller and Shaun Reyes. In "Hi Shawn Reyes" the full name decides.
        if (isTie)
        {
            return words < said.Count ? null : asSaid;
        }

        if (likeness < ScreenNames.SameSound)
        {
            if (IsShortForm(heard))
            {
                return asSaid;
            }

            if (FitsSomebodyElse(heard, likeness))
            {
                return null;
            }
        }

        return new ScreenNames.Change(span, shown);
    }

    private IEnumerable<string> LastNames() =>
        Names.SelectMany(name => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1));

    // "Hi Carmelli" in a mail to Karin Carmeli: the last name was said, so the name step decides.
    private bool IsLastName(List<ScreenText.Piece> said, double score)
    {
        if (!IsMail)
        {
            return false;
        }

        var heard = ScreenNameSound.Readings(string.Concat(said.Select(piece => piece.Bare)));
        return LastNames().Any(name =>
        {
            var last = ScreenNameSound.Similarity(heard, ScreenNameSound.Readings(name));
            return last > score && last >= AlikeForWriter;
        });
    }

    // How much a real first name must sound like the visible one.
    private static double LeastLikenessOfRealName(string heard) =>
        ScreenGivenNames.IsWritable(heard) ? AlikeForWritableName : Alike;

    // "Hi Ali" to Alan, with Allie in the window: the other name fits better.
    private bool FitsSomebodyElse(string heard, double score)
    {
        var readings = ScreenNameSound.Readings(heard);
        var own = Names.SelectMany(name => name.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        return _visible.Any(word =>
        {
            if (own.Contains(word) || !(word.Length > 3 || ScreenGivenNames.Contains(word)) ||
                char.ToLowerInvariant(word[0]) != char.ToLowerInvariant(heard[0]) ||
                Math.Abs(word.Length - heard.Length) >= 4)
            {
                return false;
            }

            // "Dear Lauren" to Lorena, with Laurent in the window: one letter was not heard.
            if (word.Length == heard.Length + 1 &&
                word.ToLowerInvariant().StartsWith(heard.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return true;
            }

            // A weak match also loses against a nearly as good other person.
            var isWeak = score < Alike && ScreenGivenNames.Contains(word);
            var margin = isWeak ? MarginForWeakMatch : 0;
            return ScreenNameSound.Similarity(readings, ScreenNameSound.Readings(word)) >= score - margin;
        });
    }

    // The greeted name against the people who wrote in this chat. Two people who fit leave the text as spoken.
    private ScreenNames.Change? GreetedWriter(string text, List<ScreenText.Piece> said)
    {
        (int Words, Person Person, double Score)? best = null;
        var fits = new HashSet<string>(StringComparer.Ordinal);
        for (var count = 1; count <= said.Count; count++)
        {
            var heardWords = string.Concat(said.Take(count).Select(piece => piece.Bare));
            var isRealName = count == 1 && ScreenGivenNames.Contains(heardWords);
            var plain = ScreenNameSound.Plain(heardWords);
            var readings = ScreenNameSound.Readings(heardWords);
            foreach (var person in _writers)
            {
                var score = ScreenNameSound.Similarity(readings, person.Readings);
                if (person.Plain == plain ||
                    (isRealName && ScreenGivenNames.SoundTheSame(heardWords, person.First)))
                {
                    score = SameLetters;
                }
                else if (isRealName &&
                         (ScreenGivenNames.IsWritable(person.First) || score < LeastLikenessOfRealName(heardWords)))
                {
                    score = 0;
                }

                if (score >= AlikeForWriter)
                {
                    fits.Add(person.First);
                }

                if (score > (best?.Score ?? 0))
                {
                    best = (count, person, score);
                }
            }
        }

        var words = best?.Words ?? 1;
        var span = ScreenText.Span(said, 0, words - 1);
        var heard = text[span.Start..span.End];
        var asSaid = new ScreenNames.Change(span, heard);
        if (best is not var (_, match, likeness) || likeness < AlikeForWriter)
        {
            return ScreenGivenNames.Contains(heard) ? asSaid : null;
        }

        if (_visible.Contains(heard) || fits.Count > 1)
        {
            return asSaid;
        }

        if (words == 1 && likeness < 1 && _words.IsOrdinary(heard))
        {
            return null;
        }

        return new ScreenNames.Change(span, match.First);
    }

    // "Dan" to Danielle, "Liz" to Elizabeth: people choose short names, so they stay as said.
    private bool IsShortForm(string said)
    {
        var shortName = ScreenNameSound.Plain(said);
        return _receivers.Any(person =>
        {
            if (ScreenShortNames.AreForms(shortName, person.Plain))
            {
                return true;
            }

            var (a, b) = (shortName.Length, person.Plain.Length);
            return !ScreenShortNames.IsLongForm(shortName) && Math.Min(a, b) is >= 2 and <= 5 && Math.Abs(a - b) >= 3 &&
                (person.Plain.StartsWith(shortName[..Math.Min(3, a)], StringComparison.Ordinal) ||
                 shortName.StartsWith(person.Plain[..Math.Min(3, b)], StringComparison.Ordinal));
        });
    }

    // "Happy to, may wish, I'll pick them up" to Mehwish: a name that speech engines do not know comes as two or
    // three words. Between two marks, and with the sound of the receiver, they are the name.
    private static (int First, int Count)? CutInPieces(List<ScreenText.Piece> tokens, List<Person> people)
    {
        for (var start = 0; start < tokens.Count; start++)
        {
            if (start != 0 && !tokens[start - 1].EndsPhrase)
            {
                continue;
            }

            var end = tokens.FindIndex(start, piece => piece.EndsPhrase);
            if (end < 0 || end - start is < 1 or > 2)
            {
                continue;
            }

            var words = tokens.GetRange(start, end - start + 1);
            // "My report, 90 page, is with you": a number is no part of a name.
            if (words.Any(piece => ScreenNameSound.Plain(piece.Bare).Length == 0))
            {
                continue;
            }

            var heard = ScreenNameSound.Readings(string.Concat(words.Select(piece => piece.Bare)));
            if (people.Any(person => ScreenNameSound.Similarity(heard, person.Readings) >= AlikeForPieces))
            {
                return (start, words.Count);
            }
        }

        return null;
    }

    // Which words are the addressed name? Lists ("Daniela, Marcus and Priya will join"), "thanks to Daniela", "this
    // is Daniela" and a sign-off are not addresses.
    private static (int First, int Count)? Addressed(string text, List<ScreenText.Piece> tokens)
    {
        if (tokens.Count == 0)
        {
            return null;
        }

        var low = tokens.Select(token => token.Text.ToLowerInvariant()).ToArray();

        bool Opens(string[] phrase) =>
            phrase.Length < tokens.Count && low.AsSpan(0, phrase.Length).SequenceEqual(phrase) &&
            !tokens.Take(phrase.Length - 1).Any(token => token.EndsPhrase);

        bool IsName(int i) =>
            tokens[i].Text.Length > 0 && char.IsUpper(tokens[i].Text[0]) && !NotNames.Contains(low[i]) &&
            tokens[i].Text.Any(char.IsLower) && !tokens[i].Text.EndsWith("s'", StringComparison.Ordinal) &&
            tokens[i].Bare.Length == tokens[i].Text.Length;

        // "Sure Emily, let's move it".
        foreach (var phrase in Answers.Select(answer => answer.Split(' ')).Where(Opens))
        {
            var i = phrase.Length;
            if (!tokens[i - 1].EndsPhrase && IsName(i) && tokens[i].EndsPhrase && !IsList(tokens, low, i))
            {
                return (i, 1);
            }
        }

        bool HasDashAfter(int i) =>
            i + 1 < tokens.Count && text[tokens[i].End..tokens[i + 1].Start].AsSpan().IndexOfAny('-', '\u2013', '\u2014') >= 0;

        if (Hello.Where(Opens).MaxBy(phrase => phrase.Length) is { } hello)
        {
            var start = hello.Length;
            var afterMark = tokens[start - 1].EndsPhrase;
            for (var end = start; end < Math.Min(start + 3, tokens.Count) && !NotNames.Contains(low[start]); end++)
            {
                var isLast = end == tokens.Count - 1;
                var speaks = !isLast && SpeaksToYou.Contains(low[end + 1]);
                if (end > start && low[end] == "and")
                {
                    return null;
                }

                if (tokens[end].EndsPhrase || isLast || speaks || HasDashAfter(end))
                {
                    // "Thanks, Daniela" alone may be the user's own name.
                    if (afterMark && isLast && AlsoCloses.Any(closing => closing.AsSpan().SequenceEqual(hello)))
                    {
                        return null;
                    }

                    if (tokens.GetRange(start, end - start + 1).Any(token => token.Bare.Length != token.Text.Length))
                    {
                        return null;
                    }

                    // "Good morning, Daniela, Marcus and Tom": more than one person.
                    return IsList(tokens, low, end) ? null : (start, end - start + 1);
                }
            }
        }

        // "Daniela, can you send it?"
        var head = tokens[0].EndsPhrase ? 0 : tokens.Count > 1 && tokens[1].EndsPhrase && IsName(1) ? 1 : -1;
        if (head >= 0 && IsName(0) && head + 1 < tokens.Count && !tokens[head].EndsSentence &&
            IsComma(text, tokens[head]) && (SpeaksToYou.Contains(low[head + 1]) || low[head + 1] == "just"))
        {
            return (0, head + 1);
        }

        // "Thanks for the draft, Daniela, I will read it tonight."
        for (var i = 2; i < tokens.Count - 1; i++)
        {
            if (!(IsName(i) && IsComma(text, tokens[i - 1]) && IsComma(text, tokens[i]) && !IsName(i - 1)))
            {
                continue;
            }

            var from = 0;
            var markBefore = tokens.FindLastIndex(i - 1, piece => piece.EndsPhrase);
            if (markBefore > 0 && tokens.FindLastIndex(markBefore - 1, piece => piece.EndsPhrase) is var earlier && earlier >= 0)
            {
                from = earlier + 1;
            }

            // "Our new lead, Daniela, can help".
            if (ScreenNames.IsDeterminer(low[from]) || low[from] == "the")
            {
                continue;
            }

            var next = low[i + 1];
            var orders = next == "and" && i + 2 < low.Length &&
                (ScreenNames.IsActionWord(low[i + 2]) || low[i + 2] is "bring" or "let" or "tell" or "please");
            if (!Relations.Contains(low[i - 1]) &&
                (orders || (SpeaksToYou.Contains(next) &&
                            next is not ("it" or "this" or "have" or "are" or "which" or "where" or "when"))))
            {
                return (i, 1);
            }
        }

        // "Let me know by Thursday, thanks Daniela."
        for (var i = 2; i < tokens.Count; i++)
        {
            if (!(IsName(i) && (tokens[i].EndsSentence || i == tokens.Count - 1)))
            {
                continue;
            }

            if (ThanksBeforeName.Any(phrase =>
                    i > phrase.Length && low.AsSpan(i - phrase.Length, phrase.Length).SequenceEqual(phrase) &&
                    tokens[i - phrase.Length - 1].EndsPhrase &&
                    !tokens.GetRange(i - phrase.Length, phrase.Length).Any(token => token.EndsPhrase)))
            {
                return (i, 1);
            }
        }

        // "See you tomorrow, Daniela."
        for (var end = 1; end < tokens.Count; end++)
        {
            if (!(tokens[end].EndsSentence || end == tokens.Count - 1))
            {
                continue;
            }

            var start = tokens[end - 1].EndsPhrase ? end : end - 1;
            if (!(start > 0 && IsName(end) && IsName(start) && IsComma(text, tokens[start - 1])))
            {
                continue;
            }

            var from = tokens.FindLastIndex(start - 1, piece => piece.EndsSentence) + 1;
            if (from >= start)
            {
                continue;
            }

            // "That is great news, thank you for chasing it, Daniela": the last part speaks to the person.
            var clause = from;
            if (start - 1 > from && tokens.FindLastIndex(start - 2, start - 1 - from, piece => piece.EndsPhrase) is var mark && mark >= 0)
            {
                clause = mark + 1;
            }

            var sentence = low.AsSpan(clause, start - clause).ToArray();
            // "I met Priya, Marcus, and Daniela": a list has more than this one comma.
            if (!(clause == from ||
                  (low[clause] is "thanks" or "thank" or "you" or "your" or "can" or "could" or "will" or "would" or
                      "please" or "see" && !IsName(clause - 1))))
            {
                continue;
            }

            var speaks = sentence.FirstOrDefault() is "thanks" or "thank" ||
                sentence.Any(word => word is "you" or "your" or "you're" or "you’re" or "yours" or "you'll" or "you’ll");
            var joined = string.Join(' ', sentence);
            if (joined.StartsWith("love you", StringComparison.Ordinal))
            {
                continue;
            }

            if (Answers.Contains(joined) || (speaks && !Relations.Contains(low[start - 1])))
            {
                return (start, end - start + 1);
            }
        }

        return null;
    }

    private static readonly string[][] ThanksBeforeName = [["thanks"], ["thank", "you"], ["many", "thanks"], ["cheers"]];

    private static bool IsComma(string text, ScreenText.Piece token) => token.End < text.Length && text[token.End] == ',';

    private static bool IsList(List<ScreenText.Piece> tokens, string[] low, int end)
    {
        if (tokens[end].EndsSentence || end + 1 >= tokens.Count)
        {
            return false;
        }

        if (low[end + 1] == "and")
        {
            return true;
        }

        if (tokens[end + 1].Text.Length == 0 || !char.IsUpper(tokens[end + 1].Text[0]) || SpeaksToYou.Contains(low[end + 1]))
        {
            return false;
        }

        return tokens[end + 1].EndsPhrase || (end + 2 < low.Length && low[end + 2] == "and");
    }
}
