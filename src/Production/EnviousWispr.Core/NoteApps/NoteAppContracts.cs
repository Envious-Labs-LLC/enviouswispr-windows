namespace EnviousWispr.Core.NoteApps;

/// <summary>Which parts of a meeting go into its note.</summary>
public sealed record NoteParts(bool Summary, bool OwnNotes, bool Transcript)
{
    public static NoteParts Default { get; } = new(Summary: true, OwnNotes: true, Transcript: false);

    public bool Any => Summary || OwnNotes || Transcript;
}

/// <param name="VaultPath">The full path of the vault's folder.</param>
/// <param name="Folder">The folder inside the vault, with "/" between levels. Empty is the vault itself.</param>
public sealed record ObsidianSetup(bool IsOn, NoteParts Parts, string VaultPath, string Folder)
{
    public const string DefaultFolder = "Meetings";

    /// <summary>The vault's name, as Obsidian shows it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string VaultName => Path.GetFileName(Path.TrimEndingDirectorySeparator(VaultPath));
}

/// <summary>What the person set up. Null: that app was never set up.</summary>
public sealed record NoteAppsSetup(ObsidianSetup? Obsidian = null)
{
    public static NoteAppsSetup Empty { get; } = new();
}

public enum NoteAppsStoreState
{
    Ready,

    /// <summary>The file was damaged. It is kept aside and the person sets the apps up again.</summary>
    Unreadable,

    /// <summary>A newer version wrote it. It is read and never written over.</summary>
    NewerVersion,
}

public sealed record NoteAppsSetupRead(NoteAppsSetup Setup, NoteAppsStoreState State);

/// <summary>Why a note did not get where it should. A closed list: it is also what the usage count carries.</summary>
public enum NoteSendReason
{
    NotSetUp,
    NothingToSend,
    VaultMissing,
    FolderMissing,
    PlaceReadOnly,
    NoteLocked,
    WriteFailed,
    NoteMissing,
    TimedOut,

    /// <summary>It may or may not have arrived. Nothing is sent again without the person's word.</summary>
    Unsure,

    /// <summary>The note arrived but we could not write down that it did.</summary>
    RecordNotSaved,

    /// <summary>A newer version wrote this meeting's record, or it cannot be read.</summary>
    NewerVersion,
}

public enum NoteSendOutcome
{
    Done,
    Failed,
    Unsure,

    /// <summary>The note was edited in the notes app. Nothing was changed.</summary>
    Conflict,
}

/// <param name="Folder">Where the note is, or was meant to go.</param>
public sealed record NoteSendResult(
    NoteSendOutcome Outcome,
    NoteSendReason? Reason = null,
    string? FilePath = null,
    string? Folder = null)
{
    public bool Succeeded => Outcome == NoteSendOutcome.Done;
}

/// <param name="Folder">The folder the person chose just now; null keeps the saved one. A chosen folder is saved for next time.</param>
/// <param name="CreateFolder">Make a chosen folder that is gone. The default folder is always made.</param>
/// <param name="Again">Send a new note although one was sent or may have been: the person asked for it.</param>
/// <param name="WithoutTranscript">Leave the transcript out this once: the person asked after it was too long.</param>
public sealed record NoteSendRequest(
    Guid MeetingId,
    string? Folder = null,
    bool CreateFolder = false,
    bool Again = false,
    bool WithoutTranscript = false);

public enum NotePageStatus
{
    NotSent,
    Sending,
    Sent,

    /// <summary>The meeting changed after it was sent.</summary>
    ChangedSinceSent,

    /// <summary>The last try did not work. <see cref="NotePageState.Reason"/> says why.</summary>
    Failed,

    /// <summary>A newer version wrote the record: nothing is offered.</summary>
    NewerVersion,
}

/// <summary>What a meeting's page shows about one app.</summary>
/// <param name="CanSend">The app is on and at least one chosen part has text.</param>
/// <param name="HasNote">A note of this meeting is known to be in the app, so it is opened or updated, not sent again.</param>
public sealed record NotePageState(
    NotePageStatus Status,
    bool IsOn,
    bool CanSend,
    bool HasNote,
    string? Folder = null,
    string? FilePath = null,
    NoteSendReason? Reason = null,
    bool FailedSecondCopy = false);

/// <summary>What a usage count may say about a send. Never a path, a folder, a title or any text.</summary>
public sealed record NoteSendEvent(bool IsUpdate, NoteSendOutcome Outcome, NoteSendReason? Reason);

/// <param name="Offer">The vault to put forward: the saved one while it is still a vault, else the first.</param>
public sealed record VaultChoices(IReadOnlyList<string> Vaults, string? Offer);
