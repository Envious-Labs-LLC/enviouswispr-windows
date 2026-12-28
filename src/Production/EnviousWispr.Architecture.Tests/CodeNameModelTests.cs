using System.Text.Json;
using EnviousWispr.Core.Learning;
using EnviousWispr.LLM;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The small code-name model. When this fails, the app reads a question another way than the Mac trial did, and a
/// person gets normal words turned into code, or a code name on their screen stays unwritten. The questions and the
/// pieces are the made-up ones of the macOS <c>CodeNameCheckTests</c>, with the answers of the Mac copy. Ref: #810.
/// </summary>
public sealed class CodeNameModelTests
{
    /// <summary>What the Mac's own test allows.</summary>
    private const double ScoreTolerance = 0.02;

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>One question of the Mac trial. <c>Start</c> and <c>End</c> count Unicode scalars.</summary>
    private sealed record Row(
        string Sentence, int Start, int End, string Name, string Words, string Line, string Note, double[] Numbers, double Mac)
    {
        public LearnedWordCheckQuestion Question(int id) =>
            new(id, Sentence, Units(Start), Units(End) - Units(Start), 0, Sentence.Length, Name)
            {
                Code = new CodeNameFacts(Words, Line, Note, Numbers),
            };

        private int Units(int scalars) => Sentence.EnumerateRunes().Take(scalars).Sum(rune => rune.Utf16SequenceLength);
    }

