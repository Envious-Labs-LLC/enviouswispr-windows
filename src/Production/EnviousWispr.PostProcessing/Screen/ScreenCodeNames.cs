using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Learning;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The questions about code names in one text, and the changes that need none.</summary>
public sealed class ScreenCodeDraft
{
    internal ScreenCodeDraft(IReadOnlyList<LearnedWordCheckQuestion> questions, List<ScreenNameEdit> sure)
    {
        Questions = questions;
        Sure = sure;
    }

    public IReadOnlyList<LearnedWordCheckQuestion> Questions { get; }

    internal List<ScreenNameEdit> Sure { get; }
}

/// <summary>
/// Finds the words of a finished text that could mean a code name in the window: "retry count" beside
/// <c>retryCount</c>. The same words are often normal words, so each place becomes a question for a small model, and
/// <see cref="Finish"/> turns its answers into edits. A port of the macOS <c>ScreenCodeNames</c>.
/// </summary>
/// <remarks>The model learned with exactly these places, numbers and lines. A change here needs a new training.</remarks>
public sealed partial class ScreenCodeNames
{
    /// <summary>How alike a name and its plural are. No other place gets this number.</summary>
    private const double Plural = 0.99;

    // A speech engine and a name can write the same word in two ways.
    private static readonly Dictionary<string, string> SaidAs = new(StringComparer.Ordinal)
    {
        ["q"] = "queue", ["okay"] = "ok", ["colour"] = "color", ["jason"] = "json", ["zero"] = "0", ["one"] = "1",
        ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8",
        ["nine"] = "9", ["ten"] = "10",
    };

    // Letters that sound alike become one letter. The order counts.
    private static readonly (string Letters, string Sound)[] Sounds =
    [
        ("ph", "f"), ("ck", "k"), ("sch", "sk"), ("tch", "C"), ("ch", "C"), ("sh", "S"), ("th", "T"),
        ("gh", ""), ("kn", "n"), ("wr", "r"), ("qu", "kw"), ("x", "ks"), ("dge", "J"), ("ce", "se"),
        ("ci", "si"), ("cy", "sy"), ("c", "k"), ("q", "k"), ("z", "s"), ("ge", "Je"), ("gi", "Ji"),
        ("v", "f"), ("d", "t"), ("b", "p"),
    ];

    private readonly List<Name> _names;

