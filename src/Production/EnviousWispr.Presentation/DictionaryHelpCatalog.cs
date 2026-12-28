namespace EnviousWispr.Presentation;

public enum DictionaryHelpTopic
{
    All,
    SelfLearning,
    AddingWords,
    General,
}

public sealed record DictionaryHelpTourStep(
    int Number,
    string Title,
    string Description);

public sealed record DictionaryHelpQuestion(
    DictionaryHelpTopic Topic,
    string Prompt,
    string Answer);

/// <summary>
/// Guided tour steps and filterable FAQ content for Dictionary Help (#5268).
/// Windows-adapted copy avoiding platform-mismatched terms and banned dash characters.
/// </summary>
public static class DictionaryHelpCatalog
{
    public const string TourHeading = "How to teach EnviousWispr words";
    public const string TourSubtitle = "Three ways to help EnviousWispr get names, acronyms, and specialty terms right.";

    public static IReadOnlyList<DictionaryHelpTourStep> TourSteps { get; } =
    [
        new(
            1,
            "Fix a mistake once or twice",
            "Correct a word right after dictating and EnviousWispr can learn it automatically from your edit."),
        new(
            2,
            "Add words or turn on packs",
            "Add words and mishearings in Your Words, or turn on Vocabulary Packs for ready-made industry terms."),
        new(
            3,
            "Quick Add from any app",
            "Highlight a misheard word in any app and press your \"Add selected word to Dictionary\" shortcut to add it right away."),
    ];

    public static IReadOnlyList<DictionaryHelpQuestion> Questions { get; } =
    [
        new(
            DictionaryHelpTopic.SelfLearning,
            "How does Self-Learning pick up a word?",
            "When you paste a dictation and fix a word right away, EnviousWispr spots the edit, checks that it is a real vocabulary fix, and saves it to Your Words."),
        new(
            DictionaryHelpTopic.SelfLearning,
            "Will it learn everyday typos or phrasing changes?",
            "It filters out routine wording edits and checks context before learning. When a fixed word looks closely like one you corrected before, EnviousWispr can also confirm it faster."),
        new(
            DictionaryHelpTopic.SelfLearning,
            "What happens if I undo or remove a learned word?",
            "Undoing a learned notification or removing a learned spelling twice adds that pair to Blocked words so EnviousWispr stops suggesting it. You can unblock any pair or reset learning memory from Learn From."),
        new(
            DictionaryHelpTopic.SelfLearning,
            "Can it import words from lists I already have?",
            "Yes. Use Import in Your Words or Learn From to bring in words from another dictation app, a CSV or text file, or text you copied to the clipboard."),
        new(
            DictionaryHelpTopic.AddingWords,
            "When should I choose Self-Learning vs Hard swap?",
            "Choose Self-Learning when the mishearing could be a real English word in other sentences, so with Fix words it learned on, the app reads the sentence on this PC and writes your word only where it fits, instead of always replacing. Choose Hard swap when you always want the spoken form replaced immediately."),
        new(
            DictionaryHelpTopic.AddingWords,
            "What do Balanced, Loose, and Strict match rules mean?",
            "Balanced matches exact aliases and close phonetic variants. Loose catches broader similar-sounding variants in noisy audio. Strict applies only when the spoken text matches closely."),
        new(
            DictionaryHelpTopic.AddingWords,
            "How do Vocabulary Packs interact with my own words?",
            "Words you add yourself always take priority over Vocabulary Packs. Inside any pack, you can turn off individual words or add extra mishearings without losing pack defaults."),
        new(
            DictionaryHelpTopic.General,
            "Why are packs and learned fixes paused?",
            "When Enable Dictionary at the top of Dictionary is turned off, all custom words, vocabulary packs, and learned fixes pause until you turn Enable Dictionary back on."),
        new(
            DictionaryHelpTopic.General,
            "How do I capture a word from another app?",
            "Select the misheard word in any app on your PC and press your \"Add selected word to Dictionary\" shortcut to jump straight into Quick Add with that selection filled in."),
        new(
            DictionaryHelpTopic.General,
            "Does my dictionary stay local on my PC?",
            "Yes. Custom words, pack settings, snippets, and learning memory stay locally in your app data folder on this PC."),
    ];

    public static IReadOnlyList<DictionaryHelpQuestion> Filter(DictionaryHelpTopic topic) =>
        topic == DictionaryHelpTopic.All
            ? Questions
            : Questions.Where(q => q.Topic == topic).ToArray();
}
