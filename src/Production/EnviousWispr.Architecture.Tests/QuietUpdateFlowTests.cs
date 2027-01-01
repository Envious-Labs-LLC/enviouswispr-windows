namespace EnviousWispr.Architecture.Tests;

/// <summary>The order in which a website copy updates itself, read from the source, because only the order keeps these promises.</summary>
public sealed class QuietUpdateFlowTests
{
    private const string LastQuestions = "if (stop.IsCancellationRequested ||\n                Leaving ||";

    private static readonly string Quiet = AppSource("App.QuietUpdate.cs");
    private static readonly string Direct = AppSource("App.DirectUpdate.cs");

    // When this fails, an update that keeps failing closes and opens the app in turns, or closes it under a dictation.
    [Fact]
    public void AQuietInstallUnpacksWithoutTheHoldSavesAndAsksLastBeforeItLeaves()
    {
        var install = Between(Quiet, "Task InstallQuietlyAsync(", "private IDisposable? TryHoldForQuietInstall()");
        AssertInOrder(
            install,
            "page.FileWordsAtRiskAsync()",
            "update.PrepareQuietInstallAsync(stop)",
            "if (!await SaveUpdateSettingsAsync(current => current with { GivenUpUpdateVersion = version })",
            LastQuestions,
            "!_settings.InstallWebsiteUpdatesAutomatically ||",
            "update.Offer != offer ||",
            "!MayInstallQuietlyNow() ||",
            "TryHoldForQuietInstall() is not { } hold)",
            "with { GivenUpUpdateVersion = null }",
            "return;",
            "Volatile.Write(ref _updateInstallHold, hold);",
            "_updaterRunsInBackground = true;",
            "UpdateInstallSource.Automatic",
            "FinishStoreUpdateInstallAndExitAsync(relaunchAfterExit: false)");

        // From the last questions to the exit nothing waits: not the questions, not what follows a yes, not the exit's start.
        Assert.DoesNotContain("await", Between(install, LastQuestions, "{ } hold)"), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "await",
            Between(install, "Volatile.Write(ref _updateInstallHold, hold);", "await FinishStoreUpdateInstallAndExitAsync("),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "await",
            Between(
                AppSource("App.TrayAndLifecycle.cs"),
                "Task FinishStoreUpdateInstallAndExitAsync(bool relaunchAfterExit)",
                "_exitRequested = true;"),
            StringComparison.Ordinal);

        // Nobody is there to read a notice, and it does not wait for a meeting to end and leave then.
        string[] unwanted = ["BringToFront", "ShowUpdateHandOverAsync", "_pendingUpdateInstallExit", "ShowMessage"];
        Assert.All(unwanted, part => Assert.DoesNotContain(part, Quiet, StringComparison.Ordinal));
    }

    // When this fails, two downloads write one file, or a press does nothing while a quiet install is under way.
    [Fact]
    public void ThePressEndsQuietWorkBeforeItsOwnDownloadAndOnlyTheTickStartsQuietWork()
    {
        AssertInOrder(
            Direct,
            "Task<bool> DownloadDirectUpdateAsync()",
            "if (Leaving || DirectInstallRunning)",
            "FollowUpdateOffer(redraw: false);",
            "UpdateInstallSource.Button",
            "DownloadAfterQuietWorkAsync(update)");
        AssertInOrder(
            Between(Direct, "async Task<bool> DownloadAfterQuietWorkAsync(", "    }"),
            "await StopQuietUpdateAsync()",
            "update.DownloadAsync(");
        AssertInOrder(
            Between(Quiet, "async Task StopQuietUpdateAsync()", "private async Task DownloadQuietlyAsync("),
            "_quietUpdateStop?.Cancel();",
            "await work");

        var start = Between(Quiet, "async Task ContinueQuietUpdateAsync(", "private void StartQuietUpdateWork(");
        AssertInOrder(start, "_quietUpdateWork is { IsCompleted: false }", "IsNetworkThere()", "DownloadQuietlyAsync(", "InstallQuietlyAsync(");
        Assert.Equal(2, Count(start, "StartQuietUpdateWork("));

        // An install that starts and is refused every minute must still end in an open offer.
        AssertInOrder(start, "GivesUpWaiting(", "AutomaticUpdateEnd.WaitedTooLong", "if (MayInstallQuietlyNow())");

        // A connection that starts to cost money stops the quiet download alone, and changes nothing on the screen.
        AssertInOrder(Direct, "using var connection = WindowsNetworkCost.Watch(OnConnectionChanged);", "WaitForNextTickAsync(");
        var changed = Between(Quiet, "private void OnConnectionChanged()", "    });");
        AssertInOrder(changed, "QuietUpdateStep.Download && WindowsNetworkCost.IsMetered()", "_quietUpdateStop?.Cancel();");
        Assert.DoesNotContain("FollowUpdateOffer", changed, StringComparison.Ordinal);

        // A finished file that disappears is a try as well, or it would be fetched every minute for ever.
        AssertInOrder(start, "GivesUpDownloading(_quietDownloadTries)", "UpdateClock() >= _nextQuietDownload");
        AssertInOrder(
            Between(Quiet, "async Task DownloadQuietlyAsync(", "private async Task InstallQuietlyAsync("),
            "if (stop.IsCancellationRequested || update.Offer != offer)",
            "_quietDownloadTries++;",
            "if (ready)");
        Assert.Equal(3, Count(Quiet, "StartQuietUpdateWork("));
        Assert.Equal(1, Count(Quiet, "ContinueQuietUpdateAsync("));
        Assert.Equal(1, Count(Direct, "ContinueQuietUpdateAsync("));
        Assert.Contains("InstallPressed: UpdateInstallPressed || UpdateClock() < _pressAnswerUntil,", Quiet, StringComparison.Ordinal);

        // Why a press did not install stays readable, and a new version or the switch does not wait for that.
        AssertInOrder(
            Between(AppSource("App.TrayAndLifecycle.cs"), "async void OnUpdateApplyRequested()", "_updatePresses--;"),
            "finally",
            "_pressAnswerUntil = UpdateClock() + QuietUpdatePolicy.PressAnswerStays;");
        Assert.Contains("_pressAnswerUntil = TimeSpan.Zero;", Between(Quiet, "void ForgetQuietDownloadTries()", "    }"), StringComparison.Ordinal);
    }

