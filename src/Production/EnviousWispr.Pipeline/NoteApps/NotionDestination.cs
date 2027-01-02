using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// Notion: the sign-in, what the person set up, the pages of the workspace, and every read and write of a note's
/// page. Ref: #842.
/// </summary>
/// <remarks>
/// When a note is written, and what is recorded, is decided by <see cref="NoteSendService"/>. A page's id is its
/// address, the workspace id is its home, and a write is never repeated here. Nothing is logged.
/// </remarks>
public sealed class NotionDestination : INoteDestination
{
    // Ends before the engine stops waiting (30 s), so the reason given here is the one used.
    private static readonly TimeSpan OperationLimit = TimeSpan.FromSeconds(25);

    // The lists of pages offered before anything is typed, in this order.
    private static readonly string[] PageLists = ["recent", "private", "shared", "favorites"];

    private readonly TimeProvider _time;
    private readonly NotionSetupStore _setup;
    private readonly NotionSession _session;
    private readonly NotionClient _client;

    // The pages confirmed in this run, with the workspace each was confirmed in.
    private readonly ConcurrentDictionary<string, (string Id, string Name)> _confirmed = new();

    /// <param name="dataDirectory">Where the app keeps its files; the setup file lives here.</param>
    /// <param name="secrets">Keeps the sign-in between runs.</param>
    /// <param name="appVersion">Notion gets it with the app's name.</param>
    public NotionDestination(string dataDirectory, INoteSecretStore secrets, string appVersion)
        : this(
            dataDirectory, secrets, appVersion, handler: null, TimeProvider.System,
            NotionUatOrigin.Resolve(Environment.GetEnvironmentVariable))
    {
    }

    internal NotionDestination(
        string dataDirectory,
        INoteSecretStore secrets,
        string appVersion,
        HttpMessageHandler? handler,
        TimeProvider time,
        Uri? uatOrigin = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
        // Every request carries the sign-in or a note: no redirect is followed and no cookie is kept.
        var http = SharedHttpClients.CreateClient(handler, HttpClientProfile.NoRedirectNoCookies, Timeout.InfiniteTimeSpan);
        _time = time;
        _setup = new(dataDirectory);
        _session = new(secrets, http, time, uatOrigin);
        _client = new(http, _session, appVersion, time);
    }

    public NotionSetupRead ReadSetup() => _setup.Read();

