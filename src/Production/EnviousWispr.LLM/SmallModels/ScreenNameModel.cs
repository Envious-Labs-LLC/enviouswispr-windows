using EnviousWispr.Core.Learning;
using Microsoft.ML.OnnxRuntime;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>One answer of the name model. Tests give their own, to decide when a load ends.</summary>
internal interface IScreenNameScoring : IDisposable
{
    /// <summary>From 0 to 1: how sure the model is that the shown name was meant.</summary>
    double Score(LearnedWordCheckQuestion question, ScreenNameSignal sound);
}

/// <summary>Why a small model cannot be used. None of them carries the words that were asked about.</summary>
internal enum SmallModelFailure
{
    MissingFile,
    DamagedFile,
    LoadFailed,
    SelfTestFailed,
}

internal sealed class SmallModelException(SmallModelFailure failure)
    : Exception($"The model cannot be used: {failure}.")
{
    public SmallModelFailure Failure { get; } = failure;
}

/// <summary>The files of the name model <c>n14</c>, pinned as the build fetches them.</summary>
internal sealed record ScreenNameModelPin(PinnedFile Model, PinnedFile Vocabulary)
{
    public static ScreenNameModelPin Current { get; } = new(
        new PinnedFile("screen-name-n14.onnx", 14232640, "66bdeb10fd2b594628c3c1f2ac6e678eebc7fb060ba805c94745ee33efbe40e3"),
        new PinnedFile("screen-name-n14.vocab.txt", 231508, "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3"));
}

/// <summary>
/// The small name model, run on the processor. It was made from ELECTRA small (Apache-2.0) and answers "was this
/// visible name meant here?". Each file is checked against its pinned size and SHA-256 before it is read, and the
/// loaded model answers one known question before it answers any other. A port of the macOS <c>ScreenNameCheck</c>.
/// </summary>
internal sealed class ScreenNameModel : IScreenNameScoring
{
    private readonly SmallYesModel _model;
    private readonly WordPieceTokenizer _tokenizer;

    private ScreenNameModel(SmallYesModel model, WordPieceTokenizer tokenizer)
    {
        _model = model;
        _tokenizer = tokenizer;
    }

    public static ScreenNameModel Load(string directory, ScreenNameModelPin pin)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(pin);
        var model = SmallYesModel.ReadPinned(directory, pin.Model);
        WordPieceTokenizer tokenizer;
        try
        {
            tokenizer = new WordPieceTokenizer(SmallYesModel.ReadPinned(directory, pin.Vocabulary));
        }
        catch (Exception exception) when (SmallYesModel.IsLoadFailure(exception))
        {
            throw new SmallModelException(SmallModelFailure.LoadFailed);
        }

        var loaded = new ScreenNameModel(SmallYesModel.Load(model, ScreenNameInput.Length, tokenizer.Padding), tokenizer);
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

    /// <summary>The model's input for one question, as <see cref="Score"/> builds it.</summary>
    internal SmallModelInput? Input(LearnedWordCheckQuestion question, ScreenNameSignal sound) =>
        ScreenNameInput.Create(question, sound, _tokenizer.Encode, _tokenizer.Start, _tokenizer.Separator);

    // A question that does not fit has no answer: the word stays as heard.
    public double Score(LearnedWordCheckQuestion question, ScreenNameSignal sound) =>
        Input(question, sound) is { } input ? Run(input) : 0;

    /// <summary>The model run on one input. For the parity test too.</summary>
    internal double Run(SmallModelInput input) => _model.Run(input);

    /// <summary>A made-up question. The macOS copy answers 0.892; a broken model or a wrong number is far off.</summary>
    private void SelfTest()
    {
        const string sentence = "Hi Sersha, Xiomara and Hygien.";
        var question = new LearnedWordCheckQuestion(1, sentence, 3, 6, 0, sentence.Length, "Saoirse");
        double score;
        try
        {
            score = Score(question, new ScreenNameSignal(0.931, "serSa", "sErSa", true));
        }
        catch (OnnxRuntimeException)
        {
            throw new SmallModelException(SmallModelFailure.SelfTestFailed);
        }

        if (Math.Abs(score - 0.892) >= 0.1)
        {
            throw new SmallModelException(SmallModelFailure.SelfTestFailed);
        }
    }

    public void Dispose() => _model.Dispose();
}
