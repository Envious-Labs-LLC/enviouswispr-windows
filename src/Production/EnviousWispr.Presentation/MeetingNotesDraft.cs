using System.Collections.Concurrent;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

public enum MeetingNotesStatus
{
    /// <summary>Nothing was typed since the notes were read.</summary>
    Ready,
    Editing,
    Saved,

    /// <summary>The last save did not work. The text is kept and goes out with the next save.</summary>
    Refused,

    /// <summary>There are notes and they could not be read. Nothing typed is taken: it would replace them.</summary>
    Unreadable,
}

/// <summary>
/// The one owner of each meeting's typed notes. The meeting page's box and the recording overlay's card both edit
/// through it, so they show the same text and neither writes over the other. It saves half a second after the last
/// change and when asked to.
/// </summary>
/// <remarks>
/// Used from the window's thread only, but for <see cref="IsSaved"/>. Notes stay open while a box shows them or
/// the disk does not have them yet, and until then the disk is not read again: an older read can never replace
/// newer typing.
/// </remarks>
/// <param name="read">The saved notes, empty when there are none, null when they could not be read.</param>
/// <param name="save">False when nothing was written.</param>
public sealed class MeetingNotesDraft(
    Func<Guid, Task<string?>> read, Func<Guid, string, Task<bool>> save, TimeProvider? time = null)
{
    public static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<Guid, Notes> _open = [];

    // The meetings whose typing is not on the disk. Written on the window's thread, read from any.
    private readonly ConcurrentDictionary<Guid, byte> _unsaved = [];

    /// <summary>A meeting's typing that was not on the disk is there now. Raised on the window's thread.</summary>
    public event Action<Guid>? BecameSaved;

    /// <summary>
    /// False while this meeting's typing waits for its save, is being written or was refused. Any thread may ask.
    /// </summary>
    public bool IsSaved(Guid meetingId) => !_unsaved.ContainsKey(meetingId);

    /// <summary>What a box says about its notes; empty when there is nothing to say.</summary>
    public static string StatusText(MeetingNotesStatus status) => status switch
    {
        MeetingNotesStatus.Editing => Loc.T("Editing..."),
        MeetingNotesStatus.Saved => Loc.T("Saved"),
        MeetingNotesStatus.Refused => Loc.T("Your notes couldn't be saved. They stay here until a save works."),
        MeetingNotesStatus.Unreadable => Loc.T("Your saved notes could not be read."),
        _ => string.Empty,
    };

    /// <summary>Opens a meeting's notes for one box. Dispose the editor when the box shows something else.</summary>
    public async Task<MeetingNotesEditor> OpenAsync(Guid meetingId)
    {
        if (!_open.TryGetValue(meetingId, out var notes))
        {
            _open[meetingId] = notes = new Notes(meetingId);
        }

        var editor = new MeetingNotesEditor(this, notes);
        notes.Editors.Add(editor);
        await ReadAsync(notes).ConfigureAwait(true);
        return editor;
    }

    /// <summary>
    /// Saves what was typed for this meeting, after any save still on its way. Saved also when that earlier save
    /// wrote it; Nothing when there was nothing to write.
    /// </summary>
    public Task<MeetingPageSave> FlushAsync(Guid meetingId) =>
        _open.TryGetValue(meetingId, out var notes) ? FlushAsync(notes) : Task.FromResult(MeetingPageSave.Nothing);

    /// <summary>A meeting whose typed notes are not on the disk: refused, or still being written.</summary>
    /// <remarks>A write on its way counts also when its text was typed back: it may still put the other text there.</remarks>
    public Guid? UnsavedMeetingId =>
        _open.Values.FirstOrDefault(notes => notes.Text != notes.OnDisk || !notes.Writing.IsCompleted)?.MeetingId;

    /// <summary>The last attempt before the app leaves. False when some notes are still not on the disk.</summary>
    public async Task<bool> FlushAllAsync()
    {
        var results = await Task.WhenAll(_open.Values.ToArray().Select(FlushAsync)).ConfigureAwait(true);
        return !results.Contains(MeetingPageSave.Refused);
    }

    /// <summary>The meeting is being deleted: nothing of it is written again.</summary>
    public void Forget(Guid meetingId)
    {
        if (_open.Remove(meetingId, out var notes))
        {
            notes.Forgotten = true;
            _unsaved.TryRemove(meetingId, out _);
        }
    }

    internal void Type(MeetingNotesEditor editor, string boxText)
    {
        var notes = editor.Notes;
        var typed = Normal(boxText);
        // A text box raises its change event later, also for text that was put there for it.
        if (notes.Text is not { } current || notes.Forgotten || typed == editor.Shown)
        {
            return;
        }

        notes.Text = editor.Shown == current ? typed : KeepBoth(current, editor.Shown, typed);
        editor.Shown = typed;
        MarkSaved(notes);
        notes.Status = MeetingNotesStatus.Editing;
        foreach (var box in notes.Editors.ToArray())
        {
            box.RaiseStatusChanged();
            if (box.Shown != notes.Text)
            {
                box.RaiseTextChanged();
            }
        }

        _ = SaveLaterAsync(notes);
    }

    internal Task TryAgainAsync(Notes notes) => notes.Text is null ? ReadAsync(notes) : FlushAsync(notes);

    internal void Close(MeetingNotesEditor editor)
    {
        if (editor.Notes.Editors.Contains(editor))
        {
            editor.TakeFromBox();
            editor.Notes.Editors.Remove(editor);
            _ = FlushAsync(editor.Notes);
        }
    }

    private async Task ReadAsync(Notes notes)
    {
        if (notes.Text is not null)
        {
            return;
        }

        if (notes.Reading.IsCompleted)
        {
            notes.Reading = ReadOnceAsync(notes);
        }

        await notes.Reading.ConfigureAwait(true);
    }

    private async Task ReadOnceAsync(Notes notes)
    {
        string? saved;
        try
        {
            saved = await read(notes.MeetingId).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            saved = null;
        }

        notes.Text = notes.OnDisk = saved is null ? null : Normal(saved);
        SetStatus(notes, saved is null ? MeetingNotesStatus.Unreadable : MeetingNotesStatus.Ready);
        foreach (var box in notes.Editors.ToArray())
        {
            box.RaiseTextChanged();
        }
    }

    private async Task SaveLaterAsync(Notes notes)
    {
        var change = ++notes.Change;
        await Task.Delay(SaveDelay, time ?? TimeProvider.System).ConfigureAwait(true);
        if (change == notes.Change)
        {
            await FlushAsync(notes).ConfigureAwait(true);
        }
    }

    private Task<MeetingPageSave> FlushAsync(Notes notes)
    {
        foreach (var box in notes.Editors.ToArray())
        {
            box.TakeFromBox(); // a box reports its change a moment late
        }

        notes.Change++; // the waiting save is this one
        return notes.Writing = WriteAfterAsync(notes, notes.Writing);
    }

    // One write at a time for each meeting, so an older text never lands after a newer one.
    private async Task<MeetingPageSave> WriteAfterAsync(Notes notes, Task<MeetingPageSave> earlier)
    {
        var before = earlier.IsCompleted ? MeetingPageSave.Nothing : await earlier.ConfigureAwait(true);
        if (notes.Forgotten || notes.Text is not { } text)
        {
            return MeetingPageSave.Nothing;
        }

        var result = before == MeetingPageSave.Saved ? MeetingPageSave.Saved : MeetingPageSave.Nothing;
        if (text != notes.OnDisk)
        {
            notes.IsWriting = true;
            try
            {
                result = await TryWriteAsync(notes.MeetingId, text).ConfigureAwait(true)
                    ? MeetingPageSave.Saved
                    : MeetingPageSave.Refused;
                if (result == MeetingPageSave.Saved)
                {
                    notes.OnDisk = text;
                }
            }
            finally
            {
                notes.IsWriting = false;
                MarkSaved(notes);
            }
        }

        if (notes.Text == text && notes.Status != MeetingNotesStatus.Ready)
        {
            SetStatus(notes, result == MeetingPageSave.Refused ? MeetingNotesStatus.Refused : MeetingNotesStatus.Saved);
        }

        if (notes.Editors.Count == 0 && notes.Text == notes.OnDisk && !notes.Forgotten &&
            _open.TryGetValue(notes.MeetingId, out var current) && ReferenceEquals(current, notes))
        {
            _open.Remove(notes.MeetingId);
        }

        return result;
    }

    // A write on its way counts also when its text was typed back: it may still put the other text there.
    private void MarkSaved(Notes notes)
    {
        if (notes.Forgotten)
        {
            return;
        }

        if (notes.IsWriting || notes.Text != notes.OnDisk)
        {
            _unsaved[notes.MeetingId] = 0;
        }
        else if (_unsaved.TryRemove(notes.MeetingId, out _))
        {
            BecameSaved?.Invoke(notes.MeetingId);
        }
    }

    private async Task<bool> TryWriteAsync(Guid meetingId, string text)
    {
        try
        {
            return await save(meetingId, text).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void SetStatus(Notes notes, MeetingNotesStatus status)
    {
        if (notes.Status == status)
        {
            return;
        }

        notes.Status = status;
        foreach (var box in notes.Editors.ToArray())
        {
            box.RaiseStatusChanged();
        }
    }

    // A box that had not yet taken the other one's words was typed into: its new words go below them.
    private static string KeepBoth(string current, string shown, string typed)
    {
        var limit = Math.Min(shown.Length, typed.Length);
        var start = 0;
        while (start < limit && shown[start] == typed[start])
        {
            start++;
        }

        var end = 0;
        while (end < limit - start && shown[^(end + 1)] == typed[^(end + 1)])
        {
            end++;
        }

        var added = typed[start..^end].Trim('\n');
        return added.Length == 0 ? current : current.Length == 0 ? added : $"{current}\n{added}";
    }

    private static string Normal(string text) => text.ReplaceLineEndings("\n");

    internal sealed class Notes(Guid meetingId)
    {
        public Guid MeetingId { get; } = meetingId;

        /// <summary>Null until the notes could be read.</summary>
        public string? Text { get; set; }

        public string? OnDisk { get; set; }

        public MeetingNotesStatus Status { get; set; }

        public bool Forgotten { get; set; }

        public bool IsWriting { get; set; }

        public int Change { get; set; }

        public Task Reading { get; set; } = Task.CompletedTask;

        public Task<MeetingPageSave> Writing { get; set; } = Task.FromResult(MeetingPageSave.Nothing);

        public List<MeetingNotesEditor> Editors { get; } = [];
    }
}

/// <summary>One box that shows and edits a meeting's notes.</summary>
public sealed class MeetingNotesEditor : IDisposable
{
    private readonly MeetingNotesDraft _draft;

    internal MeetingNotesEditor(MeetingNotesDraft draft, MeetingNotesDraft.Notes notes)
    {
        _draft = draft;
        Notes = notes;
    }

    internal MeetingNotesDraft.Notes Notes { get; }

    /// <summary>The text this box is known to hold.</summary>
    internal string Shown { get; set; } = string.Empty;

    public Guid MeetingId => Notes.MeetingId;

    /// <summary>
    /// What the box holds right now, read before every save and before the box lets go, so the newest words are in
    /// it. Set it once the box shows this meeting; it returns null where the box can no longer be read.
    /// </summary>
    public Func<string?>? BoxText { get; set; }

    public MeetingNotesStatus Status => Notes.Status;

    /// <summary>The notes changed somewhere else: put <see cref="Take"/> into the box.</summary>
    public event Action? TextChanged;

    public event Action? StatusChanged;

    /// <summary>
    /// The text the box must show now. Give what the box holds, so typing whose event is still on its way is kept;
    /// null when the box held nothing of this meeting yet.
    /// </summary>
    public string Take(string? boxText)
    {
        if (boxText is not null)
        {
            Type(boxText);
        }

        return Shown = Notes.Text ?? string.Empty;
    }

    /// <summary>The box's text after a change event.</summary>
    public void Type(string boxText)
    {
        if (Notes.Editors.Contains(this))
        {
            _draft.Type(this, boxText);
        }
    }

    /// <summary>Saves refused notes again, or reads unreadable ones again.</summary>
    public Task TryAgainAsync() => _draft.TryAgainAsync(Notes);

    /// <summary>The box lets go of the notes; what is not saved yet is saved now.</summary>
    public void Dispose() => _draft.Close(this);

    internal void TakeFromBox()
    {
        if (BoxText?.Invoke() is { } text)
        {
            Type(text);
        }
    }

    internal void RaiseTextChanged() => TextChanged?.Invoke();

    internal void RaiseStatusChanged() => StatusChanged?.Invoke();
}
