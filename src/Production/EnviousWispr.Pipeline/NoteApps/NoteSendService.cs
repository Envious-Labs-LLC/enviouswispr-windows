using System.Text;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <param name="DataDirectory">Where the app keeps its files; the setup file lives here.</param>
/// <param name="Meetings">The meetings, their notes and summaries. A meeting's send record lives in its folder.</param>
/// <param name="RoamingDirectory">Windows' roaming app data folder, where Obsidian lists its vaults. Empty: no list.</param>
/// <param name="Recycle">Puts a copy of a file in the Recycle Bin and says whether it is there.</param>
/// <param name="Report">Counts one finished send.</param>
public sealed record NoteSendOptions(
    string DataDirectory,
    IMeetingStore Meetings,
    string RoamingDirectory,
    Func<string, bool> Recycle,
    Action<NoteSendEvent> Report);

/// <summary>The one way a meeting note leaves the app for a notes app. Ref: #842.</summary>
/// <remarks>
/// Every call may be made from the screen's thread: it reads and writes off it, comes back within its own time
/// limit, and reports a failure as a result instead of throwing.
/// The record says a write is pending before anything is written outside, so after a crash or a lost answer the
/// note is looked for before a second one is made. Everything asked for one meeting runs in order.
/// </remarks>
public sealed class NoteSendService
{
    private static readonly TimeSpan DiskLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(3);

    private readonly NoteSendOptions _options;
    private readonly TimeProvider _time;
    private readonly NoteAppsSetupStore _setup;

    // All four are guarded by _sync.
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Task> _lanes = [];
    private readonly List<Guid> _sending = [];
    private readonly Dictionary<Guid, Task> _lateWrites = [];
    private readonly List<Guid?> _holds = [];

    public NoteSendService(NoteSendOptions options)
        : this(options, TimeProvider.System)
    {
    }

    internal NoteSendService(NoteSendOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _time = time;
        _setup = new(options.DataDirectory);
    }

    private sealed record Meeting(MeetingRecord Record, string? Notes, string? Summary, string Directory)
    {
        public MeetingNoteSource Source(NoteParts parts) => MeetingNoteSource.From(Record, Notes, Summary ?? string.Empty, parts);

        // Text that could not be read is not the same as no text: a note without it would drop it unsaid.
        public bool Lacks(NoteParts parts) => (parts.OwnNotes && Notes is null) || (parts.Summary && Summary is null);
    }

    /// <param name="Counted">False when nothing was tried, so the usage count says nothing.</param>
    private sealed record Attempt(NoteSendResult Result, bool Counted = true)
    {
        public static Attempt Failed(NoteSendReason reason, string? folder = null) =>
            new(ObsidianNoteFiles.Failure(reason, folder));
    }

    public NoteAppsSetupRead ReadSetup() => _setup.Read();

    /// <summary>False when it was not saved.</summary>
    internal bool SaveSetup(NoteAppsSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return _setup.Save(setup);
    }

    /// <summary>
    /// Turns Obsidian on with this vault and these parts. The folder chosen before is kept only in the vault it was
    /// chosen in. False when it was not saved.
    /// </summary>
    public bool SaveObsidian(string vaultPath, NoteParts parts)
    {
        var setup = _setup.Read().Setup;
        var folder = setup.Obsidian is { } current &&
            string.Equals(current.VaultPath, vaultPath, StringComparison.OrdinalIgnoreCase)
                ? current.Folder
                : ObsidianSetup.DefaultFolder;
        return SaveSetup(setup with { Obsidian = new(true, parts, vaultPath, folder) });
    }

    /// <summary>False when it was not saved.</summary>
    public bool TurnOffObsidian()
    {
        var setup = _setup.Read().Setup;
        return setup.Obsidian is not { } current || SaveSetup(setup with { Obsidian = current with { IsOn = false } });
    }

