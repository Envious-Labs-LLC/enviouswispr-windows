using System.Text;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Learning;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>One change of a name, at a place of the text that was given to <see cref="ScreenSpelling.Draft"/>.</summary>
public sealed record ScreenNameEdit(ScreenSpan Span, string Heard, string Shown);

/// <summary>The text after the steps that need no question, and what is left to ask.</summary>
public sealed class ScreenNameDraft
{
    internal ScreenNameDraft(
        List<LearnedWordCheckQuestion> questions,
        List<ScreenSpan> spots,
        List<double> sureEnough,
        ScreenSpelling.Applied applied,
        ScreenNames.Saved saved)
    {
        Questions = questions;
        Spots = spots;
        SureEnough = sureEnough;
        Applied = applied;
        Saved = saved;
    }

    /// <summary>The text after the first two steps.</summary>
    public string Text => Applied.Text;

    /// <summary>A question reads the sentence of <see cref="Text"/>, or the one that was said before the AI polish.</summary>
    public IReadOnlyList<LearnedWordCheckQuestion> Questions { get; }

    /// <summary>For each question, the place in <see cref="Text"/> that it is about.</summary>
    internal IReadOnlyList<ScreenSpan> Spots { get; }

    /// <summary>For each question, how sure the name check must be.</summary>
    internal IReadOnlyList<double> SureEnough { get; }

    internal ScreenSpelling.Applied Applied { get; }

    internal ScreenNames.Saved Saved { get; }
}

/// <summary>
/// Spells the names in the finished text the way the window shows them. It runs after AI polish, so no word of the
/// screen reaches a polish engine. Port of macOS <c>ScreenSpelling</c>.
/// </summary>
/// <remarks>
/// Three steps, the surest first: the greeted receiver, the sure changes of <see cref="ScreenNames"/>, then one
/// yes/no question to the name check for each place that sounds a little like a visible name. Without a check, or
/// with a late or missing answer, the first two steps stand alone. At the end, a word beside the right half of a
/// visible full name becomes the other half when it sounds like it.
/// </remarks>
public sealed class ScreenSpelling
{
    private readonly ScreenNames _names;
    private readonly ScreenReceiver _receiver;

