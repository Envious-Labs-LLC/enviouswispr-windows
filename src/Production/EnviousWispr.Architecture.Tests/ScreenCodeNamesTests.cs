using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The code names in the window. When this fails, the user's normal words turn into code, or a code name on their
/// screen is written wrong or not at all. The cases are those of the macOS <c>ScreenCodeNamesTests</c>. Ref: #810.
/// </summary>
public sealed class ScreenCodeNamesTests
{
    [Theory]
    // The ways to write a name.
    [InlineData("let retryCount = 3", "Set the retry count to five.", "Set the retryCount to five.")]
    [InlineData("user_name = input()", "Check the user name again.", "Check the user_name again.")]
    [InlineData("MAX_RETRIES = 4", "Raise max retries to six.", "Raise MAX_RETRIES to six.")]
    [InlineData("class OrderQueue {", "The order queue is empty.", "The OrderQueue is empty.")]
    [InlineData("npm run `build-cache`", "Clear the build cache now.", "Clear the build-cache now.")]
    // In a normal sentence, words with a hyphen are no name.
    [InlineData("It is a well-known bug.", "This is a well known bug.", "This is a well known bug.")]
    // Misheard, but every word of the name is there.
    [InlineData("func parseConfig() {", "Why does purse config fail?", "Why does parseConfig fail?")]
    [InlineData("func fetchUser() {", "Move the fetch usher call.", "Move the fetchUser call.")]
    [InlineData("func fetchUser() {", "Move the fresh paint call.", "Move the fresh paint call.")]
    // Numbers and letters that are spoken as words.
    [InlineData("let v2Config = load()", "Load v two config first.", "Load v2Config first.")]
    [InlineData("let jobQueue = []", "Drain the job q first.", "Drain the jobQueue first.")]
    [InlineData("func drainQ() {", "Call drain queue twice.", "Call drainQ twice.")]
    // The ending that was said stays.
    [InlineData("let retryCount = 3", "Print all retry counts.", "Print all retryCounts.")]
    [InlineData("let retryCount = 3", "The retry count's limit.", "The retryCount's limit.")]
    [InlineData("let retryCount = 3", "The retry count’s limit.", "The retryCount’s limit.")]
    // Text that is code already.
    [InlineData("let retryCount = 3", "Keep retryCount as it is.", "Keep retryCount as it is.")]
    [InlineData("let retryCount = 3", "Set `retry count` to one.", "Set `retry count` to one.")]
    [InlineData("let retryCount = 3", "Use my.retry count here.", "Use my.retry count here.")]
    // The words belong to two sentences, or only sound alike across a comma.
    [InlineData("let retryCount = 3", "It was a retry. Count them.", "It was a retry. Count them.")]
    [InlineData("func fetchUser() {", "First fetch, usher them in.", "First fetch, usher them in.")]
    // "Caf" is not a word here, also when the accent is written as its own sign.
    [InlineData("let cafMenu = 1", "Read the Café menu aloud.", "Read the Café menu aloud.")]
    [InlineData("let cafeMenu = 1", "Read the cafe\u0301 menu aloud.", "Read the cafe\u0301 menu aloud.")]
    [InlineData("let retryCount = 3", "Set the retry count\u0301 now.", "Set the retry count\u0301 now.")]
    // A sum, a path and two lines are not one name.
    [InlineData("let retryCount = 3", "Set retry + count to five.", "Set retry + count to five.")]
    [InlineData("let retryCount = 3", "Set retry (count) to five.", "Set retry (count) to five.")]
    [InlineData("let retryCount = 3", "Set retry\ncount to five.", "Set retry\ncount to five.")]
    [InlineData("let retryCount = 3", "Set retry\u2028count to five.", "Set retry\u2028count to five.")]
    // Two names share "retry": the longer place wins.
    [InlineData("maxRetry(retryCount)", "Set the max retry count.", "Set the max retryCount.")]
    // Two names in one text.
    [InlineData("let retryCount = 3\nmax_attempts = 4", "Rename retry count to max attempts.", "Rename retryCount to max_attempts.")]
    public void SpokenWordsBecomeTheVisibleCodeName(string window, string said, string written) =>
        Assert.Equal(written, Write(window, said));

    [Fact]
    public void OneSpokenWordAsksNothingAndTwoWordsAskOnce()
    {
        var names = Names("let retryCount = 3");

        Assert.Empty(names.Draft("Set the retrycount to five.", before: null, saved: []).Questions);
        Assert.Single(names.Draft("Set the retry count to five.", before: null, saved: []).Questions);
        Assert.True(Names("The retry count is well-known.").IsEmpty);
    }

