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

/// <summary>The window's code, as the names step needs it.</summary>
/// <param name="Before">The words before the AI polish, which can write a code name in its own way.</param>
public sealed record ScreenCodeRequest(string? Before);

/// <summary>The names of one paste, as the window writes them.</summary>
/// <param name="Edits">The changes, in the places of the text that was given, from left to right.</param>
/// <param name="Questions">How many places were asked about.</param>
/// <param name="ToLearn">The first change that is worth a place in the Dictionary, or null. Never a code name.</param>
public sealed record ScreenNameChanges(
    IReadOnlyList<ScreenNameEdit> Edits,
    int Questions,
    ScreenNameCheckState Check,
    ScreenNameEdit? ToLearn)
{
    /// <summary>How many of the edits are code names.</summary>
    public int CodeNames { get; init; }

    public int CodeQuestions { get; init; }

    public ScreenNameCheckState CodeCheck { get; init; }
}

/// <summary>
/// Spells the names of one paste as the window shows them, within a time limit: the paste never waits longer. What
/// is sure by then stays, and the rest stays as it was said. Code names first, then the other names: a place that is
/// taken stays taken. A port of the names steps of macOS <c>ScreenNameEdits</c>.
/// </summary>
public sealed class ScreenNameStep
{
    /// <summary>The longest a paste waits for the names, the reading of the window's words included.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(800);

    private readonly ILearnedWordChecker? _checker;
    private readonly ILearnedWordChecker? _codeChecker;
    private readonly Func<ScreenWordKnowledge?> _words;
    private readonly Func<string, bool> _isBlocked;
    private readonly Action<ScreenNameChanges, TimeSpan>? _report;
    private readonly TimeProvider _time;

