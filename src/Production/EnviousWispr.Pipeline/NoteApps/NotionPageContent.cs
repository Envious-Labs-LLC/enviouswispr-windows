using System.Text;
using System.Text.Json;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>A page listed inside another one.</summary>
internal sealed record NotionChild(string Id, string Title);

/// <summary>One page as <c>notion-fetch</c> shows it. Ref: #842.</summary>
internal sealed class NotionPageContent
{
    private const string PageTag = "<page url=\"";

    /// <summary>The text of the page and nothing around it, which holds the time of the request.</summary>
    public required string Content { get; init; }

    /// <summary>As Notion wrote it. Null when it cannot be read.</summary>
    public string? Title { get; init; }

    public bool IsInTrash { get; init; }

    /// <summary>Notion left something out.</summary>
    public bool IsCut { get; init; }

    public string Version => NotionNoteText.Hash(Content);

    /// <summary>Null when the reply does not look like a page.</summary>
    public static NotionPageContent? Parse(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("text", out var held) ||
            held.ValueKind != JsonValueKind.String || held.GetString() is not { } text)
        {
            return null;
        }

        var open = text.IndexOf(PageTag, StringComparison.Ordinal);
        var tagEnd = open < 0 ? -1 : text.IndexOf('>', open + PageTag.Length);
        if (tagEnd < 0)
        {
            return null;
        }

        var after = text[tagEnd..];
        var cut = (reply.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True) ||
            (reply.TryGetProperty("unknown_block_count", out var count) && count.ValueKind == JsonValueKind.Number &&
                count.GetDouble() > 0) ||
            (reply.TryGetProperty("unknown_block_ids", out var ids) && ids.ValueKind == JsonValueKind.Array &&
                ids.GetArrayLength() > 0);

        const string Opening = "\n<content>\n";
        var start = after.IndexOf(Opening, StringComparison.Ordinal);
        var end = after.LastIndexOf("\n</content>", StringComparison.Ordinal);
        string content;
        if (start >= 0 && end >= 0)
        {
            // For no text at all, both share one line end.
            content = start + Opening.Length <= end ? after[(start + Opening.Length)..end] : string.Empty;
        }
        else if (cut || after.Contains("<blank-page>", StringComparison.Ordinal))
        {
            content = string.Empty;
        }
        else
        {
            return null;
        }

        return new()
        {
            Content = content,
            Title = TitleIn(after),
            IsInTrash = text[(open + PageTag.Length)..tagEnd].Split(' ').Contains("deleted"),
            IsCut = cut,
        };
    }

    /// <summary>All of our note is there: its last line is our marker.</summary>
    public bool IsWhole(string marker) =>
        !IsCut && Content.Split('\n').LastOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim() == marker;

    /// <summary>One of our notes, also when the person wrote more under our marker.</summary>
    public bool IsNote => Content.Split('\n').Any(line =>
    {
        const string Start = "EnviousMeet ";
        var trimmed = line.Trim();
        return trimmed.Length == Start.Length + 8 && trimmed.StartsWith(Start, StringComparison.Ordinal) &&
            trimmed[Start.Length..].All(character => char.IsAsciiHexDigitUpper(character) || char.IsAsciiDigit(character));
    });

    public bool HoldsPagesOrDatabases =>
        Holds(PageTag) || Holds("<database url=\"");

    /// <summary>The pages in this page, in its order. Null when the list cannot be read to its end.</summary>
    public IReadOnlyList<NotionChild>? Children()
    {
        var result = new List<NotionChild>();
        for (var at = Content.IndexOf(PageTag, StringComparison.Ordinal); at >= 0;
            at = Content.IndexOf(PageTag, at + 1, StringComparison.Ordinal))
        {
            // Text that only looks like a page has a backslash before it.
            if (at > 0 && Content[at - 1] == '\\')
            {
                continue;
            }

            var address = at + PageTag.Length;
            var addressEnd = Content.IndexOf('"', address);
            var tagEnd = addressEnd < 0 ? -1 : Content.IndexOf('>', addressEnd);
            var close = tagEnd < 0 ? -1 : Content.IndexOf("</page>", tagEnd, StringComparison.Ordinal);
            if (close < 0 || Id(Content[address..addressEnd]) is not { } id)
            {
                return null;
            }

            result.Add(new(id, Shown(Content[(tagEnd + 1)..close])));
        }

        return result;
    }

    /// <summary>
    /// Whether Notion shows a title's marks here with its escapes is not known, so both forms count, without
    /// backslashes.
    /// </summary>
    public bool IsTitled(string other)
    {
        static string Plain(string text) => string.Join(
            ' ', text.Replace("\\", string.Empty, StringComparison.Ordinal)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Title is not null && (Plain(Title) == Plain(other) || Plain(Shown(Title)) == Plain(other));
    }

    /// <summary>
    /// Only the letters and numbers of a title, because Notion may write its marks in another way. A note is taken
    /// by its marker alone.
    /// </summary>
    public static string Comparable(string title) =>
        string.Concat(title.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    /// <summary>The page id in an id or an address, always written as Notion writes it. Null: there is none.</summary>
    public static string? Id(string text)
    {
        var end = text.IndexOfAny(['?', '#']);
        var path = (end < 0 ? text : text[..end]).Replace("-", string.Empty, StringComparison.Ordinal);
        if (path.Length < 32 || path[^32..] is var digits && !digits.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        var hex = path[^32..].ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private bool Holds(string tag)
    {
        for (var at = Content.IndexOf(tag, StringComparison.Ordinal); at >= 0;
            at = Content.IndexOf(tag, at + 1, StringComparison.Ordinal))
        {
            if (at == 0 || Content[at - 1] != '\\')
            {
                return true;
            }
        }

        return false;
    }

    // The properties stand before the text of the page, so the person's text cannot be taken for them.
    private static string? TitleIn(string page)
    {
        const string Opening = "\n<properties>\n";
        var open = page.IndexOf(Opening, StringComparison.Ordinal);
        var close = open < 0 ? -1 : page.IndexOf("\n</properties>", open + Opening.Length, StringComparison.Ordinal);
        var content = page.IndexOf("\n<content>\n", StringComparison.Ordinal);
        if (close < 0 || (content >= 0 && open > content))
        {
            return null;
        }

        try
        {
            using var properties = JsonDocument.Parse(page[(open + Opening.Length)..close]);
            return properties.RootElement.ValueKind == JsonValueKind.Object &&
                properties.RootElement.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
                    ? title.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A title as the person sees it, without Notion's escapes. After a backslash, "&amp;" is text.
    private static string Shown(string markdown)
    {
        var result = new StringBuilder(markdown.Length);
        for (var at = 0; at < markdown.Length; at++)
        {
            var character = markdown[at];
            if (character == '\\' && at + 1 < markdown.Length)
            {
                result.Append(markdown[++at]);
                continue;
            }

            if (character == '&')
            {
                var rest = markdown.AsSpan(at);
                var (length, mark) = rest.StartsWith("&lt;") ? (4, '<')
                    : rest.StartsWith("&gt;") ? (4, '>')
                    : rest.StartsWith("&quot;") ? (6, '"')
                    : rest.StartsWith("&amp;") ? (5, '&')
                    : (0, character);
                if (length > 0)
                {
                    result.Append(mark);
                    at += length - 1;
                    continue;
                }
            }

            result.Append(character);
        }

        return string.Join(' ', result.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
