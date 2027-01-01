using System.Globalization;
using System.Text.Json;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.LLM;
using EnviousWispr.LLM.SmallModels;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The small name model. When this fails, the app reads a question another way than the Mac trial did, and a person
/// gets wrong names with no error. The questions are the made-up ones of the macOS <c>ScreenNameCheckTests</c>,
/// with the answers of the Mac copy. Ref: #810.
/// </summary>
public sealed class ScreenNameModelTests
{
    /// <summary>What the Mac's own test allows.</summary>
    private const double ScoreTolerance = 0.03;

    /// <summary>One question of the Mac trial: where the heard words are, the sounds, the numbers and the answer.</summary>
    private sealed record Row(string Sentence, int Start, int End, string Word, string HeardSound, string ShownSound, double[] Numbers, double Mac)
    {
        public string Heard => Sentence[Start..End];

        public LearnedWordCheckQuestion Question(int id) => new(id, Sentence, Start, End - Start, 0, Sentence.Length, Word);

        public ScreenNameSignal Sound => new(Numbers[0], HeardSound, ShownSound, Numbers[1] == 1);
    }

    private static readonly Row[] Trial =
    [
        new("Minjin will check the numbers and Saoirse will talk to the client about the new date.", 72, 79, "Thandiwe", "Tenev", "TandIv", [0.7, 0.0, 0.429, 1.0, 0.3, 0.4, 1.0, 0.0], 0.005222320556640625),
        new("Agniska will check the numbers and Shiomara will talk to the client about the new date.", 74, 81, "Thandiwe", "Tenev", "TandIv", [0.7, 0.0, 0.429, 1.0, 0.3, 0.4, 1.0, 0.0], 0.005489349365234375),
        new("Hi Zhao, can you send me the draft?", 22, 28, "Mehmet", "mEt", "memet", [0.563, 0.0, 0.545, 1.0, 0.25, 0.3, 1.0, 0.0], 0.1260986328125),
        new("Hi Ngozi, can you send me the draft?", 23, 29, "Mehmet", "mEt", "memet", [0.563, 0.0, 0.545, 1.0, 0.25, 0.3, 1.0, 0.0], 0.039642333984375),
        new("Can you send me the draft?", 13, 19, "Mehmet", "mEt", "memet", [0.563, 0.0, 0.545, 1.0, 0.25, 0.3, 1.0, 0.0], 0.3203125),
        new("We still need someone to check the numbers before Friday, so please send the file to Arav.", 82, 89, "Thandiwe", "tOrav", "tandIv", [0.5, 0.0, 0.286, 1.0, 0.3, 0.4, 1.0, 0.0], 0.386474609375),
        new("Just confirming that Surin will be handling task A.", 21, 26, "Saoirse", "surin", "sErs", [0.514, 0.0, 0.333, 1.0, 0.25, 0.35, 0.0, 1.0], 0.476806640625),
        new("The second part looks good to me, but Surin's draft still needs a date.", 38, 43, "Saoirse", "surin", "sErs", [0.514, 0.0, 0.333, 1.0, 0.25, 0.35, 0.0, 1.0], 0.68603515625),
        new("Hi Nayeli, Minjun, and Sersha.", 23, 29, "Saoirse", "serSa", "sErSa", [0.931, 1.0, 0.308, 1.0, 0.3, 0.35, 0.0, 1.0], 0.72705078125),
        new("Hi Sersha, Xiomara and Hygien.", 3, 9, "Saoirse", "serSa", "sErSa", [0.931, 1.0, 0.308, 1.0, 0.3, 0.35, 0.0, 1.0], 0.89208984375),
        new("Hi Minjin, Agnishka and Shiomara, thanks for joining the call today.", 3, 9, "Mehmet", "minin", "memet", [0.525, 0.0, 0.167, 1.0, 0.3, 0.3, 0.0, 1.0], 0.916015625),
        new("I talked to Ji-Hun about it this morning.", 12, 18, "Jihoon", "Jihun", "JihUn", [0.924, 1.0, 0.727, 1.0, 0.25, 0.3, 0.0, 1.0], 0.9873046875),
        new("The headline is Samura's, so I would rather not rewrite it without asking her first.", 16, 22, "Samira", "samura", "samira", [0.939, 1.0, 0.833, 1.0, 0.3, 0.3, 0.0, 1.0], 0.98193359375),
        new("Kilani will check the numbers and Wochek will talk to the client about the new date.", 34, 40, "Wojciech", "voCek", "voyCek", [0.87, 1.0, 0.571, 1.0, 0.3, 0.4, 0.0, 1.0], 0.9912109375),
        new("Let's wait until Zhao gets back to us before we send anything to the client.", 17, 21, "Xiaoyu", "zaO", "zEaOEu", [0.571, 1.0, 0.4, 0.0, 0.2, 0.3, 0.0, 1.0], 0.9921875),
    ];