    // When this fails, an update that nobody pressed closes the app on work somebody started and left to finish.
    [Fact]
    public void AQuietInstallWaitsForEveryJobThatWouldBeLost()
    {
        var work = Between(Quiet, "private bool IsAnyWorkRunning() =>", ";");
        string[] jobs =
        [
            "IsSpeechWanted", "IsWritingMeetingSummary", "_repolishInFlight", "_keybindCaptureActive", "_graphicsCheckStop",
            "_modelDownload", "_modelDelivery", "_onboardingDelivery", "Ollama?.Changing",
        ];
        Assert.All(jobs, job => Assert.Contains(job, work, StringComparison.Ordinal));
    }

    // When this fails, the looks stop for good after one bad minute, or a look that failed waits an hour for the next.
    [Fact]
    public void OneTickAMinuteLooksAndEveryLookThatEndedCounts()
    {
        Assert.Equal(1, Count(Direct + Quiet, "new PeriodicTimer("));
        AssertInOrder(
            Between(Direct, "async Task LookAfterUpdatesAsync(", "private async Task LookAfterUpdateOnceAsync("),
            "NetworkAvailabilityChanged += ",
            "new PeriodicTimer(TimeSpan.FromMinutes(1))",
            "WaitForNextTickAsync(",
            "try",
            "await LookAfterUpdateOnceAsync(update)",
            "catch (Exception exception)",
            "catch (OperationCanceledException)",
            "finally",
            "NetworkAvailabilityChanged -= ");
        AssertInOrder(
            Between(Direct, "async Task LookAfterUpdateOnceAsync(", "private void OnNetworkAvailabilityChanged("),
            "_updateSchedule.IsDue(UpdateClock())",
            "CheckForStoreUpdatesAtLaunchAsync()",
            "HasFailedFor(UpdateClock(), QuietUpdatePolicy.CheckFailingAfter) && IsNetworkThere()",
            "FollowUpdateOffer(redraw: true);",
            "ContinueQuietUpdateAsync(update)",
            "TellOfUpdateAsync()");
        AssertInOrder(
            Between(
                AppSource("App.TrayAndLifecycle.cs"),
                "Task<UpdateOperationResult> ExecuteStoreUpdateCheckAsync()",
                "private void ApplyStoreUpdateResult("),
            "var answer = UpdateOperationStatus.Failed;",
            "answer = result.Status;",
            "_directUpdate?.AcceptCheck();",
            "OnUpdateOfferAccepted();",
            "finally",
            "TellUpdateSchedule(answer);");
    }

