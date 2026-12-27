using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Pipeline.Meetings;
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
    [InlineData("lucia.smith@example.com", "lucia..smith@example.com", false)] // two dots is no address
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

    // Meeting and preview text have no address pass and no word check.
    [Theory]
    [InlineData("See johnsmith.example.com today.", "See johnsmith.example.com today.")]
    [InlineData("See johnsmithexample.com today.", "See johnsmithexample.com today.")]
    [InlineData("Write to johnsmith@example.com.", "Write to john.smith@example.com.")]
    [InlineData("Ask big.johnsmith@example.com or johnsmith@example.com.au", "Ask big.johnsmith@example.com or johnsmith@example.com.au")]
    [InlineData("Write to x+johnsmith@example.com today.", "Write to x+johnsmith@example.com today.")]
    public void MeetingAndPreviewTextSwapOnlyAWholeAddressSpelledWithItsSign(string said, string expected)
    {
        string[] heard = ["johnsmith.example.com", "johnsmithexample.com", "johnsmith@example.com"];
        CustomWordEntry[] words =
            [new(heard, "john.smith@example.com", learnedAliases: heard, learnedAt: DateTimeOffset.UnixEpoch)];

        Assert.Equal(expected, MeetingTextUtilities.ApplyCustomWords(said, words));
        Assert.Equal(expected, LivePreviewTextFormatter.Format(said, true, words, EnglishSpelling.American, "en"));
    }

    [Theory]
    [InlineData("Write to johnsmith@example.com.", 1)]
    [InlineData("Write to johnsmith@example.com.au today.", 0)]
    [InlineData("Write to bigjohnsmith@example.com today.", 0)]
    [InlineData("Write to big.johnsmith@example.com today.", 0)]
    public void ALearnedAddressSpellingCountsOnlyAsTheWholeAddress(string said, int questions) =>
        Assert.Equal(questions, LearnedWordCandidates.Search(
            said, [new LearnedWord("john.smith@example.com", ["johnsmith@example.com"])]).Count);

    [Fact]
    public async Task ASavedAddressGainsTheSpellingAndTheUndoLeavesTheAddressAsItWas()
    {
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        await vocabulary.AddWordAsync("my work mail", "john.smith@example.com", MatchStrictness.Strict);
        var typed = Assert.Single(store.Current.UserData.CustomWords);
        var memory = new StoreLearnMemory(Path.Combine(CreateTempDir(), StoreLearnMemory.FileName));
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => []);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);
        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true, () => new RulesCorrectionJudge(), observer,
            () => store.Current.UserData.CustomWords, () => [], coordinator, memory);

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Write to johnsmith@example.com today.", new TargetWindowId(10, 1, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        observer.Emit(new PastedRegionEvent.Settled("Write to john.smith@example.com today.", SettleEvidence.Strong));
        var pill = await presenter.ShownQueue.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taught = Assert.Single(store.Current.UserData.CustomWords);
        Assert.Equal(["my work mail", "johnsmith@example.com"], taught.Aliases);
        Assert.Equal(["johnsmith@example.com"], taught.LearnedAliases);
        Assert.Equal((typed.Id, typed.Replacement, typed.Strictness), (taught.Id, taught.Replacement, taught.Strictness));

        await coordinator.PerformUndoAsync(coordinator.ClaimUndo(pill.PillId)!, pill.PillId);
        Assert.Equal(typed, Assert.Single(store.Current.UserData.CustomWords));
    }

    [Theory]
    [InlineData("My email is lucia.example.com today.", "My email is lucia@example.com today.")]
    [InlineData("My email is luciaexample.com today.", "My email is lucia@example.com today.")]
    [InlineData("Send it to lucia example.com", "Send it to lucia@example.com")]
    [InlineData("The site luciaexample.com is down.", "The site luciaexample.com is down.")]
    [InlineData("The website address is luciaexample.com.", "The website address is luciaexample.com.")]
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

    [Fact]
    public async Task ALearnedAddressObeysItsSwitchAndOtherSpellingsStayWithTheWordCheck()
    {
        string[] heard = ["johnsmith.example.com"];
        var word = new CustomWordEntry(heard, "john.smith@example.com", learnedAliases: heard);
        const string Said = "My email is john.smith.example.com";
        var off = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), Said, "test", DetectedLanguage: "en"),
            [word],
            new DeterministicTextOptions(true, false, false, false) { FixLearnedWordsEnabled = false }));

        Assert.Equal(Said, off.DeterministicText);
        // The address pass does not read this spelling, so the word check must still ask about it.
        Assert.Single(LearnedWordCandidates.Search(heard[0], LearnedWordCandidates.ExtractLearnedWords([word])));
    }
}
