using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Pipeline.Meetings;

/// <summary>
/// A summary answer split into its optional "Title:" and "Subtitle:" lines and the summary itself, as the macOS
/// app splits it. A matched line is taken off whether its words can be used or not, so the label is never saved
/// in the summary; an answer that starts with neither stays whole. Ref: #907.
/// </summary>
public readonly record struct MeetingSummaryAnswer(string? Title, string? Subtitle, string Summary)
{
    public const int MaxTitleLength = 80;

    /// <summary>A longer line is dropped, not cut.</summary>
    public const int MaxSubtitleLength = 240;

    private static readonly string[] TitlePrefixes =
        ["meeting title:", "title:", "meeting title - ", "title - "];

    private static readonly string[] SubtitlePrefixes =
    [
        "meeting subtitle:", "subtitle:", "meeting subheader:", "subheader:", "sub-header:",
        "meeting subtitle - ", "subtitle - ", "meeting subheader - ", "subheader - ",
    ];

    private static readonly (string Open, string Close)[] Wrappers =
    [
        ("\"", "\""),
        ("“", "”"),
        ("„", "“"),
        ("«", "»"),
        ("'", "'"),
        ("**", "**"),
        ("__", "__"),
    ];

    private static readonly string[] BoldMarks = ["**", "__"];

    public static MeetingSummaryAnswer Parse(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var lines = answer.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
        string? title = null;
        string? subtitle = null;
        var seenTitle = false;
        var seenSubtitle = false;
        var index = 0;
        while (index < lines.Count && !(seenTitle && seenSubtitle))
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
                continue;
            }

            if (HeaderLine(lines[index]) is not { } header || (header.IsTitle ? seenTitle : seenSubtitle))
            {
                break;
            }

            if (header.IsTitle)
            {
                seenTitle = true;
                // Models name a call after the other side's transcript label ("Call with Call audio").
                title = header.Value?.Contains(
                    MeetingTrackKind.System.SpeakerLabel(), StringComparison.OrdinalIgnoreCase) == true
                    ? null
                    : header.Value;
            }
            else
            {
                seenSubtitle = true;
                subtitle = header.Value;
            }

            lines.RemoveAt(index);
        }

        return new(title, subtitle, string.Join('\n', lines).Trim());
    }

    // A model may head, bullet or bold the line ("# Title: ...", "**Subtitle:** ..."): only those outer marks go,
    // never characters of the words themselves ("C#", "*nix").
    private static (bool IsTitle, string? Value)? HeaderLine(string raw)
    {
        var line = raw.Trim().TrimStart('#').Trim();
        if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
        {
            line = line[2..].Trim();
        }

        foreach (var mark in BoldMarks)
        {
            // One pair around the whole line; "**Title:** **Launch**" is two.
            if (line.Length > 4 && line.StartsWith(mark, StringComparison.Ordinal) &&
                line.EndsWith(mark, StringComparison.Ordinal) && Count(line, mark) == 2)
            {
                line = line[2..^2].Trim();
            }
        }

        if (BoldMarks.Any(mark => line.StartsWith(mark, StringComparison.Ordinal)))
        {
            line = line[2..].Trim();
        }

        var isTitle = true;
        var prefix = Array.Find(TitlePrefixes, p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (prefix is null)
        {
            isTitle = false;
            prefix = Array.Find(SubtitlePrefixes, p => line.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        if (prefix is null)
        {
            return null;
        }

        var value = line[prefix.Length..].Trim();
        // A bolded label or line leaves a mark with no partner ("**Subtitle:** ...").
        foreach (var mark in BoldMarks)
        {
            if (Count(value, mark) % 2 == 1)
            {
                value = value.StartsWith(mark, StringComparison.Ordinal) ? value[mark.Length..].Trim()
                    : value.EndsWith(mark, StringComparison.Ordinal) ? value[..^mark.Length].Trim()
                    : value;
            }
        }

        foreach (var (open, close) in Wrappers)
        {
            if (value.Length > open.Length + close.Length &&
                value.StartsWith(open, StringComparison.Ordinal) &&
                value.EndsWith(close, StringComparison.Ordinal) &&
                !(BoldMarks.Contains(open) && Count(value, open) > 2))
            {
                value = value[open.Length..^close.Length].Trim();
            }
        }

        // A name ends without a full stop; a sentence keeps its own.
        while (value.EndsWith(':') || (isTitle && value.EndsWith('.')))
        {
            value = value[..^1].Trim();
        }

        var limit = isTitle ? MaxTitleLength : MaxSubtitleLength;
        return (isTitle, value.Length > 0 && value.Length <= limit ? value : null);
    }

    private static int Count(string text, string mark) => text.Split(mark).Length - 1;
}