    public Task<NotionAccount> GetAccountAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                var status = _session.Status();
                return status.SignedIn
                    ? new NotionAccount(
                        true, status.WorkspaceName, status.SignedInAt + NotionSession.SignInLength, status.WorkspaceId)
                    : new NotionAccount(false, null, null, Unreadable: !status.Readable);
            },
            cancellationToken);

    /// <summary>Waits for the person to finish in their browser. Cancel it to give up.</summary>
    /// <param name="openBrowser">Opens the sign-in address. The address is never logged.</param>
    /// <param name="answered">
    /// Called once when the browser has come back with the person's yes, before the sign-in is finished with Notion.
    /// It runs on a background thread.
    /// </param>
    public Task<NotionSignInOutcome> SignInAsync(
        Func<Uri, Task> openBrowser, Action? answered = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);
        return _session.SignInAsync(openBrowser, answered, cancellationToken);
    }

    /// <summary>The sign-in is gone from this PC either way. False: Notion did not confirm that it ended it.</summary>
    public Task<bool> SignOutAsync(CancellationToken cancellationToken = default) =>
        Task.Run(_session.SignOutAsync, cancellationToken);

    /// <param name="search">Null or empty: the pages offered before anything is typed.</param>
    public async Task<NotionPages> ListPagesAsync(string? search, CancellationToken cancellationToken = default)
    {
        var status = _session.Status();
        if (!status.SignedIn)
        {
            return new(null);
        }

        using var limit = new CancellationTokenSource(OperationLimit, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var words = search?.Trim();
        // No highlight, so that no text of the person's comes back.
        IReadOnlyList<(string Tool, JsonObject Arguments)> asks = string.IsNullOrEmpty(words)
            ? [.. PageLists.Select(source =>
                ("notion-list-pages", new JsonObject { ["source"] = source, ["limit"] = 50 }))]
            : [("notion-search", new JsonObject { ["query"] = words, ["page_size"] = 25, ["max_highlight_length"] = 0 })];
        var found = new List<NotionPage>();
        var read = false;
        foreach (var (tool, arguments) in asks)
        {
            try
            {
                var reply = await _client.CallAsync(tool, arguments, status.WorkspaceId, both.Token).ConfigureAwait(false);
                if (PagesIn(reply) is { } pages)
                {
                    read = true;
                    found.AddRange(pages);
                }
            }
            catch (NotionFailure)
            {
                // One list that fails does not hide the others.
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        return new(read ? [.. found.DistinctBy(page => page.Id)] : null);
    }

    /// <summary>
    /// The "Meetings" page under <paramref name="under"/>, made if it is not there. It always looks before it makes
    /// one, so a page made by a call whose reply was lost is found and not made again.
    /// </summary>
    public async Task<NotionPageMade> UsePageAsync(NotionPage under, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(under);
        static NotionPageMade Not(NoteSendReason reason) => new(null, reason);
        var status = _session.Status();
        if (!status.SignedIn)
        {
            return Not(status.Readable ? NoteSendReason.SignedOut : NoteSendReason.SignInUnreadable);
        }

        if (NotionPageContent.Id(under.Id) is not { } root)
        {
            return Not(NoteSendReason.FolderMissing);
        }

        const string Name = ObsidianSetup.DefaultFolder;
        var workspace = status.WorkspaceId;
        using var limit = new CancellationTokenSource(OperationLimit, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        NotionPageMade Confirmed(string id, string title)
        {
            _confirmed[id] = (workspace, status.WorkspaceName);
            return new(new(id, title, under.Title), null);
        }

        try
        {
            var page = await ReadAsync(root, workspace, both.Token).ConfigureAwait(false);
            if (page.IsInTrash)
            {
                return Not(NoteSendReason.FolderMissing);
            }

            var children = page.Children();
            foreach (var child in children ?? [])
            {
                // A new page's title may be stored with its escapes in view.
                if (!child.Title.Replace("\\", string.Empty, StringComparison.Ordinal)
                        .Equals(Name, StringComparison.OrdinalIgnoreCase) ||
                    await ReadIfThereAsync(child.Id, workspace, both.Token).ConfigureAwait(false) is not { IsNote: false })
                {
                    continue;
                }

                // Notion says that a page is read-only only when it is written to: it gets its own title again.
                await SetTitleAsync(child.Id, child.Title, workspace, both.Token).ConfigureAwait(false);
                return Confirmed(child.Id, child.Title);
            }

            // It may be in the part that did not come, and then this would be a second one.
            if (page.IsCut || children is null)
            {
                return Not(NoteSendReason.WriteFailed);
            }

            return Confirmed(
                await CreatePageAsync(root, Name, body: null, workspace, both.Token).ConfigureAwait(false), Name);
        }
        catch (NotionFailure failure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Not(failure.Kind switch
            {
                NotionFailureKind.Missing => NoteSendReason.FolderMissing,
                NotionFailureKind.NoAnswer => NoteSendReason.Unsure,
                _ => failure.Reason,
            });
        }
    }

    /// <summary>
    /// Turns Notion on with this page and these parts. While it stays on, also through a new sign-in, it keeps the time
    /// it was turned on. False when it was not saved.
    /// </summary>
    public bool SaveNotion(NotionPage page, NoteParts parts)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(parts);
        return PlaceOf(page) is { } place &&
            _setup.Save(new(
                true, parts, place.Home, place.HomeName, place.Folder, place.FolderName,
                _setup.Read().Setup is { IsOn: true } on ? on.OnSince : _time.GetUtcNow()));
    }

    /// <summary>
    /// A page as the place for one client or one note. Null: it is not known to be in the workspace signed in to.
    /// </summary>
    public NoteClientPlace? PlaceOf(NotionPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var status = _session.Status();
        // The workspace the page is in: where it was confirmed, else where the saved setup has it.
        (string Id, string Name)? workspace = _confirmed.TryGetValue(page.Id, out var confirmed) ? confirmed
            : _setup.Read().Setup is { } current && current.PageId == page.Id ? (current.WorkspaceId, current.WorkspaceName)
            : status.SignedIn ? (status.WorkspaceId, status.WorkspaceName)
            : null;
        return workspace is { } home && (!status.SignedIn || status.WorkspaceId == home.Id)
            ? new(NoteApp.Notion, home.Id, home.Name, page.Id, page.Title)
            : null;
    }

    /// <summary>False when it was not saved.</summary>
    public bool TurnOffNotion() =>
        _setup.Read().Setup is not { } current || _setup.Save(current with { IsOn = false });

    /// <summary>"Delete all data": ends the sign-in, so nothing running can save it again.</summary>
    /// <remarks>All of it is done before this returns, so a caller need not wait for the task.</remarks>
    public Task EndForErasureAsync()
    {
        _session.Erase();
        _confirmed.Clear();
        return Task.CompletedTask;
    }

    NoteApp INoteDestination.App => NoteApp.Notion;

    bool INoteDestination.LooksWhenShown => true;

    NoteRecordFile INoteDestination.RecordFile { get; } = new("sent-notes-notion.json", "notion");

    NoteTarget? INoteDestination.Target() =>
        _setup.Read().Setup is { } setup
            ? new(setup.IsOn, setup.Parts, new(
                NoteApp.Notion, setup.WorkspaceId, setup.WorkspaceName, setup.PageId, setup.PageName), setup.OnSince)
            : null;

    NoteSendReason? INoteDestination.Unavailable(NoteClientPlace place)
    {
        var status = _session.Status();
        return !status.Readable ? NoteSendReason.SignInUnreadable
            : !status.SignedIn ? NoteSendReason.SignedOut
            : status.WorkspaceId != place.Home ? NoteSendReason.OtherWorkspace
            : null;
    }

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
                WorkspaceId = place.Home,
                WorkspaceName = place.HomeName,
                PageId = place.Folder,
                PageName = place.FolderName,
            };
        }

        return (new(request.Parts ?? setup.Parts, setup.PageName, (note, noteId) =>
        {
            var body = NotionNoteText.Text(note, noteId);
            return Task.FromResult(new NoteDraft(
                setup.WorkspaceId,
                setup.PageId,
                NotionNoteText.Fingerprint(body),
                mayWrite => WriteAsync(
                    setup.PageName,
                    setup.WorkspaceName,
                    NoteSendReason.FolderMissing,
                    async limit =>
                    {
                        // Connected first, so the write is allowed only once it can be sent.
                        await _client.ConnectAsync(setup.WorkspaceId, limit).ConfigureAwait(false);
                        if (!mayWrite())
                        {
                            throw NotionFailure.Refused(NoteSendReason.TimedOut);
                        }

                        var id = await CreatePageAsync(setup.PageId, note.Title, body, setup.WorkspaceId, limit)
                            .ConfigureAwait(false);
                        return await ReadBackAsync(
                            id, noteId, setup.WorkspaceId, setup.PageName, limit).ConfigureAwait(false);
                    }),
                Title: note.Title,
                ShownFolder: setup.PageName,
                ShownHome: setup.WorkspaceName));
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
            var body = NotionNoteText.Text(note, noteId);
            return Task.FromResult(new NoteDraft(
                sent.VaultPath!,
                setup.PageId,
                NotionNoteText.Fingerprint(body),
                mayWrite => WriteAsync(
                    folder,
                    sent.ShownHome ?? string.Empty,
                    NoteSendReason.NoteMissing,
                    limit => UpdatePageAsync(sent, note.Title, body, replaceEdits, mayWrite, limit)),
                Title: note.Title,
                ShownFolder: sent.ShownFolder,
                ShownHome: sent.ShownHome));
        }), null);
    }

    // Notion never says that a note is proven absent: a page can be renamed or moved, or a late request can still
    // land. So this answers "it is there" or "it could not be told".
    async Task<NoteLook?> INoteDestination.LookForAsync(PendingNote pending, SentNote sent, bool updating)
    {
        var status = _session.Status();
        if (!status.SignedIn || status.WorkspaceId != pending.VaultPath)
        {
            return null;
        }

        var workspace = pending.VaultPath;
        var marker = NotionNoteText.Marker(pending.NoteId);
        using var limit = new CancellationTokenSource(OperationLimit, _time);
        try
        {
            if (updating)
            {
                // Changed, and to the words that were meant to be written: our update, not the person's edit.
                return await ReadIfThereAsync(sent.FilePath!, workspace, limit.Token).ConfigureAwait(false) is { } page &&
                    page.IsWhole(marker) && page.Version != sent.FileHash &&
                    NotionNoteText.Fingerprint(page.Content) == pending.FileHash
                        ? new(sent.FilePath, page.Version)
                        : null;
            }

            // The parent page lists its pages at once; Notion's search finds a new page too late.
            var list = await ReadAsync(pending.Folder, workspace, limit.Token).ConfigureAwait(false);
            if (list.IsInTrash || list.IsCut || list.Children() is not { } children)
            {
                return null;
            }

            var planned = NotionPageContent.Comparable(pending.Title ?? string.Empty);
            var found = new List<NoteLook>();
            foreach (var child in children.Where(child => NotionPageContent.Comparable(child.Title) == planned))
            {
                if (await ReadIfThereAsync(child.Id, workspace, limit.Token).ConfigureAwait(false) is not { } page)
                {
                    continue;
                }

                if (page.IsWhole(marker))
                {
                    found.Add(new(child.Id, page.Version));
                }
                else if (page.Content.Contains(marker, StringComparison.Ordinal))
                {
                    return null;
                }
            }

            // Of two copies we cannot tell which one is ours.
            return found is [var one] ? one : null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    // Opening a meeting never contacts Notion.
    Task<string?> INoteDestination.FollowAsync(SentNote sent) => Task.FromResult<string?>(null);

    Task<NoteWritten> INoteDestination.RemoveAsync(SentNote sent, Func<bool> mayWrite) => WriteAsync(
        sent.ShownFolder ?? string.Empty,
        sent.ShownHome ?? string.Empty,
        NoteSendReason.NoteMissing,
        limit => RemovePageAsync(sent, mayWrite, limit));

    // Notion keeps a deleted page in its trash, where the person can put it back.
    private async Task<NoteWritten> RemovePageAsync(SentNote sent, Func<bool> mayWrite, CancellationToken limit)
    {
        var id = sent.FilePath!;
        var workspace = sent.VaultPath!;
        if (await ReadIfThereAsync(id, workspace, limit).ConfigureAwait(false) is not { } page)
        {
            throw NotionFailure.Missing();
        }

        if (page.IsCut)
        {
            throw NotionFailure.Refused(NoteSendReason.WriteFailed);
        }

        if (page.HoldsPagesOrDatabases)
        {
            throw NotionFailure.Refused(NoteSendReason.HasOtherPages);
        }

        if (page.Version != sent.FileHash || !page.IsTitled(sent.Title ?? string.Empty))
        {
            return new(new(NoteSendOutcome.Conflict, FilePath: id, Folder: sent.ShownFolder));
        }

        if (!mayWrite())
        {
            throw NotionFailure.Refused(NoteSendReason.TimedOut);
        }

        var reply = await _client.CallAsync(
            "notion-delete-pages",
            new JsonObject { ["page_ids"] = new JsonArray(id), ["user_confirmed"] = true },
            workspace,
            limit).ConfigureAwait(false);
        var isRemoved = reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("results", out var results) &&
            results.ValueKind == JsonValueKind.Array && results.EnumerateArray().Any(entry =>
                Text(entry, "id") is { } given && NotionPageContent.Id(given) == NotionPageContent.Id(id));
        return isRemoved ? new(new(NoteSendOutcome.Done)) : Unanswered(sent.ShownFolder ?? string.Empty);
    }

    // One write under one time limit. A failure says whether anything may have changed.
    private async Task<NoteWritten> WriteAsync(
        string folder,
        string workspaceName,
        NoteSendReason missing,
        Func<CancellationToken, Task<NoteWritten>> write)
    {
        using var limit = new CancellationTokenSource(OperationLimit, _time);
        try
        {
            return await write(limit.Token).ConfigureAwait(false);
        }
        catch (NotionFailure failure)
        {
            return failure.Kind switch
            {
                NotionFailureKind.Missing => new(NoteResults.Failure(missing, folder)),
                NotionFailureKind.NoAnswer => Unanswered(folder),
                _ => new(NoteResults.Failure(
                    failure.Reason, failure.Reason == NoteSendReason.OtherWorkspace ? workspaceName : folder)),
            };
        }
    }

    private async Task<NoteWritten> UpdatePageAsync(
        SentNote sent, string title, string body, bool replaceEdits, Func<bool> mayWrite, CancellationToken limit)
    {
        var id = sent.FilePath!;
        var workspace = sent.VaultPath!;
        var folder = sent.ShownFolder ?? string.Empty;
        if (await ReadIfThereAsync(id, workspace, limit).ConfigureAwait(false) is not { } page)
        {
            throw NotionFailure.Missing();
        }

        if (page.IsCut)
        {
            throw NotionFailure.Refused(NoteSendReason.WriteFailed);
        }

        if (page.HoldsPagesOrDatabases)
        {
            throw NotionFailure.Refused(NoteSendReason.HasOtherPages);
        }

        // An earlier update whose reply was lost can have landed since: those words are ours.
        var ours = sent.Pending is { } earlier && earlier.NoteId == sent.NoteId &&
            NotionNoteText.Fingerprint(page.Content) == earlier.FileHash;
        if (!replaceEdits && !ours && page.Version != sent.FileHash)
        {
            return new(new(NoteSendOutcome.Conflict, FilePath: id, Folder: folder));
        }

        // A title that the person wrote in Notion stays, unless they chose to replace the note.
        var sendsTitle = title != sent.Title &&
            (replaceEdits || page.IsTitled(sent.Title ?? string.Empty) || page.IsTitled(title));
        if (!mayWrite())
        {
            throw NotionFailure.Refused(NoteSendReason.TimedOut);
        }

        if (sendsTitle)
        {
            await SetTitleAsync(id, title, workspace, limit).ConfigureAwait(false);
        }

        try
        {
            await ChangeAsync(
                id, new JsonObject { ["command"] = "replace_content", ["new_str"] = body }, workspace, limit)
                .ConfigureAwait(false);
        }
        catch (NotionFailure failure) when (failure is
            { Kind: NotionFailureKind.Refused, Reason: NoteSendReason.WriteFailed })
        {
            // Notion never replaces the text of a page that holds pages or databases: one may have just been added.
            if (await HoldsPagesNowAsync(id, workspace, limit).ConfigureAwait(false))
            {
                throw NotionFailure.Refused(NoteSendReason.HasOtherPages);
            }

            throw;
        }

        return await ReadBackAsync(id, sent.NoteId, workspace, folder, limit).ConfigureAwait(false);
    }

    private async Task<bool> HoldsPagesNowAsync(string id, string workspace, CancellationToken limit)
    {
        try
        {
            return await ReadIfThereAsync(id, workspace, limit).ConfigureAwait(false) is { HoldsPagesOrDatabases: true };
        }
        catch (NotionFailure)
        {
            return false;
        }
    }

    // A note counts as written only when Notion shows it whole. Its version is the hash of that text, because
    // Notion writes our text in its own way.
    private async Task<NoteWritten> ReadBackAsync(
        string id, Guid noteId, string workspace, string folder, CancellationToken limit)
    {
        try
        {
            var page = await ReadIfThereAsync(id, workspace, limit).ConfigureAwait(false);
            return page?.IsWhole(NotionNoteText.Marker(noteId)) == true
                ? new(new(NoteSendOutcome.Done, FilePath: id, Folder: folder), page.Version)
                : Unanswered(folder);
        }
        catch (NotionFailure)
        {
            return Unanswered(folder);
        }
    }

    private static NoteWritten Unanswered(string folder) =>
        new(NoteResults.Failure(NoteSendReason.Unsure, folder), Unanswered: true);

    // A read changes nothing, so it is never "may have worked".
    private async Task<NotionPageContent> ReadAsync(string id, string workspace, CancellationToken limit)
    {
        try
        {
            var reply = await _client.CallAsync("notion-fetch", new JsonObject { ["id"] = id }, workspace, limit)
                .ConfigureAwait(false);
            return NotionPageContent.Parse(reply) ?? throw NotionFailure.Refused(NoteSendReason.WriteFailed);
        }
        catch (NotionFailure failure) when (failure.Kind == NotionFailureKind.NoAnswer)
        {
            throw NotionFailure.Refused(
                failure.Reason == NoteSendReason.Unsure ? NoteSendReason.WriteFailed : failure.Reason);
        }
    }

    // Null for a page that is gone or in the trash.
    private async Task<NotionPageContent?> ReadIfThereAsync(string id, string workspace, CancellationToken limit)
    {
        try
        {
            var page = await ReadAsync(id, workspace, limit).ConfigureAwait(false);
            return page.IsInTrash ? null : page;
        }
        catch (NotionFailure failure) when (failure.Kind == NotionFailureKind.Missing)
        {
            return null;
        }
    }

    // The title gets the same escapes on a new page as in an update, where Notion reads it as Markdown.
    private async Task<string> CreatePageAsync(
        string parent, string title, string? body, string workspace, CancellationToken limit)
    {
        var page = new JsonObject
        {
            ["properties"] = new JsonObject { ["title"] = NotionNoteText.Escaped(title) },
        };
        if (body is not null)
        {
            page["content"] = body;
        }

        var reply = await _client.CallAsync(
            "notion-create-pages",
            new JsonObject
            {
                ["parent"] = new JsonObject { ["type"] = "page_id", ["page_id"] = parent },
                ["pages"] = new JsonArray(page),
            },
            workspace,
            limit).ConfigureAwait(false);
        // Notion can also answer that it will make the page later. That reply has no page id.
        return reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("pages", out var pages) &&
            pages.ValueKind == JsonValueKind.Array && pages.GetArrayLength() > 0 &&
            Text(pages[0], "id") is { } made && NotionPageContent.Id(made) is { } id
                ? id
                : throw NotionFailure.NoAnswer(NoteSendReason.Unsure);
    }

    private Task SetTitleAsync(string id, string title, string workspace, CancellationToken limit) =>
        ChangeAsync(
            id,
            new JsonObject
            {
                ["command"] = "update_properties",
                ["properties"] = new JsonObject { ["title"] = NotionNoteText.Escaped(title) },
            },
            workspace,
            limit);

    private async Task ChangeAsync(string id, JsonObject command, string workspace, CancellationToken limit)
    {
        command["page_id"] = id;
        var reply = await _client.CallAsync("notion-update-page", command, workspace, limit).ConfigureAwait(false);
        if (Text(reply, "page_id") is null)
        {
            throw NotionFailure.NoAnswer(NoteSendReason.Unsure);
        }
    }

    // The pages of a list or a search. Null: the reply has another shape. Databases are left out.
    private static List<NotionPage>? PagesIn(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var pages = new List<NotionPage>();
        var known = false;
        foreach (var entry in results.EnumerateArray())
        {
            var id = (Text(entry, "id") is { } given ? NotionPageContent.Id(given) : null) ??
                (Text(entry, "url") is { } url ? NotionPageContent.Id(url) : null);
            var type = id is null ? null : Text(entry, "type");
            known |= type is not null;
            if (type == "page")
            {
                pages.Add(new(id!, Text(entry, "title") ?? string.Empty, Under: null));
            }
        }

        return known || results.GetArrayLength() == 0 ? pages : null;
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var member) &&
            member.ValueKind == JsonValueKind.String
                ? member.GetString()
                : null;
}
