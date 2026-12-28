using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// How common a word is, from <c>words.bin</c>: little endian u32 <c>first[65537]</c>, then u32
/// <c>key[n]</c> and u8 <c>step[n]</c>. The SHA-256 of the lower case word gives the bucket (first two
/// bytes) and the key (next four), both big endian; keys are sorted inside a bucket. A step is half a
/// Zipf point. A port of the macOS <c>WordTable</c>.
/// </summary>
internal sealed class WordTable
{
    private const int Buckets = 1 << 16;
    private const int Header = (Buckets + 1) * 4;

    private readonly byte[] _data;
    private readonly int _count;

    /// <summary>Refuses a file whose size does not fit its own word count, or whose buckets run backwards.</summary>
    public WordTable(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < Header)
        {
            throw new InvalidDataException("words.bin: the file is cut short.");
        }

        var count = U32(data, Buckets * 4);
        if (data.Length != Header + count * 5L || U32(data, 0) != 0)
        {
            throw new InvalidDataException("words.bin: the size does not fit the word count.");
        }

        var previous = 0L;
        for (var bucket = 0; bucket <= Buckets; bucket++)
        {
            var start = U32(data, bucket * 4);
            if (start < previous || start > count)
            {
                throw new InvalidDataException("words.bin: the buckets run backwards.");
            }

            previous = start;
        }

        _data = data;
        _count = (int)count;
    }

    /// <summary>Twice the Zipf frequency of a lower case word, or 0 when the table does not know it.</summary>
    public int Steps(string word)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(word), hash);
        var bucket = BinaryPrimitives.ReadUInt16BigEndian(hash);
        var key = BinaryPrimitives.ReadUInt32BigEndian(hash[2..]);
        var low = (int)U32(_data, bucket * 4);
        var high = (int)U32(_data, (bucket + 1) * 4);
        while (low < high)
        {
            var middle = (low + high) >> 1;
            var found = U32(_data, Header + middle * 4);
            if (found == key)
            {
                return _data[Header + _count * 4 + middle];
            }

            if (found < key)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return 0;
    }

    private static long U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
}
