using EnviousWispr.Core.Localization;
using EnviousWispr.Services.Shell;
using System.Diagnostics;
using System.Reflection;
using EnviousWispr.App.Composition;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Lifecycle;
using EnviousWispr.Services.Runtime;
using EnviousWispr.Services.Settings;
using Microsoft.UI.Windowing;

namespace EnviousWispr.App;

/// <summary>Tray icon, window visibility, system lifecycle, heartbeat, duplicate activation, updates, and exit lifetime.</summary>
public partial class App
{
    private readonly WindowsStartupRegistration _startupRegistration = new();
    // The session hold an accepted install keeps until the app leaves; see ExecuteStoreUpdateInstallAsync.
    private IDisposable? _updateInstallHold;
    private Task? _systemEndingNote;
    private SingleInstanceLock? _singleInstanceLock;
    private SingleInstanceActivationChannel? _activationChannel;
    private WindowsSystemLifecycleMonitor? _lifecycleMonitor;
    private WindowsTrayIcon? _trayIcon;
    private WindowsForegroundHistory? _foregroundHistory;
    private IReadOnlyList<TrayMicrophoneItem>? _cachedTrayMicrophones;
    private string? _cachedTraySelectedMicId;
    private long _trayMicRefreshVersion;
    private ApplicationLifetime? _lifetime;
    private bool _backgroundNoticeShown;
    private CancellationTokenSource? _heartbeatCancellation;
    private Task? _heartbeatLoop;
    private int _activationPending;
    private bool _storeUpdateAvailable;
    private string? _storeUpdateVersion;
    private string? _suppressedAutoUpdateVersionKey;
    private bool _autoUpdateInstallInFlight;
    private bool _pendingUpdateInstallExit;
    private bool _pendingUpdateInstallRelaunch;
    private EnviousWispr.Pipeline.Meetings.MeetingCoordinator? _idleUpdateMeetingHookedCoordinator;
    private Task<UpdateOperationResult>? _inFlightUpdateCheck;

