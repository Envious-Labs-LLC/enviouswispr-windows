using System.Xml;
using System.Xml.Linq;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>The sections of the notebooks open in OneNote, or why they could not be read.</summary>
public sealed record OneNoteSections(IReadOnlyList<OneNoteSection>? Sections, NoteSendReason? Problem = null);

/// <summary>
/// OneNote: what the person set up, the sections of the open notebooks, and every read and write of a note's page,
/// through the OneNote program on this PC. Ref: #842.
/// </summary>
/// <remarks>
/// When a note is written, and what is recorded, is decided by <see cref="NoteSendService"/>. A page carries a hidden
/// mark with the note's id, and OneNote's own link to it is the note's address; both must agree before it is written
/// to. Only the text box we made is ever replaced, and only a page with nothing but that box on it is removed, into the
/// notebook's own recycle bin. Nothing is logged.
/// </remarks>
public sealed class OneNoteDestination : INoteDestination
{
    // What a page can have that is no content of the person's. Anything else on it keeps it from being removed.
    private static readonly string[] NoContent =
        ["TagDef", "QuickStyleDef", "Meta", "MediaPlaylist", "MeetingInfo", "PageSettings", "Title"];

    private readonly OneNoteSetupStore _setup;
    private readonly OneNoteLane _lane;
    private readonly Func<bool> _installed;
    private readonly TimeProvider _time;

    // What our box held when the person was asked about it, by note id.
    private readonly Dictionary<Guid, string> _asked = [];

    /// <param name="dataDirectory">Where the app keeps its files; the setup file lives here.</param>
    public OneNoteDestination(string dataDirectory)
        : this(dataDirectory, Program(), TimeProvider.System)
    {
    }

    internal OneNoteDestination(
        string dataDirectory, (Func<IOneNoteApp> Create, Func<bool> Installed) program, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _setup = new(dataDirectory);
        _lane = new(program.Create, time);
        _installed = program.Installed;
        _time = time;
    }

    private static (Func<IOneNoteApp> Create, Func<bool> Installed) Program()
    {
#if DEBUG
        if (OneNoteUatNotebook.Resolve(Environment.GetEnvironmentVariable) is { } folder)
        {
            return folder == OneNoteUatNotebook.NotInstalled
                ? (() => throw new InvalidOperationException("OneNote is off for this run."), () => false)
                : (() => new TestNotebookOneNoteApp(WindowsOneNoteApp.Create(), folder), () => true);
        }
#endif
        return (WindowsOneNoteApp.Create, () => WindowsOneNoteApp.IsInstalled);
    }

    /// <summary>Read without starting OneNote.</summary>
    public bool IsInstalled => _installed();

    public OneNoteSetupRead ReadSetup() => _setup.Read();

