using System.Text;

namespace EnviousWispr.Core.Dictation;

/// <summary>How the focused box takes a line break.</summary>
public enum LineBreakForm
{
    /// <summary>As the take carries it. Also every box we could not tell about.</summary>
    AsWritten,

    /// <summary>A classic edit box of several lines shows a break only as carriage return plus line feed.</summary>
    CarriageReturnLineFeed,

    /// <summary>A box that says it holds one line can drop every word after a break, so a break is a space.</summary>
    Space,
}

/// <summary>The text of a take as the focused box takes its line breaks (#786).</summary>
public static class LineBreakForms
{
    /// <summary>Marks that stand against the word before them, a break or not.</summary>
    private const string ClosingMarks = ".,;:!?…)]}»”’。，、；：！？";

    public static string Apply(string text, LineBreakForm form)
    {
        ArgumentNullException.ThrowIfNull(text);
        return form switch
        {
            LineBreakForm.CarriageReturnLineFeed => text.ReplaceLineEndings("\r\n"),
            LineBreakForm.Space => OnOneLine(text),
            _ => text,
        };
    }

    // The lines are joined by one space, their own ends trimmed; a mark that closes what was said joins with none,
    // and a dot that opens a word (".env") keeps its space.
    private static string OnOneLine(string text)
    {
        var lines = text.Split(['\r', '\n']);
        var written = new StringBuilder(text.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = index == 0 ? lines[index] : lines[index].TrimStart();
            line = index == lines.Length - 1 ? line : line.TrimEnd();
            if (line.Length == 0)
            {
                continue;
            }

            var closes = ClosingMarks.Contains(line[0], StringComparison.Ordinal) &&
                (line.Length == 1 || !char.IsLetterOrDigit(line[1]));
            if (written.Length > 0 && !closes)
            {
                written.Append(' ');
            }

            written.Append(line);
        }

        return written.ToString();
    }
}
