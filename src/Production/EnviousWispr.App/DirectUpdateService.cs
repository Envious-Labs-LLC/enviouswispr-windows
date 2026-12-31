using System.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.App;

/// <summary>Updates a copy installed from our website: checks, downloads, verifies, and starts the update. Ref: #42.</summary>
/// <remarks>
/// A PRESSED INSTALL DOWNLOADS, THEN HOLDS, THEN VERIFIES, THEN LEAVES. <see cref="DownloadAsync"/> runs while the person
/// keeps dictating; <see cref="RequestInstallAsync"/> verifies and unpacks, and the caller holds the session for it.
/// ONE THAT NOBODY PRESSED VERIFIES FIRST AND HOLDS LAST, in <see cref="PrepareQuietInstallAsync"/>, so somebody who
/// comes back meanwhile can dictate at once. Either way the file stays open from the check until its package is out, so
/// what <see cref="TryStartUpdate"/> installs is what was verified.
///
/// ONE CALLER AT A TIME: the app never lets a pressed install and a quiet one run together.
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

    /// <summary>What Install would install now, or null when nothing newer is known.</summary>
    public DirectUpdateOffer? Offer => _offer;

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
    /// shown, so it must not change what the button installs either. A finished download of another offer is not this one's.
    /// </remarks>
    public void AcceptCheck()
    {
        _offer = _found;
        if (_downloaded?.Offer != _offer)
        {
            _downloaded = null;
        }
    }

    /// <summary>Never: this asks what the Microsoft Store may do. A direct copy's own automatic updates do not go through it.</summary>
    public bool CanSilentlyInstallUpdates() => false;

    /// <summary>Whether the disk has room for the offered version.</summary>
    public bool HasRoomFor(DirectUpdateOffer offer) => _downloader.HasRoomFor(offer);

    /// <summary>Since when the offered Setup is here, whole; null when it is not, or no longer.</summary>
    /// <remarks>THE FILE'S OWN TIME, so a restart does not start the wait anew.</remarks>
    public DateTimeOffset? ReadySince()
    {
        if (_downloaded is not { } setup)
        {
            return null;
        }

        try
        {
            if (File.Exists(setup.Path))
            {
                return new DateTimeOffset(File.GetLastWriteTimeUtc(setup.Path));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not readable is not ready.
        }

        _downloaded = null;
        return null;
    }

    /// <summary>Counts the wait for a quiet moment from now, because the person turned automatic updates on.</summary>
    /// <remarks>Without this, a version that was given up for waiting too long would be given up again a minute later.</remarks>
    public void RestartWait()
    {
        if (_offer is not { } offer)
        {
            return;
        }

        try
        {
            var path = Path.Combine(_updatesDirectory, DirectUpdatePolicy.SetupFileName(offer.Version));
            if (File.Exists(path))
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The wait then goes on from the old time.
        }
    }

    /// <summary>Downloads the offered Setup, or finds the one downloaded earlier; true when it is there to verify.</summary>
    public async Task<bool> DownloadAsync(CancellationToken cancellationToken)
    {
        _downloaded = null;
        if (_offer is not { } offer)
        {
            return false;
        }

        // A look may have been accepted meanwhile, and what came is then not what the screen offers.
        if (await _downloader.DownloadAsync(offer, cancellationToken).ConfigureAwait(true) is not { } path ||
            _offer != offer)
        {
            return false;
        }

        _downloaded = new DownloadedSetup(offer, path);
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

        var status = await VerifyAndUnpackAsync(setup, running, cancellationToken).ConfigureAwait(true);
        if (status == UpdateOperationStatus.Unverified)
        {
            _offer = null;
        }

        return status;
    }

    /// <summary>The same for an install nobody pressed. The finished download is kept, because the moment may pass and come again.</summary>
    /// <remarks>
    /// THE OFFER STAYS WHATEVER THE ANSWER, so that a version automatic updates give up on can still be installed with the
    /// button. A file that is not ours was deleted, and the button downloads it anew.
    /// </remarks>
    public async Task<UpdateOperationStatus> PrepareQuietInstallAsync(CancellationToken cancellationToken)
    {
        if (_downloaded is not { } setup ||
            !UpdateUrgencyPolicy.TryParseVersion(InstalledVersion, out var running))
        {
            return UpdateOperationStatus.DownloadFailed;
        }

        var status = await VerifyAndUnpackAsync(setup, running, cancellationToken).ConfigureAwait(true);
        if (status == UpdateOperationStatus.Unverified)
        {
            _downloaded = null;
        }

        return status;
    }

    /// <summary>Off the UI thread: Windows may ask over the network whether a certificate was revoked.</summary>
    private async Task<UpdateOperationStatus> VerifyAndUnpackAsync(
        DownloadedSetup setup,
        UpdateVersion running,
        CancellationToken cancellationToken)
    {
        _unpacked = false;
        var status = await Task.Run(() => VerifyAndUnpack(setup, running), cancellationToken).ConfigureAwait(true);
        _unpacked = status == UpdateOperationStatus.Installing;
        return status;
    }

    private UpdateOperationStatus VerifyAndUnpack(DownloadedSetup setup, UpdateVersion running)
    {
        using var ours = SignedSetupVerifier.OpenIfOurs(setup.Path, setup.Offer.Version, running);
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
    /// <param name="inBackground">Nobody is at the PC: the updater shows nothing, and the app comes back without its window.</param>
    public bool TryStartUpdate(bool inBackground)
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
                InstalledVersion,
                inBackground);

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

    private sealed record DownloadedSetup(DirectUpdateOffer Offer, string Path);
}
