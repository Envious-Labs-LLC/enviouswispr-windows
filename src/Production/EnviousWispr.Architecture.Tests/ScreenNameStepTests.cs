using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The names step of one paste. When this fails, the paste waits on the name model, or a name goes where it was not
/// said, or a pair the person refused comes back. Ref: #810.
/// </summary>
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

    // Takes the step's own limit (800 ms) to answer.
    [Fact]
    public async Task ACheckThatDoesNotAnswerKeepsTheSureNameAndLetsThePasteGo()
    {
        var found = await Find(Step(new Checker(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The wait ends only by cancellation.");
        }))).WaitAsync(TimeSpan.FromSeconds(30));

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
        var found = await Find(new ScreenNameStep(new Checker(Yes), () => null));

        Assert.Empty(found.Edits);
        Assert.Equal(ScreenNameCheckState.None, found.Check);
    }

    [Fact]
    public async Task AFailureInTheNamesDoesNotStopThePaste()
    {
        var found = await Find(new ScreenNameStep(
            new Checker(Yes), () => throw new InvalidOperationException("The word lists are broken.")));

        Assert.Empty(found.Edits);
        Assert.Equal(ScreenNameCheckState.Unavailable, found.Check);
    }

    private static ScreenNameStep Step(ILearnedWordChecker? checker, Func<string, bool>? isBlocked = null) =>
        new(checker, () => ScreenSpellingTests.Sample, isBlocked);

    [Theory]
    // In an app that shows code the name in the code is written; anywhere else the words stay.
    [InlineData(true, new[] { "retryCount" })]
    [InlineData(false, new string[0])]
    public async Task ACodeNameIsWrittenOnlyWhereTheWindowShowsCode(bool showsCode, string[] written)
    {
        var step = new ScreenNameStep(checker: null, () => ScreenSpellingTests.Sample, codeChecker: new Checker(Yes));
        var take = new ScreenTake(new TargetWindowId(1), "1", IsMailBody: false, [new ScreenItem(ScreenPart.Text, "let retryCount = 3")]);

        var found = await step.FindAsync(
            "Set the retry count to five.", take, saved: [], kept: [], codingApp: true,
            code: showsCode ? new ScreenCodeRequest(Before: null) : null);

        Assert.Equal(written, found.Edits.Select(edit => edit.Shown));
        Assert.Equal(written.Length, found.CodeNames);
        // A code name is never put in the Dictionary.
        Assert.Null(found.ToLearn);
    }

    private static Task<ScreenNameChanges> Find(ScreenNameStep step) =>
        step.FindAsync(Said, Take, saved: [], kept: [], codingApp: false);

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
