using EnviousWispr.Core.Learning;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.LLM;

/// <summary>
/// Answers "was this visible name meant here?" for the names on screen, with a small model that ships in the app. It
/// loads in the background, stays in memory and answers one question at a time. Every failure gives no answer, so a
/// missing or broken model never stops a dictation and the words stay as heard. The sentence and the two words never
/// reach a log or an error. A port of the macOS <c>ScreenNameCheck</c>.
/// </summary>
public sealed class ScreenNameJudge : ILearnedWordChecker, IDisposable
{
    public const string ProviderId = "screen-name-check";

    private readonly BackgroundModel<IScreenNameScoring> _model;
    private readonly Func<string, string, ScreenNameSignal> _sound;

    /// <param name="sound">How alike two words sound. It lives with the spelling rules, which this module does not use.</param>
    /// <param name="modelDirectory">Where the model files ship: <c>small-models</c> beside the app.</param>
    /// <param name="unavailable">Told once why the model cannot be used, never with any words.</param>
    public ScreenNameJudge(
        Func<string, string, ScreenNameSignal> sound, string? modelDirectory = null, Action<string>? unavailable = null)
    {
        ArgumentNullException.ThrowIfNull(sound);
        var directory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, DictionaryModelPin.FolderName);
        _sound = sound;
        _model = new BackgroundModel<IScreenNameScoring>(
            () => ScreenNameModel.Load(directory, ScreenNameModelPin.Current),
            () => File.Exists(Path.Combine(directory, ScreenNameModelPin.Current.Model.Name)),
            Reason,
            unavailable);
    }

    internal ScreenNameJudge(
        Func<string, string, ScreenNameSignal> sound, Func<IScreenNameScoring> load, Action<string>? unavailable = null)
    {
        _sound = sound;
        _model = new BackgroundModel<IScreenNameScoring>(load, () => true, Reason, unavailable);
    }

    public string ArmName => ProviderId;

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
            return new LearnedWordCheckResult([], ProviderId, UsedFallback: false);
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
                        var score = model.Score(question, _sound(question.OriginalSpan, question.Word));
                        answers.Add(new LearnedWordCheckDecision(question.Id, score >= 0.5, score));
                    }

                    return answers;
                },
                cancellationToken).ConfigureAwait(false);
            return new LearnedWordCheckResult(decisions, ProviderId, UsedFallback: false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The words are in the question: no error text is kept.
            return null;
        }
    }

    public void Dispose() => _model.Dispose();

    private static string Reason(Exception exception) =>
        (exception as SmallModelException)?.Failure.ToString() ?? SmallModelFailure.LoadFailed.ToString();
}
