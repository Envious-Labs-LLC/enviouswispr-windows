using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// One small yes/no model on the processor: the pieces of a question go in, how sure it is comes out. The name and
/// code-name models differ only in their pieces and numbers. A port of the macOS <c>SmallModel</c>.
/// </summary>
internal sealed class SmallYesModel : IDisposable
{
    private readonly InferenceSession _session;
    private readonly int _length;
    private readonly int _padding;
    private readonly object _gate = new();
    private bool _disposed;

    private SmallYesModel(InferenceSession session, int length, int padding)
    {
        _session = session;
        _length = length;
        _padding = padding;
    }

    public static SmallYesModel Load(byte[] model, int length, int padding)
    {
        try
        {
            using var sessionOptions = DictionaryModel.CreateSessionOptions();
            var session = new InferenceSession(model, sessionOptions);
            return new SmallYesModel(session, length, padding);
        }
        catch (Exception exception) when (IsLoadFailure(exception))
        {
            throw new SmallModelException(SmallModelFailure.LoadFailed);
        }
    }

    /// <summary>What a damaged model or runtime throws while it is loaded.</summary>
    public static bool IsLoadFailure(Exception exception) =>
        exception is InvalidDataException or OnnxRuntimeException or DllNotFoundException
            or TypeInitializationException or BadImageFormatException or EntryPointNotFoundException;

    /// <summary>The model run on one input.</summary>
    public double Run(SmallModelInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ids = new int[_length];
        var mask = new int[_length];
        var place = new float[_length];
        var name = new float[_length];
        Array.Fill(ids, _padding);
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
        int[] shape = [1, _length];
        NamedOnnxValue[] feed =
        [
            NamedOnnxValue.CreateFromTensor("ids", new DenseTensor<int>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("mask", new DenseTensor<int>(mask, shape)),
            NamedOnnxValue.CreateFromTensor("place", new DenseTensor<float>(place, shape)),
            NamedOnnxValue.CreateFromTensor("name", new DenseTensor<float>(name, shape)),
            NamedOnnxValue.CreateFromTensor("num", new DenseTensor<float>(numbers, [1, numbers.Length])),
        ];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var answer = _session.Run(feed);
            var yes = answer.First(value => value.Name == "yes").AsEnumerable<float>().ToArray();
            if (yes.Length != 1 || !float.IsFinite(yes[0]) || yes[0] < 0 || yes[0] > 1)
            {
                throw new SmallModelException(SmallModelFailure.LoadFailed);
            }

            return yes[0];
        }
    }

    /// <summary>A file of a model, only when it has its pinned size and SHA-256.</summary>
    public static byte[] ReadPinned(string directory, PinnedFile file)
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
