using EnviousWispr.Core.Learning;
using Microsoft.ML.OnnxRuntime;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>The files of the code-name model <c>n14</c>, pinned as the build fetches them.</summary>
internal sealed record CodeNameModelPin(PinnedFile Model, PinnedFile Pieces)
{
    public static CodeNameModelPin Current { get; } = new(
        new PinnedFile("screen-code-n14.onnx", 44565885, "f804a9659c5577d94b786c46336191589568ea5ab3d1b7ce52a0bc3b2602a3d8"),
        new PinnedFile("screen-code-n14.pieces.unigram", 743483, "457587f32b24c51ddba63668c83b606e17dfbdb00ce558eac609c1fcca205ca1"));
}

/// <summary>
/// One question as the small code-name model reads it. The shown words are the name as words, the tail is
/// <c>window line [sep] note [sep]</c>, and the white space next to the heard words is left out. A port of the macOS
/// <c>CodeNameCheckInput</c>.
/// </summary>
internal static class CodeNameInput
{
    public const int Length = 128;

    public const int NumberCount = 14;

    /// <returns><c>null</c> when the question does not fit, also without the rest of its sentence.</returns>
    public static SmallModelInput? Create(
        LearnedWordCheckQuestion question, CodeNameFacts code, Func<string, List<int>> encode, int start, int separator)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(encode);
        List<int> tail = [.. encode(code.Line), separator, .. encode(code.Note), separator];
        return SmallModelInput.Create(
            encode(question.Sentence[question.ContextStart..question.RangeStart].TrimEnd()),
            encode(question.OriginalSpan),
            encode(question.Sentence[(question.RangeStart + question.RangeLength)..(question.ContextStart + question.ContextLength)].TrimStart()),
            encode(code.Words),
            tail,
            [.. code.Numbers],
            Length,
            start,
            separator,
            encode(" <<"),
            encode(">> "));
    }
}

/// <summary>
/// The small code-name model, run on the processor. It was made from DeBERTa v3 xsmall (MIT) and answers "was this
/// code name in the window meant here?". Each file is checked against its pinned size and SHA-256 before it is read,
/// and the loaded model answers one known question before it answers any other. A port of the macOS
/// <c>CodeNameCheck</c>.
/// </summary>
internal sealed class CodeNameModel : ISmallScoring
{
    private readonly SmallYesModel _model;
    private readonly UnigramTokenizer _tokenizer;

    private CodeNameModel(SmallYesModel model, UnigramTokenizer tokenizer)
    {
        _model = model;
        _tokenizer = tokenizer;
    }

    public static CodeNameModel Load(string directory, CodeNameModelPin pin)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(pin);
        var model = SmallYesModel.ReadPinned(directory, pin.Model);
        UnigramTokenizer tokenizer;
        try
        {
            tokenizer = new UnigramTokenizer(SmallYesModel.ReadPinned(directory, pin.Pieces));
        }
        catch (Exception exception) when (SmallYesModel.IsLoadFailure(exception))
        {
            throw new SmallModelException(SmallModelFailure.LoadFailed);
        }

        // [PAD] is 0; the list's begin and end marks are [CLS] and [SEP].
        var loaded = new CodeNameModel(SmallYesModel.Load(model, CodeNameInput.Length, padding: 0), tokenizer);
        try
        {
            loaded.SelfTest();
        }
        catch
        {
            loaded.Dispose();
            throw;
        }

        return loaded;
    }

    /// <summary>The pieces of one text, without marks. White space makes no piece.</summary>
    internal List<int> Encode(string text) =>
        string.IsNullOrWhiteSpace(text) ? [] : _tokenizer.EncodePieces(text);

    public double Score(LearnedWordCheckQuestion question)
    {
        var code = question.Code ?? throw new SmallModelException(SmallModelFailure.LoadFailed);
        // A question that does not fit has no answer: the word stays as heard.
        return CodeNameInput.Create(question, code, Encode, _tokenizer.BeginId, _tokenizer.EndId) is { } input
            ? _model.Run(input)
            : 0;
    }

    /// <summary>A made-up question. The trial copy answers 0.994; a broken model or a wrong number is far off.</summary>
    private void SelfTest()
    {
        const string sentence = "Set the max retree count to five.";
        var question = new LearnedWordCheckQuestion(1, sentence, 8, 16, 0, sentence.Length, "maxRetryCount")
        {
            Code = new CodeNameFacts(
                "max retry count",
                "  let maxRetryCount = 3",
                "camel | m a k s r e t r E t s U n t | m a k s r e t r i t s U n t",
                [0.901, 0, 0, 0, 0, 0.75, 0, 0, 0, 0.857, 1, 1, 0.978, 1]),
        };
        double score;
        try
        {
            score = Score(question);
        }
        catch (OnnxRuntimeException)
        {
            throw new SmallModelException(SmallModelFailure.SelfTestFailed);
        }

        if (Math.Abs(score - 0.994) >= 0.1)
        {
            throw new SmallModelException(SmallModelFailure.SelfTestFailed);
        }
    }

    public void Dispose() => _model.Dispose();
}
