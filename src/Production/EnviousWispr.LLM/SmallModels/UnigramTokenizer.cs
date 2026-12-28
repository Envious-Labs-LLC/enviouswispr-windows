using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// The SentencePiece Unigram tokenizer of the small models, read from a <c>pieces.unigram</c> file. A port
/// of the macOS <c>UnigramTokenizer</c>: a model learned on these ids, so a library that splits the
/// same vocabulary another way would change its answers. The code-name model's list asks for a plain
/// normalizer instead of a precompiled table (flag 2): collapsed white space, NFC, no space at the end.
///
/// Pipeline: literal special tokens are split off; the rest is normalized with the file's precompiled
/// SentencePiece table, one grapheme cluster at a time; words are cut at spaces; every word gets a
/// leading "▁" and is segmented by the best scoring path, ties going to the path found first;
/// characters no piece covers become one unknown id, and consecutive unknown ids are fused.
/// </summary>
internal sealed class UnigramTokenizer
{
    private const double UnknownPenalty = 10.0;

    private static ReadOnlySpan<byte> Magic => "EWUNIG01"u8;

    private readonly uint[] _trie;
    private readonly byte[] _pool;
    private readonly uint[] _starts;
    private readonly uint[] _pieceIds;
    private readonly double[] _scores;
    private readonly byte[] _blob;
    private readonly int _maxScalars;
    private readonly int _unknownId;
    private readonly double _unknownScore;
    private readonly (int Id, byte[] Bytes)[] _added;
    private readonly bool _plain;

    public int BeginId { get; }

    public int EndId { get; }

    public UnigramTokenizer(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var reader = new Reader(data);
        if (!reader.Bytes(8).SequenceEqual(Magic))
        {
            throw new InvalidDataException("pieces.unigram: not a unigram tokenizer file.");
        }

        var count = reader.U32();
        var unknown = reader.U32();
        var longest = reader.U32();
        var begin = reader.U32();
        var end = reader.U32();
        var flags = reader.U32();
        var addedCount = reader.U32();
        var trieBytes = reader.U32();
        var poolBytes = reader.U32();
        var blobBytes = reader.U32();
        if (count <= 1 || count > int.MaxValue / 8 || unknown >= count || begin >= count || end >= count
            || longest < 1 || trieBytes % 4 != 0 || trieBytes < 8 || addedCount > 64)
        {
            throw new InvalidDataException("pieces.unigram: header values are not plausible.");
        }

        var added = new (int, byte[])[addedCount];
        for (var index = 0; index < added.Length; index++)
        {
            var id = reader.U32();
            var length = reader.U32();
            added[index] = (checked((int)id), reader.Bytes(checked((int)length)).ToArray());
        }

        _trie = reader.U32s(checked((int)trieBytes / 4));
        _pool = reader.Bytes(checked((int)poolBytes)).ToArray();
        _starts = reader.U32s(checked((int)count + 1));
        _pieceIds = reader.U32s(checked((int)count));
        _scores = (flags & 1) == 1 ? reader.F32s((int)count) : reader.F64s((int)count);
        _blob = reader.Bytes(checked((int)blobBytes)).ToArray();
        if (!reader.AtEnd || _starts[0] != 0 || _starts[^1] != blobBytes)
        {
            throw new InvalidDataException("pieces.unigram: sizes do not add up to the file.");
        }

        for (var index = 1; index < _starts.Length; index++)
        {
            if (_starts[index - 1] >= _starts[index])
            {
                throw new InvalidDataException("pieces.unigram: the piece index is inconsistent.");
            }
        }

        foreach (var id in _pieceIds)
        {
            if (id >= count)
            {
                throw new InvalidDataException("pieces.unigram: the piece index is inconsistent.");
            }
        }

        _maxScalars = checked((int)longest);
        _unknownId = (int)unknown;
        BeginId = (int)begin;
        EndId = (int)end;
        var lowest = double.MaxValue;
        foreach (var score in _scores)
        {
            lowest = Math.Min(lowest, score);
        }

        _unknownScore = lowest - UnknownPenalty;
        _added = added;
        _plain = (flags & 2) == 2;
    }

    /// <summary>The model's score (a log probability) of one piece id.</summary>
    public double Score(int id) => _scores[id];

