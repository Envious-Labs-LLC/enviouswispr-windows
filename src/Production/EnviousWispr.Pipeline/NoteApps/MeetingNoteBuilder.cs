using System.Security.Cryptography;
using System.Text.Json;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Pipeline.Meetings;

namespace EnviousWispr.Pipeline.NoteApps;

internal enum NoteBlockKind
{
    Heading,
    Paragraph,
    Bullet,
    Numbered,
    Task,
}

/// <param name="Text">Markdown as the summary or the person wrote it, unless <paramref name="IsPlain"/>.</param>
/// <param name="Level">A heading's level, or how deep a list item sits (0 is the outermost).</param>
/// <param name="Mark">A numbered item's number with its "." or ")", or what is in a task's box.</param>
/// <param name="IsPlain">Text to show exactly as it is, so an app escapes its marks.</param>
internal sealed record NoteBlock(NoteBlockKind Kind, string Text, int Level = 0, string Mark = "", bool IsPlain = false)
{
    public bool IsItem => Kind is NoteBlockKind.Bullet or NoteBlockKind.Numbered or NoteBlockKind.Task;
}

/// <summary>The note itself, the same for every notes app.</summary>
/// <param name="Date">The meeting's start, in this PC's time.</param>
internal sealed record MeetingNote(string Title, DateTimeOffset Date, IReadOnlyList<string> People, IReadOnlyList<NoteBlock> Blocks);

