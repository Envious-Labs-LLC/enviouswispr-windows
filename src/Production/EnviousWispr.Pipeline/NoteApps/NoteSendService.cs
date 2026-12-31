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
public sealed class NoteSendService : INoteSendService
{
    private readonly NoteSendOptions _options;

    public NoteSendService(NoteSendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public NoteAppsSetupRead ReadSetup() => new(NoteAppsSetup.Empty, NoteAppsStoreState.Ready);

    public bool SaveSetup(NoteAppsSetup setup) => false;

    public Task<IReadOnlyList<string>> FindVaultsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<bool> IsVaultAsync(string folder, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<IReadOnlyList<string>?> ListFoldersAsync(string vaultPath, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    public Task<NotePageState> GetStateAsync(Guid meetingId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new NotePageState(NotePageStatus.NotSent, IsOn: false, CanSend: false, HasNote: false));

    public Task<NoteSendResult> SendAsync(NoteSendRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(new NoteSendResult(NoteSendOutcome.Failed, NoteSendReason.NotSetUp));

    public Task<NoteSendResult> UpdateAsync(Guid meetingId, bool replaceEdits, CancellationToken cancellationToken = default) =>
        Task.FromResult(new NoteSendResult(NoteSendOutcome.Failed, NoteSendReason.NotSetUp));

    public Task<IDisposable> HoldAsync(Guid? meetingId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IDisposable>(new Nothing());

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
