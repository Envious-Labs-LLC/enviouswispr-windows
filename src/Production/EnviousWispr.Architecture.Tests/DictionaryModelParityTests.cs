using System.Text;
using System.Text.Json;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The dictionary model learned on questions written by the macOS training scripts, and answers
/// differently on any other writing. <c>Fixtures/dictionary-judge-parity.json</c> holds those scripts'
/// made-up questions with what they wrote and what the model answered on the Mac.
/// </summary>
public sealed class DictionaryModelParityTests
{
    /// <summary>The farthest the shrunk Windows model was measured from the Mac's answers is 0.18.</summary>
    private const double ScoreTolerance = 0.2;

    [SmallModelsFact]
    public void TheQuestionIsWrittenExactlyAsTheModelLearnedIt()
    {
        var pin = DictionaryModelPin.Current;
        var tokenizer = new UnigramTokenizer(Read(pin.Pieces));
        var words = new WordTable(Read(pin.Words));
        var wrong = new List<string>();
        foreach (var row in Rows())
        {
            var question = row.Question;
            var input = DictionaryJudgeInput.Create(
                question.Before, question.Heard, question.After, question.Word, tokenizer, words);
            var (placeStart, placeLength) = input.Place.GetOffsetAndLength(int.MaxValue);
            var (nameStart, nameLength) = input.Name.GetOffsetAndLength(int.MaxValue);
            if (!input.Ids.SequenceEqual(row.Ids)
                || placeStart != row.Place[0] || placeStart + placeLength != row.Place[1]
                || nameStart != row.Name[0] || nameStart + nameLength != row.Name[1]
                || input.Numbers.Length != row.Numbers.Length
                || input.Numbers.Zip(row.Numbers).Any(pair => Math.Abs(pair.First - pair.Second) > 1e-9))
            {
                wrong.Add($"row {row.Index}: {question.Heard} -> {question.Word}");
            }
        }

        Assert.Empty(wrong);
    }

    // About 15 s: every row is one run of the model, and a shrunk copy can move an answer across a cutoff.
    [SmallModelsFact]
    public void TheShippedModelDecidesAsTheMacModelDoesOnEveryRow()
    {
        using var model = DictionaryModel.Load(SmallModelsFactAttribute.Directory, DictionaryModelPin.Current);
        var wrong = new List<string>();
        foreach (var row in Rows())
        {
            var scores = model.Score(row.Question);
            if (Math.Abs(scores.Learn - row.Learn) > ScoreTolerance || Math.Abs(scores.Meant - row.Meant) > ScoreTolerance
                || (scores.Learn >= DictionaryModel.Learn) != (row.Learn >= DictionaryModel.Learn)
                || (scores.Learn >= DictionaryModel.LearnWeakEvidence) != (row.Learn >= DictionaryModel.LearnWeakEvidence)
                || (scores.Meant >= DictionaryModel.Meant) != (row.Meant >= DictionaryModel.Meant))
            {
                wrong.Add($"row {row.Index}: {scores.Learn:F3}/{scores.Meant:F3} where the Mac gave {row.Learn:F3}/{row.Meant:F3}");
            }
        }

        Assert.Empty(wrong);
    }

    [SmallModelsFact]
    public void AFileThatIsNotThePinnedOneIsRefused()
    {
        var pin = DictionaryModelPin.Current;
        var changed = pin with { Words = pin.Words with { Sha256 = new string('0', 64) } };

        var refused = Assert.Throws<DictionaryModelException>(
            () => DictionaryModel.Load(SmallModelsFactAttribute.Directory, changed));

        Assert.Equal(DictionaryModelFailure.DamagedFile, refused.Failure);
    }

    [Fact]
    public void AMissingModelSaysSo()
    {
        var empty = Path.Combine(Path.GetTempPath(), $"ew-no-models-{Guid.NewGuid():N}");

        var refused = Assert.Throws<DictionaryModelException>(
            () => DictionaryModel.Load(empty, DictionaryModelPin.Current));

        Assert.Equal(DictionaryModelFailure.MissingFile, refused.Failure);
    }

    [Fact]
    public void TheBuildFetchesExactlyTheFilesTheAppExpects()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(SmallModelsFactAttribute.RepositoryRoot, "scripts", "small-models.json")));
        var fetched = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(file => new PinnedFile(
                file.GetProperty("name").GetString()!,
                file.GetProperty("size").GetInt64(),
                file.GetProperty("sha256").GetString()!))
            .ToList();
        var pin = DictionaryModelPin.Current;

        Assert.All(new[] { pin.Model, pin.Pieces, pin.Words }, file => Assert.Contains(file, fetched));
    }

    private static byte[] Read(PinnedFile file) =>
        File.ReadAllBytes(Path.Combine(SmallModelsFactAttribute.Directory, file.Name));

    private sealed record Row(
        int Index, DictionaryQuestion Question, int[] Ids, int[] Place, int[] Name, double[] Numbers, double Learn, double Meant);

    private static List<Row> Rows()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "dictionary-judge-parity.json")));
        var rows = new List<Row>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            // The offsets count characters, not UTF-16 units.
            var sentence = row.GetProperty("sentence").GetString()!.EnumerateRunes().ToArray();
            var start = row.GetProperty("start").GetInt32();
            var end = row.GetProperty("end").GetInt32();
            var yes = row.GetProperty("yes");
            rows.Add(new Row(
                rows.Count,
                new DictionaryQuestion(
                    Text(sentence[..start]), Text(sentence[start..end]), Text(sentence[end..]), row.GetProperty("word").GetString()!),
                [.. row.GetProperty("ids").EnumerateArray().Select(value => value.GetInt32())],
                [.. row.GetProperty("place").EnumerateArray().Select(value => value.GetInt32())],
                [.. row.GetProperty("name").EnumerateArray().Select(value => value.GetInt32())],
                [.. row.GetProperty("num").EnumerateArray().Select(value => value.GetDouble())],
                yes[0].GetDouble(),
                yes[1].GetDouble()));
        }

        Assert.Equal(307, rows.Count);
        return rows;
    }

    private static string Text(IEnumerable<Rune> scalars) => string.Concat(scalars.Select(rune => rune.ToString()));
}

/// <summary>A test that needs the fetched model files; skipped, and said so, where they are not there.</summary>
internal sealed class SmallModelsFactAttribute : FactAttribute
{
    public SmallModelsFactAttribute()
    {
        if (!File.Exists(Path.Combine(Directory, DictionaryModelPin.Current.Model.Name)))
        {
            Skip = "Not run here: the small models are not fetched (scripts/fetch-small-models.ps1).";
        }
    }

    public static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
        }
    }

    public static string Directory => Path.Combine(RepositoryRoot, "tools", "small-models");
}
