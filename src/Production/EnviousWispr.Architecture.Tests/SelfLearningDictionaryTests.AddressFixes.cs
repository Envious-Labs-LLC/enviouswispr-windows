using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.Learning;
using EnviousWispr.Services.Settings;
using StoreLearnMemory = EnviousWispr.Services.Learning.JsonLearnMemoryStore;

namespace EnviousWispr.Architecture.Tests;

// A hand fix that only puts an address's marks right. Ref: #748.
public sealed partial class SelfLearningDictionaryTests
{
    [Theory]
    [InlineData("lucia.example.com", "lucia@example.com", true)] // the lost sign
    [InlineData("lucia-example.com", "lucia@example.com", true)] // a hyphen for the sign
    [InlineData("lucia@examplecom", "lucia@example.com", true)] // a missing dot
    [InlineData("johnsmith@example.com", "john.smith@example.com", true)]
    [InlineData("lucia example.com", "lucia@example.com", true)]
    [InlineData("lucia.example", "lucia@example", false)] // not a whole address
    [InlineData("lucia@example.com", "lucia.example.com", false)] // a website put back
    [InlineData("logo.2x.png", "logo@2x.png", false)] // a file
    [InlineData("ann@alee.com", "anna@lee.com", false)] // the sign moved: another person's address
    [InlineData("lucia@example.com", "Lucia@Example.com", false)] // capitals only
    public void OnlyMarksThatMakeOneWholeAddressCountAsACorrection(string pasted, string fixedUp, bool learnable) =>
        Assert.Equal(learnable, SavedEmailAddresses.IsMarkRepair(pasted, fixedUp) &&
            !EditAlignment.IsCasingOrPunctuationOnly(pasted, fixedUp));

    [Fact]
    public async Task AnAddressPutRightByHandIsSavedOnceSureAndTheUndoTakesItAway()
    {
        var memory = new StoreLearnMemory(Path.Combine(CreateTempDir(), StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => []);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);
        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true, () => new RulesCorrectionJudge(), observer,
            () => store.Current.UserData.CustomWords, () => [], coordinator, memory);
        const string Fixed = "Write to lucia@example.com today.";

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Write to lucia.example.com today.", new TargetWindowId(10, 1, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Seen only weakly, so it waits.
        observer.Emit(new PastedRegionEvent.Settled(Fixed, SettleEvidence.Weak));
        Assert.Equal(1, watcher.WeakHeldCount);
        Assert.Empty(store.Current.UserData.CustomWords);
        observer.Emit(new PastedRegionEvent.Settled(Fixed, SettleEvidence.Strong));

        var pill = await presenter.ShownQueue.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LearnedCorrectionPillKind.Added, pill.Kind);
        Assert.Equal(["lucia@example.com"], SavedEmailAddresses.FromWords(store.Current.UserData.CustomWords));

        var claimed = coordinator.ClaimUndo(pill.PillId);
        Assert.Equal(LearnedCorrectionUndoOutcome.Undone, await coordinator.PerformUndoAsync(claimed!, pill.PillId));
        Assert.Empty(SavedEmailAddresses.FromWords(store.Current.UserData.CustomWords));
    }

    [Theory]
    [InlineData("My email is lucia.example.com today.", "My email is lucia@example.com today.")]
    [InlineData("My email is luciaexample.com today.", "My email is lucia@example.com today.")]
    [InlineData("Send it to lucia example.com", "Send it to lucia@example.com")]
    [InlineData("The site luciaexample.com is down.", "The site luciaexample.com is down.")]
    [InlineData("Ask Lucia example.com is down.", "Ask Lucia example.com is down.")]
    [InlineData("The supportexample.com page is down.", "The supportexample.com page is down.")]
    [InlineData("Our sales example.com shop opened.", "Our sales example.com shop opened.")]
    public async Task ALearnedAddressWithNoSignAtAllIsWrittenOnlyBesideAMailCue(string said, string expected)
    {
        var words = "lucia support sales".Split(' ').Select(static name =>
        {
            string[] heard = [name + "example.com", name + " example.com"];
            return new CustomWordEntry(heard, name + "@example.com", learnedAliases: heard);
        }).ToArray();
        var result = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), said, "test", DetectedLanguage: "en"),
            words,
            new DeterministicTextOptions(true, false, false, false)));
        var questions = LearnedWordCandidates.Search(
            result.DeterministicText, LearnedWordCandidates.ExtractLearnedWords(words));

        Assert.Equal(expected, result.DeterministicText);
        // The word check after the pipeline leaves these forms alone too, and Quick Add still counts them as known.
        Assert.Empty(questions);
        Assert.True(LearnedWordCandidates.CheckerWouldAsk(words[0].Replacement, "luciaexample.com"));
    }
}
