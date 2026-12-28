using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The words that say who a message speaks to, taken as they are from macOS.</summary>
internal sealed partial class ScreenReceiver
{
    // A title with one of these is a group, not a person.
    private static readonly FrozenSet<string> GroupWords = new[]
    {
        "team", "crew", "group", "club", "family", "chat", "squad", "project", "committee", "class", "party",
        "trip", "wedding", "birthday", "planning", "review", "launch", "support", "sales", "marketing",
        "design", "suppliers", "friends", "neighbours", "neighbors", "parents", "kids", "house", "flat",
        "meeting", "standup", "sync", "weekly", "daily", "updates", "news", "control"
    }.ToFrozenSet(StringComparer.Ordinal);

    // What a greeting starts with.
    private static readonly string[][] Hello =
    [
        ["hi"], ["hey"], ["hello"], ["dear"], ["morning"], ["hiya"], ["good", "morning"],
        ["good", "afternoon"], ["good", "evening"], ["good", "night"], ["thanks", "so", "much"],
        ["thank", "you", "so", "much"], ["thanks", "a", "lot"], ["many", "thanks"], ["thank", "you"],
        ["thanks"], ["happy", "birthday"], ["congratulations"], ["congrats"], ["welcome", "back"], ["sorry"],
        ["hi", "again"], ["hello", "again"], ["hi", "there"], ["hey", "there"], ["hello", "there"],
    ];

    // After these a comma and a name alone are a sign-off: "Thanks, Daniela".
    private static readonly string[][] AlsoCloses =
    [
        ["thanks"], ["many", "thanks"], ["thank", "you"],
    ];

    // Words that are never the addressed name.
    private static readonly FrozenSet<string> NotNames = new[]
    {
        "there", "team", "all", "everyone", "everybody", "both", "guys", "folks", "again", "so", "a", "the",
        "you", "for", "to", "this", "and", "mom", "mum", "dad", "honey", "love", "buddy", "man", "sir",
        "madam", "yes", "no", "ok", "okay", "well", "sorry", "please", "actually", "just", "i", "we", "it",
        "that", "is", "are", "what", "how", "when", "can", "could", "did", "do", "as", "in", "on", "at", "of",
        "with", "but", "if", "about"
    }.ToFrozenSet(StringComparer.Ordinal);

    // Words that speak to the person whose name stands before them.
    private static readonly FrozenSet<string> SpeaksToYou = new[]
    {
        "i", "i'm", "i've", "i'll", "i’m", "i’ve", "i’ll", "we", "we're", "we’re", "can", "could", "would",
        "will", "did", "do", "are", "have", "how", "what", "when", "where", "why", "which", "please", "just",
        "thanks", "thank", "hope", "any", "quick", "let's", "let’s", "you", "your", "sorry", "it", "it's",
        "it’s", "here", "here's", "here’s", "great", "good", "happy", "congrats", "congratulations", "nice",
        "this"
    }.ToFrozenSet(StringComparer.Ordinal);

    // Short sentences that answer the person at their end: "Sounds good, Danielle."
    private static readonly FrozenSet<string> Answers = new[]
    {
        "sounds good", "got it", "will do", "no problem", "no worries", "perfect", "agreed", "absolutely",
        "sure", "great work", "nice work", "good work", "great job", "good job", "nice job", "well done",
        "of course", "good point", "good idea", "good luck", "take care", "talk soon", "love it", "yes", "no",
        "okay", "ok", "good night", "happy birthday", "congratulations", "congrats", "good morning",
        "thanks again", "all good", "great news", "good news", "bad news", "yeah", "yep", "nope", "oh", "wow",
        "cool", "awesome", "brilliant", "amazing", "great", "nice", "so sorry", "happy anniversary",
        "happy new year", "merry christmas", "see you soon", "see you then", "see you later",
        "see you tomorrow", "good call", "fair enough", "understood", "noted", "exactly", "right", "cheers"
    }.ToFrozenSet(StringComparer.Ordinal);

    // "My friend, Daniela": the name is spoken about.
    private static readonly FrozenSet<string> Relations = new[]
    {
        "friend", "sister", "brother", "boss", "colleague", "manager", "wife", "husband", "partner",
        "daughter", "son", "team", "and", "with", "met", "saw", "teammate", "assistant", "cousin", "neighbor",
        "neighbour"
    }.ToFrozenSet(StringComparer.Ordinal);
}