    private static List<Row> Trial() =>
    [
        .. File.ReadLines(Fixture("screen-code-trial.jsonl"))
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<Row>(line, Options)!),
    ];

    [CodeNameModelFact]
    public async Task TheShippedModelAnswersAsTheMacCopyDoes()
    {
        var rows = Trial();
        using var judge = new CodeNameJudge(SmallModelsFactAttribute.Directory);

        var result = await judge.DecideAsync([.. rows.Select((row, index) => row.Question(index + 1))], "en");

        Assert.NotNull(result);
        var wrong = new List<string>();
        foreach (var (row, decision) in rows.Zip(result.Decisions))
        {
            var score = decision.Score ?? -1;
            if (Math.Abs(score - row.Mac) > ScoreTolerance || decision.Approved != (row.Mac >= 0.87))
            {
                wrong.Add($"{row.Sentence}: {score:F4} where the Mac gave {row.Mac:F4}");
            }
        }

        Assert.Equal(rows.Count, result.Decisions.Count);
        Assert.Empty(wrong);
    }

    [CodeNameModelFact]
    public void ThePiecesAreThoseOfTheTrainingTokenizer()
    {
        using var model = CodeNameModel.Load(SmallModelsFactAttribute.Directory, CodeNameModelPin.Current);
        using var document = JsonDocument.Parse(File.ReadAllText(Fixture("screen-code-pieces.json")));

        var wrong = new List<string>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            var text = row[0].GetString()!;
            int[] expected = [.. row[1].EnumerateArray().Select(value => value.GetInt32())];
            var actual = model.Encode(text);
            if (!actual.SequenceEqual(expected))
            {
                wrong.Add($"{text}: {string.Join(',', actual)} for {string.Join(',', expected)}");
            }
        }

        Assert.Empty(wrong);
        // Where the heard words start or end the sentence there is no text, and it makes no piece.
        Assert.All(new[] { string.Empty, " ", " \n" }, text => Assert.Empty(model.Encode(text)));
    }

    [Theory]
    // A yes needs 0.87: a normal word turned into code is worse than a name left as words.
    [InlineData(0.87, true)]
    [InlineData(0.8699, false)]
    public async Task HowSureTheCodeNameCheckMustBe(double score, bool approved)
    {
        using var judge = new CodeNameJudge(() => new Fixed(score));

        var result = await judge.DecideAsync([new(1, "retry count", 0, 11, 0, 11, "retryCount")], "en");

        Assert.Equal(approved, result!.Decisions[0].Approved);
    }

    [Theory]
    // Both sides of a long sentence lose their outer ends, and a short side leaves its room to the other.
    [InlineData(100, 100, 57, 58)]
    [InlineData(10, 200, 10, 105)]
    [InlineData(200, 10, 105, 10)]
    public void ALongSentenceKeepsTheWordsAroundThePlace(int left, int right, int keptLeft, int keptRight)
    {
        int[] before = [.. Enumerable.Range(1000, left)];
        int[] after = [.. Enumerable.Range(2000, right)];
        var start = string.Join(' ', before) + "  ";
        var sentence = start + "5  " + string.Join(' ', after);
        var question = new LearnedWordCheckQuestion(1, sentence, start.Length, 1, 0, sentence.Length, "sevenSeven");

        var input = CodeNameInput.Create(question, new CodeNameFacts("7 7", "3", "4 4", [1]), Numbers, 101, 102);

        Assert.NotNull(input);
        // " <<" and ">> " make one piece each here, a 9.
        int[] expected =
        [
            101, .. before.Skip(left - keptLeft), 9, 5, 9, .. after.Take(keptRight), 102, 7, 7, 102, 3, 102, 4, 4, 102,
        ];
        Assert.Equal(expected, input.Ids);
        Assert.Equal(CodeNameInput.Length, input.Ids.Length);
        Assert.Equal([5], input.Ids[input.Place]);
        Assert.Equal([7, 7], input.Ids[input.Name]);

        // Pieces are the numbers in the text, so the cut is easy to see. A number text with a space at an end gets
        // one more piece: that shows the space next to the heard words was not left out.
        static List<int> Numbers(string text)
        {
            var pieces = text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(word => int.TryParse(word, out var value) ? value : 9)
                .ToList();
            if ((text.StartsWith(' ') || text.EndsWith(' ')) && text.Any(char.IsDigit))
            {
                pieces.Add(9);
            }

            return pieces;
        }
    }

    [CodeNameModelFact]
    public async Task AQuestionWithoutTheFactsAboutItsNameHasNoAnswer()
    {
        using var judge = new CodeNameJudge(SmallModelsFactAttribute.Directory);

        var asked = Trial()[0].Question(1);
        var bare = new LearnedWordCheckQuestion(
            asked.Id, asked.Sentence, asked.RangeStart, asked.RangeLength, asked.ContextStart, asked.ContextLength, asked.Word);

        var result = await judge.DecideAsync([bare], "en");

        Assert.Null(result);
    }

    [Fact]
    public async Task AMissingModelGivesNoAnswerAndSaysWhy()
    {
        var empty = Path.Combine(Path.GetTempPath(), $"ew-no-models-{Guid.NewGuid():N}");
        var reported = new List<string>();
        using var judge = new CodeNameJudge(empty, reported.Add);

        var result = await judge.DecideAsync([new(1, "retry count", 0, 11, 0, 11, "retryCount")], "en");

        Assert.Null(result);
        Assert.False(judge.CanAnswer);
        Assert.Equal(["MissingFile"], reported);
    }

    [Fact]
    public void TheBuildFetchesExactlyTheCodeNameFilesTheAppExpects()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(SmallModelsFactAttribute.RepositoryRoot, "scripts", "small-models.json")));
        var fetched = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => new PinnedFile(
                file.GetProperty("name").GetString()!,
                file.GetProperty("size").GetInt64(),
                file.GetProperty("sha256").GetString()!))
            .ToList();
        var pin = CodeNameModelPin.Current;

        Assert.All(new[] { pin.Model, pin.Pieces }, file => Assert.Contains(file, fetched));
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private sealed class Fixed(double score) : ISmallScoring
    {
        public double Score(LearnedWordCheckQuestion question) => score;

        public void Dispose()
        {
        }
    }
}

/// <summary>A test that needs the fetched code-name model; skipped, and said so, where it is not there.</summary>
internal sealed class CodeNameModelFactAttribute : FactAttribute
{
    public CodeNameModelFactAttribute()
    {
        if (!File.Exists(Path.Combine(SmallModelsFactAttribute.Directory, CodeNameModelPin.Current.Model.Name)))
        {
            Skip = "Not run here: the code-name model is not fetched (scripts/fetch-small-models.ps1).";
        }
    }
}