    /// <summary>Starts OneNote if it is not running.</summary>
    public async Task<OneNoteSections> ListSectionsAsync(CancellationToken cancellationToken = default)
    {
        if (!_installed())
        {
            return new(null, NoteSendReason.AppMissing);
        }

        try
        {
            return new(await _lane.RunAsync(app => Sections(Parse(app.Hierarchy(string.Empty, OneNoteScope.Sections))))
                .WaitAsync(OneNoteLane.Limit, _time, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return new(null, OneNoteErrors.Of(exception).Reason);
        }
    }

    /// <summary>
    /// Turns OneNote on with this section and these parts. While it stays on it keeps the time it was turned on. False
    /// when it was not saved.
    /// </summary>
    public bool SaveOneNote(OneNoteSection section, NoteParts parts)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(parts);
        return _setup.Save(new(
            true, parts, section.NotebookPath, section.NotebookName, section.SectionPath, section.SectionName,
            _setup.Read().Setup is { IsOn: true } on ? on.OnSince : _time.GetUtcNow()));
    }

    /// <summary>A section as the place for one client or one note.</summary>
    public static NoteClientPlace PlaceOf(OneNoteSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return new(
            NoteApp.OneNote, section.NotebookPath, section.NotebookName, section.SectionPath, section.SectionName);
    }

    /// <summary>False when it was not saved.</summary>
    public bool TurnOffOneNote() =>
        _setup.Read().Setup is not { } current || _setup.Save(current with { IsOn = false });

    /// <summary>Brings the sent note's page up in OneNote.</summary>
    internal async Task<NoteSendResult> ShowAsync(SentNote sent)
    {
        var folder = sent.ShownFolder ?? string.Empty;
        try
        {
            return await _lane.RunAsync(app =>
            {
                var pages = Parse(app.Hierarchy(string.Empty, OneNoteScope.Pages));
                if (OurPage(app, pages, sent.NoteId, sent.FilePath!) is not { } page)
                {
                    return NoteResults.Failure(Gone(pages, sent.VaultPath!), folder);
                }

                app.Show(Id(page));
                return new NoteSendResult(NoteSendOutcome.Done, FilePath: sent.FilePath, Folder: folder);
            }).WaitAsync(OneNoteLane.Limit, _time).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return NoteResults.Failure(OneNoteErrors.Of(exception).Reason, folder);
        }
    }

    NoteApp INoteDestination.App => NoteApp.OneNote;

    // Opening a meeting never starts OneNote.
    bool INoteDestination.LooksWhenShown => false;

    NoteRecordFile INoteDestination.RecordFile { get; } = new("sent-notes-onenote.json", "onenote");

    NoteTarget? INoteDestination.Target() =>
        _setup.Read().Setup is { } setup
            ? new(setup.IsOn, setup.Parts, new(
                NoteApp.OneNote, setup.NotebookPath, setup.NotebookName, setup.SectionPath, setup.SectionName), setup.OnSince)
            : null;

    NoteSendReason? INoteDestination.Unavailable(NoteClientPlace place) =>
        _installed() ? null : NoteSendReason.AppMissing;

    string INoteDestination.FolderName(SentNote sent) => sent.ShownFolder ?? string.Empty;

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceNew(NoteSendRequest request)
    {
        if (_setup.Read().Setup is not { IsOn: true } setup)
        {
            return (null, NoteResults.Failure(NoteSendReason.NotSetUp));
        }

        if (request.Place is { } place)
        {
            setup = setup with
            {
                NotebookPath = place.Home,
                NotebookName = place.HomeName,
                SectionPath = place.Folder,
                SectionName = place.FolderName,
            };
        }

        return (new(request.Parts ?? setup.Parts, setup.SectionName, (note, noteId) =>
        {
            var box = OneNoteNoteText.Box(note, noteId);
            var words = OneNoteNoteText.WordsHash(box);
            return Task.FromResult(new NoteDraft(
                setup.NotebookPath,
                setup.SectionPath,
                words,
                mayWrite => WriteAsync(
                    setup.SectionName,
                    mayWrite,
                    (app, allow) => NewPage(app, setup, note.Title, noteId, box, words, allow)),
                Title: note.Title,
                ShownFolder: setup.SectionName,
                ShownHome: setup.NotebookName));
        }), null);
    }

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceUpdate(SentNote sent, bool replaceEdits)
    {
        var folder = sent.ShownFolder ?? string.Empty;
        if (_setup.Read().Setup is not { IsOn: true } setup)
        {
            return (null, NoteResults.Failure(NoteSendReason.NotSetUp, folder));
        }

        return (new(setup.Parts, folder, (note, noteId) =>
        {
            var box = OneNoteNoteText.Box(note, noteId);
            var words = OneNoteNoteText.WordsHash(box);
            return Task.FromResult(new NoteDraft(
                sent.VaultPath!,
                folder,
                words,
                mayWrite => WriteAsync(
                    folder,
                    mayWrite,
                    (app, allow) => UpdatePage(app, sent, note.Title, box, words, replaceEdits, allow)),
                Title: note.Title,
                ShownFolder: sent.ShownFolder,
                ShownHome: sent.ShownHome));
        }), null);
    }

    // A page not found is not a note that is gone: its notebook may be closed. So this answers "it is there",
    // "our box does not hold those words", or "it could not be told".
    async Task<NoteLook?> INoteDestination.LookForAsync(PendingNote pending, SentNote sent, bool updating)
    {
        try
        {
            return await _lane.RunAsync(app =>
            {
                var pages = Parse(app.Hierarchy(string.Empty, OneNoteScope.Pages));
                var found = updating
                    ? OurPage(app, pages, sent.NoteId, sent.FilePath!)
                    // Of two copies we cannot tell which one is ours.
                    : Marked(pages, pending.NoteId) is [var one] ? one : null;
                if (found is null)
                {
                    return null;
                }

                var box = OneNoteNoteText.BoxOf(Parse(app.Page(Id(found))), pending.NoteId);
                // A box found later may carry formatting or a link the user added since, which its words do not
                // show. So it is never taken as the box we left: the words hash stays, and the next update asks.
                if (updating)
                {
                    return box is not null && OneNoteNoteText.WordsHash(box) == pending.FileHash
                        ? new NoteLook(sent.FilePath)
                        : new NoteLook(null);
                }

                return box is null ? null : new NoteLook(app.Link(Id(found)));
            }).WaitAsync(OneNoteLane.Limit, _time).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // The saved link is the address; nothing is asked of OneNote.
    Task<string?> INoteDestination.FollowAsync(SentNote sent) => Task.FromResult<string?>(null);

    Task<NoteWritten> INoteDestination.RemoveAsync(SentNote sent, Func<bool> mayWrite) =>
        WriteAsync(sent.ShownFolder ?? string.Empty, mayWrite, (app, allow) => RemovePage(app, sent, allow));

    private static NoteWritten RemovePage(IOneNoteApp app, SentNote sent, Func<bool> mayWrite)
    {
        var folder = sent.ShownFolder ?? string.Empty;
        var pages = Parse(app.Hierarchy(string.Empty, OneNoteScope.Pages));
        if (OurPage(app, pages, sent.NoteId, sent.FilePath!) is not { } found)
        {
            return Refused(Gone(pages, sent.VaultPath!), folder);
        }

        if (found.Parent is { } section && Barred(section) is { } barred)
        {
            return Refused(barred, folder);
        }

        // The pages that hang under it would go out of sight with it.
        if (found.ElementsAfterSelf().FirstOrDefault() is { } next && Level(next) > Level(found))
        {
            return Refused(NoteSendReason.HasOtherPages, folder);
        }

        var page = Parse(app.Page(Id(found)));
        var box = OneNoteNoteText.BoxOf(page, sent.NoteId);
        if (box is null || OneNoteNoteText.BoxHash(page, box) != sent.FileHash ||
            OneNoteNoteText.TitleOf(page) != Words(sent.Title ?? string.Empty) ||
            page.Root!.Elements().Any(part => part != box && !NoContent.Contains(part.Name.LocalName)))
        {
            return new(new(NoteSendOutcome.Conflict, FilePath: sent.FilePath, Folder: folder));
        }

        if (!mayWrite())
        {
            return Refused(NoteSendReason.TimedOut, folder);
        }

        app.DeletePage(Id(found));
        return new(new(NoteSendOutcome.Done));
    }

    private static int Level(XElement page) => (int?)page.Attribute("pageLevel") ?? 1;

    // One write. The engine stops waiting by its own limit, and then "allow" refuses; a failure after it allowed
    // the write says whether the note may be there all the same.
    private async Task<NoteWritten> WriteAsync(
        string folder, Func<bool> mayWrite, Func<IOneNoteApp, Func<bool>, NoteWritten> write)
    {
        var allowed = false;
        try
        {
            return await _lane.RunAsync(app => write(app, () => allowed = mayWrite())).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var (reason, mayHaveHappened) = OneNoteErrors.Of(exception);
            return allowed && mayHaveHappened ? Unanswered(folder) : new(NoteResults.Failure(reason, folder));
        }
    }

    private static NoteWritten NewPage(
        IOneNoteApp app, OneNoteSetup setup, string title, Guid noteId, XElement box, string words, Func<bool> mayWrite)
    {
        var tree = Parse(app.Hierarchy(string.Empty, OneNoteScope.Sections));
        if (Live(tree, "Section").FirstOrDefault(section => SamePath(section, setup.SectionPath)) is not { } section)
        {
            return Refused(NoteSendReason.FolderMissing, setup.SectionName);
        }

        if (Barred(section) is { } barred)
        {
            return Refused(barred, setup.SectionName);
        }

        // The whole page is written out before there is one, so that a failure to write it leaves no empty page.
        var unmade = Guid.NewGuid().ToString("N");
        var content = OneNoteNoteText.Page(unmade, noteId, title, box);
        if (!mayWrite())
        {
            return Refused(NoteSendReason.TimedOut, setup.SectionName);
        }

        var pageId = app.NewPage(Id(section));
        // The mark, the title and the box go in together.
        app.UpdatePage(content.Replace(unmade, pageId, StringComparison.Ordinal));
        return ReadBack(app, pageId, noteId, words, setup.SectionName, link: null);
    }

    private NoteWritten UpdatePage(
        IOneNoteApp app,
        SentNote sent,
        string title,
        XElement box,
        string words,
        bool replaceEdits,
        Func<bool> mayWrite)
    {
        var folder = sent.ShownFolder ?? string.Empty;
        var pages = Parse(app.Hierarchy(string.Empty, OneNoteScope.Pages));
        if (OurPage(app, pages, sent.NoteId, sent.FilePath!) is not { } found)
        {
            return Refused(Gone(pages, sent.VaultPath!), folder);
        }

        if (found.Parent is { } section && Barred(section) is { } barred)
        {
            return Refused(barred, folder);
        }

        var page = Parse(app.Page(Id(found)));
        var there = OneNoteNoteText.BoxOf(page, sent.NoteId);
        var held = there is null ? string.Empty : OneNoteNoteText.BoxHash(page, there);
        if (held != sent.FileHash)
        {
            lock (_asked)
            {
                // Replaced only if the box is still what it was when the person was asked.
                if (!replaceEdits || !_asked.TryGetValue(sent.NoteId, out var asked) || asked != held)
                {
                    _asked[sent.NoteId] = held;
                    return new(new(NoteSendOutcome.Conflict, FilePath: sent.FilePath, Folder: folder));
                }
            }
        }

        // A title that the person wrote in OneNote stays, unless they chose to replace the note.
        var shown = OneNoteNoteText.TitleOf(page);
        var sendsTitle = title != sent.Title &&
            (replaceEdits || shown == Words(sent.Title ?? string.Empty) || shown == Words(title));
        var replacement = new XElement(box);
        if (there?.Attribute("objectID") is { } objectId)
        {
            replacement.SetAttributeValue("objectID", objectId.Value);
        }

        if (!mayWrite())
        {
            return Refused(NoteSendReason.TimedOut, folder);
        }

        app.UpdatePage(OneNoteNoteText.Page(Id(found), sent.NoteId, sendsTitle ? title : null, replacement));
        lock (_asked)
        {
            _ = _asked.Remove(sent.NoteId);
        }

        return ReadBack(app, Id(found), sent.NoteId, words, folder, sent.FilePath);
    }

    // A note counts as written only when our box reads back with its words.
    private static NoteWritten ReadBack(
        IOneNoteApp app, string pageId, Guid noteId, string words, string folder, string? link)
    {
        try
        {
            var page = Parse(app.Page(pageId));
            return OneNoteNoteText.BoxOf(page, noteId) is { } box && OneNoteNoteText.WordsHash(box) == words
                ? new(
                    new(NoteSendOutcome.Done, FilePath: link ?? app.Link(pageId), Folder: folder),
                    OneNoteNoteText.BoxHash(page, box))
                : Unanswered(folder);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Unanswered(folder);
        }
    }

    private static NoteWritten Unanswered(string folder) =>
        new(NoteResults.Failure(NoteSendReason.Unsure, folder), Unanswered: true);

    private static NoteWritten Refused(NoteSendReason reason, string folder) =>
        new(NoteResults.Failure(reason, folder));

    // The page is gone only if its notebook is open; else we cannot see it.
    private static NoteSendReason Gone(XDocument tree, string notebookPath) =>
        tree.Descendants(OneNoteNoteText.One + "Notebook").Any(notebook => SamePath(notebook, notebookPath))
            ? NoteSendReason.NoteMissing
            : NoteSendReason.FolderMissing;

    private static List<XElement> Marked(XDocument pages, Guid noteId) =>
        [.. Live(pages, "Page").Where(page => OneNoteNoteText.HasMark(page, OneNoteNoteText.PageMark, noteId))];

    // The page with our mark AND the link's page id: a copy of the page has the mark but another id.
    private static XElement? OurPage(IOneNoteApp app, XDocument pages, Guid noteId, string link) =>
        PageIdIn(link) is { } wanted
            ? Marked(pages, noteId).FirstOrDefault(page => PageIdIn(app.Link(Id(page))) == wanted)
            : null;

    private static string? PageIdIn(string link)
    {
        var from = link.IndexOf("page-id=", StringComparison.OrdinalIgnoreCase);
        if (from < 0)
        {
            return null;
        }

        var end = link.IndexOf('}', from);
        return end < 0 ? null : link[(from + "page-id=".Length)..(end + 1)].ToUpperInvariant();
    }

    // Everything of one kind that is not in a notebook's recycle bin.
    private static IEnumerable<XElement> Live(XDocument tree, string kind) =>
        tree.Descendants(OneNoteNoteText.One + kind).Where(element => !element.AncestorsAndSelf()
            .Any(at => Is(at, "isRecycleBin") || Is(at, "isInRecycleBin") || Is(at, "isDeletedPages")));

    private static NoteSendReason? Barred(XElement section) =>
        Is(section, "locked") ? NoteSendReason.NoteLocked
        : Is(section, "readOnly") ? NoteSendReason.PlaceReadOnly
        : null;

    private static bool Is(XElement element, string flag) => (string?)element.Attribute(flag) == "true";

    private static bool SamePath(XElement element, string path) =>
        string.Equals((string?)element.Attribute("path"), path, StringComparison.OrdinalIgnoreCase);

    private static string Id(XElement element) => (string)element.Attribute("ID")!;

    // A title's words, as they read back from a page.
    private static string Words(string text) =>
        string.Join(' ', OneNoteNoteText.Clean(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static IReadOnlyList<OneNoteSection> Sections(XDocument tree) =>
    [
        .. Live(tree, "Section").Select(section =>
        {
            var notebook = section.Ancestors(OneNoteNoteText.One + "Notebook").First();
            var groups = section.Ancestors(OneNoteNoteText.One + "SectionGroup").Reverse()
                .Select(group => (string?)group.Attribute("name"));
            return new OneNoteSection(
                (string?)notebook.Attribute("path") ?? string.Empty,
                (string?)notebook.Attribute("nickname") ?? (string?)notebook.Attribute("name") ?? string.Empty,
                (string?)section.Attribute("path") ?? string.Empty,
                string.Join(" / ", groups.Append((string?)section.Attribute("name"))));
        }).Where(section => section.NotebookPath.Length > 0 && section.SectionPath.Length > 0),
    ];

    private static XDocument Parse(string xml)
    {
        using var reader = XmlReader.Create(
            new StringReader(xml), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }
}
