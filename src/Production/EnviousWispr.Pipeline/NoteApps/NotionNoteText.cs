using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>A note as Notion Markdown. The title is the page's own, so the text does not repeat it. Ref: #842.</summary>
internal static class NotionNoteText
{
    /// <summary>The note's last line: a page that ends with it is whole.</summary>
    public static string Marker(Guid id) => "EnviousMeet " + id.ToString("N")[..8].ToUpperInvariant();

    /// <summary>Date, people, the note, then our marker.</summary>
    public static string Text(MeetingNote note, Guid id)
    {
        var sections = new List<string> { Escaped(note.Date.ToString("D", Loc.Dates)) };
        var names = note.People.Select(Escaped).Where(name => name.Length > 0).ToList();
        if (names.Count > 0)
        {
            sections.Add(Loc.Format("People: {0}", string.Join(", ", names)));
        }

        var body = new Body();
        foreach (var block in note.Blocks)
        {
            body.Add(block);
        }

        body.CloseCode();
        if (body.Text.Length > 0)
        {
            sections.Add(body.Text.ToString());
        }

        sections.Add(Marker(id));
        return string.Join("\n\n", sections);
    }

    /// <summary>
    /// A hash of the words alone: the same for the text we send and for the way Notion writes it back, with its
    /// own escapes, entities and line ends.
    /// </summary>
    public static string Fingerprint(string markdown)
    {
        var text = markdown.Replace("&lt;", "<", StringComparison.Ordinal).Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal);
        return Hash(string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant());
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Text to show exactly as it is, on one line: a backslash goes before what Notion would read as a mark.
    /// </summary>
    public static string Escaped(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits]))
        {
            digits++;
        }

        // "&amp;" or ":smile:": a word after this character that ends with `end`.
        bool IsName(int index, char end)
        {
            var at = index + 1;
            var named = false;
            while (at < line.Length && (char.IsAsciiLetterOrDigit(line[at]) || line[at] is '_' or '+' or '#' or '-'))
            {
                named |= line[at] == '#' || char.IsAsciiLetter(line[at]);
                at++;
            }

            return named && at < line.Length && line[at] == end;
        }

        var result = new StringBuilder(line.Length);
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            var isMark = character switch
            {
                '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '#' or '~' or '$' or '|' => true,
                '-' or '+' => index == 0,
                '.' or ')' => index > 0 && index == digits,
                '&' => IsName(index, ';'),
                ':' => IsName(index, ':'),
                _ => false,
            };
            if (isMark)
            {
                result.Append('\\');
            }

            result.Append(character);
        }

        return result.ToString();
    }

    private sealed class Body
    {
        // The line that closes a code block which is still open.
        private string? _fence;

        // The level of the list item before this block; null after anything else.
        private int? _itemDepth;

        public StringBuilder Text { get; } = new();

        public void Add(NoteBlock block)
        {
            if (block.Kind == NoteBlockKind.Paragraph && !block.IsPlain)
            {
                Append(string.Empty, Paragraph(block.Text), depth: null);
                return;
            }

            var mark = block.Kind switch
            {
                // Notion has four heading sizes.
                NoteBlockKind.Heading => new string('#', Math.Clamp(block.Level, 1, 4)) + " ",
                NoteBlockKind.Bullet => "- ",
                NoteBlockKind.Numbered => block.Mark + " ",
                NoteBlockKind.Task => block.Mark is "x" or "X" ? "- [x] " : "- [ ] ",
                _ => string.Empty,
            };
            var isCode = _fence is not null && !block.IsPlain;
            if (block.IsPlain)
            {
                CloseCode();
            }

            Append(
                mark,
                block.IsPlain ? Escaped(block.Text) : isCode ? block.Text : Inline(block.Text, isLayout: true),
                block.IsItem ? block.Level : null);
        }

        /// <summary>An open code block would swallow everything after it, our marker included.</summary>
        public void CloseCode()
        {
            if (_fence is { } closing)
            {
                Text.Append('\n').Append(closing);
                _fence = null;
            }
        }

        private void Append(string mark, string rendered, int? depth)
        {
            // A list that starts deep, or skips a level, would read as code.
            int? level = depth is { } wanted ? Math.Min(Math.Max(wanted, 0), (_itemDepth ?? -1) + 1) : null;
            if (Text.Length > 0)
            {
                Text.Append(_itemDepth is not null && level is not null ? "\n" : "\n\n");
            }

            Text.Append('\t', level ?? 0).Append(mark).Append(rendered);
            _itemDepth = level;
        }

        private string Paragraph(string markdown)
        {
            var result = new List<string>();
            var prose = new List<string>();
            void EndProse()
            {
                if (prose.Count > 0)
                {
                    result.Add(Inline(string.Join('\n', prose), isLayout: prose.Any(IsTableOrRule)));
                    prose.Clear();
                }
            }

            foreach (var line in markdown.Split('\n'))
            {
                if (_fence is { } closing)
                {
                    result.Add(line);
                    var content = line.Trim();
                    if (content.Length >= closing.Length && content.All(character => character == closing[0]))
                    {
                        _fence = null;
                    }
                }
                else if (FenceOf(line) is { } opened)
                {
                    EndProse();
                    result.Add(line);
                    _fence = opened;
                }
                else
                {
                    prose.Add(line);
                }
            }

            EndProse();
            return string.Join('\n', result);
        }
    }

    // The three or more backticks or tildes that open a code block, which also close it.
    private static string? FenceOf(string line)
    {
        var content = line.TrimStart(' ');
        if (line.Length - content.Length >= 4 || content.Length == 0 || content[0] is not ('`' or '~'))
        {
            return null;
        }

        var mark = content[0];
        var run = content.Length - content.TrimStart(mark).Length;
        return run >= 3 && (mark == '~' || !content[run..].Contains('`', StringComparison.Ordinal))
            ? new string(mark, run)
            : null;
    }

    // A row of a table, or a line such as "---": such lines mean something only as they stand.
    private static bool IsTableOrRule(string line)
    {
        var content = line.Trim();
        return content.StartsWith('|') || (content.Length > 1 && content.All(character => "-=:| ".Contains(character)));
    }

    // Keeps the writer's marks and escapes what only Notion reads: tags, "$" as mathematics and "[^" as a
    // citation. Code stays as it is. Unless the lines are a layout, each keeps its end.
    private static string Inline(string markdown, bool isLayout)
    {
        var result = new StringBuilder(markdown.Length);
        for (var index = 0; index < markdown.Length;)
        {
            var taken = 1;
            switch (markdown[index])
            {
                case '\\':
                    taken = Math.Min(2, markdown.Length - index);
                    break;
                case '`':
                    taken = CodeLength(markdown, index);
                    break;
                case '\n' when !isLayout:
                case '<' or '$':
                case '[' when index + 1 < markdown.Length && markdown[index + 1] == '^':
                    result.Append('\\');
                    break;
            }

            result.Append(markdown, index, taken);
            index += taken;
        }

        return result.ToString();
    }

    // The length of the code that starts here, or of its backticks when nothing closes them.
    private static int CodeLength(string text, int start)
    {
        int Run(int at)
        {
            var end = at;
            while (end < text.Length && text[end] == '`')
            {
                end++;
            }

            return end - at;
        }

        var ticks = Run(start);
        var next = text.IndexOf('`', start + ticks);
        while (next >= 0)
        {
            var run = Run(next);
            if (run == ticks)
            {
                return next + run - start;
            }

            next = text.IndexOf('`', next + run);
        }

        return ticks;
    }
}
