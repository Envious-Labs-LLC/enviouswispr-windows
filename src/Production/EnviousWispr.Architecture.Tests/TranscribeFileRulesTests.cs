using System.Globalization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation.TranscribeFile;
using static EnviousWispr.Presentation.TranscribeFile.TranscribeFileStep;

namespace EnviousWispr.Architecture.Tests;

public sealed class TranscribeFileRulesTests
{
    [Theory]
    [InlineData("de-DE", "1. Januar 2027")]
    [InlineData("en-GB", "1 January 2027")]
    [InlineData("en-US", "January 1, 2027")]
    [InlineData("fr-FR", "1 janvier 2027")]
    public void TheDayOfATranscriptIsWrittenAsTheLanguageWritesIt(string language, string expected)
    {
        var culture = new CultureInfo(language, useUserOverride: false);
        Assert.Equal(expected, new DateTime(2027, 1, 1).ToString(SnippetPlaceholders.LongDatePattern(culture), culture));
    }

    [Fact]
    public void AClickNeverReachesWorkingAndDoneNeedsWords()
    {
        var page = new TranscribeFilePageState();
        Assert.Equal([], Reachable(page));
        page.ChooseFile();
        Assert.Equal([ChooseFile], Reachable(page));
        page.Back();
        Assert.Equal([], Reachable(page));
        Assert.True(page.Continue());
        page.StartRun();
        Assert.Equal([], Reachable(page));
        Assert.False(page.Clear());
        page.EndRun(hasWords: true, stopped: false);
        Assert.Equal([SetUp], Reachable(page));
        Assert.True(page.ChangePolish());
        Assert.Equal(TranscribeFileSubPage.AiPolish, page.SubPage);
        Assert.False(page.OpenSubPage(TranscribeFileSubPage.SpeechModel));
        Assert.Equal([Done], Reachable(page));
        Assert.True(page.Back());
        Assert.Equal((Done, TranscribeFileSubPage.None), (page.Step, page.SubPage));
    }

    [Theory]
    [InlineData(true, false, Done, false)]
    [InlineData(true, true, Done, true)]
    [InlineData(false, false, SetUp, false)]
    [InlineData(false, true, SetUp, false)]
    public void AnEndedRunLandsByItsWords(bool hasWords, bool stopped, TranscribeFileStep landing, bool titledStopped)
    {
        var page = new TranscribeFilePageState();
        page.ChooseFile();
        page.StartRun();

        page.EndRun(hasWords, stopped);

        Assert.Equal((landing, titledStopped, true, false), (page.Step, page.IsStopped, page.HasFile, page.IsRunning));
    }

    [Fact]
    public void TimeLeftNeedsAMeasurementAndNeverRises()
    {
        var sample = new FilePaceSample(
            FinalAsrEngine.Parakeet, Minutes(10), Minutes(2), Minutes(1), Polishing: Minutes(2));
        Assert.Null(FilePace.EstimateText(null, Minutes(10), polishing: false));
        Assert.Null(FilePace.EstimateText(sample with { Polishing = null }, Minutes(10), polishing: true));
        Assert.Equal("Ready in about 10 minutes", FilePace.EstimateText(sample, Minutes(20), polishing: true));
        Assert.Equal("Ready in about 4 minutes", FilePace.EstimateText(sample, Minutes(20), true, cleanAgain: true));

        var run = new FileTimeLeft(Minutes(10));
        Assert.Equal("About 10 minutes in total", run.Title);
        Assert.Null(run.Cleaning(0, 20, Minutes(0)));
        Assert.Null(run.Cleaning(1, 20, Minutes(1)));
        // Four sections in the two minutes since the first arrived: 15 to go at half a minute each.
        Assert.Equal(Minutes(7.5), run.Cleaning(5, 20, Minutes(3)));
        Assert.Equal("About 8 minutes left", run.Title);
        Assert.Equal(Minutes(7.5), run.Cleaning(6, 20, Minutes(30)));
    }

    [Theory]
    [InlineData(TranscribeFileProblemKind.CannotRead)]
    [InlineData(TranscribeFileProblemKind.NoSpeech)]
    [InlineData(TranscribeFileProblemKind.DictationRunning)]
    [InlineData(TranscribeFileProblemKind.OtherHolder)]
    [InlineData(TranscribeFileProblemKind.ModelNotInstalled)]
    [InlineData(TranscribeFileProblemKind.ModelDidNotLoad)]
    [InlineData(TranscribeFileProblemKind.Failed)]
    [InlineData(TranscribeFileProblemKind.PolishFailed)]
    public void EveryProblemSaysWhatToDo(TranscribeFileProblemKind kind)
    {
        foreach (var hasWords in new[] { false, true })
        {
            var problem = TranscribeFileProblems.For(kind, hasWords, "Whisper");

            Assert.NotEmpty(problem.Title);
            Assert.NotEmpty(problem.Sentence);
            Assert.True(Enum.IsDefined(problem.Primary));
            Assert.Equal(hasWords, problem.Primary == TranscribeFileProblemAction.CleanAgain);
        }
    }

