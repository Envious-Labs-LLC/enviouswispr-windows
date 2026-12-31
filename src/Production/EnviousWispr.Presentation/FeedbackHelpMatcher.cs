namespace EnviousWispr.Presentation;

/// <summary>
/// Picks the one help answer for a feedback message, on this PC, by the words in it. No model and no network:
/// the same message always gives the same answer, at once. English only; other messages match nothing.
/// </summary>
public static class FeedbackHelpMatcher
{
    // A crash, a fault in how a screen looks, praise or a request for something new is for the team: an answer about
    // the topic words in it is noise.
    private static readonly string[] NeverAnswer =
    [
        "crashed", "crashes", "crashing", "freez*", "froze", "frozen", "hangs", "hung",
        "please add", "can you add", "could you add", "add support", "support for", "please support", "please make",
        "would be", "it would", "would love", "i wish", "you should", "should be", "should have", "should support", "please let",
        "allow me", "please allow", "offer", "feature", "suggestion",
        "blurry", "misaligned", "too small", "too big", "too narrow", "looks",
        "amazing", "awesome", "love it", "love this", "works great", "so much", "great job", "great work",
    ];

    // Help is for somebody who asks or is stuck. A message with neither is a report or a remark.
    private static readonly string[] Asking =
    [
        "how", "where", "wheres", "why", "which", "what", "whats", "can", "cant", "cannot", "does", "do", "is it", "is there",
        "is my", "are you", "will", "not", "no", "never", "nothing", "none", "dont", "doesnt", "didnt", "isnt", "wont",
        "stop*", "fail*", "broken", "error*", "wrong*", "unable", "slow*", "lag*", "stuck", "lost", "lose", "miss*", "cut*",
        "keeps", "takes", "want*", "need*", "help", "problem*", "issue*", "trouble", "turn", "change", "disable", "enable",
        "remove", "delete", "uninstall", "install*", "hide", "move", "switch", "choose", "set", "keep", "still", "take", "forever",
        "gone", "vanished", "disappeared", "hurt*", "accident*", "reject*", "instead", "types", "writes", "garbage", "nonsense",
        "gibberish", "cover*", "bad", "ends", "eating", "upload",
    ];

    private static readonly (FeedbackHelpArticle Article, string[][][] Cues)[] Parsed =
    [
        .. FeedbackHelpCatalog.Articles.Select(article => (
            article,
            article.Cues.Select(cue => cue.Split('+').Select(group => group.Split('|')).ToArray()).ToArray())),
    ];

    /// <summary>The answer whose most detailed cue the message meets, or null when none does.</summary>
    public static FeedbackHelpArticle? Find(string? message)
    {
        var words = Words(message);
        if (words.Length == 0 || NeverAnswer.Any(term => Has(words, term))
            || !(message!.Contains('?', StringComparison.Ordinal) || Asking.Any(term => Has(words, term))))
        {
            return null;
        }

        var line = " " + string.Join(' ', words) + " ";
        FeedbackHelpArticle? best = null;
        var bestScore = (Groups: 0, Cues: 0);
        foreach (var (article, cues) in Parsed)
        {
            var met = cues.Where(cue => cue.All(group => group.Any(term => Has(words, line, term)))).ToArray();
            if (met.Length == 0)
            {
                continue;
            }

            var score = (Groups: met.Max(cue => cue.Length), Cues: met.Length);
            if (score.CompareTo(bestScore) > 0)
            {
                best = article;
                bestScore = score;
            }
        }

        return best;
    }

    private static string[] Words(string? message) =>
        new string([.. (message ?? string.Empty)
                .ToLowerInvariant()
                .Where(c => c is not ('\'' or '’'))
                .Select(c => char.IsLetterOrDigit(c) ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool Has(string[] words, string term) => Has(words, " " + string.Join(' ', words) + " ", term);

    private static bool Has(string[] words, string line, string term)
    {
        if (term.EndsWith('*'))
        {
            var start = term[..^1];
            return start.Contains(' ', StringComparison.Ordinal)
                ? line.Contains(" " + start, StringComparison.Ordinal)
                : words.Any(word => word.StartsWith(start, StringComparison.Ordinal));
        }

        return line.Contains(" " + term + " ", StringComparison.Ordinal);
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
