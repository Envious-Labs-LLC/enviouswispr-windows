using System.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.App;

/// <summary>Updates a copy installed from our website: checks, downloads when asked, verifies, and starts Setup. Ref: #42.</summary>
/// <remarks>
/// DOWNLOAD, THEN HOLD, THEN VERIFY, THEN LEAVE. <see cref="DownloadAsync"/> runs while the person keeps dictating;
/// <see cref="RequestInstallAsync"/> only verifies, and the caller holds the session for it. The verified file stays open
/// from then until <see cref="TryStartSetup"/>, so what starts is what was verified.
/// </remarks>
internal sealed class DirectUpdateService : IAppUpdateService
{
    private readonly DirectUpdateDownloader _downloader;
    private DirectUpdateOffer? _found;
    private DirectUpdateOffer? _offer;
    private DownloadedSetup? _downloaded;
    private FileStream? _verified;

    /// <param name="installedVersion">The version this copy was built with.</param>
    /// <param name="updatesDirectory">Where downloaded Setup files are kept.</param>
    public DirectUpdateService(string? installedVersion, string updatesDirectory)
    {
        InstalledVersion = installedVersion;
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

    /// <summary>Verifies the downloaded Setup and keeps it open; <see cref="UpdateOperationStatus.Installing"/> means it may be started.</summary>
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
        var verified = await Task.Run(
            () => SignedSetupVerifier.OpenIfOurs(setup.Path, setup.Version, running),
            cancellationToken).ConfigureAwait(true);
        if (verified is null)
        {
            _offer = null;
            return UpdateOperationStatus.Unverified;
        }

        Interlocked.Exchange(ref _verified, verified)?.Dispose();
        return UpdateOperationStatus.Installing;
    }

    /// <summary>Starts the verified Setup, once, and only then lets go of its file.</summary>
    public bool TryStartSetup()
    {
        using var setup = Interlocked.Exchange(ref _verified, null);
        if (setup is null)
        {
            return false;
        }

        try
        {
            // ITS OWN FOLDER, NOT OURS, as the working folder: Setup replaces the folder this app runs from.
            using var process = Process.Start(new ProcessStartInfo(setup.Name)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(setup.Name) ?? string.Empty,
            });
            return process is not null;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    /// <summary>Deletes the Setup files this copy no longer needs.</summary>
    public void RemoveLeftovers()
    {
        if (UpdateUrgencyPolicy.TryParseVersion(InstalledVersion, out var running))
        {
            _downloader.RemoveLeftovers(running);
        }
    }

    private sealed record DownloadedSetup(UpdateVersion Version, string Path);
}
