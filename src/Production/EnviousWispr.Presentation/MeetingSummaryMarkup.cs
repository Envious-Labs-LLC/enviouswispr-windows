using System.Text;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Presentation;

/// <summary>A stretch of one summary line, plain or bold.</summary>
public readonly record struct MeetingSummaryRun(string Text, bool IsBold);

/// <summary>An action item: the line of the saved summary it is on, and whether it is ticked.</summary>
public readonly record struct MeetingActionItem(int Line, bool IsDone);

/// <summary>A bullet or a plain line. Blank lines before it count as one gap.</summary>
public sealed record MeetingSummaryLine(
    bool IsBullet, int Depth, bool AfterGap, IReadOnlyList<MeetingSummaryRun> Runs, MeetingActionItem? Item = null);

/// <summary>A heading, or none for what comes before the first one, and the lines under it.</summary>
public sealed record MeetingSummarySection(string? Heading, IReadOnlyList<MeetingSummaryLine> Lines);

/// <summary>
/// Reads a saved meeting summary for the screen (#611): headings, bullets and bold, which is what the summary prompt
/// asks for. Everything else stays as typed, so no word is lost. The saved text is never rewritten.
/// </summary>
public sealed record MeetingSummaryMarkup(IReadOnlyList<MeetingSummarySection> Sections, bool IsRightToLeft)
{
    public static MeetingSummaryMarkup Read(string? summary)
    {
        var sections = new List<MeetingSummarySection>();
        var lines = new List<MeetingSummaryLine>();
        string? heading = null;
        var gap = false;
        var inCode = false;
        var typed = (summary ?? string.Empty).ReplaceLineEndings("\n").Split('\n');
        // A fence around the whole answer is the model's wrapping, not code: what is inside is read as usual.
        var written = typed.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var wrapped = written.Count(IsFence) == 2 && IsFence(written[0]) && IsFence(written[^1]);
        // Only a fence with a partner holds code: an answer cut off before its closing fence is still read.
        var paired = typed.Count(IsFence) / 2 * 2;
        var fences = 0;
        var actions = default(MeetingActionSection);
        var index = -1;

        // The same line breaks as ReplaceLineEndings, so a line's number is the one a tick writes to.
        foreach (var line in typed)
        {
            index++;
            if (string.IsNullOrWhiteSpace(line))
            {
                gap = true;
                continue;
            }

            var fence = !wrapped && IsFence(line) && ++fences <= paired;
            if (fence || inCode)
            {
                // Code stays as typed: its "#" and "-" are not headings or bullets.
                inCode ^= fence;
                lines.Add(new MeetingSummaryLine(false, 0, gap && lines.Count > 0, [new MeetingSummaryRun(line, false)]));
            }
            else
            {
                var content = line.Trim();
                if (MeetingActionItems.HeadingOf(content) is { } marked)
                {
                    actions.Read(marked.Level, marked.Title);
                }

                if (ReadHeading(line) is { } next)
                {
                    CloseSection();
                    heading = next;
                }
                else if (MeetingActionItems.BulletOf(content) is { } bullet && (bullet.Mark is not null || actions.IsInside))
                {
                    lines.Add(new MeetingSummaryLine(
                        IsBullet: true,
                        Depth(line),
                        gap && lines.Count > 0,
                        ReadRuns(bullet.Text),
                        new MeetingActionItem(index, bullet.Mark is 'x' or 'X')));
                }
                else
                {
                    lines.Add(ReadLine(line, afterGap: gap && lines.Count > 0));
                }
            }

            gap = false;
        }

        CloseSection();
        return new MeetingSummaryMarkup(sections, ReadsRightToLeft(summary ?? string.Empty));

        void CloseSection()
        {
            if (heading is not null || lines.Count > 0)
            {
                sections.Add(new MeetingSummarySection(heading, lines.ToArray()));
                lines.Clear();
                heading = null;
            }
        }
    }

    /// <summary>
    /// Whether a heading is shown in capitals. One with a letter outside A to Z stays as written, because capitals
    /// go wrong there: German sharp s, Greek accents, a dotted Turkish i.
    /// </summary>
    public static bool ShowsInCapitals(string heading)
    {
        ArgumentNullException.ThrowIfNull(heading);
        return heading.EnumerateRunes().All(rune => rune.IsAscii || !Rune.IsLetter(rune));
    }

