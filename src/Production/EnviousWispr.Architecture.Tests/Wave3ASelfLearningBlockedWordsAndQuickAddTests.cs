using System.Xml.Linq;
using EnviousWispr.Core.Diagnostics;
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

public sealed class Wave3ASelfLearningBlockedWordsAndQuickAddTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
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
            "ew-wave3a-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Fact]
    public void BlockedWordsRemoveRestoreUndoAndForgetAllRespectStoreFileIdentity()
    {
        var dir = CreateTempDir();
        var path = Path.Combine(dir, StoreLearnMemory.FileName);
        var now = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        var store = new StoreLearnMemory(path, () => now);

        var key1 = CorrectionPairKey.Make("Saurab", "Saurabh");
        var key2 = CorrectionPairKey.Make("Wisper", "EnviousWispr");

        Assert.Equal(LearnUserNoResult.Watching, store.RecordUndo(key1, "Saurab", "Saurabh").Value);
        Assert.Equal(LearnUserNoResult.Blocked, store.RecordUndo(key1, "Saurab", "Saurabh").Value);

        now = now.AddMinutes(5);
        Assert.Equal(LearnUserNoResult.Watching, store.RecordUndo(key2, "Wisper", "EnviousWispr").Value);
        Assert.Equal(LearnUserNoResult.Blocked, store.RecordUndo(key2, "Wisper", "EnviousWispr").Value);

        // Listed newest first with original casing preserved.
        var blocked = store.BlockedPairs;
        Assert.Equal(2, blocked.Count);
        Assert.Equal("Wisper", blocked[0].Heard);
        Assert.Equal("EnviousWispr", blocked[0].Fixed);
        Assert.Equal("Saurab", blocked[1].Heard);
        Assert.Equal("Saurabh", blocked[1].Fixed);

        // Removing returns an unblock token; re-removing missing pair returns null with no write.
        var removal = store.RemoveBlocked(key1);
        Assert.True(removal.Committed);
        var token1 = removal.Value;
        Assert.NotNull(token1);
        Assert.False(store.IsBlocked(key1));
        Assert.Single(store.BlockedPairs);
        Assert.True(store.IsRestorable(token1!));

        var duplicateRemoval = store.RemoveBlocked(key1);
        Assert.True(duplicateRemoval.Committed);
        Assert.Null(duplicateRemoval.Value);

        // Removing the last blocked pair leaves HasStoredMemory false while Undo remains restorable.
        var removal2 = store.RemoveBlocked(key2);
        Assert.True(removal2.Committed);
        var token2 = removal2.Value;
        Assert.NotNull(token2);
        Assert.Empty(store.BlockedPairs);
        Assert.False(store.HasStoredMemory);
        Assert.True(store.IsRestorable(token2!));

        // Undo restores into the same StoreFile fileId across reloads.
        var reloaded = new StoreLearnMemory(path, () => now);
        var restored2 = reloaded.RestoreBlocked(token2!);
        Assert.True(restored2.Committed);
        Assert.True(restored2.Value);
        Assert.True(reloaded.IsBlocked(key2));
        Assert.False(reloaded.IsRestorable(token2!));

        // ForgetAll clears store and permanently invalidates earlier unblock tokens.
        Assert.True(reloaded.ForgetAll());
        Assert.False(reloaded.IsRestorable(token1!));
        var postForgetRestore = reloaded.RestoreBlocked(token1!);
        Assert.True(postForgetRestore.Committed);
        Assert.False(postForgetRestore.Value);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void LookAlikeMisheardEnforcesThresholdsLengthAndLatinScript()
    {
        var visp = LookAlikeMisheard.TryPrepare("Visparize");
        var vesp = LookAlikeMisheard.TryPrepare("Vesperize");
        Assert.NotNull(visp);
        Assert.NotNull(vesp);
        Assert.True(LookAlikeMisheard.IsLookAlike(visp!.Value, vesp!.Value));

        // Identical normalised form returns null (not a distinct look-alike).
        var caseVariant = LookAlikeMisheard.TryPrepare("visparize!");
        Assert.NotNull(caseVariant);
        Assert.Null(LookAlikeMisheard.Score(visp.Value, caseVariant!.Value));
        Assert.False(LookAlikeMisheard.IsLookAlike(visp.Value, caseVariant.Value));

        // Short words (<= 4 chars) require 0.80 bar, preventing "he" / "him" collapse.
        var shortHe = LookAlikeMisheard.TryPrepare("he");
        var shortHim = LookAlikeMisheard.TryPrepare("him");
        Assert.NotNull(shortHe);
        Assert.NotNull(shortHim);
        Assert.True(shortHe!.Value.IsShort);
        Assert.False(LookAlikeMisheard.IsLookAlike(shortHe.Value, shortHim!.Value));

        // Max length 40 & non-Latin exclusion.
        Assert.Null(LookAlikeMisheard.TryPrepare(new string('a', 41)));
        Assert.Null(LookAlikeMisheard.TryPrepare("привет"));
        Assert.Null(LookAlikeMisheard.TryPrepare("日本語"));

        // Accented Latin is preserved and accepted.
        var accented = LookAlikeMisheard.TryPrepare("Renée");
        Assert.NotNull(accented);
        Assert.Equal("renée", accented!.Value.Normalised);
    }

    [Fact]
    public void LookAlikeWitnessRespectsBudgetExpiryAndForgetEpoch()
    {
        var dir = CreateTempDir();
        var path = Path.Combine(dir, StoreLearnMemory.FileName);
        var now = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        var store = new StoreLearnMemory(path, () => now);

        // Record an older refusal that matches within budget, plus 32 newer non-matching entries.
        var oldKey = CorrectionPairKey.Make("visparize", "Wisparize");
        Assert.True(store.RecordJudgeRefusal(oldKey).Committed);

        var baselineAllInside = store.CaptureWitnessBaseline();
        Assert.Equal(oldKey, store.FindLookAlikeWitness("vesperize", "Wisparize", baselineAllInside));

        // A judge refusal added AFTER CaptureWitnessBaseline (same paste watch) must not self-witness.
        var sameWatchKey = CorrectionPairKey.Make("alphaqqq", "Wisparize");
        Assert.True(store.RecordJudgeRefusal(sameWatchKey).Committed);
        Assert.Null(store.FindLookAlikeWitness("alphaqqr", "Wisparize", baselineAllInside));

        // Push 32 newer non-look-alike entries for the same canonical to push oldKey past ComparisonBudget (32).
        for (var i = 0; i < LookAlikeMisheard.ComparisonBudget; i++)
        {
            now = now.AddSeconds(1);
            var distractor = $"zzzz{i:D2}qqqq";
            Assert.True(store.RecordJudgeRefusal(CorrectionPairKey.Make(distractor, "Wisparize")).Committed);
        }

        var baselineBudget = store.CaptureWitnessBaseline();
        Assert.Null(store.FindLookAlikeWitness("vesperize", "Wisparize", baselineBudget));

        // An expired unblocked entry no longer witnesses past 90 days, unless blocked.
        now = now.AddDays(95);
        var expiredBaseline = store.CaptureWitnessBaseline();
        Assert.Null(store.FindLookAlikeWitness("vispar", "Wisparize", expiredBaseline));

        var blockedKey = CorrectionPairKey.Make("visparize", "Wisparize");
        store.RecordUndo(blockedKey, "visparize", "Wisparize");
        store.RecordUndo(blockedKey, "visparize", "Wisparize");
        var blockedBaseline = store.CaptureWitnessBaseline();
        Assert.Equal(blockedKey, store.FindLookAlikeWitness("vesperize", "Wisparize", blockedBaseline));

        // Reloading from disk with Display list present and writing an unrelated refusal must not
        // spuriously bump revision on unchanged blocked entries (sequence equality on Display).
        var reloadedStore = new StoreLearnMemory(path, () => now);
        var baselineAfterReload = reloadedStore.CaptureWitnessBaseline();
        var otherRefusal = CorrectionPairKey.Make("unrelatedx", "OtherWord");
        Assert.True(reloadedStore.RecordJudgeRefusal(otherRefusal).Committed);
        Assert.Equal(blockedKey, reloadedStore.FindLookAlikeWitness("vesperize", "Wisparize", baselineAfterReload));

        // ForgetAll advances ForgetEpoch and invalidates an earlier captured baseline.
        Assert.True(reloadedStore.ForgetAll());
        Assert.Null(reloadedStore.FindLookAlikeWitness("vesperize", "Wisparize", blockedBaseline));
    }

    [Fact]
    public async Task ObservedWatcherAutoLearnsLookAlikeAcrossDictationsWithoutSecondJudgeCall()
    {
        var dir = CreateTempDir();
        var memory = new StoreLearnMemory(Path.Combine(dir, StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var settingsPresenter = new SettingsPresenter(store, AppSettings.Default);
        var vocabulary = new VocabularyPresenter(settingsPresenter);
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter(coordinator);
        coordinator.AttachPresenter(presenter);

        var judgeCalls = 0;
        var judge = new DelegateJudge(req =>
        {
            Interlocked.Increment(ref judgeCalls);
            var decisions = req.Candidates
                .Select(c => new CorrectionJudgeDecision(c.Id, CorrectionJudgeClass.NotCorrection))
                .ToArray();
            return new CorrectionJudgeOutcome.Verdict(decisions, "fake");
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

        // Paste 1: user corrects "visparize" -> "Wisparize", judge refuses and logs refusal to LearnMemory.
        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Please check visparize today.",
            new TargetWindowId(1, 1, "notepad"),
            "en",
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled("Please check Wisparize today.", SettleEvidence.Strong));

        await WaitUntilAsync(() => memory.IsRepeat(CorrectionPairKey.Make("visparize", "Wisparize")));
        Assert.Equal(1, judgeCalls);
        Assert.Empty(store.Current.UserData.CustomWords);

        // Paste 2: user corrects a different look-alike "vesperize" -> "Wisparize"; learned directly without calling judge!
        watcher.OnRecordingStarted();
        observer.ResetStart();
        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Please check vesperize today.",
            new TargetWindowId(1, 1, "notepad"),
            "en",
            DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled("Please check Wisparize today.", SettleEvidence.Strong));

        var pill = await presenter.ShownQueue.Task.WaitAsync(Patience);
        Assert.Equal("Wisparize", pill.Canonical);
        Assert.Equal(1, judgeCalls);
        var saved = Assert.Single(store.Current.UserData.CustomWords);
        Assert.Equal(["vesperize"], saved.LearnedAliases);
    }

    [Fact]
    public async Task HardSwapBeatsSelfLearningInBothOverlapDirectionsAndLongestHardSwapWins()
    {
        // 1. Longest valid Hard swap wins at the same starting token (both phrase vs compound & phrase vs phrase).
        CustomWordEntry[] overlapWords =
        [
            new CustomWordEntry(["open ai"], "OpenAI"),
            new CustomWordEntry(["open ai pro"], "OpenAI Pro"),
            new CustomWordEntry(["alpha beta"], "AlphaBeta"),
            new CustomWordEntry(["alpha beta gamma"], "AlphaBetaGamma"),
        ];
        var longestWon = CustomWordCorrector.Correct("Try open ai pro and alpha beta gamma today.", overlapWords);
        Assert.Equal("Try OpenAI Pro and AlphaBetaGamma today.", longestWon.Text);
        Assert.Equal(2, longestWon.HardSwapSpans.Count);
        Assert.Equal("OpenAI Pro", longestWon.Text.Substring(longestWon.HardSwapSpans[0].Start, longestWon.HardSwapSpans[0].Length));
        Assert.Equal("AlphaBetaGamma", longestWon.Text.Substring(longestWon.HardSwapSpans[1].Start, longestWon.HardSwapSpans[1].Length));

        // 2. Hard swap beats Self-Learning in BOTH directions under excludeLearnedAliases: false.
        var learnedLonger = new CustomWordEntry(
            aliases: ["alpha beta"],
            replacement: "AlphaBeta",
            learnedAliases: ["alpha beta"],
            learnedAt: DateTimeOffset.UtcNow);
        var hardShorter = new CustomWordEntry(["beta"], "BetaFixed");
        var dir1 = CustomWordCorrector.Correct("Say alpha beta here.", [learnedLonger, hardShorter], null, excludeLearnedAliases: false);
        Assert.Equal("Say alpha BetaFixed here.", dir1.Text);

        var learnedShorter = new CustomWordEntry(
            aliases: ["beta"],
            replacement: "BetaLearned",
            learnedAliases: ["beta"],
            learnedAt: DateTimeOffset.UtcNow);
        var hardLonger = new CustomWordEntry(["alpha beta"], "AlphaBetaHard");
        var dir2 = CustomWordCorrector.Correct("Say alpha beta here.", [learnedShorter, hardLonger], null, excludeLearnedAliases: false);
        Assert.Equal("Say AlphaBetaHard here.", dir2.Text);

        // 3. HardSwapSpans prevents LearnedWordCheckStep from rewriting tokens inside a Hard swap,
        //    even after FillerStep shifts offsets in DeterministicTextPipeline.
        var hardProducesCase = new CustomWordEntry(["foo bar"], "baz");
        var learnedTarget = new CustomWordEntry(
            aliases: ["baz"],
            replacement: "BAZ_OVERRIDE",
            learnedAliases: ["baz"],
            learnedAt: DateTimeOffset.UtcNow);
        var pipeline = new DeterministicTextPipeline();
        var req = new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "um foo bar here", "whisper", DetectedLanguage: "en"),
            [hardProducesCase, learnedTarget],
            new DeterministicTextOptions(
                WordCorrectionEnabled: true,
                FillerRemovalEnabled: true,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: false,
                FixLearnedWordsEnabled: true));
        var detResult = await pipeline.ProcessAsync(req).WaitAsync(Patience);
        Assert.Equal("baz here", detResult.Output.Text);
        Assert.Single(detResult.HardSwapSpans);
        Assert.Equal("baz", detResult.Output.Text.Substring(detResult.HardSwapSpans[0].Start, detResult.HardSwapSpans[0].Length));

        var checker = new LearnedWordCheckStep(
            () => new StubChecker(qs => qs.Select(q => new LearnedWordCheckDecision(q.Id, true)).ToArray()));
        var checkOutcome = await checker.ProcessAsync(
            detResult.Output.Text,
            [hardProducesCase, learnedTarget],
            "en",
            detResult.HardSwapSpans).WaitAsync(Patience);
        Assert.Equal("baz here", checkOutcome.Text);
        Assert.Equal(0, checkOutcome.Flagged);

        // Non-overlapping learned token still runs normally, and multi-hunk DP rebasing never mis-anchors
        // an earlier identical phrase when fillers are removed before AND after the Hard swap.
        var multiHunkResult = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "um baz and foo bar and um", "whisper", DetectedLanguage: "en"),
            [hardProducesCase, learnedTarget],
            new DeterministicTextOptions(
                WordCorrectionEnabled: true,
                FillerRemovalEnabled: true,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: false,
                FixLearnedWordsEnabled: true))).WaitAsync(Patience);
        Assert.Equal("baz and baz and", multiHunkResult.Output.Text);
        Assert.Single(multiHunkResult.HardSwapSpans);
        Assert.Equal(new TextSpan(8, 3), multiHunkResult.HardSwapSpans[0]);

        var multiHunkCheck = await checker.ProcessAsync(
            multiHunkResult.Output.Text,
            [hardProducesCase, learnedTarget],
            "en",
            multiHunkResult.HardSwapSpans).WaitAsync(Patience);
        Assert.Equal("BAZ_OVERRIDE and baz and", multiHunkCheck.Text);

        // Attached punctuation (e.g. spoken "period") still preserves HardSwapSpans on "baz".
        var punctResult = await pipeline.ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "um foo bar period", "whisper", DetectedLanguage: "en"),
            [hardProducesCase, learnedTarget],
            new DeterministicTextOptions(
                WordCorrectionEnabled: true,
                FillerRemovalEnabled: true,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: true,
                FixLearnedWordsEnabled: true))).WaitAsync(Patience);
        Assert.Equal("baz.", punctResult.Output.Text);
        Assert.Single(punctResult.HardSwapSpans);
        Assert.Equal("baz", punctResult.Output.Text.Substring(punctResult.HardSwapSpans[0].Start, punctResult.HardSwapSpans[0].Length));
        var punctCheck = await checker.ProcessAsync(
            punctResult.Output.Text,
            [hardProducesCase, learnedTarget],
            "en",
            punctResult.HardSwapSpans).WaitAsync(Patience);
        Assert.Equal("baz.", punctCheck.Text);
        Assert.Equal(0, punctCheck.Flagged);

        var bothText = CustomWordCorrector.Correct("Say foo bar and baz.", [hardProducesCase, learnedTarget], null, excludeLearnedAliases: true);
        var bothCheck = await checker.ProcessAsync(
            bothText.Text,
            [hardProducesCase, learnedTarget],
            "en",
            bothText.HardSwapSpans).WaitAsync(Patience);
        Assert.Equal("Say baz and BAZ_OVERRIDE.", bothCheck.Text);
    }

    [Fact]
    public async Task QuickAddSaveKindPolicyAndVocabularyPersistenceRespectCheckerWouldAskAndEditsProvenance()
    {
        // CheckerWouldAsk rules.
        Assert.False(LearnedWordCandidates.CheckerWouldAsk("Saurabh", ""));
        Assert.False(LearnedWordCandidates.CheckerWouldAsk("Saurabh", "Saurabh"));
        Assert.True(LearnedWordCandidates.CheckerWouldAsk("Saurabh", "saurabh"));
        Assert.True(LearnedWordCandidates.CheckerWouldAsk("Saurabh", "saurab"));

        // Exact canonical spelling forces Hard swap.
        var exact = QuickAddSavePolicy.Evaluate("Saurabh", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true);
        Assert.False(exact.SelfLearningEnabled);
        Assert.Equal(QuickAddSaveKind.HardSwap, exact.EffectiveKind);

        // Different mishearing defaults to Self-Learning when enabled and unblocked.
        var misheard = QuickAddSavePolicy.Evaluate("saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true);
        Assert.True(misheard.SelfLearningEnabled);
        Assert.Equal(QuickAddSaveKind.SelfLearning, misheard.EffectiveKind);

        // User explicit Hard swap choice sticks unless createdFromEdits.
        var pickedHardSwap = QuickAddSavePolicy.Evaluate(
            "saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true, preferredKind: QuickAddSaveKind.HardSwap);
        Assert.Equal(QuickAddSaveKind.HardSwap, pickedHardSwap.EffectiveKind);

        var fromEdits = QuickAddSavePolicy.Evaluate(
            "saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true, createdFromEdits: true, preferredKind: QuickAddSaveKind.HardSwap);
        Assert.False(fromEdits.HardSwapEnabled);
        Assert.Equal(QuickAddSaveKind.SelfLearning, fromEdits.EffectiveKind);

        // FixLearnedWords off or Blocked pair forces Hard swap.
        var fixOff = QuickAddSavePolicy.Evaluate("saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: false);
        Assert.False(fixOff.SelfLearningEnabled);
        Assert.Equal(QuickAddSaveKind.HardSwap, fixOff.EffectiveKind);
        Assert.Equal(QuickAddSavePolicy.FixLearnedWordsOffNotice, fixOff.RestrictionNotice);

        var blocked = QuickAddSavePolicy.Evaluate("saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true, isPairBlocked: true);
        Assert.False(blocked.SelfLearningEnabled);
        Assert.Equal(QuickAddSaveKind.HardSwap, blocked.EffectiveKind);

        var blockedFromEdits = QuickAddSavePolicy.Evaluate(
            "saurab", "Saurabh", dictionaryEnabled: true, fixLearnedWordsEnabled: true, isPairBlocked: true, createdFromEdits: true);
        Assert.False(blockedFromEdits.SelfLearningEnabled);
        Assert.True(blockedFromEdits.HardSwapEnabled);
        Assert.Equal(QuickAddSaveKind.HardSwap, blockedFromEdits.EffectiveKind);

        // Presenter persistence keeps zero-alias entries intact, separates distinct strictness/casing,
        // leaves LearnedAt null on manual Quick Add, and uses EffectiveLearnedAliases when merging.
        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        var zeroAlias = new CustomWordEntry([], "UnrelatedCanonical");
        var legacyLearned = new CustomWordEntry(["oldlearnt"], "LegacyWord", learnedAt: now);
        var strictOther = new CustomWordEntry(["strictsrc"], "Saurabh", MatchStrictness.Strict);
        var store = new InMemorySettingsStore(
            AppSettings.Default with { UserData = new ReusableUserData([zeroAlias, legacyLearned, strictOther], []) });
        var presenter = new VocabularyPresenter(new SettingsPresenter(store, store.Current));

        var saveSelfLearning = await presenter.SaveQuickAddWordAsync(
            "saurab", "Saurabh", MatchStrictness.Default, QuickAddSaveKind.SelfLearning, now).WaitAsync(Patience);
        Assert.True(saveSelfLearning.Saved);
        var entry1 = Assert.Single(store.Current.UserData.CustomWords, w => w.Replacement == "Saurabh" && w.Strictness == MatchStrictness.Default);
        Assert.Equal(["saurab"], entry1.LearnedAliases);
        Assert.Null(entry1.LearnedAt);
        Assert.Contains(store.Current.UserData.CustomWords, w => w.Replacement == "UnrelatedCanonical");
        Assert.Contains(store.Current.UserData.CustomWords, w => w.Replacement == "Saurabh" && w.Strictness == MatchStrictness.Strict);

        var saveHardSwap = await presenter.SaveQuickAddWordAsync(
            "sorob", "Saurabh", MatchStrictness.Default, QuickAddSaveKind.HardSwap, now).WaitAsync(Patience);
        Assert.True(saveHardSwap.Saved);
        var entry2 = Assert.Single(store.Current.UserData.CustomWords, w => w.Replacement == "Saurabh" && w.Strictness == MatchStrictness.Default);
        Assert.Contains("saurab", entry2.Aliases);
        Assert.Contains("sorob", entry2.Aliases);
        Assert.Equal(["saurab"], entry2.LearnedAliases);
        Assert.False(entry2.IsPureAutoLearned);

        // Merging a Hard swap onto a legacy LearnedAt entry keeps prior learned aliases learned.
        var saveHardOnLegacy = await presenter.SaveQuickAddWordAsync(
            "oldmanual", "LegacyWord", MatchStrictness.Default, QuickAddSaveKind.HardSwap, now).WaitAsync(Patience);
        Assert.True(saveHardOnLegacy.Saved);
        var legacyAfter = Assert.Single(store.Current.UserData.CustomWords, w => w.Replacement == "LegacyWord");
        Assert.Equal(["oldlearnt"], legacyAfter.LearnedAliases);
        Assert.Contains("oldmanual", legacyAfter.Aliases);

        // Builtin alias saved as Hard swap removes only that alias from LearnedAliases; a second row
        // with a different strictness gets a distinct Id without duplicating built-in aliases.
        var claudeHardSwap = await presenter.SaveQuickAddWordAsync(
            "clod", "Claude", MatchStrictness.Default, QuickAddSaveKind.HardSwap, now).WaitAsync(Patience);
        Assert.True(claudeHardSwap.Saved);
        var claudeFirst = Assert.Single(store.Current.UserData.CustomWords, w => w.Replacement == "Claude");
        Assert.DoesNotContain("clod", claudeFirst.LearnedAliases);
        Assert.Contains("clawed", claudeFirst.LearnedAliases);
        Assert.Equal("Say Claude now.", CustomWordCorrector.Correct("Say clod now.", store.Current.UserData.EffectiveCustomWords(), null, excludeLearnedAliases: true).Text);

        var claudeStrictExtra = await presenter.SaveQuickAddWordAsync(
            "clawd", "Claude", MatchStrictness.Strict, QuickAddSaveKind.HardSwap, now).WaitAsync(Patience);
        Assert.True(claudeStrictExtra.Saved);
        var allClaudes = store.Current.UserData.CustomWords.Where(w => w.Replacement == "Claude").ToArray();
        Assert.Equal(2, allClaudes.Length);
        Assert.NotEqual(allClaudes[0].Id, allClaudes[1].Id);
    }

    [Fact]
    public void DictionaryHelpCatalogAndUiMarkupExposePausedNoticesBlockedWordsAndHelpTab()
    {
        Assert.Equal(3, DictionaryHelpCatalog.TourSteps.Count);
        Assert.Equal(10, DictionaryHelpCatalog.Questions.Count);
        Assert.NotEmpty(DictionaryHelpCatalog.Filter(DictionaryHelpTopic.SelfLearning));
        Assert.NotEmpty(DictionaryHelpCatalog.Filter(DictionaryHelpTopic.AddingWords));
        Assert.NotEmpty(DictionaryHelpCatalog.Filter(DictionaryHelpTopic.General));
        Assert.All(DictionaryHelpCatalog.Questions, q =>
        {
            Assert.DoesNotContain("Mac", q.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("menu bar", q.Answer, StringComparison.OrdinalIgnoreCase);
        });

        var root = FindRepositoryRoot();
        var dictXaml = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml"));
        var xamlNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        XElement? FindByName(string name) =>
            dictXaml.Descendants().SingleOrDefault(e => (string?)e.Attribute(xamlNs + "Name") == name);

        Assert.Null(FindByName("DictTabHelp"));
        Assert.Null(FindByName("DictPanelHelp"));
        Assert.NotNull(FindByName("DictTabQuickAdd"));
        Assert.NotNull(FindByName("DictPanelQuickAdd"));
        Assert.NotNull(FindByName("QuickAddStep1Card"));
        Assert.NotNull(FindByName("QuickAddStep2Card"));
        Assert.NotNull(FindByName("QuickAddStep3Card"));
        Assert.NotNull(FindByName("QuickAddCurrentShortcutText"));
        Assert.NotNull(FindByName("QuickAddOpenDialogButton"));
        Assert.NotNull(FindByName("DictPacksPausedBanner"));
        Assert.NotNull(FindByName("DictLearnFromPausedBanner"));
        Assert.NotNull(FindByName("ManageBlockedWordsButton"));
        Assert.NotNull(FindByName("FixLearnedWordsStatusText"));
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

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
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

    private sealed class StubChecker(Func<IReadOnlyList<LearnedWordCheckQuestion>, IReadOnlyList<LearnedWordCheckDecision>> fn)
        : ILearnedWordChecker
    {
        public string ArmName => "stub";
        public bool ScoresAreComparable => false;

        public Task<LearnedWordCheckResult?> DecideAsync(
            IReadOnlyList<LearnedWordCheckQuestion> questions,
            string? language,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<LearnedWordCheckResult?>(new LearnedWordCheckResult(fn(questions), "stub"));
    }

    private sealed class InMemorySettingsStore(AppSettings? initial = null) : ISettingsStore
    {
        public AppSettings Current { get; private set; } = initial ?? AppSettings.Default;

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
            return Task.FromResult(new SettingsResetResult(true));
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
        public TaskCompletionSource<LearnedCorrectionPillModel> ShownQueue { get; private set; } =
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

        public TaskCompletionSource Started { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetStart() =>
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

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
}
