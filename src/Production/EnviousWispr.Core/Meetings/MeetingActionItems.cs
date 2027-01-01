using System.Text;

namespace EnviousWispr.Core.Meetings;

/// <summary>A bullet line's words, where its box is or would go, and what is in the box. No box is a null mark.</summary>
public readonly record struct MeetingBullet(string Text, int At, char? Mark);

/// <summary>Whether the lines being read are under an "Action items" heading.</summary>
public struct MeetingActionSection
{
    private int? _level;

    public readonly bool IsInside => _level is not null;

    public void Read(int level, string title)
    {
        if (title.Equals(MeetingActionItems.Heading, StringComparison.OrdinalIgnoreCase))
        {
            _level = level;
        }
        else if (level <= _level)
        {
            _level = null;
        }
    }
}

/// <summary>
/// Which lines of a summary or of notes are action items, and how one is ticked (#911): a bullet with "[ ]" or "[x]",
/// and a plain bullet under an "Action items" heading. The meeting page and the notes apps both read this.
/// </summary>
public static class MeetingActionItems
{
    public const string Heading = "Action items";

    /// <summary>The heading a line holds, its leading space already gone, or null.</summary>
    public static (int Level, string Title)? HeadingOf(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var level = content.Length - content.TrimStart('#').Length;
        if (level is < 1 or > 6 || level >= content.Length || !char.IsWhiteSpace(content[level]))
        {
            return null;
        }

        var title = content[level..].Trim();
        return title.Length == 0 ? null : (level, title);
    }

    /// <summary>The bullet a line holds, its leading and trailing space already gone, or null.</summary>
    public static MeetingBullet? BulletOf(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length < 2 || content[0] is not ('-' or '*' or '+') || !char.IsWhiteSpace(content[1]) ||
            content.All(character => character == content[0] || char.IsWhiteSpace(character)))
        {
            // "* * *" is a divider, not a list.
            return null;
        }

        var rest = content[1..].TrimStart();
        var at = content.Length - rest.Length;
        if (rest.Length >= 3 && rest[0] == '[' && rest[2] == ']' && rest[1] is ' ' or 'x' or 'X' &&
            (rest.Length == 3 || char.IsWhiteSpace(rest[3])))
        {
            var text = rest[3..].TrimStart();
            return text.Length == 0 ? null : new(text, at, rest[1]);
        }

        return new(rest, at, null);
    }

    /// <summary>
    /// The text with the bullet on this line ticked or unticked, and every other character as it was: the mark is
    /// changed, or put in where the line had none. Null when the line holds no bullet.
    /// </summary>
    public static string? Set(string text, int line, bool done)
    {
        ArgumentNullException.ThrowIfNull(text);
        var index = 0;
        foreach (var written in text.AsSpan().EnumerateLines())
        {
            if (index++ != line)
            {
                continue;
            }

            var content = written.TrimStart();
            if (BulletOf(content.TrimEnd().ToString()) is not { } bullet ||
                !text.AsSpan().Overlaps(content, out var start))
            {
                return null;
            }

            var at = start + bullet.At;
            if (bullet.Mark is not { } mark)
            {
                return done ? text.Insert(at, "[x] ") : text;
            }

            return done == (mark != ' ') ? text : string.Concat(text.AsSpan(0, at + 1), done ? "x" : " ", text.AsSpan(at + 2));
        }

        return null;
    }

    /// <summary>The text with every task mark taken out, so that ticking does not make it another summary.</summary>
    public static string WithoutMarks(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var kept = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var written in text.AsSpan().EnumerateLines())
        {
            var content = written.TrimStart();
            var trimmed = content.TrimEnd().ToString();
            if (BulletOf(trimmed) is { Mark: not null } bullet && text.AsSpan().Overlaps(content, out var start))
            {
                kept.Append(text, copied, start + bullet.At - copied);
                copied = start + trimmed.Length - bullet.Text.Length;
            }
        }

        return kept.Append(text, copied, text.Length - copied).ToString();
    }
}
