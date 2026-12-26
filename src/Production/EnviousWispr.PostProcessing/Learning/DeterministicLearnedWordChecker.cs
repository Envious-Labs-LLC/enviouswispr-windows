using EnviousWispr.Core.Learning;

namespace EnviousWispr.PostProcessing.Learning;

/// <summary>
/// The learned-word check when no local contextual model is active. A form the person typed or taught is swapped,
/// as they asked. A form shipped with a built-in word ("clawed" for "Claude") is swapped only when it is no
/// ordinary word, because nothing here can read the sentence. Ref: #655.
/// </summary>
public sealed class DeterministicLearnedWordChecker : ILearnedWordChecker
{
    public string ArmName => "deterministic";

    public bool ScoresAreComparable => false;

    private static bool Approves(LearnedWordCheckQuestion question, string? language) =>
        question.Taught ||
        !OrdinaryWords.AllOrdinary(
            question.Sentence.Substring(question.RangeStart, question.RangeLength), language, wait: false);

    public Task<LearnedWordCheckResult?> DecideAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        string? language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(questions);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<LearnedWordCheckResult?>(cancellationToken);
        }

        var decisions = questions
            .Select(q => new LearnedWordCheckDecision(
                q.Id,
                Approved: Approves(q, language)))
            .ToArray();
        return Task.FromResult<LearnedWordCheckResult?>(new LearnedWordCheckResult(
            decisions,
            ProviderId: null,
            UsedFallback: false));
    }
}
