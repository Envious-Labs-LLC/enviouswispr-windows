using System.Text;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <param name="Meetings">The meetings, their notes and summaries. A meeting's send record lives in its folder.</param>
/// <param name="Report">Counts one finished send.</param>
public sealed record NoteSendOptions(IMeetingStore Meetings, Action<NoteSendEvent> Report);

/// <summary>The one way a meeting note leaves the app for a notes app. Ref: #842.</summary>
/// <remarks>
/// Every call may be made from the screen's thread: it reads and writes off it, comes back within its own time
/// limit, and reports a failure as a result instead of throwing.
/// The record says a write is pending before anything is written outside, so after a crash or a lost answer the
/// note is looked for before a second one is made. Everything asked for one meeting runs in order.
/// One of these serves one app; what is particular to that app is its <see cref="INoteDestination"/>.
/// </remarks>
public sealed class NoteSendService
{
    private static readonly TimeSpan DiskLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(3);

    private readonly NoteSendOptions _options;
    private readonly TimeProvider _time;
    private readonly INoteDestination _destination;
    private readonly SentNoteStore _records;

    // All four are guarded by _sync.
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Task> _lanes = [];
    private readonly List<Guid> _sending = [];
    private readonly Dictionary<Guid, Task> _lateWrites = [];
    private readonly List<Guid?> _holds = [];

    public NoteSendService(NoteSendOptions options, ObsidianDestination obsidian)
        : this(options, obsidian, TimeProvider.System)
    {
    }

    public NoteSendService(NoteSendOptions options, NotionDestination notion)
        : this(options, notion, TimeProvider.System)
    {
    }

    public NoteSendService(NoteSendOptions options, OneNoteDestination oneNote)
        : this(options, oneNote, TimeProvider.System)
    {
    }

    internal NoteSendService(NoteSendOptions options, INoteDestination destination, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(destination);
        _options = options;
        _destination = destination;
        _records = new(destination.RecordFile);
        _time = time;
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
            new(NoteResults.Failure(reason, folder));
    }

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
    public Task<NoteSendResult> UpdateAsync(
        Guid meetingId,
        bool replaceEdits,
        bool withoutTranscript = false,
        CancellationToken cancellationToken = default) =>
        AttemptAsync(
            meetingId,
            isUpdate: true,
            () => UpdateNowAsync(meetingId, replaceEdits, withoutTranscript, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Shows the sent note in its app, for an app whose notes have no address to open. Nothing is written or
    /// recorded.
    /// </summary>
    public Task<NoteSendResult> OpenAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.Run(
            async () => _destination is OneNoteDestination oneNote &&
                await LoadAsync(meetingId, cancellationToken).ConfigureAwait(false) is { } meeting &&
                _records.TryRead(meeting.Directory, out var sent) && sent.HasNote
                    ? await oneNote.ShowAsync(sent).ConfigureAwait(false)
                    : NoteResults.Failure(NoteSendReason.NoteMissing),
            cancellationToken);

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
        var refused = NoteResults.Failure(NoteSendReason.WriteFailed);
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
            _options.Report(new(isUpdate, result.Outcome, result.Reason, _destination.App));
        }
        catch (Exception)
        {
            // A count that fails must not turn a sent note into an error.
        }
    }

    private Task<(bool Finished, T? Value)> WithinAsync<T>(Task<T> work, TimeSpan limit, CancellationToken cancellationToken) =>
        NoteResults.WithinAsync(work, limit, _time, cancellationToken);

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

