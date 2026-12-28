using System.Security.Cryptography;
using EnviousWispr.Core.Learning;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>The two raw scores of one question: a word to learn, and a learned word meant here.</summary>
internal readonly record struct DictionaryScores(double Learn, double Meant);

/// <summary>The dictionary word and where the heard words sit in the text that is judged.</summary>
internal readonly record struct DictionaryQuestion(string Before, string Heard, string After, string Word);

/// <summary>One answer of the dictionary model. Tests give their own, to decide when a load ends.</summary>
internal interface IDictionaryScoring : IDisposable
{
    DictionaryScores Score(DictionaryQuestion question);
}

/// <summary>Why the dictionary model cannot be used. None of them carries the words that were asked about.</summary>
internal enum DictionaryModelFailure
{
    MissingFile,
    DamagedFile,
    LoadFailed,
    SelfTestFailed,
}

internal sealed class DictionaryModelException(DictionaryModelFailure failure)
    : Exception($"The dictionary model cannot be used: {failure}.")
{
    public DictionaryModelFailure Failure { get; } = failure;
}

/// <summary>
/// The dictionary model <c>dj-1</c> with its word pieces and word table, run on the processor. It ships
/// in the app in the folder <c>small-models</c>; each file is checked against its pinned size and
/// SHA-256 before it is read, and the loaded model answers one known question before it answers any
/// other, so a swapped or broken file never decides what is learned. A port of the macOS
/// <c>DictionaryModel</c>.
/// </summary>
internal sealed class DictionaryModel : IDictionaryScoring
{
    /// <summary>Cutoffs on the raw scores.</summary>
    public const double Learn = 3.3652;
    public const double LearnWeakEvidence = CorrectionScores.LearnWeakEvidence;
    public const double Meant = 1.3311;

    private readonly InferenceSession _session;
    private readonly UnigramTokenizer _tokenizer;
    private readonly WordTable _words;
    private readonly object _gate = new();
    private bool _disposed;

    private DictionaryModel(InferenceSession session, UnigramTokenizer tokenizer, WordTable words)
    {
        _session = session;
        _tokenizer = tokenizer;
        _words = words;
    }

    /// <summary>Two threads, and none of them waiting busy for the next question (#548). The name model uses them too.</summary>
    internal static SessionOptions CreateSessionOptions()
    {
        var sessionOptions = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return sessionOptions;
    }

    public static DictionaryModel Load(string directory, DictionaryModelPin pin)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(pin);
        var model = ReadPinned(directory, pin.Model);
        UnigramTokenizer tokenizer;
        WordTable words;
        InferenceSession session;
        try
        {
            tokenizer = new UnigramTokenizer(ReadPinned(directory, pin.Pieces));
            words = new WordTable(ReadPinned(directory, pin.Words));
            using var sessionOptions = CreateSessionOptions();
            session = new InferenceSession(model, sessionOptions);
        }
        catch (Exception exception) when (exception is InvalidDataException or OnnxRuntimeException or DllNotFoundException
            or TypeInitializationException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new DictionaryModelException(DictionaryModelFailure.LoadFailed);
        }

        var loaded = new DictionaryModel(session, tokenizer, words);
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

    /// <summary>The model's input for one question, as <see cref="Score"/> builds it. For the parity test.</summary>
    internal DictionaryJudgeInput Input(DictionaryQuestion question) =>
        DictionaryJudgeInput.Create(question.Before, question.Heard, question.After, question.Word, _tokenizer, _words);

    public DictionaryScores Score(DictionaryQuestion question)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var input = Input(question);
            var length = DictionaryJudgeInput.Length;
            var ids = new long[length];
            var mask = new float[length];
            var place = new float[length];
            var name = new float[length];
            Array.Fill(ids, DictionaryJudgeInput.Padding);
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
                NamedOnnxValue.CreateFromTensor("ids", new DenseTensor<long>(ids, shape)),
                NamedOnnxValue.CreateFromTensor("mask", new DenseTensor<float>(mask, shape)),
                NamedOnnxValue.CreateFromTensor("place", new DenseTensor<float>(place, shape)),
                NamedOnnxValue.CreateFromTensor("name", new DenseTensor<float>(name, shape)),
                NamedOnnxValue.CreateFromTensor("num", new DenseTensor<float>(numbers, [1, numbers.Length])),
            ];
            using var answer = _session.Run(feed);
            var yes = answer.First(value => value.Name == "yes").AsEnumerable<float>().ToArray();
            if (yes.Length != 2 || !float.IsFinite(yes[0]) || !float.IsFinite(yes[1]))
            {
                throw new DictionaryModelException(DictionaryModelFailure.LoadFailed);
            }

            return new DictionaryScores(yes[0], yes[1]);
        }
    }

    /// <summary>A made-up question whose two scores are far apart, so a model with swapped or broken outputs never answers.</summary>
    private void SelfTest()
    {
        DictionaryScores scores;
        try
        {
            scores = Score(new DictionaryQuestion(string.Empty, "M\u00FCLLER", " rief an", "Mueller"));
        }
        catch (OnnxRuntimeException)
        {
            throw new DictionaryModelException(DictionaryModelFailure.SelfTestFailed);
        }

        if (Math.Abs(scores.Learn - 7.4609) >= 0.5 || Math.Abs(scores.Meant - -1.7012) >= 0.5)
        {
            throw new DictionaryModelException(DictionaryModelFailure.SelfTestFailed);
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
                throw new DictionaryModelException(DictionaryModelFailure.MissingFile);
            }

            if (info.Length != file.Size)
            {
                throw new DictionaryModelException(DictionaryModelFailure.DamagedFile);
            }

            data = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new DictionaryModelException(DictionaryModelFailure.MissingFile);
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new DictionaryModelException(DictionaryModelFailure.DamagedFile);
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
