using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Lifecycle;

namespace EnviousWispr.App;

/// <summary>Automatic updates in a copy installed from our website: the quiet download, the install while nobody is at the PC, and the one notice.</summary>
/// <remarks>
/// ONE WRITER AT A TIME. Only the minute tick starts quiet work, and never while a pressed install runs; a press cancels
/// quiet work and waits until it ended. All of this runs on the UI thread, so no question here is answered twice.
///
/// QUIET MEANS NO CUE EITHER. While the update really is under way by itself there is no banner, badge or notice. Where
/// the app cannot go on by itself, the person is told as if automatic updates were off.
/// </remarks>
public partial class App
{
    private DirectUpdateOffer? _quietUpdateOffer;
    private QuietUpdateStep _quietUpdateStep;
    private Task? _quietUpdateWork;
    private DirectUpdateOffer? _quietUpdateWorkOffer;
    // Set only while quiet work runs, so that a press, the switch or another offer can stop it.
    private CancellationTokenSource? _quietUpdateStop;
    // The version that is saved as given up only because the app is about to leave for it.
    private string? _quietInstallVersion;
    private int _quietDownloadTries;
    private TimeSpan _nextQuietDownload;
    // Until when what a press was told stays on the card.
    private TimeSpan _pressAnswerUntil;
    private volatile bool _updaterRunsInBackground;
    private bool _tellingOfUpdate;

    /// <summary>Counts an offer that was accepted, and stops quiet work for another one. The caller tells the screen.</summary>
    private void OnUpdateOfferAccepted()
    {
        if (_directUpdate?.Offer is { } offer)
        {
            _observabilityService?.RecordUpdateOffered(
                _directUpdate.InstalledVersion,
                offer.Version.ToDisplayString(),
                _settings.InstallWebsiteUpdatesAutomatically);
        }

        FollowUpdateOffer(redraw: false);
    }

    /// <summary>The switch takes effect at once: off stops quiet work and brings the cues back, on hides them.</summary>
    private void OnQuietUpdatesSwitched(bool on)
    {
        if (_directUpdate is not { } update)
        {
            return;
        }

        if (on)
        {
            ForgetQuietDownloadTries();
            update.RestartWait();
        }

        FollowUpdateOffer(redraw: true);
        _ = TellOfUpdateAsync();
    }

