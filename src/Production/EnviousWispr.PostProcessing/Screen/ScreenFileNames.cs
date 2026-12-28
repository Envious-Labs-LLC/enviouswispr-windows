using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// The file names that a window shows, to write a spoken one as it is shown: "session store dot swift"
/// becomes <c>SessionStore.swift</c>. Port of macOS <c>ScreenFileNames</c>.
/// </summary>
/// <remarks>
/// A name counts only when it was said together with its ending, and only when one visible file fits clearly
/// better than every other. Else the words stay as they were spoken.
/// </remarks>
public sealed partial class ScreenFileNames
{
    private sealed record FileName(string Shown, string[] Stem, string Ending, string Key)
    {
        public int Length => Key.Length;

        /// <summary>Of two spellings of one name: how much this one looks like the name of a file.</summary>
        public int Likelihood =>
            (Shown.Contains(' ') ? 0 : 1) + (Shown.EndsWith("." + Ending, StringComparison.Ordinal) ? 1 : 0);
    }

    private static readonly FrozenSet<string> Months = new[]
    {
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november",
        "december", "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "sept", "oct", "nov", "dec",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly List<FileName> _files = [];

    public ScreenFileNames(IEnumerable<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in texts.SelectMany(text => text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)))
        {
            if (!line.Contains('.'))
            {
                continue;
            }

            foreach (var shown in Names(line))
            {
                if (known.Add(shown))
                {
                    Add(shown);
                }
            }
        }
    }

    public bool IsEmpty => _files.Count == 0;

    private void Add(string shown)
    {
        var dot = shown.LastIndexOf('.');
        if (dot < 0)
        {
            return;
        }

        var stem = Spoken([.. Parts(shown[..dot]).Select(part => (part, 0))]).Select(part => part.Text).ToArray();
        var ending = shown[(dot + 1)..];
        var key = string.Concat(stem);
        // "a.m" is no file.
        if (key.Length == 0 || (ending.Length <= 1 && key.Length <= 1))
        {
            return;
        }

        var file = new FileName(shown, stem, ending.ToLowerInvariant(), key);
        // The text box can still hold what was pasted before: "package.JSON" beside the file `package.json`.
        var same = _files.Where(other => other.Key == file.Key && other.Ending == file.Ending).ToList();
        if (same.Any(other => other.Likelihood > file.Likelihood))
        {
            return;
        }

        if (same.Any(other => other.Likelihood < file.Likelihood))
        {
            _files.RemoveAll(same.Contains);
        }

        _files.Add(file);
    }

    /// <summary>What changes in <paramref name="text"/>, from left to right.</summary>
    /// <param name="text">The text that will be written.</param>
    /// <param name="before">The same words before the AI polish, which may take a number or a word out of a name.</param>
    /// <param name="saved">The words the user added. A name on screen never replaces one.</param>
    public IReadOnlyList<ScreenEdit> Edits(string text, string? before = null, IReadOnlyCollection<string>? saved = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        saved ??= [];
        if (_files.Count == 0)
        {
            return [];
        }

        var found = Matches(text);
        if (before is not null && before != text)
        {
            var said = Matches(before).Select(match => match.File).ToList();
            foreach (var file in said.Where(file => !found.Any(match => match.File == file)).ToList())
            {
                if (Remains(file, text) is not { } rest)
                {
                    continue;
                }

                var taken = found.Where(match => match.Span.Overlaps(rest.Span)).ToList();
                if (taken.Any(match => said.Contains(match.File)))
                {
                    continue;
                }

                found.RemoveAll(match => match.Span.Overlaps(rest.Span));
                found.Add(rest);
            }
        }

        var own = saved.Select(word => string.Concat(Parts(word))).Where(word => word.Length > 0).ToList();
        var phrases = ScreenText.Places(saved.Select(ScreenText.Plain).ToHashSet(StringComparer.Ordinal), text);
        var edits = new List<ScreenEdit>();
        foreach (var match in found.OrderBy(match => match.Span.Start))
        {
            var said = string.Concat(Words(text[match.Span.Start..match.Span.End]).SelectMany(word => word.Parts));
            var shown = string.Concat(Parts(match.File.Shown));
            if (own.Any(word => said.Contains(word, StringComparison.Ordinal) && !shown.Contains(word, StringComparison.Ordinal)))
            {
                continue;
            }

            // "Open Brian Keller dot swift" with `Kellar.swift`: only a part of the saved phrase is said here.
            if (phrases.Any(phrase =>
                    phrase.Overlaps(match.Span) &&
                    !shown.Contains(
                        string.Concat(Parts(text[Math.Max(phrase.Start, match.Span.Start)..Math.Min(phrase.End, match.Span.End)])),
                        StringComparison.Ordinal)))
            {
                continue;
            }

            var span = WithCodeMarks(match.Span, text);
            if (text[span.Start..span.End] != match.File.Shown)
            {
                edits.Add(new ScreenEdit(span, match.File.Shown));
            }
        }

        return edits;
    }

    /// <summary>The AI polish puts a file name between backticks now and then. Nobody said them.</summary>
    private static ScreenSpan WithCodeMarks(ScreenSpan span, string text) =>
        span.Start > 0 && span.End < text.Length && text[span.Start - 1] == '`' && text[span.End] == '`'
            ? new ScreenSpan(span.Start - 1, span.End + 1)
            : span;

    private sealed record Match(FileName File, ScreenSpan Span, int Next, bool IsExact, double Score)
    {
        /// <summary>Of two names that both fit as they are, the longer one was said.</summary>
        public (int, double) Rank => (IsExact ? File.Length : 0, Score);
    }

    private static bool Outranks((int Length, double Score) a, (int Length, double Score) b) =>
        a.Length != b.Length ? a.Length > b.Length : a.Score > b.Score;

    private List<Match> Matches(string text)
    {
        var words = Words(text);
        var found = new List<Match>();
        var free = 0;
        foreach (var ending in Endings(words))
        {
            if (ending.StemEnd < free || Best(ending, words, free) is not { } match)
            {
                continue;
            }

            // "Node.js" is spoken of far more often than a file of that name is.
            if (match.File.Ending == "js" && ScreenFileEndings.ScriptProducts.Contains(match.File.Key))
            {
                continue;
            }

            found.Add(match);
            free = match.Next;
        }

        return found;
    }

    private Match? Best(Ending ending, List<Word> words, int free)
    {
        var fits = new Dictionary<string, (Reading Reading, double Fit)>(StringComparer.Ordinal);
        foreach (var name in _files.Select(file => file.Ending).Distinct(StringComparer.Ordinal))
        {
            foreach (var reading in ending.Readings)
            {
                var fit = ScreenFileEndings.Fit(reading.Said, name, strict: !ending.IsMarked);
                if (fit > (fits.TryGetValue(name, out var known) ? known.Fit : 0))
                {
                    fits[name] = (reading, fit);
                }
            }
        }

        if (fits.Count == 0)
        {
            return null;
        }

        var said = ending.Stem(words, free);
        var texts = said.Select(part => part.Text).ToArray();
        // A name begins with a word: "stringUtils.ts" is not `utils.ts`.
        var begins = said.Select((part, i) => i == 0 || part.Word != said[i - 1].Word).ToArray();
        Match? top = null;
        Match? second = null;
        foreach (var file in _files)
        {
            if (!fits.TryGetValue(file.Ending, out var fit))
            {
                continue;
            }

            if (!ending.IsMarked &&
                !(file.Stem.Length < 2 ? ScreenFileEndings.SaidWithoutDot : ScreenFileEndings.LongSaidWithoutDot).Contains(file.Ending))
            {
                continue;
            }

            if (Likeness(texts, file, begins, exactly: !ending.IsMarked) is not { } likeness)
            {
                continue;
            }

            var first = said[said.Count - likeness.Count].Word;
            if (!ending.IsMarked && fit.Reading.Said == "jason" && !IsSettingsFile(file, first, words))
            {
                continue;
            }

            var match = new Match(
                file, new ScreenSpan(words[first].Start, words[fit.Reading.Last].End),
                fit.Reading.Last + 1, likeness.Likeness == 1, likeness.Likeness * fit.Fit);
            if (Outranks(match.Rank, top?.Rank ?? (0, 0)))
            {
                (top, second) = (match, top);
            }
            else if (Outranks(match.Rank, second?.Rank ?? (0, 0)))
            {
                second = match;
            }
        }

        if (top is null || second is null || second.Rank.Item1 != top.Rank.Item1)
        {
            return top;
        }

        return top.Score - second.Score >= 0.05 ? top : null;
    }

    /// <summary>
    /// Whether "package Jason" is a file and not a person: "contact Jason" and "the package Jason sent" are
    /// about somebody.
    /// </summary>
    private static bool IsSettingsFile(FileName file, int first, List<Word> words)
    {
        if (!ScreenFileEndings.SaidAsJason.Contains(file.Key))
        {
            return false;
        }

        // "The large brown package Jason sent", but "check the version in package Jason".
        for (var i = first - 1; i >= 0; i--)
        {
            var word = words[i];
            if (word.EndsPhrase || word.IsDeterminer || word.StartsPlace)
            {
                return word.EndsPhrase || !word.IsDeterminer;
            }
        }

        return true;
    }

    /// <summary>What the AI polish left of a name that was said: "drop flags.SQL" of <c>0042_drop_flags.sql</c>.</summary>
    private static Match? Remains(FileName file, string text)
    {
        var words = Words(text);
        Match? top = null;
        foreach (var ending in Endings(words).Where(ending => ending.IsMarked))
        {
            Reading? found = null;
            foreach (var reading in ending.Readings)
            {
                if (ScreenFileEndings.Fit(reading.Said, file.Ending) > 0)
                {
                    found = reading;
                    break;
                }
            }

            if (found is not { } said)
            {
                continue;
            }

            var stem = ending.Stem(words, 0);
            var taken = new List<(string Text, int Word)>();
            for (var i = stem.Count - 1; i >= 0 && file.Stem.Contains(stem[i].Text); i--)
            {
                taken.Add(stem[i]);
            }

            var score = (double)taken.Sum(part => part.Text.Length) / file.Length;
            if (taken.Count == 0 || score <= (top?.Score ?? 0.4) || score >= 1)
            {
                continue;
            }

            top = new Match(
                file, new ScreenSpan(words[taken[^1].Word].Start, words[said.Last].End), said.Last + 1, false, score);
        }

        return top;
    }

    /// <summary>
    /// How many of the last parts of <paramref name="said"/> are the name of <paramref name="file"/>, and how
    /// alike they are: 1 for the same letters and numbers. Null when it is another file.
    /// </summary>
    /// <remarks>
    /// The words are laid side by side, and each one must sound like its partner: "rota february" shares most
    /// letters with <c>rota_january</c> and is another file. A speech engine may cut one word in two, or join two.
    /// </remarks>
    private static (int Count, double Likeness)? Likeness(string[] said, FileName file, bool[] begins, bool exactly)
    {
        var letters = 0;
        for (var count = 1; count <= said.Length; count++)
        {
            letters += said[^count].Length;
            if (letters == file.Length && begins[^count] && string.Concat(said[^count..]) == file.Key)
            {
                return (count, 1);
            }

            if (letters >= file.Length)
            {
                break;
            }
        }

        if (exactly || file.Length < 5)
        {
            return null;
        }

        var stem = file.Stem;
        var most = Math.Min(said.Length, (stem.Length * 2) + 1);
        // best[i, j]: the last i said parts are the last j parts of the name.
        var best = new double[most + 1, stem.Length + 1];
        for (var i = 0; i <= most; i++)
        {
            for (var j = 0; j <= stem.Length; j++)
            {
                best[i, j] = -1;
            }
        }

        best[0, 0] = 0;
        ReadOnlySpan<(int Heard, int Shown)> steps = [(1, 1), (2, 1), (1, 2), (3, 1)];
        for (var i = 0; i < most; i++)
        {
            for (var j = 0; j < stem.Length; j++)
            {
                if (best[i, j] < 0)
                {
                    continue;
                }

                foreach (var (heard, shown) in steps)
                {
                    if (i + heard > most || j + shown > stem.Length)
                    {
                        continue;
                    }

                    var (a, b) = (said.Length - i, stem.Length - j);
                    var alike = WordLikeness(said[(a - heard)..a], stem[(b - shown)..b]);
                    if (alike <= 0)
                    {
                        continue;
                    }

                    var score = best[i, j] + (alike * stem[(b - shown)..b].Sum(part => part.Length));
                    best[i + heard, j + shown] = Math.Max(score, best[i + heard, j + shown]);
                }
            }
        }

        var top = 0;
        for (var count = 1; count <= most; count++)
        {
            if (begins[^count] && (top == 0 || best[top, stem.Length] < best[count, stem.Length]))
            {
                top = count;
            }
        }

        if (top == 0)
        {
            return null;
        }

        var likeness = Math.Min(0.99, best[top, stem.Length] / file.Length);
        return likeness >= 0.76 ? (top, likeness) : null;
    }

    private static double WordLikeness(string[] said, string[] stem)
    {
        var (heard, shown) = (string.Concat(said), string.Concat(stem));
        if (heard == shown)
        {
            return 1;
        }

        if (said.Concat(stem).Any(part => part.Length > 0 && char.IsNumber(part[0])))
        {
            return 0;
        }

        var alike = ScreenFileSound.Likeness(heard, shown);
        if (said.Length != 1 || stem.Length != 1)
        {
            if (alike < 0.7)
            {
                return 0;
            }

            // "runbook old" is not `runbook`: one of the words is the name already.
            var alone = said.Length > 1
                ? said.Select(part => ScreenFileSound.Likeness(part, shown))
                : stem.Select(part => ScreenFileSound.Likeness(heard, part));
            return alone.Any(value => value >= Math.Max(alike, 0.9)) ? 0 : alike;
        }

        // Two words that everybody knows are two words, unless they sound the same.
        var least = IsKnownWord(heard) && IsKnownWord(shown) ? 0.85 : 0.55;
        return alike >= least ? alike : 0;
    }

    /// <summary>
    /// An ordinary English word or a month. True as well when the list cannot be read: the words must then sound
    /// more alike. The macOS app asks its system word vectors here.
    /// </summary>
    private static bool IsKnownWord(string word) =>
        Months.Contains(word) || OrdinaryEnglishWords.Shared.Value is not { } words || OrdinaryEnglishWords.Contains(words, word);
}
