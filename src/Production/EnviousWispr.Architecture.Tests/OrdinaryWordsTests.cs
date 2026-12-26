using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Learning;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// When these fail, the user sees an ordinary sentence typed with a product name in it, a corrected slip of
/// grammar applied everywhere, a plural cut off, or an address invented or cut in half. Ref: #655.
/// </summary>
public sealed class OrdinaryWordsTests
{
    [Fact]
    public async Task OrdinarySentencesStayAsSaidWithEveryPackAndNoLocalModel()
    {
        var words = BuiltinWords.Merge([], []);
        var pipeline = PatientPipeline.Create();
        var checker = new DeterministicLearnedWordChecker();
        var check = new LearnedWordCheckStep(() => checker);
        var changed = new List<string>();

        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ordinary-sentences.txt")))
        {
            var result = await pipeline.ProcessAsync(Request(line, words, ["brands", "legal", "medical", "names", "tech"]));
            var written = await check.ProcessAsync(result.Output.Text, words, "en");
            if (!string.Equals(written.Text, line, StringComparison.Ordinal))
            {
                changed.Add($"{line}{Environment.NewLine}  became {written.Text}");
            }
        }

        Assert.True(changed.Count == 0, string.Join(Environment.NewLine, changed));
    }

    [Theory]
    [InlineData("Stephan", "ask Stephen to come", "ask Stephan to come")]
    [InlineData("MacBook", "two MacBooks and two macbooks", "two MacBooks and two MacBooks")]
    [InlineData("Klause", "read the clause", "read the clause")]
    public void ASavedWordStillCorrectsNamesKeepsPluralsAndLeavesOrdinaryWords(string saved, string said, string written) =>
        Assert.Equal(written, CustomWordCorrector.Correct(said, [new CustomWordEntry([], saved)]).Text);

    [Fact]
    public void AHeardAsFormThePersonTypedIsAlwaysChanged() =>
        Assert.Equal("ask Kortex about it", CustomWordCorrector.Correct(
            "ask cortex about it", [new CustomWordEntry(["cortex"], "Kortex")]).Text);

    [Theory]
    [InlineData("clawed", "Claude", false)]
    [InlineData("Clod", "Claude", false)]
    [InlineData("envious meat", "EnviousMeet", false)]
    [InlineData("envious, need", "EnviousMeet", false)]
    [InlineData("EnviousMe", "EnviousMeet", true)]
    [InlineData("cortex", "Kortex", true)]
    [InlineData("proceed", "ProSeed", true)]
    [InlineData("post hog", "PostHog", true)]
    public async Task WithoutALocalModelOnlyAShippedOrdinaryFormStaysAsSaid(string heard, string word, bool swapped)
    {
        var question = new LearnedWordCheckQuestion(1, heard, 0, heard.Length, 0, heard.Length, word);
        var answer = await new DeterministicLearnedWordChecker().DecideAsync([question], "en");
        Assert.Equal(swapped, Assert.Single(answer!.Decisions).Approved);
    }

    [Theory]
    [InlineData("their", "there", false)]
    [InlineData("walk", "walked", false)]
    [InlineData("then", "than", false)]
    [InlineData("Jon", "John", true)]
    [InlineData("tail scale", "Tailscale", true)]
    [InlineData("Ice cream", "Icecream", false)]
    public void WithoutALocalModelAGrammarSlipIsNotLearnedAndAJoinedNameIs(string before, string after, bool learned)
    {
        var run = Assert.Single(EditAlignment.Align($"I saw {before} today", $"I saw {after} today").Runs);
        Assert.Equal(learned, new RulesCorrectionJudge().Classify(run.CoreOriginal, run.CoreReplacement, "en"));
    }

    [Fact]
    public void ASignChangeAloneIsStillNoCorrection() =>
        Assert.Empty(EditAlignment.Align("I live in Miami Illinois now", "I live in Miami-Illinois now").Runs);

    [Theory]
    [InlineData("my email is john dot smith at gmail dot com", "my email is john.smith@gmail.com")]
    [InlineData("jane underscore doe at outlook dot com", "jane_doe@outlook.com")]
    [InlineData("write to sarah at contoso dot co dot uk today", "write to sarah@contoso.co.uk today")]
    [InlineData("write to jane at example dot co.uk today", "write to jane@example.co.uk today")]
    [InlineData("write to jane at example dot com dot au today", "write to jane@example.com.au today")]
    [InlineData("write to jane at example.co.uk today", "write to jane at example.co.uk today")]
    [InlineData("I was looking at amazon dot com", "I was looking at amazon.com")]
    [InlineData("you can find us at acme dot com", "you can find us at acme.com")]
    [InlineData("john dash smith at acme dot com", "john dash smith at acme.com")]
    [InlineData("John at Gmail dot com", "John@gmail.com")]
    public async Task SpokenAddressesComeOutWholeOrStayASentence(string said, string written)
    {
        var result = await PatientPipeline.Create().ProcessAsync(Request(said, BuiltinWords.Merge([], []), []));
        Assert.Equal(written, result.Output.Text);
    }

    private static DeterministicTextRequest Request(string text, IReadOnlyList<CustomWordEntry> words, string[] packs) => new(
        new Transcript(DictationSessionId.Create(), text, "parakeet", DetectedLanguage: "en"),
        words,
        new DeterministicTextOptions(
            WordCorrectionEnabled: true,
            FillerRemovalEnabled: true,
            EmojiFormatterEnabled: true,
            SpokenPunctuationEnabled: false,
            FixLearnedWordsEnabled: true),
        EnabledVocabularyPackIds: packs);
}
