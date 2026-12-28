using System.Globalization;
using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// Cuts text into the word pieces the small name model learned on: BERT's uncased reading (the Hugging Face
/// <c>BertNormalizer</c>, <c>BertPreTokenizer</c> and <c>WordPiece</c>), after the step the macOS app adds in front,
/// which takes accents and invisible marks of every script off first. A test holds it against the training reading.
/// </summary>
internal sealed class WordPieceTokenizer
{
    /// <summary>A word longer than this becomes one unknown piece.</summary>
    private const int MaxWordScalars = 100;

    private const string Continues = "##";

    private readonly Dictionary<string, int> _ids;
    private readonly int _unknown;

    /// <param name="vocabulary">One piece per line; the line number is the piece's id.</param>
    public WordPieceTokenizer(byte[] vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        var lines = Encoding.UTF8.GetString(vocabulary).Split('\n');
        _ids = new Dictionary<string, int>(lines.Length, StringComparer.Ordinal);
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        for (var id = 0; id < count; id++)
        {
            _ids[lines[id].TrimEnd('\r')] = id;
        }

        _unknown = Id("[UNK]");
        Start = Id("[CLS]");
        Separator = Id("[SEP]");
        Padding = Id("[PAD]");
    }

    public int Start { get; }

    public int Separator { get; }

    public int Padding { get; }

    /// <summary>One text as pieces, without special pieces. White space makes no piece.</summary>
    public List<int> Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var pieces = new List<int>();
        var word = new List<Rune>();
        foreach (var rune in Normalize(text))
        {
            if (Rune.IsWhiteSpace(rune))
            {
                Flush(word, pieces);
            }
            else if (IsPunctuation(rune))
            {
                Flush(word, pieces);
                word.Add(rune);
                Flush(word, pieces);
            }
            else
            {
                word.Add(rune);
            }
        }

        Flush(word, pieces);
        return pieces;
    }

    private int Id(string piece) =>
        _ids.TryGetValue(piece, out var id) ? id : throw new InvalidDataException($"The word piece list has no {piece}.");

    private static List<Rune> Normalize(string text)
    {
        // The step in front of the app's tokenizer: no accents and no invisible marks of any script.
        var kept = new StringBuilder(text.Length);
        foreach (var rune in Decompose(text).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
            {
                continue;
            }

            kept.Append(rune.ToString());
        }

        // Clean the text and put spaces around Chinese characters.
        var cleaned = new StringBuilder(kept.Length);
        foreach (var rune in kept.ToString().EnumerateRunes())
        {
            if (rune.Value is 0 or 0xFFFD || IsControl(rune))
            {
                continue;
            }

            if (rune.Value is '\t' or '\n' or '\r' || Rune.IsWhiteSpace(rune))
            {
                cleaned.Append(' ');
            }
            else if (IsChinese(rune.Value))
            {
                cleaned.Append(' ').Append(rune.ToString()).Append(' ');
            }
            else
            {
                cleaned.Append(rune.ToString());
            }
        }

        // Strip the accents the decomposition shows, then lower case.
        var normalized = new List<Rune>(cleaned.Length);
        foreach (var rune in Decompose(cleaned.ToString()).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
            {
                normalized.Add(Rune.ToLowerInvariant(rune));
            }
        }

        return normalized;
    }

    private static string Decompose(string text)
    {
        // A text with half of a surrogate pair cannot be normalized; the broken half becomes a replacement sign.
        var whole = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            whole.Append(rune.ToString());
        }

        return whole.ToString().Normalize(NormalizationForm.FormD);
    }

    // The training tokenizer drops control, format and private characters; a character that has no meaning yet stays.
    private static bool IsControl(Rune rune) =>
        rune.Value is not ('\t' or '\n' or '\r') &&
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate;

    private static bool IsChinese(int value) =>
        value is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x20000 and <= 0x2A6DF
            or >= 0x2A700 and <= 0x2B73F or >= 0x2B740 and <= 0x2B81F or >= 0x2B920 and <= 0x2CEAF
            or >= 0xF900 and <= 0xFAFF or >= 0x2F800 and <= 0x2FA1F;

    private static bool IsPunctuation(Rune rune) =>
        rune.Value is >= 33 and <= 47 or >= 58 and <= 64 or >= 91 and <= 96 or >= 123 and <= 126 ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;

    // Greedy, longest first. A word with a part that no piece fits becomes one unknown piece.
    private void Flush(List<Rune> word, List<int> pieces)
    {
        if (word.Count == 0)
        {
            return;
        }

        if (word.Count > MaxWordScalars)
        {
            pieces.Add(_unknown);
            word.Clear();
            return;
        }

        var first = pieces.Count;
        var builder = new StringBuilder();
        for (var start = 0; start < word.Count;)
        {
            var end = word.Count;
            var found = -1;
            while (end > start)
            {
                builder.Clear();
                if (start > 0)
                {
                    builder.Append(Continues);
                }

                for (var index = start; index < end; index++)
                {
                    builder.Append(word[index].ToString());
                }

                if (_ids.TryGetValue(builder.ToString(), out found))
                {
                    break;
                }

                found = -1;
                end--;
            }

            if (found < 0)
            {
                pieces.RemoveRange(first, pieces.Count - first);
                pieces.Add(_unknown);
                break;
            }

            pieces.Add(found);
            start = end;
        }

        word.Clear();
    }
}