    private static bool IsFence(string line) => line.AsSpan().TrimStart().StartsWith("```");

    private static string? ReadHeading(string line)
    {
        var start = 0;
        while (start < line.Length && line[start] == ' ')
        {
            start++;
        }

        var end = start;
        while (end < line.Length && line[end] == '#')
        {
            end++;
        }

        if (start > 3 || end - start is < 1 or > 6 || end >= line.Length || !char.IsWhiteSpace(line[end]))
        {
            return null;
        }

        var title = line[end..].Trim();
        return title.Length == 0 ? null : string.Concat(ReadRuns(title).Select(run => run.Text));
    }

    private static int Depth(string line) =>
        line.TakeWhile(c => c is ' ' or '\t').Sum(c => c == '\t' ? 2 : 1) >= 2 ? 1 : 0;

    private static MeetingSummaryLine ReadLine(string line, bool afterGap)
    {
        var rest = line.TrimStart(' ', '\t');
        // "* * *" and "- - -" are rules, not bullets, and stay as typed.
        if (rest.Length > 2 && rest[0] is '-' or '*' or '+' && rest[1] == ' ' && !rest.All(c => c == rest[0] || c == ' '))
        {
            var text = rest[2..].TrimStart();
            if (text.Length > 0)
            {
                return new MeetingSummaryLine(IsBullet: true, Depth(line), afterGap, ReadRuns(text));
            }
        }

        return new MeetingSummaryLine(IsBullet: false, 0, afterGap, ReadRuns(line));
    }

    /// <summary>Splits a line at matched "**" pairs. A `code` span keeps everything inside it.</summary>
    private static List<MeetingSummaryRun> ReadRuns(string line)
    {
        var runs = new List<MeetingSummaryRun>();
        var plain = new StringBuilder();
        var index = 0;
        while (index < line.Length)
        {
            if (CodeSpanEnd(line, index) is var codeEnd and >= 0)
            {
                plain.Append(line, index, codeEnd - index);
                index = codeEnd;
            }
            else if (!IsBoldMark(line, index))
            {
                plain.Append(line[index]);
                index++;
            }
            else if (FindBoldClose(line, index + 2) is var close and >= 0)
            {
                TakePlain();
                runs.Add(new MeetingSummaryRun(line[(index + 2)..close], IsBold: true));
                index = close + 2;
            }
            else
            {
                plain.Append("**");
                index += 2;
            }
        }

        TakePlain();
        return runs;

        void TakePlain()
        {
            if (plain.Length > 0)
            {
                runs.Add(new MeetingSummaryRun(plain.ToString(), IsBold: false));
                plain.Clear();
            }
        }
    }

    private static int CodeSpanEnd(string line, int index)
    {
        if (line[index] != '`')
        {
            return -1;
        }

        var close = line.IndexOf('`', index + 1);
        return close < 0 ? -1 : close + 1;
    }

    private static bool IsBoldMark(string line, int index) =>
        index + 1 < line.Length && line[index] == '*' && line[index + 1] == '*';

    private static int FindBoldClose(string line, int from)
    {
        if (from >= line.Length || char.IsWhiteSpace(line[from]))
        {
            return -1;
        }

        var index = from;
        while (index < line.Length)
        {
            if (CodeSpanEnd(line, index) is var codeEnd and >= 0)
            {
                index = codeEnd;
                continue;
            }

            if (IsBoldMark(line, index))
            {
                // In "***", the last two stars close the pair.
                while (index + 2 < line.Length && line[index + 2] == '*')
                {
                    index++;
                }

                if (index > from && !char.IsWhiteSpace(line[index - 1]))
                {
                    return index;
                }

                index += 2;
                continue;
            }

            index++;
        }

        return -1;
    }

    /// <summary>More Hebrew, Arabic and other right-to-left letters than others.</summary>
    private static bool ReadsRightToLeft(string text)
    {
        var right = 0;
        var left = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
            {
                continue;
            }

            if (rune.Value is (>= 0x0590 and <= 0x08FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFF)
                or (>= 0x10800 and <= 0x10FFF) or (>= 0x1E800 and <= 0x1EFFF))
            {
                right++;
            }
            else
            {
                left++;
            }
        }

        return right > left;
    }
}
