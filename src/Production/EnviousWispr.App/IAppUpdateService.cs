using EnviousWispr.Core.Distribution;

namespace EnviousWispr.App;

/// <summary>Where this copy's updates come from: the Microsoft Store, or our website for a direct copy. Ref: #42.</summary>
internal interface IAppUpdateService
{
    /// <summary>Whether this copy has package identity, and so came from the Store (or a sideloaded test package).</summary>
    bool IsStoreInstalled { get; }

    /// <summary>The installed version, or null when this copy cannot be updated.</summary>
    string? InstalledVersion { get; }

    /// <summary>The activation target for relaunching an updated Store package, or null for any other copy.</summary>
    string? PackagedAppUserModelTarget { get; }

    /// <summary>Looks for a newer version. Read-only: nothing is downloaded or applied, so it needs no session hold.</summary>
    Task<UpdateOperationResult> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether an update can be installed without asking the person.</summary>
    bool CanSilentlyInstallUpdates();

    /// <summary>Asks for the install of what the last check found. The caller holds the session.</summary>
    Task<UpdateOperationStatus> RequestInstallAsync(
        bool silentOnly = false,
        CancellationToken cancellationToken = default);
}
