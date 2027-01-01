using System.Globalization;
using System.Text;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>A note as an Obsidian Markdown file: its text, its file name, and our id in it.</summary>
internal static class ObsidianNoteText
{
    private const string IdKey = "enviousmeet-id:";
    private const int MaximumNameBytes = 120;

    /// <summary>The whole file: properties, title, people, then the note.</summary>
    public static string Text(MeetingNote note, Guid id)
    {
        var links = note.People.Select(Link).OfType<string>().ToList();
        var front = new StringBuilder("---\ndate: ").Append(Day(note.Date));
        if (links.Count > 0)
        {
            front.Append("\npeople:");
            foreach (var link in links)
            {
                front.Append("\n  - ").Append(Quoted(link));
            }
        }

        front.Append('\n').Append(IdKey).Append(' ').Append(id.ToString("D")).Append("\n---");
        var sections = new List<string> { front.ToString(), "# " + Plain(note.Title) };
        if (links.Count > 0)
        {
            sections.Add(Loc.Format("People: {0}", string.Join(", ", links)));
        }

        var body = new StringBuilder();
        NoteBlock? previous = null;
        foreach (var block in note.Blocks)
        {
            if (previous is not null)
            {
                body.Append(previous.IsItem && block.IsItem ? "\n" : "\n\n");
            }

            body.Append(Render(block));
            previous = block;
        }

        sections.Add(body.ToString());
        return string.Join("\n\n", sections) + "\n";
    }

    /// <summary>"2026-12-23 Pricing review", without an extension. Never empty.</summary>
    public static string FileName(MeetingNote note)
    {
        var kept = new StringBuilder();
        foreach (var rune in note.Title.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                kept.Append(' ');
            }
            else if (!Rune.IsControl(rune) && !(rune.IsBmp && "[]#^|\\/:*?\"<>".Contains((char)rune.Value)))
            {
                kept.Append(rune.ToString());
            }
        }

        var name = new StringBuilder(Day(note.Date));
        var bytes = Encoding.UTF8.GetByteCount(name.ToString());
        // A character made of several code points, such as a flag, is kept or left out whole.
        var characters = StringInfo.GetTextElementEnumerator(" " + OneLine(kept.ToString()).TrimStart('.', ' '));
        while (characters.MoveNext())
        {
            var character = characters.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(character);
            if (bytes > MaximumNameBytes)
            {
                break;
            }

            name.Append(character);
        }

        return name.ToString().TrimEnd(' ', '.');
    }

    /// <summary>Our id from the properties at the top of the file, and nowhere else.</summary>
    public static Guid? Id(string head)
    {
        var lines = head.TrimStart('\uFEFF').Split('\n');
        if (lines[0].Trim() != "---")
        {
            return null;
        }

        Guid? found = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.Trim() is "---" or "...")
            {
                return found;
            }

            if (line.StartsWith(IdKey, StringComparison.Ordinal) &&
                Guid.TryParse(line[IdKey.Length..].Trim().Trim('"', '\''), out var id))
            {
                found = id;
            }
        }

        return null;
    }

    private static string Day(DateTimeOffset date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Render(NoteBlock block)
    {
        var text = block.IsPlain ? Plain(block.Text) : block.Text;
        var indent = block.IsItem ? new string('\t', block.Level) : string.Empty;
        return block.Kind switch
        {
            NoteBlockKind.Heading => $"{new string('#', block.Level)} {text}",
            NoteBlockKind.Paragraph => text,
            NoteBlockKind.Bullet => $"{indent}- {text}",
            NoteBlockKind.Numbered => $"{indent}{block.Mark} {text}",
            NoteBlockKind.Task => $"{indent}- [{block.Mark}] {text}",
        };
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // One line, with a backslash before what Obsidian would read as a mark.
    private static string Plain(string text)
    {
        var line = OneLine(text);
        var result = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            var isMark = character switch
            {
                '\\' or '*' or '_' or '[' or ']' or '<' or '`' or '|' or '$' => true,
                '#' => i == 0,
                '%' or '=' => (i > 0 && line[i - 1] == character) || (i + 1 < line.Length && line[i + 1] == character),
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

    private static string? Link(string name)
    {
        var kept = OneLine(string.Concat(name.Where(character => !"[]#^|".Contains(character))));
        return kept.Length == 0 ? null : $"[[{kept}]]";
    }

    // A YAML double-quoted string.
    private static string Quoted(string text)
    {
        var result = new StringBuilder("\"");
        foreach (var character in text)
        {
            if (character is '"' or '\\')
            {
                result.Append('\\').Append(character);
            }
            else if (char.IsControl(character) || character is '\u2028' or '\u2029' or '\uFEFF')
            {
                result.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                result.Append(character);
            }
        }

        return result.Append('"').ToString();
    }
}
