using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Learning;

/// <summary>One changed run the user made inside a pasted dictation.</summary>
public sealed record CorrectionCandidate(int Id, string Original, string Replacement);

/// <summary>
/// The mutually exclusive verdicts a correction judge assigns to a candidate.
/// Mirrors macOS <c>CorrectionJudgeClass</c> (#996, #3101): every decision whose
/// <see cref="CorrectionJudgeClassExtensions.IsVocabularyCorrection"/> is true
/// (including <see cref="CorrectionButUnsafe"/>) is learned with its original text
/// as an alias; <c>safeAlias</c> is advisory for structured schema parity and evaluation.
/// </summary>
public enum CorrectionJudgeClass
{
    NotCorrection,
    CorrectionButUnsafe,
    CorrectionAndSafe,
}

public static class CorrectionJudgeClassExtensions
{
    public static bool IsVocabularyCorrection(this CorrectionJudgeClass verdict) =>
        verdict != CorrectionJudgeClass.NotCorrection;

    public static bool IsSafeAlias(this CorrectionJudgeClass verdict) =>
        verdict == CorrectionJudgeClass.CorrectionAndSafe;

    /// <summary>
    /// Converts model boolean outputs to <see cref="CorrectionJudgeClass"/>.
    /// Rejects the impossible <c>(vocabularyCorrection: false, safeAlias: true)</c> pair.
    /// </summary>
    public static bool TryFromBooleans(
        bool vocabularyCorrection,
        bool safeAlias,
        out CorrectionJudgeClass verdict)
    {
        switch ((vocabularyCorrection, safeAlias))
        {
            case (false, false):
                verdict = CorrectionJudgeClass.NotCorrection;
                return true;
            case (true, false):
                verdict = CorrectionJudgeClass.CorrectionButUnsafe;
                return true;
            case (true, true):
                verdict = CorrectionJudgeClass.CorrectionAndSafe;
                return true;
            default:
                verdict = CorrectionJudgeClass.NotCorrection;
                return false;
        }
    }
}

public sealed record CorrectionJudgeDecision(
    int Id,
    CorrectionJudgeClass Verdict,
    double? Probability = null);

/// <summary>The scores of the dictionary model <c>dj-1</c> that more than one owner reads.</summary>
public static class CorrectionScores
{
    /// <summary>The raw score an edit must reach to be learned on weak evidence.</summary>
    public const double LearnWeakEvidence = 5.5;

    /// <summary>The same as a probability.</summary>
    public static readonly double LearnWeakEvidenceProbability = Probability(LearnWeakEvidence);

    /// <summary>The sigmoid of a raw score, 0 to 1.</summary>
    public static double Probability(double score) => 1 / (1 + Math.Exp(-score));
}

public enum CorrectionJudgeBypass
{
    Unavailable,
    NotGranted,
    Deadline,
    Cancelled,
    Malformed,
}

public abstract record CorrectionJudgeOutcome
{
    private CorrectionJudgeOutcome() { }

    public sealed record Verdict(
        IReadOnlyList<CorrectionJudgeDecision> Decisions,
        string? ProviderId = null) : CorrectionJudgeOutcome;

    public sealed record Bypass(CorrectionJudgeBypass Reason) : CorrectionJudgeOutcome;

    public static CorrectionJudgeOutcome Validated(
        IReadOnlyList<CorrectionJudgeDecision> decisions,
        CorrectionJudgeRequest request,
        string? providerId = null)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(request);

        var expected = request.Candidates.Select(c => c.Id).ToHashSet();
        if (decisions.Count != expected.Count)
        {
            return new Bypass(CorrectionJudgeBypass.Malformed);
        }

        var seen = new HashSet<int>();
        foreach (var decision in decisions)
        {
            if (!expected.Contains(decision.Id) || !seen.Add(decision.Id))
            {
                return new Bypass(CorrectionJudgeBypass.Malformed);
            }
        }

        return new Verdict(decisions.OrderBy(d => d.Id).ToArray(), providerId);
    }
}

public sealed record CorrectionJudgeCapabilities(
    bool CanRunOnThisDevice,
    IReadOnlyDictionary<string, string> ExecutionIdentity);

/// <summary>
/// Validated request passed to a correction judge: up to <see cref="MaxCandidates"/> changed runs, each with
/// its own question (the pasted text, the place of the heard words in it, and the word the person wrote).
/// </summary>
public sealed class CorrectionJudgeRequest
{
    public const int MaxCandidates = 4;

    private static readonly char[] TrimmedInvisibleChars = ['\u200B', '\uFEFF'];

    public CorrectionJudgeRequest(
        IReadOnlyList<CorrectionCandidate> candidates,
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        string? language)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(questions);
        if (candidates.Count == 0)
        {
            throw new ArgumentException("At least one candidate is required.", nameof(candidates));
        }

        if (candidates.Count > MaxCandidates)
        {
            throw new ArgumentOutOfRangeException(nameof(candidates), $"At most {MaxCandidates} candidates are allowed.");
        }

        var seen = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            if (candidate.Id is < 1 or > MaxCandidates)
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), $"Candidate id {candidate.Id} is out of range.");
            }

            if (!seen.Add(candidate.Id))
            {
                throw new ArgumentException($"Duplicate candidate id {candidate.Id}.", nameof(candidates));
            }

            var orig = RunText(candidate.Original);
            var repl = RunText(candidate.Replacement);
            if (orig.Length == 0 || repl.Length == 0)
            {
                throw new ArgumentException($"Candidate {candidate.Id} has empty text.", nameof(candidates));
            }

            if (string.Equals(orig, repl, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Candidate {candidate.Id} is unchanged.", nameof(candidates));
            }
        }

        Candidates = candidates.OrderBy(c => c.Id).ToArray();
        Questions = questions.OrderBy(q => q.Id).ToArray();
        if (!Questions.Select(q => q.Id).SequenceEqual(Candidates.Select(c => c.Id)))
        {
            throw new ArgumentException("Each candidate needs exactly one question with its id.", nameof(questions));
        }

        Language = language;
    }

    public IReadOnlyList<CorrectionCandidate> Candidates { get; }

    /// <summary>One per candidate, in the same order and with the same id.</summary>
    public IReadOnlyList<LearnedWordCheckQuestion> Questions { get; }

    public string? Language { get; }

    public static string RunText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Trim().Trim(TrimmedInvisibleChars).Trim();
    }
}

public interface ICorrectionJudge
{
    ValueTask<CorrectionJudgeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);

    Task<CorrectionJudgeOutcome> JudgeAsync(CorrectionJudgeRequest request, CancellationToken cancellationToken = default);
}