    [Theory]
    [InlineData(TranscribeFileMoment.Before, PolishProvider.None, "Secure. Private. Local.", "Your audio and text both stay on this PC.")]
    [InlineData(TranscribeFileMoment.During, PolishProvider.None, "Safe to leave this page.", "We tell you when it is ready.")]
    [InlineData(TranscribeFileMoment.After, PolishProvider.EgOne, "Secure. Private. Local.", "Your untouched words are kept beside this one.")]
    [InlineData(TranscribeFileMoment.Before, PolishProvider.OpenAI, "Secure. Private. Local.", "Your audio never leaves this PC. Only the text goes to OpenAI.")]
    [InlineData(TranscribeFileMoment.During, PolishProvider.Gemini, "Safe to leave this page.", "Your audio never leaves this PC. Only the text goes to Gemini, under your own key.")]
    [InlineData(TranscribeFileMoment.After, PolishProvider.Anthropic, "Secure. Private. Local.", "Your audio stayed on this PC. Only the text went to Anthropic, under your own key.")]
    public void TheFooterSaysWhereTheWordsGo(TranscribeFileMoment moment, PolishProvider provider, string lead, string detail)
    {
        var footer = TranscribeFileText.Footer(moment, provider, twoVersions: true);

        Assert.Equal((lead, detail), (footer.Lead, footer.Detail));
        Assert.Equal(moment == TranscribeFileMoment.During, footer.Warning is not null);
    }

    [Fact]
    public void CleaningAgainDoesNotSayThatDictationIsPaused() =>
        Assert.Null(TranscribeFileText.Footer(TranscribeFileMoment.During, pausesDictation: false).Warning);

    [Fact]
    public void FactsAndCountsReadAsAPersonWouldSayThem()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var facts = TranscribeFileText.Facts(new TranscribeFileMedia(
            "a.m4a", "a.m4a", 30 * 1024, TimeSpan.FromSeconds(5.7), "AAC", 22050, 1, HasVideo: false));

        Assert.Equal("5 sec \u00b7 30 KB \u00b7 AAC \u00b7 22.1 kHz \u00b7 mono", facts.Detail);
        Assert.Equal("a \u00b7 1 hr 12 min \u00b7 1 word", TranscribeFileText.DoneFacts("a", Minutes(72), 1, 0));
        Assert.Equal("a \u00b7 2 words \u00b7 2 speakers", TranscribeFileText.DoneFacts("a", null, 2, 2));
        Assert.Equal("a \u00b7 1 speaker", TranscribeFileText.DoneFacts("a", null, words: null, 1));
    }

    [Fact]
    public void WorkingShowsTheSectionBeingCleanedAndOnlyWhatIsKnown()
    {
        var model = TranscribeFileText.Working(
            new(Minutes(12), Minutes(12), IsPolishing: true, SectionsDone: 14, SectionsTotal: 14),
            "a.wav", Minutes(12), polishing: true, cleanAgain: false, null, null, null, false,
            TranscribeFileText.Footer(TranscribeFileMoment.During));

        Assert.Equal("Cleaning section 14 of 14", model.Stages[2].Name);
        Assert.Equal(new TranscribeFileNumbers("12 min", null, null, "14 of 14"), model.Numbers);
    }

    [Fact]
    public void TheSectionNumberCountsFromOneAndAShortFileShowsNoZeroMinutes()
    {
        var first = Working(new(Minutes(0.75), Minutes(0.75), IsPolishing: true, SectionActive: 1, SectionsDone: 0, SectionsTotal: 2));

        Assert.Equal(("Cleaning section 1 of 2", "Section 1 of 2"), (first.Stages[2].Name, first.Stages[2].Value));
        Assert.Equal("45 sec", first.Numbers.Transcribed);
        Assert.Null(Working(new(Minutes(0.25), Minutes(0.75))).Numbers.Transcribed);
    }

    private static TranscribeFileWorkingModel Working(TranscribeFileRunCounts counts) =>
        TranscribeFileText.Working(
            counts, "a.wav", counts.AudioTotal, polishing: true, cleanAgain: false, null, null, null, false,
            TranscribeFileText.Footer(TranscribeFileMoment.During));

    private static TimeSpan Minutes(double minutes) => TimeSpan.FromMinutes(minutes);

    private static TranscribeFileStep[] Reachable(TranscribeFilePageState page) =>
        [.. Enum.GetValues<TranscribeFileStep>().Where(page.CanGo)];
}
