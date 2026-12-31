using System.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.App;

/// <summary>Updates a copy installed from our website: checks, downloads when asked, verifies, and starts the update. Ref: #42.</summary>
/// <remarks>
/// DOWNLOAD, THEN HOLD, THEN VERIFY, THEN LEAVE. <see cref="DownloadAsync"/> runs while the person keeps dictating;
/// <see cref="RequestInstallAsync"/> verifies and unpacks, and the caller holds the session for it. The file stays open
/// from the check until its package is out, so what <see cref="TryStartUpdate"/> installs is what was verified.
/// </remarks>
internal sealed class DirectUpdateService : IAppUpdateService
{
    private readonly DirectUpdateDownloader _downloader;
    private readonly string _updatesDirectory;
    private DirectUpdateOffer? _found;
    private DirectUpdateOffer? _offer;
    private DownloadedSetup? _downloaded;
    private bool _unpacked;

    /// <param name="installedVersion">The version this copy was built with.</param>
    /// <param name="updatesDirectory">Where the downloaded Setup, the package and the updater are kept.</param>
    public DirectUpdateService(string? installedVersion, string updatesDirectory)
    {
        InstalledVersion = installedVersion;
        _updatesDirectory = updatesDirectory;
        _downloader = new DirectUpdateDownloader(
            updatesDirectory,
            Environment.GetEnvironmentVariable(DirectUpdatePolicy.ManifestAddressVariable));
    }

    public bool IsStoreInstalled => false;

    public string? InstalledVersion { get; }

    public string? PackagedAppUserModelTarget => null;

    public async Task<UpdateOperationResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (UpdateUrgencyPolicy.TryCreateUatUpdateResult(
                InstalledVersion,
                Environment.GetEnvironmentVariable(UpdateUrgencyPolicy.UatBehindEnvironmentVariable),
                out var uatResult))
        {
            _found = null;
            return uatResult;
        }

        // A CHECK THAT GOT NO ANSWER LEAVES THE LAST OFFER ALONE: a failed automatic check shows nothing, so the
        // Install button it leaves on the screen must still work.
        if (await _downloader.ReadOfferAsync(cancellationToken).ConfigureAwait(true) is not { } offer)
        {
            _found = _offer;
            return new UpdateOperationResult(UpdateOperationStatus.Failed);
        }

        var result = DirectUpdatePolicy.Decide(InstalledVersion, offer);
        _found = result.CanApply ? offer : null;
        return result;
    }

    /// <summary>Makes what the last check found the update that Install uses.</summary>
    /// <remarks>
    /// CALLED ONLY WHERE THE SCREEN IS TOLD THE SAME ANSWER. A check that ends while an earlier offer downloads is not
    /// shown, so it must not change what the button installs either.
    /// </remarks>
    public void AcceptCheck() => _offer = _found;

    /// <summary>Never: a direct copy installs an update only when the person chooses it.</summary>
    public bool CanSilentlyInstallUpdates() => false;

    /// <summary>Downloads the offered Setup, or finds the one an earlier press downloaded; true when it is there to verify.</summary>
    public async Task<bool> DownloadAsync(CancellationToken cancellationToken)
    {
        _downloaded = null;
        if (_offer is not { } offer)
        {
            return false;
        }

        if (await _downloader.DownloadAsync(offer, cancellationToken).ConfigureAwait(true) is not { } path)
        {
            return false;
        }

        _downloaded = new DownloadedSetup(offer.Version, path);
        return true;
    }

    /// <summary>Verifies the downloaded Setup and unpacks it; <see cref="UpdateOperationStatus.Installing"/> means the update may start.</summary>
    public async Task<UpdateOperationStatus> RequestInstallAsync(
        bool silentOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (silentOnly)
        {
            return UpdateOperationStatus.UpdateAvailable;
        }

        if (Interlocked.Exchange(ref _downloaded, null) is not { } setup ||
            !UpdateUrgencyPolicy.TryParseVersion(InstalledVersion, out var running))
        {
            return UpdateOperationStatus.DownloadFailed;
        }

        // Off the UI thread: Windows may ask over the network whether a certificate was revoked.
        var status = await Task.Run(() => VerifyAndUnpack(setup, running), cancellationToken).ConfigureAwait(true);
        _unpacked = status == UpdateOperationStatus.Installing;
        if (status == UpdateOperationStatus.Unverified)
        {
            _offer = null;
        }

        return status;
    }

    private UpdateOperationStatus VerifyAndUnpack(DownloadedSetup setup, UpdateVersion running)
    {
        using var ours = SignedSetupVerifier.OpenIfOurs(setup.Path, setup.Version, running);
        if (ours is null)
        {
            return UpdateOperationStatus.Unverified;
        }

        return SetupPackage.TryUnpack(ours, PackagePath, UpdaterPath)
            ? UpdateOperationStatus.Installing
            : UpdateOperationStatus.NotInstalled;
    }

    private string PackagePath => Path.Combine(_updatesDirectory, DirectUpdatePolicy.PackageFileName);

    private string UpdaterPath => Path.Combine(_updatesDirectory, DirectUpdatePolicy.UpdaterFileName);

    /// <summary>Starts the updater, which waits for this app to end, installs the update and opens the app again.</summary>
    public bool TryStartUpdate()
    {
        if (!_unpacked)
        {
            return false;
        }

        try
        {
            // The install folder is the one above ours: the updater and the versions stand in it.
            var arguments = DirectUpdatePolicy.ApplyArguments(
                Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) ?? string.Empty,
                PackagePath,
                Environment.ProcessId,
                InstalledVersion);

            // THE UPDATES FOLDER, NOT OURS, as the working folder: the update replaces the folder this app runs from.
            using var process = Process.Start(new ProcessStartInfo(UpdaterPath, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = _updatesDirectory,
            });
            return process is not null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    /// <summary>Deletes the update files this copy no longer needs.</summary>
    public void RemoveLeftovers()
    {
        if (UpdateUrgencyPolicy.TryParseVersion(InstalledVersion, out var running))
        {
            _downloader.RemoveLeftovers(running);
        }
    }

    private sealed record DownloadedSetup(UpdateVersion Version, string Path);
}