    public ScreenSpelling(IReadOnlyList<ScreenItem> items, bool codingApp, ScreenWordKnowledge words)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(words);
        _receiver = new ScreenReceiver(items, words);
        _names = new ScreenNames(
            items.Select(item => item.Text), codingApp, words, _receiver.Names, _receiver.IsMail);
    }

    /// <summary>True when nothing in the window can change a text or raise a question.</summary>
    public bool IsEmpty => _names.IsEmpty && _receiver.IsEmpty;

    /// <param name="text">The finished text.</param>
    /// <param name="saved">The words the user added. Another name on screen never replaces one.</param>
    /// <param name="kept">Places that somebody else already changes (file names). No edit and no question touches them.</param>
    /// <param name="before">The words before the AI polish, or null.</param>
    public ScreenNameDraft Draft(
        string text, IReadOnlyCollection<string>? saved, IReadOnlyList<ScreenSpan>? kept = null, string? before = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var own = new ScreenNames.Saved(saved ?? []);
        var titles = ScreenText.Pieces(text).Where(piece => ScreenNames.IsTitle(piece.Text))
            .Select(piece => new ScreenSpan(piece.Start, piece.End));
        List<ScreenSpan> held = [.. kept ?? [], .. own.Places(text), .. titles];
        var edits = new List<ScreenNameEdit>();
        if (_receiver.Greeted(text) is { } greeted && !held.Any(span => span.Overlaps(greeted.Span)))
        {
            var heard = text[greeted.Span.Start..greeted.Span.End];
            if (heard == greeted.Shown)
            {
                held.Add(greeted.Span);
            }
            else
            {
                edits.Add(new ScreenNameEdit(greeted.Span, heard, greeted.Shown));
            }
        }

        edits.AddRange(_names
            .Changes(text, own, [.. held, .. edits.Select(edit => edit.Span)], _receiver.OnlyWhenGreeted)
            .Select(change => new ScreenNameEdit(change.Span, text[change.Span.Start..change.Span.End], change.Shown)));
        var applied = Apply(edits, text, held);
        var drafted = applied.Text;
        var alike = _names.Alike(drafted, own, [.. applied.Places.Select(place => place.Drafted)]);
        var questions = alike.Select((like, index) =>
        {
            var (asked, spot) = SaidPlace(before, applied, like.Span) is { } said ? (before!, said) : (drafted, like.Span);
            var (start, length) = Sentence(asked, spot);
            return new LearnedWordCheckQuestion(
                index + 1, asked, spot.Start, spot.End - spot.Start, start, length, like.Shown);
        }).ToList();
        return new ScreenNameDraft(
            questions, [.. alike.Select(like => like.Span)], [.. alike.Select(like => like.SureEnough)], applied, own);
    }

    // Where the same words stand before the AI polish, when the polish wrote their sentence anew. It makes "Second, pay
    // Kuiva $1,800." the list line "- Pay Kuiva $1,800.", and the name check learned on spoken sentences: 0.98 becomes
    // 0.50. Only for a word that no dictionary has. A real name ("Petrov") may be somebody else than the visible
    // "Petrovic", and the spoken sentence makes the check surer of both.
    private ScreenSpan? SaidPlace(string? before, Applied applied, ScreenSpan span)
    {
        var heard = applied.Text[span.Start..span.End];
        if (before is null || _names.IsKnownSpelling(heard))
        {
            return null;
        }

        var given = applied.Edit(span, heard).Span;
        var words = new HashSet<string>([ScreenNameSound.Plain(heard)], StringComparer.Ordinal);
        var places = ScreenText.Places(words, applied.Given);
        var saidPlaces = ScreenText.Places(words, before);
        var index = places.IndexOf(given);
        // Said twice and written once: nobody knows which one this is.
        if (index < 0 || places.Count != saidPlaces.Count)
        {
            return null;
        }

        var said = saidPlaces[index];
        // The name check reads no capitals, so "joakim" that the polish wrote as "Joakim" is the same word.
        return before[said.Start..said.End].Equals(heard, StringComparison.OrdinalIgnoreCase) &&
            SentenceText(before, said) != SentenceText(applied.Given, given)
                ? said
                : null;

        static string SentenceText(string text, ScreenSpan spot)
        {
            var (start, length) = Sentence(text, spot);
            return text.Substring(start, length);
        }
    }

    /// <summary>The changes from left to right, never overlapping. Without decisions: the sure ones only.</summary>
    public IReadOnlyList<ScreenNameEdit> Finish(ScreenNameDraft draft, IReadOnlyList<LearnedWordCheckDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(decisions);
        var applied = draft.Applied;
        var edits = applied.Places.Select(place => place.Edit).OfType<ScreenNameEdit>().ToList();
        var taken = applied.Places.Select(place => place.Drafted).ToList();

        void Change(ScreenSpan span, string shown)
        {
            if (taken.Any(other => other.Overlaps(span)))
            {
                return;
            }

            taken.Add(span);
            edits.Add(applied.Edit(span, shown));
        }

        // The surest answer wins where two questions share a word.
        var scores = decisions.GroupBy(decision => decision.QuestionId)
            .ToDictionary(group => group.Key, group => group.First().Score);
        var answers = draft.Questions
            .Where(question => scores.GetValueOrDefault(question.Id) is { } score && score >= draft.SureEnough[question.Id - 1])
            .Select(question => (Spot: draft.Spots[question.Id - 1], Shown: question.Word, Score: scores[question.Id]!.Value))
            .ToList();
        foreach (var (spot, shown, _) in answers.OrderByDescending(answer => answer.Score))
        {
            if (answers.Any(other => other.Spot.Overlaps(spot) && NobodyKnows(shown, other.Shown)))
            {
                continue;
            }

            if (draft.Saved.SoundsLike(ScreenNameSound.Plain(draft.Text[spot.Start..spot.End]), shown))
            {
                // The surest yes is for another name than the saved one that was said: no weaker yes wins.
                taken.Add(spot);
            }
            else
            {
                Change(spot, shown);
            }
        }

        // The same misspelling again in this text is the same person.
        var spellings = edits.GroupBy(edit => edit.Heard, StringComparer.Ordinal)
            .Where(same => same.All(edit => edit.Shown == same.First().Shown) && !_names.IsOrdinary(same.Key))
            .ToDictionary(same => same.Key, same => same.First().Shown, StringComparer.Ordinal);
        var tokens = spellings.Count == 0 ? [] : ScreenText.Pieces(draft.Text);
        for (var start = 0; start < tokens.Count; start++)
        {
            for (var count = 1; count <= 3 && start + count <= tokens.Count; count++)
            {
                var span = ScreenText.Span(tokens, start, start + count - 1);
                if (spellings.TryGetValue(draft.Text[span.Start..span.End], out var shown))
                {
                    Change(span, shown);
                }
            }
        }

        // Last, because a step before may have written the half that tells the other one.
        var final = Apply(
            edits, applied.Given, [.. applied.Places.Where(place => place.Edit is null).Select(place => place.Given)]);
        edits.AddRange(_names
            .OtherHalves(final.Text, draft.Saved, [.. final.Places.Select(place => place.Drafted)])
            .Select(change => final.Edit(change.Span, change.Shown)));
        return [.. edits.OrderBy(edit => edit.Span.Start)];
    }

    /// <summary>A text with edits in it.</summary>
    /// <param name="Given">The text that was given.</param>
    /// <param name="Places">The places that are decided, from left to right.</param>
    internal sealed record Applied(string Given, string Text, List<Place> Places)
    {
        // The edit that writes `shown` at a place of Text. It holds no decided place, so its letters are the same in
        // the given text, and it stands as far behind the last decided place.
        internal ScreenNameEdit Edit(ScreenSpan span, string shown)
        {
            var last = Places.LastOrDefault(place => place.Drafted.End <= span.Start);
            var (from, to) = last is null ? (0, 0) : (last.Drafted.End, last.Given.End);
            var start = to + (span.Start - from);
            return new ScreenNameEdit(new ScreenSpan(start, start + span.End - span.Start), Text[span.Start..span.End], shown);
        }
    }

    /// <summary>A place that no question and no later step touches. Without an edit it stays as it was given.</summary>
    internal sealed record Place(ScreenSpan Given, ScreenSpan Drafted, ScreenNameEdit? Edit);

    // The sentence around a place. The greeting of a mail stands on a line of its own, but its comma does not end the
    // sentence, and the name check is much less sure about "Hi Miss Zek Shaw," alone.
    private static (int Start, int Length) Sentence(string text, ScreenSpan spot)
    {
        var (start, length) = LearnedWordCandidates.SentenceWindow(text, spot.Start, spot.End - spot.Start);
        var end = start + length;
        if (length == 0 || text[end - 1] != ',')
        {
            return (start, length);
        }

        var next = end;
        var sawNewLine = false;
        while (next < text.Length && char.IsWhiteSpace(text[next]))
        {
            sawNewLine |= text[next] is '\n' or '\r';
            next++;
        }

        if (!sawNewLine || next >= text.Length)
        {
            return (start, length);
        }

        var (followingStart, followingLength) = LearnedWordCandidates.SentenceWindow(text, next, 0);
        return (start, followingStart + followingLength - start);
    }

    // The text with the edits, and where the edits and the kept places stand in it.
    private static Applied Apply(List<ScreenNameEdit> edits, string text, List<ScreenSpan> kept)
    {
        var written = new StringBuilder(text.Length);
        var end = 0;
        var places = new List<Place>();
        var all = edits.Select(edit => (edit.Span, Edit: (ScreenNameEdit?)edit))
            .Concat(kept.Select(span => (Span: span, Edit: (ScreenNameEdit?)null)))
            .OrderBy(entry => entry.Span.Start);
        foreach (var (span, edit) in all)
        {
            // Two protected places may overlap.
            if (span.End <= end)
            {
                continue;
            }

            var given = new ScreenSpan(Math.Max(span.Start, end), span.End);
            written.Append(text, end, given.Start - end);
            var start = written.Length;
            written.Append(edit?.Shown ?? text[given.Start..given.End]);
            places.Add(new Place(given, new ScreenSpan(start, written.Length), edit));
            end = given.End;
        }

        written.Append(text, end, text.Length - end);
        return new Applied(text, written.ToString(), places);
    }

    // Two answers for the same words, with names that sound the same: "Shawn" beside Sean and Shaun.
    private static bool NobodyKnows(string one, string other) =>
        ScreenNameSound.Plain(one) != ScreenNameSound.Plain(other) && ScreenNameSound.Similarity(one, other) >= 1;
}

/// <summary>
/// Is a name that the window fixed worth a place in the Dictionary? Only a broken spelling is: a word or a name that
/// exists may be what somebody else really said. Port of macOS <c>ScreenNameLearning</c>.
/// </summary>
public static class ScreenNameLearning
{
    public static bool IsWorthSaving(string heard, string shown, ScreenWordKnowledge? words)
    {
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentNullException.ThrowIfNull(shown);
        return words is not null &&
            heard.Count(ScreenText.IsLetter) >= 3 &&
            !string.Equals(heard, shown, StringComparison.OrdinalIgnoreCase) &&
            heard.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word =>
                !words.IsOrdinary(word) && !ScreenGivenNames.Contains(word) && !words.IsKnownSpelling(word));
    }

    /// <summary>Is this a person's first name? Without it the Dictionary files a lone name such as "Wojciech" as a brand.</summary>
    public static bool IsPerson(string shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        return ScreenGivenNames.Contains(shown);
    }
}
