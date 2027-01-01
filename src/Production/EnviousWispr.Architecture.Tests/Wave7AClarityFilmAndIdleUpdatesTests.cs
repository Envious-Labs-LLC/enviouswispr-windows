using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave7AClarityFilmAndIdleUpdatesTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public async Task InstallUpdatesAutomaticallyDefaultsTrueMigratesFromV39AndPersistsThroughSettingsPresenter()
    {
        Assert.True(UserPreferences.Default.InstallUpdatesAutomatically);
        Assert.True(AppSettings.CurrentSchemaVersion >= 40);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 33);

        await WithTemporaryDirectoryAsync(async directory =>
        {
            var settingsPath = Path.Combine(directory, "settings-v39-missing.json");
            var legacyV39 = JsonSettingsStoreTests.CreatePopulatedSettings() with { SchemaVersion = 39 };
            var root = JsonNode.Parse(
                JsonSerializer.Serialize(legacyV39, JsonSettingsStore.SerializerOptions))!.AsObject();
            root["preferences"]!.AsObject().Remove("installUpdatesAutomatically");
            await File.WriteAllTextAsync(settingsPath, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var loaded = await new JsonSettingsStore(settingsPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, loaded.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.Settings.SchemaVersion);
            Assert.True(loaded.Settings.Preferences.InstallUpdatesAutomatically);

            var explicitFalsePath = Path.Combine(directory, "settings-v39-false.json");
            var falseV39 = legacyV39 with
            {
                Preferences = legacyV39.Preferences with { InstallUpdatesAutomatically = false },
            };
            await File.WriteAllTextAsync(
                explicitFalsePath,
                JsonSerializer.Serialize(falseV39, JsonSettingsStore.SerializerOptions));
            var loadedFalse = await new JsonSettingsStore(explicitFalsePath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, loadedFalse.Status);
            Assert.False(loadedFalse.Settings.Preferences.InstallUpdatesAutomatically);

            var profilePath = Path.Combine(directory, "profile-v32-missing.json");
            var legacyProfile = JsonSettingsStoreTests.CreatePopulatedSettings().ToPortableProfile() with
            {
                SchemaVersion = 32,
            };
            var profileRoot = JsonNode.Parse(
                JsonSerializer.Serialize(legacyProfile, JsonSettingsStore.SerializerOptions))!.AsObject();
            profileRoot["preferences"]!.AsObject().Remove("installUpdatesAutomatically");
            await File.WriteAllTextAsync(profilePath, profileRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var imported = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, imported.Profile?.SchemaVersion);
            Assert.True(imported.Profile?.Preferences.InstallUpdatesAutomatically);
        });

        var store = new InMemorySettingsStore();
        using var presenter = new SettingsPresenter(store, AppSettings.Default);
        var input = new GeneralSettingsInput(
            RecordingShortcut: DictationPreferences.Default.PushToTalkGesture,
            CancelShortcut: DictationPreferences.Default.CancelGesture,
            QuickAddShortcut: DictationPreferences.Default.QuickAddGesture,
            FinalEngineIndex: 0,
            WordCorrection: true,
            FillerRemoval: true,
            EmojiFormatter: true,
            SpokenPunctuation: true,
            WhisperLanguage: "en",
            EnglishSpellingIndex: 0,
            RecordingModeIndex: 0,
            EscapeRecovery: true,
            AutoStop: false,
            AutoStopSeconds: 3,
            PolishProviderIndex: 0,
            PolishModel: string.Empty,
            OllamaEndpoint: string.Empty,
            HistoryEnabled: true,
            HistoryRetentionDays: 30,
            ThemeIndex: 0,
            LivePreview: false,
            OverlayPositionIndex: 0,
            LevelRailPill: false,
            PlayRecordingSounds: true,
            RecordingSoundPairing: RecordingSoundPairing.WhisperTick,
            CopyInsteadOfPaste: false,
            LocalDiagnostics: true,
            DiagnosticRetentionDays: 14,
            ShareTelemetry: false,
            TelemetryAvailable: false,
            PasteLastShortcut: DictationPreferences.Default.PasteLastGesture,
            CopyLastShortcut: DictationPreferences.Default.CopyLastGesture,
            InstallUpdatesAutomatically: false);

        var outcome = await presenter.SaveGeneralAsync(input);
        Assert.Equal(GeneralSaveStatus.Saved, outcome.Status);
        Assert.NotNull(store.Saved);
        Assert.False(store.Saved!.Preferences.InstallUpdatesAutomatically);
    }

    [Fact]
    public void IdleUpdatePolicyGuardsEligibilityAndSuppressesFailedOrDeclinedVersionsOnlyUntilNewVersion()
    {
        Assert.True(IdleUpdatePolicy.ShouldAutoApply(
            isStoreInstalled: true,
            autoInstallEnabled: true,
            updateAvailable: true,
            availableVersion: "2.4.0",
            suppressedVersionKey: null,
            isExitRequested: false,
            isDisposed: false,
            hasInFlightInstall: false,
            isMeetingRecording: false));

        Assert.False(IdleUpdatePolicy.ShouldAutoApply(false, true, true, "2.4.0", null, false, false, false, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, false, true, "2.4.0", null, false, false, false, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, false, "2.4.0", null, false, false, false, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", null, true, false, false, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", null, false, true, false, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", null, false, false, true, false));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", null, false, false, false, true));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", null, false, false, false, false, isSilentInstallSupported: false));

        var declinedKey = IdleUpdatePolicy.NormalizeVersionKey("2.4.0");
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.0", declinedKey, false, false, false, false));
        Assert.True(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.4.1", declinedKey, false, false, false, false));

        var pendingKey = IdleUpdatePolicy.NormalizeVersionKey("  ");
        Assert.Equal("(pending)", pendingKey);
        Assert.True(IdleUpdatePolicy.IsVersionSuppressed(null, pendingKey));
        Assert.False(IdleUpdatePolicy.ShouldAutoApply(true, true, true, null, pendingKey, false, false, false, false));
        Assert.True(IdleUpdatePolicy.ShouldAutoApply(true, true, true, "2.5.0", pendingKey, false, false, false, false));

        Assert.True(IdleUpdatePolicy.TryBuildShellAppsFolderTarget(
            "EnviousLabsLLC.EnviousWispr_abc123",
            "EnviousWispr",
            out var shellTarget));
        Assert.Equal("shell:AppsFolder\\EnviousLabsLLC.EnviousWispr_abc123!EnviousWispr", shellTarget);
        Assert.False(IdleUpdatePolicy.TryBuildShellAppsFolderTarget(null, "EnviousWispr", out _));
        Assert.False(IdleUpdatePolicy.TryBuildShellAppsFolderTarget("   ", "EnviousWispr", out _));
    }

    [Fact]
    public void IdleUpdateLifecycleUsesSessionHoldWithoutInterruptingActiveWorkAndGroupsUpdatesCard()
    {
        var root = FindRepositoryRoot();
        var lifecycleSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.TrayAndLifecycle.cs"));
        Assert.Contains("SessionHolder.UpdateApply", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("IdleUpdatePolicy.ShouldAutoApply", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("IdleUpdatePolicy.NormalizeVersionKey", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("_meetingCoordinator?.HasPendingWork == true", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("GetUpdateInstallMeetingStartBlocker", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("UpdateOperationStatus.BusyRecordingMeeting", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("StateChanged += OnMeetingCoordinatorStateChangedForIdleUpdate", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("silentOnly: isAutomatic", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("_window?.SetUpdateStatus(updateResult);", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("FinishStoreUpdateInstallAndExitAsync(relaunchAfterExit: isAutomatic)", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("TryReleaseSingleInstanceLockForRelaunch", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("TryLaunchUpdatedStorePackage", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("SetUpdateStatus(new UpdateOperationResult(UpdateOperationStatus.UpdateAvailable, targetVersion))", lifecycleSource, StringComparison.Ordinal);
        Assert.DoesNotContain("if (!isAutomatic || status == UpdateOperationStatus.Installing)", lifecycleSource, StringComparison.Ordinal);

        var meetingsAppSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.Meetings.cs"));
        Assert.Contains("GetExternalStartBlocker: GetMeetingStartBlocker", meetingsAppSource, StringComparison.Ordinal);
        Assert.Contains("?? GetUpdateInstallMeetingStartBlocker();", meetingsAppSource, StringComparison.Ordinal);

        var meetingCoordinatorSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.Pipeline", "Meetings", "MeetingCoordinator.cs"));
        Assert.Contains("public bool IsRecordingOrTransitioning =>", meetingCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("public bool HasPendingWork", meetingCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("GetExternalStartBlocker", meetingCoordinatorSource, StringComparison.Ordinal);

        var storeUpdateSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "StoreUpdateService.cs"));
        Assert.Contains("CanSilentlyDownloadStorePackageUpdates", storeUpdateSource, StringComparison.Ordinal);
        Assert.Contains("TrySilentDownloadAndInstallStorePackageUpdatesAsync", storeUpdateSource, StringComparison.Ordinal);

        var coordinatorSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.Pipeline", "DictationSessionCoordinator.cs"));
        Assert.Contains("public event Action? BecameIdle;", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("NotifyIfBecameIdle();", coordinatorSource, StringComparison.Ordinal);

        var runtimeSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "App.DictationRuntime.cs"));
        Assert.Contains("_sessionCoordinator.BecameIdle += OnSessionBecameIdleForIdleUpdate;", runtimeSource, StringComparison.Ordinal);

        var updatesDiagnosticsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.DiagnosticsAndUpdates.cs"));
        Assert.Contains("UpdateOperationStatus.BusyRecordingMeeting", updatesDiagnosticsSource, StringComparison.Ordinal);

        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var updatesSection = settingsDoc.Descendants().Single(e => NameOf(e) == "UpdatesSection");
        Assert.Contains(
            updatesSection.Descendants(),
            e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "{l:T Text='UPDATES'}");
        Assert.NotNull(Assert.Single(updatesSection.Descendants(), e => NameOf(e) == "InstallUpdatesAutomaticallyToggle"));
        Assert.NotNull(Assert.Single(updatesSection.Descendants(), e => NameOf(e) == "ShowTrayUpdateAlertToggle"));

        var settingsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.Settings.cs"));
        Assert.Contains("SaveDirectPreferenceToggleAsync", settingsSource, StringComparison.Ordinal);
        Assert.Contains("InstallUpdatesAutomaticallyToggle", settingsSource, StringComparison.Ordinal);
    }

    [Fact]
    public void LivePreviewPresentationExposesRecoveryActionsAndSettingsClarityCraftWiresAcrossPillAndClipboard()
    {
        var parakeetMissing = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Parakeet,
            parakeetInstalled: false,
            whisperPreviewInstalled: false);
        Assert.Equal(LivePreviewReadinessKind.ParakeetModelMissing, parakeetMissing.ReadinessKind);
        Assert.Equal(LivePreviewActionKind.OpenEngineSettings, parakeetMissing.ActionKind);
        Assert.Equal("Open Engine settings", parakeetMissing.ActionButtonText);

        // The other preview model stands in, and with no speech model running neither is ready.
        var multilingualStandsIn = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Parakeet,
            parakeetInstalled: false,
            whisperPreviewInstalled: true);
        Assert.Equal("Using Multilingual", multilingualStandsIn.StatusBadgeText);
        var noModel = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Whisper,
            parakeetInstalled: false,
            whisperPreviewInstalled: true,
            noSpeechModel: true);
        Assert.Equal("Needs a speech model", noModel.StatusBadgeText);

        var whisperDownloadNeeded = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Whisper,
            parakeetInstalled: true,
            whisperPreviewInstalled: false,
            SpeechModelDelivery.Missing);
        Assert.Equal(LivePreviewReadinessKind.StandingInWithParakeet, whisperDownloadNeeded.ReadinessKind);
        Assert.Equal(LivePreviewActionKind.DownloadWhisper, whisperDownloadNeeded.ActionKind);
        Assert.Equal("Download Whisper (190 MB)", whisperDownloadNeeded.ActionButtonText);

        var whisperRetry = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Whisper,
            parakeetInstalled: true,
            whisperPreviewInstalled: false,
            SpeechModelDelivery.Failed);
        Assert.Equal(LivePreviewReadinessKind.DownloadFailed, whisperRetry.ReadinessKind);
        Assert.Equal(LivePreviewActionKind.RetryWhisperDownload, whisperRetry.ActionKind);
        Assert.Equal("Retry download", whisperRetry.ActionButtonText);

        var whisperUnavailable = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Whisper,
            parakeetInstalled: true,
            whisperPreviewInstalled: false,
            SpeechModelDelivery.CannotDownload);
        Assert.Equal(LivePreviewReadinessKind.StandingInWithParakeet, whisperUnavailable.ReadinessKind);
        Assert.Equal(LivePreviewActionKind.None, whisperUnavailable.ActionKind);
        Assert.Null(whisperUnavailable.ActionButtonText);

        var whisperUnavailableNoParakeet = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Whisper,
            parakeetInstalled: false,
            whisperPreviewInstalled: false,
            SpeechModelDelivery.CannotDownload);
        Assert.Equal(LivePreviewReadinessKind.NeedsDownload, whisperUnavailableNoParakeet.ReadinessKind);
        Assert.Equal(LivePreviewActionKind.None, whisperUnavailableNoParakeet.ActionKind);
        Assert.Null(whisperUnavailableNoParakeet.ActionButtonText);

        var ready = LivePreviewSettingsPresentation.Present(
            isEnabled: true,
            LivePreviewEngineChoice.Parakeet,
            parakeetInstalled: true,
            whisperPreviewInstalled: false);
        Assert.Equal(LivePreviewActionKind.None, ready.ActionKind);
        Assert.Null(ready.ActionButtonText);

        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        Assert.NotNull(Assert.Single(settingsDoc.Descendants(), e => NameOf(e) == "RecordingPillBlockerBanner"));
        Assert.DoesNotContain(settingsDoc.Descendants(), e => NameOf(e) == "OpenLivePreviewFromPillButton");
        Assert.NotNull(Assert.Single(settingsDoc.Descendants(), e => NameOf(e) == "LivePreviewActionButton"));

        var pausedNotes = settingsDoc.Descendants()
            .Where(e => NameOf(e) is "ReturnToStartWindowPausedText" or "SmartInsertionPausedText" or "RemoteDesktopPausedText")
            .ToArray();
        Assert.Equal(3, pausedNotes.Length);
        Assert.All(pausedNotes, n => Assert.Equal("{l:T Text='Paused while copy-only mode is on.'}", (string?)n.Attribute("Text")));

        var engineSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.SpeechEngine.cs"));
        Assert.Contains("LivePreviewActionButton_Click", engineSource, StringComparison.Ordinal);
        Assert.Contains("NavigateToDictationTab(\"engine\")", engineSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DictionaryAndHistoryClarityCraftMatchTabSpecificEmptyStatesAndResetLabels()
    {
        var root = FindRepositoryRoot();
        var dictionaryDoc = XDocument.Parse(File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml")));
        var pausedEnableButton = Assert.Single(dictionaryDoc.Descendants(), e => NameOf(e) == "SelfLearningPausedTurnOnButton");
        Assert.Equal("{l:T Text='Enable Dictionary'}", (string?)pausedEnableButton.Attribute("Content"));

        var dictionaryCodeBehind = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Pages", "DictionaryPageView.xaml.cs"));
        Assert.Contains("Content = Loc.T(\"View words\")", dictionaryCodeBehind, StringComparison.Ordinal);

        var mainDictionarySource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.Dictionary.cs"));
        Assert.Contains("Paused (Enable Dictionary is off)", mainDictionarySource, StringComparison.Ordinal);
        Assert.Contains("Content = Loc.T(\"Unblock\")", mainDictionarySource, StringComparison.Ordinal);
        Assert.Contains("Content = Loc.T(\"Reset learning memory...\")", mainDictionarySource, StringComparison.Ordinal);
        Assert.Contains("\"Reset all learning memory?\"", mainDictionarySource, StringComparison.Ordinal);
        Assert.Contains("Content = Loc.T(\"Reset memory\")", mainDictionarySource, StringComparison.Ordinal);

        var historySource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.History.cs"));
        Assert.Contains("ClearHistoryFiltersButton_Click", historySource, StringComparison.Ordinal);
        Assert.DoesNotContain("_historyKindFilter = HistoryKindFilter.Dictation;\n        _historyDateRangeFilter", historySource, StringComparison.Ordinal);

        var historyViewModelsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.History.ViewModels.cs"));
        // Each tab has its own words, and the page takes them by tab.
        var emptyStateWords = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.Presentation", "HistoryEmptyStateCopy.cs"));
        Assert.Contains("No matching dictations", emptyStateWords, StringComparison.Ordinal);
        Assert.Contains("No matching transcribed files", emptyStateWords, StringComparison.Ordinal);
        Assert.Contains("No matching meetings", emptyStateWords, StringComparison.Ordinal);
        Assert.Contains("No transcribed files yet", emptyStateWords, StringComparison.Ordinal);
        Assert.Contains("No meetings yet", emptyStateWords, StringComparison.Ordinal);
        Assert.Contains("HistoryEmptyStateCopy.NoMatchTitle(_historyKindFilter)", historyViewModelsSource, StringComparison.Ordinal);
        Assert.Contains("HistoryEmptyStateCopy.Tab(_historyKindFilter)", historyViewModelsSource, StringComparison.Ordinal);
        Assert.Contains("SetLiveText(HistorySearchEmptyTitle, emptyTitle)", historyViewModelsSource, StringComparison.Ordinal);
        Assert.Contains("SetLiveText(HistoryEmptyTitle, emptyTitle)", historyViewModelsSource, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(HistorySearchEmptyState", historyViewModelsSource, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(HistoryEmptyState", historyViewModelsSource, StringComparison.Ordinal);

        var historyCardsSource = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "MainWindow.History.Cards.cs"));
        Assert.Contains("var hasFilters = hasQuery || hasDateFilter;", historyCardsSource, StringComparison.Ordinal);
    }

    [Fact]
    public void OnboardingClosingFilmMoreDriftWaitsBeforeScrollingAndPresetKeysUseAccentRimHoverStyle()
    {
        var summary = new ClosingFilmSummary("Parakeet", "Off for now", "Ctrl+Win", "Ctrl+Win");
        var moreStart = OnboardingClosingFilmEngine.GetSpec(ClosingFilmSceneKind.More).StartSeconds;

        var beforeDrift = OnboardingClosingFilmEngine.Evaluate(moreStart + 1.80, summary);
        Assert.Equal(ClosingFilmSceneKind.More, beforeDrift.SceneKind);
        Assert.Equal(0.0, beforeDrift.Value(OnboardingClosingFilmEngine.More.Drift), precision: 6);

        var atHoldEdge = OnboardingClosingFilmEngine.Evaluate(moreStart + 1.85, summary);
        Assert.Equal(0.0, atHoldEdge.Value(OnboardingClosingFilmEngine.More.Drift), precision: 6);

        var midDrift = OnboardingClosingFilmEngine.Evaluate(moreStart + 3.175, summary);
        Assert.InRange(midDrift.Value(OnboardingClosingFilmEngine.More.Drift), 0.45, 0.55);

        var settledDrift = OnboardingClosingFilmEngine.Evaluate(moreStart + 4.49, summary);
        Assert.InRange(settledDrift.Value(OnboardingClosingFilmEngine.More.Drift), 0.99, 1.0);

        var reducedMotion = OnboardingClosingFilmEngine.Evaluate(moreStart + 0.25, summary, reduceMotion: true);
        Assert.Equal(1.0, reducedMotion.Value(OnboardingClosingFilmEngine.More.Drift), precision: 6);

        var root = FindRepositoryRoot();
        var filmXaml = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Controls", "OnboardingClosingFilmControl.xaml"));
        Assert.Contains("BrandFilmBottomFadeBrush", filmXaml, StringComparison.Ordinal);

        var filmCode = File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Controls", "OnboardingClosingFilmControl.xaml.cs"));
        Assert.Contains("frame.Value(OnboardingClosingFilmEngine.More.Drift)", filmCode, StringComparison.Ordinal);
        Assert.DoesNotContain("frame.Moving(OnboardingClosingFilmEngine.More.Drift)", filmCode, StringComparison.Ordinal);

        var controlsDoc = XDocument.Parse(File.ReadAllText(Path.Combine(
            root, "src", "Production", "EnviousWispr.App", "Theme", "Controls.xaml")));
        Assert.NotNull(controlsDoc.Descendants().Single(e =>
            (string?)e.Attribute(XamlNs + "Key") == "BrandOnboardingPresetKeyStyle"));
        Assert.NotNull(controlsDoc.Descendants().Single(e =>
            (string?)e.Attribute(XamlNs + "Key") == "BrandOnboardingPresetKeyActiveStyle"));
    }

    private static string? NameOf(XElement element) => (string?)element.Attribute(XamlNs + "Name");

    private static async Task WithTemporaryDirectoryAsync(Func<string, Task> action)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "enviouswispr-wave7a-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await action(directory);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find repository root.");
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        public AppSettings? Saved { get; private set; }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Saved = settings;
            return Task.CompletedTask;
        }

        public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SettingsResetResult> ResetAsync(AppSettings replacement, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