    /// <summary>
    /// The ids of <paramref name="text"/> without the begin and end marks, cut into words at spaces
    /// only: a text that ends in a space has one more piece, the lone "▁".
    /// </summary>
    public List<int> EncodePieces(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var ids = new List<int>();
        var bytes = Encoding.UTF8.GetBytes(text);
        var segmentStart = 0;
        var index = 0;
        while (index < bytes.Length)
        {
            if (bytes[index] == (byte)'<' && Literal(index, bytes) is { } token)
            {
                AppendSegment(bytes.AsSpan(segmentStart, index - segmentStart), ids);
                ids.Add(token.Id);
                index += token.Bytes.Length;
                segmentStart = index;
            }
            else
            {
                index++;
            }
        }

        AppendSegment(bytes.AsSpan(segmentStart), ids);
        return ids;
    }

    private (int Id, byte[] Bytes)? Literal(int index, byte[] bytes)
    {
        foreach (var token in _added)
        {
            if (index + token.Bytes.Length <= bytes.Length && bytes.AsSpan(index, token.Bytes.Length).SequenceEqual(token.Bytes))
            {
                return token;
            }
        }

        return null;
    }

    private void AppendSegment(ReadOnlySpan<byte> bytes, List<int> ids)
    {
        if (bytes.IsEmpty)
        {
            return;
        }

        var normalized = Normalize(Encoding.UTF8.GetString(bytes));
        var start = 0;
        for (var index = 0; index <= normalized.Length; index++)
        {
            if (index < normalized.Length && normalized[index] != ' ')
            {
                continue;
            }

            if (index > start)
            {
                Segment("▁" + normalized[start..index], ids);
            }

            start = index + 1;
        }

        if (normalized.EndsWith(' '))
        {
            Segment("▁", ids);
        }
    }