            var summary = await store.TryLoadSummaryAsync(meetingId, cancellationToken).ConfigureAwait(false);
            string? notes = null;
            try
            {
                notes = await store.LoadNotesAsync(meetingId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                // Left null: a note without them would lose them unsaid.
            }

            return new(record, notes, summary, store.GetMeetingDirectory(meetingId));
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return null;
        }
    }

    private async Task<NotePageState> StateAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var setup = _destination.Target();
        var isOn = setup?.IsOn == true;
        if (await LoadAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } meeting)
        {
            return new(NotePageStatus.NotSent, isOn, CanSend: false, HasNote: false);
        }

        if (!_records.TryRead(meeting.Directory, out var sent))
        {
            return new(NotePageStatus.NewerVersion, isOn, CanSend: false, HasNote: false, Reason: NoteSendReason.NewerVersion);
        }

        bool sending;
        lock (_sync)
        {
            sending = _sending.Contains(meetingId);
        }

        // A write left without an answer is looked for now, so the page can say what became of it.
        if (!sending && sent.Pending is { Absent: false } && _destination.LooksWhenShown &&
            InLaneAsync(
                meetingId,
                async () => _records.TryRead(meeting.Directory, out var latest) && latest.Pending is not null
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
        var folder = sent.HasNote ? _destination.FolderName(sent) : null;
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

    // What became of a write whose answer never came. It is looked for; nothing is written there.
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
            Task.Run(() => _destination.LookForAsync(pending, sent, updating)), DiskLimit, cancellationToken)
            .ConfigureAwait(false);
        if (!finished || look is null)
        {
            return sent;
        }

        var settled = look.ArrivedAt is { } path
            ? SentNote.Arrived(pending with { FileHash = look.Hash ?? pending.FileHash }, path, _time.GetUtcNow())
            : updating ? sent with { Pending = null, Problem = null }
            : sent with { Pending = pending with { Absent = true }, Problem = null };
        _ = _records.TryWrite(directory, settled);
        return settled;
    }

    // Where the sent note is now, reading only; a note that is nowhere keeps its old place.
    private async Task<SentNote> FollowAsync(string directory, SentNote known, CancellationToken cancellationToken)
    {
        if (!_records.TryRead(directory, out var sent) || !sent.HasNote || sent.Pending is not null)
        {
            return known;
        }

        var (finished, path) = await WithinAsync(
            Task.Run(() => _destination.FollowAsync(sent)), LookLimit, cancellationToken).ConfigureAwait(false);
        if (!finished || path is null || path == sent.FilePath)
        {
            return sent;
        }

        var moved = sent with { FilePath = path };
        _ = _records.TryWrite(directory, moved);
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

        if (!_records.TryRead(meeting.Directory, out var sent))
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
                    NoteSendOutcome.Done,
                    FilePath: sent.FilePath,
                    Folder: _destination.FolderName(sent));
                return new(done, Counted: !hadNote);
            }

            if (sent.Pending is { Absent: false })
            {
                return Attempt.Failed(NoteSendReason.Unsure, sent.Pending.ShownFolder ?? sent.Pending.Folder);
            }
        }

        else if (!_destination.LooksWhenShown && sent.Pending is { Absent: false } unanswered &&
            (!sent.HasNote || sent.NoteId != unanswered.NoteId))
        {
            // Nothing has looked for this write yet, and it may be there: looking comes before a second note.
            sent = await SettleAsync(id, meeting.Directory, sent, cancellationToken).ConfigureAwait(false);
            if (sent.Pending is null && sent.HasNote && sent.NoteId == unanswered.NoteId)
            {
                return new(new NoteSendResult(
                    NoteSendOutcome.Done,
                    FilePath: sent.FilePath,
                    Folder: _destination.FolderName(sent)));
            }
        }

        var (place, refused) = _destination.PlaceNew(request);
        if (place is null)
        {
            return new(refused!);
        }

        var parts = request.WithoutTranscript ? place.Parts with { Transcript = false } : place.Parts;
        if (meeting.Lacks(parts))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, place.Folder);
        }

        var source = meeting.Source(parts);
        if (source.Note() is not { } note)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend, place.Folder);
        }

        var noteId = !request.Again && sent.Pending is { } unused ? unused.NoteId : Guid.NewGuid();
        var (drafted, draft) = await WithinAsync(place.DraftAsync(note, noteId), DiskLimit, cancellationToken)
            .ConfigureAwait(false);
        if (!drafted)
        {
            return Attempt.Failed(NoteSendReason.TimedOut, place.Folder);
        }

        var pending = Pending(noteId, draft!, source, parts);
        sent = sent with { Pending = pending, Problem = null };
        if (!_records.TryWrite(meeting.Directory, sent))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, place.Folder);
        }

        return await WriteAsync(id, meeting.Directory, sent, draft!.Write).ConfigureAwait(false);
    }

    private async Task<Attempt> UpdateNowAsync(
        Guid meetingId, bool replaceEdits, bool withoutTranscript, CancellationToken cancellationToken)
    {
        if (HasLateWrite(meetingId))
        {
            return Attempt.Failed(NoteSendReason.Unsure);
        }

        if (await LoadAsync(meetingId, cancellationToken).ConfigureAwait(false) is not { } meeting)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend);
        }

        if (!_records.TryRead(meeting.Directory, out var sent))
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

        var (place, refused) = _destination.PlaceUpdate(sent, replaceEdits);
        if (place is null)
        {
            return new(refused!);
        }

        var parts = withoutTranscript ? place.Parts with { Transcript = false } : place.Parts;
        if (meeting.Lacks(parts))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, place.Folder);
        }

        var source = meeting.Source(parts);
        if (source.Note() is not { } note)
        {
            return Attempt.Failed(NoteSendReason.NothingToSend, place.Folder);
        }

        var (drafted, draft) = await WithinAsync(place.DraftAsync(note, sent.NoteId), DiskLimit, cancellationToken)
            .ConfigureAwait(false);
        if (!drafted)
        {
            return Attempt.Failed(NoteSendReason.TimedOut, place.Folder);
        }

        var pending = Pending(sent.NoteId, draft!, source, parts);
        sent = sent with { Pending = pending, Problem = null };
        if (!_records.TryWrite(meeting.Directory, sent))
        {
            return Attempt.Failed(NoteSendReason.WriteFailed, place.Folder);
        }

        return await WriteAsync(meetingId, meeting.Directory, sent, draft!.Write).ConfigureAwait(false);
    }

    private static PendingNote Pending(Guid noteId, NoteDraft draft, MeetingNoteSource source, NoteParts parts) => new(
        noteId,
        draft.Home,
        draft.Folder,
        draft.Hash,
        source.Hash(),
        parts,
        Title: draft.Title,
        ShownFolder: draft.ShownFolder,
        ShownHome: draft.ShownHome);

    // Runs a write that the record already calls pending, then writes down how it ended. Past the limit it is
    // TimedOut when nothing was written yet (and now nothing will be), else Unsure.
    private async Task<Attempt> WriteAsync(
        Guid meetingId, string directory, SentNote sent, Func<Func<bool>, Task<NoteWritten>> write)
    {
        const int Looking = 0, Writing = 1, GivenUp = 2;
        var stage = Looking;
        var work = Task.Run(async () =>
        {
            try
            {
                return await write(() => Interlocked.CompareExchange(ref stage, Writing, Looking) == Looking)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Thrown after the write was allowed, the note may be there all the same.
                var mayBeThere = Volatile.Read(ref stage) == Writing;
                return new NoteWritten(
                    NoteResults.Failure(mayBeThere ? NoteSendReason.Unsure : NoteSendReason.WriteFailed),
                    Unanswered: mayBeThere);
            }
        });
        var (finished, written) = await WithinAsync(work, DiskLimit, CancellationToken.None).ConfigureAwait(false);
        var mayStillArrive = written?.Unanswered == true;
        var result = written?.Result;
        if (!finished)
        {
            mayStillArrive = Interlocked.CompareExchange(ref stage, GivenUp, Looking) != Looking;
            result = NoteResults.Failure(mayStillArrive ? NoteSendReason.Unsure : NoteSendReason.TimedOut);
            if (mayStillArrive)
            {
                lock (_sync)
                {
                    _lateWrites[meetingId] = work;
                }
            }
        }

        var pending = sent.Pending!;
        // The destination's own name stands: it may name something else than the folder, such as a workspace.
        var folder = result!.Folder ?? (result.FilePath is { } address
            ? _destination.FolderName(SentNote.Arrived(pending, address, _time.GetUtcNow()))
            : pending.ShownFolder ?? pending.Folder);
        result = result with { Folder = folder };
        if (result.Succeeded)
        {
            var arrived = pending with { FileHash = written?.Hash ?? pending.FileHash };
            return new(_records.TryWrite(
                directory, SentNote.Arrived(arrived, result.FilePath!, _time.GetUtcNow()))
                    ? result
                    : NoteResults.Failure(NoteSendReason.RecordNotSaved, folder, result.FilePath));
        }

        // Only a write that may still arrive keeps its mark. A conflict is for the person to answer, not a failure.
        _ = _records.TryWrite(directory, sent with
        {
            Pending = mayStillArrive ? pending : null,
            // A missing or unreadable sign-in is a fact about the sign-in, not about this meeting's note.
            Problem = result.Reason is { } reason and not (NoteSendReason.SignedOut or NoteSendReason.SignInUnreadable)
                ? new(reason, folder, SecondCopy: sent.HasNote && pending.NoteId != sent.NoteId)
                : null,
        });
        return new(result);
    }
}
