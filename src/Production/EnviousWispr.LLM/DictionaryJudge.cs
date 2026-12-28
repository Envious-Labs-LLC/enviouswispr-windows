using EnviousWispr.Core.Learning;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.LLM;

/// <summary>
/// The one owner of the dictionary model that ships in the app. One model answers two questions about a
/// pasted text: "is this edit a word to learn?" (<see cref="ICorrectionJudge"/>) and "was this learned
/// word meant here?" (<see cref="ILearnedWordChecker"/>). The two scores are never compared with each
/// other. A port of the macOS <c>DictionaryJudge</c>.
///
/// The first question starts the load and waits for it; the wait ends when the asking task is cancelled,
/// so the caller's own time limit stays the only clock. A failed load stays failed for this run. The
/// sentence and the words never reach a log or an error.
/// </summary>
public sealed class DictionaryJudge : ICorrectionJudge, ILearnedWordChecker, IDisposable
{
    public const string ProviderId = "dictionary-judge";
    public const string Revision = "dj-1";

    private readonly BackgroundModel<IDictionaryScoring> _model;

    /// <param name="modelDirectory">Where the model files ship: <c>small-models</c> beside the app.</param>
    /// <param name="unavailable">Told once why the model cannot be used, never with any words.</param>
    public DictionaryJudge(string? modelDirectory = null, Action<string>? unavailable = null)
    {
        var directory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, DictionaryModelPin.FolderName);
        _model = new BackgroundModel<IDictionaryScoring>(
            () => DictionaryModel.Load(directory, DictionaryModelPin.Current),
            () => File.Exists(Path.Combine(directory, DictionaryModelPin.Current.Model.Name)),
            Reason,
            unavailable);
    }

    internal DictionaryJudge(Func<IDictionaryScoring> load, Action<string>? unavailable = null) =>
        _model = new BackgroundModel<IDictionaryScoring>(load, () => true, Reason, unavailable);

    public string ArmName => ProviderId;

    public bool ScoresAreComparable => true;

    /// <summary>Whether the model can still answer: its files are there and no load of it has failed.</summary>
    public bool CanAnswer => _model.CanAnswer;

    /// <summary>Starts loading in the background and returns at once. Call it as often as you like.</summary>
    public void Prepare() => _model.Prepare();

    /// <summary>Drops the model; the next question loads it again. A failed load stays failed.</summary>
    public void Release() => _model.Release();

    public ValueTask<CorrectionJudgeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new CorrectionJudgeCapabilities(
            CanAnswer && !cancellationToken.IsCancellationRequested,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["arm"] = ProviderId, ["model"] = Revision }));

    public async Task<CorrectionJudgeOutcome> JudgeAsync(
        CorrectionJudgeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var scores = await ScoreAsync(request.Questions, cancellationToken).ConfigureAwait(false);
            if (scores is null)
            {
                return new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Unavailable);
            }

            var decisions = request.Questions
                .Zip(scores, (question, score) => new CorrectionJudgeDecision(
                    question.Id,
                    score.Learn >= DictionaryModel.Learn
                        ? CorrectionJudgeClass.CorrectionButUnsafe
                        : CorrectionJudgeClass.NotCorrection,
                    CorrectionScores.Probability(score.Learn)))
                .ToArray();
            return CorrectionJudgeOutcome.Validated(decisions, request, ProviderId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Cancelled);
        }
    }

    public async Task<LearnedWordCheckResult?> DecideAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        string? language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var scores = await ScoreAsync(questions, cancellationToken).ConfigureAwait(false);
        if (scores is null)
        {
            return null;
        }

        var decisions = questions
            .Zip(scores, (question, score) => new LearnedWordCheckDecision(
                question.Id,
                score.Meant >= DictionaryModel.Meant,
                CorrectionScores.Probability(score.Meant)))
            .ToArray();
        return new LearnedWordCheckResult(decisions, ProviderId, UsedFallback: false);
    }

    /// <summary>The raw scores of each question in order, or null when the model cannot answer.</summary>
    private async Task<IReadOnlyList<DictionaryScores>?> ScoreAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (questions.Count == 0)
        {
            return [];
        }

        var model = await _model.Loading().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (model is null)
        {
            return null;
        }

        try
        {
            return await Task.Run(
                () =>
                {
                    var scores = new List<DictionaryScores>(questions.Count);
                    foreach (var question in questions)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        scores.Add(model.Score(Question(question)));
                    }

                    return (IReadOnlyList<DictionaryScores>)scores;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The words are in the question: no error text is kept.
            return null;
        }
    }

    /// <summary>Only the text of the question's context is read, as the model learned it.</summary>
    internal static DictionaryQuestion Question(LearnedWordCheckQuestion question) => new(
        question.Sentence[question.ContextStart..question.RangeStart],
        question.OriginalSpan,
        question.Sentence[(question.RangeStart + question.RangeLength)..(question.ContextStart + question.ContextLength)],
        question.Word);

    private static string Reason(Exception exception) =>
        (exception as DictionaryModelException)?.Failure.ToString() ?? DictionaryModelFailure.LoadFailed.ToString();

    public void Dispose() => _model.Dispose();
}
