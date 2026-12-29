using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.Dictation;

namespace EnviousWispr.Pipeline;

/// <summary>
/// The full stop Casual mode left off the last delivered dictation, kept so the next one in the same text box can
/// put it back before the new sentence. Ref: macOS #5556.
/// </summary>
/// <remarks>
/// In memory only, one per delivery, replaced or dropped by every delivery. It never says the text landed:
/// <see cref="IsStillBefore"/> does, by finding our own ending at the caret. A sent message, a moved caret, a new
/// draft or an edit fails that check, and the dictation goes in as before. Holds a digest, never the words.
/// </remarks>
internal sealed class PendingFullStop
{
    /// <summary>Reaches back past a short dictation, so "Pro" is not found at the end of a new "GoPro".</summary>
    private const int TailLength = 24;

    private readonly nint _window;
    private readonly uint _processId;
    private readonly string _elementId;
    private readonly int _length;
    private readonly byte[] _digest;

    private PendingFullStop(char mark, CaretContext context, string tail)
    {
        Mark = mark;
        _window = context.Target.Value;
        _processId = context.Target.ProcessId;
        _elementId = context.FocusedElementId;
        _length = tail.Length;
        _digest = Digest(tail);
    }

    /// <summary>The mark Casual mode removed.</summary>
    public char Mark { get; }

    /// <param name="mark">The full stop left off, or null when none was.</param>
    /// <param name="context">The box as it was read before the text went in.</param>
    /// <param name="left">What then stood before the text that went in.</param>
    /// <param name="delivered">The text that went in.</param>
    public static PendingFullStop? After(char? mark, CaretContext? context, string left, string delivered)
    {
        if (mark is not { } removed || context is null || !Supports(context))
        {
            return null;
        }

        var body = Comparable(left + delivered).TrimEnd(' ');
        // A take that ends in a line break already ended its line.
        if (body.Length == 0 || char.IsWhiteSpace(body[^1]) ||
            (body.Length < TailLength && !context.LeftReachedDocumentStart))
        {
            return null;
        }

        return new PendingFullStop(removed, context, body.Length > TailLength ? body[^TailLength..] : body);
    }

    /// <summary>Whether our last dictation still stands untouched right before the caret, with nothing after it.</summary>
    public bool IsStillBefore(CaretContext context)
    {
        if (!Supports(context) ||
            context.Target.Value != _window ||
            context.Target.ProcessId != _processId ||
            !string.Equals(context.FocusedElementId, _elementId, StringComparison.Ordinal) ||
            context.Selection.Length != 0 ||
            context.CaretStartsLine ||
            !string.IsNullOrWhiteSpace(context.Right))
        {
            return false;
        }

        var body = Comparable(context.Left);
        if (body.EndsWith(' '))
        {
            body = body[..^1];
        }

        if (body.Length < _length ||
            (_length < TailLength && (body.Length != _length || !context.LeftReachedDocumentStart)))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Digest(body[^_length..]), _digest);
    }

    private static bool Supports(CaretContext context) =>
        context is { HasTextContext: true, IsScreenDerived: false, IsUrlBarField: false } &&
        context.TargetKind != TextTargetKind.Terminal;

    /// <summary>Apps swap a no-break space, a curly quote or a line break's form for another.</summary>
    private static string Comparable(string text) => text
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n')
        .Replace('\u00A0', ' ')
        .Replace('\u2018', '\'')
        .Replace('\u2019', '\'')
        .Replace('\u201C', '"')
        .Replace('\u201D', '"');

    private static byte[] Digest(string text) => SHA256.HashData(Encoding.Unicode.GetBytes(text));
}
