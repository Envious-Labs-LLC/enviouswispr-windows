using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// A note as one text box of a OneNote page, and what can be told from a page read back. Ref: #842.
/// </summary>
internal static partial class OneNoteNoteText
{
    /// <summary>The hidden mark on our page, and on our box in it. Both hold the note's id.</summary>
    public const string PageMark = "EnviousMeet";

    public const string BoxMark = "EnviousMeetBox";

    public static readonly XNamespace One = "http://schemas.microsoft.com/office/onenote/2013/onenote";

    private static readonly string[] Styles = ["PageTitle", "h1", "h2", "h3", "p"];
    private const int ParagraphStyle = 4;

    /// <summary>The lines of the box: date, people, then the note's blocks, a deeper item inside the one above.</summary>
    public static XElement Box(MeetingNote note, Guid id, string? objectId = null)
    {
        var lines = new XElement(One + "OEChildren");
        lines.Add(Line(Escaped(note.Date.ToString("D", Loc.Dates)), ParagraphStyle));
        if (note.People.Count > 0)
        {
            lines.Add(Line(Escaped(Loc.Format("People: {0}", string.Join(", ", note.People))), ParagraphStyle));
        }

        // The last item added at each depth, to hang deeper items under.
        var items = new List<XElement>();
        foreach (var block in note.Blocks)
        {
            var style = block.Kind == NoteBlockKind.Heading ? Math.Clamp(block.Level - 1, 1, 3) : ParagraphStyle;
            var parts = block.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var line = Line(
                string.Join("<br />", parts.Select(part => block.IsPlain ? Escaped(part) : Marked(part))), style);
            if (block.Kind == NoteBlockKind.Bullet)
            {
                line.AddFirst(new XElement(One + "List", new XElement(One + "Bullet", new XAttribute("bullet", 2))));
            }
            else if (block.Kind == NoteBlockKind.Numbered)
            {
                line.AddFirst(new XElement(One + "List", new XElement(
                    One + "Number",
                    new XAttribute("numberSequence", 0),
                    new XAttribute("numberFormat", "##."),
                    new XAttribute("text", block.Mark))));
            }
            else if (block.Kind == NoteBlockKind.Task)
            {
                line.AddFirst(new XElement(
                    One + "Tag",
                    new XAttribute("index", 0),
                    new XAttribute("completed", block.Mark.Trim().Length > 0 ? "true" : "false")));
            }

            var depth = block.IsItem ? Math.Min(block.Level, items.Count) : 0;
            if (depth == 0)
            {
                lines.Add(line);
            }
            else
            {
                var parent = items[depth - 1];
                if (parent.Element(One + "OEChildren") is not { } children)
                {
                    parent.Add(children = new XElement(One + "OEChildren"));
                }

                children.Add(line);
            }

            items.RemoveRange(depth, items.Count - depth);
            if (block.IsItem)
            {
                items.Add(line);
            }
        }

        return new XElement(
            One + "Outline",
            objectId is null ? null : new XAttribute("objectID", objectId),
            Mark(BoxMark, id),
            lines);
    }

    /// <summary>What is sent to OneNote: the mark, the title when it is ours to set, and the box.</summary>
    public static string Page(string pageId, Guid id, string? title, XElement box) => new XElement(
        One + "Page",
        new XAttribute(XNamespace.Xmlns + "one", One.NamespaceName),
        new XAttribute("ID", pageId),
        new XElement(
            One + "TagDef",
            new XAttribute("index", 0),
            new XAttribute("type", 0),
            new XAttribute("symbol", 3),
            new XAttribute("name", Loc.T("To Do"))),
        Styles.Select((name, index) => new XElement(
            One + "QuickStyleDef",
            new XAttribute("index", index),
            new XAttribute("name", name),
            new XAttribute("font", "Calibri"),
            new XAttribute("fontSize", index switch { 0 => "20.0", 1 => "16.0", 2 => "14.0", 3 => "12.0", _ => "11.0" }))),
        Mark(PageMark, id),
        title is null
            ? null
            : new XElement(One + "Title", Line(Escaped(title), 0)),
        box).ToString(SaveOptions.DisableFormatting);

    public static bool HasMark(XElement element, string mark, Guid id) => element.Elements(One + "Meta")
        .Any(meta => (string?)meta.Attribute("name") == mark && (string?)meta.Attribute("content") == id.ToString("D"));

