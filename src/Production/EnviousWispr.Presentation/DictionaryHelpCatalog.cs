using EnviousWispr.Core.Localization;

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
    public static string TourHeading => Loc.T("How to teach EnviousWispr words");
    public static string TourSubtitle => Loc.T("Three ways to help EnviousWispr get names, acronyms, and specialty terms right.");

    public static IReadOnlyList<DictionaryHelpTourStep> TourSteps { get; } =
    [
        new(
            1,
            Loc.T("Fix a mistake once or twice"),
            Loc.T("Correct a word right after dictating and EnviousWispr can learn it automatically from your edit.")),
        new(
            2,
            Loc.T("Add words or turn on packs"),
            Loc.T("Add words and mishearings in Your Words, or turn on Vocabulary Packs for ready-made industry terms.")),
        new(
            3,
            Loc.T("Quick Add from any app"),
            Loc.T("Highlight a misheard word in any app and press your \"Add selected word to Dictionary\" shortcut to add it right away.")),
    ];

    public static IReadOnlyList<DictionaryHelpQuestion> Questions { get; } =
    [
        new(
            DictionaryHelpTopic.SelfLearning,
            Loc.T("How does Self-Learning pick up a word?"),
            Loc.T("When you paste a dictation and fix a word right away, EnviousWispr spots the edit, checks that it is a real vocabulary fix, and saves it to Your Words.")),
        new(
            DictionaryHelpTopic.SelfLearning,
            Loc.T("Will it learn everyday typos or phrasing changes?"),
            Loc.T("It filters out routine wording edits and checks context before learning. When a fixed word looks closely like one you corrected before, EnviousWispr can also confirm it faster.")),
        new(
            DictionaryHelpTopic.SelfLearning,
            Loc.T("What happens if I undo or remove a learned word?"),
            Loc.T("Undoing a learned notification or removing a learned spelling twice adds that pair to Blocked words so EnviousWispr stops suggesting it. You can unblock any pair or reset learning memory from Learn From.")),
        new(
            DictionaryHelpTopic.SelfLearning,
            Loc.T("Can it import words from lists I already have?"),
            Loc.T("Yes. Use Import in Your Words or Learn From to bring in words from another dictation app, a CSV or text file, or text you copied to the clipboard.")),
        new(
            DictionaryHelpTopic.AddingWords,
            Loc.T("When should I choose Self-Learning vs Hard swap?"),
            Loc.T("Choose Self-Learning when the mishearing could be a real English word in other sentences, so with Fix words it learned on, the app reads the sentence on this PC and writes your word only where it fits, instead of always replacing. Choose Hard swap when you always want the spoken form replaced immediately.")),
        new(
            DictionaryHelpTopic.AddingWords,
            Loc.T("What do Balanced, Loose, and Strict match rules mean?"),
            Loc.T("Balanced matches exact aliases and close phonetic variants. Loose catches broader similar-sounding variants in noisy audio. Strict applies only when the spoken text matches closely.")),
        new(
            DictionaryHelpTopic.AddingWords,
            Loc.T("How do Vocabulary Packs interact with my own words?"),
            Loc.T("Words you add yourself always take priority over Vocabulary Packs. Inside any pack, you can turn off individual words or add extra mishearings without losing pack defaults.")),
        new(
            DictionaryHelpTopic.General,
            Loc.T("Why are packs and learned fixes paused?"),
            Loc.T("When Enable Dictionary at the top of Dictionary is turned off, all custom words, vocabulary packs, and learned fixes pause until you turn Enable Dictionary back on.")),
        new(
            DictionaryHelpTopic.General,
            Loc.T("How do I capture a word from another app?"),
            Loc.T("Select the misheard word in any app on your PC and press your \"Add selected word to Dictionary\" shortcut to jump straight into Quick Add with that selection filled in.")),
        new(
            DictionaryHelpTopic.General,
            Loc.T("Does my dictionary stay local on my PC?"),
            Loc.T("Yes. Custom words, pack settings, snippets, and learning memory stay locally in your app data folder on this PC.")),
    ];

    public static IReadOnlyList<DictionaryHelpQuestion> Filter(DictionaryHelpTopic topic) =>
        topic == DictionaryHelpTopic.All
            ? Questions
            : Questions.Where(q => q.Topic == topic).ToArray();
}
