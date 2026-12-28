using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.LLM.SmallModels;
using EnviousWispr.PostProcessing.Learning;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.Learning;
using EnviousWispr.Services.Settings;
using StoreLearnMemory = EnviousWispr.Services.Learning.JsonLearnMemoryStore;

namespace EnviousWispr.Architecture.Tests;

public sealed class DictionaryJudgeTests : IDisposable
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
            catch (IOException)
            {
            }
        }
    }

    private string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "ew-dictionary-judge-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Fact]
    public async Task TheModelScoresBecomeAVerdictToLearnAndACheckOfTheWord()
    {
        var model = new FakeScoring(question => question.Word switch
        {
            "Saurabh" => new DictionaryScores(Learn: 3.3652, Meant: 1.3311),
            _ => new DictionaryScores(Learn: 3.36, Meant: 1.33),
        });
        using var judge = new DictionaryJudge(() => model);
        const string pasted = "Ask saurab to use jay son now.";
        var request = Request(pasted, ("saurab", "Saurabh"), ("jay son", "JSON"));

        var verdict = Assert.IsType<CorrectionJudgeOutcome.Verdict>(await judge.JudgeAsync(request));
        var check = await judge.DecideAsync(request.Questions, "en");

        Assert.Equal("dictionary-judge", verdict.ProviderId);
        Assert.Equal(
            [CorrectionJudgeClass.CorrectionButUnsafe, CorrectionJudgeClass.NotCorrection],
            verdict.Decisions.Select(decision => decision.Verdict));
        Assert.Equal(1 / (1 + Math.Exp(-3.3652)), verdict.Decisions[0].Probability!.Value, 12);
        Assert.NotNull(check);
        Assert.Equal("dictionary-judge", check.ProviderId);
        Assert.False(check.UsedFallback);
        Assert.Equal([true, false], check.Decisions.Select(decision => decision.Approved));
        Assert.Equal(1 / (1 + Math.Exp(-1.3311)), check.Decisions[0].Score!.Value, 12);

        // What the model reads: the words before, the heard words, the words after and the written word.
        Assert.Equal(new DictionaryQuestion("Ask ", "saurab", " to use jay son now.", "Saurabh"), model.Asked[0]);
        Assert.Equal(new DictionaryQuestion("Ask saurab to use ", "jay son", " now.", "JSON"), model.Asked[1]);
    }

    [Fact]
    public async Task AModelThatWillNotLoadSaysSoOnceAndThePlainRulesDecide()
    {
        var loads = 0;
        var reported = new List<string>();
        using var judge = new DictionaryJudge(
            () =>
            {
                Interlocked.Increment(ref loads);
                throw new DictionaryModelException(DictionaryModelFailure.DamagedFile);
            },
            reported.Add);
        var request = Request("Ask saurab today.", ("saurab", "Saurabh"));

        Assert.Equal(new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Unavailable), await judge.JudgeAsync(request));
        judge.Release();
        Assert.Null(await judge.DecideAsync(request.Questions, "en"));
        Assert.False((await judge.GetCapabilitiesAsync()).CanRunOnThisDevice);
        Assert.Equal(1, loads);
        Assert.Equal([nameof(DictionaryModelFailure.DamagedFile)], reported);

        var fallbackJudge = new FallbackCorrectionJudge(() => judge, new RulesCorrectionJudge());
        var verdict = Assert.IsType<CorrectionJudgeOutcome.Verdict>(await fallbackJudge.JudgeAsync(request));
        Assert.Null(verdict.ProviderId);
        Assert.Equal(CorrectionJudgeClass.CorrectionAndSafe, verdict.Decisions[0].Verdict);

        var fallbackChecker = new FallbackLearnedWordChecker(() => judge, new DeterministicLearnedWordChecker());
        var check = await fallbackChecker.DecideAsync(request.Questions, "en");
        Assert.NotNull(check);
        Assert.True(check.UsedFallback);
        Assert.Null(check.ProviderId);
    }

    [Fact]
    public async Task AMissingModelFileIsNotAvailableAndPreparingItDoesNothing()
    {
        var reported = new List<string>();
        using var judge = new DictionaryJudge(CreateTempDir(), reported.Add);

        judge.Prepare();

        Assert.False((await judge.GetCapabilitiesAsync()).CanRunOnThisDevice);
        Assert.Empty(reported);
        Assert.Equal(
            new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Unavailable),
            await judge.JudgeAsync(Request("Ask saurab.", ("saurab", "Saurabh"))));
        Assert.Equal([nameof(DictionaryModelFailure.MissingFile)], reported);
    }

    [Fact]
    public async Task AQuestionThatStopsWaitingLeavesTheLoadRunningForTheNextOne()
    {
        using var gate = new ManualResetEventSlim();
        var loads = 0;
        var model = new FakeScoring(_ => new DictionaryScores(Learn: 8, Meant: 8));
        using var judge = new DictionaryJudge(() =>
        {
            Interlocked.Increment(ref loads);
            Assert.True(gate.Wait(Patience));
            return model;
        });
        var request = Request("Ask saurab.", ("saurab", "Saurabh"));
        using var cancel = new CancellationTokenSource();

        var waiting = judge.JudgeAsync(request, cancel.Token);
        await cancel.CancelAsync();
        Assert.Equal(
            new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Cancelled),
            await waiting.WaitAsync(Patience));

        gate.Set();
        Assert.IsType<CorrectionJudgeOutcome.Verdict>(await judge.JudgeAsync(request).WaitAsync(Patience));
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task ReleaseDropsTheModelAndTheNextQuestionLoadsItAgain()
    {
        var models = new List<FakeScoring>();
        using var judge = new DictionaryJudge(() =>
        {
            var model = new FakeScoring(_ => new DictionaryScores(Learn: 8, Meant: 8));
            models.Add(model);
            return model;
        });
        var request = Request("Ask saurab.", ("saurab", "Saurabh"));

        await judge.JudgeAsync(request);
        judge.Release();
        await models[0].Dropped.Task.WaitAsync(Patience);
        Assert.IsType<CorrectionJudgeOutcome.Verdict>(await judge.JudgeAsync(request));

        Assert.Equal(2, models.Count);
        Assert.False(models[1].Dropped.Task.IsCompleted);
    }

    [Fact]
    public async Task TheBackupJudgeAnswersForAnyRefusalButNotForACancel()
    {
        var request = Request("Ask saurab today.", ("saurab", "Saurabh"));
        var rules = new RulesCorrectionJudge();

        foreach (var reason in new[]
                 {
                     CorrectionJudgeBypass.Unavailable,
                     CorrectionJudgeBypass.NotGranted,
                     CorrectionJudgeBypass.Deadline,
                     CorrectionJudgeBypass.Malformed,
                 })
        {
            var fallback = new FallbackCorrectionJudge(() => new StubJudge(new CorrectionJudgeOutcome.Bypass(reason)), rules);
            var outcome = Assert.IsType<CorrectionJudgeOutcome.Verdict>(await fallback.JudgeAsync(request));
            Assert.Null(outcome.ProviderId);
            Assert.Equal(CorrectionJudgeClass.CorrectionAndSafe, outcome.Decisions[0].Verdict);
        }

        var cancelled = new FallbackCorrectionJudge(
            () => new StubJudge(new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Cancelled)),
            rules);
        Assert.Equal(
            new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Cancelled),
            await cancelled.JudgeAsync(request));
    }

    [Fact]
    public async Task TheWatcherAsksEachPairAboutItsOwnSentenceInThePastedText()
    {
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var memory = new StoreLearnMemory(Path.Combine(CreateTempDir(), StoreLearnMemory.FileName));
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], new CapturingLogger([]));
        var asked = new TaskCompletionSource<CorrectionJudgeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var judge = new DelegateJudge((request, _) =>
        {
            asked.TrySetResult(request);
            return Task.FromResult<CorrectionJudgeOutcome>(
                new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Unavailable));
        });
        var observer = new FakeObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true, () => judge, observer, () => [], () => [], coordinator, memory, new CapturingLogger([]));

        const string pasted = "We met. Ask saurab about it, then open cuber netties.";
        watcher.OnPasteCompleted(new PasteCompletedEvent(
            pasted, new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled(
            "We met. Ask Saurabh about it, then open Kubernetes.", SettleEvidence.Strong));
        var request = await asked.Task.WaitAsync(Patience);

        Assert.Equal(["saurab", "cuber netties"], request.Questions.Select(question => question.OriginalSpan));
        Assert.Equal(["Saurabh", "Kubernetes"], request.Questions.Select(question => question.Word));
        Assert.All(request.Questions, question => Assert.Equal(pasted, question.Sentence));
        Assert.All(
            request.Questions,
            question => Assert.Equal("Ask saurab about it, then open cuber netties.", question.ContextText));
    }

    [Fact]
    public async Task APairCorrectedTwiceIsAskedOnceAboutItsFirstSentence()
    {
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var memory = new StoreLearnMemory(Path.Combine(CreateTempDir(), StoreLearnMemory.FileName));
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], new CapturingLogger([]));
        var asked = new TaskCompletionSource<CorrectionJudgeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var judge = new DelegateJudge((request, _) =>
        {
            asked.TrySetResult(request);
            return Task.FromResult<CorrectionJudgeOutcome>(
                new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Unavailable));
        });
        var observer = new FakeObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true, () => judge, observer, () => [], () => [], coordinator, memory, new CapturingLogger([]));

        watcher.OnPasteCompleted(new PasteCompletedEvent(
            "Ask saurab today. Then saurab leaves.", new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled("Ask Saurabh today. Then Saurabh leaves.", SettleEvidence.Strong));
        var request = await asked.Task.WaitAsync(Patience);

        var question = Assert.Single(request.Questions);
        Assert.Equal("Ask saurab today.", question.ContextText);
    }

    [Fact]
    public void TheHeardWordsAreFoundWithoutTheirPunctuationOrPossessive()
    {
        AssertSpan("Ask \"quentin's\" team.", "Ask \"qwen's\" team.", "quentin's");
        AssertSpan("Ask Quentin's team.", "Ask Qwen's team.", "Quentin");
        AssertSpan("We like (open eye), a lot.", "We like (OpenAI), a lot.", "open eye");

        static void AssertSpan(string pasted, string edited, string expected)
        {
            var run = Assert.Single(EditAlignment.Align(pasted, edited).Runs);
            var (start, length) = EditAlignment.CoreSpan(run, pasted) ?? throw new InvalidOperationException("no span");
            Assert.Equal(expected, pasted.Substring(start, length));
            Assert.Null(EditAlignment.CoreSpan(run, "a different text altogether, nothing alike"));
        }
    }

    [Fact]
    public void TheSentenceAroundTheWordsIsTheOneTheModelReads()
    {
        AssertWindow("Hi there. Ask saurab now! Then stop.", "saurab", "Ask saurab now!");
        AssertWindow("One line\nAsk saurab here\nlast line", "saurab", "Ask saurab here");
        AssertWindow("Visit mug.io with saurab today.", "saurab", "Visit mug.io with saurab today.");
        AssertWindow("The U.S. Army asked saurab.", "saurab", "The U.S. Army asked saurab.");

        // A run-on sentence is cut to 200 characters each side of the words, then out to whole words.
        var left = string.Join(' ', Enumerable.Repeat("before", 60));
        var right = string.Join(' ', Enumerable.Repeat("after", 70));
        var text = $"{left} saurab {right}";
        var spot = text.IndexOf("saurab", StringComparison.Ordinal);
        var (start, length) = LearnedWordCandidates.SentenceWindow(text, spot, 6);
        var window = text.Substring(start, length);
        Assert.InRange(window.Length, 350, LearnedWordCandidates.MaxContextUtf16 + 20);
        Assert.StartsWith("before ", window.TrimStart(), StringComparison.Ordinal);
        Assert.EndsWith(" after", window.TrimEnd(), StringComparison.Ordinal);

        static void AssertWindow(string text, string heard, string expected)
        {
            var spot = text.IndexOf(heard, StringComparison.Ordinal);
            var (start, length) = LearnedWordCandidates.SentenceWindow(text, spot, heard.Length);
            Assert.Equal(expected, text.Substring(start, length));
        }
    }

    [Fact]
    public async Task TheWatcherLogsWhichJudgeDecidedAndCancelsTheJudgeOnToggleOff()
    {
        var memory = new StoreLearnMemory(Path.Combine(CreateTempDir(), StoreLearnMemory.FileName));
        var store = new InMemorySettingsStore();
        var vocabulary = new VocabularyPresenter(new SettingsPresenter(store, AppSettings.Default));
        var events = new List<AppLogEntry>();
        var logger = new CapturingLogger(events);
        var coordinator = new LearnedCorrectionCoordinator(vocabulary, memory, () => [], logger);
        var presenter = new FakePresenter();
        coordinator.AttachPresenter(presenter);

        // 1. A model verdict logs the dictionary model; a backup verdict logs no provider.
        using var dictionaryJudge = new DictionaryJudge(() => new FakeScoring(_ => new DictionaryScores(Learn: 8, Meant: 8)));
        var primaryAvailable = true;
        var fallbackJudge = new FallbackCorrectionJudge(
            () => primaryAvailable ? dictionaryJudge : null,
            new RulesCorrectionJudge());
        var observer = new FakeObserver();
        var watcher = new ObservedCorrectionWatcher(
            () => true,
            () => fallbackJudge,
            observer,
            () => store.Current.UserData.CustomWords,
            () => [],
            coordinator,
            memory,
            logger);

        watcher.OnPasteCompleted(new PasteCompletedEvent("Hello saurab.", new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled("Hello Saurabh.", SettleEvidence.Strong));

        await presenter.Shown.Task.WaitAsync(Patience);
        var judged = Assert.Single(events, entry => entry.Event == AppEventCode.LearnJudged);
        Assert.Equal(DiagnosticProvider.DictionaryModel, judged.Provider);
        Assert.NotNull(judged.ElapsedMilliseconds);

        primaryAvailable = false;
        watcher.OnRecordingStarted();
        observer.Reset();
        presenter.Reset();
        events.Clear();
        watcher.OnPasteCompleted(new PasteCompletedEvent("Check partnr today.", new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await observer.Started.Task.WaitAsync(Patience);
        observer.Emit(new PastedRegionEvent.Settled("Check Partnero today.", SettleEvidence.Strong));

        await presenter.Shown.Task.WaitAsync(Patience);
        Assert.Null(Assert.Single(events, entry => entry.Event == AppEventCode.LearnJudged).Provider);

        // 2. An edit flushed by the next recording still reaches the judge.
        var flushStore = new InMemorySettingsStore();
        var flushCoordinator = new LearnedCorrectionCoordinator(
            new VocabularyPresenter(new SettingsPresenter(flushStore, AppSettings.Default)), memory, () => [], logger);
        var flushPresenter = new FakePresenter();
        flushCoordinator.AttachPresenter(flushPresenter);
        var flushObserver = new FakeObserver
        {
            OnFinishFlush = (_, emit) => emit(new PastedRegionEvent.Settled("Hello Zxywo.", SettleEvidence.Strong)),
        };
        var flushWatcher = new ObservedCorrectionWatcher(
            () => true,
            () => new RulesCorrectionJudge(),
            flushObserver,
            () => flushStore.Current.UserData.CustomWords,
            () => [],
            flushCoordinator,
            memory,
            logger);

        flushWatcher.OnPasteCompleted(new PasteCompletedEvent("Hello zxyw.", new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await flushObserver.Started.Task.WaitAsync(Patience);
        flushWatcher.OnRecordingStarted();
        Assert.Equal("Zxywo", (await flushPresenter.Shown.Task.WaitAsync(Patience)).Canonical);

        // 3. Turning learning off cancels a judge still at work.
        var judgeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var judgeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new DelegateJudge(async (_, token) =>
        {
            judgeStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                judgeCancelled.TrySetResult();
            }

            return new CorrectionJudgeOutcome.Bypass(CorrectionJudgeBypass.Cancelled);
        });
        var lastObserver = new FakeObserver();
        var enabled = true;
        var last = new ObservedCorrectionWatcher(
            () => enabled, () => hanging, lastObserver, () => [], () => [], coordinator, memory, logger);

        last.OnPasteCompleted(new PasteCompletedEvent("Hello qwertz.", new TargetWindowId(1, 2, "notepad"), "en", DateTimeOffset.UtcNow));
        await lastObserver.Started.Task.WaitAsync(Patience);
        lastObserver.Emit(new PastedRegionEvent.Settled("Hello Qwertzo.", SettleEvidence.Strong));
        await judgeStarted.Task.WaitAsync(Patience);

        enabled = false;
        last.OnLearnFromEditsChanged(false);
        await judgeCancelled.Task.WaitAsync(Patience);
    }

    /// <summary>A request whose questions are each about the one place of the heard words.</summary>
    private static CorrectionJudgeRequest Request(string pasted, params (string Heard, string Written)[] pairs)
    {
        var candidates = new List<CorrectionCandidate>();
        var questions = new List<LearnedWordCheckQuestion>();
        for (var i = 0; i < pairs.Length; i++)
        {
            var (heard, written) = pairs[i];
            var start = pasted.IndexOf(heard, StringComparison.Ordinal);
            candidates.Add(new CorrectionCandidate(i + 1, heard, written));
            questions.Add(new LearnedWordCheckQuestion(i + 1, pasted, start, heard.Length, 0, pasted.Length, written));
        }

        return new CorrectionJudgeRequest(candidates, questions, "en");
    }

    private sealed class FakeScoring(Func<DictionaryQuestion, DictionaryScores> score) : IDictionaryScoring
    {
        public List<DictionaryQuestion> Asked { get; } = [];

        public TaskCompletionSource Dropped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DictionaryScores Score(DictionaryQuestion question)
        {
            lock (Asked)
            {
                Asked.Add(question);
            }

            return score(question);
        }

        public void Dispose() => Dropped.TrySetResult();
    }

    private sealed class StubJudge(CorrectionJudgeOutcome outcome) : ICorrectionJudge
    {
        public ValueTask<CorrectionJudgeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new CorrectionJudgeCapabilities(true, new Dictionary<string, string>(StringComparer.Ordinal)));

        public Task<CorrectionJudgeOutcome> JudgeAsync(CorrectionJudgeRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(outcome);
    }

    private sealed class DelegateJudge(
        Func<CorrectionJudgeRequest, CancellationToken, Task<CorrectionJudgeOutcome>> judge) : ICorrectionJudge
    {
        public ValueTask<CorrectionJudgeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new CorrectionJudgeCapabilities(true, new Dictionary<string, string>(StringComparer.Ordinal)));

        public Task<CorrectionJudgeOutcome> JudgeAsync(CorrectionJudgeRequest request, CancellationToken cancellationToken = default) =>
            judge(request, cancellationToken);
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettings Current { get; private set; } = AppSettings.Default;

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SettingsLoadResult(Current, SettingsLoadStatus.Loaded));

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default)
        {
            Current = replacement;
            return Task.FromResult(new SettingsResetResult(false));
        }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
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

    private sealed class FakePresenter : ILearnedCorrectionPresenter
    {
        public TaskCompletionSource<LearnedCorrectionPillModel> Shown { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset() =>
            Shown = new TaskCompletionSource<LearnedCorrectionPillModel>(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Show(LearnedCorrectionPillModel pill) => Shown.TrySetResult(pill);
        public void ShowUndone(Guid pillId) { }
        public void ShowUndoError(Guid pillId) { }
        public void ShowSaveError(string canonical) { }
        public void Close(Guid pillId) { }
    }

    private sealed class FakeObserver : IPastedRegionObserver
    {
        private Action<PastedRegionEvent>? _onEvent;

        public Action<PastedRegionEndReason, Action<PastedRegionEvent>>? OnFinishFlush { get; init; }

        public bool IsObserving { get; private set; }

        public TaskCompletionSource Started { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset() =>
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
            if (_onEvent is { } callback)
            {
                OnFinishFlush?.Invoke(reason, callback);
                callback(new PastedRegionEvent.Ended(reason));
            }
        }

        public void CancelObservation() => IsObserving = false;
    }
}
