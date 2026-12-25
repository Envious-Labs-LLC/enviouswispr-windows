using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.Learning;
using EnviousWispr.Services.Settings;
using StoreLearnMemory = EnviousWispr.Services.Learning.JsonLearnMemoryStore;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave14APossessiveLearningParityTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly EditAlignment.Label[] SubstituteLabels = [EditAlignment.Label.Substitute];
    private static readonly string[] SavedBrands = ["EnviousWispr", "Envious Labs"];
    private static readonly (string Original, string Corrected, string ExpectedOriginal)[] AcceptedPossessivePairs =
    [
        ("Quentin's", "Qwen's", "Quentin"),
        ("Quentin\u2019s", "Qwen\u2019s", "Quentin"),
        ("Quentin's", "Qwen\u2019s", "Quentin"),
        ("QUENTIN'S", "Qwen's", "QUENTIN"),
    ];

    private static readonly (string Original, string Corrected)[] RejectedPossessiveOrContractionPairs =
    [
        ("its", "it's"),
        ("James", "James's"),
        ("os", "O's"),
        ("he's", "she's"),
        ("He's", "She's"),
        ("That's", "What's"),
        ("quentin's", "qwen's"),
        ("can't", "won't"),
        ("Quentin's", "Qwen'll"),
        ("Everyone's", "Qwen's"),
        ("Quentin's", "There's"),
    ];

    private static readonly string[] AcceptedPossessiveSentences =
    [
        "rate Quentin's model",
        "rate Quentin\u2019s.",
        "RATE QUENTIN'S MODEL",
        "Quentin's",
    ];

    private static readonly string[] RejectedPossessiveSentences =
    [
        "rate Quentin'd go",
        "rate Quentin'sx",
        "rate Quentinx",
        "rate Quentin'",
        "rate Quentin-x",
        "rate Quentin.io",
    ];

    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private string CreateTempDir()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "ew-wave14a-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Fact]
    public void PossessiveNamePairLearnsBareNameWhileContractionsAndOneSidedEditsStayRejected()
    {
        var emptyInputs = new CorrectionCandidateFilter.Inputs([], [], new HashSet<string>(StringComparer.Ordinal), "en");

        foreach (var (original, corrected, expectedOriginal) in AcceptedPossessivePairs)
        {
            var run = new EditAlignment.Run(original, corrected, 0, 1, 0, 1, SubstituteLabels);
            Assert.Equal(expectedOriginal, run.CoreOriginal);
            Assert.Equal("Qwen", run.CoreReplacement);

            var filtered = Assert.Single(CorrectionCandidateFilter.Filter([run], emptyInputs));
            var candidate = Assert.IsType<CorrectionCandidateFilter.Disposition.Candidate>(filtered.Disposition);
            Assert.Equal(LearnTargetState.New, candidate.Target);
        }

        // Punctuated possessive fix through full word alignment peels shared possessive cleanly.
        var punctuatedAlign = EditAlignment.Align("Rate Quentin's, model.", "Rate Qwen's. model.");
        var punctuatedRun = Assert.Single(punctuatedAlign.Runs);
        Assert.Equal("Quentin", punctuatedRun.CoreOriginal);
        Assert.Equal("Qwen", punctuatedRun.CoreReplacement);

        // Multi-word possessive fix keeps bare multi-word original and replacement.
        var multiWordAlign = EditAlignment.Align("Try Open Eye's model.", "Try OpenAI's model.");
        var multiWordRun = Assert.Single(multiWordAlign.Runs);
        Assert.Equal("Open Eye", multiWordRun.CoreOriginal);
        Assert.Equal("OpenAI", multiWordRun.CoreReplacement);
        var multiFiltered = Assert.Single(CorrectionCandidateFilter.Filter([multiWordRun], emptyInputs));
        Assert.IsType<CorrectionCandidateFilter.Disposition.Candidate>(multiFiltered.Disposition);

        // Contractions, lowercase stems, and one-sided possessive fixes stay refused.
        foreach (var (original, corrected) in RejectedPossessiveOrContractionPairs)
        {
            var run = new EditAlignment.Run(original, corrected, 0, 1, 0, 1, SubstituteLabels);
            var filtered = Assert.Single(CorrectionCandidateFilter.Filter([run], emptyInputs));
            var ineligible = Assert.IsType<CorrectionCandidateFilter.Disposition.Ineligible>(filtered.Disposition);
            Assert.Equal(CorrectionCandidateFilter.IneligibleReason.ContractionEnding, ineligible.Reason);
        }
    }

    [Fact]
    public async Task WatcherWeakHeldPossessiveFixSurvivesNeighbourEditAndSavesBareNameOnce()
    {
        var dir = CreateTempDir();
        var memory = new StoreLearnMemory(Path.Combine(dir, StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);

        var judgeRequests = new List<CorrectionCandidate>();
        var judgeCallCount = 0;
        var judge = new DelegateJudge(req =>
        {
            var call = Interlocked.Increment(ref judgeCallCount);
            lock (judgeRequests)
            {
                judgeRequests.AddRange(req.Candidates);
            }

            if (call == 1)
            {
                return new CorrectionJudgeOutcome.Verdict(
                    req.Candidates
                        .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.CorrectionAndSafe, Probability: 0.80))
                        .ToArray(),
                    "test-judge");
            }

            // Merged neighbour run ("Quentin's team" -> "Qwen's group") is refused by the judge.
            return new CorrectionJudgeOutcome.Verdict(
                req.Candidates
                    .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.NotCorrection))
                    .ToArray(),
                "test-judge");
        });

        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true,
            () => judge,
            observer,
            () => store.Current.UserData.CustomWords,
            () => [],
            coordinator,
            memory,
            logger);

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Ask Quentin's team today",
            new TargetWindowId(1, 1, "notepad"),
            "en",
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);

        // Wait deterministically for WeakHeld recording before neighbour edit + strong settle.
        observer.Emit(new PastedRegionEvent.Settled("Ask Qwen's team today", SettleEvidence.Weak));
        await WaitUntilAsync(() => watcher.WeakHeldCount == 1);
        Assert.False(presenter.ShownQueue.Task.IsCompleted);
        Assert.Empty(store.Current.UserData.CustomWords);

        // Strong settle after neighbour edit merges runs, yet subrange LearnCores still recovers held ("Quentin", "Qwen").
        observer.Emit(new PastedRegionEvent.Settled("Ask Qwen's group today", SettleEvidence.Strong));
        var pill = await presenter.ShownQueue.Task.WaitAsync(Patience);
        Assert.Equal("Qwen", pill.Canonical);

        var saved = Assert.Single(store.Current.UserData.CustomWords);
        Assert.Equal("Qwen", saved.Replacement);
        Assert.Equal(["Quentin"], saved.LearnedAliases);

        lock (judgeRequests)
        {
            Assert.Single(judgeRequests, c => c.Original == "Quentin" && c.Replacement == "Qwen");
        }
    }

    [Fact]
    public async Task WatcherWeakHeldMultiWordPossessiveFixSurvivesNeighbourEditAndTooLongMerge()
    {
        var dir = CreateTempDir();
        var memory = new StoreLearnMemory(Path.Combine(dir, StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);

        var judgeCalls = 0;
        var judge = new DelegateJudge(req =>
        {
            var call = Interlocked.Increment(ref judgeCalls);
            if (call == 1)
            {
                return new CorrectionJudgeOutcome.Verdict(
                    req.Candidates
                        .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.CorrectionAndSafe, Probability: 0.80))
                        .ToArray(),
                    "test-judge");
            }

            return new CorrectionJudgeOutcome.Verdict(
                req.Candidates
                    .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.NotCorrection))
                    .ToArray(),
                "test-judge");
        });

        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true,
            () => judge,
            observer,
            () => store.Current.UserData.CustomWords,
            () => [],
            coordinator,
            memory,
            logger);

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Try Open Eye's old baseline model.",
            new TargetWindowId(1, 2, "notepad"),
            "en",
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);

        // Weak settle holds multi-word ("Open Eye", "OpenAI").
        observer.Emit(new PastedRegionEvent.Settled("Try OpenAI's old baseline model.", SettleEvidence.Weak));
        await WaitUntilAsync(() => watcher.WeakHeldCount == 1);
        Assert.Empty(store.Current.UserData.CustomWords);

        // Neighbour edits produce a 5-word changed run (TooLong), yet contiguous step windows still recover ("Open Eye", "OpenAI").
        observer.Emit(new PastedRegionEvent.Settled("Try OpenAI's brand new production engine.", SettleEvidence.Strong));
        var pill = await presenter.ShownQueue.Task.WaitAsync(Patience);
        Assert.Equal("OpenAI", pill.Canonical);

        var saved = Assert.Single(store.Current.UserData.CustomWords);
        Assert.Equal(["Open Eye"], saved.LearnedAliases);
    }

    [Theory]
    [InlineData(
        "Ask Quentin's team today",
        "Ask Qwen's team today",
        "Ask Qwen's group and Quentin's team today")]
    [InlineData(
        "Compare Quentin's and Claude's results",
        "Compare Qwen's and Claude's results",
        "Compare Qwen's, Quentin's, and Claude's results")]
    public async Task WatcherDoesNotCrossPairRestoredOriginalWordAfterAbandonedWeakHold(
        string pasted,
        string weakEdited,
        string strongEdited)
    {
        var dir = CreateTempDir();
        var memory = new StoreLearnMemory(Path.Combine(dir, StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);

        var asked = new System.Collections.Concurrent.ConcurrentQueue<CorrectionCandidate>();
        var judge = new DelegateJudge(req =>
        {
            foreach (var candidate in req.Candidates)
            {
                asked.Enqueue(candidate);
            }

            return new CorrectionJudgeOutcome.Verdict(
                req.Candidates
                    .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.CorrectionAndSafe, Probability: 0.80))
                    .ToArray(),
                "test-judge");
        });

        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true,
            () => judge,
            observer,
            () => store.Current.UserData.CustomWords,
            () => [],
            coordinator,
            memory,
            logger);

        // The real fix at the end of the final edit gives the test a save to wait for.
        watcher.OnPasteCompleted(new PasteCompletedEvent(
            pasted + " on cuber netties",
            new TargetWindowId(1, 3, "notepad"),
            "en",
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);

        observer.Emit(new PastedRegionEvent.Settled(weakEdited + " on cuber netties", SettleEvidence.Weak));
        await WaitUntilAsync(() => watcher.WeakHeldCount == 1);

        // User restores or keeps original "Quentin's" (including with added comma) -> weak-held pair must NOT be cross-paired and saved.
        // Emitted off the thread pool, so a wrongly released save is queued ahead of the judge and in practice runs first.
        var emit = new Thread(() => observer.Emit(new PastedRegionEvent.Settled(strongEdited + " on Kubernetes", SettleEvidence.Strong)));
        emit.Start();
        emit.Join();
        await presenter.ShownQueue.Task.WaitAsync(Patience);
        observer.Finish(PastedRegionEndReason.Settled);
        await WaitUntilAsync(() => !watcher.IsWatching);
        Assert.DoesNotContain(asked, c => c.Replacement.Contains("Quentin", StringComparison.Ordinal));
        Assert.Equal(["Kubernetes"], store.Current.UserData.CustomWords.Select(w => w.Replacement));
    }

    [Theory]
    // Only words added, the old ones kept in order: nothing was corrected (#586).
    [InlineData("Sam", "Sam Rivera", false)]
    [InlineData("Azure", "Azure DevOps", false)]
    [InlineData("eye", "OpenAI's eye tracker", false)]
    [InlineData("The", "Also the", false)]
    [InlineData("Quentin", "Qwen's, Quentin", false)]
    [InlineData("Quentin", "Quentin's team", false)]
    [InlineData("milk eggs", "milk and eggs today", false)]
    [InlineData("Quentin", "Quentin and Quentin's", false)]
    [InlineData("Sam", "Sam Altman", false, "Sam Altman")] // already in Your Words
    // An old word changed or moved: still a correction.
    [InlineData("Quentin", "Qwen", true)]
    [InlineData("cuber netties", "Kubernetes", true)]
    [InlineData("Cloud Code", "Claude Code", true)]
    [InlineData("Jay", "Jay-Z", true)]
    [InlineData("Jon Smith", "Smith, Jon Lee", true)]
    [InlineData("Let", "Let's Encrypt", true)] // "let's" is a contraction, not "let" made possessive
    public void WordsAddedAroundTheOldOnesAreNotLearned(string heard, string changed, bool learned, string? saved = null)
    {
        var run = new EditAlignment.Run(heard, changed, 0, 1, 0, 1, SubstituteLabels);
        CustomWordEntry[] words = saved is null ? [] : [new CustomWordEntry([], saved)];

        var filtered = Assert.Single(CorrectionCandidateFilter.Filter(
            [run],
            new CorrectionCandidateFilter.Inputs(words, [], new HashSet<string>(), "en")));

        Assert.Equal(learned, filtered.Disposition is CorrectionCandidateFilter.Disposition.Candidate);
    }

    [Theory]
    // Another day, month or number, in figures or words: the person changed their mind (#588).
    [InlineData("Monday", "Tuesday", "en", false)]
    [InlineData("Tuesday", "Thursday", "en", false)]
    [InlineData("May", "March", "en", false)]
    [InlineData("Montag", "Dienstag", "de", false)]
    [InlineData("martes", "jueves", null, false)]
    [InlineData("понедельник", "вторник", "ru", false)]
    [InlineData("12", "15", "en", false)]
    [InlineData("thirteen", "thirty", "en", false)]
    [InlineData("first", "third", "en", false)]
    [InlineData("3rd", "5th", "en", false)]
    [InlineData("3:30", "4:30", "en", false)]
    [InlineData("5pm", "6pm", "en", false)]
    [InlineData("5:00 PM", "6:00 AM", "en", false)]
    [InlineData("5:00 PM", "5:00 AM", "en", false)]
    [InlineData("$15", "$20", "en", false)]
    [InlineData("15%", "20%", "en", false)]
    [InlineData("GPT-4", "GPT-5", "en", false)]
    [InlineData("Q3", "Q4", "en", false)]
    // Another person or place, both known by name.
    [InlineData("Jon", "Joan", "en", false)]
    [InlineData("Boston", "Denver", null, false)]
    [InlineData("Jon", "Joan", "de", true)] // the English word list says nothing about another language
    // Given up on purpose: what was heard is itself a known name (Reno is a city), so it is not rewritten.
    [InlineData("Clyde", "Claude", "en", false)]
    [InlineData("Jamie", "Gemini", "en", false)]
    [InlineData("reno", "Renault", null, false)]
    // A mishearing: one side is no day, number or known name.
    [InlineData("reno", "Renault", "fr", true)]
    [InlineData("Lennox", "Linux", "en", true)] // the list does not know Lennox as a name
    [InlineData("may", "Mei", "en", true)] // two months, in two languages: a name misheard, not a date
    [InlineData("saurab", "Saurabh", "en", true)]
    [InlineData("cloud code", "Claude Code", "en", true)]
    [InlineData("be to be", "B2B", "en", true)]
    [InlineData("M for", "M4", "en", true)]
    [InlineData("cash", "cache", "en", true)]
    public void AChangedDayNumberOrNameIsNotAMishearing(string heard, string changed, string? language, bool asked)
    {
        Assert.True(SeamCasingOracleRuntime.Shared.WarmLanguage("en"));
        var alignment = EditAlignment.Align($"Please note {heard} for us.", $"Please note {changed} for us.");

        var filtered = Assert.Single(CorrectionCandidateFilter.Filter(
            alignment.Runs,
            new CorrectionCandidateFilter.Inputs([], [], new HashSet<string>(), language)));

        if (asked)
        {
            Assert.IsType<CorrectionCandidateFilter.Disposition.Candidate>(filtered.Disposition);
        }
        else
        {
            Assert.Equal(
                new CorrectionCandidateFilter.Disposition.Ineligible(
                    CorrectionCandidateFilter.IneligibleReason.ChangedFact),
                filtered.Disposition);
        }
    }

    [Fact]
    public void WithoutTheWordListANameIsAskedAboutAndADayStillIsNot()
    {
        Assert.Null(new SeamCasingOracleRuntime().LoadedDictionary("en"));
        Assert.False(ChangedFact.Is("Jon", "Joan", "en", englishWords: null));
        Assert.True(ChangedFact.Is("Monday", "Tuesday", "en", englishWords: null));
    }

    [Fact]
    public async Task WatcherNeverSavesAChangedDayEvenOneItWasRefusedBefore()
    {
        var dir = CreateTempDir();
        var memory = new StoreLearnMemory(Path.Combine(dir, StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);

        // The judge says yes to everything, as the local model does for a changed day. A refusal remembered
        // from before would have let the same edit save without asking it.
        memory.RecordJudgeRefusal(CorrectionPairKey.Make("Monday", "Tuesday"));
        var asked = new System.Collections.Concurrent.ConcurrentQueue<CorrectionCandidate>();
        var judge = new DelegateJudge(req =>
        {
            foreach (var candidate in req.Candidates)
            {
                asked.Enqueue(candidate);
            }

            return new CorrectionJudgeOutcome.Verdict(
                req.Candidates
                    .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.CorrectionAndSafe, Probability: 0.99))
                    .ToArray(),
                "test-judge");
        });

        var observer = new FakePastedRegionObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true,
            () => judge,
            observer,
            () => store.Current.UserData.CustomWords,
            () => [],
            coordinator,
            memory,
            logger);

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Ship cuber netties on Monday.",
            new TargetWindowId(1, 4, "notepad"),
            null,
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);

        // The real fix beside it gives the test a save to wait for.
        observer.Emit(new PastedRegionEvent.Settled("Ship Kubernetes on Tuesday.", SettleEvidence.Strong));
        await presenter.ShownQueue.Task.WaitAsync(Patience);
        observer.Finish(PastedRegionEndReason.Settled);
        await WaitUntilAsync(() => !watcher.IsWatching);

        Assert.Equal(["Kubernetes"], store.Current.UserData.CustomWords.Select(w => w.Replacement));
        Assert.Equal(["Kubernetes"], asked.Select(c => c.Replacement));
    }

    [Fact]
    public void LearnedAliasesMatchBeforePossessiveAndDoNotDoublePossessiveCanonical()
    {
        LearnedWord[] learned = [new LearnedWord("Qwen", ["Quentin"])];

        foreach (var text in AcceptedPossessiveSentences)
        {
            var questions = LearnedWordCandidates.Search(text, learned);
            var question = Assert.Single(questions);
            Assert.Equal("quentin", question.OriginalSpan.ToLowerInvariant());
            Assert.Equal("Qwen", question.Word);

            var applied = LearnedWordSpanApplier.Apply(text, questions, [new LearnedWordCheckDecision(question.Id, true)]);
            Assert.Equal(text.Length - "Quentin".Length + "Qwen".Length, applied.Text.Length);
            Assert.Contains("Qwen", applied.Text, StringComparison.Ordinal);
        }

        foreach (var text in RejectedPossessiveSentences)
        {
            Assert.Empty(LearnedWordCandidates.Search(text, learned));
        }

        // Canonical whose own spelling ends in 's is never offered before a possessive ('s's prevention).
        LearnedWord[] nandos = [new LearnedWord("Nando's", ["Nano"])];
        var plainMatch = Assert.Single(LearnedWordCandidates.Search("dinner at Nano tonight", nandos));
        Assert.Equal("Nano", plainMatch.OriginalSpan);
        Assert.Empty(LearnedWordCandidates.Search("dinner at Nano's tonight", nandos));
        Assert.Empty(LearnedWordCandidates.Search("dinner at Nano\u2019s tonight", nandos));
    }

    [Fact]
    public void LearnedWordCandidatesPreservePauseCommaAndQuotedBoundaryMatches()
    {
        LearnedWord[] commaLearned = [new LearnedWord("Kubernetes", ["cue burnett"])];
        var commaMatch = Assert.Single(LearnedWordCandidates.Search("deploy cue, burnett today", commaLearned));
        Assert.Equal("cue, burnett", commaMatch.OriginalSpan);

        LearnedWord[] quotedLearned = [new LearnedWord("Qwen", ["quinten"])];
        Assert.Single(LearnedWordCandidates.Search("say 'quinten'", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten,' please", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten!'", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten?'", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say \u2018quinten\u2019.", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say \"quinten.\"", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten.'", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten's.'", quotedLearned));
        Assert.Single(LearnedWordCandidates.Search("say 'quinten's,' please", quotedLearned));
        Assert.Empty(LearnedWordCandidates.Search("say 'quinten.io'", quotedLearned));
        Assert.Empty(LearnedWordCandidates.Search("say 'quinten now", quotedLearned));
        Assert.Empty(LearnedWordCandidates.Search("say quinten'", quotedLearned));
        Assert.Empty(LearnedWordCandidates.Search("say quinten.io", quotedLearned));
    }

    [Fact]
    public void SharedWholeWordBoundaryProtectsSavedCustomWordsAndSettledPhrasesBeforePossessive()
    {
        LearnedWord[] sales = [new LearnedWord("EnviousSales", ["EnviousWispr", "Envious Labs"])];
        const string possessiveText = "Check the pricing for EnviousWispr's team and Envious Labs\u2019s plan.";

        // Control: without knownSpellings, both possessive occurrences are matched as learned aliases.
        var unprotected = LearnedWordCandidates.Search(possessiveText, sales);
        Assert.Equal(2, unprotected.Count);

        // With saved custom word / settled phrase protection, both remain settled before 's / ’s.
        var protectedQuestions = LearnedWordCandidates.Search(possessiveText, sales, knownSpellings: SavedBrands);
        Assert.Empty(protectedQuestions);

        // Lowercase mishearing still asks while exact saved word before possessive stays settled.
        var lowercaseMatches = LearnedWordCandidates.Search(
            "Check envious wispr's pricing vs EnviousWispr's team.",
            [new LearnedWord("EnviousWispr", ["envious wispr"]), new LearnedWord("EnviousSales", ["EnviousWispr"])],
            knownSpellings: ["EnviousWispr"]);
        var single = Assert.Single(lowercaseMatches);
        Assert.Equal("envious wispr", single.OriginalSpan);
        Assert.Equal("EnviousWispr", single.Word);
    }

    [Fact]
    public async Task CustomWordCorrectorAndLearnedWordCheckStepSharePossessiveBoundaryRules()
    {
        var savedWord = new CustomWordEntry("EnviousWispr", "EnviousWispr");
        var savedPhrase = new CustomWordEntry(["envious labs", "Envious Labs"], "Envious Labs");
        var learnedShadow = new CustomWordEntry(
            aliases: ["EnviousWispr", "Envious Labs"],
            replacement: "EnviousSales",
            learnedAliases: ["EnviousWispr", "Envious Labs"],
            learnedAt: new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero));
        var nandos = new CustomWordEntry("Nano", "Nando's");
        var qBurnettExplicit = new CustomWordEntry(["q burnett's", "q burnett"], "Kubernetes");
        var kubeFuzzy = new CustomWordEntry("Kubernetes", "Kubernetes");
        var complexTerm = new CustomWordEntry("O'Brien", "O'Brien");

        CustomWordEntry[] words = [savedWord, savedPhrase, learnedShadow, nandos, qBurnettExplicit, kubeFuzzy, complexTerm];

        // 1. Saved exact word and settled phrase before straight/curly possessive produce HardSwapSpans and stop LearnedWordCheckStep.
        const string brandInput = "Check EnviousWispr's team and Envious Labs\u2019s plan for O'Brien's review.";
        var brandDet = CustomWordCorrector.Correct(brandInput, words, packWords: null, excludeLearnedAliases: true, reserveExcludedLearnedAliases: true);
        Assert.Equal(brandInput, brandDet.Text);
        Assert.Equal(3, brandDet.HardSwapSpans.Count);
        Assert.Equal("EnviousWispr", brandDet.Text.Substring(brandDet.HardSwapSpans[0].Start, brandDet.HardSwapSpans[0].Length));
        Assert.Equal("Envious Labs", brandDet.Text.Substring(brandDet.HardSwapSpans[1].Start, brandDet.HardSwapSpans[1].Length));
        Assert.Equal("O'Brien", brandDet.Text.Substring(brandDet.HardSwapSpans[2].Start, brandDet.HardSwapSpans[2].Length));

        var step = new LearnedWordCheckStep(() => new ApproveAllChecker());
        var checkedBrands = await step.ProcessAsync(brandDet.Text, words, "en", brandDet.HardSwapSpans).WaitAsync(Patience);
        Assert.Equal(brandInput, checkedBrands.Text);
        Assert.Equal(0, checkedBrands.Flagged);

        // 2. Spoken misheard phrases, explicit 's aliases, and fuzzy words before possessive 's normalize cleanly.
        var rewritten = CustomWordCorrector.Correct(
            "we visited envious labs's office, deployed q burnett's, and updated kuberntes's pod",
            words,
            packWords: null,
            excludeLearnedAliases: true);
        Assert.Equal(
            "we visited Envious Labs's office, deployed Kubernetes, and updated Kubernetes's pod",
            rewritten.Text);

        // 3. Canonical ending in 's rewrites bare occurrence without creating double 's's; invalid endings stay untouched.
        Assert.Equal("dinner at Nando's tonight", CustomWordCorrector.Correct("dinner at Nano tonight", words).Text);
        Assert.Equal("dinner at Nano's tonight", CustomWordCorrector.Correct("dinner at Nano's tonight", words).Text);
        Assert.Equal("EnviousWispr'd go and EnviousWispr.io and don't", CustomWordCorrector.Correct(
            "EnviousWispr'd go and EnviousWispr.io and don't",
            [savedWord, new CustomWordEntry("don", "DON")]).Text);
        Assert.Equal(
            "Envious Labs'd go and say 'EnviousWispr' and O'Brien'd try O'Brien",
            CustomWordCorrector.Correct(
                "Envious Labs'd go and say 'EnviousWispr' and O'Brien'd try O'Briem",
                [savedWord, savedPhrase, complexTerm]).Text);
        Assert.Equal(
            "Say \u2018EnviousWispr\u2019. Say \u2018EnviousWispr\u2019s\u2019. Say 'EnviousWispr'. Say EnviusWispr' here",
            CustomWordCorrector.Correct(
                "Say \u2018EnviusWispr\u2019. Say \u2018EnviusWispr\u2019s\u2019. Say 'EnviusWispr'. Say EnviusWispr' here",
                [savedWord]).Text);
        var recommendPhrase = new CustomWordEntry("We recommend Kubernetes", "We recommend Kubernetes");
        Assert.Equal(
            "We'd recommend Kubernetes. We recommend Kubernetes.",
            CustomWordCorrector.Correct(
                "We'd recommend Kubernetes. We recommed Kubernetes.",
                [recommendPhrase]).Text);
        var iRecommendPhrase = new CustomWordEntry("I recommend Kubernetes", "I recommend Kubernetes");
        Assert.Equal(
            "I'd recommend Kubernetes. I recommend Kubernetes.",
            CustomWordCorrector.Correct(
                "I'd recommend Kubernetes. I recommed Kubernetes.",
                [iRecommendPhrase]).Text);

        // 4. Fuzzy single-word & fuzzy multi-word matching never swallow or drop trailing possessive 's.
        var intlWord = new CustomWordEntry("Internationalization", "Internationalization");
        var intlPhrase = new CustomWordEntry("Internationalization group", "Internationalization group");
        Assert.Equal(
            "Internationalization's impact",
            CustomWordCorrector.Correct("Internatonalization's impact", [intlWord]).Text);
        Assert.Equal(
            "Internationalization group's impact",
            CustomWordCorrector.Correct("Internatonalization group's impact", [intlPhrase]).Text);

        // 5. Same-start explicit 's hard-swap alias yields cleanly from Pass 0 compound stem fallback.
        var openAiCompound = new CustomWordEntry("OpenAI", "OpenAI");
        var openAiResearch = new CustomWordEntry("open ai's", "OpenAI Research");
        Assert.Equal(
            "ask OpenAI Research about it",
            CustomWordCorrector.Correct("ask open ai's about it", [openAiCompound, openAiResearch]).Text);
        Assert.Equal(
            "ask OpenAI's model",
            CustomWordCorrector.Correct("ask open a i's model", [openAiCompound, openAiResearch]).Text);
    }

    [Fact]
    public async Task TranscriptFinalizerUsesExtractedKnownSpellingsToProtectSavedCustomWordsBeforePossessive()
    {
        var savedViaAlias = new CustomWordEntry("envy wispr", "EnviousWispr");
        var learnedShadow = new CustomWordEntry(
            aliases: ["EnviousWispr"],
            replacement: "EnviousSales",
            learnedAliases: ["EnviousWispr"],
            learnedAt: new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero));
        CustomWordEntry[] words = [savedViaAlias, learnedShadow];

        var pipeline = new DeterministicTextPipeline();
        var effects = new NoOpFinalizationEffects();
        var finalizer = new TranscriptFinalizer(
            pipeline,
            new PolishExecutor(new AllowAllAdmission(), effects, () => words),
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                TimeProvider.System,
                () => System.Globalization.CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(1)),
            new LearnedWordCheckStep(() => new ApproveAllChecker()));

        var result = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), "Check EnviousWispr's team.", "test", DetectedLanguage: "en"),
            words,
            new DeterministicTextOptions(
                WordCorrectionEnabled: true,
                FillerRemovalEnabled: false,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: false,
                FixLearnedWordsEnabled: true),
            SnippetVocabulary.Empty,
            polish: null,
            CancellationToken.None);

        Assert.Equal("Check EnviousWispr's team.", result.Processed.Output.Text);
    }

    [Fact]
    public void SharedIsWholeWordHelperEnforcesPossessiveAndSentencePeriodRules()
    {
        Assert.True(LearnedWordCandidates.IsWholeWord("Quentin's team", 0, 7, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("Quentin's team", 0, 7, allowPossessive: false));
        Assert.True(LearnedWordCandidates.IsWholeWord("Quentin\u2019s.", 0, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'quinten'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'quinten,'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say \u2018quinten\u2019.", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say \"quinten.\"", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'quinten.'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'Quentin's'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'Quentin's.'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("say 'Quentin's,'", 5, 7, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("say 'quinten.io'", 5, 7, allowPossessive: true));
        Assert.True(LearnedWordCandidates.IsWholeWord("the U.S. policy", 4, 4, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("the U.S. policy", 4, 3, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("Quentin'd", 0, 7, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("Quentin-x", 0, 7, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("Quentin.io", 0, 7, allowPossessive: true));
        Assert.False(LearnedWordCandidates.IsWholeWord("Quentin'", 0, 7, allowPossessive: true));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(15);
        }

        Assert.True(condition(), "Condition did not become true within timeout.");
    }

    private sealed class ApproveAllChecker : ILearnedWordChecker
    {
        public string ArmName => "approve-all";
        public bool ScoresAreComparable => false;

        public Task<LearnedWordCheckResult?> DecideAsync(
            IReadOnlyList<LearnedWordCheckQuestion> questions,
            string? language,
            CancellationToken cancellationToken = default)
        {
            var decisions = questions.Select(q => new LearnedWordCheckDecision(q.Id, Approved: true)).ToArray();
            return Task.FromResult<LearnedWordCheckResult?>(new LearnedWordCheckResult(decisions, ArmName));
        }
    }

    private sealed class DelegateJudge(Func<CorrectionJudgeRequest, CorrectionJudgeOutcome> fn) : ICorrectionJudge
    {
        public ValueTask<CorrectionJudgeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new CorrectionJudgeCapabilities(
                CanRunOnThisDevice: true,
                ExecutionIdentity: new Dictionary<string, string>(StringComparer.Ordinal)));

        public Task<CorrectionJudgeOutcome> JudgeAsync(CorrectionJudgeRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(fn(request));
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettings Current { get; private set; } = AppSettings.Default;

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SettingsLoadResult(Current, SettingsLoadStatus.Loaded));

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default)
        {
            Current = replacement;
            return Task.FromResult(new SettingsResetResult(false));
        }
    }

    private sealed class CapturingLogger(List<AppLogEntry> entries) : IAppLogger
    {
        public void Write(AppLogEntry entry)
        {
            lock (entries)
            {
                entries.Add(entry);
            }
        }
    }

    private sealed class FakePresenter(LearnedCorrectionCoordinator coordinator) : ILearnedCorrectionPresenter
    {
        public TaskCompletionSource<LearnedCorrectionPillModel> ShownQueue { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Show(LearnedCorrectionPillModel pill)
        {
            coordinator.PillAdmitted(pill.PillId);
            ShownQueue.TrySetResult(pill);
        }

        public void ShowUndone(Guid pillId) { }
        public void ShowUndoError(Guid pillId) { }
        public void ShowSaveError(string canonical) { }
        public void Close(Guid pillId) { }
    }

    private sealed class FakePastedRegionObserver : IPastedRegionObserver
    {
        private Action<PastedRegionEvent>? _onEvent;
        public bool IsObserving { get; private set; }

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartObservationAsync(
            PasteCompletedEvent paste,
            Action<PastedRegionEvent> onEvent,
            Action<string> onSkipped,
            CancellationToken cancellationToken = default)
        {
            _onEvent = onEvent;
            IsObserving = true;
            Started.TrySetResult();
            return Task.CompletedTask;
        }

        public void Emit(PastedRegionEvent ev) => _onEvent?.Invoke(ev);

        public void Finish(PastedRegionEndReason reason)
        {
            IsObserving = false;
            _onEvent?.Invoke(new PastedRegionEvent.Ended(reason));
        }

        public void CancelObservation() => IsObserving = false;
    }

    private sealed class AllowAllAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(true, new NoOpLease()));

        private sealed class NoOpLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NoOpFinalizationEffects : ITranscriptFinalizationEffects
    {
        public IPolishAttemptEffects Polish => this;
        public void RecordDeterministicProcessingStarted() { }
        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly) { }
        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken) => Task.CompletedTask;
        public void RecordPolishStarted(string providerId) { }
        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) { }
        public void RecordPolishRefused() { }
        public void RecordLearnedWordCheck(long elapsedMilliseconds, DiagnosticProvider? provider, bool changed) { }
        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false) { }
    }
}
