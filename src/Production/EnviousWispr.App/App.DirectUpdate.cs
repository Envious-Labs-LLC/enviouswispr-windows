using System.Diagnostics;
using EnviousWispr.Core.Distribution;

namespace EnviousWispr.App;

/// <summary>Updates in a copy installed from our website: the daily check, the download, the hand-over to the updater, and the clean-up. Ref: #42.</summary>
/// <remarks>
/// THE INSTALL ITSELF HAS ONE OWNER. ExecuteStoreUpdateInstallAsync takes the session hold and runs the checks, and
/// FinishStoreUpdateInstallAndExitAsync leaves, for both kinds of copy; this adds only what a direct copy does before and
/// after. In a Store or development copy <see cref="_directUpdate"/> is null and nothing here does anything.
/// </remarks>
public partial class App
{
    private DirectUpdateService? _directUpdate;
    private Task<bool>? _updateDownload;
    private bool _updateCheckAsked;
    private int _updaterHandOver;

    /// <summary>Whether a direct copy is downloading, verifying or about to start the updater; an update check has nothing to say then.</summary>
    private bool DirectInstallRunning =>
        _directUpdate is not null &&
        (Volatile.Read(ref _updateDownload) is not null ||
            Volatile.Read(ref _autoUpdateInstallInFlight) ||
            Volatile.Read(ref _updateInstallHold) is not null);

    /// <summary>Only a direct download updates from our website. A development copy keeps the Store service, which makes no call for it.</summary>
    private IAppUpdateService ChooseUpdateService(StoreUpdateService store)
    {
        if (!_installOrigin.UpdatesFromWebsite())
        {
            return store;
        }

        _directUpdate = new DirectUpdateService(InstalledVersion(), DirectUpdatePolicy.UpdatesDirectory(_dataDirectory));
        return _directUpdate;
    }

    /// <summary>After a successful start: removes the files that brought this version, and looks for a new one once a day.</summary>
    private void StartDirectUpdateUpkeep()
    {
        if (_directUpdate is not { } update)
        {
            return;
        }

        // An update that failed puts this version back and opens it, which looks like an update that worked.
        if (DirectUpdatePolicy.UpdateDidNotInstall(Environment.GetCommandLineArgs(), update.InstalledVersion))
        {
            _window?.ShowUpdateNotInstalled();
        }

        _observabilityService?.RecordUpdateOutcomeOfStart(Environment.GetCommandLineArgs(), update.InstalledVersion);
        _ = Task.Run(update.RemoveLeftovers);
        _ = CheckForDirectUpdateDailyAsync(_startupCancellation.Token);
    }

    private async Task CheckForDirectUpdateDailyAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var day = new PeriodicTimer(DirectUpdatePolicy.CheckInterval);
            while (await day.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                await CheckForStoreUpdatesAtLaunchAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is leaving.
        }
    }

    /// <summary>Whether the window is told what a check found.</summary>
    /// <remarks>
    /// A FAILED CHECK THAT NOBODY ASKED FOR SAYS NOTHING, and leaves an earlier offer as it was. One the person pressed is
    /// always answered, also when it joined an automatic check that was already running. A Store copy is always told.
    /// </remarks>
    private bool ShowsUpdateCheck(UpdateOperationResult result) =>
        _directUpdate is null ||
        (!DirectInstallRunning && (_updateCheckAsked || result.Status != UpdateOperationStatus.Failed));

    /// <summary>Downloads Setup in a direct copy, with no session hold, so dictation keeps working. True when the install may go on.</summary>
    /// <remarks>A second press while an install runs does nothing. The app's exit cancels the download.</remarks>
    private async Task<bool> DownloadDirectUpdateAsync()
    {
        if (_directUpdate is not { } update)
        {
            return true;
        }

        if (Leaving || DirectInstallRunning)
        {
            return false;
        }

        _window?.SetUpdateInstallInProgress();
        _observabilityService?.RecordUpdateInstallStarted(update.InstalledVersion, _storeUpdateVersion);
        var ready = false;
        try
        {
            var download = update.DownloadAsync(_startupCancellation.Token);
            Volatile.Write(ref _updateDownload, download);
            ready = await download.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Cancelled by the exit, or a failure the downloader did not name; both are a download that did not finish.
        }
        finally
        {
            Volatile.Write(ref _updateDownload, null);
        }

        if (!ready)
        {
            ReportDirectUpdate(UpdateOperationStatus.DownloadFailed);
        }

        return ready && !Leaving;
    }

    /// <summary>Tells the window that dictation waits while a direct copy checks its download. A Store copy says what it always said.</summary>
    private void ShowDirectVerification()
    {
        if (_directUpdate is not null)
        {
            _window?.SetUpdateVerificationInProgress();
        }
    }

    /// <summary>Tells the window how a direct copy's install ended before the updater was started. A Store copy has nothing to undo.</summary>
    private void ReportDirectUpdate(UpdateOperationStatus status)
    {
        if (_directUpdate is null)
        {
            return;
        }

        ReportUpdateEnded(status);
        if (Leaving)
        {
            return;
        }

        var result = new UpdateOperationResult(status);
        ApplyStoreUpdateResult(result);
        _window?.SetUpdateStatus(result);
    }

    /// <summary>Keeps the sentence before the hand-over readable; false when the app began to leave meanwhile.</summary>
    private async Task<bool> ShowUpdateHandOverAsync()
    {
        if (_directUpdate is null)
        {
            return true;
        }

        // The download may have ended while the person was in another app, and this one is about to close.
        _window?.BringToFront();
        await Task.Delay(DirectUpdatePolicy.HandOverNotice).ConfigureAwait(true);
        return !Leaving;
    }

    /// <summary>From here on the exit, clean or forced, ends by handing over to the updater.</summary>
    private void PrepareUpdaterHandOver()
    {
        Volatile.Write(ref _updaterHandOver, _directUpdate is null ? 0 : 1);
        _observabilityService?.LeaveUpdateOutcomeToNextStart();
    }

    /// <summary>Starts the updater, or this app again when the updater would not start, so the person is not left without it.</summary>
    private void HandOverToUpdater()
    {
        if (Interlocked.Exchange(ref _updaterHandOver, 0) == 0 || _directUpdate is not { } update)
        {
            return;
        }

        _ = TryReleaseSingleInstanceLockForRelaunch();
        if (!update.TryStartUpdate())
        {
            TryStartThisCopyAgain(update.InstalledVersion);
        }
    }

    private static void TryStartThisCopyAgain(string? version)
    {
        if (Environment.ProcessPath is not { } path)
        {
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                Arguments = DirectUpdatePolicy.UpdatingFromArgument(version),
            });
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Nothing more to try: the app still opens from the Start menu.
        }
    }

    /// <summary>What is still owed when the exit could not finish and the process is ended by force.</summary>
    /// <remarks>The person was told that the app updates now, so an exit that was not clean still starts the updater.</remarks>
    private void FinishForcedExit()
    {
        EraseDataDirectory();
        HandOverToUpdater();
    }
}
