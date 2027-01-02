using System.Text;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// Obsidian: what the person set up, the vaults on this PC, and every read and write of a note's file. Ref: #842.
/// </summary>
/// <remarks>When a note is written, and what is recorded, is decided by <see cref="NoteSendService"/>.</remarks>
public sealed class ObsidianDestination : INoteDestination
{
    private static readonly TimeSpan DiskLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(3);

    private readonly string _roamingDirectory;
    private readonly Func<string, bool> _recycle;
    private readonly TimeProvider _time;
    private readonly NoteAppsSetupStore _setup;

    /// <param name="dataDirectory">Where the app keeps its files; the setup file lives here.</param>
    /// <param name="roamingDirectory">Windows' roaming app data folder, where Obsidian lists its vaults. Empty: no list.</param>
    /// <param name="recycle">Puts a copy of a file in the Recycle Bin and says whether it is there.</param>
    public ObsidianDestination(string dataDirectory, string roamingDirectory, Func<string, bool> recycle)
        : this(dataDirectory, roamingDirectory, recycle, TimeProvider.System)
    {
    }

    internal ObsidianDestination(
        string dataDirectory, string roamingDirectory, Func<string, bool> recycle, TimeProvider time)
    {
        _roamingDirectory = roamingDirectory;
        _recycle = recycle;
        _time = time;
        _setup = new(dataDirectory);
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
    /// chosen in, and the time it was turned on while it stays on. False when it was not saved.
    /// </summary>
    public bool SaveObsidian(string vaultPath, NoteParts parts)
    {
        var setup = _setup.Read().Setup;
        var folder = setup.Obsidian is { } current &&
            string.Equals(current.VaultPath, vaultPath, StringComparison.OrdinalIgnoreCase)
                ? current.Folder
                : ObsidianSetup.DefaultFolder;
        var since = setup.Obsidian is { IsOn: true } on ? on.OnSince : _time.GetUtcNow();
        return SaveSetup(setup with { Obsidian = new(true, parts, vaultPath, folder, since) });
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
                var (_, listed) = await NoteResults.WithinAsync(
                    Task.Run(() => ObsidianVaults.Listed(_roamingDirectory)), LookLimit, _time, cancellationToken)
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
            async () => (await NoteResults.WithinAsync(
                Task.Run(() => ObsidianVaults.Folders(vaultPath)), DiskLimit, _time, cancellationToken)
                .ConfigureAwait(false)).Value,
            cancellationToken);

    NoteApp INoteDestination.App => NoteApp.Obsidian;

    bool INoteDestination.LooksWhenShown => true;

    NoteRecordFile INoteDestination.RecordFile { get; } = new("sent-notes.json", "obsidian");

    /// <summary>A folder of the vault that is set up, for one client or one note. Null: there is no vault yet.</summary>
    public NoteClientPlace? PlaceOf(string folder) =>
        _setup.Read().Setup.Obsidian is { } setup && ObsidianNoteFiles.NormalizeFolder(folder) is { } inside
            ? PlaceOf(setup, inside)
            : null;

    private static NoteClientPlace PlaceOf(ObsidianSetup setup, string folder) =>
        new(NoteApp.Obsidian, setup.VaultPath, setup.VaultName, folder, folder);

    NoteTarget? INoteDestination.Target() =>
        _setup.Read().Setup.Obsidian is { } setup
            ? new(setup.IsOn, setup.Parts, PlaceOf(setup, setup.Folder), setup.OnSince)
            : null;

    // Whether the vault is there is found out by the send, which has a limit for a disk that does not answer.
    NoteSendReason? INoteDestination.Unavailable(NoteClientPlace place) => null;

    string INoteDestination.FolderName(SentNote sent) => FolderOf(sent.VaultPath!, sent.FilePath!);

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceNew(NoteSendRequest request)
    {
        if (_setup.Read().Setup.Obsidian is not { IsOn: true } setup)
        {
            return (null, NoteResults.Failure(NoteSendReason.NotSetUp));
        }

        var vault = request.Place?.Home ?? setup.VaultPath;
        if (ObsidianNoteFiles.NormalizeFolder(request.Place?.Folder ?? request.Folder ?? setup.Folder) is not { } folder)
        {
            return (null, NoteResults.Failure(NoteSendReason.WriteFailed));
        }

        if (request is { Place: null, Folder: not null, KeepAsDefault: true } && folder != setup.Folder)
        {
            // A setup that cannot be saved still sends this note where the person asked.
            _ = _setup.Save(new(setup with { Folder = folder }));
        }

        return (new(request.Parts ?? setup.Parts, folder, (note, noteId) =>
        {
            var bytes = Encoding.UTF8.GetBytes(ObsidianNoteText.Text(note, noteId));
            var createFolder = request.CreateFolder || folder.Length == 0 ||
                folder.Equals(ObsidianSetup.DefaultFolder, StringComparison.OrdinalIgnoreCase);
            var name = ObsidianNoteText.FileName(note);
            return Task.FromResult(new NoteDraft(
                vault,
                folder,
                ObsidianNoteFiles.Hash(bytes),
                mayWrite => Task.FromResult(new NoteWritten(
                    ObsidianNoteFiles.Create(vault, folder, name, bytes, createFolder, mayWrite)))));
        }), null);
    }

    (NotePlace? Place, NoteSendResult? Refused) INoteDestination.PlaceUpdate(SentNote sent, bool replaceEdits)
    {
        var folder = FolderOf(sent.VaultPath!, sent.FilePath!);
        if (_setup.Read().Setup.Obsidian is not { IsOn: true } setup)
        {
            return (null, NoteResults.Failure(NoteSendReason.NotSetUp, folder));
        }

        return (new(setup.Parts, folder, (note, noteId) => Task.Run(() =>
        {
            // A vault that moved is found again where the person set it up anew.
            var vault = ObsidianVaults.IsVault(sent.VaultPath) ? sent.VaultPath! : setup.VaultPath;
            var bytes = Encoding.UTF8.GetBytes(ObsidianNoteText.Text(note, noteId));
            return new NoteDraft(
                vault,
                folder,
                ObsidianNoteFiles.Hash(bytes),
                mayWrite => Task.FromResult(new NoteWritten(ObsidianNoteFiles.Update(
                    vault, folder, sent.FilePath!, sent.NoteId, bytes, sent.FileHash!, replaceEdits, _recycle,
                    mayWrite))));
        })), null);
    }

    Task<NoteLook?> INoteDestination.LookForAsync(PendingNote pending, SentNote sent, bool updating)
    {
        var search = ObsidianNoteFiles.Find(
            pending.VaultPath, pending.Folder, pending.NoteId, updating ? sent.FilePath : null);
        var hash = search.Path is null ? null : ObsidianNoteFiles.TryHash(search.Path);
        if (search.Problem is not null || (search.Path is not null && hash is null))
        {
            return Task.FromResult<NoteLook?>(null);
        }

        // An update has arrived only when the file holds its text; a new note has arrived when it is there at all.
        var arrived = search.Path is not null && (!updating || hash == pending.FileHash);
        return Task.FromResult<NoteLook?>(new(arrived ? search.Path : null));
    }

    Task<string?> INoteDestination.FollowAsync(SentNote sent) =>
        Task.FromResult(ObsidianNoteFiles.Find(
            sent.VaultPath!, FolderOf(sent.VaultPath!, sent.FilePath!), sent.NoteId, sent.FilePath).Path);

    Task<NoteWritten> INoteDestination.RemoveAsync(SentNote sent, Func<bool> mayWrite) =>
        Task.FromResult(new NoteWritten(ObsidianNoteFiles.Remove(
            sent.VaultPath!, FolderOf(sent.VaultPath!, sent.FilePath!), sent.FilePath!, sent.NoteId, sent.FileHash!,
            _recycle, mayWrite)));

    private static string FolderOf(string vaultPath, string filePath)
    {
        var folder = Path.GetRelativePath(vaultPath, Path.GetDirectoryName(filePath)!);
        return folder == "." ? string.Empty : folder.Replace('\\', '/');
    }

    private async Task<bool> LookAsync(string folder, TimeSpan limit, CancellationToken cancellationToken) =>
        (await NoteResults.WithinAsync(
            Task.Run(() => ObsidianVaults.IsVault(folder)), limit, _time, cancellationToken).ConfigureAwait(false)).Value;
}