    [Fact]
    public void SavedWordsFileNamesAndPlacesTheModelDoesNotApproveStay()
    {
        const string window = "let sessionStore = 1";
        const string said = "Open session store dot swift now.";

        Assert.Equal("Open sessionStore dot swift now.", Write(window, said));
        Assert.Equal(said, Write(window, said, saved: ["Session"]));
        Assert.Equal(said, Write(window, said, kept: "session store dot swift"));
        Assert.Equal(said, Write(window, said, approved: false));
        Assert.Equal(said, Write(window, said, score: null));
    }

    /// <summary>The AI polish writes such words itself. Nothing is asked about them.</summary>
    [Theory]
    [InlineData("func startUpload()", "rename start upload", "Rename StartUpload.", "Rename startUpload.")]
    [InlineData("load_user_settings(a)", "load user settings", "loadUserSettings", "load_user_settings")]
    [InlineData("let retryCount = 3", "the retry count", "The `retry_count`.", "The `retryCount`.")]
    // The user said one word.
    [InlineData("let youTube = 1", "open youtube", "Open YouTube.", "Open YouTube.")]
    // Part of a path.
    [InlineData("func startUpload()", "a start upload", "a/StartUpload", "a/StartUpload")]
    [InlineData("let retryCount = 3", "open retry slash count", "Open retry/count.", "Open retry/count.")]
    // The window has both.
    [InlineData("startUpload(StartUpload)", "start upload", "StartUpload", "StartUpload")]
    public void WhenTheAiPolishJoinsTheWordsItsOwnWayTheWindowDecides(string window, string before, string polished, string written) =>
        Assert.Equal(written, Write(window, polished, before: before, approved: false));

    [Fact]
    public void TheModelReadsTheLineThatLooksMostLikeCodeCutAroundTheName()
    {
        var code = string.Concat(Enumerable.Repeat("a ", 60)) + "retryCount = 3;" + string.Concat(Enumerable.Repeat(" b", 60));

        var draft = Names($"The retryCount is low.\n{code}\nretryCount again")
            .Draft("Set the retry count to five.", before: null, saved: []);

        var question = Assert.Single(draft.Questions);
        Assert.Equal("retryCount", question.Word);
        Assert.Equal("retry count", question.OriginalSpan);
        var facts = question.Code!;
        Assert.Equal("retry count", facts.Words);
        Assert.Equal(
            string.Concat(Enumerable.Repeat("a ", 25)) + "retryCount = 3;" + string.Concat(Enumerable.Repeat(" b", 22)) + " ",
            facts.Line);
        Assert.Equal("camel", facts.Note);
        Assert.Equal([1, 1, 0, 0, 0, 0.5, 0, 0, 0, 1, 1, 1, 1, 1], facts.Numbers);
    }

    [Theory]
    [InlineData("Code", true)]
    [InlineData("rider64.exe", true)]
    [InlineData("WindowsTerminal", true)]
    [InlineData("pwsh", true)]
    [InlineData("claude", true)]
    [InlineData("Codex", true)]
    [InlineData("Antigravity", true)]
    [InlineData("notepad", false)]
    [InlineData("chrome", false)]
    [InlineData("OUTLOOK", false)]
    [InlineData(null, false)]
    public void WhichAppsShowCode(string? process, bool shows) =>
        Assert.Equal(shows, CodingApps.ShowsCode(process));

    private static ScreenCodeNames Names(string window) => new([new ScreenItem(ScreenPart.Text, window)]);

    // The text after the model said the same to every question.
    private static string Write(
        string window, string said, string? before = null, string[]? saved = null, string? kept = null,
        bool approved = true, double? score = 1)
    {
        var names = Names(window);
        IReadOnlyList<ScreenSpan> held = kept is null
            ? []
            : [new ScreenSpan(said.IndexOf(kept, StringComparison.Ordinal), said.IndexOf(kept, StringComparison.Ordinal) + kept.Length)];
        var draft = names.Draft(said, before, saved ?? [], held);
        var edits = ScreenCodeNames.Finish(
            draft, [.. draft.Questions.Select(question => new LearnedWordCheckDecision(question.Id, approved, score))]);
        return edits.Reverse().Aggregate(
            said, (text, edit) => string.Concat(text.AsSpan(0, edit.Span.Start), edit.Shown, text.AsSpan(edit.Span.End)));
    }
}