    [Fact]
    public void TheNumbersAndTheSoundsAreThoseOfTheTrial()
    {
        var wrong = new List<string>();
        foreach (var row in Trial)
        {
            var sound = ScreenNameSound.Compare(row.Heard, row.Word);
            var numbers = ScreenNameInput.Numbers(row.Heard, row.Word, sound.Likeness, sound.SameConsonants);
            if (!numbers.SequenceEqual(row.Numbers) || sound.Heard != row.HeardSound || sound.Shown != row.ShownSound)
            {
                wrong.Add($"{row.Heard} for {row.Word}: {sound.Heard}/{sound.Shown} [{string.Join(", ", numbers)}]");
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public void ThePiecesAreThoseOfTheTrainingTokenizer()
    {
        var tokenizer = new WordPieceTokenizer(File.ReadAllBytes(
            Path.Combine(SmallModelFiles.Directory, ScreenNameModelPin.Current.Vocabulary.Name)));
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "screen-name-pieces.json")));

        var wrong = new List<string>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            var text = row.GetProperty("text").GetString()!;
            int[] expected = [.. row.GetProperty("ids").EnumerateArray().Select(value => value.GetInt32())];
            var actual = tokenizer.Encode(text);
            if (!actual.SequenceEqual(expected))
            {
                wrong.Add($"{text}: {string.Join(',', actual)} for {string.Join(',', expected)}");
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public void TheShippedModelAnswersAsTheMacCopyDoes()
    {
        using var model = ScreenNameModel.Load(SmallModelFiles.Directory, ScreenNameModelPin.Current);

        var wrong = new List<string>();
        foreach (var (row, index) in Trial.Select((row, index) => (row, index)))
        {
            var score = model.Score(row.Question(index + 1), row.Sound);
            if (Math.Abs(score - row.Mac) > ScoreTolerance || (score >= 0.5) != (row.Mac >= 0.5))
            {
                wrong.Add($"{row.Heard} for {row.Word}: {score:F4} where the Mac gave {row.Mac:F4}");
            }
        }

        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData("Angela Zeqja", "Hi, Miss Zek Shaw. Thank you.", "Hi, Miss Zeqja. Thank you.")]
    [InlineData("Angela Zeqja", "I talked to Zek Shaw today.", "I talked to Zeqja today.")]
    // Somebody else, with the highest score that was seen.
    [InlineData("Peter Qingqing", "I talked to Cheng Cheng about the plan yesterday.", "I talked to Cheng Cheng about the plan yesterday.")]
    // A mail puts the greeting on its own line.
    [InlineData("Angela Zeqja", "Hi Miss Zek Shaw,\n\nthank you for your help yesterday.", "Hi Miss Zeqja,\n\nthank you for your help yesterday.")]
    public async Task AReceiverOfAMailWhoWasHeardInTwoWords(string receiver, string said, string shown)
    {
        using var judge = new ScreenNameJudge(Sound, SmallModelFiles.Directory);
        var names = new ScreenSpelling([new(ScreenPart.To, receiver)], codingApp: false, ScreenSpellingTests.Sample);

        var draft = names.Draft(said, []);
        var result = await judge.DecideAsync(draft.Questions, "en");
        var edits = names.Finish(draft, result!.Decisions);

        var written = edits.Reverse().Aggregate(said, (text, edit) => string.Concat(text.AsSpan(0, edit.Span.Start), edit.Shown, text.AsSpan(edit.Span.End)));
        Assert.Equal(shown, written);
    }

    // The AI polish made a list line or a shorter sentence of what was said, and the model is far less sure of those.
    [Theory]
    [InlineData("Caoimhe Gallagher", "Kuiva", "Second, pay {0} $1,800.", "- Pay {0} $1,800.")]
    [InlineData("Wojciech Nowak", "Voytek", "Second, pay {0} $1,800.", "- Pay {0} $1,800.")]
    [InlineData("Wojciech Nowak", "Voytek", "And then we need to call {0} about the contract.", "- Call {0} about the contract.")]
    [InlineData("Aishwarya Reyes", "Ashwariya", "Second, pay {0} $1,800.", "- Pay {0} $1,800.")]
    [InlineData("Caoilinn Keller", "Kweelin", "So I think {0} should review it before we ship.", "{0} should review it before we ship.")]
    public async Task ANameOnScreenIsStillWrittenAfterThePolishMadeTheSentenceAnew(
        string visible, string heard, string said, string polished)
    {
        using var judge = new ScreenNameJudge(Sound, SmallModelFiles.Directory);
        var names = new ScreenSpelling([new(ScreenPart.Text, visible)], codingApp: false, ScreenSpellingTests.Sample);
        var written = string.Format(CultureInfo.InvariantCulture, polished, heard);

        var draft = names.Draft(written, [], before: string.Format(CultureInfo.InvariantCulture, said, heard));
        var edits = names.Finish(draft, (await judge.DecideAsync(draft.Questions, "en"))!.Decisions);

        var edit = Assert.Single(edits);
        Assert.Equal((heard, visible.Split(' ')[0]), (edit.Heard, edit.Shown));
        Assert.Equal(heard, written[edit.Span.Start..edit.Span.End]);
    }

    [Theory]
    // Both sides of a long sentence lose their outer ends, and a short side leaves its room to the other.
    [InlineData(100, 100, 41, 42)]
    [InlineData(10, 100, 10, 73)]
    [InlineData(100, 10, 73, 10)]
    [InlineData(41, 42, 41, 42)]
    public void ALongSentenceKeepsTheWordsAroundThePlace(int left, int right, int keptLeft, int keptRight)
    {
        int[] before = [.. Enumerable.Range(1000, left)];
        int[] after = [.. Enumerable.Range(2000, right)];

        var input = SmallModelInput.Create(
            before, [5], after, [7, 7], [3, 102, 4, 4, 102], [], ScreenNameInput.Length, 101, 102, [9], [9]);

        Assert.NotNull(input);
        int[] expected =
        [
            101, .. before.Skip(left - keptLeft), 9, 5, 9, .. after.Take(keptRight), 102, 7, 7, 102, 3, 102, 4, 4, 102,
        ];
        Assert.Equal(expected, input.Ids);
        Assert.Equal([5], input.Ids[input.Place]);
        Assert.Equal([7, 7], input.Ids[input.Name]);
    }

    [Fact]
    public void ANameThatDoesNotFitHasNoQuestion()
    {
        int[] long96 = [.. Enumerable.Repeat(7, ScreenNameInput.Length)];

        Assert.Null(SmallModelInput.Create([1], [5], [2], long96, [3], [], ScreenNameInput.Length, 101, 102, [9], [9]));
    }

    [Fact]
    public async Task AMissingModelGivesNoAnswerAndSaysWhy()
    {
        var empty = Path.Combine(Path.GetTempPath(), $"ew-no-models-{Guid.NewGuid():N}");
        var reported = new List<string>();
        using var judge = new ScreenNameJudge(Sound, empty, reported.Add);

        var result = await judge.DecideAsync([new(1, "Hi Sersha.", 3, 6, 0, 10, "Saoirse")], "en");

        Assert.Null(result);
        Assert.False(judge.CanAnswer);
        Assert.Equal(["MissingFile"], reported);
    }

    private static ScreenNameSignal Sound(string heard, string shown)
    {
        var sound = ScreenNameSound.Compare(heard, shown);
        return new ScreenNameSignal(sound.Likeness, sound.Heard, sound.Shown, sound.SameConsonants);
    }
}