    public ScreenCodeNames(IReadOnlyList<ScreenItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var places = new Dictionary<string, (int Marks, string Line)>(StringComparer.Ordinal);
        foreach (var line in items.SelectMany(item => item.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
        {
            var marks = line.Count(character => "(){}=;:<>[]_.`".Contains(character, StringComparison.Ordinal));
            foreach (Match match in NameRegex().Matches(line))
            {
                if (!IsCode(match, line))
                {
                    continue;
                }

                // The line that looks most like code tells the model most.
                if (!places.TryGetValue(match.Value, out var held) || marks > held.Marks)
                {
                    places[match.Value] = (marks, line);
                }
            }
        }

        _names = [.. places.Select(place => Name.Make(place.Key, place.Value.Line))];
    }

    /// <summary>True when the window shows no code name.</summary>
    public bool IsEmpty => _names.Count == 0;

    /// <param name="text">The text that would be written without the code names.</param>
    /// <param name="before">The same words before the AI polish, which can write a name in its own way.</param>
    /// <param name="saved">The words the user added.</param>
    /// <param name="kept">Places that somebody else already changes (file names).</param>
    public ScreenCodeDraft Draft(
        string text, string? before, IReadOnlyCollection<string>? saved, IReadOnlyList<ScreenSpan>? kept = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var places = _names.Count == 0 ? [] : Places(text);
        if (places.Count == 0)
        {
            return new ScreenCodeDraft([], []);
        }

        var spokenFirst = (before ?? text).ToLowerInvariant();
        List<ScreenSpan> held = [.. kept ?? []];
        if (saved is { Count: > 0 })
        {
            held.AddRange(ScreenText.Places(saved.Select(ScreenText.Plain).ToHashSet(StringComparer.Ordinal), text));
        }

        // "Caf" in "Café" is no word.
        held.AddRange(WordRuns(text).Where(run => run.Any).Select(run => run.Span));

        // One spoken word never changes: "retrycount" may be what the user wants.
        var open = places
            .Where(place => place.Pieces.Skip(1).Any(piece => piece.IsNewWord) &&
                !held.Any(span => span.Overlaps(place.Span)) &&
                !IsWritten(place.Span, text))
            .ToList();
        var questions = open.Select((place, index) => Question(index + 1, place, text)).ToList();
        var sure = places
            .Where(place => IsRewritten(place, text, spokenFirst) && !held.Any(span => span.Overlaps(place.Span)))
            .Select(place => new ScreenNameEdit(place.Span, text[place.Span.Start..place.Span.End], place.Name.Shown))
            .ToList();
        return new ScreenCodeDraft(questions, sure);
    }

    /// <summary>The edits from left to right, never overlapping.</summary>
    public static IReadOnlyList<ScreenNameEdit> Finish(ScreenCodeDraft draft, IReadOnlyList<LearnedWordCheckDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(decisions);
        var answers = decisions
            .Where(decision => decision.Approved && decision.Score is not null)
            .Select(decision => (Question: draft.Questions.FirstOrDefault(q => q.Id == decision.QuestionId), decision.Score))
            .Where(answer => answer.Question?.Code is { Numbers.Count: > 0 })
            .Select(answer =>
            {
                var question = answer.Question!;
                var likeness = question.Code!.Numbers[0];
                var length = question.OriginalSpan.EnumerateRunes().Count();
                return (Question: question, Likeness: likeness, Rank: (Rounded(likeness, 2), length, answer.Score!.Value, -question.Id));
            })
            .OrderByDescending(answer => answer.Rank)
            .ToList();

        var edits = new List<ScreenNameEdit>(draft.Sure);
        foreach (var (question, likeness, _) in answers)
        {
            var span = new ScreenSpan(question.RangeStart, question.RangeStart + question.RangeLength);
            if (edits.Any(edit => edit.Span.Overlaps(span)))
            {
                continue;
            }

            var heard = question.OriginalSpan;
            var ending = EndingRegex().Match(heard);
            var shown = question.Word + (ending.Success ? ending.Value : likeness == Plural ? "s" : "");
            edits.Add(new ScreenNameEdit(span, heard, shown));
        }

        // "build-caches" beside `build-cache` was written well already.
        return [.. edits.Where(edit => edit.Heard != edit.Shown).OrderBy(edit => edit.Span.Start)];
    }

    // MARK: the names in the window

    // Two to six parts, written in a way that nobody writes in a normal sentence.
    private static bool IsCode(Match match, string line)
    {
        var name = match.Value;
        if (name.Length < 5 || !SignsRegex().IsMatch(name))
        {
            return false;
        }

        var parts = PartRegex().Matches(name);
        if (parts.Count > 6 || parts.Count(part => char.IsAsciiLetter(part.Value[0])) < 2)
        {
            return false;
        }

        if (FormOf(name) != "kebab")
        {
            return true;
        }

        // "well-known" is a normal word, but `retry-count` between code marks is a name.
        var before = line[..match.Index];
        var after = line[(match.Index + match.Length)..];
        return !name.Any(char.IsAsciiLetterUpper) &&
            ((before.Length > 0 && "`'\"$<@#=:(){}[]/.\\".Contains(before[^1], StringComparison.Ordinal)) ||
             (after.Length > 0 && "`$<@#=({}[]/\\".Contains(after[0], StringComparison.Ordinal)) ||
             before.EndsWith("--", StringComparison.Ordinal) ||
             (before.All(char.IsWhiteSpace) && after.All(char.IsWhiteSpace)));
    }

    private static string FormOf(string name)
    {
        if (name.Contains('_', StringComparison.Ordinal))
        {
            return name.Any(char.IsAsciiLetterLower) ? "snake" : "upper snake";
        }

        return name.Contains('-', StringComparison.Ordinal) ? "kebab" : char.IsUpper(name[0]) ? "pascal" : "camel";
    }

    // MARK: the places in a text

    private List<Place> Places(string text)
    {
        var pieces = PiecesOf(text);
        var best = new List<Place>();
        for (var first = 0; first < pieces.Count; first++)
        {
            var letters = new StringBuilder();
            var hasComma = false;
            for (var last = first; last < Math.Min(first + 8, pieces.Count); last++)
            {
                if (last > first && (pieces[last].IsNewSentence || pieces[last].IsAfterSign))
                {
                    break;
                }

                hasComma = hasComma || (last > first && pieces[last].IsAfterComma);
                letters.Append(pieces[last].Heard);
                var heard = new Word(letters.ToString());
                Word? sound = null;
                foreach (var name in _names)
                {
                    if (Math.Abs(last - first + 1 - name.Parts.Count) > 3 ||
                        Likeness(heard, name, ref sound) is not { } likeness ||
                        (hasComma && likeness < 0.97))
                    {
                        continue;
                    }

                    var span = new ScreenSpan(pieces[first].Span.Start, pieces[last].Span.End);
                    var place = new Place(
                        name,
                        pieces.GetRange(first, last - first + 1),
                        span,
                        Rounded(likeness, 3),
                        text[span.Start..span.End].EnumerateRunes().Count());

                    // The shorter one of two that are as much alike.
                    bool IsRival(Place other) => other.Name.Shown == place.Name.Shown && other.Span.Overlaps(span);
                    if (best.Where(IsRival).All(other =>
                            (place.Likeness, -place.Length).CompareTo((other.Likeness, -other.Length)) > 0))
                    {
                        best.RemoveAll(IsRival);
                        best.Add(place);
                    }
                }
            }
        }

        return [.. best
            .OrderBy(place => place.Span.Start)
            .ThenBy(place => place.Span.End)
            .ThenBy(place => place.Name.Shown, StringComparer.Ordinal)];
    }

    private static List<Piece> PiecesOf(string text)
    {
        var end = 0;
        var pieces = new List<Piece>();
        foreach (Match match in PieceRegex().Matches(text))
        {
            var gap = text.AsSpan(end, match.Index - end);
            var isNewLine = ScreenText.HoldsLineBreak(text, new ScreenSpan(end, match.Index));
            end = match.Index + match.Length;
            var cut = match.Value.IndexOfAny(['\'', '’']);
            var word = cut < 0 ? match.Value : match.Value[..cut];
            pieces.Add(new Piece(
                new ScreenSpan(match.Index, end),
                HeardAs(word.ToLowerInvariant()),
                cut >= 0,
                !gap.IsEmpty,
                gap.ContainsAny(".?!;") || isNewLine,
                gap.ContainsAny(",:"),
                HoldsSign(gap)));
        }

        return pieces;
    }

    // "retry + count" is a sum and "retry/count" a path: only a space, a hyphen or the marks of a sentence can stand
    // between the words of one name. Windows is stricter than macOS here.
    private static bool HoldsSign(ReadOnlySpan<char> gap)
    {
        foreach (var character in gap)
        {
            if (!char.IsWhiteSpace(character) && !".?!;,:-_'’".Contains(character, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Every run of letters and numbers, with whether it holds a letter or number beyond ASCII.
    private static IEnumerable<(ScreenSpan Span, bool Any)> WordRuns(string text)
    {
        var start = -1;
        var beyond = false;
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
            {
                if (start < 0)
                {
                    start = index;
                    beyond = false;
                }

                beyond |= !rune.IsAscii;
            }
            else if (start >= 0 && IsMark(rune))
            {
                // An accent written as its own sign belongs to the letter before it.
                beyond = true;
            }
            else if (start >= 0)
            {
                yield return (new ScreenSpan(start, index), beyond);
                start = -1;
            }

            index += rune.Utf16SequenceLength;
        }

        if (start >= 0)
        {
            yield return (new ScreenSpan(start, index), beyond);
        }
    }

    private static bool IsMark(Rune rune) => Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // The text already has the name, or the place stands inside a piece of code.
    private bool IsWritten(ScreenSpan span, string text) =>
        _names.Any(name => name.Shown == text[span.Start..span.End]) ||
        CodeRegex().IsMatch(WordAround(span, text));

    // The user said "start upload", the window has startUpload, and the AI polish made StartUpload of it.
    // A word that was heard as one ("YouTube") stays, and so does one that the window shows too.
    private bool IsRewritten(Place place, string text, string before)
    {
        var said = text[place.Span.Start..place.Span.End];
        return place.Likeness == 1 && place.Pieces.Count > 1 && place.Name.Shown != said &&
            !said.Any(character => char.IsWhiteSpace(character) || character == '-') &&
            WordAround(place.Span, text).Trim('`') == said &&
            _names.Count(name => name.Key.Letters == place.Name.Key.Letters) == 1 &&
            !before.Contains(said.ToLowerInvariant(), StringComparison.Ordinal);
    }

    // All that stands around a place up to the next space, without the marks of a sentence.
    private static string WordAround(ScreenSpan span, string text)
    {
        var start = span.Start;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        var end = span.End;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return PossessiveRegex().Replace(text[start..end], "").Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')');
    }

    private static LearnedWordCheckQuestion Question(int id, Place place, string text)
    {
        var (contextStart, contextLength) =
            LearnedWordCandidates.SentenceWindow(text, place.Span.Start, place.Span.End - place.Span.Start);
        return new LearnedWordCheckQuestion(
            id, text, place.Span.Start, place.Span.End - place.Span.Start, contextStart, contextLength, place.Name.Shown)
        {
            Code = Facts(place, text),
        };
    }

    private static CodeNameFacts Facts(Place place, string text)
    {
        var name = place.Name;
        var said = text[place.Span.Start..place.Span.End];
        var beforeIndex = place.Span.Start - 1;
        while (beforeIndex >= 0 && char.IsWhiteSpace(text[beforeIndex]))
        {
            beforeIndex--;
        }

        var isInside = beforeIndex >= 0 &&
            (char.IsAsciiLetter(text[beforeIndex]) || "0123456789,:;)\"'".Contains(text[beforeIndex], StringComparison.Ordinal));
        var isCapital = char.IsUpper(said[0]);
        var others = place.Pieces.Skip(1).Where(piece => piece.IsNewWord).ToList();
        var isTitle = others.All(piece => char.IsUpper(text[piece.Span.Start])) && (isCapital || !isInside);
        var heard = Plain(said);
        var shown = Plain(name.Words);
        var note = new StringBuilder(FormOf(name.Shown));
        var (soundLikeness, sameConsonants) = (1.0, true);
        if (place.Likeness < 0.97)
        {
            var near = ScreenNameSound.Compare(said, name.Words);
            (soundLikeness, sameConsonants) = (near.Likeness, near.SameConsonants);
            foreach (var signs in new[] { near.Heard, near.Shown })
            {
                note.Append(" | ").Append(string.Join(' ', signs.EnumerateRunes().Select(rune => rune.ToString())));
            }
        }

        static double Flag(bool fact) => fact ? 1 : 0;
        var isPlural = place.Likeness == Plural;
        return new CodeNameFacts(
            name.Words,
            name.Line,
            note.ToString(),
            [
                place.Likeness,
                Flag(place.Pieces.Select(piece => piece.Heard).SequenceEqual(name.Parts, StringComparer.Ordinal)),
                Flag(isPlural),
                Flag(!isPlural && place.Pieces[^1].HasEnding),
                Flag(isInside && isCapital),
                name.Parts.Count / 4.0,
                Flag(said.Contains('-', StringComparison.Ordinal)),
                Flag(others.Count + 1 != name.Parts.Count),
                Flag(isTitle),
                Rounded(Alike(heard, shown), 3),
                Rounded(Alike(SoundOf(heard), SoundOf(shown)), 3),
                Flag(heard.Letters.FirstOrDefault() == shown.Letters.FirstOrDefault()),
                soundLikeness,
                Flag(sameConsonants),
            ]);
    }

    // MARK: how alike

    // 1 for the same letters, null for another word. The sound is the one of the heard letters, made at the first need.
    private static double? Likeness(Word heard, Name name, ref Word? sound)
    {
        var said = heard.Letters;
        var key = name.Key.Letters;
        if ((double)Math.Min(said.Length, key.Length) / Math.Max(said.Length, key.Length) < 0.6 ||
            BitOperations.PopCount(heard.Kinds & name.Key.Kinds) * 2 < BitOperations.PopCount(heard.Kinds | name.Key.Kinds))
        {
            return null;
        }

        if (said == key)
        {
            return 1;
        }

        if (said.EndsWith('s') && said.AsSpan(0, said.Length - 1).SequenceEqual(key))
        {
            return Plural;
        }

        if (key.EndsWith('s') && key.AsSpan(0, key.Length - 1).SequenceEqual(said))
        {
            return 0.97;
        }

        static double Both(double letters, double sounds) => (letters + sounds) / 2 * 0.97;
        var most = heard.MostAlike(name.Key);
        var own = sound ?? SoundOf(heard);
        sound = own;
        if (Both(most, own.MostAlike(name.Sound)) < 0.66)
        {
            return null;
        }

        var sounds = Alike(own, name.Sound);
        if (Both(most, sounds) < 0.66)
        {
            return null;
        }

        var letters = Alike(heard, name.Key);
        var all = Both(letters, sounds);
        if (letters < 0.5 || all < 0.66)
        {
            return null;
        }

        if (sounds >= 0.85)
        {
            return all;
        }

        // Each word of the name was heard at least in part, and no whole other word stands between them.
        var way = WayFrom(said, key);
        var start = 0;
        foreach (var part in name.Parts)
        {
            var bits = start >= 64 ? 0UL : way.Heard >> start;
            if (part.Length < 64)
            {
                bits &= (1UL << part.Length) - 1;
            }

            start += part.Length;
            if (BitOperations.PopCount(bits) < Math.Max(1, 0.4 * part.Length))
            {
                return null;
            }
        }

        return way.MostExtra < 4 ? all : null;
    }

    // How alike two words are: 1 less the part of the letters that change.
    private static double Alike(Word one, Word other)
    {
        var row = new int[other.Letters.Length + 1];
        for (var index = 0; index < row.Length; index++)
        {
            row[index] = index;
        }

        foreach (var letter in one.Letters)
        {
            var corner = row[0];
            row[0]++;
            for (var at = 0; at < other.Letters.Length; at++)
            {
                var above = row[at + 1];
                row[at + 1] = Math.Min(Math.Min(above + 1, row[at] + 1), corner + (letter == other.Letters[at] ? 0 : 1));
                corner = above;
            }
        }

        return 1 - (double)row[^1] / Math.Max(Math.Max(one.Letters.Length, row.Length - 1), 1);
    }

    // The cheapest way to make the name from the heard letters, up to one letter of each.
    private readonly record struct Way(int Cost, ulong Heard, int Extra, int MostExtra)
    {
        public Way Step(int cost = 1, ulong heard = 0, bool isExtra = false)
        {
            var extra = isExtra ? Extra + 1 : 0;
            return new Way(Cost + cost, Heard | heard, extra, Math.Max(MostExtra, extra));
        }
    }

    private static Way WayFrom(string said, string name)
    {
        var row = new Way[name.Length + 1];
        for (var index = 0; index < row.Length; index++)
        {
            row[index] = new Way(index, 0, 0, 0);
        }

        foreach (var letter in said)
        {
            var corner = row[0];
            row[0] = corner.Step(isExtra: true);
            for (var at = 0; at < name.Length; at++)
            {
                var best = letter == name[at] ? corner.Step(0, at < 64 ? 1UL << at : 0) : corner.Step();
                corner = row[at + 1];
                // Of equal ways the first one counts.
                var extra = corner.Step(isExtra: true);
                if (extra.Cost < best.Cost)
                {
                    best = extra;
                }

                var missing = row[at].Step();
                if (missing.Cost < best.Cost)
                {
                    best = missing;
                }

                row[at + 1] = best;
            }
        }

        return row[name.Length];
    }

    private static string HeardAs(string word) => SaidAs.GetValueOrDefault(word, word);

    private static Word Plain(string text) =>
        new(new string([.. text.ToLowerInvariant().Where(c => char.IsAsciiDigit(c) || char.IsAsciiLetterLower(c))]));

    // The first sound of a word and the consonants behind it.
    private static Word SoundOf(Word word)
    {
        var letters = new StringBuilder(word.Letters);
        foreach (var (from, sound) in Sounds)
        {
            var at = 0;
            while (at < letters.Length)
            {
                var place = IndexOf(letters, from[0], at);
                if (place < 0)
                {
                    break;
                }

                var isHere = StartsAt(letters, place, from);
                if (isHere)
                {
                    letters.Remove(place, from.Length).Insert(place, sound);
                }

                at = place + (isHere ? sound.Length : 1);
            }
        }

        var kept = new StringBuilder(letters.Length);
        for (var at = 0; at < letters.Length; at++)
        {
            if (at == 0 || (letters[at] != letters[at - 1] && !"aeiouywh".Contains(letters[at], StringComparison.Ordinal)))
            {
                kept.Append(letters[at]);
            }
        }

        return new Word(kept.ToString());
    }

    private static int IndexOf(StringBuilder text, char value, int from)
    {
        for (var index = from; index < text.Length; index++)
        {
            if (text[index] == value)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool StartsAt(StringBuilder text, int at, string value)
    {
        if (at + value.Length > text.Length)
        {
            return false;
        }

        for (var index = 0; index < value.Length; index++)
        {
            if (text[at + index] != value[index])
            {
                return false;
            }
        }

        return true;
    }

    // As Python rounds: 0.985 is a little less than it looks, so it becomes 0.98.
    private static double Rounded(double value, int digits) =>
        double.Parse(
            value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);

    /// <summary>Small letters and digits, and one bit for each kind of them.</summary>
    private sealed class Word
    {
        public Word(string letters)
        {
            Letters = letters;
            foreach (var letter in letters)
            {
                Kinds |= 1UL << (letter < 58 ? letter - 48 : letter & 63);
            }
        }

        public string Letters { get; }

        public ulong Kinds { get; }

        // How alike two words are at most. It costs far less than to compare them letter by letter.
        public double MostAlike(Word other)
        {
            var changes = Math.Max(
                Math.Abs(Letters.Length - other.Letters.Length),
                Math.Max(BitOperations.PopCount(Kinds & ~other.Kinds), BitOperations.PopCount(other.Kinds & ~Kinds)));
            return 1 - (double)changes / Math.Max(Math.Max(Letters.Length, other.Letters.Length), 1);
        }
    }

    /// <summary>A visible name with all that a comparison needs.</summary>
    private sealed record Name(string Shown, string Line, string Words, IReadOnlyList<string> Parts, Word Key, Word Sound)
    {
        public static Name Make(string shown, string line)
        {
            var words = PartRegex().Matches(shown).Select(match => match.Value.ToLowerInvariant()).ToList();
            var parts = words.Select(HeardAs).ToList();
            var key = new Word(string.Concat(parts));
            return new Name(shown, Excerpt(line, shown), string.Join(' ', words), parts, key, SoundOf(key));
        }

        // The model reads at most 110 letters of a window line.
        private static string Excerpt(string line, string name)
        {
            var at = line.IndexOf(name, StringComparison.Ordinal);
            var before = at < 0 ? 0 : line[..at].EnumerateRunes().Count();
            var all = line.EnumerateRunes().ToList();
            var start = Math.Max(0, Math.Min(before - ((110 - name.Length) >> 1), all.Count - 110));
            return string.Concat(all.Skip(start).Take(110).Select(rune => rune.ToString()));
        }
    }

    private readonly record struct Piece(
        ScreenSpan Span, string Heard, bool HasEnding, bool IsNewWord, bool IsNewSentence, bool IsAfterComma,
        bool IsAfterSign);

    private sealed record Place(Name Name, List<Piece> Pieces, ScreenSpan Span, double Likeness, int Length);

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]*(?:[_-][A-Za-z0-9]+)*|_[A-Za-z0-9_]+", RegexOptions.CultureInvariant, 200)]
    private static partial Regex NameRegex();

    // "parseJSONFile2" is parse, JSON, File and 2.
    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|[0-9]+", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PartRegex();

    // A spoken word with its "'s" or "’ll", or a part of a written one: "drainQ" has two.
    [GeneratedRegex(@"(?=[A-Za-z0-9])(?:[A-Z0-9]|[a-z](?![A-Z]))*(?:[a-z](?=[A-Z])|['’](?:s|re|ve|ll|d|t|m)\b)?", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PieceRegex();

    [GeneratedRegex(@"[A-Za-z0-9]_+[A-Za-z0-9]|[a-z0-9][A-Z]|[A-Z]{2}[a-z]|-", RegexOptions.CultureInvariant, 200)]
    private static partial Regex SignsRegex();

    [GeneratedRegex(@"_|[a-z][A-Z]\w*[a-z]|=|\w/\w|\w\.\w|\(\)|`|--", RegexOptions.CultureInvariant, 200)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"['’]s\b", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PossessiveRegex();

    [GeneratedRegex(@"['’]\w+$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex EndingRegex();
}
