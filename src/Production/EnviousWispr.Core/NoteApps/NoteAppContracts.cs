namespace EnviousWispr.Core.NoteApps;

/// <summary>A notes app a meeting note can be sent to.</summary>
public enum NoteApp
{
    Obsidian,
    Notion,
    OneNote,
}

/// <summary>Which parts of a meeting go into its note.</summary>
public sealed record NoteParts(bool Summary, bool OwnNotes, bool Transcript)
{
    public static NoteParts Default { get; } = new(Summary: true, OwnNotes: true, Transcript: false);

    public bool Any => Summary || OwnNotes || Transcript;
}

/// <param name="VaultPath">The full path of the vault's folder.</param>
/// <param name="Folder">The folder inside the vault, with "/" between levels. Empty is the vault itself.</param>
/// <param name="OnSince">When it was last turned on. Null: a version that did not keep this turned it on.</param>
public sealed record ObsidianSetup(
    bool IsOn,
    NoteParts Parts,
    string VaultPath,
    string Folder,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? OnSince = null)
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

/// <param name="WorkspaceId">The workspace the page is in. Nothing is sent while signed in to another one.</param>
/// <param name="PageId">The page meeting notes go under.</param>
/// <param name="OnSince">When it was last turned on. Null: a version that did not keep this turned it on.</param>
public sealed record NotionSetup(
    bool IsOn,
    NoteParts Parts,
    string WorkspaceId,
    string WorkspaceName,
    string PageId,
    string PageName,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? OnSince = null);

/// <param name="Setup">Null: Notion was never set up, or the file cannot be read.</param>
public sealed record NotionSetupRead(NotionSetup? Setup, NoteAppsStoreState State);

/// <param name="SignInEndsAt">When Notion asks for a new sign-in. Null: not signed in.</param>
/// <param name="WorkspaceId">The signed-in workspace, to compare with the saved one. Null: not signed in.</param>
/// <param name="Unreadable">
/// A sign-in is stored but cannot be read now. It is kept, so this is not the same as signed out.
/// </param>
public sealed record NotionAccount(
    bool SignedIn,
    string? WorkspaceName,
    DateTimeOffset? SignInEndsAt,
    string? WorkspaceId = null,
    bool Unreadable = false)
{
    /// <summary>The page asks for a new sign-in this long before <see cref="SignInEndsAt"/>.</summary>
    public static TimeSpan AskAgainBefore { get; } = TimeSpan.FromDays(14);
}

/// <param name="Under">The name of the page it is under; null when it has none or that is not known.</param>
public sealed record NotionPage(string Id, string Title, string? Under);

/// <param name="Pages">Null: they could not be read. Empty: none was found.</param>
public sealed record NotionPages(IReadOnlyList<NotionPage>? Pages);

/// <summary>The page that notes go under, or why it could not be confirmed. One of the two is null.</summary>
public sealed record NotionPageMade(NotionPage? Page, NoteSendReason? Reason);

/// <summary>How a sign-in in the browser ended.</summary>
public enum NotionSignInOutcome
{
    Done,

    /// <summary>The person did not allow the app.</summary>
    Denied,

    /// <summary>No answer came back, it was given up, or Notion refused it.</summary>
    NotFinished,

    /// <summary>Signed in, but Windows did not keep the sign-in.</summary>
    StoreFailed,

    /// <summary>The workspace's admin does not allow the app.</summary>
    NotAllowed,
}

/// <summary>The section meeting notes go into. Paths stay the same across a reopen; OneNote's ids do not.</summary>
/// <param name="OnSince">When it was last turned on. Null: a version that did not keep this turned it on.</param>
public sealed record OneNoteSetup(
    bool IsOn,
    NoteParts Parts,
    string NotebookPath,
    string NotebookName,
    string SectionPath,
    string SectionName,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? OnSince = null);

/// <param name="Setup">Null: OneNote was never set up, or the file cannot be read.</param>
public sealed record OneNoteSetupRead(OneNoteSetup? Setup, NoteAppsStoreState State);

/// <summary>A section of a notebook that is open in OneNote.</summary>
public sealed record OneNoteSection(string NotebookPath, string NotebookName, string SectionPath, string SectionName);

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

    /// <summary>There is no Notion sign-in, or Notion ended it.</summary>
    SignedOut,

    /// <summary>The workspace's admin does not allow the app.</summary>
    NotAllowed,

    /// <summary>The note, or the chosen page, is in a workspace other than the one signed in to.</summary>
    OtherWorkspace,

    /// <summary>The note's page holds other pages or databases, which replacing its text would remove.</summary>
    HasOtherPages,

    /// <summary>The note is longer than the app takes in one piece.</summary>
    TooLong,

    /// <summary>The saved Notion sign-in cannot be read or kept now. It is not deleted for that.</summary>
    SignInUnreadable,

    /// <summary>The app to send to is not on this PC.</summary>
    AppMissing,
}

public enum NoteSendOutcome
{
    Done,
    Failed,
    Unsure,

    /// <summary>The note was edited in the notes app. Nothing was changed.</summary>
    Conflict,
}

/// <param name="FilePath">The note's address in the app: a file's full path, or a Notion page's id.</param>
/// <param name="Folder">
/// Where the note is, or was meant to go: a folder or a page's name. For
/// <see cref="NoteSendReason.OtherWorkspace"/> it is the workspace's name.
/// </param>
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
/// <param name="KeepAsDefault">False: <paramref name="Folder"/> is for this note only, and the saved one stays.</param>
/// <param name="Place">
/// A place of this app for this note only, such as a client's. The saved place stays and <paramref name="Folder"/> is
/// not read.
/// </param>
/// <param name="Parts">The parts for this note only; null takes the saved ones.</param>
public sealed record NoteSendRequest(
    Guid MeetingId,
    string? Folder = null,
    bool CreateFolder = false,
    bool Again = false,
    bool WithoutTranscript = false,
    bool KeepAsDefault = true,
    NoteClientPlace? Place = null,
    NoteParts? Parts = null);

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
public sealed record NoteSendEvent(
    bool IsUpdate,
    NoteSendOutcome Outcome,
    NoteSendReason? Reason,
    NoteApp App = NoteApp.Obsidian);

/// <param name="Offer">The vault to put forward: the saved one while it is still a vault, else the first.</param>
public sealed record VaultChoices(IReadOnlyList<string> Vaults, string? Offer);
