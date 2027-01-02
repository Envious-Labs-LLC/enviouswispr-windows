using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>Where an app's record of its note lives in a meeting's folder. Each app has its own file.</summary>
internal sealed record NoteRecordFile(string FileName, string Key);

/// <summary>Whether the app is on, which parts of a meeting go into its note, and the place saved as its own.</summary>
/// <param name="OnSince">When it was last turned on. Null: that is not known.</param>
internal sealed record NoteTarget(bool IsOn, NoteParts Parts, NoteClientPlace Place, DateTimeOffset? OnSince);

/// <summary>Where one note is to go.</summary>
/// <param name="Folder">The folder or page as a person reads it; a failure names it.</param>
/// <param name="DraftAsync">Makes the note's text ready under this id. Nothing is written yet.</param>
internal sealed record NotePlace(NoteParts Parts, string Folder, Func<MeetingNote, Guid, Task<NoteDraft>> DraftAsync);

/// <summary>A write made ready.</summary>
/// <param name="Home">The vault or workspace the note goes into; recorded before the write.</param>
/// <param name="Folder">The folder or page in it; recorded before the write.</param>
/// <param name="Hash">The text as it will be sent.</param>
/// <param name="Write">
/// Asks <c>mayWrite</c> before the first write: false means the engine stopped waiting. A throw after it said true
/// counts as unanswered, a throw before it as a failed write.
/// </param>
/// <param name="Title">Recorded with the note, as are the two names to show; all three may stay null.</param>
internal sealed record NoteDraft(
    string Home,
    string Folder,
    string Hash,
    Func<Func<bool>, Task<NoteWritten>> Write,
    string? Title = null,
    string? ShownFolder = null,
    string? ShownHome = null);

/// <summary>How a write ended.</summary>
/// <param name="Hash">What is there now, when the app changes text on the way in. Null: what was sent.</param>
/// <param name="Unanswered">
/// It was sent and no answer says what became of it, so the record stays pending and the note is looked for before
/// another is made. The result is then <see cref="NoteSendReason.Unsure"/>.
/// </param>
internal sealed record NoteWritten(NoteSendResult Result, string? Hash = null, bool Unanswered = false);

/// <summary>What was found of a write whose answer never came.</summary>
/// <param name="ArrivedAt">Where the note is. Null: proven that what was meant to be written is not there.</param>
/// <param name="Hash">What is there now, when that differs from what was sent.</param>
internal sealed record NoteLook(string? ArrivedAt, string? Hash = null);

/// <summary>
/// One notes app: its setup and every read and write outside the meeting. <see cref="NoteSendService"/> decides when
/// any of them happens, keeps the record, and waits no longer than its limits. It calls these off the screen's thread.
/// </summary>
internal interface INoteDestination
{
    /// <summary>The app, as the usage count names it.</summary>
    NoteApp App { get; }

    NoteRecordFile RecordFile { get; }

    /// <summary>
    /// Whether a write left without an answer is looked for when a meeting is only shown. False where looking starts
    /// another program: then it waits for a click.
    /// </summary>
    bool LooksWhenShown { get; }

    /// <summary>Null: never set up.</summary>
    NoteTarget? Target();

    /// <summary>
    /// Why no note could go to this place now, from what this PC knows: nothing is asked of the app. Null: nothing is
    /// known to be in the way.
    /// </summary>
    NoteSendReason? Unavailable(NoteClientPlace place);

    /// <summary>The folder or page the sent note is in, as the page names it.</summary>
    string FolderName(SentNote sent);

    /// <summary>Where a new note goes, or why none can.</summary>
    (NotePlace? Place, NoteSendResult? Refused) PlaceNew(NoteSendRequest request);

    /// <summary>Where the sent note is updated, or why it cannot be.</summary>
    (NotePlace? Place, NoteSendResult? Refused) PlaceUpdate(SentNote sent, bool replaceEdits);

    /// <summary>Looks for the note of a pending write, reading only. Null: it could not be told.</summary>
    Task<NoteLook?> LookForAsync(PendingNote pending, SentNote sent, bool updating);

    /// <summary>Where the sent note is now, reading only. Null: not found.</summary>
    Task<string?> FollowAsync(SentNote sent);

    /// <summary>
    /// Puts the sent note in the app's own trash, or the Recycle Bin, if it is still as we left it. A changed one is a
    /// conflict and stays. <paramref name="mayWrite"/> is asked as for a write.
    /// </summary>
    Task<NoteWritten> RemoveAsync(SentNote sent, Func<bool> mayWrite);
}