    /// <param name="checker">Answers whether a name that only sounds alike was meant. Without it none of those change.</param>
    /// <param name="words">What the app knows about English words. Without it no name changes.</param>
    /// <param name="isBlocked">Whether the person refused to learn this pair (its <see cref="CorrectionPairKey"/>).</param>
    /// <param name="report">Told how each paste went, for the local log: it must write counts and times only.</param>
    /// <param name="codeChecker">Answers whether a code name was meant. Without it only a name the AI polish wrote in its own way changes.</param>
    /// <param name="time">The clock <see cref="Limit"/> is counted on. Left out, the real one.</param>
    public ScreenNameStep(
        ILearnedWordChecker? checker,
        Func<ScreenWordKnowledge?> words,
        Func<string, bool>? isBlocked = null,
        Action<ScreenNameChanges, TimeSpan>? report = null,
        ILearnedWordChecker? codeChecker = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(words);
        _checker = checker;
        _codeChecker = codeChecker;
        _words = words;
        _isBlocked = isBlocked ?? (_ => false);
        _report = report;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How alike two words sound and their sounds in signs, for the name check.</summary>
    public static (double Likeness, string Heard, string Shown, bool SameConsonants) Sound(string heard, string shown) =>
        ScreenNameSound.Compare(heard, shown);

    /// <param name="text">The text that would be written without the names.</param>
    /// <param name="saved">The words the user added. Another name on screen never replaces one.</param>
    /// <param name="kept">Places another step already changes (file names).</param>
    /// <param name="codingApp">The window belongs to a code editor.</param>
    /// <param name="code">Set when the window shows code, so its code names are looked for too.</param>
    /// <param name="before">The words before the AI polish: what was said, for the name check.</param>
    public async Task<ScreenNameChanges> FindAsync(
        string text,
        ScreenTake take,
        IReadOnlyCollection<string>? saved,
        IReadOnlyList<ScreenSpan> kept,
        bool codingApp,
        ScreenCodeRequest? code = null,
        string? before = null,
        CancellationToken cancellationToken = default)
    {
        var started = _time.GetTimestamp();
        ScreenNameChanges changes;
        // ONE source owns the limit and the caller only registers on it. A source linked to a second, timed one waits
        // at disposal for that one's callbacks, and a checker that is slow to stop would hold the paste.
        using var deadline = new CancellationTokenSource(Limit, _time);
        using var caller = cancellationToken.Register(static source => ((CancellationTokenSource)source!).Cancel(), deadline);
        var found = code is null
            ? new CodeNames([], 0, ScreenNameCheckState.None)
            : await FindCodeNamesAsync(text, take, code, saved, kept, deadline.Token, cancellationToken)
                .ConfigureAwait(false);
        try
        {
            changes = await FindWithinAsync(
                text, take, saved, [.. kept, .. found.Edits.Select(edit => edit.Span)], codingApp, before, deadline.Token,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A limb: the names stay as said, and the file names and the layout still happen. No error text is kept,
            // it can hold the words.
            changes = new ScreenNameChanges([], 0, ScreenNameCheckState.Unavailable, null);
        }

        changes = changes with
        {
            Edits = [.. found.Edits.Concat(changes.Edits).OrderBy(edit => edit.Span.Start)],
            CodeNames = found.Edits.Count,
            CodeQuestions = found.Questions,
            CodeCheck = found.Check,
        };

        _report?.Invoke(changes, _time.GetElapsedTime(started));
        return changes;
    }

    private sealed record CodeNames(IReadOnlyList<ScreenNameEdit> Edits, int Questions, ScreenNameCheckState Check);

    private async Task<CodeNames> FindCodeNamesAsync(
        string text,
        ScreenTake take,
        ScreenCodeRequest code,
        IReadOnlyCollection<string>? saved,
        IReadOnlyList<ScreenSpan> kept,
        CancellationToken deadline,
        CancellationToken cancellationToken)
    {
        try
        {
            var draft = await Task.Run(
                () =>
                {
                    var names = new ScreenCodeNames(take.Items);
                    return names.IsEmpty ? null : names.Draft(text, code.Before, saved, kept);
                },
                CancellationToken.None).WaitAsync(deadline).ConfigureAwait(false);
            if (draft is null)
            {
                return new CodeNames([], 0, ScreenNameCheckState.None);
            }

            var (decisions, check) = await DecideAsync(_codeChecker, draft.Questions, deadline, cancellationToken)
                .ConfigureAwait(false);
            return new CodeNames(ScreenCodeNames.Finish(draft, decisions), draft.Questions.Count, check);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CodeNames([], 0, ScreenNameCheckState.Late);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A limb: the code stays as said. No error text is kept, it can hold the words.
            return new CodeNames([], 0, ScreenNameCheckState.Unavailable);
        }
    }

    private async Task<ScreenNameChanges> FindWithinAsync(
        string text,
        ScreenTake take,
        IReadOnlyCollection<string>? saved,
        IReadOnlyList<ScreenSpan> kept,
        bool codingApp,
        string? before,
        CancellationToken deadline,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(take);
        ArgumentNullException.ThrowIfNull(kept);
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
                    return (known, built, built.IsEmpty ? null : built.Draft(text, saved, kept, before));
                },
                CancellationToken.None).WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ScreenNameChanges([], 0, ScreenNameCheckState.Late, null);
        }

        if (spelling is null || draft is null)
        {
            return new ScreenNameChanges([], 0, ScreenNameCheckState.None, null);
        }

        var (decisions, check) = await DecideAsync(_checker, draft.Questions, deadline, cancellationToken)
            .ConfigureAwait(false);
        var edits = spelling.Finish(draft, decisions)
            .Where(edit => !_isBlocked(CorrectionPairKey.Make(edit.Heard, edit.Shown)))
            .ToList();
        var toLearn = edits.FirstOrDefault(edit => ScreenNameLearning.IsWorthSaving(edit.Heard, edit.Shown, words));
        return new ScreenNameChanges(edits, draft.Questions.Count, check, toLearn);
    }

    // No decision counts unless every question has exactly one: a checker that mixes up its answers would put a name
    // in the wrong place.
    private static async Task<(IReadOnlyList<LearnedWordCheckDecision> Decisions, ScreenNameCheckState Check)> DecideAsync(
        ILearnedWordChecker? checker,
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        CancellationToken deadline,
        CancellationToken cancellationToken)
    {
        if (questions.Count == 0)
        {
            return ([], ScreenNameCheckState.None);
        }

        if (checker is null)
        {
            return ([], ScreenNameCheckState.Unavailable);
        }

        try
        {
            var result = await checker.DecideAsync(questions, "en", deadline).WaitAsync(deadline).ConfigureAwait(false);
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