    /// <summary>Works out what the offer waits for now, stops quiet work that no longer fits it, and shows a change.</summary>
    /// <param name="redraw">False where the caller is about to draw the card itself.</param>
    private void FollowUpdateOffer(bool redraw)
    {
        if (_directUpdate is not { } update)
        {
            return;
        }

        var offer = update.Offer;
        if (_quietUpdateOffer != offer)
        {
            _quietUpdateOffer = offer;
            ForgetQuietDownloadTries();
        }

        var step = QuietUpdatePolicy.NextStep(ReadQuietUpdateFacts(update, offer));
        if (!QuietUpdatePolicy.HoldsCues(step) || _quietUpdateWorkOffer != offer)
        {
            _quietUpdateStop?.Cancel();
        }

        if (step == _quietUpdateStep)
        {
            return;
        }

        _quietUpdateStep = step;
        _window?.SetQuietUpdateStage(QuietUpdateStageOf(step), QuietUpdatePolicy.HoldsCues(step));
        ShowUpdateInTray();

        // A check the person asked for, or an install they pressed, has the card and draws it when it ends.
        if (redraw && offer is not null && !_updateCheckAsked && !UpdateInstallPressed)
        {
            var result = new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, offer.Version.ToDisplayString());
            ApplyStoreUpdateResult(result);
            _window?.SetUpdateStatus(result);
        }
    }

    private QuietUpdateFacts ReadQuietUpdateFacts(DirectUpdateService update, DirectUpdateOffer? offer)
    {
        var facts = new QuietUpdateFacts(
            SwitchedOn: _settings.InstallWebsiteUpdatesAutomatically,
            Offered: offer is not null,
            GivenUp: IsGivenUp(offer),
            InstallPressed: UpdateInstallPressed || UpdateClock() < _pressAnswerUntil,
            Downloaded: update.ReadySince() is not null,
            NetworkThere: true,
            Metered: false,
            HasRoom: true);

        // Windows is asked about the network and the disk only when a download needs the answer.
        return offer is null || QuietUpdatePolicy.NextStep(facts) != QuietUpdateStep.Download
            ? facts
            : facts with
            {
                NetworkThere = IsNetworkThere(),
                Metered = WindowsNetworkCost.IsMetered(),
                // A download under way has already used part of the room it was given.
                HasRoom = _quietUpdateStop is not null || update.HasRoomFor(offer),
            };
    }

    private bool IsGivenUp(DirectUpdateOffer? offer) =>
        offer?.Version.ToDisplayString() is { } version &&
        string.Equals(_settings.GivenUpUpdateVersion, version, StringComparison.Ordinal) &&
        !string.Equals(_quietInstallVersion, version, StringComparison.Ordinal);

    private static QuietUpdateStage? QuietUpdateStageOf(QuietUpdateStep step) => step switch
    {
        QuietUpdateStep.Download => QuietUpdateStage.Downloading,
        QuietUpdateStep.WaitForUnmeteredNetwork => QuietUpdateStage.WaitingForUnmeteredNetwork,
        QuietUpdateStep.Install => QuietUpdateStage.Ready,
        _ => null,
    };

    private void ForgetQuietDownloadTries()
    {
        _quietDownloadTries = 0;
        _nextQuietDownload = TimeSpan.Zero;
        _pressAnswerUntil = TimeSpan.Zero;
    }

    /// <summary>Starts what the offer waits for, when its moment has come. Called by the minute tick and by nothing else.</summary>
    private async Task ContinueQuietUpdateAsync(DirectUpdateService update)
    {
        if (_quietUpdateOffer is not { } offer || _quietUpdateWork is { IsCompleted: false })
        {
            return;
        }

        if (_quietUpdateStep == QuietUpdateStep.Download)
        {
            if (QuietUpdatePolicy.GivesUpDownloading(_quietDownloadTries))
            {
                await GiveUpQuietUpdateAsync(update, offer, AutomaticUpdateEnd.DownloadFailed).ConfigureAwait(true);
            }
            else if (UpdateClock() >= _nextQuietDownload && IsNetworkThere())
            {
                StartQuietUpdateWork(offer, stop => DownloadQuietlyAsync(update, offer, stop));
            }
        }
        else if (_quietUpdateStep == QuietUpdateStep.Install)
        {
            // THE LIMIT FIRST. An install may start every minute and be refused every minute, as while a file's words are
            // not saved, and the version would then never be offered openly.
            if (update.ReadySince() is { } since && QuietUpdatePolicy.GivesUpWaiting(DateTimeOffset.UtcNow - since))
            {
                await GiveUpQuietUpdateAsync(update, offer, AutomaticUpdateEnd.WaitedTooLong).ConfigureAwait(true);
            }
            else if (MayInstallQuietlyNow())
            {
                StartQuietUpdateWork(offer, stop => InstallQuietlyAsync(update, offer, stop));
            }
        }
    }

    /// <summary>Stops a quiet download at once when the connection now costs money. What arrived stays.</summary>
    /// <remarks>
    /// THE NEXT TICK DECIDES what follows and what the card says. While a PC changes networks there is for a moment no
    /// connection to ask about, and the banner must not come and go with it. A pressed download goes on.
    /// </remarks>
    private void OnConnectionChanged() => PostToLiveWindow(window =>
    {
        if (_quietUpdateStep == QuietUpdateStep.Download && WindowsNetworkCost.IsMetered())
        {
            _quietUpdateStop?.Cancel();
        }
    });

    private void StartQuietUpdateWork(DirectUpdateOffer offer, Func<CancellationToken, Task> work)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_startupCancellation.Token);
        _quietUpdateStop = stop;
        _quietUpdateWorkOffer = offer;
        _quietUpdateWork = RunQuietUpdateWorkAsync(work, stop);
    }

    private async Task RunQuietUpdateWorkAsync(Func<CancellationToken, Task> work, CancellationTokenSource stop)
    {
        try
        {
            await work(stop.Token).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Stopped, or a failure nobody named. Nothing was shown, and a later tick asks again.
        }
        finally
        {
            _quietUpdateStop = null;
            stop.Dispose();
        }
    }

    /// <summary>Cancels quiet work and waits until it ended, so that two downloads never write one file.</summary>
    private async Task StopQuietUpdateAsync()
    {
        _quietUpdateStop?.Cancel();
        if (_quietUpdateWork is { } work)
        {
            await work.ConfigureAwait(true);
        }
    }

    private async Task DownloadQuietlyAsync(DirectUpdateService update, DirectUpdateOffer offer, CancellationToken stop)
    {
        var ready = await update.DownloadAsync(stop).ConfigureAwait(true);
        if (stop.IsCancellationRequested || update.Offer != offer)
        {
            return;
        }

        // ONE THAT CAME IS COUNTED TOO. Its file may be gone a minute later, as when a virus scanner takes it away, and
        // without the count it would be fetched again every minute for ever.
        _nextQuietDownload = UpdateClock() + QuietUpdatePolicy.DownloadRetryWait;
        _quietDownloadTries++;
        if (ready)
        {
            FollowUpdateOffer(redraw: true);
        }
        else if (QuietUpdatePolicy.GivesUpDownloading(_quietDownloadTries))
        {
            await GiveUpQuietUpdateAsync(update, offer, AutomaticUpdateEnd.DownloadFailed).ConfigureAwait(true);
        }
    }

    /// <summary>Verifies and unpacks, asks a last time whether nobody is there, and leaves for the update.</summary>
    /// <remarks>It never waits for a meeting to end and leaves then, as a pressed install does: it is refused, and a later tick asks again.</remarks>
    private async Task InstallQuietlyAsync(DirectUpdateService update, DirectUpdateOffer offer, CancellationToken stop)
    {
        // AN UPDATE THE PERSON DID NOT PRESS WAITS, without asking, while a file's words would be lost. Ref: #732.
        if (_window is not { } page || await page.FileWordsAtRiskAsync().ConfigureAwait(true) || stop.IsCancellationRequested)
        {
            return;
        }

        // WITHOUT THE SESSION HOLD: this takes seconds, and somebody who comes back meanwhile can dictate at once.
        var status = await update.PrepareQuietInstallAsync(stop).ConfigureAwait(true);
        if (stop.IsCancellationRequested || Leaving || update.Offer != offer)
        {
            return;
        }

        if (status is UpdateOperationStatus.Unverified or UpdateOperationStatus.NotInstalled)
        {
            var reason = status == UpdateOperationStatus.Unverified
                ? AutomaticUpdateEnd.Unverified
                : AutomaticUpdateEnd.NotUnpacked;
            await GiveUpQuietUpdateAsync(update, offer, reason).ConfigureAwait(true);
            return;
        }

        if (status != UpdateOperationStatus.Installing)
        {
            return;
        }

        var version = offer.Version.ToDisplayString();
        _quietInstallVersion = version;
        try
        {
            // SAVED AS GIVEN UP BEFORE THE APP LEAVES. An update that fails puts this version back and opens it, and that
            // start must not try again by itself. Without the save nothing would stop the two from taking turns for ever.
            if (!await SaveUpdateSettingsAsync(current => current with { GivenUpUpdateVersion = version }).ConfigureAwait(true))
            {
                return;
            }

            // NO AWAIT FROM THE FIRST QUESTION TO THE EXIT. Somebody may have come back during the seconds above; from
            // the last answer on, the app is leaving and refuses every new job, so nothing can begin in between.
            if (stop.IsCancellationRequested ||
                Leaving ||
                !_settings.InstallWebsiteUpdatesAutomatically ||
                update.Offer != offer ||
                !MayInstallQuietlyNow() ||
                TryHoldForQuietInstall() is not { } hold)
            {
                _ = await SaveUpdateSettingsAsync(current => current.GivenUpUpdateVersion == version
                    ? current with { GivenUpUpdateVersion = null }
                    : current).ConfigureAwait(true);
                return;
            }

            Volatile.Write(ref _updateInstallHold, hold);
            _updaterRunsInBackground = true;
            // The exit waits for quiet work to end, and this is that work.
            _quietUpdateWork = null;
            _observabilityService?.RecordUpdateInstallStarted(update.InstalledVersion, version, UpdateInstallSource.Automatic);
            await FinishStoreUpdateInstallAndExitAsync(relaunchAfterExit: false).ConfigureAwait(true);
        }
        finally
        {
            _quietInstallVersion = null;
        }
    }

    private IDisposable? TryHoldForQuietInstall() =>
        (_sessionCoordinator?.TryHold(SessionHolder.UpdateApply) ?? new SessionHoldAttempt(NoScope.Instance)).Hold;

    private bool MayInstallQuietlyNow() =>
        _window is { } window &&
        QuietUpdatePolicy.MayInstall(new QuietUpdateMoment(
            WindowsAwayProbe.Read(),
            WindowOpen: window.AppWindow.IsVisible,
            SetupComplete: _settings.HasCompletedOnboarding,
            WorkRunning: IsAnyWorkRunning()));

    /// <summary>
    /// What a quiet install must not cut short: speech in any form, a summary or a second polish being written, a model on
    /// its way, a graphics check, or a shortcut being chosen.
    /// </summary>
    private bool IsAnyWorkRunning() =>
        IsSpeechWanted ||
        _window?.IsWritingMeetingSummary == true ||
        Volatile.Read(ref _repolishInFlight) > 0 ||
        _keybindCaptureActive ||
        _graphicsCheckStop is not null ||
        _modelDownload is not null ||
        _modelDelivery is { IsCompleted: false } ||
        _onboardingDelivery is { IsCompleted: false } ||
        _presentation?.Ollama?.Changing == true ||
        _presentation?.SummaryOllama?.Changing == true;

    /// <summary>Offers the version openly from now on. The offer stays, so the Install button works at once.</summary>
    private async Task GiveUpQuietUpdateAsync(DirectUpdateService update, DirectUpdateOffer offer, AutomaticUpdateEnd reason)
    {
        var version = offer.Version.ToDisplayString();

        // In memory first: the cues come back now, also when the disk is slow or refuses.
        _settings = _settings with { GivenUpUpdateVersion = version };
        _observabilityService?.RecordAutomaticUpdateGivenUp(update.InstalledVersion, version, reason);
        FollowUpdateOffer(redraw: true);
        _ = await SaveUpdateSettingsAsync(current => current with { GivenUpUpdateVersion = version }).ConfigureAwait(true);
        await TellOfUpdateAsync().ConfigureAwait(true);
    }

    /// <summary>Says once per version that it is available, when the person cannot see the banner and is not in the middle of something.</summary>
    /// <remarks>A moment that does not fit is asked again at the next tick.</remarks>
    private async Task TellOfUpdateAsync()
    {
        if (_directUpdate is null ||
            _tellingOfUpdate ||
            Leaving ||
            _window is not { } window ||
            !_storeUpdateAvailable ||
            _storeUpdateVersion is not { } version ||
            QuietUpdatePolicy.HoldsCues(_quietUpdateStep) ||
            UpdateInstallPressed ||
            string.Equals(_settings.NotifiedUpdateVersion, version, StringComparison.Ordinal))
        {
            return;
        }

        var seen = window.IsUpdateBannerInFront;
        if (!seen && (window.IsInFront || IsSpeechWanted || WindowsAwayProbe.Read().FullScreenApp == true))
        {
            return;
        }

        _tellingOfUpdate = true;
        try
        {
            // SAVED FIRST: a notice that could not be remembered would come again at every start.
            if (await SaveUpdateSettingsAsync(current => current with { NotifiedUpdateVersion = version }).ConfigureAwait(true) &&
                !seen &&
                !Leaving)
            {
                _trayIcon?.ShowUpdateNotice(UpdateSourcePresentation.NoticeTitle, UpdateSourcePresentation.NoticeText(version));
            }
        }
        finally
        {
            _tellingOfUpdate = false;
        }
    }

    /// <summary>Saves what the updater must remember across a restart; false when it did not reach the disk.</summary>
    private async Task<bool> SaveUpdateSettingsAsync(Func<AppSettings, AppSettings> change)
    {
        if (_presentation is not { } presentation || !presentation.TryEnter(out var lease))
        {
            return false;
        }

        using (lease)
        {
            if (!(await presentation.Settings.SaveAsync(change).ConfigureAwait(true)).Saved)
            {
                return false;
            }
        }

        // OUR OWN FIELD ONLY. A choice the window has saved but not published yet must still arrive as a change.
        _settings = change(_settings);
        return true;
    }
}