/// <summary>What a note is made from: the chosen parts of a meeting, as its page and its export have them.</summary>
internal sealed record MeetingNoteSource(
    string Title,
    DateTimeOffset CreatedAtUtc,
    NoteParts Parts,
    IReadOnlyList<string> People,
    string? Summary,
    string? OwnNotes,
    IReadOnlyList<string> Transcript)
{
    // The note is written in the app's language; Transcript and Title stay as they were, so that a change of language
    // is not a change of the meeting.
    private IReadOnlyList<string>? ShownTranscript { get; init; }

    private string? ShownTitle { get; init; }

    private bool IsUntitled { get; init; }

    private const string Decisions = "decisions";
    private const string ActionItems = "action items";

    public bool HasContent => Summary is not null || OwnNotes is not null || Transcript.Count > 0;

    public static MeetingNoteSource From(MeetingRecord record, string? notes, string summary, NoteParts parts)
    {
        IReadOnlyList<string> transcript = [];
        IReadOnlyList<string>? shownTranscript = null;
        if (parts.Transcript && record.State != MeetingLifecycleState.Failed)
        {
            if (record.Turns.Count > 0)
            {
                transcript = Lines(record, shown: false);
                shownTranscript = Lines(record, shown: true);
            }
            else if (!string.IsNullOrWhiteSpace(record.TranscriptText) &&
                !MeetingRecord.IsFailedTranscriptText(record.TranscriptText))
            {
                transcript = [record.TranscriptText.Trim()];
            }
        }

        return new(
            string.IsNullOrWhiteSpace(record.Title) ? MeetingRecord.UntitledHistoryName : record.Title.Trim(),
            record.CreatedAtUtc,
            parts,
            [.. (record.CallParties ?? []).Select(party => party.Name?.Trim()).OfType<string>()
                .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal)],
            parts.Summary && !string.IsNullOrWhiteSpace(summary) ? summary : null,
            parts.OwnNotes && !string.IsNullOrWhiteSpace(notes) ? notes : null,
            transcript)
        {
            ShownTranscript = shownTranscript,
            ShownTitle = MeetingShownText.Title(record)?.Trim(),
            IsUntitled = string.IsNullOrWhiteSpace(record.Title),
        };
    }

    private static IReadOnlyList<string> Lines(MeetingRecord record, bool shown) =>
        [.. MeetingTextUtilities.ComposeTranscriptBlocks(record.Turns, record.SpeakerNames, shown)
            .Select(block => $"{block.Clock} {block.Speaker}: {block.Text}")];

    /// <summary>Of what the note is made from, not how it is written: it changes only when the meeting does.</summary>
    public string Hash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object?[]
    {
        Parts.Summary, Parts.OwnNotes, Parts.Transcript, Title, CreatedAtUtc.UtcTicks, People, Summary, OwnNotes, Transcript,
    })));

    /// <summary>Null when no chosen part has text.</summary>
    public MeetingNote? Note()
    {
        if (!HasContent)
        {
            return null;
        }

        var blocks = new List<NoteBlock>();
        if (Summary is not null)
        {
            blocks.AddRange(DecisionsAndActionsFirst(Parse(Summary)));
        }

        if (OwnNotes is not null)
        {
            blocks.Add(new(NoteBlockKind.Heading, Loc.T("My notes"), Level: 2, IsPlain: true));
            blocks.AddRange(Parse(OwnNotes));
        }

        if (Transcript.Count > 0)
        {
            blocks.Add(new(NoteBlockKind.Heading, Loc.T("Transcript"), Level: 2, IsPlain: true));
            blocks.AddRange((ShownTranscript ?? Transcript.Select(MeetingShownText.Sentence).ToArray()).Select(line => new NoteBlock(NoteBlockKind.Paragraph, line, IsPlain: true)));
        }

        return new(IsUntitled ? Loc.T("Untitled meeting") : ShownTitle ?? Title, CreatedAtUtc.ToLocalTime(), People, blocks);
    }

    // Only a summary with exactly one heading of each is reordered; anything else stays as it was written.
    private static List<NoteBlock> DecisionsAndActionsFirst(List<NoteBlock> blocks)
    {
        (int Start, int End)? Section(string title)
        {
            var starts = Enumerable.Range(0, blocks.Count)
                .Where(i => blocks[i].Kind == NoteBlockKind.Heading &&
                    blocks[i].Text.Equals(title, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (starts.Count != 1)
            {
                return null;
            }

            var level = blocks[starts[0]].Level;
            var end = blocks.FindIndex(starts[0] + 1, block => block.Kind == NoteBlockKind.Heading && block.Level <= level);
            return (starts[0], end < 0 ? blocks.Count : end);
        }

        if (Section(Decisions) is not { } decisions || Section(ActionItems) is not { } actions ||
            (decisions.Start < actions.End && actions.Start < decisions.End))
        {
            return blocks;
        }

        // Text before the first heading stays first, or it would read as part of a moved section.
        var opening = blocks.FindIndex(block => block.Kind == NoteBlockKind.Heading);
        List<NoteBlock> Range((int Start, int End) section) => blocks.GetRange(section.Start, section.End - section.Start);
        var rest = blocks.Where((_, i) => i >= opening &&
            !(i >= decisions.Start && i < decisions.End) && !(i >= actions.Start && i < actions.End));
        return [.. blocks.Take(opening), .. Range(decisions), .. Range(actions), .. rest];
    }

    // Line by line. A line that is nothing else is part of a paragraph, so no text is dropped or reworded.
    private static List<NoteBlock> Parse(string markdown)
    {
        var blocks = new List<NoteBlock>();
        var paragraph = new List<string>();
        var indents = new List<int>();
        int? actionLevel = null;
        string? fence = null;

        void Flush()
        {
            if (paragraph.Count > 0)
            {
                blocks.Add(new(NoteBlockKind.Paragraph, string.Join('\n', paragraph)));
                paragraph.Clear();
            }
        }

        int Depth(int indent)
        {
            while (indents.Count > 0 && indents[^1] > indent)
            {
                indents.RemoveAt(indents.Count - 1);
            }

            if (indents.Count == 0 || indents[^1] < indent)
            {
                indents.Add(indent);
            }

            return indents.Count - 1;
        }

        foreach (var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var content = line.TrimStart();
            var indent = line[..^content.Length].Sum(character => character == '\t' ? 4 : 1);
            if (fence is not null)
            {
                // Code is kept line for line, blank lines and all.
                paragraph.Add(line);
                if (content.StartsWith(fence, StringComparison.Ordinal))
                {
                    fence = null;
                    Flush();
                }
            }
            else if (content.StartsWith("```", StringComparison.Ordinal) || content.StartsWith("~~~", StringComparison.Ordinal))
            {
                Flush();
                fence = content[..3];
                paragraph.Add(line);
            }
            else if (content.Length == 0)
            {
                Flush();
            }
            else if (HeadingOf(content) is { } heading)
            {
                Flush();
                indents.Clear();
                if (heading.Text.Equals(ActionItems, StringComparison.OrdinalIgnoreCase))
                {
                    actionLevel = heading.Level;
                }
                else if (heading.Level <= actionLevel)
                {
                    actionLevel = null;
                }

                blocks.Add(heading);
            }
            else if (BulletOf(content) is { } bullet)
            {
                Flush();
                blocks.Add(bullet.Kind == NoteBlockKind.Bullet && actionLevel is not null
                    ? bullet with { Kind = NoteBlockKind.Task, Mark = " ", Level = Depth(indent) }
                    : bullet with { Level = Depth(indent) });
            }
            else if (NumberedOf(content) is { } numbered)
            {
                Flush();
                blocks.Add(numbered with { Level = Depth(indent) });
            }
            else
            {
                if (indent == 0)
                {
                    indents.Clear();
                }

                paragraph.Add(line);
            }
        }

        Flush();
        return blocks;
    }

    private static NoteBlock? HeadingOf(string content)
    {
        var level = content.Length - content.TrimStart('#').Length;
        if (level is < 1 or > 6 || level >= content.Length || !char.IsWhiteSpace(content[level]))
        {
            return null;
        }

        var title = content[level..].Trim();
        return title.Length == 0 ? null : new(NoteBlockKind.Heading, title, level);
    }

    private static NoteBlock? BulletOf(string content)
    {
        if (content.Length < 2 || content[0] is not ('-' or '*' or '+') || !char.IsWhiteSpace(content[1]) ||
            content.All(character => character == content[0] || char.IsWhiteSpace(character)))
        {
            // "* * *" is a divider, not a list.
            return null;
        }

        var rest = content[1..].TrimStart();
        if (rest.Length >= 3 && rest[0] == '[' && rest[2] == ']' && rest[1] is ' ' or 'x' or 'X' &&
            (rest.Length == 3 || char.IsWhiteSpace(rest[3])))
        {
            var text = rest[3..].TrimStart();
            return text.Length == 0 ? null : new(NoteBlockKind.Task, text, Mark: rest[1..2]);
        }

        return new(NoteBlockKind.Bullet, rest);
    }

    private static NoteBlock? NumberedOf(string content)
    {
        var digits = 0;
        while (digits < content.Length && char.IsAsciiDigit(content[digits]))
        {
            digits++;
        }

        if (digits is < 1 or > 9 || digits + 1 >= content.Length || content[digits] is not ('.' or ')') ||
            !char.IsWhiteSpace(content[digits + 1]))
        {
            return null;
        }

        var text = content[(digits + 1)..].TrimStart();
        return text.Length == 0 ? null : new(NoteBlockKind.Numbered, text, Mark: content[..(digits + 1)]);
    }
}