    /// <summary>The vaults Obsidian knows, the open or newest one first, and the one to put forward.</summary>
    public Task<VaultChoices> FindVaultsAsync(string? savedVault = null, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                var (_, listed) = await WithinAsync(
                    Task.Run(() => ObsidianVaults.Listed(_options.RoamingDirectory)), LookLimit, cancellationToken)
                    .ConfigureAwait(false);
                // Each folder has its own limit, so a disk that does not answer hides only its own vaults.
                var looks = await Task.WhenAll((listed ?? []).Select(async path =>
                    (Path: path, Is: await LookAsync(path, LookLimit, cancellationToken).ConfigureAwait(false))))
                    .ConfigureAwait(false);
                string[] vaults = [.. looks.Where(look => look.Is).Select(look => look.Path)];
                var keep = savedVault is not null &&
                    (vaults.Contains(savedVault, StringComparer.OrdinalIgnoreCase) ||
                        await LookAsync(savedVault, DiskLimit, cancellationToken).ConfigureAwait(false));
                return new VaultChoices(vaults, keep ? savedVault : vaults.FirstOrDefault());
            },
            cancellationToken);

    public Task<bool> IsVaultAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.Run(() => LookAsync(folder, DiskLimit, cancellationToken), cancellationToken);

    /// <summary>The vault's folders, with "/" between levels. Null when they could not be read.</summary>
    public Task<IReadOnlyList<string>?> ListFoldersAsync(string vaultPath, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () => (await WithinAsync(
                Task.Run(() => ObsidianVaults.Folders(vaultPath)), DiskLimit, cancellationToken).ConfigureAwait(false)).Value,
            cancellationToken);

    public Task<NotePageState> GetStateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.Run(() => StateAsync(meetingId, cancellationToken), cancellationToken);

    public Task<NoteSendResult> SendAsync(NoteSendRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return AttemptAsync(
            request.MeetingId, isUpdate: false, () => SendNowAsync(request, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Writes the meeting's new text into the note that was sent. A note edited in the app is left alone and reported
    /// as a conflict unless <paramref name="replaceEdits"/>; then its old text is kept in the Recycle Bin first.
    /// </summary>
    public Task<NoteSendResult> UpdateAsync(Guid meetingId, bool replaceEdits, CancellationToken cancellationToken = default) =>
        AttemptAsync(
            meetingId, isUpdate: true, () => UpdateNowAsync(meetingId, replaceEdits, cancellationToken), cancellationToken);

    /// <summary>
    /// Waits for a running send of this meeting and refuses new ones until disposed, so it can be deleted.
    /// Null stops every meeting, for "Delete all data".
    /// </summary>
    public Task<IDisposable> HoldAsync(Guid? meetingId, CancellationToken cancellationToken = default)
    {
        var hold = new Hold(this, meetingId);
        Task running;
        lock (_sync)
        {
            _holds.Add(meetingId);
            running = Task.WhenAll(_lanes.Where(lane => meetingId is null || lane.Key == meetingId)
                .Select(lane => lane.Value).ToArray());
        }

        return WaitAsync();

        async Task<IDisposable> WaitAsync()
        {
            try
            {
                await running.WaitAsync(cancellationToken).ConfigureAwait(false);
                // Looked up only now: a write can pass its limit while this waits for it.
                Task late;
                lock (_sync)
                {
                    late = Task.WhenAll(_lateWrites.Where(write => meetingId is null || write.Key == meetingId)
                        .Select(write => write.Value).ToArray());
                }

                // A write that ran past its limit is waited for, but not for ever: it cannot touch the record.
                await WithinAsync(late.ContinueWith(_ => true, TaskScheduler.Default), DiskLimit, cancellationToken)
                    .ConfigureAwait(false);
                return hold;
            }
            catch
            {
                hold.Dispose();
                throw;
            }
        }
    }

    private sealed class Hold(NoteSendService service, Guid? meetingId) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (service._sync)
            {
                if (!_released)
                {
                    _released = service._holds.Remove(meetingId);
                }
            }
        }
    }

    private bool IsHeld(Guid meetingId)
    {
        lock (_sync)
        {
            return _holds.Contains(null) || _holds.Contains(meetingId);
        }
    }

    private bool HasLateWrite(Guid meetingId)
    {
        lock (_sync)
        {
            return _lateWrites.TryGetValue(meetingId, out var write) && !write.IsCompleted;
        }
    }

    // One thing at a time for each meeting. Null, with nothing run, while the meeting is held.
    private Task<T>? InLaneAsync<T>(Guid meetingId, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource();
        Task before;
        lock (_sync)
        {
            if (IsHeld(meetingId))
            {
                return null;
            }

            before = _lanes.GetValueOrDefault(meetingId, Task.CompletedTask);
            _lanes[meetingId] = before.IsCompleted ? done.Task : Task.WhenAll(before, done.Task);
        }

        return Task.Run(
            async () =>
            {
                try
                {
                    await before.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return await work().ConfigureAwait(false);
                }
                finally
                {
                    done.SetResult();
                }
            },
            CancellationToken.None);
    }

    private async Task<NoteSendResult> AttemptAsync(
        Guid meetingId, bool isUpdate, Func<Task<Attempt>> work, CancellationToken cancellationToken)
    {
        var refused = ObsidianNoteFiles.Failure(NoteSendReason.WriteFailed);
        Task<NoteSendResult>? lane;
        lock (_sync)
        {
            lane = InLaneAsync(
                meetingId,
                async () =>
                {
                    // Asked for before a hold, reached after it: the hold wins.
                    if (IsHeld(meetingId))
                    {
                        return refused;
                    }

                    var attempt = await work().ConfigureAwait(false);
                    if (attempt.Counted)
                    {
                        Count(isUpdate, attempt.Result);
                    }

                    return attempt.Result;
                },
                cancellationToken);
            if (lane is not null)
            {
                _sending.Add(meetingId);
            }
        }

        if (lane is null)
        {
            return refused;
        }

        try
        {
            return await lane.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _sending.Remove(meetingId);
            }
        }
    }

    private void Count(bool isUpdate, NoteSendResult result)
    {
        try
        {
            _options.Report(new(isUpdate, result.Outcome, result.Reason));
        }
        catch (Exception)
        {
            // A count that fails must not turn a sent note into an error.
        }
    }

    private async Task<(bool Finished, T? Value)> WithinAsync<T>(Task<T> work, TimeSpan limit, CancellationToken cancellationToken)
    {
        try
        {
            return (true, await work.WaitAsync(limit, _time, cancellationToken).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            return (false, default);
        }
    }

    private async Task<bool> LookAsync(string folder, TimeSpan limit, CancellationToken cancellationToken) =>
        (await WithinAsync(Task.Run(() => ObsidianVaults.IsVault(folder)), limit, cancellationToken)
            .ConfigureAwait(false)).Value;

    private async Task<Meeting?> LoadAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        if (meetingId == Guid.Empty)
        {
            return null;
        }

        var store = _options.Meetings;
        try
        {
            if (await store.TryGetAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } record)
            {
                return null;
            }

            string? summary = await store.LoadSummaryAsync(meetingId, cancellationToken).ConfigureAwait(false);
            if (summary.Length == 0 && !await store.CanReadSummaryAsync(meetingId, cancellationToken).ConfigureAwait(false))
            {
                summary = null;
            }

            string? notes = null;
            try
            {
                notes = await store.LoadNotesAsync(meetingId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (ObsidianNoteFiles.IsDiskError(exception))
            {
                // Left null: a note without them would lose them unsaid.
            }

            return new(record, notes, summary, store.GetMeetingDirectory(meetingId));
        }
        catch (Exception exception) when (ObsidianNoteFiles.IsDiskError(exception))
        {
            return null;
        }
    }

    private async Task<NotePageState> StateAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var setup = _setup.Read().Setup.Obsidian;
        var isOn = setup?.IsOn == true;
        if (await LoadAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } meeting)
        {
            return new(NotePageStatus.NotSent, isOn, CanSend: false, HasNote: false);
        }

        if (!SentNoteStore.TryRead(meeting.Directory, out var sent))
        {
            return new(NotePageStatus.NewerVersion, isOn, CanSend: false, HasNote: false, Reason: NoteSendReason.NewerVersion);
        }

        bool sending;
        lock (_sync)
        {
            sending = _sending.Contains(meetingId);
        }

        // A write left without an answer is looked for now, so the page can say what became of it.
        if (!sending && sent.Pending is { Absent: false } &&
            InLaneAsync(
                meetingId,
                async () => SentNoteStore.TryRead(meeting.Directory, out var latest) && latest.Pending is not null
                    ? await SettleAsync(meetingId, meeting.Directory, latest, cancellationToken).ConfigureAwait(false)
                    : latest,
                cancellationToken) is { } settling)
        {
            sent = await settling.ConfigureAwait(false);
        }
        else if (!sending && sent.HasNote && sent.Pending is null &&
            InLaneAsync(
                meetingId,
                () => FollowAsync(meeting.Directory, sent, cancellationToken),
                cancellationToken) is { } following)
        {
            sent = await following.ConfigureAwait(false);
        }

        var parts = sent.Parts ?? setup?.Parts ?? NoteParts.Default;
        var folder = sent.HasNote ? FolderOf(sent.VaultPath!, sent.FilePath!) : null;
        var canSend = isOn && meeting.Source(setup!.Parts).HasContent;
        // A change is offered only when an update could make a note; it is measured on the parts that were sent.
        (NotePageStatus Status, NoteSendReason? Reason) shown = sending ? (NotePageStatus.Sending, null)
            : sent.Problem is { } problem ? (NotePageStatus.Failed, problem.Reason)
            : sent.Pending is { Absent: false } ? (NotePageStatus.Failed, NoteSendReason.Unsure)
            : !sent.HasNote ? (NotePageStatus.NotSent, null)
            : canSend && !meeting.Lacks(parts) && meeting.Source(parts).Hash() != sent.SourceHash
                ? (NotePageStatus.ChangedSinceSent, null)
            : (NotePageStatus.Sent, null);
        return new(
            shown.Status,
            isOn,
            canSend,
            sent.HasNote,
            sent.Problem?.Folder ?? folder,
            sent.FilePath,
            shown.Reason,
            sent.Problem?.SecondCopy == true);
    }

    // What became of a write whose answer never came. It is looked for by its id; the vault is only read.
    private async Task<SentNote> SettleAsync(
        Guid meetingId, string directory, SentNote sent, CancellationToken cancellationToken)
    {
        var pending = sent.Pending!;
        if (HasLateWrite(meetingId))
        {
            return sent;
        }

        var updating = sent.HasNote && sent.NoteId == pending.NoteId;
        var (finished, look) = await WithinAsync(
            Task.Run(() =>
            {
                var search = ObsidianNoteFiles.Find(
                    pending.VaultPath, pending.Folder, pending.NoteId, updating ? sent.FilePath : null);
                return (Search: search, Hash: search.Path is null ? null : ObsidianNoteFiles.TryHash(search.Path));
            }),
            DiskLimit,
            cancellationToken).ConfigureAwait(false);
        if (!finished || look.Search.Problem is not null || (look.Search.Path is not null && look.Hash is null))
        {
            return sent;
        }

        var arrived = look.Search.Path is { } path && (!updating || look.Hash == pending.FileHash);
        var settled = arrived ? SentNote.Arrived(pending, look.Search.Path!, _time.GetUtcNow())
            : updating ? sent with { Pending = null, Problem = null }
            : sent with { Pending = pending with { Absent = true }, Problem = null };
        _ = SentNoteStore.TryWrite(directory, settled);
        return settled;
    }

    // Where the sent note is now. Only the vault is read; a note that is nowhere keeps its old place.
    private async Task<SentNote> FollowAsync(string directory, SentNote known, CancellationToken cancellationToken)
    {
        if (!SentNoteStore.TryRead(directory, out var sent) || !sent.HasNote || sent.Pending is not null)
        {
            return known;
        }

        var (finished, path) = await WithinAsync(
            Task.Run(() => ObsidianNoteFiles.Find(
                sent.VaultPath!, FolderOf(sent.VaultPath!, sent.FilePath!), sent.NoteId, sent.FilePath).Path),
            LookLimit,
            cancellationToken).ConfigureAwait(false);
        if (!finished || path is null || path == sent.FilePath)
        {
            return sent;
        }

        var moved = sent with { FilePath = path };
        _ = SentNoteStore.TryWrite(directory, moved);
        return moved;
    }

    private async Task<Attempt> SendNowAsync(NoteSendRequest request, CancellationToken cancellationToken)
    {
        var id = request.MeetingId;
        if (HasLateWrite(id))
        {
            return Attempt.Failed(NoteSendReason.Unsure);
        }

        if (await LoadAsync(id, cancellationToken).ConfigureAwait(false) is not { } meeting)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend);
        }

        if (!SentNoteStore.TryRead(meeting.Directory, out var sent))
        {
            return Attempt.Failed(NoteSendReason.NewerVersion);
        }

        if (!request.Again)
        {
            var hadNote = sent.HasNote;
            if (sent.Pending is not null)
            {
                sent = await SettleAsync(id, meeting.Directory, sent, cancellationToken).ConfigureAwait(false);
            }

            // A sent meeting is never sent twice.
            if (sent.HasNote)
            {
                var done = new NoteSendResult(
                    NoteSendOutcome.Done, FilePath: sent.FilePath, Folder: FolderOf(sent.VaultPath!, sent.FilePath!));
                return new(done, Counted: !hadNote);
            }

            if (sent.Pending is { Absent: false })
            {
                return Attempt.Failed(NoteSendReason.Unsure, sent.Pending.Folder);
            }
        }

        if (_setup.Read().Setup.Obsidian is not { IsOn: true } setup)
        {
            return Attempt.Failed(NoteSendReason.NotSetUp);
        }

        if (ObsidianNoteFiles.NormalizeFolder(request.Folder ?? setup.Folder) is not { } folder)
        {
            return Attempt.Failed(NoteSendReason.WriteFailed);
        }

        if (request.Folder is not null && folder != setup.Folder)
        {
            // A setup that cannot be saved still sends this note where the person asked.
            _ = _setup.Save(new(setup with { Folder = folder }));
        }

        if (meeting.Lacks(setup.Parts))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, folder);
        }

        var source = meeting.Source(setup.Parts);
        if (source.Note() is not { } note)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend, folder);
        }

        var noteId = !request.Again && sent.Pending is { } unused ? unused.NoteId : Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes(ObsidianNoteText.Text(note, noteId));
        var pending = new PendingNote(
            noteId, setup.VaultPath, folder, ObsidianNoteFiles.Hash(bytes), source.Hash(), setup.Parts);
        sent = sent with { Pending = pending, Problem = null };
        if (!SentNoteStore.TryWrite(meeting.Directory, sent))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, folder);
        }

        var createFolder = request.CreateFolder || folder.Length == 0 ||
            folder.Equals(ObsidianSetup.DefaultFolder, StringComparison.OrdinalIgnoreCase);
        var name = ObsidianNoteText.FileName(note);
        return await WriteAsync(
            id,
            meeting.Directory,
            sent,
            mayWrite => ObsidianNoteFiles.Create(setup.VaultPath, folder, name, bytes, createFolder, mayWrite))
            .ConfigureAwait(false);
    }

    private async Task<Attempt> UpdateNowAsync(Guid meetingId, bool replaceEdits, CancellationToken cancellationToken)
    {
        if (HasLateWrite(meetingId))
        {
            return Attempt.Failed(NoteSendReason.Unsure);
        }

        if (await LoadAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } meeting)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend);
        }

        if (!SentNoteStore.TryRead(meeting.Directory, out var sent))
        {
            return Attempt.Failed(NoteSendReason.NewerVersion);
        }

        if (sent.Pending is not null)
        {
            sent = await SettleAsync(meetingId, meeting.Directory, sent, cancellationToken).ConfigureAwait(false);
        }

        if (!sent.HasNote)
        {
            return Attempt.Failed(sent.Pending is { Absent: false } ? NoteSendReason.Unsure : NoteSendReason.NoteMissing);
        }

        var folder = FolderOf(sent.VaultPath!, sent.FilePath!);
        if (_setup.Read().Setup.Obsidian is not { IsOn: true } setup)
        {
            return Attempt.Failed(NoteSendReason.NotSetUp, folder);
        }

        if (meeting.Lacks(setup.Parts))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, folder);
        }

        var source = meeting.Source(setup.Parts);
        if (source.Note() is not { } note)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend, folder);
        }

        var (looked, stillThere) = await WithinAsync(
            Task.Run(() => ObsidianVaults.IsVault(sent.VaultPath)), DiskLimit, cancellationToken).ConfigureAwait(false);
        if (!looked)
        {
            return Attempt.Failed(NoteSendReason.TimedOut, folder);
        }

        // A vault that moved is found again where the person set it up anew.
        var vault = stillThere ? sent.VaultPath! : setup.VaultPath;
        var bytes = Encoding.UTF8.GetBytes(ObsidianNoteText.Text(note, sent.NoteId));
        var pending = new PendingNote(
            sent.NoteId, vault, folder, ObsidianNoteFiles.Hash(bytes), source.Hash(), setup.Parts);
        var before = sent;
        sent = sent with { Pending = pending, Problem = null };
        if (!SentNoteStore.TryWrite(meeting.Directory, sent))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, folder);
        }

        return await WriteAsync(
            meetingId,
            meeting.Directory,
            sent,
            mayWrite => ObsidianNoteFiles.Update(
                vault, folder, before.FilePath!, before.NoteId, bytes, before.FileHash!, replaceEdits, _options.Recycle,
                mayWrite))
            .ConfigureAwait(false);
    }

    // Runs a write that the record already calls pending, then writes down how it ended. Past the limit it is
    // TimedOut when nothing was written yet (and now nothing will be), else Unsure.
    private async Task<Attempt> WriteAsync(
        Guid meetingId, string directory, SentNote sent, Func<Func<bool>, NoteSendResult> write)
    {
        const int Looking = 0, Writing = 1, GivenUp = 2;
        var stage = Looking;
        var work = Task.Run(() => write(() => Interlocked.CompareExchange(ref stage, Writing, Looking) == Looking));
        var (finished, result) = await WithinAsync(work, DiskLimit, CancellationToken.None).ConfigureAwait(false);
        var mayStillArrive = false;
        if (!finished)
        {
            mayStillArrive = Interlocked.CompareExchange(ref stage, GivenUp, Looking) != Looking;
            result = ObsidianNoteFiles.Failure(mayStillArrive ? NoteSendReason.Unsure : NoteSendReason.TimedOut);
            if (mayStillArrive)
            {
                lock (_sync)
                {
                    _lateWrites[meetingId] = work;
                }
            }
        }

        var pending = sent.Pending!;
        var folder = result!.FilePath is { } written ? FolderOf(pending.VaultPath, written) : pending.Folder;
        result = result with { Folder = folder };
        if (result.Succeeded)
        {
            return new(SentNoteStore.TryWrite(
                directory, SentNote.Arrived(pending, result.FilePath!, _time.GetUtcNow()))
                    ? result
                    : ObsidianNoteFiles.Failure(NoteSendReason.RecordNotSaved, folder, result.FilePath));
        }

        // Only a write that may still arrive keeps its mark. A conflict is for the person to answer, not a failure.
        _ = SentNoteStore.TryWrite(directory, sent with
        {
            Pending = mayStillArrive ? pending : null,
            Problem = result.Reason is { } reason
                ? new(reason, folder, SecondCopy: sent.HasNote && pending.NoteId != sent.NoteId)
                : null,
        });
        return new(result);
    }

    private static string FolderOf(string vaultPath, string filePath)
    {
        var folder = Path.GetRelativePath(vaultPath, Path.GetDirectoryName(filePath)!);
        return folder == "." ? string.Empty : folder.Replace('\\', '/');
    }
}
