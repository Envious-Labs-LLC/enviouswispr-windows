using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;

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

    // What may stand between the words of a heard form in a sentence.
    private static readonly char[] Between = [' ', ',', '.', '!', '?', '-', '\u2013', '\u2014', '\t', '\r', '\n'];

    private static bool Approves(string heard, string word, string? language) =>
        !IsShippedForm(heard, word) || !OrdinaryWords.AllOrdinary(heard, language, wait: false);

    private static bool IsShippedForm(string heard, string word) =>
        BuiltinWords.FindByCanonical(word)?.Entry.LearnedAliases.Contains(
            string.Join(' ', heard.Split(Between, StringSplitOptions.RemoveEmptyEntries)),
            StringComparer.OrdinalIgnoreCase) == true;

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
