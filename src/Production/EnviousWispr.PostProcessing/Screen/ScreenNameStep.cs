using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>What became of the questions about names that only sound alike.</summary>
public enum ScreenNameCheckState
{
    /// <summary>There was no question.</summary>
    None,
    Answered,
    Late,
    Unavailable,
}

/// <summary>The names of one paste, as the window writes them.</summary>
/// <param name="Edits">The changes, in the places of the text that was given, from left to right.</param>
/// <param name="Questions">How many places were asked about.</param>
/// <param name="ToLearn">The first change that is worth a place in the Dictionary, or null.</param>
public sealed record ScreenNameChanges(
    IReadOnlyList<ScreenNameEdit> Edits,
    int Questions,
    ScreenNameCheckState Check,
    ScreenNameEdit? ToLearn);

/// <summary>
/// Spells the names of one paste as the window shows them, within a time limit: the paste never waits longer. What
/// is sure by then stays, and the rest stays as it was said. A port of the names step of macOS
/// <c>ScreenNameEdits</c>.
/// </summary>
public sealed class ScreenNameStep
{
    /// <summary>The longest a paste waits for the names, the reading of the window's words included.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(800);

    private readonly ILearnedWordChecker? _checker;
    private readonly Func<ScreenWordKnowledge?> _words;
    private readonly Func<string, bool> _isBlocked;
    private readonly Action<ScreenNameChanges, TimeSpan>? _report;

    /// <param name="checker">Answers whether a name that only sounds alike was meant. Without it none of those change.</param>
    /// <param name="words">What the app knows about English words. Without it no name changes.</param>
    /// <param name="isBlocked">Whether the person refused to learn this pair (its <see cref="CorrectionPairKey"/>).</param>
    /// <param name="report">Told how each paste went, for the local log: it must write counts and times only.</param>
    public ScreenNameStep(
        ILearnedWordChecker? checker,
        Func<ScreenWordKnowledge?> words,
        Func<string, bool>? isBlocked = null,
        Action<ScreenNameChanges, TimeSpan>? report = null)
    {
        ArgumentNullException.ThrowIfNull(words);
        _checker = checker;
        _words = words;
        _isBlocked = isBlocked ?? (_ => false);
        _report = report;
    }

    /// <summary>How alike two words sound and their sounds in signs, for the name check.</summary>
    public static (double Likeness, string Heard, string Shown, bool SameConsonants) Sound(string heard, string shown) =>
        ScreenNameSound.Compare(heard, shown);

    /// <param name="text">The text that would be written without the names.</param>
    /// <param name="saved">The words the user added. A name on screen never replaces one.</param>
    /// <param name="kept">Places another step already changes (file names).</param>
    /// <param name="codingApp">The window belongs to a code editor.</param>
    public async Task<ScreenNameChanges> FindAsync(
        string text,
        ScreenTake take,
        IReadOnlyCollection<string>? saved,
        IReadOnlyList<ScreenSpan> kept,
        bool codingApp,
        CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ScreenNameChanges changes;
        try
        {
            changes = await FindWithinAsync(text, take, saved, kept, codingApp, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A limb: the names stay as said, and the file names and the layout still happen. No error text is kept,
            // it can hold the words.
            changes = new ScreenNameChanges([], 0, ScreenNameCheckState.Unavailable, null);
        }

        _report?.Invoke(changes, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        return changes;
    }

    private async Task<ScreenNameChanges> FindWithinAsync(
        string text,
        ScreenTake take,
        IReadOnlyCollection<string>? saved,
        IReadOnlyList<ScreenSpan> kept,
        bool codingApp,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(take);
        ArgumentNullException.ThrowIfNull(kept);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Limit);
        ScreenSpelling? spelling = null;
        ScreenNameDraft? draft = null;
        ScreenWordKnowledge? words = null;
        try
        {
            // Off the caller: the first use loads the English dictionary.
            (words, spelling, draft) = await Task.Run(
                () =>
                {
                    var known = _words();
                    if (known is null)
                    {
                        return ((ScreenWordKnowledge?)null, (ScreenSpelling?)null, (ScreenNameDraft?)null);
                    }

                    var built = new ScreenSpelling(take.Items, codingApp, known);
                    return (known, built, built.IsEmpty ? null : built.Draft(text, saved, kept));
                },
                CancellationToken.None).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ScreenNameChanges([], 0, ScreenNameCheckState.Late, null);
        }

        if (spelling is null || draft is null)
        {
            return new ScreenNameChanges([], 0, ScreenNameCheckState.None, null);
        }

        var (decisions, check) = await DecideAsync(draft.Questions, deadline.Token, cancellationToken).ConfigureAwait(false);
        var edits = spelling.Finish(draft, decisions)
            .Where(edit => !_isBlocked(CorrectionPairKey.Make(edit.Heard, edit.Shown)))
            .ToList();
        var toLearn = edits.FirstOrDefault(edit => ScreenNameLearning.IsWorthSaving(edit.Heard, edit.Shown, words));
        return new ScreenNameChanges(edits, draft.Questions.Count, check, toLearn);
    }

    // No decision counts unless every question has exactly one: a checker that mixes up its answers would put a name
    // in the wrong place.
    private async Task<(IReadOnlyList<LearnedWordCheckDecision> Decisions, ScreenNameCheckState Check)> DecideAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions, CancellationToken deadline, CancellationToken cancellationToken)
    {
        if (questions.Count == 0)
        {
            return ([], ScreenNameCheckState.None);
        }

        if (_checker is null)
        {
            return ([], ScreenNameCheckState.Unavailable);
        }

        try
        {
            var result = await _checker.DecideAsync(questions, "en", deadline).WaitAsync(deadline).ConfigureAwait(false);
            return result is not null &&
                result.Decisions.Select(decision => decision.QuestionId).Order()
                    .SequenceEqual(questions.Select(question => question.Id).Order())
                    ? (result.Decisions, ScreenNameCheckState.Answered)
                    : ([], ScreenNameCheckState.Unavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ([], ScreenNameCheckState.Late);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The words are in the question: no error text is kept.
            return ([], ScreenNameCheckState.Unavailable);
        }
    }
}
