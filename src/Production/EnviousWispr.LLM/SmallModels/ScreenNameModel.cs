using System.Security.Cryptography;
using EnviousWispr.Core.Learning;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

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
    private readonly InferenceSession _session;
    private readonly WordPieceTokenizer _tokenizer;
    private readonly object _gate = new();
    private bool _disposed;

    private ScreenNameModel(InferenceSession session, WordPieceTokenizer tokenizer)
    {
        _session = session;
        _tokenizer = tokenizer;
    }

    public static ScreenNameModel Load(string directory, ScreenNameModelPin pin)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(pin);
        var model = ReadPinned(directory, pin.Model);
        WordPieceTokenizer tokenizer;
        InferenceSession session;
        try
        {
            tokenizer = new WordPieceTokenizer(ReadPinned(directory, pin.Vocabulary));
            using var sessionOptions = DictionaryModel.CreateSessionOptions();
            session = new InferenceSession(model, sessionOptions);
        }
        catch (Exception exception) when (exception is InvalidDataException or OnnxRuntimeException or DllNotFoundException
            or TypeInitializationException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new SmallModelException(SmallModelFailure.LoadFailed);
        }

        var loaded = new ScreenNameModel(session, tokenizer);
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

    public double Score(LearnedWordCheckQuestion question, ScreenNameSignal sound)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A question that does not fit has no answer: the word stays as heard.
            return Input(question, sound) is { } input ? Run(input) : 0;
        }
    }

    /// <summary>The model run on one input. For the parity test too.</summary>
    internal double Run(SmallModelInput input)
    {
        var length = ScreenNameInput.Length;
        var ids = new int[length];
        var mask = new int[length];
        var place = new float[length];
        var name = new float[length];
        Array.Fill(ids, _tokenizer.Padding);
        var (placeStart, placeCount) = input.Place.GetOffsetAndLength(int.MaxValue);
        var (nameStart, nameCount) = input.Name.GetOffsetAndLength(int.MaxValue);
        for (var index = 0; index < input.Ids.Length; index++)
        {
            ids[index] = input.Ids[index];
            mask[index] = 1;
            place[index] = index >= placeStart && index < placeStart + placeCount ? 1 : 0;
            name[index] = index >= nameStart && index < nameStart + nameCount ? 1 : 0;
        }

        var numbers = input.Numbers.Select(value => (float)value).ToArray();
        int[] shape = [1, length];
        NamedOnnxValue[] feed =
        [
            NamedOnnxValue.CreateFromTensor("ids", new DenseTensor<int>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("mask", new DenseTensor<int>(mask, shape)),
            NamedOnnxValue.CreateFromTensor("place", new DenseTensor<float>(place, shape)),
            NamedOnnxValue.CreateFromTensor("name", new DenseTensor<float>(name, shape)),
            NamedOnnxValue.CreateFromTensor("num", new DenseTensor<float>(numbers, [1, numbers.Length])),
        ];
        using var answer = _session.Run(feed);
        var yes = answer.First(value => value.Name == "yes").AsEnumerable<float>().ToArray();
        if (yes.Length != 1 || !float.IsFinite(yes[0]) || yes[0] < 0 || yes[0] > 1)
        {
            throw new SmallModelException(SmallModelFailure.LoadFailed);
        }

        return yes[0];
    }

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

    private static byte[] ReadPinned(string directory, PinnedFile file)
    {
        var path = Path.Combine(directory, file.Name);
        byte[] data;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new SmallModelException(SmallModelFailure.MissingFile);
            }

            if (info.Length != file.Size)
            {
                throw new SmallModelException(SmallModelFailure.DamagedFile);
            }

            data = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SmallModelException(SmallModelFailure.MissingFile);
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new SmallModelException(SmallModelFailure.DamagedFile);
        }

        return data;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _session.Dispose();
        }
    }
}
