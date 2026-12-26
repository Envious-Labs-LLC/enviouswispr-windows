namespace EnviousWispr.Presentation;

public enum MeetingPageSave
{
    Nothing,
    Saved,
    Refused,
}

/// <summary>
/// Which meeting the meeting page's title and notes boxes show, what was drawn into them, and what a refused write
/// left unsaved (#644). The page is one set of boxes for every meeting: a save goes to the meeting that was drawn,
/// never to the one being loaded.
/// </summary>
/// <remarks>
/// TYPED MEANS THE BOX DIFFERS FROM WHAT WAS DRAWN, not that a change event arrived: a text box raises its change
/// event later, also for text the page itself put there.
/// </remarks>
public sealed class MeetingPageEdits(Func<Guid, string, Task> saveTitle, Func<Guid, string, Task> saveNotes)
{
    private readonly Box _title = new(saveTitle);
    private readonly Box _notes = new(saveNotes);

    /// <summary>The meeting in the boxes; null while one loads, and then nothing is saved.</summary>
    public Guid? ShownId { get; private set; }

    /// <summary>False when the shown meeting has notes that could not be read: an empty box would replace them.</summary>
    public bool NotesReadable { get; private set; }

    public void Clear() => ShownId = null;

    /// <summary>A meeting is about to be drawn. The boxes get the text a refused write kept, else the saved text.</summary>
    public (string Title, string Notes) Show(Guid id, string title, string? notes)
    {
        ShownId = id;
        NotesReadable = notes is not null;
        _title.Drawn = title;
        _notes.Drawn = notes ?? string.Empty;
        return (_title.Kept.GetValueOrDefault(id, title), NotesReadable ? _notes.Kept.GetValueOrDefault(id, _notes.Drawn) : string.Empty);
    }

    /// <summary>A reload of the shown meeting: true when the box holds no typing and takes the saved text.</summary>
    public bool TakeSavedTitle(string boxText, string saved)
    {
        if (TitleTyped(boxText))
        {
            return false;
        }

        _title.Drawn = saved;
        return true;
    }

    public bool TakeSavedNotes(string boxText, string? saved)
    {
        if (saved is null || NotesTyped(boxText))
        {
            return false;
        }

        _notes.Drawn = saved;
        NotesReadable = true;
        return true;
    }

    public bool TitleTyped(string boxText) => ShownId is not null && !Same(boxText, _title.Drawn);

    public bool NotesTyped(string boxText) => ShownId is not null && NotesReadable && !Same(boxText, _notes.Drawn);

    public Task<MeetingPageSave> SaveTitleAsync(string boxText) => SaveAsync(_title, ShownId, boxText);

    public Task<MeetingPageSave> SaveNotesAsync(string boxText) => SaveAsync(_notes, NotesReadable ? ShownId : null, boxText);

    /// <summary>The last attempt before the app leaves: what the boxes hold, and every write refused earlier.</summary>
    public async Task SaveEverythingAsync(string titleBox, string notesBox)
    {
        var earlier = new[] { _title, _notes }
            .SelectMany(box => box.Kept.Where(kept => kept.Key != ShownId).Select(kept => (Box: box, Id: kept.Key, Text: kept.Value)))
            .ToArray();
        await SaveTitleAsync(titleBox).ConfigureAwait(true);
        await SaveNotesAsync(notesBox).ConfigureAwait(true);
        foreach (var (box, id, text) in earlier)
        {
            await box.WriteAsync(id, text).ConfigureAwait(true);
        }
    }

    /// <summary>The meeting is being deleted: nothing of it is written again.</summary>
    public void Forget(Guid id)
    {
        _title.Kept.Remove(id);
        _notes.Kept.Remove(id);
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

        if (Same(text, box.Drawn))
        {
            box.Kept.Remove(id);
            return MeetingPageSave.Nothing;
        }

        var result = await box.WriteAsync(id, text).ConfigureAwait(true);
        if (result == MeetingPageSave.Saved && ShownId == id)
        {
            box.Drawn = text;
        }

        return result;
    }

    private static bool Same(string left, string right) =>
        string.Equals(left.ReplaceLineEndings("\n"), right.ReplaceLineEndings("\n"), StringComparison.Ordinal);

    private sealed class Box(Func<Guid, string, Task> save)
    {
        public string Drawn { get; set; } = string.Empty;

        public Dictionary<Guid, string> Kept { get; } = [];

        public async Task<MeetingPageSave> WriteAsync(Guid id, string text)
        {
            try
            {
                await save(id, text).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Kept[id] = text;
                return MeetingPageSave.Refused;
            }

            Kept.Remove(id);
            return MeetingPageSave.Saved;
        }
    }
}