    public static XElement? BoxOf(XDocument page, Guid id) =>
        page.Root?.Elements(One + "Outline").FirstOrDefault(outline => HasMark(outline, BoxMark, id));

    /// <summary>The page's title as plain text.</summary>
    public static string TitleOf(XDocument page) =>
        string.Join(' ', page.Root?.Element(One + "Title")?.Descendants(One + "T").Select(text => Plain(text.Value)) ?? []);

    /// <summary>
    /// The words and check boxes of a box, without any formatting: tells whether what we meant to write is there.
    /// </summary>
    public static string WordsHash(XElement box) => Hash(string.Join(
        '\n', box.Descendants()
            .Select(element => element.Name == One + "T" ? Plain(element.Value)
                : element.Name == One + "Tag" ? "done=" + (string?)element.Attribute("completed")
                : string.Empty)
            .Where(line => line.Length > 0)));

    /// <summary>
    /// Everything in a box that replacing it would lose: words, links, formatting, list marks, check boxes, pictures
    /// and tables. Names, times, ids and the spelling language are left out, since OneNote changes them by itself.
    /// </summary>
    public static string BoxHash(XDocument page, XElement box)
    {
        var styles = page.Root!.Elements(One + "QuickStyleDef").ToDictionary(
            style => (string)style.Attribute("index")!, style => (string?)style.Attribute("name") ?? string.Empty);
        var text = new StringBuilder();
        foreach (var element in box.Descendants())
        {
            var name = element.Name.LocalName;
            if (name is "Meta" or "Position" or "Size" or "Indents" or "Indent")
            {
                continue;
            }

            text.Append(element.Ancestors().TakeWhile(parent => parent != box).Count()).Append(' ').Append(name);
            if ((string?)element.Attribute("quickStyleIndex") is { } index)
            {
                text.Append(' ').Append(styles.GetValueOrDefault(index, string.Empty));
            }

            foreach (var kept in new[] { "style", "completed", "bullet", "numberFormat", "numberSequence", "restartNumberingAt" })
            {
                if ((string?)element.Attribute(kept) is { } value)
                {
                    text.Append(' ').Append(kept).Append('=').Append(value);
                }
            }

            if (element.Name == One + "T")
            {
                text.Append(' ').Append(Formatted(element.Value));
            }
            else if (name == "Data")
            {
                text.Append(' ').Append(Hash(element.Value));
            }

            text.Append('\n');
        }

        return Hash(text.ToString());
    }

    private static XElement Mark(string name, Guid id) =>
        new(One + "Meta", new XAttribute("name", name), new XAttribute("content", id.ToString("D")));

    private static XElement Line(string html, int style) =>
        new(One + "OE", new XAttribute("quickStyleIndex", style), new XElement(One + "T", new XCData(html)));

    /// <summary>
    /// The text without what XML cannot hold, since a page with it cannot be written out. A vertical tab, which a line
    /// break pasted from Word can be, becomes a space; other such characters and half a surrogate pair are left out.
    /// </summary>
    public static string Clean(string text)
    {
        var kept = new StringBuilder(text.Length);
        for (var at = 0; at < text.Length; at++)
        {
            if (text[at] == '\v')
            {
                kept.Append(' ');
            }
            else if (XmlConvert.IsXmlChar(text[at]))
            {
                kept.Append(text[at]);
            }
            else if (at + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[at + 1], text[at]))
            {
                kept.Append(text[at]).Append(text[++at]);
            }
        }

        return kept.ToString();
    }

    private static string Escaped(string text) =>
        Clean(text).Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    // The summary writes **bold**; OneNote takes a piece of HTML.
    private static string Marked(string text) =>
        Bold().Replace(Escaped(text), "<span style='font-weight:bold'>$1</span>");

    private static string Plain(string html) => Spaces().Replace(
        WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(html, " "), string.Empty)), " ").Trim();

    private static string Formatted(string html)
    {
        var text = Spaces().Replace(Language().Replace(html, string.Empty), " ");
        // A span left with nothing to say is only OneNote noting the language.
        string before;
        do
        {
            before = text;
            text = BareSpan().Replace(text, "$1");
        }
        while (text != before);
        return text.Trim();
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLower(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.None, 1000)]
    private static partial Regex Bold();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Breaks();

    [GeneratedRegex("<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Spaces();

    [GeneratedRegex("""\s+lang\s*=\s*('[^']*'|"[^"]*"|[^\s>]+)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Language();

    [GeneratedRegex(@"<span\s*>((?:(?!<span).)*?)</span>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex BareSpan();
}