    /// <summary>
    /// Each grapheme cluster shorter than six bytes is looked up whole; otherwise each character of it
    /// is. A lookup replaces the chunk with the table's text for the shortest matching prefix, as the
    /// Hugging Face normalizer does.
    /// </summary>
    internal string Normalize(string text)
    {
        if (_plain)
        {
            return PlainNormalize(text);
        }

        var output = new List<byte>(text.Length * 2);
        Span<byte> scalar = stackalloc byte[4];
        var clusters = StringInfo.GetTextElementEnumerator(text);
        while (clusters.MoveNext())
        {
            var cluster = clusters.GetTextElement();
            var bytes = Encoding.UTF8.GetBytes(cluster);
            if (bytes.Length < 6 && TryTransform(bytes, output))
            {
                continue;
            }

            foreach (var rune in cluster.EnumerateRunes())
            {
                var written = rune.EncodeToUtf8(scalar);
                if (!TryTransform(scalar[..written], output))
                {
                    output.AddRange(scalar[..written]);
                }
            }
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    // As Hugging Face: runs of white space and every new line or tab become one space, then NFC, then no space at
    // the end.
    private static string PlainNormalize(string text)
    {
        var collapsed = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length;)
        {
            if (!char.IsWhiteSpace(text[index]))
            {
                collapsed.Append(text[index++]);
                continue;
            }

            var end = index;
            while (end < text.Length && char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            var single = end - index == 1 && text[index] is not ('\n' or '\r' or '\t');
            collapsed.Append(single ? text[index] : ' ');
            index = end;
        }

        return collapsed.ToString().Normalize(NormalizationForm.FormC).TrimEnd();
    }

    private bool TryTransform(ReadOnlySpan<byte> key, List<byte> output)
    {
        if (FirstPrefixValue(key) is not { } value || value >= _pool.Length)
        {
            return false;
        }

        var length = _pool.AsSpan(value).IndexOf((byte)0);
        if (length < 0)
        {
            return false;
        }

        output.AddRange(_pool.AsSpan(value, length));
        return true;
    }

    /// <summary>The value of the shortest key in the double array trie that is a prefix of <paramref name="key"/>.</summary>
    private int? FirstPrefixValue(ReadOnlySpan<byte> key)
    {
        static long Offset(uint unit) => (unit >> 10) << (int)((unit & 0x200) >> 6);

        long node = 0;
        var unit = _trie[0];
        node ^= Offset(unit);
        foreach (var value in key)
        {
            if (value == 0)
            {
                break;
            }

            node ^= value;
            if (node < 0 || node >= _trie.Length)
            {
                return null;
            }

            unit = _trie[node];
            if ((unit & 0x800000FF) != value)
            {
                return null;
            }

            node ^= Offset(unit);
            if (((unit >> 8) & 1) == 1)
            {
                return node < 0 || node >= _trie.Length ? null : (int)(_trie[node] & 0x7FFFFFFF);
            }
        }

        return null;
    }

    private void Segment(string word, List<int> ids)
    {
        var bytes = Encoding.UTF8.GetBytes(word);
        var offsets = new List<int>(bytes.Length + 1) { 0 };
        var offset = 0;
        foreach (var rune in word.EnumerateRunes())
        {
            offset += rune.Utf8SequenceLength;
            offsets.Add(offset);
        }

        var count = offsets.Count - 1;
        var bestScore = new double[count + 1];
        var bestId = new int[count + 1];
        var bestStart = new int[count + 1];
        Array.Fill(bestScore, double.MinValue);
        bestScore[0] = 0;
        for (var start = 0; start < count; start++)
        {
            var here = bestScore[start];
            var hasSingle = false;
            var limit = Math.Min(_maxScalars, count - start);
            for (var length = 1; length <= limit; length++)
            {
                if (PieceId(bytes.AsSpan(offsets[start], offsets[start + length] - offsets[start])) is not { } id)
                {
                    continue;
                }

                var score = here + _scores[id];
                if (score > bestScore[start + length])
                {
                    bestScore[start + length] = score;
                    bestId[start + length] = id;
                    bestStart[start + length] = start;
                }

                hasSingle |= length == 1;
            }

            if (!hasSingle && here + _unknownScore > bestScore[start + 1])
            {
                bestScore[start + 1] = here + _unknownScore;
                bestId[start + 1] = _unknownId;
                bestStart[start + 1] = start;
            }
        }

        var path = new List<int>(count);
        for (var end = count; end > 0; end = bestStart[end])
        {
            path.Add(bestId[end]);
        }

        for (var index = path.Count - 1; index >= 0; index--)
        {
            var id = path[index];
            if (id == _unknownId && index < path.Count - 1 && path[index + 1] == _unknownId)
            {
                continue;
            }

            ids.Add(id);
        }
    }

    /// <summary>The id of the piece spelled by <paramref name="key"/>, by binary search over the pieces in byte order.</summary>
    private int? PieceId(ReadOnlySpan<byte> key)
    {
        var low = 0;
        var high = _starts.Length - 1;
        while (low < high)
        {
            var middle = (low + high) >> 1;
            var start = (int)_starts[middle];
            var order = _blob.AsSpan(start, (int)_starts[middle + 1] - start).SequenceCompareTo(key);
            if (order == 0)
            {
                return (int)_pieceIds[middle];
            }

            if (order < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return null;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _rest = data;

        public readonly bool AtEnd => _rest.IsEmpty;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || count > _rest.Length)
            {
                throw new InvalidDataException("pieces.unigram: the file is cut short.");
            }

            var head = _rest[..count];
            _rest = _rest[count..];
            return head;
        }

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));

        public uint[] U32s(int count)
        {
            var raw = Bytes(checked(count * 4));
            var values = new uint[count];
            for (var index = 0; index < count; index++)
            {
                values[index] = BinaryPrimitives.ReadUInt32LittleEndian(raw[(index * 4)..]);
            }

            return values;
        }

        public double[] F32s(int count)
        {
            var raw = Bytes(checked(count * 4));
            var values = new double[count];
            for (var index = 0; index < count; index++)
            {
                values[index] = BinaryPrimitives.ReadSingleLittleEndian(raw[(index * 4)..]);
            }

            return values;
        }

        public double[] F64s(int count)
        {
            var raw = Bytes(checked(count * 8));
            var values = new double[count];
            for (var index = 0; index < count; index++)
            {
                values[index] = BinaryPrimitives.ReadDoubleLittleEndian(raw[(index * 8)..]);
            }

            return values;
        }
    }
}
