namespace EnviousWispr.Core.Learning;

/// <summary>Half-open UTF-16 character span within a processed string.</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;

    public bool Overlaps(int start, int length) =>
        Length > 0 && length > 0 && Start < start + length && start < Start + Length;
}

/// <summary>One auto-learned dictionary word with the spoken misspellings that may trigger it.</summary>
public sealed record LearnedWord(
    string Canonical,
    IReadOnlyList<string> ObservedMisspellings)
{
    /// <summary>The misspellings that came with a built-in word; the person neither typed nor taught these.</summary>
    public IReadOnlyList<string> ShippedMisspellings { get; init; } = [];
}

/// <summary>What the code-name model reads about one name in code.</summary>
/// <param name="Words">The name as words: "retry count".</param>
/// <param name="Line">The line of the window that shows it.</param>
/// <param name="Note">How the name is written, and how both sound when they differ.</param>
/// <param name="Numbers">The model's fourteen facts about the place.</param>
public sealed record CodeNameFacts(string Words, string Line, string Note, IReadOnlyList<double> Numbers);

/// <summary>
/// One occurrence of an observed misspelling in post-processed text, paired with bounded context
/// for runtime contextual verification before applying <see cref="Word"/>.
/// Mirrors macOS <c>LearnedWordCheckQuestion</c>.
/// </summary>
public sealed class LearnedWordCheckQuestion
{
    /// <summary>Whether the person typed or taught the heard form. False for a form we ship.</summary>
    public bool Taught { get; init; }

    /// <summary>The facts about a name in code, only for the code-name check.</summary>
    public CodeNameFacts? Code { get; init; }

    public LearnedWordCheckQuestion(
        int id,
        string sentence,
        int rangeStart,
        int rangeLength,
        int contextStart,
        int contextLength,
        string word)
    {
        ArgumentNullException.ThrowIfNull(sentence);
        ArgumentException.ThrowIfNullOrEmpty(word);
        if (id < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(id), "Question id must be >= 1.");
        }

        if (contextStart < 0 ||
            contextLength < 0 ||
            contextStart > sentence.Length ||
            contextStart + contextLength > sentence.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(contextStart), "Context window is out of bounds.");
        }

        if (rangeLength <= 0 ||
            rangeStart < contextStart ||
            rangeStart + rangeLength > contextStart + contextLength)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeStart), "Candidate range must sit inside context window.");
        }

        Id = id;
        Sentence = sentence;
        RangeStart = rangeStart;
        RangeLength = rangeLength;
        ContextStart = contextStart;
        ContextLength = contextLength;
        Word = word;
    }

    public int Id { get; }

    public string Sentence { get; }

    public int RangeStart { get; }

    public int RangeLength { get; }

    public int ContextStart { get; }

    public int ContextLength { get; }

    public string Word { get; }

    public string OriginalSpan => Sentence.Substring(RangeStart, RangeLength);

    public string ContextText => Sentence.Substring(ContextStart, ContextLength);

    public string ContextRewritten
    {
        get
        {
            var localOffset = RangeStart - ContextStart;
            return string.Concat(
                Sentence.AsSpan(ContextStart, localOffset),
                Word.AsSpan(),
                Sentence.AsSpan(RangeStart + RangeLength, (ContextStart + ContextLength) - (RangeStart + RangeLength)));
        }
    }
}

/// <summary>Decision for one <see cref="LearnedWordCheckQuestion"/>.</summary>
public sealed record LearnedWordCheckDecision(
    int QuestionId,
    bool Approved,
    double? Score = null);

/// <summary>Outcome of evaluating a batch of learned-word questions by a checker arm.</summary>
public sealed record LearnedWordCheckResult(
    IReadOnlyList<LearnedWordCheckDecision> Decisions,
    string? ProviderId = null,
    bool UsedFallback = false);

/// <summary>Runtime contextual checker deciding whether flagged learned aliases fit the sentence.</summary>
public interface ILearnedWordChecker
{
    string ArmName { get; }

    bool ScoresAreComparable { get; }

    Task<LearnedWordCheckResult?> DecideAsync(
        IReadOnlyList<LearnedWordCheckQuestion> questions,
        string? language,
        CancellationToken cancellationToken = default);
}