    // When this fails, giving up or switching off leaves the person without a banner, or shows one beside a quiet download.
    [Fact]
    public void TheCuesWaitOnlyWhileTheUpdateIsUnderWayByItself()
    {
        Assert.Contains(
            "assessment.ShouldShowBanner && !_updateCuesHeld",
            AppSource("MainWindow.DiagnosticsAndUpdates.cs"),
            StringComparison.Ordinal);
        Assert.Contains(
            "_storeUpdateAvailable && !QuietUpdatePolicy.HoldsCues(_quietUpdateStep)",
            AppSource("App.TrayAndLifecycle.cs"),
            StringComparison.Ordinal);
        AssertInOrder(
            Between(Quiet, "async Task GiveUpQuietUpdateAsync(", "private async Task TellOfUpdateAsync("),
            "_settings = _settings with { GivenUpUpdateVersion = version };",
            "RecordAutomaticUpdateGivenUp(",
            "FollowUpdateOffer(redraw: true);",
            "await SaveUpdateSettingsAsync(",
            "TellOfUpdateAsync()");
        AssertInOrder(
            AppSource("App.xaml.cs"),
            "previousQuietUpdates != settings.InstallWebsiteUpdatesAutomatically",
            "OnQuietUpdatesSwitched(settings.InstallWebsiteUpdatesAutomatically);");
    }

    // When this fails, the same notice comes again at every start.
    [Fact]
    public void ANoticeIsRememberedBeforeItIsShown() =>
        AssertInOrder(
            Between(Quiet, "async Task TellOfUpdateAsync()", "private async Task<bool> SaveUpdateSettingsAsync("),
            "QuietUpdatePolicy.HoldsCues(_quietUpdateStep)",
            "_settings.NotifiedUpdateVersion, version",
            "window.IsInFront || IsSpeechWanted || WindowsAwayProbe.Read().FullScreenApp == true",
            "if (await SaveUpdateSettingsAsync(current => current with { NotifiedUpdateVersion = version })",
            "!seen",
            "ShowUpdateNotice(");

    // When this fails, a window opens by itself on a PC nobody is at, or takes the keyboard from somebody who came back.
    [Fact]
    public void AStartAfterAQuietInstallShowsNoWindow()
    {
        AssertInOrder(
            AppSource("App.xaml.cs"),
            "settings.HasCompletedOnboarding &&",
            "DirectUpdatePolicy.StartedInBackground(Environment.GetCommandLineArgs())",
            "_window.StartHidden();",
            "_window.ActivateWhenDrawn(",
            "AppEventCode.WindowShown");
        var hidden = Between(AppSource("MainWindow.Shell.cs"), "public void StartHidden()", "private async Task RevealAfterAsync(");
        AssertInOrder(
            hidden,
            "WindowCloak.TrySet(hwnd, cloaked: true)",
            "WindowCloak.FrameCommittedAsync(",
            "AppWindow.Show(activateWindow: false);",
            "if (_firstShow is not null)",
            "AppWindow.Hide();",
            "Reveal();");
        Assert.DoesNotContain("Activate()", hidden, StringComparison.Ordinal);
        AssertInOrder(
            Direct,
            "update.TryStartUpdate(_updaterRunsInBackground)",
            "TryStartThisCopyAgain(update.InstalledVersion, _updaterRunsInBackground)",
            "DirectUpdatePolicy.RestartArguments(version, inBackground)");
    }

    // When this fails, the switch of a website copy changes nothing, or the Store's stored choice installs updates nobody chose.
    [Fact]
    public void AWebsiteCopysSwitchSavesItsOwnChoiceAndLeavesTheStoresAlone()
    {
        var settings = AppSource("MainWindow.Settings.cs");
        AssertInOrder(
            settings,
            "InstallUpdatesAutomatically: _installOrigin.UpdatesFromWebsite()",
            "? prefs.InstallUpdatesAutomatically",
            ": InstallUpdatesAutomaticallyToggle?.IsOn ?? prefs.InstallUpdatesAutomatically);");
        AssertInOrder(
            settings,
            "Task SaveInstallUpdatesAutomaticallyAsync() => _installOrigin.UpdatesFromWebsite()",
            "? SaveInstallWebsiteUpdatesAutomaticallyAsync()",
            "async Task SaveInstallWebsiteUpdatesAutomaticallyAsync()",
            "var on = toggle.IsOn;",
            "InstallWebsiteUpdatesAutomatically = on,",
            "GivenUpUpdateVersion = on ? null : current.GivenUpUpdateVersion,");
        Assert.DoesNotContain("Preferences.InstallUpdatesAutomatically", Quiet + Direct, StringComparison.Ordinal);
    }

    private static string Between(string source, string from, string to)
    {
        var start = source.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{from}' is missing.");
        var end = source.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"'{to}' is missing, or not after '{from}'.");
        return source[start..end];
    }

    private static int Count(string source, string part) => source.Split(part).Length - 1;

    private static void AssertInOrder(string source, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var found = source.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"'{part}' is missing, or not after the part before it.");
            at = found + part.Length;
        }
    }

    private static string AppSource(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "src", "Production", "EnviousWispr.App", fileName)).ReplaceLineEndings("\n");
    }
}
