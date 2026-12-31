namespace EnviousWispr.Presentation;

/// <summary>
/// Picks the one help answer for a feedback message, on this PC, by the uncommon words it shares with the example
/// questions of each answer. No model and no network: the same message always gives the same answer, at once.
/// English only; other messages match nothing.
/// </summary>
public static class FeedbackHelpMatcher
{
    // Set on practice messages. A higher bar shows fewer cards; a message below it is sent as it is.
    private const double Bar = 0.217;
    private const double WholeAnswerShare = 0.7; // the rest of the score is the closest questions
    private const double WordPairWeight = 0.25;
    private const double RepeatPower = 0.35;
    private const int ClosestQuestions = 2;

    private static readonly string[] Endings = ["ing", "ed", "es", "s"];
    private static readonly Lazy<Index> Built = new(() => new Index(FeedbackHelpCatalog.Articles));

    /// <summary>The answer whose questions the message is closest to, or null when none is close enough.</summary>
    public static FeedbackHelpArticle? Find(string? message) => Built.Value.Find(Words(message));

    private static string[] Words(string? message) =>
    [
        .. new string([.. (message ?? string.Empty)
                .ToLowerInvariant()
                .Where(c => c is not ('\'' or '’'))
                .Select(c => char.IsAsciiLetterOrDigit(c) ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(Stem),
    ];

    // Enough to make "pasting", "pasted" and "paste" one word. It need not produce a real word.
    private static string Stem(string word)
    {
        var ending = Endings.FirstOrDefault(end => word.Length > end.Length + 2 && word.EndsWith(end, StringComparison.Ordinal));
        if (ending is not null && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            word = word[..^ending.Length];
        }

        if (word.Length > 3 && word[^1] == 'e')
        {
            word = word[..^1];
        }

        return word.Length > 3 && word[^1] == word[^2] && word[^1] is not ('s' or 'l') ? word[..^1] : word;
    }

    // Single words and neighbouring pairs, each counted once.
    private static HashSet<string> Terms(string[] words)
    {
        var terms = new HashSet<string>(words, StringComparer.Ordinal);
        for (var i = 1; i < words.Length; i++)
        {
            terms.Add(words[i - 1] + " " + words[i]);
        }

        return terms;
    }

    // One letter added, dropped, changed, or two neighbours swapped.
    private static bool OneTypoApart(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1)
        {
            return false;
        }

        var same = 0;
        while (same < Math.Min(a.Length, b.Length) && a[same] == b[same])
        {
            same++;
        }

        if (a.Length != b.Length)
        {
            var (longer, shorter) = a.Length > b.Length ? (a, b) : (b, a);
            return longer.AsSpan(same + 1).SequenceEqual(shorter.AsSpan(same));
        }

        if (same == a.Length)
        {
            return false;
        }

        return a.AsSpan(same + 1).SequenceEqual(b.AsSpan(same + 1))
            || (same + 1 < a.Length && a[same] == b[same + 1] && a[same + 1] == b[same]
                && a.AsSpan(same + 2).SequenceEqual(b.AsSpan(same + 2)));
    }

    /// <summary>The example questions and titles, weighed once, so that a rare word counts for more than a common one.</summary>
    private sealed class Index
    {
        private readonly IReadOnlyList<FeedbackHelpArticle> _articles;
        private readonly List<(int Article, double Length)> _questions = [];
        private readonly Dictionary<string, List<int>> _questionsWith = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double>[] _whole;
        private readonly string[] _vocabulary;

        public Index(IReadOnlyList<FeedbackHelpArticle> articles)
        {
            _articles = articles;
            var questions = articles
                .SelectMany((article, i) => article.Questions.Append(article.Title).Select(text => (Article: i, Terms: Terms(Words(text)))))
                .ToArray();
            for (var q = 0; q < questions.Length; q++)
            {
                foreach (var term in questions[q].Terms)
                {
                    if (!_questionsWith.TryGetValue(term, out var with))
                    {
                        _questionsWith[term] = with = [];
                    }

                    with.Add(q);
                }
            }

            _vocabulary = [.. _questionsWith.Keys.Where(term => !term.Contains(' ', StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
            foreach (var question in questions)
            {
                _questions.Add((question.Article, Math.Sqrt(question.Terms.Sum(term => Square(Weight(term, _questionsWith[term].Count, questions.Length))))));
            }

            _whole = new Dictionary<string, double>[articles.Count];
            foreach (var group in questions.GroupBy(question => question.Article))
            {
                var weights = group
                    .SelectMany(question => question.Terms)
                    .GroupBy(term => term, StringComparer.Ordinal)
                    .ToDictionary(
                        term => term.Key,
                        term => Math.Pow(term.Count(), RepeatPower) * Weight(term.Key, _questionsWith[term.Key].Count, questions.Length),
                        StringComparer.Ordinal);
                var length = Math.Sqrt(weights.Values.Sum(Square));
                _whole[group.Key] = weights.ToDictionary(pair => pair.Key, pair => pair.Value / length, StringComparer.Ordinal);
            }
        }

        public FeedbackHelpArticle? Find(string[] words)
        {
            var asked = Terms([.. words.Select(Correct)])
                .Where(term => _questionsWith.ContainsKey(term) || !term.Contains(' ', StringComparison.Ordinal))
                .Select(term => (Term: term, Weight: Weight(term, _questionsWith.GetValueOrDefault(term)?.Count ?? 0, _questions.Count)))
                .ToArray();
            var length = Math.Sqrt(asked.Sum(term => Square(term.Weight)));
            if (length <= 0)
            {
                return null;
            }

            var shared = new double[_questions.Count];
            foreach (var (term, weight) in asked)
            {
                foreach (var q in _questionsWith.GetValueOrDefault(term) ?? [])
                {
                    shared[q] += Square(weight);
                }
            }

            var closest = _questions
                .Select((question, q) => (question.Article, Score: shared[q] / (length * question.Length)))
                .ToLookup(question => question.Article, question => question.Score);
            var (best, score) = Enumerable.Range(0, _articles.Count)
                .Select(i => (
                    Article: i,
                    Score: ((1 - WholeAnswerShare) * closest[i].OrderDescending().Take(ClosestQuestions).Sum() / ClosestQuestions)
                        + (WholeAnswerShare * asked.Sum(term => term.Weight * _whole[i].GetValueOrDefault(term.Term)) / length)))
                .MaxBy(article => article.Score);
            return score >= Bar ? _articles[best] : null;
        }

        private static double Square(double value) => value * value;

        // A term in few questions says more than one in many. A word in none counts in full against every answer.
        private static double Weight(string term, int questionsWithIt, int questions) =>
            Math.Log((questions + 1) / (questionsWithIt + 0.5)) * (term.Contains(' ', StringComparison.Ordinal) ? WordPairWeight : 1);

        // A short word, or one already known, is left alone.
        private string Correct(string word)
        {
            if (word.Length < 4 || _questionsWith.ContainsKey(word))
            {
                return word;
            }

            return _vocabulary
                .Where(known => known[0] == word[0] && OneTypoApart(word, known))
                .OrderByDescending(known => _questionsWith[known].Count)
                .FirstOrDefault() ?? word;
        }
    }
}

/// <summary>
/// What one Send Feedback pop-up has already offered. An answer is shown once: after "Edit message", a second Send
/// with the same answer goes straight out.
/// </summary>
public sealed class FeedbackHelpOffer(Func<string, FeedbackHelpArticle?> find)
{
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);

    public FeedbackHelpOffer()
        : this(FeedbackHelpMatcher.Find)
    {
    }

    /// <summary>The answer to show before sending, or null to send now. A fault here never blocks sending.</summary>
    public FeedbackHelpArticle? Next(string message)
    {
        try
        {
            return find(message) is { } article && _shown.Add(article.Id) ? article : null;
        }
#pragma warning disable CA1031 // The person's message matters more than any fault in finding an answer for it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
