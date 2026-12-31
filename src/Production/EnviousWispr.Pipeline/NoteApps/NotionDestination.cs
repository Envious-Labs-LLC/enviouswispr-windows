using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// Notion: the sign-in, what the person set up, the pages of the workspace, and every read and write of a note's
/// page. Ref: #842.
/// </summary>
/// <remarks>When a note is written, and what is recorded, is decided by <see cref="NoteSendService"/>.</remarks>
public sealed class NotionDestination : INoteDestination
{
    /// <param name="dataDirectory">Where the app keeps its files; the setup file lives here.</param>
    /// <param name="secrets">Keeps the sign-in between runs.</param>
    /// <param name="appVersion">Notion gets it with the app's name.</param>
    public NotionDestination(string dataDirectory, INoteSecretStore secrets, string appVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(appVersion);
    }

    public NotionSetupRead ReadSetup() => throw new NotSupportedException();

    public Task<NotionAccount> GetAccountAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Waits for the person to finish in their browser. Cancel it to give up.</summary>
    /// <param name="openBrowser">Opens the sign-in address. The address is never logged.</param>
    public Task<NotionSignInOutcome> SignInAsync(
        Func<Uri, Task> openBrowser, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>The sign-in is gone from this PC either way. False: Notion did not confirm that it ended it.</summary>
    public Task<bool> SignOutAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <param name="search">Null or empty: the pages offered before anything is typed.</param>
    public Task<NotionPages> ListPagesAsync(string? search, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// The "Meetings" page under <paramref name="under"/>, made if it is not there. Null: it could not be confirmed.
    /// </summary>
    public Task<NotionPage?> UsePageAsync(NotionPage under, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>Turns Notion on with this page and these parts. False when it was not saved.</summary>
    public bool SaveNotion(NotionPage page, NoteParts parts) => throw new NotSupportedException();

    /// <summary>False when it was not saved.</summary>
    public bool TurnOffNotion() => throw new NotSupportedException();

    /// <summary>"Delete all data": ends the sign-in, so nothing running can save it again.</summary>
    public Task EndForErasureAsync() => throw new NotSupportedException();

    NoteRecordFile INoteDestination.RecordFile { get; } = new("sent-notes-notion.json", "notion");

    NoteTarget? INoteDestination.Target() => throw new NotSupportedException();

    string INoteDestination.FolderName(SentNote sent) => throw new NotSupportedException();

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceNew(NoteSendRequest request) =>
        throw new NotSupportedException();

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceUpdate(SentNote sent, bool replaceEdits) =>
        throw new NotSupportedException();

    Task<NoteLook?> INoteDestination.LookForAsync(PendingNote pending, SentNote sent, bool updating) =>
        throw new NotSupportedException();

    Task<string?> INoteDestination.FollowAsync(SentNote sent) => throw new NotSupportedException();
}
