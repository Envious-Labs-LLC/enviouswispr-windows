using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave5ADropZoneTrayAndRemotePasteTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] SupportedChipLabels = ["WAV", "MP3", "M4A", "AAC", "WMA", "FLAC"];
    private static readonly string[] AllRemoteProcesses =
    [
        "mstsc",
        "msrdc",
        "WindowsApp",
        "vmconnect",
        "vmware",
        "vmware-view",
        "VirtualBoxVM",
        "wfica32",
        "CDViewer",
        "AnyDesk",
        "TeamViewer",
        "rustdesk",
        "parsecd",
        "moonlight",
        "vncviewer",
        "tvnviewer",
        "remoting_desktop",
    ];

    [Fact]
    public void TranscribeFileUploadUsesSingleDropZoneWithoutFourTileGridAndExposesNewToggles()
    {
        var root = FindRepositoryRoot();
        var doc = AppXamlSources.LoadMainWindowAndPagesDocument(root);

        static string? NameOf(XElement element) => (string?)element.Attribute(XamlNs + "Name");

        var transcribeSection = doc.Descendants().Single(e => NameOf(e) == "TranscribeFileSection");
        var transcribeAllText = string.Join(
            "\n",
            transcribeSection.Descendants()
                .Select(e => (string?)e.Attribute("Text"))
                .Where(t => !string.IsNullOrWhiteSpace(t)));

        Assert.Contains(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileDropZone");
        Assert.Contains("Secure. Private. Local.", transcribeAllText, StringComparison.Ordinal);
        foreach (var fmt in SupportedChipLabels)
        {
            Assert.Contains(
                transcribeSection.Descendants(),
                e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == fmt);
        }

        Assert.DoesNotContain("Your voice stays here", transcribeAllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Audio never leaves this PC.", transcribeAllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Optional AI polish", transcribeAllText, StringComparison.Ordinal);
        Assert.DoesNotContain("Original kept", transcribeAllText, StringComparison.Ordinal);

        Assert.Contains(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileResultHeadingText");
        Assert.Contains(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileUnsavedNoticeBar");
        Assert.Contains(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileUnsavedNoticeText");
        var reviewButton = Assert.Single(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileGoToReviewButton");
        Assert.Equal("{l:T Text='Go to Review'}", (string?)reviewButton.Attribute("Content"));
        Assert.Contains(transcribeSection.Descendants(), e => NameOf(e) == "TranscribeFileResultScrollViewer");

        var updatesSection = doc.Descendants().Single(e => NameOf(e) == "UpdatesSection");
        Assert.Contains(updatesSection.Descendants(), e => NameOf(e) == "ShowTrayUpdateAlertToggle");
        Assert.Contains(
            updatesSection.Descendants(),
            e => NameOf(e) == "ShowTrayUpdateAlertToggleLabel"
                && (string?)e.Attribute("Text") == "{l:T Text='Show update badge in system tray'}");

        var clipboardSection = doc.Descendants().Single(e => NameOf(e) == "ClipboardSection");
        Assert.Contains(clipboardSection.Descendants(), e => NameOf(e) == "ExcludeFromClipboardHistoryToggle");
        Assert.Contains(
            clipboardSection.Descendants(),
            e => NameOf(e) == "ExcludeFromClipboardHistoryToggleLabel"
                && (string?)e.Attribute("Text") == "{l:T Text='Keep dictations out of clipboard history'}");

        var remoteCombo = Assert.Single(clipboardSection.Descendants(), e => NameOf(e) == "RemoteDesktopPasteModeComboBox");
        Assert.Contains(
            clipboardSection.Descendants(),
            e => NameOf(e) == "RemoteDesktopPasteModeLabel"
                && (string?)e.Attribute("Text") == "{l:T Text='Remote desktop & VM apps'}");
        var comboItems = remoteCombo.Elements().Select(e => (string?)e.Attribute("Content") ?? string.Empty).ToArray();
        Assert.Equal(["{l:T Text='Off (copy only)'}", "{l:T Text='Ctrl+V (experimental)'}"], comboItems);

        // Windows privacy guarantees remain intact without macOS search-exception copy (#5489 note).
        var diagnosticsSection = doc.Descendants().Single(e => NameOf(e) == "DiagnosticsSection");
        var diagnosticsText = string.Join(
            "\n",
            diagnosticsSection.Descendants()
                .Select(e => (string?)e.Attribute("Text"))
                .Where(t => !string.IsNullOrWhiteSpace(t)));
        Assert.Contains("Never stores dictated text, audio, API keys, or file paths.", diagnosticsText, StringComparison.Ordinal);

        string[] wave5AFiles =
        [
            Path.Combine(root, "src", "Production", "EnviousWispr.App", "Overlay", "RemoteDesktopDiscoveryCardView.xaml"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "RemoteDesktopDiscoveryCopy.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Core", "Presentation", "OverlayCardMenu.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "FileTranscriptionSaveGuard.cs"),
        ];
        foreach (var file in wave5AFiles)
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain('\u2014', content);
            Assert.DoesNotContain('\u2013', content);
        }
    }

    [Theory]
    // unsaved result, running, polishing, History on => what the question warns about
    [InlineData(true, false, false, true, "This transcript is not saved to History. Copy or save it first to keep it.")]
    [InlineData(false, true, false, true, "A file is still being transcribed. If you quit now, its words are lost.")]
    [InlineData(false, true, true, false, "A file is still being transcribed. If you quit now, its words are lost.")]
    [InlineData(false, true, true, true, null)]
    [InlineData(false, false, false, false, null)]
    public void QuittingWarnsOnlyWhenFileWordsWouldBeLost(bool unsaved, bool running, bool polishing, bool historyOn, string? warning)
    {
        var guard = new FileTranscriptionSaveGuard();
        if (unsaved)
        {
            guard.RecordResult(isCompleted: true, isCancelled: false, displayedText: "words", savedHistoryEntryId: null);
        }

        Assert.Equal(warning, QuitQuestion.WouldLose(guard, running, polishing, historyOn));
    }

    [Fact]
    public async Task TheQuitQuestionIsAnsweredByThePersonAndNeverHoldsTheApp()
    {
        var question = new QuitQuestion();
        Task<bool> Quit(Func<string, Task<bool?>> ask, Task? history = null, string? warning = "warning") =>
            question.MayQuitAsync(() => history ?? Task.CompletedTask, Task.CompletedTask, () => warning, ask);

        Assert.True(await Quit(_ => throw new InvalidOperationException("asked"), warning: null));
        Assert.False(await Quit(_ => Task.FromResult<bool?>(false)));
        Assert.True(await Quit(_ => Task.FromResult<bool?>(true)));
        // Another dialog is open; the window cannot be shown.
        Assert.True(await Quit(_ => Task.FromResult<bool?>(null)));
        Assert.True(await Quit(_ => throw new InvalidOperationException("no window")));
        // History has not answered within the patience.
        Assert.False(await Quit(_ => Task.FromResult<bool?>(false), history: new TaskCompletionSource().Task));
        // A second Quit while the question stands.
        var answer = new TaskCompletionSource<bool?>();
        var first = Quit(_ => answer.Task);
        Assert.True(await Quit(_ => throw new InvalidOperationException("asked twice")));
        answer.SetResult(false);
        Assert.False(await first);
    }

    [Fact]
    public void FileTranscriptionSaveGuardTracksUnsavedFailedSaveDeletedRowAndCleanedStates()
    {
        var guard = new FileTranscriptionSaveGuard();
        Assert.False(guard.HasDocument);
        Assert.False(guard.StartOverDiscardsUnsavedWork);
        Assert.Null(guard.DoneHeading);
        Assert.Null(guard.HistorySaveNotice);

        // 1. Saved cleanly to History.
        var entryId = Guid.NewGuid();
        guard.RecordResult(
            isCompleted: true,
            isCancelled: false,
            displayedText: "Transcript saved cleanly.",
            savedHistoryEntryId: entryId,
            rawTranscriptText: "Transcript saved cleanly.",
            cleanedVersionSaved: true);
        Assert.True(guard.IsSavedToHistory);
        Assert.False(guard.HasUnsavedDocument);
        Assert.False(guard.StartOverDiscardsUnsavedWork);
        Assert.Equal(FileTranscriptionSaveGuard.ReadyHeading, guard.DoneHeading);
        Assert.Null(guard.HistorySaveNotice);
        Assert.False(guard.ShowGoToReviewAction);

        // 2. Deleted from History after completion -> prompt before discard + deleted banner without Go to Review.
        guard.UpdateHistoryPresence(persistedText: null);
        Assert.True(guard.HistoryRowWasDeleted);
        Assert.True(guard.HasUnsavedDocument);
        Assert.True(guard.StartOverDiscardsUnsavedWork);
        Assert.Equal(FileTranscriptionSaveGuard.DeletedRowNotice, guard.HistorySaveNotice);
        Assert.False(guard.ShowGoToReviewAction);
        Assert.Equal(FileTranscriptionSaveGuard.TranscriptUnsavedWarning, guard.DiscardWarning);

        // 3. History save failed or disabled on Done -> unsaved heading + warning notice + Go to Review.
        guard.RecordResult(
            isCompleted: true,
            isCancelled: false,
            displayedText: "Unsaved transcription output.",
            savedHistoryEntryId: null);
        Assert.True(guard.NothingSavedToHistory);
        Assert.True(guard.StartOverDiscardsUnsavedWork);
        Assert.Equal(FileTranscriptionSaveGuard.UnsavedHeading, guard.DoneHeading);
        Assert.Equal(FileTranscriptionSaveGuard.UnsavedDoneNotice, guard.HistorySaveNotice);
        Assert.True(guard.ShowGoToReviewAction);

        // 4. Stopped/cancelled with partial words -> Stopped heading + unsaved notice.
        guard.RecordResult(
            isCompleted: false,
            isCancelled: true,
            displayedText: "Partial stopped words.",
            savedHistoryEntryId: null);
        Assert.Equal(FileTranscriptionSaveGuard.StoppedHeading, guard.DoneHeading);
        Assert.Equal(FileTranscriptionSaveGuard.UnsavedDoneNotice, guard.HistorySaveNotice);
        Assert.True(guard.StartOverDiscardsUnsavedWork);

        // 5. Raw saved, cleaned version not saved -> cleaned-specific warning.
        var rawId = Guid.NewGuid();
        guard.RecordResult(
            isCompleted: true,
            isCancelled: false,
            displayedText: "Raw dictation words.",
            savedHistoryEntryId: rawId,
            rawTranscriptText: "Raw dictation words.",
            cleanedVersionSaved: false);
        Assert.True(guard.RawIsSavedToHistory);
        Assert.False(guard.IsSavedToHistory);
        Assert.Equal(FileTranscriptionSaveGuard.OnlyOriginalSavedNotice, guard.HistorySaveNotice);
        Assert.Equal(FileTranscriptionSaveGuard.CleanedVersionUnsavedWarning, guard.DiscardWarning);

        // 6. Clear restores empty state.
        guard.Clear();
        Assert.False(guard.HasDocument);
        Assert.False(guard.StartOverDiscardsUnsavedWork);
        Assert.Null(guard.DoneHeading);
    }

    [Fact]
    public void OverlayCardMenuMatchesPersistentCardsIgnoresTimedPillsAndAppendsScreenReaderHint()
    {
        var polishMenu = OverlayCardMenu.Make(DictationStatus.PolishSetupCard("Local AI polish needs setup.", "Set up AI polish"));
        Assert.NotNull(polishMenu);
        Assert.Equal("Local AI polish needs setup.", polishMenu!.Title);
        Assert.Equal(
            [
                new OverlayCardMenuChoice("Set up AI polish", PillActionKind.OpenPolishSettings),
                new OverlayCardMenuChoice(OverlayCardCopy.PolishSetupNotNowLabel, PillActionKind.DismissOverlayCard),
            ],
            polishMenu.Choices);

        var bluetoothMenu = OverlayCardMenu.Make(DictationStatus.BluetoothCard());
        Assert.NotNull(bluetoothMenu);
        Assert.Equal(OverlayCardCopy.BluetoothCardTitle, bluetoothMenu!.Title);
        Assert.Equal(
            [
                new OverlayCardMenuChoice(OverlayCardCopy.BluetoothGotItLabel, PillActionKind.DismissOverlayCard),
                new OverlayCardMenuChoice(OverlayCardCopy.BluetoothAdjustSettingsLabel, PillActionKind.OpenMicrophoneSettings),
            ],
            bluetoothMenu.Choices);

        var remoteMenu = OverlayCardMenu.Make(DictationStatus.RemoteDesktopDiscovery("VirtualBox"));
        Assert.NotNull(remoteMenu);
        Assert.Equal("Copied for VirtualBox", remoteMenu!.Title);
        Assert.Equal(
            [
                new OverlayCardMenuChoice(RemoteDesktopDiscoveryCopy.OpenSettingsLabel, PillActionKind.OpenClipboardSettings),
                new OverlayCardMenuChoice(RemoteDesktopDiscoveryCopy.DontShowAgainLabel, PillActionKind.DismissRemoteDesktopDiscovery),
            ],
            remoteMenu.Choices);

        Assert.Null(OverlayCardMenu.Make(null));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Quiet(string.Empty)));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Recording("Listening")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Processing("Transcribing...")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Success("Copied")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Warning("Copied. Paste it yourself.")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Error("Something failed")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Busy("Busy")));
        Assert.Null(OverlayCardMenu.Make(DictationStatus.Advisory("Ollama offline")));

        DictationStatus[] persistentStatuses =
        [
            DictationStatus.PolishSetupCard(),
            DictationStatus.BluetoothCard(),
            DictationStatus.RemoteDesktopDiscovery("AnyDesk"),
        ];
        foreach (var status in persistentStatuses)
        {
            var spoken = OverlayPillCatalog.ComputeSpokenName(status.State, status, status.Text);
            Assert.Contains(OverlayCardMenu.MenuHint, spoken, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RemoteDesktopTargetCatalogRecognizesAllRemoteViewersQemuPrefixesAndFriendlyNames()
    {
        foreach (var proc in AllRemoteProcesses)
        {
            Assert.True(
                RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(proc),
                $"Expected '{proc}' to be matched as remote desktop.");
            Assert.True(
                RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(proc.ToUpperInvariant() + ".exe"),
                $"Expected '{proc}.exe' to be matched case-insensitively.");
        }

        Assert.True(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess("qemu-system-x86_64"));
        Assert.True(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess("qemu-system-aarch64.exe"));
        Assert.True(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(@"C:\Program Files\Virt\mstsc.exe"));

        Assert.False(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess("notepad"));
        Assert.False(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess("WINWORD.exe"));
        Assert.False(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess("WindowsTerminal"));
        Assert.False(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(""));
        Assert.False(RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(null));

        Assert.Equal("Remote Desktop", RemoteDesktopTargetCatalog.DescribeAppName("mstsc.exe"));
        Assert.Equal("VirtualBox", RemoteDesktopTargetCatalog.DescribeAppName("VirtualBoxVM"));
        Assert.Equal("QEMU", RemoteDesktopTargetCatalog.DescribeAppName("qemu-system-x86_64"));
        Assert.Null(RemoteDesktopTargetCatalog.DescribeAppName("notepad.exe"));
    }

    [Fact]
    public async Task ContextAwareTextDeliveryCopiesOnlyInOffModeAndAttemptsSendCtrlVWhenEnabled()
    {
        var remoteTarget = new TargetWindowId(901, 1, ProcessName: "mstsc.exe");
        var adapter = new StubRemoteTargetAdapter(remoteProcessName: "mstsc.exe");
        var delivery = new ContextAwareTextDelivery(adapter);

        var offResult = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "hello from remote viewer"),
            remoteTarget,
            "en",
            TextDeliveryOptions.Default with { RemoteDesktopPasteMode = RemoteDesktopPasteMode.Off },
            SnippetExpanded: false));

        Assert.Equal(0, adapter.Captures);
        Assert.Equal(1, adapter.Commits);
        Assert.Equal(TextDeliveryRefusalReason.RemoteDesktopTarget, adapter.LastCommit?.ForcedRefusalReason);
        Assert.False(offResult.Delivered);
        Assert.True(offResult.ClipboardFallback);
        Assert.Equal(TextDeliveryRoute.ClipboardOnly, offResult.Route);
        Assert.Equal(TextDeliveryRefusalReason.RemoteDesktopTarget, offResult.RefusalReason);
        Assert.Equal("Remote Desktop", offResult.RemoteDesktopAppName);

        var report = DeliveryReport.For(offResult);
        Assert.True(report.IsRemoteDesktopCopyOnly);
        Assert.Equal("Remote Desktop", report.RemoteDesktopAppName);
        Assert.Equal(DictationOverlayState.Warning, report.Status().State);
        Assert.Equal("Copied. Paste it yourself.", report.Status().Text);

        var sendAdapter = new StubRemoteTargetAdapter(remoteProcessName: "VirtualBoxVM");
        var sendDelivery = new ContextAwareTextDelivery(sendAdapter);
        var sendResult = await sendDelivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "auto paste test"),
            remoteTarget,
            "en",
            TextDeliveryOptions.Default with { RemoteDesktopPasteMode = RemoteDesktopPasteMode.SendCtrlV },
            SnippetExpanded: false));

        Assert.Equal(1, sendAdapter.Captures);
        Assert.Equal(1, sendAdapter.Commits);
        Assert.Equal(TextDeliveryRefusalReason.None, sendAdapter.LastCommit?.ForcedRefusalReason);
        Assert.True(sendResult.Delivered);
        Assert.Equal(TextDeliveryRoute.ClipboardPaste, sendResult.Route);

        var sendStatus = DeliveryStatusReport.For(new DeliveryResult(
            sendResult.SessionId,
            Delivered: true,
            ClipboardFallback: false,
            Route: TextDeliveryRoute.ClipboardPaste,
            RemoteDesktopAppName: "VirtualBox"));
        Assert.Equal(DictationOverlayState.Hidden, sendStatus.State);
        Assert.Equal("Sent Ctrl+V; text kept on clipboard", sendStatus.Text);
    }

    [Fact]
    public void RemoteDesktopSendCtrlVFocusGuardRefusesLocalPasswordAndFocusDrift()
    {
        var canvasTarget = new TargetWindowId(0x5000, 123, FocusedElementId: "1.2.3|win32:10", ProcessName: "mstsc.exe");

        var passwordFocus = new WindowsTextTargetAdapter.FocusedElementFacts(
            ProcessId: 123,
            RuntimeId: "1.2.9",
            HasKeyboardFocus: true,
            IsPassword: true,
            IsEnabled: true,
            IsKeyboardFocusable: true,
            IsControlEdit: true,
            ClassName: "Edit");
        var passwordEval = WindowsTextDeliveryPolicy.EvaluateRemoteDesktopFocus(
            canvasTarget,
            passwordFocus,
            "win32:99",
            focusProcessMatchesTarget: true);
        Assert.NotNull(passwordEval.Failure);
        Assert.Equal(TargetContextStatus.Protected, passwordEval.Failure!.Status);
        Assert.Equal(TextDeliveryRefusalReason.ProtectedField, passwordEval.Failure.RefusalReason);

        var shiftedControlFocus = new WindowsTextTargetAdapter.FocusedElementFacts(
            ProcessId: 123,
            RuntimeId: "1.2.8",
            HasKeyboardFocus: true,
            IsPassword: false,
            IsEnabled: true,
            IsKeyboardFocusable: true,
            IsControlEdit: false,
            ClassName: "Toolbar");
        var driftEval = WindowsTextDeliveryPolicy.EvaluateRemoteDesktopFocus(
            canvasTarget,
            shiftedControlFocus,
            "win32:55",
            focusProcessMatchesTarget: true);
        Assert.NotNull(driftEval.Failure);
        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, driftEval.Failure!.RefusalReason);

        var sameCanvasFocus = new WindowsTextTargetAdapter.FocusedElementFacts(
            ProcessId: 123,
            RuntimeId: "1.2.3",
            HasKeyboardFocus: true,
            IsPassword: false,
            IsEnabled: true,
            IsKeyboardFocusable: true,
            IsControlEdit: false,
            ClassName: "TscShellContainerClass");
        var validEval = WindowsTextDeliveryPolicy.EvaluateRemoteDesktopFocus(
            canvasTarget,
            sameCanvasFocus,
            "win32:10",
            focusProcessMatchesTarget: true);
        Assert.Null(validEval.Failure);
        Assert.Equal("1.2.3|win32:10", validEval.EffectiveFocusId);

        // UIA-unavailable remote canvas falls back cleanly when Win32 child focus matches.
        var uiaFallbackEval = WindowsTextDeliveryPolicy.EvaluateRemoteDesktopFocus(
            new TargetWindowId(0x5000, 123, FocusedElementId: "win32:10", ProcessName: "mstsc.exe"),
            focus: null,
            "win32:10",
            focusProcessMatchesTarget: true);
        Assert.Null(uiaFallbackEval.Failure);
        Assert.Equal("win32:10", uiaFallbackEval.EffectiveFocusId);
    }

    [Fact]
    public async Task SettingsAndProfileMigrationDefaultsWave5ATogglesAndExcludesDiscoveryDismissalFromPortableProfile()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var settingsPath = Path.Combine(directory, "settings-v35-missing.json");
            var legacySettings = JsonSettingsStoreTests.CreatePopulatedSettings() with { SchemaVersion = 35 };
            var root = JsonNode.Parse(JsonSerializer.Serialize(legacySettings, JsonSettingsStore.SerializerOptions))!.AsObject();
            root.Remove("remoteDesktopDiscoveryDismissed");
            var prefs = root["preferences"]!.AsObject();
            prefs.Remove("remoteDesktopPasteMode");
            prefs.Remove("excludeDictationsFromClipboardHistory");
            prefs.Remove("showTrayUpdateAlert");
            await File.WriteAllTextAsync(settingsPath, root.ToJsonString(JsonSettingsStore.SerializerOptions));

            var loaded = await new JsonSettingsStore(settingsPath).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, loaded.Status);
            Assert.True(AppSettings.CurrentSchemaVersion >= 36);
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.Settings.SchemaVersion);
            Assert.Equal(RemoteDesktopPasteMode.Off, loaded.Settings.Preferences.RemoteDesktopPasteMode);
            Assert.True(loaded.Settings.Preferences.ExcludeDictationsFromClipboardHistory);
            Assert.True(loaded.Settings.Preferences.ShowTrayUpdateAlert);
            Assert.False(loaded.Settings.RemoteDesktopDiscoveryDismissed);

            var profilePath = Path.Combine(directory, "profile-v28-missing.json");
            var legacyProfile = (JsonSettingsStoreTests.CreatePopulatedSettings() with
            {
                RemoteDesktopDiscoveryDismissed = true,
            }).ToPortableProfile() with { SchemaVersion = 28 };
            var profileJson = JsonSerializer.Serialize(legacyProfile, JsonSettingsStore.SerializerOptions);
            Assert.DoesNotContain("remoteDesktopDiscoveryDismissed", profileJson, StringComparison.OrdinalIgnoreCase);

            var profileRoot = JsonNode.Parse(profileJson)!.AsObject();
            var profilePrefs = profileRoot["preferences"]!.AsObject();
            profilePrefs.Remove("remoteDesktopPasteMode");
            profilePrefs.Remove("excludeDictationsFromClipboardHistory");
            profilePrefs.Remove("showTrayUpdateAlert");
            await File.WriteAllTextAsync(profilePath, profileRoot.ToJsonString(JsonSettingsStore.SerializerOptions));

            var imported = await new JsonPortableProfileService().ImportAsync(profilePath);
            Assert.Equal(PortableProfileImportStatus.Imported, imported.Status);
            Assert.True(PortableProfile.CurrentSchemaVersion >= 29);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, imported.Profile?.SchemaVersion);
            Assert.Equal(RemoteDesktopPasteMode.Off, imported.Profile?.Preferences.RemoteDesktopPasteMode);
            Assert.True(imported.Profile?.Preferences.ExcludeDictationsFromClipboardHistory);
            Assert.True(imported.Profile?.Preferences.ShowTrayUpdateAlert);
        });
    }

    [Fact]
    public async Task SettingsPresenterPersistsRemoteDesktopModeClipboardHistoryToggleAndTrayUpdateAlert()
    {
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
            RemoteDesktopPasteModeIndex: 1,
            ExcludeDictationsFromClipboardHistory: false,
            ShowTrayUpdateAlert: false);

        var outcome = await presenter.SaveGeneralAsync(input);
        Assert.Equal(GeneralSaveStatus.Saved, outcome.Status);
        Assert.NotNull(store.Saved);
        Assert.Equal(RemoteDesktopPasteMode.SendCtrlV, store.Saved!.Preferences.RemoteDesktopPasteMode);
        Assert.False(store.Saved.Preferences.ExcludeDictationsFromClipboardHistory);
        Assert.False(store.Saved.Preferences.ShowTrayUpdateAlert);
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

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private sealed class StubRemoteTargetAdapter(string remoteProcessName) : ITextTargetAdapter
    {
        public int Captures { get; private set; }
        public int Commits { get; private set; }
        public TextCommitRequest? LastCommit { get; private set; }

        public Task<TextCommitResult> CopyOnlyAsync(ProcessedText text, bool keepOutOfHistory, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TextCommitResult(TextDeliveryRoute.ClipboardOnly, true, false, false, TextDeliveryRefusalReason.None));

        public Task<TargetContextResult> CaptureContextAsync(
            TargetWindowId target,
            TextDeliveryOptions options,
            CancellationToken cancellationToken = default)
        {
            Captures++;
            return Task.FromResult(new TargetContextResult(
                TargetContextStatus.Available,
                new CaretContext(
                    target,
                    target.FocusedElementId ?? string.Empty,
                    TextTargetKind.Unknown,
                    Left: string.Empty,
                    Selection: string.Empty,
                    Right: string.Empty,
                    LeftReachedDocumentStart: false,
                    RightReachedDocumentEnd: false,
                    HasTextContext: false)));
        }

        public Task<TextCommitResult> CommitAsync(TextCommitRequest request, CancellationToken cancellationToken = default)
        {
            Commits++;
            LastCommit = request;
            if (request.ForcedRefusalReason != TextDeliveryRefusalReason.None)
            {
                return Task.FromResult(new TextCommitResult(
                    TextDeliveryRoute.ClipboardOnly,
                    Delivered: false,
                    ClipboardFallback: true,
                    ClipboardRestored: false,
                    RefusalReason: request.ForcedRefusalReason,
                    RemoteDesktopAppName: request.ForcedRefusalReason == TextDeliveryRefusalReason.RemoteDesktopTarget
                        ? RemoteDesktopTargetCatalog.DescribeAppName(remoteProcessName)
                        : null));
            }

            return Task.FromResult(new TextCommitResult(
                TextDeliveryRoute.ClipboardPaste,
                Delivered: true,
                ClipboardFallback: false,
                ClipboardRestored: false,
                TextDeliveryRefusalReason.None));
        }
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
