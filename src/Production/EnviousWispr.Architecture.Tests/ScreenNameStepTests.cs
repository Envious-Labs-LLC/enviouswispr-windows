using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The names step of one paste. When this fails, the paste waits on the name model, or a name goes where it was not
/// said, or a pair the person refused comes back. Ref: #810.
/// </summary>
/// <remarks>The step's limit is counted on a clock that moves only when a test moves it, so a slow machine changes
/// no result. Ref: #881.</remarks>
public sealed class ScreenNameStepTests
{
    // "Shivon" is sure to be Siobhan; whether "Joakim" is Joaquin is a question for the check.
    private const string Said = "Ask Shivon and Joakim about lunch.";

    private static readonly ScreenTake Take = new(
        new TargetWindowId(1),
        "1",
        IsMailBody: false,
        [new ScreenItem(ScreenPart.Text, "Siobhan Keller"), new ScreenItem(ScreenPart.Text, "Joaquin Reyes")]);

    [Fact]
    public async Task ANameThatOnlySoundsAlikeIsWrittenWhenTheCheckSaysSo()
    {
        var found = await Find(Step(new Checker(Yes)));

        Assert.Equal(["Siobhan", "Joaquin"], found.Edits.Select(edit => edit.Shown));
        Assert.Equal(1, found.Questions);
        Assert.Equal(ScreenNameCheckState.Answered, found.Check);
    }

    [Fact]
    public async Task WithoutACheckOnlyTheSureNameChanges()
    {
        var found = await Find(Step(checker: null));

        Assert.Equal(["Siobhan"], found.Edits.Select(edit => edit.Shown));
        Assert.Equal(ScreenNameCheckState.Unavailable, found.Check);
    }

    [Fact]
    public async Task AnswersThatDoNotMatchTheQuestionsCountForNothing()
    {
        var found = await Find(Step(new Checker(async (questions, cancellationToken) =>
        {
            var answer = await Yes(questions, cancellationToken);
            return answer with { Decisions = [.. answer.Decisions.Select(d => d with { QuestionId = d.QuestionId + 100 })] };
        })));

        Assert.Equal(["Siobhan"], found.Edits.Select(edit => edit.Shown));
        Assert.Equal(ScreenNameCheckState.Unavailable, found.Check);
    }

    [Fact]
    public async Task ACheckThatDoesNotAnswerKeepsTheSureNameAndLetsThePasteGo()
    {
        var clock = new Deterministic.ManualClock();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopped = new ManualResetEventSlim();
        var finding = Find(Step(new Checker(async (questions, cancellationToken) =>
        {
            // A model that is slow to stop. The paste does not wait for it.
            cancellationToken.UnsafeRegister(_ => stopped.Wait(Patience + Patience), null);
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The wait ends only by cancellation.");
        }), time: clock));
        await asked.Task.WaitAsync(Patience);

        Assert.Equal(TimeSpan.FromMilliseconds(800), clock.NextDue);
        clock.Advance(TimeSpan.FromMilliseconds(799));
        Assert.False(finding.IsCompleted);
        // On a thread that may not run the paste's next step itself, so the two really run side by side.
        var limitReached = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new ApartContext());
            clock.Advance(TimeSpan.FromMilliseconds(1));
        });
        limitReached.Start();
        var found = await finding;
        stopped.Set();
        Assert.True(limitReached.Join(Patience));

        Assert.Equal(["Siobhan"], found.Edits.Select(edit => edit.Shown));
        Assert.Equal(ScreenNameCheckState.Late, found.Check);
    }

    [Fact]
    public async Task APairThePersonRefusedIsNotWrittenAgain()
    {
        var refused = CorrectionPairKey.Make("Shivon", "Siobhan");

        var found = await Find(Step(new Checker(Yes), key => key == refused));

        Assert.Equal(["Joaquin"], found.Edits.Select(edit => edit.Shown));
    }

    [Fact]
    public async Task WithoutTheEnglishWordsNoNameChanges()
    {
        var found = await Find(new ScreenNameStep(new Checker(Yes), () => null, time: new Deterministic.ManualClock()));

        Assert.Empty(found.Edits);
        Assert.Equal(ScreenNameCheckState.None, found.Check);
    }

    [Fact]
    public async Task AFailureInTheNamesDoesNotStopThePaste()
    {
        var found = await Find(new ScreenNameStep(
            new Checker(Yes), () => throw new InvalidOperationException("The word lists are broken."),
            time: new Deterministic.ManualClock()));

        Assert.Empty(found.Edits);
        Assert.Equal(ScreenNameCheckState.Unavailable, found.Check);
    }

    // A wait on a clock that stands still has no end of its own.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private sealed class ApartContext : SynchronizationContext;

    private static ScreenNameStep Step(
        ILearnedWordChecker? checker, Func<string, bool>? isBlocked = null, TimeProvider? time = null) =>
        new(checker, () => ScreenSpellingTests.Sample, isBlocked, time: time ?? new Deterministic.ManualClock());

    [Theory]
    // In an app that shows code the name in the code is written; anywhere else the words stay.
    [InlineData(true, new[] { "retryCount" })]
    [InlineData(false, new string[0])]
    public async Task ACodeNameIsWrittenOnlyWhereTheWindowShowsCode(bool showsCode, string[] written)
    {
        var step = new ScreenNameStep(
            checker: null, () => ScreenSpellingTests.Sample, codeChecker: new Checker(Yes),
            time: new Deterministic.ManualClock());
        var take = new ScreenTake(new TargetWindowId(1), "1", IsMailBody: false, [new ScreenItem(ScreenPart.Text, "let retryCount = 3")]);

        var found = await step.FindAsync(
            "Set the retry count to five.", take, saved: [], kept: [], codingApp: true,
            code: showsCode ? new ScreenCodeRequest(Before: null) : null).WaitAsync(Patience);

        Assert.Equal(written, found.Edits.Select(edit => edit.Shown));
        Assert.Equal(written.Length, found.CodeNames);
        // A code name is never put in the Dictionary.
        Assert.Null(found.ToLearn);
    }

    private static Task<ScreenNameChanges> Find(ScreenNameStep step) =>
        step.FindAsync(Said, Take, saved: [], kept: [], codingApp: false).WaitAsync(Patience);

    private static Task<LearnedWordCheckResult> Yes(
        IReadOnlyList<LearnedWordCheckQuestion> questions, CancellationToken cancellationToken) =>
        Task.FromResult(new LearnedWordCheckResult(
            [.. questions.Select(question => new LearnedWordCheckDecision(question.Id, true, 0.99))]));

    private sealed class Checker(
        Func<IReadOnlyList<LearnedWordCheckQuestion>, CancellationToken, Task<LearnedWordCheckResult>> answer)
        : ILearnedWordChecker
    {
        public string ArmName => "test";

        public bool ScoresAreComparable => true;

        public async Task<LearnedWordCheckResult?> DecideAsync(
            IReadOnlyList<LearnedWordCheckQuestion> questions,
            string? language,
            CancellationToken cancellationToken = default) => await answer(questions, cancellationToken);
    }
}
