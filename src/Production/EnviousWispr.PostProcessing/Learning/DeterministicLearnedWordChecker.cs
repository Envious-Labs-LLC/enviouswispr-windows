using EnviousWispr.Core.Learning;

namespace EnviousWispr.PostProcessing.Learning;

/// <summary>
/// The learned-word check when no local contextual model is active. It cannot read the sentence, so it swaps only
/// what is not ordinary language: a heard form that is no ordinary word, or the saved word merely written apart
/// ("post hog" for "PostHog"). Ref: #655.
/// </summary>
public sealed class DeterministicLearnedWordChecker : ILearnedWordChecker
{
    public string ArmName => "deterministic";

    public bool ScoresAreComparable => false;

    private static bool Approves(string heard, string word, string? language) =>
        !OrdinaryWords.AllOrdinary(heard, language, wait: false) ||
        (string.Equals(heard.Replace(" ", string.Empty, StringComparison.Ordinal), word, StringComparison.OrdinalIgnoreCase) &&
         !OrdinaryWords.AllOrdinary(word, language, wait: false));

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
                Approved: Approves(q.Sentence.Substring(q.RangeStart, q.RangeLength), q.Word, language)))
            .ToArray();
        return Task.FromResult<LearnedWordCheckResult?>(new LearnedWordCheckResult(
            decisions,
            ProviderId: null,
            UsedFallback: false));
    }
}
