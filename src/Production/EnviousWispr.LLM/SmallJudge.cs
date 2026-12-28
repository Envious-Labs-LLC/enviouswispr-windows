using EnviousWispr.Core.Learning;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.LLM;

/// <summary>One answer of a small yes/no model. Tests give their own, to decide when a load ends.</summary>
internal interface ISmallScoring : IDisposable
{
    /// <summary>From 0 to 1: how sure the model is that the shown words were meant.</summary>
    double Score(LearnedWordCheckQuestion question);
}

/// <summary>
/// A yes/no check with a small model that ships in the app. It loads in the background, stays in memory and answers
/// one question at a time. Every failure gives no answer, so a missing or broken model never stops a dictation and the
/// words stay as heard. The sentence and the words never reach a log or an error.
/// </summary>
public abstract class SmallJudge : ILearnedWordChecker, IDisposable
{
    private readonly BackgroundModel<ISmallScoring> _model;
    private readonly string _providerId;
    private readonly double _approveFrom;

    private protected SmallJudge(
        string providerId, double approveFrom, Func<ISmallScoring> load, Func<bool> isPresent, Action<string>? unavailable)
    {
        _providerId = providerId;
        _approveFrom = approveFrom;
        _model = new BackgroundModel<ISmallScoring>(load, isPresent, Reason, unavailable);
    }

    public string ArmName => _providerId;

    public bool ScoresAreComparable => true;

    /// <summary>Whether the model can still answer: its files are there and no load of it has failed.</summary>
    public bool CanAnswer => _model.CanAnswer;

    /// <summary>Starts loading in the background and returns at once. Call it as often as you like.</summary>
    public void Prepare() => _model.Prepare();

    /// <summary>Drops the model; the next question loads it again. A failed load stays failed.</summary>
    public void Release() => _model.Release();

    public async Task<LearnedWordCheckResult?> DecideAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        string? language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(questions);
        cancellationToken.ThrowIfCancellationRequested();
        if (questions.Count == 0)
        {
            return new LearnedWordCheckResult([], _providerId, UsedFallback: false);
        }

        var model = await _model.Loading().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
        {
            return null;
        }

        try
        {
            var decisions = await Task.Run(
                () =>
                {
                    var answers = new List<LearnedWordCheckDecision>(questions.Count);
                    foreach (var question in questions)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var score = model.Score(question);
                        answers.Add(new LearnedWordCheckDecision(question.Id, score >= _approveFrom, score));
                    }

                    return answers;
                },
                cancellationToken).ConfigureAwait(false);
            return new LearnedWordCheckResult(decisions, _providerId, UsedFallback: false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The words are in the question: no error text is kept.
            return null;
        }
    }

    public void Dispose()
    {
        _model.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string Reason(Exception exception) =>
        (exception as SmallModelException)?.Failure.ToString() ?? SmallModelFailure.LoadFailed.ToString();
}