    private void OnDuplicateActivationReceived(object? sender, SingleInstanceActivationEventArgs args)
    {
        var hasIncomingMedia = !string.IsNullOrWhiteSpace(args.FilePath);
        if (hasIncomingMedia)
        {
            lock (_incomingMediaLock)
            {
                _pendingIncomingMediaPath = args.FilePath;
            }
        }
        else
        {
            Interlocked.Exchange(ref _activationPending, 1);
        }

        _logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DuplicateInstanceActivated));
        var window = _window;
        if (window is not null && (_shellReadyForMediaHandoff || !hasIncomingMedia))
        {
            window.DispatcherQueue.TryEnqueue(() =>
            {
                if (Leaving || _window is null)
                {
                    return;
                }

                if (_shellReadyForMediaHandoff)
                {
                    var incomingPath = TakePendingIncomingMediaPath();
                    if (!string.IsNullOrWhiteSpace(incomingPath))
                    {
                        DeliverIncomingMediaFileToWindow(incomingPath);
                        return;
                    }
                }

                if (Interlocked.Exchange(ref _activationPending, 0) == 1)
                {
                    ShowMainWindow(openSettings: false);
                }
            });
        }
    }

    private string? TakePendingIncomingMediaPath()
    {
        lock (_incomingMediaLock)
        {
            var path = _pendingIncomingMediaPath;
            _pendingIncomingMediaPath = null;
            return path;
        }
    }

    private void CompleteStartupIncomingMediaHandoff()
    {
        _shellReadyForMediaHandoff = true;
        var incomingPath = TakePendingIncomingMediaPath();
        if (!string.IsNullOrWhiteSpace(incomingPath) && !Leaving && _window is not null)
        {
            DeliverIncomingMediaFileToWindow(incomingPath);
        }
    }

    private void DeliverIncomingMediaFileToWindow(string filePath)
    {
        if (Leaving || _window is not { } window)
        {
            return;
        }

        window.BringToFront();
        window.ReceiveIncomingTranscribeFile(filePath, _settings.HasCompletedOnboarding);
    }

    private void StartHeartbeat(Guid runId)
    {
        _heartbeatCancellation = new CancellationTokenSource();
        _heartbeatLoop = RunHeartbeatAsync(runId, _heartbeatCancellation.Token);
    }

    private async Task RunHeartbeatAsync(Guid runId, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var volumesPutBack = Task.CompletedTask;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await _runStateStore.HeartbeatAsync(
                        runId,
                        DateTimeOffset.UtcNow,
                        cancellationToken).ConfigureAwait(false))
                {
                    _logger.Write(new AppLogEntry(
                        DateTimeOffset.UtcNow,
                        AppEventCode.ApplicationHeartbeatFailed,
                        AppFailureCategory.StorageUnavailable));
                    break;
                }

                // A program that closed during a dictation gets its volume back once it is running again.
                // Beside the beat, not in it: a stalled audio call must not stop the beat.
                if (volumesPutBack.IsCompleted)
                {
                    volumesPutBack = _otherAudioHoldCoordinator.ReplayOrphanHoldsAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ConfigureSystemLifecycleMonitor()
    {
        try
        {
            _lifecycleMonitor = new WindowsSystemLifecycleMonitor();
            _lifecycleMonitor.Transitioned += OnSystemLifecycleTransitioned;
        }
        catch (InvalidOperationException)
        {
            _logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.UnhandledFailure,
                AppFailureCategory.SystemLifecycle));
        }
    }

    private void OnSystemLifecycleTransitioned(
        object? sender,
        SystemLifecycleTransition transition)
    {
        var eventCode = transition switch
        {
            SystemLifecycleTransition.Suspending => AppEventCode.SystemSuspending,
            SystemLifecycleTransition.Resumed => AppEventCode.SystemResumed,
            SystemLifecycleTransition.SessionLocked => AppEventCode.SessionLocked,
            SystemLifecycleTransition.SessionUnlocked => AppEventCode.SessionUnlocked,
            SystemLifecycleTransition.SessionEnding => AppEventCode.SystemSessionEnding,
            _ => AppEventCode.UnhandledFailure,
        };
        if (transition == SystemLifecycleTransition.SessionEnding)
        {
            _ = _otherAudioHoldCoordinator.EndHoldAsync();
            if (_runId is { } endingRunId)
            {
                // RECORDED HERE, NOT AT TEARDOWN, BECAUSE TEARDOWN MAY NEVER COME. Windows gives the
                // process a short and unguaranteed window after this notification and can kill it at any
                // point, so the one chance to write down that the ending was EXPECTED is now. Without it
                // a deliberate restart is stored as an interruption, which is the same trace a crash
                // leaves. Fire and forget for the same reason: waiting on a disk write inside a shutdown
                // notification is how an app becomes the thing that delays somebody's shutdown. Ref: #93.
                // KEPT, NOT DROPPED: an exit that does run joins this write under Quiesce before the
                // run-state store is closed, so the store is never disposed under it.
                _systemEndingNote = _runStateStore.NoteSystemEndingAsync(endingRunId, DateTimeOffset.UtcNow);
            }
        }

        // WINDOWS LOCKING MID-DICTATION IS A FACT ABOUT THAT DICTATION. Written before the recovery
        // flow opens its own scope, so it opens one here too; otherwise the event that EXPLAINS the
        // recovery is the one line of it joined to nothing.
        using (_sessionController?.CurrentSession is { } interrupted
            ? DictationScope.Begin(interrupted.Id.Value)
            : NoScope.Instance)
        {
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, eventCode));
        }

        if (transition is SystemLifecycleTransition.Suspending or
            SystemLifecycleTransition.SessionLocked)
        {
            _pushToTalkHook?.ResetHeldKeys();
            WindowsSideButtonHook.Shared.ForgetHeldButtons();
            _ = _otherAudioHoldCoordinator.EndHoldAsync();
            _ = TearDownWarmAudioCaptureAsync();
            // THE INTERRUPTION OWNS ITS CANCEL. The coordinator cancels the finalisation in flight
            // for an interruption it admits, and for none it refuses; once leaving has begun the exit
            // has closed admission and cut the finalisation by its own policy (the lifetime's), and a
            // lock that lands then changes nothing. The exit no longer tears anything down beside a
            // finalisation, so a lock has nothing to make safe on the exit's behalf.
            if (!_exitRequested && !_disposed && _sessionCoordinator is { } coordinator)
            {
                _ = coordinator.InterruptAsync(transition);
            }
        }
        else
        {
            if (transition is SystemLifecycleTransition.SessionUnlocked or
                SystemLifecycleTransition.Resumed)
            {
                _pushToTalkHook?.ResetHeldKeys();
                WindowsSideButtonHook.Shared.ForgetHeldButtons();
                _pushToTalkHook?.ReinstallIfNeeded();
            }

            // NOTHING IS SAID HERE: "ready" may not be true, and it hid where the interrupted words went. Ref: #650.
        }
    }

    private async void OnUpdateCheckRequested()
    {
        if (_exitRequested || _disposed || DirectInstallRunning)
        {
            return;
        }

        // NO SESSION HOLD FOR A CHECK. Asking downloads and applies nothing, so a dictation
        // may start or finish while it runs; only the install below needs the session idle.
        _updateCheckAsked = true;
        _window?.SetUpdateCheckInProgress();
        _ = await RunCoalescedStoreUpdateCheckAsync().ConfigureAwait(true);
    }

    /// <summary>The check nobody asked for: at launch in every released copy, and about once an hour in a direct one.</summary>
    private async Task CheckForStoreUpdatesAtLaunchAsync()
    {
        if (Leaving ||
            DirectInstallRunning ||
            !_installOrigin.CanUpdate() ||
            string.Equals(
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_UPDATE_AVAILABLE"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await RunCoalescedStoreUpdateCheckAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }

    private Task<UpdateOperationResult> RunCoalescedStoreUpdateCheckAsync()
    {
        if (_inFlightUpdateCheck is { IsCompleted: false } existing)
        {
            return existing;
        }

        var task = ExecuteStoreUpdateCheckAsync();
        _inFlightUpdateCheck = task;
        return task;
    }

    private async Task<UpdateOperationResult> ExecuteStoreUpdateCheckAsync()
    {
        // A look that threw got no answer either.
        var answer = UpdateOperationStatus.Failed;
        try
        {
            var result = await _updateService.CheckAsync().ConfigureAwait(true);
            answer = result.Status;
            // THE APP MAY HAVE LEFT WHILE THE ANSWER CAME; the window is not told anything then.
            if (!Leaving && ShowsUpdateCheck(result))
            {
                _directUpdate?.AcceptCheck();
                OnUpdateOfferAccepted();
                ApplyStoreUpdateResult(result);
                _window?.SetUpdateStatus(result);
                TryAutoApplyIdleStoreUpdate();
                _ = TellOfUpdateAsync();
            }

            return result;
        }
        finally
        {
            TellUpdateSchedule(answer);
            _inFlightUpdateCheck = null;
            _updateCheckAsked = false;
        }
    }

    private void ApplyStoreUpdateResult(UpdateOperationResult result)
    {
        if (result.Status == UpdateOperationStatus.UpdateAvailable)
        {
            _storeUpdateAvailable = true;
            _storeUpdateVersion = result.Version;
        }
        else if (result.Status is UpdateOperationStatus.NoUpdate
            or UpdateOperationStatus.Installing
            or UpdateOperationStatus.NotPackaged
            or UpdateOperationStatus.Cancelled
            or UpdateOperationStatus.Failed
            or UpdateOperationStatus.DownloadFailed
            or UpdateOperationStatus.Unverified
            or UpdateOperationStatus.NotInstalled)
        {
            // StoreUpdateService.RequestInstallAsync consumes _pending via Interlocked.Exchange, so Cancelled/Failed
            // also require a fresh check before any install can proceed; only Busy* refusals keep _pending intact.
            // A direct copy follows the same rule, and its fresh check finds the complete download again.
            _storeUpdateAvailable = false;
            _storeUpdateVersion = null;
        }

        ShowUpdateInTray();
    }

    /// <summary>The badge and the menu row, which wait like the banner while a direct copy fetches the update by itself.</summary>
    private void ShowUpdateInTray()
    {
        try
        {
            _trayIcon?.SetUpdateAvailability(
                _storeUpdateAvailable && !QuietUpdatePolicy.HoldsCues(_quietUpdateStep),
                _storeUpdateVersion);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async void OnStartupToggleRequested(bool enabled)
    {
        if (_exitRequested || _disposed)
        {
            return;
        }

        _window?.SetStartupRegistrationInProgress();
        var result = await _startupRegistration.SetEnabledAsync(enabled).ConfigureAwait(true);
        if (!_exitRequested && !_disposed)
        {
            _window?.SetStartupRegistration(result);
        }
    }

    /// <summary>What an update refused for the session says: a running file is named, not blamed on a dictation.</summary>
    private static UpdateOperationStatus UpdateBusyStatus(SessionHoldAttempt attempt) =>
        attempt.HeldBy == SessionHolder.FileTranscription
            ? UpdateOperationStatus.BusyTranscribingFile
            : UpdateOperationStatus.BusyDictating;

    private async void OnUpdateApplyRequested()
    {
        _updatePresses++;
        try
        {
            if (await DownloadDirectUpdateAsync().ConfigureAwait(true))
            {
                await ExecuteStoreUpdateInstallAsync(isAutomatic: false).ConfigureAwait(true);
            }
        }
        finally
        {
            // THE APP IS STILL HERE, so the press was refused or failed, and the card says why. Quiet work would replace that
            // sentence at the next tick, so it leaves the card alone for a while.
            _pressAnswerUntil = UpdateClock() + QuietUpdatePolicy.PressAnswerStays;
            _updatePresses--;
        }
    }

    private void InitializeIdleUpdateMeetingHook()
    {
        if (_meetingCoordinator is null || ReferenceEquals(_idleUpdateMeetingHookedCoordinator, _meetingCoordinator))
        {
            return;
        }

        DisposeIdleUpdateMeetingHook();
        _idleUpdateMeetingHookedCoordinator = _meetingCoordinator;
        _meetingCoordinator.StateChanged += OnMeetingCoordinatorStateChangedForIdleUpdate;
    }

    private void DisposeIdleUpdateMeetingHook()
    {
        if (_idleUpdateMeetingHookedCoordinator is { } coordinator)
        {
            _idleUpdateMeetingHookedCoordinator = null;
            coordinator.StateChanged -= OnMeetingCoordinatorStateChangedForIdleUpdate;
        }
    }

    private void OnMeetingCoordinatorStateChangedForIdleUpdate()
    {
        if (Leaving || _meetingCoordinator?.HasPendingWork == true)
        {
            return;
        }

        PostToLiveWindow(window => { _ = CompleteIdleAfterMeetingAsync(); });
    }

    private string? GetUpdateInstallMeetingStartBlocker() =>
        Volatile.Read(ref _autoUpdateInstallInFlight) ||
        Volatile.Read(ref _updateInstallHold) is not null ||
        _pendingUpdateInstallExit ||
        Leaving
            ? Loc.T("EnviousWispr is finishing an app update. Restart the app before starting a meeting.")
            : null;

    private void OnSessionBecameIdleForIdleUpdate() =>
        PostToLiveWindow(window => TryAutoApplyIdleStoreUpdate());

    private async Task CompleteIdleAfterMeetingAsync()
    {
        if (Leaving || _meetingCoordinator?.HasPendingWork == true)
        {
            return;
        }

        _polishWarmupRequest?.OnIdle();

        if (_pendingUpdateInstallExit)
        {
            _pendingUpdateInstallExit = false;
            var shouldRelaunch = _pendingUpdateInstallRelaunch;
            _pendingUpdateInstallRelaunch = false;
            await FinishStoreUpdateInstallAndExitAsync(shouldRelaunch).ConfigureAwait(true);
            return;
        }

        TryAutoApplyIdleStoreUpdate();
    }

    internal void TryAutoApplyIdleStoreUpdate()
    {
        var isSilentSupported =
            _updateService.IsStoreInstalled &&
            _storeUpdateAvailable &&
            _updateService.CanSilentlyInstallUpdates();
        if (!IdleUpdatePolicy.ShouldAutoApply(
                _updateService.IsStoreInstalled,
                _settings.Preferences.InstallUpdatesAutomatically,
                _storeUpdateAvailable,
                _storeUpdateVersion,
                _suppressedAutoUpdateVersionKey,
                _exitRequested,
                _disposed,
                Volatile.Read(ref _autoUpdateInstallInFlight),
                _meetingCoordinator?.HasPendingWork == true,
                isSilentSupported))
        {
            return;
        }

        _ = ExecuteStoreUpdateInstallAsync(isAutomatic: true);
    }

    private async Task ExecuteStoreUpdateInstallAsync(bool isAutomatic)
    {
        // AN UPDATE THE PERSON DID NOT PRESS WAITS, without asking, while a file's words would be lost. History is
        // read again first, so a row deleted since counts; the checks below then see the app as it is now. Ref: #732.
        if (isAutomatic && _window is { } page && await page.FileWordsAtRiskAsync().ConfigureAwait(true))
        {
            return;
        }

        if (_exitRequested || _disposed || Volatile.Read(ref _autoUpdateInstallInFlight))
        {
            return;
        }

        if (_meetingCoordinator?.HasPendingWork == true)
        {
            if (!isAutomatic)
            {
                _observabilityService?.RecordUpdateInstallFailed(UsageUpdateFailure.Busy);
                _window?.SetUpdateStatus(new UpdateOperationResult(UpdateOperationStatus.BusyRecordingMeeting));
            }

            return;
        }

        if (!isAutomatic)
        {
            _suppressedAutoUpdateVersionKey = null;
        }

        // THE INSTALL IS ASKED FOR ONLY WHEN IDLE, and the session is held from before the request until
        // the app has left: a press admitted in between would open a microphone under an update. A dictation,
        // file transcription, or active/finalizing meeting refuses cleanly without interruption.
        var attempt = _sessionCoordinator?.TryHold(SessionHolder.UpdateApply) ?? new SessionHoldAttempt(NoScope.Instance);
        if (attempt.Hold is not { } hold)
        {
            if (!isAutomatic)
            {
                _observabilityService?.RecordUpdateInstallFailed(UsageUpdateFailure.Busy);
                _window?.SetUpdateStatus(new UpdateOperationResult(UpdateBusyStatus(attempt)));
            }

            return;
        }

        Volatile.Write(ref _autoUpdateInstallInFlight, true);
        if (_meetingCoordinator?.HasPendingWork == true)
        {
            Volatile.Write(ref _autoUpdateInstallInFlight, false);
            hold.Dispose();
            if (!isAutomatic)
            {
                _observabilityService?.RecordUpdateInstallFailed(UsageUpdateFailure.Busy);
                _window?.SetUpdateStatus(new UpdateOperationResult(UpdateOperationStatus.BusyRecordingMeeting));
            }

            return;
        }

        var targetVersion = _storeUpdateVersion;

        // PUBLISHED BEFORE THE STORE IS ASKED. An exit that starts during the Store's prompt or download
        // closes admission and takes this hold on its way out; a hold still in a local here would be one
        // the session's shutdown waits its whole budget for, and the exit would read as unclean.
        Volatile.Write(ref _updateInstallHold, hold);
        ShowDirectVerification();
        var status = UpdateOperationStatus.Failed;
        try
        {
            // The update restarts the app, so a pressed one asks what Quit asks before the Store is asked.
            if (!isAutomatic && _window is { } window &&
                (!await window.MayLeaveFileWordsAsync().ConfigureAwait(true) || _exitRequested || _disposed))
            {
                ReportDirectUpdate(UpdateOperationStatus.Cancelled);
                return;
            }

            _window?.SetUpdateInstallInProgress();
            status = await _updateService.RequestInstallAsync(silentOnly: isAutomatic).ConfigureAwait(true);
        }
        finally
        {
            ReportUpdateEnded(status);
            Volatile.Write(ref _autoUpdateInstallInFlight, false);
            // GIVEN BACK UNLESS THE STORE IS INSTALLING: a declined or failed request lets dictation
            // resume at once. Taken atomically, because an exit may already have taken it.
            if (status != UpdateOperationStatus.Installing || _exitRequested || _disposed)
            {
                Interlocked.Exchange(ref _updateInstallHold, null)?.Dispose();
            }
        }

        if (_exitRequested || _disposed)
        {
            return;
        }

        if (status == UpdateOperationStatus.UpdateAvailable)
        {
            _window?.SetUpdateStatus(new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, targetVersion));
            return;
        }

        if (isAutomatic && status is UpdateOperationStatus.Cancelled or UpdateOperationStatus.Failed)
        {
            _suppressedAutoUpdateVersionKey = IdleUpdatePolicy.NormalizeVersionKey(targetVersion);
        }

        var updateResult = new UpdateOperationResult(status);
        ApplyStoreUpdateResult(updateResult);
        _window?.SetUpdateStatus(updateResult);

        if (status != UpdateOperationStatus.Installing || !await ShowUpdateHandOverAsync().ConfigureAwait(true))
        {
            return;
        }

        if (_meetingCoordinator?.HasPendingWork == true)
        {
            _pendingUpdateInstallExit = true;
            _pendingUpdateInstallRelaunch = isAutomatic;
            return;
        }

        await FinishStoreUpdateInstallAndExitAsync(relaunchAfterExit: isAutomatic).ConfigureAwait(true);
    }

    private async Task FinishStoreUpdateInstallAndExitAsync(bool relaunchAfterExit)
    {
        // THE APP LEAVES ITSELF RATHER THAN WAITING TO BE CLOSED. Microsoft says a completed install may
        // need the app to restart and does not promise to close a full-trust process, so waiting would
        // leave dictation held until the person quit. The orderly exit runs with the hold still parked;
        // admission closes first and only then gives it back, so no key is admitted in between.
        _exitRequested = true;
        PrepareUpdaterHandOver();
        await PrepareForExitAsync().ConfigureAwait(true);

        // A direct copy: the updater installs the update and opens the app again.
        HandOverToUpdater();
        if (relaunchAfterExit && TryReleaseSingleInstanceLockForRelaunch())
        {
            TryLaunchUpdatedStorePackage();
        }

        Exit();
    }

    private bool TryReleaseSingleInstanceLockForRelaunch()
    {
        var instanceLock = Interlocked.Exchange(ref _singleInstanceLock, null);
        if (instanceLock is null)
        {
            return true;
        }

        try
        {
            instanceLock.Dispose();
            return true;
        }
        catch (ApplicationException)
        {
            return false;
        }
    }

    private void TryLaunchUpdatedStorePackage()
    {
        if (_updateService.PackagedAppUserModelTarget is not { } shellTarget)
        {
            return;
        }

        try
        {
            var explorerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");
            var startInfo = new ProcessStartInfo(explorerPath)
            {
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(shellTarget);
            Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }

    /// <summary>The version a released copy shows, or null for a development build.</summary>
    private string? InstalledVersion() => _installOrigin == InstallOrigin.DirectDownload
        ? InstallOrigins.DisplayVersion(Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        : _updateService.InstalledVersion;

    private string CurrentAppVersion() =>
        InstalledVersion()
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
        ?? "1.1.0";

    private void ConfigureTrayIcon()
    {
        _trayIcon = new WindowsTrayIcon(Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Brand",
            "EnviousWispr.ico"));
        _trayIcon.SetVersion(CurrentAppVersion());
        _trayIcon.SetEngineAndPolishSummary(
            _settings.Preferences.Dictation.FinalEngine,
            _settings.Preferences.Polish.Provider);
        _trayIcon.SetTheme(_settings.Preferences.Theme);
        _trayIcon.SetShowUpdateAlert(_settings.Preferences.ShowTrayUpdateAlert);
        ShowUpdateInTray();
        _trayIcon.ShowWindowRequested += () => ShowMainWindow(openSettings: false);
        _trayIcon.UpdateNoticeClicked += () => ShowMainWindow(openSettings: false);
        _trayIcon.ExitRequested += QuitFromTray;
        // THE WINDOW BEFORE THE TRAY CLICK. Clicking the notification area makes the taskbar the
        // foreground, so "Paste last dictation" pastes into the last window that was really in use.
        _foregroundHistory = new WindowsForegroundHistory();
        _trayIcon.ToggleRecordingRequested += () => _ = ToggleRecordingFromTrayAsync();
        _trayIcon.ToggleMeetingRecordingRequested += () => _ = ToggleMeetingRecordingFromTrayAsync();
        _trayIcon.PasteLastRequested += () => _ = ReuseLastDictationAsync(LastDictationAction.Paste);
        _trayIcon.TranscribeFileRequested += () => ShowWindowOnPage("settings-transcribe-file");
        _trayIcon.AddToDictionaryRequested += () => _ = QuickAddFromTrayAsync();
        _trayIcon.CheckForUpdatesRequested += () => ShowWindowOnPage("settings-app", "updates-licenses");
        _trayIcon.HelpCenterRequested += () => _ = DesktopWebLink.OpenAsync(new Uri(TrayMenuFormatting.HelpCenterUrl));
        _trayIcon.OverlayCardActionRequested += kind =>
            PostToLiveWindow(window => window.InvokeOverlayCardActionFromTray(kind));
        _trayIcon.LastDictationPreviewRequested += RefreshLastDictationPreview;
        _trayIcon.MicrophoneMenuOpeningRequested += RefreshTrayMicrophones;
        _trayIcon.MicrophoneSelected += deviceId => _ = SelectMicrophoneFromTrayAsync(deviceId);
        _trayIcon.AppearanceSelected += theme => _ = SelectAppearanceFromTrayAsync(theme);
        _trayIcon.SetStatus(Loc.T("ready"));
        RefreshLastDictationPreview();
        _ = RefreshTrayMicrophonesAsync();
    }

    private void ShowWindowOnPage(string pageTag, string? tabKey = null)
    {
        _window?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_window is null || Leaving)
            {
                return;
            }

            _window.BringToFront();
            _window.OpenPage(pageTag, tabKey);
            _window.AnnouncePendingHistoryState();
        });
    }

    private void RefreshTrayMicrophones()
    {
        if (Leaving || _disposed || _trayIcon is not { } tray)
        {
            return;
        }

        if (_cachedTrayMicrophones is { } cached)
        {
            var selectedId = _settings.PreferredMicrophoneId;
            if (!string.Equals(_cachedTraySelectedMicId, selectedId, StringComparison.Ordinal))
            {
                _cachedTraySelectedMicId = selectedId;
                tray.SetMicrophones(cached, selectedId);
            }
        }

        _ = RefreshTrayMicrophonesAsync();
    }

    private async Task RefreshTrayMicrophonesAsync()
    {
        if (Leaving || _disposed || _trayIcon is not { } tray ||
            _presentation is not { } presentation ||
            !presentation.TryEnter(out var lease))
        {
            return;
        }

        var version = Interlocked.Increment(ref _trayMicRefreshVersion);
        IReadOnlyList<TrayMicrophoneItem> items;
        var selectedDeviceId = _settings.PreferredMicrophoneId;
        using (lease)
        {
            try
            {
                var devices = await presentation.DeviceCatalog()
                    .GetCaptureDevicesAsync(lease.Closing)
                    .ConfigureAwait(false);
                items = devices
                    .Select(device => new TrayMicrophoneItem(
                        device.Id.Value,
                        EnviousWispr.Core.Audio.InputDeviceResolver.FormatDeviceDisplayName(device)))
                    .ToArray();
                selectedDeviceId = presentation.Settings.Current.PreferredMicrophoneId;
            }
            catch (OperationCanceledException) when (lease.Closing.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                items = _cachedTrayMicrophones ?? [];
            }
        }

        if (Leaving || _disposed || version != Volatile.Read(ref _trayMicRefreshVersion))
        {
            return;
        }

        if (_cachedTrayMicrophones is { } previous &&
            string.Equals(_cachedTraySelectedMicId, selectedDeviceId, StringComparison.Ordinal) &&
            AreTrayMicrophonesEqual(previous, items))
        {
            return;
        }

        _cachedTrayMicrophones = items;
        _cachedTraySelectedMicId = selectedDeviceId;
        tray.SetMicrophonesAsyncSafe(items, selectedDeviceId);
    }

    private static bool AreTrayMicrophonesEqual(
        IReadOnlyList<TrayMicrophoneItem> left,
        IReadOnlyList<TrayMicrophoneItem> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].Id, right[i].Id, StringComparison.Ordinal) ||
                !string.Equals(left[i].DisplayName, right[i].DisplayName, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private async Task QuickAddFromTrayAsync()
    {
        if (Leaving || _disposed)
        {
            return;
        }

        try
        {
            if (_foregroundHistory?.LastTarget is { IsValid: true } target)
            {
                _ = await Task.Run(() => WindowsForegroundTargetProvider.ReacquireAsync(
                    target,
                    TimeSpan.FromMilliseconds(500),
                    CancellationToken.None)).ConfigureAwait(false);
            }

            if (!Leaving && !_disposed)
            {
                await HandleQuickAddAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            _logger?.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.UnhandledFailure,
                Failure: AppFailureCategory.Unknown));
        }
    }

    private async Task ToggleRecordingFromTrayAsync()
    {
        if (Leaving)
        {
            return;
        }

        try
        {
            var isRecording = _sessionController?.IsStartingOrRecording == true ||
                _sessionCoordinator?.IsStartingOrRecording == true;
            if (!isRecording && _foregroundHistory?.LastTarget is { IsValid: true } target)
            {
                // Clicking the tray moved foreground to the taskbar/menu; reacquire the user's
                // active window first so dictation targets the original editor rather than the shell.
                var reacquired = await Task.Run(() => WindowsForegroundTargetProvider.ReacquireAsync(
                    target,
                    TimeSpan.FromMilliseconds(500),
                    CancellationToken.None)).ConfigureAwait(false);
                if (reacquired is null)
                {
                    ShowLastDictationStatus(DictationStatus.Warning(
                        Loc.T("Click into the app you want to dictate into, then try again")));
                    return;
                }
            }

            if (Leaving)
            {
                return;
            }

            var signal = isRecording ? PushToTalkSignal.Released : PushToTalkSignal.Pressed;
            if (TryRefuseDictationDuringMeeting(signal))
            {
                return;
            }

            if (_runtime is not null)
            {
                await _runtime.SubmitAsync(signal, isHandsFree: !isRecording).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            _logger?.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.UnhandledFailure,
                Failure: AppFailureCategory.Unknown));
        }
    }

    private async Task SelectMicrophoneFromTrayAsync(string? deviceId)
    {
        if (Leaving || _presentation is not { } presentation ||
            !presentation.TryEnter(out var lease))
        {
            return;
        }

        var previousPreferred = _settings.PreferredMicrophoneId;
        var normalized = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        SettingsSaveResult result;
        using (lease)
        {
            result = await presentation.Settings
                .SaveAsync(current => current with { PreferredMicrophoneId = normalized })
                .ConfigureAwait(false);
        }

        if (!result.Saved)
        {
            if (result.Refusal != SettingsSaveRefusal.Closing)
            {
                PostToLiveWindow(window =>
                {
                    RefreshTrayMicrophones();
                    if (!ExplainNotSavedFromTray(window))
                    {
                        window.SetReliabilityNotice(
                            Loc.T("That microphone choice was not kept"),
                            Loc.T("Your previous microphone remains saved until settings can be written again."),
                            isError: false);
                    }
                });
            }

            return;
        }

        var updated = presentation.Settings.Current;
        if (!string.Equals(previousPreferred, updated.PreferredMicrophoneId, StringComparison.Ordinal))
        {
            await TearDownWarmAudioCaptureAsync().ConfigureAwait(false);
        }

        PostToLiveWindow(window =>
        {
            _settings = updated;
            window.SyncExternalSettingsUpdate();
            RefreshTrayMicrophones();
        });
    }

    // A tray choice is often made with the window closed, so the reason also shows by the tray.
    private bool ExplainNotSavedFromTray(MainWindow window)
    {
        if (window.ExplainNotSaved() is not { } why)
        {
            return false;
        }

        _trayIcon?.ShowWarningNotice(SavedFilesCopy.NotSavedTitle, why);
        return true;
    }

    private async Task SelectAppearanceFromTrayAsync(AppTheme theme)
    {
        if (Leaving || _presentation is not { } presentation ||
            !presentation.TryEnter(out var lease))
        {
            return;
        }

        SettingsSaveResult result;
        using (lease)
        {
            result = await presentation.Settings
                .SaveAsync(current => current with
                {
                    Preferences = current.Preferences with { Theme = theme },
                })
                .ConfigureAwait(false);
        }

        if (!result.Saved)
        {
            if (result.Refusal != SettingsSaveRefusal.Closing)
            {
                PostToLiveWindow(window =>
                {
                    try
                    {
                        _trayIcon?.SetTheme(_settings.Preferences.Theme);
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    if (!ExplainNotSavedFromTray(window))
                    {
                        window.SetReliabilityNotice(
                            Loc.T("That choice was not kept"),
                            Loc.T("Your previous appearance remains active until settings can be written again."),
                            isError: false);
                    }
                });
            }

            return;
        }

        var updated = presentation.Settings.Current;
        PostToLiveWindow(window =>
        {
            _settings = updated;
            window.SyncExternalSettingsUpdate();
            window.ApplyThemeFromExternal(theme);

            try
            {
                _trayIcon?.SetTheme(theme);
            }
            catch (ObjectDisposedException)
            {
            }
        });
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exitRequested)
        {
            return;
        }

        args.Cancel = true;
        sender.Hide();
        if (!_backgroundNoticeShown)
        {
            _backgroundNoticeShown = true;
            _trayIcon?.ShowBackgroundNotice();
        }
    }

    private void ShowMainWindow(bool openSettings)
    {
        _window?.DispatcherQueue.TryEnqueue(() =>
        {
            // NOT UNDER AN EXIT. The show is queued from several places - a tray click, a recovered
            // dictation, the Quick Add - and runs later; a window brought forward while the shell is
            // leaving is the one thing none of them means.
            if (_window is null || Leaving)
            {
                return;
            }

            _window.BringToFront();
            if (openSettings)
            {
                _window.OpenSettings();
            }

            // A RESULT THAT ARRIVED WHILE THE WINDOW WAS HIDDEN IS STILL NEWS WHEN IT COMES BACK.
            // History finishing while the app sits in the notification area is the ordinary case,
            // and without this the announcement is simply never made.
            //
            // AFTER THE NAVIGATION, NOT BEFORE. Opening Settings from the tray runs through here too,
            // and announcing first spoke the history result to somebody who had asked for Settings.
            // Once the page has been switched away from, the ancestor check refuses it and the
            // pending result is kept for whenever History is actually opened.
            _window.AnnouncePendingHistoryState();
        });
    }

    /// <summary>
    /// The person's own Quit asks first when a file's words would be lost. <see cref="ExitFromTray"/> never asks, and
    /// neither does a Windows session ending. Ref: #732.
    /// </summary>
    private void QuitFromTray()
    {
        _window?.DispatcherQueue.TryEnqueue(() => _ = QuitAfterAskingAsync());
    }

    private async Task QuitAfterAskingAsync()
    {
        if (_window is { } window && !_exitRequested && !await window.MayLeaveFileWordsAsync().ConfigureAwait(true))
        {
            return;
        }

        await ExitFromTrayAsync().ConfigureAwait(true);
    }

    private void ExitFromTray()
    {
        _window?.DispatcherQueue.TryEnqueue(() => _ = ExitFromTrayAsync());
    }

    private async Task ExitFromTrayAsync()
    {
        if (_exitRequested)
        {
            return;
        }

        _exitRequested = true;
        await PrepareForExitAsync().ConfigureAwait(true);
        _window?.Close();
    }

    /// <summary>
    /// Leaving, shared by every path out - the tray, the window, an update, the shell's own disposal
    /// (a Windows session ending is a notification, not a path out: the run-state note is written
    /// and the process may be killed before anything here runs): admission
    /// closes before the first await and the exit budget starts; the settings write finishes; the shell
    /// closes its windows; then the exit under the one budget - the session shut down by its owner,
    /// what it used disposed only once nothing uses it, the run completed only when everything
    /// finished, and the host ended by force when something would not. A second caller shares the
    /// first's task; the window closing behind the first is one such caller.
    /// </summary>
    private Task<ExitReport> PrepareForExitAsync()
    {
        // ONE SCOPE FOR THE WHOLE TEARDOWN, rather than one per line found. Quitting mid-recording
        // is a fact about that recording, and everything written on the way out - the shell closing,
        // the preview stopping, whatever a teardown step logs - belongs to it. The lifetime's flow
        // captures the scope at the call and keeps it after this method lets it go.
        using var dictation = _sessionController?.CurrentSession is { } recording
            ? DictationScope.Begin(recording.Id.Value)
            : NoScope.Instance;
        FlushFileImportJourneyForExit();
        _observabilityService?.RecordUpdateInstallFailed(UsageUpdateFailure.AppClosed);
        _disposed = true;
        return Lifetime().ExitAsync();
    }

    private void FlushFileImportJourneyForExit()
    {
        if (_window?.CompleteFileImportJourneysForExit() is not { } summaries)
        {
            return;
        }

        foreach (var summary in summaries)
        {
            _observabilityService?.CaptureFileImportJourney(summary);
        }
    }

    /// <summary>The exit, reached as a disposal: the same shared task the exit paths await.</summary>
    public async ValueTask DisposeAsync()
    {
        await PrepareForExitAsync().ConfigureAwait(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>The lifetime, built once; its parts read the shell's fields at the step, not at the build.</summary>
    private ApplicationLifetime Lifetime() =>
        _lifetime ??= new ApplicationLifetime(LifetimeParts(), _logger, TimeProvider.System, new HostTerminator(FinishForcedExit));

    /// <summary>
    /// The shell's steps of leaving, in the order the lifetime runs them. What each touches is the
    /// shell's; the order, the budget and the retention are the lifetime's.
    /// </summary>
    /// <remarks>
    /// WHAT THE SESSION USES IS LISTED UNDER DisposeSessionDependencies, AND NOWHERE ELSE BUT THE
    /// RUN-STATE STORE'S CLOSING. A command or a background loop the session's shutdown reported still
    /// running is inside the engines, the polish provider, the stores; the lifetime runs that list
    /// only behind a quiescent session with nothing outstanding - a gate reads this method for that.
    /// The run-state store is closed by the lifetime after the run's completion, which writes to it,
    /// and after the heartbeat, joined under Quiesce, which does too.
    /// </remarks>
    private LifetimeParts LifetimeParts() => new(
        CloseAdmission: () =>
        {
            ExitSteps.CloseAdmission(_sessionPersistence, _sessionCoordinator);
            // AFTER THE CLOSE, NOT BEFORE. An installing update keeps the session until the app leaves;
            // once admission is closed nothing can take it, and a hold still out would make the session's
            // shutdown wait its whole budget and report the exit unclean.
            Interlocked.Exchange(ref _updateInstallHold, null)?.Dispose();
            // The deletion's hold likewise: it was kept so no press could start a recording on the way out.
            Interlocked.Exchange(ref _dataDeletionHold, null)?.Dispose();
            Interlocked.Exchange(ref _relaunchHold, null)?.Dispose();
        },
        DrainPresentation: () => _presentation?.DrainAsync() ?? Task.CompletedTask,
        ShellClosing: () =>
        {
            _window?.ShutdownProductWindows();
            _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.ShellClosed));
        },
        AbortPolishRuntime: () =>
        {
            AbortPolishRuntime();
            TerminateEgMRuntimeImmediately();
        },
        // THE EXIT POLICY: a transcription in flight is cut short rather than waited for once the
        // bounded preservation window ends, and so is the polish warm-up; the session's shutdown then
        // waits for the cut to land. Cancellation is not quiescence - the shutdown's report says whether it landed.
        CancelProcessing: () =>
        {
            _sessionCoordinator?.Close();
            _sessionCoordinator?.CancelProcessing();
            _polishLifetime.Cancel();
            _startupCancellation.Cancel();
            _speechWarmUpLedger?.Abandon();
            _recoveryReplayCancellation.Cancel();
            _modelDownload?.Cancel();
            _onboardingDownloadCancellation?.Cancel();
            CancelChatGptAuthProcessing();
        },
        ReleaseInputs: (LifetimeStep[])
        [
            LifetimeStep.Of("lifecycle monitor", () =>
            {
                if (_lifecycleMonitor is { } monitor)
                {
                    monitor.Transitioned -= OnSystemLifecycleTransitioned;
                    _lifecycleMonitor = null;
                    monitor.Dispose();
                }
            }),
            new LifetimeStep("push-to-talk hook", async () =>
            {
                if (_pushToTalkHook is { } hook)
                {
                    hook.Signalled -= OnPushToTalkSignalled;
                    _pushToTalkHook = null;
                    await hook.DisposeAsync().ConfigureAwait(true);
                }

                // A side button still down keeps its release: handed on after the app has gone, it would go Back.
                await WindowsSideButtonHook.Shared.WaitForReleaseAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
                _globalHotkeyLock?.Dispose();
                _globalHotkeyLock = null;
            }),
            LifetimeStep.Of("self-learning observer", DisposeSelfLearning),
        ],
        ShutDownSession: _sessionCoordinator is { } coordinator ? budget => coordinator.ShutdownAsync(budget) : null,
        Quiesce: (LifetimeStep[])
        [
            // THE LAUNCH AND A MODEL DELIVERY BORROW WHAT THE EXIT DISPOSES - the recovery store, the
            // engines they build or replace - so each is one tracked task, cancelled by the exit
            // policy above and joined here; one that outlives the budget keeps everything and
            // escalates like any step. Both read Leaving after every await, so nothing is built once
            // the exit has begun.
            new LifetimeStep("startup", () => Join(Interlocked.Exchange(ref _startup, null))),
            new LifetimeStep("recovery replay", () => Join(Interlocked.Exchange(ref _recoveryReplay, null))),
            new LifetimeStep("history persistence", () => _sessionPersistence.DrainForExitAsync(TimeSpan.FromSeconds(5))),
            new LifetimeStep("model delivery", () => Join(Interlocked.Exchange(ref _modelDelivery, null))),
            new LifetimeStep("onboarding model delivery", () => Join(Interlocked.Exchange(ref _onboardingDelivery, null))),
            // A direct copy's download, cancelled with the launch's token above; joined so its temporary file is closed and gone.
            new LifetimeStep("update download", () => Join(Interlocked.Exchange(ref _updateDownload, null))),
            // The same for one that nobody pressed. An app that leaves for a quiet install is that work, and waits for nothing here.
            new LifetimeStep("quiet update", () => Join(Interlocked.Exchange(ref _quietUpdateWork, null))),
            // Notes or a title typed just before leaving; a refused write ends at once and holds nothing up.
            new LifetimeStep("meeting page save", () => Join(_window?.MeetingPageExitSave)),
            new LifetimeStep("polish warm-up", async () =>
            {
                if (_polishWarmupRequest is { IsPending: true })
                {
                    _logger.Write(new AppLogEntry(DateTimeOffset.UtcNow, AppEventCode.PolishRuntimeSkipped));
                }

                if (_polishWarmup is { } warmup)
                {
                    _polishWarmup = null;
                    try
                    {
                        await warmup.ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                        // The exit cancels an in-flight readiness probe; a cancelled probe is over.
                    }
                }
            }),
            // THE SYSTEM-ENDING NOTE WRITES TO THE RUN-STATE STORE, which the exit closes only once
            // nothing that writes to it is outstanding; a note still writing is joined here, and one
            // that outlives the budget keeps the store open and escalates like any other step.
            new LifetimeStep("system ending note", async () =>
            {
                if (Interlocked.Exchange(ref _systemEndingNote, null) is { } note)
                {
                    try
                    {
                        await note.ConfigureAwait(true);
                    }
                    catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                    {
                        // A NOTE THAT FAILED IS A LOST NOTE, and the record then reads as an
                        // interruption - the honest fallback for an ending Windows made. The exit
                        // only needed the write to be over before the store closes.
                    }
                }
            }),
            new LifetimeStep("heartbeat", async () =>
            {
                var cancellation = Interlocked.Exchange(ref _heartbeatCancellation, null);
                var loop = Interlocked.Exchange(ref _heartbeatLoop, null);
                cancellation?.Cancel();
                if (loop is not null)
                {
                    try
                    {
                        await loop.ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                cancellation?.Dispose();
            }),
        ],
        DisposeSessionDependencies: (LifetimeStep[])
        [
            // Drain EnviousMeet while transcription engine, arbiter, and history store are still alive.
            new LifetimeStep("enviousmeet", async () =>
            {
                DisposeIdleUpdateMeetingHook();
                await DisposeMeetingsAsync().ConfigureAwait(true);
            }),
            // THE SESSION ITSELF IS NOT HERE: the controller, its capture and the delivery route are
            // disposed by the executor's teardown under the session's shutdown, in its order, and a
            // shell that never composed a coordinator never built them either.
            new LifetimeStep("preview engine", async () =>
            {
                if (_previewEngine is { } engine)
                {
                    _previewEngine = null;
                    await engine.DisposeAsync().ConfigureAwait(true);
                }
            }),
            new LifetimeStep("transcription engine", async () =>
            {
                if (_transcriptionEngine is { } engine)
                {
                    _transcriptionEngine = null;
                    await engine.DisposeAsync().ConfigureAwait(true);
                }
            }),
            new LifetimeStep("polish provider", async () =>
            {
                if (_polishProvider is { } provider)
                {
                    _polishProvider = null;
                    await provider.DisposeAsync().ConfigureAwait(true);
                }
            }),
            LifetimeStep.Of("worker arbiter", _resourceArbiter.Dispose),
            LifetimeStep.Of("polish warmup cancellation", () =>
            {
                _polishWarmupCancellation?.Cancel();
                _polishWarmupCancellation?.Dispose();
                _polishWarmupCancellation = null;
            }),
            LifetimeStep.Of("polish lifetime", _polishLifetime.Dispose),
            new LifetimeStep("live preview", () => _livePreview.DisposeAsync().AsTask()),
            new LifetimeStep("watchdog", () => _watchdog.DisposeAsync().AsTask()),
            new LifetimeStep("auto-stop", () => _autoStop.DisposeAsync().AsTask()),
            new LifetimeStep("silent mic monitor", () => _silentMic.DisposeAsync().AsTask()),
            new LifetimeStep("other audio hold", () => _otherAudioHoldCoordinator.DisposeAsync().AsTask()),
            new LifetimeStep("warm audio capture", TearDownWarmAudioCaptureAsync),
            LifetimeStep.Of("history store", _historyStore.Dispose),
            LifetimeStep.Of("recovery store", _recoveryTextStore.Dispose),
            new LifetimeStep("chatgpt auth", DisposeChatGptAuthAsync),
        ],
        DisposeShell: (LifetimeStep[])
        [
            // THE PRESENTATION SESSION: the drain first (the settings write in flight is kept), then
            // the writer's gate and the device catalogue - the one owner of what the window used to
            // build. Closed again by a later call it is a no-op.
            new LifetimeStep("presentation session", async () =>
            {
                if (_presentation is { } presentation)
                {
                    presentation.DeviceCatalog().DevicesChanged -= OnCatalogAudioDevicesChanged;
                    await presentation.DisposeAsync().ConfigureAwait(true);
                }

                var models = _polishModelSource;
                _polishModelSource = null;
                models?.Dispose();
                var ollamaHost = _ollamaModelHost;
                _ollamaModelHost = null;
                ollamaHost?.Dispose();
            }),
            new LifetimeStep("activation channel", async () =>
            {
                if (_activationChannel is { } channel)
                {
                    channel.ActivationReceived -= OnDuplicateActivationReceived;
                    _activationChannel = null;
                    await channel.DisposeAsync().ConfigureAwait(true);
                }
            }),
            LifetimeStep.Of("tray icon", () =>
            {
                var tray = _trayIcon;
                _trayIcon = null;
                tray?.Dispose();
                var foreground = _foregroundHistory;
                _foregroundHistory = null;
                foreground?.Dispose();
            }),
            new LifetimeStep("session coordinator", async () =>
            {
                if (_sessionCoordinator is { } stopped)
                {
                    _sessionCoordinator = null;
                    await stopped.DisposeAsync().ConfigureAwait(true);
                }

                Interlocked.Exchange(ref _recoveryReplayCoordinator, null)?.Dispose();
                _recoveryReplayCancellation.Dispose();
            }),
        ],
        // THE SINGLE-INSTANCE LOCK IS NOT RELEASED HERE, OR ANYWHERE: it is held to the process's end,
        // which the operating system makes for free, so no other launch can begin a run - and write
        // the record - before this run's own completion has landed. An update's restart waits for
        // this process to exit before it launches the next.
        CompleteRun: (fence, cancellation) => _runId is { } runId
            ? _runStateStore.CompleteRunAsync(runId, DateTimeOffset.UtcNow, fence, cancellation)
            : Task.FromResult(true),
        CloseRunState: _runStateStore.Dispose,
        DisposeLogger: async () =>
        {
            RuntimeWorkerSupervisor.AbnormalWorkerExitObserved -= OnAbnormalWorkerExitObserved;
            if (_observabilityService is { } observabilityService)
            {
                _observabilityService = null;
                await observabilityService.DisposeAsync().ConfigureAwait(false);
            }

            _feedbackCoordinator?.Dispose();
            _feedbackCoordinator = null;
            _feedbackOutbox?.Dispose();
            _feedbackOutbox = null;
            _feedbackSender?.Dispose();
            _feedbackSender = null;

            await _logger.DisposeAsync().ConfigureAwait(false);
        },
        PreserveInFlightDictation: PreserveInFlightDictationOnExitAsync);

    private async Task PreserveInFlightDictationOnExitAsync(TimeSpan window)
    {
        await ExitSteps.PreserveInFlightDictationAsync(
            _sessionCoordinator,
            budget => _textTargetAdapter?.DrainPendingCleanupAsync(budget) ?? Task.CompletedTask,
            _sessionPersistence,
            window).ConfigureAwait(true);
    }

    /// <summary>A tracked task's join for a lifetime step: taken once, its own ending swallowed - the exit only needs it over.</summary>
    private static async Task Join(Task? tracked)
    {
        if (tracked is null)
        {
            return;
        }

        try
        {
            await tracked.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // A launch or a delivery cut short by the exit policy, or one that failed on its own and
            // said so on its surface; the step needed it over, not successful.
        }
    }

    /// <summary>
    /// Ends the process when the exit could not: something would not finish inside the budget and is
    /// still running, holding whatever it holds; the log has said so and been closed; the next launch
    /// reads an interrupted run. The exit code is the escalation's own, so a harness can tell it apart.
    /// </summary>
    /// <remarks>
    /// THE DELETION IS NOT DROPPED BECAUSE THE EXIT WAS NOT CLEAN. The person asked for their data to be
    /// removed and was told the app would close to do it; an exit that escalates still reaches here, so the
    /// folder is emptied as far as it can be, and whatever was still held is counted for the next launch.
    /// </remarks>
    private sealed class HostTerminator(Action beforeExit) : IHostTerminator
    {
        public const int ExitCode = 70;

        public void Terminate(ExitReport report)
        {
            try
            {
                beforeExit();
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // The process is ending either way; a failure here must not stop it ending.
            }

            Environment.Exit(ExitCode);
        }
    }
}
