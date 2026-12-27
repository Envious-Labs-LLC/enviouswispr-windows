using System.Diagnostics;
using System.Runtime.InteropServices;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    private void RecordToolbarButton_Click(object sender, RoutedEventArgs e) =>
        ManualDictationToggleRequested?.Invoke();

    private static (string PageTag, string? TabKey) ResolvePageAndTab(string tag) => tag switch
    {
        "home" => ("history", null),
        "meetings" => ("meetings", null),
        "settings-transcription" => ("settings-dictation", "engine"),
        "settings-microphone" => ("settings-dictation", "microphone"),
        "settings-live-preview" => ("settings-dictation", "live-preview"),
        "settings-pill" => ("settings-dictation", "pill"),
        "settings-sounds" or "settings-chimes" => ("settings-dictation", "chimes"),
        "settings-clipboard" => ("settings-dictation", "clipboard"),
        "settings-appearance" => ("settings-app", "appearance"),
        "settings-permissions" or "help-permissions" => ("settings-app", "permissions"),
        "settings-privacy" => ("settings-app", "privacy"),
        "settings-history" or "settings-recordings" => ("settings-app", "recordings"),
        "settings-profile" or "settings-backup" => ("settings-app", "backup"),
        "settings-updates" or "settings-licenses" or "help-updates" or "help-licenses" => ("settings-app", "updates-licenses"),
        _ => (tag, null),
    };

    /// <summary>Brings the window forward and shows one page by its tag.</summary>
    public void OpenPage(string tag) => OpenPage(tag, null);

    public void OpenPage(string tag, string? tabKey)
    {
        var wasOnboardingVisible = OnboardingView?.Visibility == Visibility.Visible;
        BringToFront();
        if (HeldForSetup())
        {
            return;
        }

        ShowOnboarding(show: false);
        _switchFromSidebar = false;

        var (resolvedTag, resolvedTab) = ResolvePageAndTab(tag);
        var targetTab = tabKey ?? resolvedTab;

        if (resolvedTag != "whats-new")
        {
            var row = NavigationRows()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), resolvedTag, StringComparison.Ordinal));
            if (row is null && string.Equals(resolvedTag, "history", StringComparison.Ordinal))
            {
                row = HistoryNavItem;
            }

            if (row is null)
            {
                ClearPendingSettingsSearchNavigation();
                // A SILENT RETURN HERE IS A BUTTON THAT DOES NOTHING. The user pressed something,
                // the pill went away, and the window came forward showing whatever it was showing -
                // which reads as the app ignoring them. The page name is deliberately not in the
                // message: it is our vocabulary, not theirs.
                SetReliabilityNotice(
                    "That settings page could not be opened",
                    "Use the sidebar to find it. Nothing about your dictation was affected.",
                    isError: true);
                return;
            }
        }

        var targetRoute = SettingsRoute.Normalize(resolvedTag, targetTab);
        if (!wasOnboardingVisible && TryBeginGuardedLeave(targetRoute, revertSidebarSelection: false))
        {
            return;
        }

        NavigateCommittedRoute(targetRoute);
    }

    /// <summary>
    /// Opens settings at the first section rather than at a page listing every section.
    /// </summary>
    /// <remarks>
    /// There used to be an "All Settings" destination that rendered every section at once. It was
    /// 4076 pixels tall on a 2160-pixel screen, it had no in-page anchors, and every control on it
    /// was one click away in the sidebar - so it duplicated rather than summarised, and it was the
    /// page a measured audit called the clunkiest in the app.
    ///
    /// Removed on PARITY grounds rather than taste: macOS ships fifteen settings sections and no
    /// aggregate page. That was a lookup rather than a judgement call, and it had been sitting in
    /// the founder's queue as a decision until somebody read the other side.
    /// </remarks>

    public void OpenSettings() => OpenPage("settings-dictation");

    public void OpenQuickAdd(string? selection, string? message) =>
        HandleOpenQuickAdd(selection, message);

    private string? _pendingTabKey;

    private void ProductNavigation_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        // The icons are painted from code, so every change of selection repaints them before any return: a click,
        // one the app makes itself (the leave prompt, links, settings search) and a cleared one (What's New).
        if (args.SelectedItem is null && args.SelectedItemContainer is null)
        {
            UpdateSidebarNavigationVisuals();
            return;
        }

        UpdateSidebarNavigationVisuals();
        if (_isHandlingGuardedNavigation)
        {
            return;
        }

        var item = args.SelectedItemContainer as NavigationViewItem ?? args.SelectedItem as NavigationViewItem;
        var tag = item?.Tag?.ToString() ?? "history";
        if (string.Equals(tag, _suppressedSelectionChangedPageTag, StringComparison.Ordinal))
        {
            _suppressedSelectionChangedPageTag = null;
            return;
        }

        _suppressedSelectionChangedPageTag = null;
        var tabKey = _pendingTabKey;
        _pendingTabKey = null;

        var targetRoute = SettingsRoute.Normalize(tag, tabKey);
        _switchFromSidebar = true;
        if (TryBeginGuardedLeave(targetRoute, revertSidebarSelection: true))
        {
            return;
        }

        NavigateCommittedRoute(targetRoute);
    }

    /// <summary>
    /// The entry already marked raises no change of selection. From a page under it, a meeting's, a click on it
    /// goes to the entry's own page.
    /// </summary>
    private void ProductNavigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem { Tag: string tag } item ||
            !ReferenceEquals(item, sender.SelectedItem) ||
            MeetingDetailPage?.Visibility != Visibility.Visible)
        {
            return;
        }

        var targetRoute = SettingsRoute.Normalize(tag, null);
        _switchFromSidebar = true;
        if (!TryBeginGuardedLeave(targetRoute, revertSidebarSelection: false))
        {
            NavigateCommittedRoute(targetRoute);
        }
    }

    /// <summary>What this build's release notes are called, for the unread mark.</summary>
    private string _releaseNotesIdentity = string.Empty;

    /// <summary>Shows or hides the unread mark, and says so to a screen reader.</summary>
    /// <remarks>
    /// THE ANNOUNCEMENT GOES ON THE NAVIGATION ITEM, NOT ON THE BADGE. An InfoBadge has no standalone
    /// screen-reader presence, so a name set on it is read by nobody - the mark was visible and
    /// silent. Microsoft's own guidance is to put the status on the parent, which is also where it
    /// belongs: what has news is the destination, not the dot.
    /// </remarks>
    private void ShowReleaseNotesMark(bool unread)
    {
        if (WhatsNewBadge.Visibility == (unread ? Visibility.Visible : Visibility.Collapsed))
        {
            return;
        }

        WhatsNewBadge.Visibility = unread ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(
            WhatsNewToolbarButton,
            unread ? "New release notes you have not read" : string.Empty);

        // ItemStatus IS READ WHEN SOMEBODY REACHES THE ITEM, WHICH IS NOT THE SAME AS BEING TOLD.
        // It is the right place for the status - Microsoft's own guidance, and what has news is the
        // destination rather than the dot - but on its own the mark is silent to anyone whose focus
        // is elsewhere, which is everyone at the moment it appears. One notification says it once.
        //
        // CurrentThenMostRecent, so a mark that appears and clears quickly does not queue two
        // sentences that arrive after both are out of date.
        var peer = FrameworkElementAutomationPeer.FromElement(WhatsNewToolbarButton)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(WhatsNewToolbarButton);
        peer?.RaiseNotificationEvent(
            AutomationNotificationKind.Other,
            AutomationNotificationProcessing.CurrentThenMostRecent,
            unread
                ? "New release notes you have not read."
                : "Release notes marked as read.",
            "EnviousWisprReleaseNotes");
    }

    /// <summary>Records that these notes have been read, and takes the mark off.</summary>
    /// <remarks>
    /// THE MARK GOES THE MOMENT THE PAGE OPENS, not when the settings write finishes. A dot that
    /// lingers while a disk write completes reads as a page that did not register the visit, and if
    /// the write fails the worst outcome is being shown the notes again after a restart - which is
    /// the harmless direction.
    /// </remarks>
    private async Task MarkReleaseNotesSeenAsync()
    {
        ShowReleaseNotesMark(false);
        if (!ReleaseNotesMark.IsUnread(_settings.LastSeenReleaseNotes, _releaseNotesIdentity))
        {
            return;
        }

        await UpdateSettingsAsync(current => current with
        {
            LastSeenReleaseNotes = _releaseNotesIdentity,
        }).ConfigureAwait(true);
    }

    private bool _isOnboardingWindowGeometryActive;

    private void ShowOnboarding(bool show, AppSettings? startFrom = null)
    {
        if (show)
        {
            EnsureOnboardingViewLoaded();
            ProductNavigation.Visibility = Visibility.Collapsed;
            if (AppTitleBarRightActions is not null)
            {
                AppTitleBarRightActions.Visibility = Visibility.Collapsed;
            }
            if (SidebarVersionBadge is not null)
            {
                SidebarVersionBadge.Visibility = Visibility.Collapsed;
            }
            if (AppTitleBarTitleText is not null)
            {
                AppTitleBarTitleText.Text = "EnviousWispr Setup";
            }

            if (OnboardingView is not null)
            {
                OnboardingView.Visibility = Visibility.Visible;
                ApplyOnboardingWindowGeometry(onboarding: true);
                // EVERY SHOWING IS A NEW VISIT FROM THE WELCOME: a first run, or "Run setup again" on Diagnostics.
                BeginOnboardingVisit(startFrom);
            }
        }
        else
        {
            if (OnboardingView is not null)
            {
                OnboardingView.Visibility = Visibility.Collapsed;
            }

            ProductNavigation.Visibility = Visibility.Visible;
            if (AppTitleBarRightActions is not null)
            {
                AppTitleBarRightActions.Visibility = Visibility.Visible;
            }
            if (SidebarVersionBadge is not null)
            {
                SidebarVersionBadge.Visibility = Visibility.Visible;
            }
            if (AppTitleBarTitleText is not null)
            {
                AppTitleBarTitleText.Text = "EnviousWispr";
            }

            StopOnboardingTimers();
            OnboardingKeyRehearsalActiveChanged?.Invoke(false);
            ApplyOnboardingWindowGeometry(onboarding: false);
        }

        UpdateTranscribeFileJourneyScreenVisibility();
        UpdateEgOneMemoryTimer(tickImmediately: !show);
        UpdateSidebarNavigationVisuals();
    }

    /// <summary>
    /// Switches between the focused solo setup window geometry (580x900 DIP, 480 DIP minimum)
    /// and the full two-pane shell geometry, clamped strictly to 94% of the active WorkArea and centered.
    /// </summary>
    private void ApplyOnboardingWindowGeometry(bool onboarding)
    {
        var scale = DisplayScale();
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;

        if (onboarding)
        {
            // Set first: moving the window below must not put the main window's floor back.
            _isOnboardingWindowGeometryActive = true;
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Ceiling(
                    LayoutDouble("BrandOnboardingWindowMinWidth") * scale);

                // Setup sizes itself; the main window's floor does not apply to it.
                presenter.PreferredMinimumHeight = null;
            }

            var width = LayoutDouble("BrandOnboardingWindowWidth") * scale;
            var height = LayoutDouble("BrandOnboardingWindowHeight") * scale;
            if (workArea is { } area && area.Width > 0 && area.Height > 0)
            {
                const double screenMargin = 0.94;
                width = Math.Min(width, area.Width * screenMargin);
                height = Math.Min(height, area.Height * screenMargin);
                var targetWidth = (int)Math.Round(width);
                var targetHeight = (int)Math.Round(height);
                var x = area.X + Math.Max(0, (area.Width - targetWidth) / 2);
                var y = area.Y + Math.Max(0, (area.Height - targetHeight) / 2);
                AppWindow.MoveAndResize(new RectInt32(x, y, targetWidth, targetHeight));
            }
            else
            {
                AppWindow.Resize(new SizeInt32((int)Math.Round(width), (int)Math.Round(height)));
            }

            return;
        }

        ConfigureMinimumWindowWidth();
        if (!_isOnboardingWindowGeometryActive)
        {
            return;
        }

        _isOnboardingWindowGeometryActive = false;
        ResizeToDefault();
        if (workArea is { } restoredArea && restoredArea.Width > 0 && restoredArea.Height > 0)
        {
            var currentSize = AppWindow.Size;
            var x = restoredArea.X + Math.Max(0, (restoredArea.Width - currentSize.Width) / 2);
            var y = restoredArea.Y + Math.Max(0, (restoredArea.Height - currentSize.Height) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
    }

    /// <summary>Whether the page's root is its own scroller, which carries the bottom gap inside its content.</summary>
    private static bool ScrollsItself(string resolvedTag) => PageKeyForTag(resolvedTag) is
        Pages.WindowPageKey.Settings or Pages.WindowPageKey.Meetings or Pages.WindowPageKey.MeetingDetail or Pages.WindowPageKey.WhatsNew;

    private void ShowPage(string tag) => ShowPage(tag, null);

    private void ShowPage(string tag, string? tabKey)
    {
        OperationInfoBar.IsOpen = false;

        var (resolvedTag, resolvedTab) = ResolvePageAndTab(tag);
        var targetTab = tabKey ?? resolvedTab;

        var isHistoryPage = resolvedTag == "history";
        MainContentGrid.Padding = isHistoryPage
            ? new Thickness(0)
            : new Thickness(28, 18, 28, ScrollsItself(resolvedTag) ? 0 : 32);
        OperationInfoBar.Margin = isHistoryPage
            ? new Thickness(16, 12, 16, 8)
            : new Thickness(0, 0, 0, 12);
        DeletionLeftoverInfoBar.Margin = isHistoryPage
            ? new Thickness(16, 8, 16, 12)
            : new Thickness(0, 12, 0, ScrollsItself(resolvedTag) ? 16 : 0);

        AlignRecordingNoticeBanner(isHistoryPage, resolvedTag == "meetings");

        if (resolvedTag != "settings-transcribe-file")
        {
            ForgetFileSpeechModel();
        }

        // Only on the way out of History: a run that finishes while the person is elsewhere keeps its Undo.
        if (resolvedTag != "history" && _wasOnHistory)
        {
            ForgetRetranscriptionOffers();
        }

        _wasOnHistory = isHistoryPage;

        // A meeting's sound has no button anywhere but on its own page (#644).
        if (resolvedTag != "meeting-detail" && _activeDetailMeetingId is { } meeting)
        {
            _audioPlayback.Stop(meeting);
        }

        var pageKey = PageKeyForTag(resolvedTag);
        _pageRegistry.ActivateContentPage(pageKey);

        if (pageKey == Pages.WindowPageKey.History)
        {
            AnnounceHistoryOnPageShown();
            UpdateHistoryMeetingToolbarState();
        }
        else if (pageKey == Pages.WindowPageKey.Meetings)
        {
            if (!string.IsNullOrWhiteSpace(targetTab)) SelectMeetingsTab(targetTab);
            if (MeetingsTabStrip is not null) ApplyResponsiveTabStripLayout(MeetingsTabStrip);
            RefreshMeetingsPage();
            // A link or a refused start lands on the recording notice, not on wherever the tab was left scrolled.
            if (targetTab == "general" && MeetingsPage is { } meetingsPage) ScrollPageToTop(meetingsPage);
        }
        else if (pageKey == Pages.WindowPageKey.WhatsNew)
        {
            _ = MarkReleaseNotesSeenAsync();
        }
        else if (pageKey == Pages.WindowPageKey.Dictionary)
        {
            if (!string.IsNullOrWhiteSpace(targetTab))
            {
                SelectDictionaryTab(targetTab);
            }

            if (DictionaryTabStrip is not null)
            {
                ApplyResponsiveTabStripLayout(DictionaryTabStrip);
            }

            _dictionaryPageView?.FlushPendingRefresh(CurrentCustomWords);
        }
        else if (pageKey == Pages.WindowPageKey.Snippets)
        {
            FlushPendingSnippetRefresh();
        }
        else if (pageKey == Pages.WindowPageKey.Settings)
        {
            ConfigureSettingsPage(resolvedTag, targetTab);
        }

        if (!IsSettingsPageLoaded || SettingsPage?.Visibility != Visibility.Visible || KeybindsSection?.Visibility != Visibility.Visible)
        {
            CancelKeybindCapture();
        }

        UpdateTranscribeFileJourneyScreenVisibility();

        UpdateOllamaLivePollTimer();
        UpdateEgOneMemoryTimer(tickImmediately: resolvedTag == "settings-ai-polish");
        if (resolvedTag == "settings-ai-polish" &&
            PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) == PolishProvider.Ollama)
        {
            _ = PollOllamaModelsSilentlyAsync();
        }
    }

    /// <summary>The glyph a page header shows, read from that page's own sidebar row.</summary>
    private string NavigationGlyphFor(string tag)
    {
        var (pageTag, _) = ResolvePageAndTab(tag);
        foreach (var row in NavigationRows())
        {
            if (string.Equals(row.Tag as string, pageTag, StringComparison.Ordinal) && row.Icon is FontIcon icon)
            {
                return icon.Glyph;
            }
        }

        return string.Empty;
    }

    /// <summary>Every sidebar row, top list and footer list together.</summary>
    private IEnumerable<NavigationViewItem> NavigationRows() =>
        ProductNavigation.MenuItems
            .Concat(ProductNavigation.FooterMenuItems)
            .OfType<NavigationViewItem>();

    private void ConfigureSettingsPage(string tag) => ConfigureSettingsPage(tag, null);

    private void ConfigureSettingsPage(string tag, string? tabKey)
    {
        if (tag == "settings-dictation")
        {
            SettingsTabStrip.Visibility = Visibility.Visible;
            DictationTabStrip.Visibility = Visibility.Visible;
            AppTabStrip.Visibility = Visibility.Collapsed;
            ApplyResponsiveTabStripLayout(DictationTabStrip);
            SelectDictationTab(tabKey ?? "engine");
            return;
        }

        if (tag == "settings-app")
        {
            SettingsTabStrip.Visibility = Visibility.Visible;
            DictationTabStrip.Visibility = Visibility.Collapsed;
            AppTabStrip.Visibility = Visibility.Visible;
            ApplyResponsiveTabStripLayout(AppTabStrip);
            SelectAppTab(tabKey ?? "appearance");
            return;
        }

        SettingsTabStrip.Visibility = Visibility.Collapsed;
        DictationTabStrip.Visibility = Visibility.Collapsed;
        AppTabStrip.Visibility = Visibility.Collapsed;

        switch (tag)
        {
            case "settings-keybinds": EnsureKeybindsSectionReady(); UpdateRecordTranslateAvailabilityUi(); break;
            case "settings-transcribe-file": EnsureTranscribeFileSectionReady(); SyncTranscribeFileStateToView(); break;
            case "settings-ai-polish": EnsureAiPolishSectionReady(); break;
            case "settings-diagnostics": EnsureDiagnosticsSectionReady(); break;
            default: EnsureAppAppearanceSectionReady(); break;
        }

        var (section, activeSlot) = tag switch
        {
            "settings-dictation" => ((FrameworkElement?)TranscriptionEngineSection, (Grid?)DictationEngineSlot),
            "settings-app" => ((FrameworkElement?)AppearanceSection, (Grid?)AppAppearanceSlot),
            "settings-keybinds" => ((FrameworkElement?)KeybindsSection, (Grid?)KeybindsSlot),
            "settings-transcribe-file" => ((FrameworkElement?)TranscribeFileSection, (Grid?)TranscribeFileSlot),
            "settings-ai-polish" => ((FrameworkElement?)AiPolishSection, (Grid?)AiPolishSlot),
            "settings-diagnostics" => ((FrameworkElement?)DiagnosticsSection, (Grid?)DiagnosticsSlot),
            _ => ((FrameworkElement?)AppearanceSection, (Grid?)AppAppearanceSlot),
        };

        ShowOnlySettingsSlot(activeSlot, section);
        ScrollPageToTop(SettingsPage);
    }

    internal void DictationTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag) NavigateToDictationTab(tag);
    }

    private void SelectDictationTab(string tabKey)
    {
        var normalizedTab = string.Equals(tabKey, "sounds", StringComparison.Ordinal) ? "chimes" : tabKey;
        CommitNavigationRouteState(SettingsRoute.Normalize("settings-dictation", normalizedTab));
        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        ApplyChosenState(DictationTabEngine, normalizedTab == "engine", active, normal);
        ApplyChosenState(DictationTabMicrophone, normalizedTab == "microphone", active, normal);
        ApplyChosenState(DictationTabLivePreview, normalizedTab == "live-preview", active, normal);
        ApplyChosenState(DictationTabPill, normalizedTab == "pill", active, normal);
        ApplyChosenState(DictationTabChimes, normalizedTab == "chimes", active, normal);
        ApplyChosenState(DictationTabClipboard, normalizedTab == "clipboard", active, normal);
        ShowSettingsSectionForDictationTab(normalizedTab);
    }

    private void ShowSettingsSectionForDictationTab(string tabKey)
    {
        switch (tabKey)
        {
            case "microphone": EnsureMicrophoneSectionReady(); break;
            case "live-preview": EnsureLivePreviewSectionReady(); break;
            case "pill": EnsurePillSectionReady(); break;
            case "chimes": case "sounds": EnsureChimesSectionReady(); break;
            case "clipboard": EnsureClipboardSectionReady(); break;
            default: EnsureEngineSectionReady(); break;
        }

        var (activeSlot, section, companion) = tabKey switch
        {
            "microphone" => (DictationMicrophoneSlot, (FrameworkElement?)MicrophoneSection, (FrameworkElement?)null),
            "live-preview" => (DictationLivePreviewSlot, (FrameworkElement?)LivePreviewSection, (FrameworkElement?)null),
            "pill" => (DictationPillSlot, (FrameworkElement?)RecordingPillSection, (FrameworkElement?)null),
            "chimes" or "sounds" => (DictationChimesSlot, (FrameworkElement?)SoundSection, (FrameworkElement?)null),
            "clipboard" => (DictationClipboardSlot, (FrameworkElement?)ClipboardSection, (FrameworkElement?)null),
            _ => (DictationEngineSlot, (FrameworkElement?)TranscriptionEngineSection, (FrameworkElement?)DeterministicCleanupSection),
        };

        ShowOnlySettingsSlot(activeSlot, section, companion);
        ScrollPageToTop(SettingsPage);
    }

    internal void AppTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag) SelectAppTab(tag);
    }

    private void SelectAppTab(string tabKey)
    {
        CommitNavigationRouteState(SettingsRoute.Normalize("settings-app", tabKey));
        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        ApplyChosenState(AppTabAppearance, tabKey == "appearance", active, normal);
        ApplyChosenState(AppTabPermissions, tabKey == "permissions", active, normal);
        ApplyChosenState(AppTabPrivacy, tabKey == "privacy", active, normal);
        ApplyChosenState(AppTabRecordings, tabKey == "recordings", active, normal);
        ApplyChosenState(AppTabBackup, tabKey == "backup", active, normal);
        ApplyChosenState(AppTabUpdatesLicenses, tabKey == "updates-licenses", active, normal);
        ShowSettingsSectionForAppTab(tabKey);
    }

    private void ShowSettingsSectionForAppTab(string tabKey)
    {
        switch (tabKey)
        {
            case "permissions": EnsureAppPermissionsSectionReady(); break;
            case "privacy": EnsureAppPrivacySectionReady(); break;
            case "recordings": EnsureAppRecordingsSectionReady(); RefreshRecordingsStorageUi(); break;
            case "backup": EnsureAppBackupSectionReady(); break;
            case "updates-licenses": EnsureAppUpdatesLicensesSectionReady(); break;
            default: EnsureAppAppearanceSectionReady(); break;
        }

        var (activeSlot, section, companion) = tabKey switch
        {
            "permissions" => (AppPermissionsSlot, (FrameworkElement?)PermissionsSection, (FrameworkElement?)null),
            "privacy" => (AppPrivacySlot, (FrameworkElement?)PrivacySection, (FrameworkElement?)null),
            "recordings" => (AppRecordingsSlot, (FrameworkElement?)HistorySettingsSection, (FrameworkElement?)null),
            "backup" => (AppBackupSlot, (FrameworkElement?)PortableProfileSection, (FrameworkElement?)YourDataSection),
            "updates-licenses" => (AppUpdatesLicensesSlot, (FrameworkElement?)UpdatesSection, (FrameworkElement?)LicensesSection),
            _ => (AppAppearanceSlot, (FrameworkElement?)AppearanceSection, (FrameworkElement?)null),
        };

        ShowOnlySettingsSlot(activeSlot, section, companion);
        ScrollPageToTop(SettingsPage);
    }

    private void ShowOnlySettingsSlot(Grid? activeSlot, FrameworkElement? section, FrameworkElement? companion = null)
    {
        foreach (var slot in SettingsSectionSlots())
        {
            if (slot is not null) slot.Visibility = ReferenceEquals(slot, activeSlot) ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var candidate in SettingsSections())
        {
            if (candidate is not null)
            {
                candidate.Visibility = ReferenceEquals(candidate, section) || ReferenceEquals(candidate, companion)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    private Grid?[] SettingsSectionSlots() =>
    [
        DictationEngineSlot,
        DictationMicrophoneSlot,
        DictationLivePreviewSlot,
        DictationPillSlot,
        DictationChimesSlot,
        DictationClipboardSlot,
        KeybindsSlot,
        TranscribeFileSlot,
        AiPolishSlot,
        AppAppearanceSlot,
        AppPermissionsSlot,
        AppPrivacySlot,
        AppRecordingsSlot,
        AppBackupSlot,
        AppUpdatesLicensesSlot,
        DiagnosticsSlot,
    ];

    private Border?[] SettingsSections() =>
    [
        MicrophoneSection,
        TranscriptionEngineSection,
        KeybindsSection,
        SoundSection,
        DeterministicCleanupSection,
        TranscribeFileSection,
        AiPolishSection,
        HistorySettingsSection,
        RecordingPillSection,
        AppearanceSection,
        LivePreviewSection,
        ClipboardSection,
        DiagnosticsSection,
        PortableProfileSection,
        YourDataSection,
        PermissionsSection,
        PrivacySection,
        UpdatesSection,
        LicensesSection,
    ];

    /// <summary>
    /// Returns a page to the top after navigation. Best effort: never worth a crash.
    /// </summary>
    /// <remarks>
    /// This CRASHED THE APP, and the crash was mine. It used to compute a section's offset and
    /// call <c>UpdateLayout()</c> first to make that offset valid. Filtering the Help page removed
    /// the last caller that passed a section, so the offset branch became dead - and I left the
    /// <c>UpdateLayout()</c> behind serving nothing but the dead code.
    ///
    /// The callback is queued, so navigation can move on before it runs. When it did,
    /// <c>UpdateLayout()</c> threw <c>E_UNEXPECTED</c> on a page no longer in the visual tree,
    /// nothing caught it inside a DispatcherQueue callback, and the process died. Found by driving
    /// rapid page changes; at human clicking speed it would present as "the app randomly closed".
    ///
    /// So the fix is a deletion rather than a guard: nothing here needs a forced layout pass any
    /// more. The remaining guard and catch cover the same window for <c>ChangeView</c>, which can
    /// reach a torn-down page for exactly the same reason. Failing to scroll is invisible; failing
    /// loudly costs the user their session.
    /// </remarks>
    private static void ScrollPageToTop(ScrollViewer page)
    {
        page.DispatcherQueue.TryEnqueue(() =>
        {
            if (page.XamlRoot is null)
            {
                return;
            }

            try
            {
                page.ChangeView(null, 0, null, disableAnimation: true);
            }
            catch (COMException failure)
            {
                // The page went away between the check above and this call. Scrolling a page the
                // user has already navigated off is a no-op worth exactly nothing, so swallowing
                // is the correct outcome and not a hidden failure.
                //
                // Stated plainly because the next reader will otherwise assume a trace exists:
                // Debug.WriteLine is compiled OUT of release builds, so this leaves a breadcrumb
                // for someone reproducing the crash under a debugger and NOTHING in a shipped
                // app. There is no logger on this window to route it to. If this ever needs to be
                // visible in the field it belongs in the privacy-safe diagnostics record - the
                // event is content-free, so that route is open - not in a wider catch here.
                Debug.WriteLine($"ScrollPageToTop: page went away before ChangeView ({failure.HResult:X8}).");
            }
        });
    }

    private FileImportJourneyTracker? _fileImportJourney;
    private FileImportJourneyTracker? _displayedResultJourney;
    private bool _wasTranscribeFileScreenVisible;
    private bool _shareUsageMetricsUiDisabled;

    internal void NotifyFileImportUsageMetricsToggle(bool isOn) => NotifyFileImportUsageMetricsChanged(isOn);

    internal void NotifyFileImportUsageMetricsChanged(bool enabled)
    {
        _shareUsageMetricsUiDisabled = !enabled;
        if (!enabled)
        {
            _fileImportJourney?.NoteUsageMetricsEnabled(false);
            _displayedResultJourney?.NoteUsageMetricsEnabled(false);
        }
    }

    internal FileImportJourneySummary[] CompleteFileImportJourneysForExit()
    {
        var active = _fileImportJourney;
        var displayed = _displayedResultJourney;
        _fileImportJourney = null;
        _displayedResultJourney = null;

        var results = new List<FileImportJourneySummary>(2);
        if (displayed is not null && !ReferenceEquals(displayed, active) && displayed.CompleteForExit() is { } displayedSummary)
        {
            results.Add(displayedSummary);
        }

        if (active?.CompleteForExit() is { } activeSummary)
        {
            results.Add(activeSummary);
        }

        return results.ToArray();
    }

    private FileImportJourneyTracker FileImportJourney() =>
        _fileImportJourney ??= new FileImportJourneyTracker(
            () => (_settings?.Observability ?? ObservabilityPreferences.Default).ShareAnonymousTelemetry
                && !_shareUsageMetricsUiDisabled);

    private void BeginPickedFileJourney(FileImportJourneySource source)
    {
        if (_fileImportJourney is { } current)
        {
            if (ReferenceEquals(current, _displayedResultJourney))
            {
                _fileImportJourney = null;
            }
            else if (current.CompleteIfPicked(FileImportJourneyEnd.NewFile) is { } previous)
            {
                CaptureFileImportJourney?.Invoke(previous);
            }
        }

        FileImportJourney().NoteFilePickedAndReady(source);
    }

    private void EnsurePickedFileForStagedStart()
    {
        if (_fileImportJourney is null || ReferenceEquals(_fileImportJourney, _displayedResultJourney))
        {
            BeginPickedFileJourney(FileImportJourneySource.File);
            return;
        }

        if (!_fileImportJourney.HasPick)
        {
            _fileImportJourney.NoteFilePickedAndReady(FileImportJourneySource.File);
        }
    }

    private void EmitAndClearDisplayedResultJourney(FileImportJourneyEnd end)
    {
        if (_displayedResultJourney is not { } displayed)
        {
            return;
        }

        _displayedResultJourney = null;
        if (ReferenceEquals(displayed, _fileImportJourney))
        {
            _fileImportJourney = null;
        }

        if (displayed.Complete(end) is { } summary)
        {
            CaptureFileImportJourney?.Invoke(summary);
        }
    }

    private void EmitJourneysForStartOver()
    {
        EmitAndClearDisplayedResultJourney(FileImportJourneyEnd.StartOver);
        if (_fileImportJourney?.Complete(FileImportJourneyEnd.StartOver) is { } summary)
        {
            CaptureFileImportJourney?.Invoke(summary);
        }

        _fileImportJourney = null;
    }

    private void NoteUploadRefusalIfUnpicked(FileImportJourneySource source, string category)
    {
        if (_fileImportJourney is { } current && ReferenceEquals(current, _displayedResultJourney))
        {
            return;
        }

        if (!FileImportJourney().HasPick)
        {
            FileImportJourney().NoteUploadRefusal(source, category);
        }
    }

    private void RecordTranscribeFileResultJourney(
        FileImportJourneyTracker runJourney, FileTranscriptionResult result,
        bool? admittedInRun, bool followsDictation, bool showText)
    {
        var notAdmitted = admittedInRun == false &&
            result.Outcome == FileTranscriptionOutcome.Failed &&
            result.Pieces == 0;
        if (notAdmitted)
        {
            runJourney.NoteRefusal("engine_not_ready");
            return;
        }

        if (admittedInRun is not null)
        {
            runJourney.NoteAdmitted(followsDictation);
        }

        if (result.Outcome == FileTranscriptionOutcome.Completed)
        {
            runJourney.NoteStepReached(FileImportJourneyStep.Done);
        }

        if (showText)
        {
            EmitAndClearDisplayedResultJourney(FileImportJourneyEnd.NewFile);
            runJourney.NoteResultAvailable();
            _displayedResultJourney = runJourney;
        }
    }

    private (CallbackFileTranscriptionProgress Progress, Func<bool> WasAdmitted) BeginTrackedFileTranscriptionRun(
        FileImportJourneyTracker runJourney, bool followsDictation, bool startAlreadyRequested)
    {
        if (!startAlreadyRequested)
        {
            runJourney.NoteStartRequested();
        }

        var admittedFlag = 0;
        var innerProgress = new Progress<FileTranscriptionProgress>(ShowTranscribeFileProgress);
        var tracked = new CallbackFileTranscriptionProgress(progress =>
        {
            if (Interlocked.Exchange(ref admittedFlag, 1) == 0)
            {
                runJourney.NoteAdmitted(followsDictation);
            }

            ((IProgress<FileTranscriptionProgress>)innerProgress).Report(progress);
        });
        return (tracked, () => Volatile.Read(ref admittedFlag) != 0);
    }

    private sealed class CallbackFileTranscriptionProgress(Action<FileTranscriptionProgress> onReport) : IProgress<FileTranscriptionProgress>
    {
        public void Report(FileTranscriptionProgress value) => onReport(value);
    }

    private void RecordDisplayedResultSaved(FileImportJourneyTracker? tracker, string fileNameOrExtension)
    {
        if (ReferenceEquals(tracker, _displayedResultJourney))
        {
            tracker?.NoteSaved(fileNameOrExtension);
        }
    }

    private void RecordFileStartRefusal(string category, bool startAlreadyRequested)
    {
        var tracker = FileImportJourney();
        if (startAlreadyRequested)
        {
            tracker.NoteRefusal(category);
            return;
        }

        tracker.NoteStartRefused(category);
    }

    private bool IsTranscribeFilePolishSetupActive() =>
        _transcribeFileRun is null && (!string.IsNullOrWhiteSpace(_stagedTranscribeFilePath) || TranscribeFileResultPanel?.Visibility != Visibility.Visible);

    private void UpdateTranscribeFileJourneyScreenVisibility()
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        var isWindowVisible = AppWindow.IsVisible && (AppWindow.Presenter as OverlappedPresenter)?.State != OverlappedPresenterState.Minimized;
        var isVisible = isWindowVisible && IsSettingsPageLoaded && SettingsPage?.Visibility == Visibility.Visible
            && TranscribeFileSection?.Visibility == Visibility.Visible && OnboardingView?.Visibility != Visibility.Visible;
        if (isVisible == _wasTranscribeFileScreenVisible)
        {
            return;
        }

        _wasTranscribeFileScreenVisible = isVisible;
        var polishBlock = FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(GetCurrentPolishReadiness());
        var isPolishActive = IsTranscribeFilePolishSetupActive();
        if (isVisible)
        {
            FileImportJourney().NoteScreenOpened(isPolishActive, polishBlock);
        }
        else
        {
            _fileImportJourney?.NoteScreenVisibility(isVisible: false, isPolishActive, polishBlock);
        }
    }
}
