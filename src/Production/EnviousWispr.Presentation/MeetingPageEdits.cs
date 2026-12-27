namespace EnviousWispr.Presentation;

public enum MeetingPageSave
{
    Nothing,
    Saved,
    Refused,
}

/// <summary>
/// Which meeting the meeting page's title and notes boxes show, what was drawn into them, and what the disk may not
/// have yet (#644). The page is one set of boxes for every meeting: a save goes to the meeting that was drawn,
/// never to the one being loaded.
/// </summary>
/// <remarks>
/// TYPED MEANS THE BOX DIFFERS FROM WHAT IT SHOULD SHOW, not that a change event arrived: a text box raises its
/// change event later, also for text the page itself put there. What it should show is the text of a write that is
/// still on its way or was refused, else the text drawn from the disk.
/// </remarks>
/// <param name="saveTitle">False when nothing was written.</param>
/// <param name="saveNotes">False when nothing was written.</param>
public sealed class MeetingPageEdits(Func<Guid, string, Task<bool>> saveTitle, Func<Guid, string, Task<bool>> saveNotes)
{
    private readonly Box _title = new(saveTitle);
    private readonly Box _notes = new(saveNotes);

    /// <summary>The meeting in the boxes; null while one loads, and then nothing is saved.</summary>
    public Guid? ShownId { get; private set; }

    /// <summary>False when the shown meeting has notes that could not be read: an empty box would replace them.</summary>
    public bool NotesReadable { get; private set; }

    public void Clear() => ShownId = null;

    /// <summary>A meeting is about to be drawn. Returns what its boxes take.</summary>
    public (string Title, string Notes) Show(Guid id, string title, string? notes)
    {
        ShownId = id;
        NotesReadable = notes is not null;
        _title.Drawn = title;
        _notes.Drawn = notes ?? string.Empty;
        return (_title.Expected(id), NotesReadable ? _notes.Expected(id) : string.Empty);
    }

    /// <summary>A reload of the shown meeting: the text the title box takes, or null to leave the typing in it.</summary>
    public string? TakeSavedTitle(string boxText, string saved)
    {
        if (ShownId is not { } id || TitleTyped(boxText))
        {
            return null;
        }

        _title.Drawn = saved;
        return _title.Expected(id);
    }

    /// <summary>The same for notes. Notes that can be read again bring back what was refused meanwhile.</summary>
    public string? TakeSavedNotes(string boxText, string? saved)
    {
        if (ShownId is not { } id || saved is null || NotesTyped(boxText))
        {
            return null;
        }

        NotesReadable = true;
        _notes.Drawn = saved;
        return _notes.Expected(id);
    }

    public bool TitleTyped(string boxText) => ShownId is { } id && !Same(boxText, _title.Expected(id));

    public bool NotesTyped(string boxText) => NotesReadable && ShownId is { } id && !Same(boxText, _notes.Expected(id));

    public Task<MeetingPageSave> SaveTitleAsync(string boxText) => SaveAsync(_title, ShownId, boxText);

    public async Task<MeetingPageSave> SaveNotesAsync(string boxText)
    {
        if (NotesReadable || ShownId is not { } id)
        {
            return await SaveAsync(_notes, ShownId, boxText).ConfigureAwait(true);
        }

        // Nothing is written from a locked box, but words kept for this meeting are still not on the disk.
        return _notes.Latest.TryGetValue(id, out var kept) && !await kept.Written.ConfigureAwait(true)
            ? MeetingPageSave.Refused
            : MeetingPageSave.Nothing;
    }

    /// <summary>The last attempt before the app leaves: what the boxes hold, and every write that has not succeeded.</summary>
    public async Task SaveEverythingAsync(string titleBox, string notesBox)
    {
        var others = new[] { _title, _notes }
            .SelectMany(box => box.Latest.Where(latest => latest.Key != ShownId).Select(latest => (Box: box, Id: latest.Key, Attempt: latest.Value)))
            .ToArray();
        await SaveTitleAsync(titleBox).ConfigureAwait(true);
        await SaveNotesAsync(notesBox).ConfigureAwait(true);
        foreach (var (box, id, attempt) in others)
        {
            if (!await attempt.Written.ConfigureAwait(true))
            {
                await box.Write(id, attempt.Text).Written.ConfigureAwait(true);
            }
        }
    }

    /// <summary>The name was written elsewhere: a draft of it the page could not save is not written over it.</summary>
    public void ForgetTitle(Guid id) => _title.Latest.Remove(id);

    /// <summary>The meeting is being deleted: nothing of it is written again.</summary>
    public void Forget(Guid id)
    {
        _title.Latest.Remove(id);
        _notes.Latest.Remove(id);
        if (ShownId == id)
        {
            ShownId = null;
        }
    }

    private async Task<MeetingPageSave> SaveAsync(Box box, Guid? shown, string text)
    {
        if (shown is not { } id)
        {
            return MeetingPageSave.Nothing;
        }

        var attempt = box.OnItsWay(id);
        if (attempt is null && Same(text, box.Drawn))
        {
            box.Latest.Remove(id); // back to what the disk has: a refused draft is dropped
            return MeetingPageSave.Nothing;
        }

        if (attempt is null || !Same(text, attempt.Text))
        {
            attempt = box.Write(id, text);
        }

        if (!await attempt.Written.ConfigureAwait(true))
        {
            return MeetingPageSave.Refused;
        }

        if (ShownId == id)
        {
            box.Drawn = text; // on the disk now, also when a later write is still out
        }

        return MeetingPageSave.Saved;
    }

    private static bool Same(string left, string right) =>
        string.Equals(left.ReplaceLineEndings("\n"), right.ReplaceLineEndings("\n"), StringComparison.Ordinal);

    private sealed record Attempt(string Text, Task<bool> Written);

    private sealed class Box(Func<Guid, string, Task<bool>> save)
    {
        public string Drawn { get; set; } = string.Empty;

        /// <summary>The latest write for each meeting; one that has not succeeded is text the disk may not have.</summary>
        public Dictionary<Guid, Attempt> Latest { get; } = [];

        public string Expected(Guid id) =>
            Latest.TryGetValue(id, out var attempt) && !(attempt.Written.IsCompletedSuccessfully && attempt.Written.Result)
                ? attempt.Text
                : Drawn;

        public Attempt? OnItsWay(Guid id) =>
            Latest.TryGetValue(id, out var attempt) && !attempt.Written.IsCompleted ? attempt : null;

        public Attempt Write(Guid id, string text) => Latest[id] = new Attempt(text, TryWriteAsync(id, text));

        private async Task<bool> TryWriteAsync(Guid id, string text)
        {
            try
            {
                return await save(id, text).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
