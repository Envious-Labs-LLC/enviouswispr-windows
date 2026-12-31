using System.Diagnostics;
using System.Net.NetworkInformation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Lifecycle;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>Updates in a copy installed from our website: the looks, the pressed download, the hand-over to the updater, and the clean-up. Ref: #42.</summary>
/// <remarks>
/// A PRESSED INSTALL HAS ONE OWNER. ExecuteStoreUpdateInstallAsync takes the session hold and runs the checks, for both
/// kinds of copy; this adds only what a direct copy does before and after. One that nobody pressed is in
/// App.QuietUpdate.cs, and both leave through FinishStoreUpdateInstallAndExitAsync. In a Store or development copy
/// <see cref="_directUpdate"/> is null and nothing here does anything.
/// </remarks>
public partial class App
{
    private DirectUpdateService? _directUpdate;
    private Task<bool>? _updateDownload;
    private bool _updateCheckAsked;
    private int _updatePresses;
    private int _updaterHandOver;
    private readonly DirectUpdateSchedule _updateSchedule = new(UpdateClock());

    /// <summary>The computer's own count, which goes on while it sleeps: a PC that wakes after hours looks within a minute.</summary>
    private static TimeSpan UpdateClock() => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Whether a direct copy is downloading, verifying or about to start the updater; an update check has nothing to say then.</summary>
    private bool DirectInstallRunning =>
        _directUpdate is not null &&
        (Volatile.Read(ref _updateDownload) is not null ||
            Volatile.Read(ref _autoUpdateInstallInFlight) ||
            Volatile.Read(ref _updateInstallHold) is not null);

    /// <summary>Whether an install the person pressed is under way, from the press to its end. Quiet work never starts then.</summary>
    private bool UpdateInstallPressed => _updatePresses > 0 || DirectInstallRunning;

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

    /// <summary>After a successful start: removes the files that brought this version, and looks after new ones from now on.</summary>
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
        if (_window is { } window)
        {
            window.Activated += OnWindowActivatedForUpdateNotice;
        }

        _ = LookAfterUpdatesAsync(update, _startupCancellation.Token);
    }

    // A banner that was read between two ticks counts as told, or the notice would follow once the window is closed.
    private void OnWindowActivatedForUpdateNotice(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            PostToLiveWindow(window => { _ = TellOfUpdateAsync(); });
        }
    }

    /// <summary>One tick a minute for everything a direct copy does by itself, until the app leaves.</summary>
    private async Task LookAfterUpdatesAsync(DirectUpdateService update, CancellationToken cancellationToken)
    {
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        using var connection = WindowsNetworkCost.Watch(OnConnectionChanged);
        try
        {
            using var minute = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await minute.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                try
                {
                    await LookAfterUpdateOnceAsync(update).ConfigureAwait(true);
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                {
                    // One bad minute must not end the looks for good. The next one asks everything again.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The app is leaving.
        }
        finally
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
    }

    private async Task LookAfterUpdateOnceAsync(DirectUpdateService update)
    {
        if (_updateSchedule.IsDue(UpdateClock()))
        {
            await CheckForStoreUpdatesAtLaunchAsync().ConfigureAwait(true);
        }

        if (Leaving)
        {
            return;
        }

        if (_updateSchedule.HasFailedFor(UpdateClock(), QuietUpdatePolicy.CheckFailingAfter) && IsNetworkThere())
        {
            _observabilityService?.RecordUpdateCheckFailing(update.InstalledVersion);
        }

        FollowUpdateOffer(redraw: true);
        await ContinueQuietUpdateAsync(update).ConfigureAwait(true);
        await TellOfUpdateAsync().ConfigureAwait(true);
    }

    // Raised on a thread of its own, and the schedule belongs to the UI thread.
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable)
        {
            PostToLiveWindow(window => _updateSchedule.NetworkCameBack(UpdateClock()));
        }
    }

    private static bool IsNetworkThere()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>Every look that ended counts, also a pressed one, so an answer somebody just got is not asked for again.</summary>
    private void TellUpdateSchedule(UpdateOperationStatus status)
    {
        if (_directUpdate is null)
        {
            return;
        }

        if (status == UpdateOperationStatus.Failed)
        {
            _updateSchedule.Failed(UpdateClock());
        }
        else
        {
            _updateSchedule.Answered(UpdateClock());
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

        // THE BUTTON WINS over what the app began by itself: this cancels it and gives the card back to the press.
        FollowUpdateOffer(redraw: false);
        _window?.SetUpdateInstallInProgress();
        _observabilityService?.RecordUpdateInstallStarted(update.InstalledVersion, _storeUpdateVersion, UpdateInstallSource.Button);
        var ready = false;
        try
        {
            var download = DownloadAfterQuietWorkAsync(update);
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

    /// <summary>The pressed download goes on from the bytes the quiet one brought, once that one has let go of the file.</summary>
    private async Task<bool> DownloadAfterQuietWorkAsync(DirectUpdateService update)
    {
        await StopQuietUpdateAsync().ConfigureAwait(true);
        return await update.DownloadAsync(_startupCancellation.Token).ConfigureAwait(true);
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
        if (!update.TryStartUpdate(_updaterRunsInBackground))
        {
            TryStartThisCopyAgain(update.InstalledVersion, _updaterRunsInBackground);
        }
    }

    private static void TryStartThisCopyAgain(string? version, bool inBackground)
    {
        if (Environment.ProcessPath is not { } path)
        {
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, DirectUpdatePolicy.RestartArguments(version, inBackground))
            {
                UseShellExecute = false,
            });
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Nothing more to try: the app still opens from the Start menu.
        }
    }

    /// <summary>What is still owed when the exit could not finish and the process is ended by force.</summary>
    /// <remarks>The person was told that the app updates now, or is away and would find it gone, so an exit that was not clean still starts the updater.</remarks>
    private void FinishForcedExit()
    {
        EraseDataDirectory();
        HandOverToUpdater();
    }
}
