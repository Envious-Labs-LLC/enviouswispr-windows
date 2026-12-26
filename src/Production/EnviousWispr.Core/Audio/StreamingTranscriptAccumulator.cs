using System.Text;

namespace EnviousWispr.Core.Audio;

/// <summary>
/// Joins the pieces of a transcript that were recognised separately while the user was speaking.
/// </summary>
/// <remarks>
/// THE SEAM IS THE WHOLE PROBLEM. Each piece is recognised without knowing the others exist, so a
/// recogniser given the second half of a sentence capitalises it like the start of one and may end
/// it with a full stop it invented. Joining them naively produces "I think we should ship. This
/// week." where the user said one sentence.
///
/// SO THE JOIN IS A DECISION RATHER THAN A CONCATENATION, and it is deliberately conservative:
/// every rule here either fixes something a recogniser reliably does at a boundary, or does
/// nothing. Nothing tries to improve the text.
///
/// WHAT IT DOES NOT DO, stated so the next reader does not expect it. It does not re-punctuate, it
/// does not merge sentences that the user really did separate, and it cannot recover a word split
/// across a boundary - the planner exists to make sure that never happens, because no amount of
/// text repair fixes a syllable the recogniser never heard as part of a word.
/// </remarks>
public sealed class StreamingTranscriptAccumulator
{
    private readonly StringBuilder _text = new();

    /// <summary>Whether anything has been added yet.</summary>
    public bool IsEmpty => _text.Length == 0;

    /// <summary>
    /// Adds one recognised piece.
    /// </summary>
    /// <param name="piece">The words of the piece.</param>
    /// <param name="recase">
    /// Given what is already there and a piece that follows it mid-sentence, the piece as it should
    /// be written. A recogniser handed the middle of a sentence still capitalises its first word, and
    /// only a caller with the word lists can tell that capital from a name's. Absent, capitals stay.
    /// </param>
    /// <remarks>
    /// EMPTY PIECES ARE DROPPED RATHER THAN JOINED. A commit covering a stretch the recogniser made
    /// nothing of returns an empty string, and joining it would add a separator with no words on
    /// one side - a double space, or a leading space on the whole transcript.
    /// </remarks>
    public void Append(string? piece, Func<string, string, string>? recase = null)
    {
        var trimmed = piece?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        if (_text.Length == 0)
        {
            _text.Append(trimmed);
            return;
        }

        // Chinese, Japanese, Thai and the like put no space between words, and a Latin word beside
        // them is a name, so neither a space nor a change of case belongs here.
        if (IsWrittenWithoutSpaces(_text[^1]) || IsWrittenWithoutSpaces(trimmed[0]))
        {
            _text.Append(trimmed);
            return;
        }

        var next = recase is null || EndsSentence() ? trimmed : recase(_text.ToString(), trimmed);
        _text.Append(' ').Append(next);
    }

    /// <summary>Forgets everything, for the start of a new recording.</summary>
    /// <remarks>
    /// A recording that inherited the previous one's text would deliver both, and the user would
    /// see their last dictation prepended to this one with no way to connect the two.
    /// </remarks>
    public void Clear() => _text.Clear();

    /// <summary>The transcript so far.</summary>
    public override string ToString() => _text.ToString();

    private bool EndsSentence()
    {
        var index = _text.Length - 1;
        while (index > 0 && _text[index] is '"' or '\'' or ')' or ']' or '}' or '\u2019' or '\u201D' or '\u00BB')
        {
            index--;
        }

        return _text[index] is '.' or '!' or '?' or '\u2026' or '\u0964' or '\u061F';
    }

    // The ranges macOS joins without a space. Korean is not among them: it spaces its words.
    private static bool IsWrittenWithoutSpaces(char value) =>
        value is (>= '\u0E00' and <= '\u0EFF') or (>= '\u1000' and <= '\u109F') or (>= '\u1780' and <= '\u17FF')
            or (>= '\u3000' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF');
}
