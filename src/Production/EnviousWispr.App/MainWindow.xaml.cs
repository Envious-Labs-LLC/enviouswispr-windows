using EnviousWispr.App.Localization;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using EnviousWispr.App.Services;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Globalization.NumberFormatting;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App;

public sealed partial class MainWindow : Window, IDisposable
{
    /// <summary>
    /// The system's "show animations" setting, read once. A user who turned animations off said so
    /// for every app, and re-reading it on every navigation would cost a COM call per page change.
    /// </summary>
    private readonly bool _animationsEnabled = new UISettings().AnimationsEnabled;

    /// <summary>Every settings write this window makes, and the answer when one is refused.</summary>
    /// <remarks>
    /// THE RULES LIVE OUTSIDE THE WINDOW SO THEY CAN BE PROVEN. Two saves overlapping, a storage
    /// failure, an Appearance click that must write three fields and no more, a write after the
    /// drain - none of those happen in a test that drives this window one call at a time, and every
    /// one of them is a SettingsPresenterTests case. What stays here is reading the controls,
    /// drawing the outcome and applying the theme.
    /// </remarks>
    /// <summary>
    /// The window's presentation for its life: the one settings writer every presenter shares, the
    /// presenters over it, the microphone test and the device catalogue - built by the shell's
    /// composition and owned by the session, not by this window (plan-2 step 12).
    /// </summary>
    private readonly WindowPresentationSession _session;

    private readonly IMishearingAdvisor _mishearingAdvisor;

    private readonly bool _telemetryAvailable;

    private readonly bool _launchedCrashReports;

    // Where this copy came from, which decides how it updates.
    private readonly InstallOrigin _installOrigin;

    private bool IsStoreCopy => _installOrigin == InstallOrigin.MicrosoftStore;

    private readonly DictationOverlayWindow _overlayWindow;

    private bool _shuttingDownProductWindows;

    private AppSettings _settings;

    private bool _isApplyingSettings;
    private bool _initialFocusAssigned;
    private bool _isDictationReady;
    private DictationOverlayState _currentOverlayState = DictationOverlayState.Hidden;

    public MainWindow(
        AppSettings settings,
        WindowPresentationSession session,
        WindowLaunch launch,
        IMishearingAdvisor mishearingAdvisor)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(mishearingAdvisor);

        _settings = settings;
        _session = session;
        _mishearingAdvisor = mishearingAdvisor;
        _telemetryAvailable = launch.TelemetryAvailable;
        _launchedCrashReports = launch.LaunchedCrashReports;
        _whyNotSaved = SavedFilesCopy.WhyNotSaved(launch.SettingsLoad.Status);
        var releaseIdentity = launch.ReleaseIdentity;
        _installOrigin = launch.InstallOrigin;
        var installedVersion = launch.InstalledVersion;
        _dataDirectory = launch.DataDirectory;

        InitializeComponent();
        if (Content is FrameworkElement root)
        {
            InterfaceLanguageStartup.Mark(root);
        }

        if (RecordToolbarButton is not null)
        {
            RecordToolbarButton.Loaded += (_, _) => UpdateRecordToolbarButton(_currentOverlayState);
            UpdateRecordToolbarButton(_currentOverlayState);
        }
        InitializePageRegistry();
        InitializeSettingsSearch();
        // German names the AI Polish row with one long word, which the usual sidebar cuts off.
        if (Loc.Language == "de")
        {
            ProductNavigation.OpenPaneLength = LayoutDouble("BrandSidebarGermanStartWidth");
        }
        PlaceSidebarResizeHandle();

        _recordingSoundPlayer = new RecordingSoundCuePlayer(
            onPlaybackFailed: OnRecordingSoundCueFailed);
        _recordingSoundCoordinator = new RecordingSoundCueCoordinator(PlayRecordingSoundCue);
        PreloadRecordingSoundsInBackground(_selectedRecordingSoundPairing);
        _overlayWindow = new DictationOverlayWindow();
        _audioPlayback = new WindowsAudioPlaybackService(DispatcherQueue);
        _audioPlayback.StateChanged += OnAudioPlaybackStateChanged;
        _audioPlayback.PlaybackFailed += OnAudioPlaybackFailed;
        InitializeHistoryUi();
        UppercaseEyebrowsIn(HistoryPage);
        _overlayWindow.ActionInvoked += OnPillActionInvoked;
        _overlayWindow.ActiveStatusChanged += OnOverlayActiveStatusChanged;
        _overlayWindow.LearnedUndoRequested += pillId => LearnedPillUndoRequested?.Invoke(pillId);
        _overlayWindow.LearnedEnded += pillId => LearnedPillEnded?.Invoke(pillId);
        _overlayWindow.LearnedDismissed += pillId => LearnedPillEnded?.Invoke(pillId);
        _overlayWindow.ApplyPreferences(
            settings.Preferences.OverlayPosition,
            settings.Preferences.LivePreviewEnabled,
            settings.Preferences.PillDesignWithoutWords,
            settings.Preferences.PillDesignWithWords);
        DispatcherQueue?.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (!_shuttingDownProductWindows)
                {
                    _overlayWindow.PreWarm();
                }
            });
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        KeepTitleBarClearOfCaptionButtons();

        // Caption glyphs follow the resolved theme automatically, while loaded pages refresh via the registry.
        ApplyCaptionButtonColors();
        WindowRoot.ActualThemeChanged += (_, _) =>
        {
            ApplyCaptionButtonColors();
            ApplySunlitBackdrop();
            UpdateSidebarNavigationVisuals();
            _pageRegistry.NotifyThemeChanged();
        };
        InitializeSunlitThemeObserver();
        TryUseMicaBackdrop();
        ConfigureMinimumWindowWidth();
        ResizeToDefault();
        AppWindow.SetIcon(Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Brand",
            "EnviousWispr.ico"));
        Activated += OnWindowActivated;
        AppWindow.Changed += OnMainAppWindowChanged;
        Closed += (_, _) =>
        {
            CancelKeybindCapture();
            CancelOnboardingKeyCapture();
        };

        // Preserve persisted language offer history across restarts.
        var assemblyVersion = Assembly.GetExecutingAssembly().GetName().Version;
        _installedVersionDisplay = installedVersion ?? string.Empty;
        SidebarVersionText.Text = FormatTitleBarVersion(installedVersion, assemblyVersion);
        _buildInfoText = $"{releaseIdentity.DisplayName} {assemblyVersion} · {releaseIdentity.ChannelName}";
        _releaseNotesIdentity = _buildInfoText;

        _languageSuggestions = new LanguageLockSuggester(settings.LanguageOfferHistory);
        InitializeNavigationChrome();
        ApplyTheme(settings.Preferences.Theme);
        ApplySettingsToControls();
        ShowOnboarding(!settings.HasCompletedOnboarding);
        ProductNavigation.SelectedItem = HistoryNavItem;
        UpdateSidebarNavigationVisuals();

        // Keep release notes unread mark active until What's New is opened on this build.
        ShowReleaseNotesMark(
            ReleaseNotesMark.IsUnread(settings.LastSeenReleaseNotes, _releaseNotesIdentity));
        // ONLY WHEN SOMETHING WAS SET ASIDE, LOST OR NOT READ: an ordinary update says nothing (#647).
        if (SavedFilesCopy.AtStart(launch.SettingsLoad) is { } savedFiles)
        {
            ShowMessage(savedFiles.Title, savedFiles.Message, InfoBarSeverity.Warning);
            // Setup covers the pages, so it says this too.
            if (!settings.HasCompletedOnboarding)
            {
                SetOnboardingReliabilityNotice(savedFiles.Title, savedFiles.Message);
            }
        }
    }

    public event Action<AppSettings>? SettingsChanged;

    /// <summary>Raised whenever the app's status changes, for surfaces outside this window.</summary>
    /// <remarks>
    /// CARRIES THE WHOLE STATUS, NOT THE SENTENCE. The tray icon is driven from this, and an icon
    /// that had to work out what was happening by reading the words would be the pill's old defect
    /// rebuilt one surface over.
    /// </remarks>
    public event Action<DictationStatus>? SessionStatusChanged;

    /// <summary>
    /// The window's opening size, in the same units the rest of the layout is expressed in.
    /// </summary>
    /// <remarks>
    /// <c>AppWindow.Resize</c> takes PHYSICAL pixels, while every size in the XAML - the sidebar,
    /// the frame inset, the content measure, the minimum width - is in device-independent units.
    /// Passing a DIP figure straight to Resize therefore shrinks the window by the display's
    /// scale factor, and does it silently: it looks right on the machine it was written on and
    /// gets worse the higher the user's scaling.
    ///
    /// Measured on a 150% display: the intended 1120x760 opened at 747x507 effective, small
    /// enough that the navigation list clipped on first run and a user had to scroll to reach
    /// half the app. At 200% the same call would open the window NARROWER than the minimum width
    /// this class enforces a few lines above, so the app would fight its own floor.
    /// </remarks>
    private void ResizeToDefault()
    {
        const int preferredWidthDips = 1120;

        // Tall enough to show the whole navigation list without scrolling. MEASURED on the
        // running app, not derived from the row arithmetic: the list is 832 DIP at this density
        // and the chrome above and below it - title bar, brand header, pinned footer, padding -
        // takes a further 219 that the list can never use. 1051 is the sum; the rest is slack.
        //
        // Every previous value here came from multiplying a row count by a row height, and every
        // one of them was wrong - 754 against a real 896, then 731 against a real 832. The row
        // arithmetic consistently under-counts because it does not know what the group headings
        // cost, and the headings are the expensive part.
        const int preferredHeightDips = 1060;

        var scale = DisplayScale();
        var width = preferredWidthDips * scale;
        var height = preferredHeightDips * scale;

        // Never open larger than the screen. A settings window that wants more height than the
        // display has is not a window the user can use, and on a 1080p laptop the preferred
        // height exceeds the work area outright. Clamping is what makes one preferred size safe
        // everywhere instead of correct on the machine it was chosen on - the same class of
        // mistake as writing the size in the wrong units, one level up.
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
        if (workArea is { } area && area.Width > 0 && area.Height > 0)
        {
            const double screenMargin = 0.94;
            width = Math.Min(width, area.Width * screenMargin);
            height = Math.Min(height, area.Height * screenMargin);
        }

        AppWindow.Resize(new SizeInt32((int)Math.Round(width), (int)Math.Round(height)));
    }

    /// <summary>
    /// Physical pixels per layout unit for the display this window is on.
    /// </summary>
    /// <remarks>
    /// One function, because both callers convert the same layout units into the same window
    /// units and two answers to that would drift apart. An unreadable DPI falls back to 1.0
    /// rather than to a guess: that is the value the size constants are already written in, so
    /// the fallback degrades to the pre-scaling behaviour instead of inventing a new one.
    /// </remarks>
    private double DisplayScale()
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static string FormatTitleBarVersion(string? installedVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(installedVersion) &&
            Version.TryParse(installedVersion, out var packageVersion))
        {
            return $"v{packageVersion.Major}.{packageVersion.Minor}.{Math.Max(0, packageVersion.Build)}";
        }

        if (assemblyVersion is not null)
        {
            return $"v{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}";
        }

        return "v0.0.0";
    }

    private const double WindowFrameHorizontalInsetCount = 3;

    private void ConfigureMinimumWindowWidth()
    {
        var frameInset = ((Thickness)Application.Current.Resources["BrandWindowFrameInset"]).Left;

        // Microsoft.UI.Xaml.Window.MinWidth does not exist in the Windows App SDK this project
        // builds against, so the minimum is set on the window's presenter instead. The
        // presenter is only an OverlappedPresenter for a normal window; if the app is ever
        // shown full-screen or compact-overlay there is nothing to constrain and nothing to do.
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            // Scaled for the same reason ResizeToDefault is: the inputs are layout units
            // and the presenter's floor is in physical pixels. Unscaled, the minimum shrinks by
            // the display's scale factor - on a 150% display the window could be dragged to two
            // thirds of the width the shell arithmetic says it needs, which is precisely the
            // case this floor exists to prevent.
            var width = (int)Math.Ceiling(
                (ProductNavigation.OpenPaneLength
                 + (double)Application.Current.Resources["BrandContentCardMinimumWidth"]
                 + (WindowFrameHorizontalInsetCount * frameInset))
                * DisplayScale());

            // Never taller than the screen can show: a floor the work area cannot hold would push the window's
            // own buttons or bottom edge out of reach.
            var height = (int)Math.Ceiling((double)Application.Current.Resources["BrandWindowMinHeight"] * DisplayScale());
            var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)?.WorkArea;
            if (workArea is { Height: > default(int) } area)
            {
                height = Math.Min(height, area.Height);
            }

            // This runs on every move of the window, so the presenter is written only when a floor changes.
            if (presenter.PreferredMinimumWidth != width)
            {
                presenter.PreferredMinimumWidth = width;
            }

            if (presenter.PreferredMinimumHeight != height)
            {
                presenter.PreferredMinimumHeight = height;
            }
        }
    }

    public AppSettings CurrentSettings => _settings;

    public void FocusInitialControl()
    {
        if (_settings.HasCompletedOnboarding)
        {
            // Pointer focus draws no ring, so a window just opened has none and the first Tab shows it. Before the
            // sidebar has loaded it cannot take focus, which would leave the ring on the first button of the title bar.
            var item = ProductNavigation.SelectedItem as Control ?? HistoryNavItem;
            if (!item.Focus(FocusState.Pointer))
            {
                item.Loaded += FocusWhenLoaded;
            }
        }
        else
        {
            EnsureOnboardingViewLoaded();
        }
    }

    private static void FocusWhenLoaded(object sender, RoutedEventArgs args)
    {
        var item = (Control)sender;
        item.Loaded -= FocusWhenLoaded;
        item.Focus(FocusState.Pointer);
    }

    private void OnMainAppWindowChanged(
        AppWindow sender,
        AppWindowChangedEventArgs args)
    {
        // The floor is in this display's pixels and capped by its work area, so it is worked out again when the
        // window moves. Setup keeps its own.
        if (!_isOnboardingWindowGeometryActive && (args.DidPositionChange || args.DidPresenterChange))
        {
            ConfigureMinimumWindowWidth();
        }

        if (args.DidVisibilityChange || args.DidPresenterChange)
        {
            if (args.DidVisibilityChange && !sender.IsVisible)
            {
                CancelKeybindCapture();
                CancelOnboardingKeyCapture();
            }

            UpdateEgOneMemoryTimer(tickImmediately: true);
            UpdateTranscribeFileJourneyScreenVisibility();
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _windowInFront = args.WindowActivationState != WindowActivationState.Deactivated;
        if (!_windowInFront)
        {
            LeaveMeetingTitleEdit();
            CancelKeybindCapture();
            CancelOnboardingKeyCapture();
            OnWindowActivationChangedForOllama(active: false);
            // A key held while the window left is released elsewhere, so the rehearsal forgets it.
            _onboardingRehearsalKeyDown = false;
            ReportOnboardingKeyRehearsal();
            return;
        }

        ReportOnboardingKeyRehearsal();
        OnWindowActivationChangedForOllama(active: true);
        CloudKeyActivationRetryRequested?.Invoke();
        if (_initialFocusAssigned)
        {
            // When the user returns from Windows Settings (ms-settings:startupapps) or Task Manager, re-read the
            // startup registration so a DisabledByUser toggle turned back on outside the app refreshes immediately.
            ApplySunlitBackdrop();
            _ = LoadStartupRegistrationAsync();
            _ = LoadMicrophonesAsync();
            return;
        }

        _initialFocusAssigned = true;
        DispatcherQueue.TryEnqueue(FocusInitialControl);
    }

    public async Task InitializeProductDataAsync()
    {
        await LoadMicrophonesAsync().ConfigureAwait(true);
        await InitializeOnboardingStateAsync().ConfigureAwait(true);
        await ReloadHistoryAsync().ConfigureAwait(true);
        await LoadStartupRegistrationAsync().ConfigureAwait(true);
    }

    /// <summary>A status from the crash rescue, which works behind whatever is on screen. Ref: #650.</summary>
    /// <remarks>
    /// IT NEITHER COVERS NOR TAKES DOWN ANOTHER MESSAGE: it draws on an empty pill, over its own, or over
    /// "Ready, press to dictate", which is up as the start-up rescue begins. The one exception is the advisory
    /// that a recording was given up on, which is said once and so is always shown.
    /// </remarks>
    internal void SetRescueStatus(DictationStatus status) =>
        SetSessionStatus(status.KeepingWhatIsOnThePill(
            status.State != DictationOverlayState.Advisory &&
            _currentOverlayState is not (DictationOverlayState.Recovering or DictationOverlayState.EngineReady)));

    public void SetSessionStatus(DictationStatus status)
    {
        // ASKED AT THE MOMENT OF DRAWING, on the UI thread, and only of a status that says so (#627).
        if (status.OnlyOntoEmptyPill && _overlayWindow.IsActiveNonPreview)
        {
            return;
        }

        if (!status.MayShowOver(_overlayWindow.ShownStatus?.Text))
        {
            _overlayWindow.ReplaceUnderNote(status);
            return;
        }

        // A DOWNLOAD SUMMARY OR A PROVIDER CHECK NEVER COVERS A MESSAGE (#699). The tray and setup still get
        // it, except that the tray keeps showing a dictation that is running. "Ready" gives way to it.
        if (status.LeavesThePill && _overlayWindow.IsActiveNonPreview &&
            _overlayWindow.ShownStatus?.State != DictationOverlayState.EngineReady)
        {
            if (_overlayWindow.ShownStatus?.State is not (DictationOverlayState.Recording or DictationOverlayState.Processing))
            {
                SessionStatusChanged?.Invoke(status);
            }

            ObserveStatusForOnboarding(status);
            return;
        }

        var sentence = status.Text;
        var overlayState = status.State;
        if (!PillPreviewCatalog.ShouldSuppressStatusForPreview(_overlayWindow.IsPreviewVisible, overlayState))
        {
            _overlayWindow.ShowState(status);
        }
        HandleRecordingSoundTransition(overlayState);
        SessionStatusChanged?.Invoke(status);
        if (overlayState is DictationOverlayState.Recording or DictationOverlayState.Processing)
        {
            // A DICTATION OUTRANKS A TEST OR CAPTURE, ALWAYS. Somebody who presses their record key wants to
            // dictate, and a test or capture hook still active would interfere with their recording.
            CancelMicrophoneTest();
            CancelKeybindCapture();
            CancelOnboardingKeyCapture();
        }

        _currentOverlayState = overlayState;
        UpdateRecordToolbarButton(overlayState);
        UpdateToolbarStatusBadge(overlayState);
        foreach (var button in _chimePlayButtons.Values)
        {
            button.IsEnabled = overlayState != DictationOverlayState.Recording;
        }
        SetSpeedCheckAvailability(overlayState != DictationOverlayState.Recording);
        RefreshLivePreviewSectionPresentation();
        // THE STATUS SAYS WHETHER IT BELONGS HERE; THIS NO LONGER GUESSES FROM THE WORDS. What stood
        // here tested the sentence for "ready", "model is not installed", "transcription is
        // unavailable" and "worker could not start", which is the same mistake `OverlayStateFor` was
        // deleted for one surface over. It let four unrelated messages overwrite the Transcription
        // card - a Windows resume, a finished Escape Recovery, and both Ollama health lines - and it
        // would have dropped any new engine sentence that did not happen to contain one of the four
        // phrases. `AboutTheTranscriptionEngine` carries the answer from the call site instead.
        if (status.DescribesTranscriptionEngine)
        {
            _onboardingEngineSentence = sentence;
        }

        ObserveStatusForOnboarding(status);
    }

    /// <summary>A note that goes over a working pill and leaves it to come back. Ref: #699.</summary>
    internal void ShowPassingNote(DictationStatus note)
    {
        if (!PillPreviewCatalog.ShouldSuppressStatusForPreview(_overlayWindow.IsPreviewVisible, note.State))
        {
            _overlayWindow.ShowPassingNote(note);
        }
    }

    internal void SetDictationReady(bool isReady)
    {
        _isDictationReady = isReady;
        UpdateRecordToolbarButton(_currentOverlayState);
    }

    private void UpdateRecordToolbarButton(DictationOverlayState overlayState)
    {
        var isRecording = overlayState == DictationOverlayState.Recording;
        if (RecordToolbarButton is not null)
        {
            VisualStateManager.GoToState(
                RecordToolbarButton,
                isRecording ? "Recording" : "Idle",
                useTransitions: false);
            RecordToolbarButton.IsEnabled = RecordToolbarButtonPresentation.IsInteractive(
                overlayState,
                _isDictationReady);
            AutomationProperties.SetName(
                RecordToolbarButton,
                RecordToolbarButtonPresentation.AutomationNameFor(overlayState));
            ToolTipService.SetToolTip(
                RecordToolbarButton,
                !_isDictationReady && !isRecording
                    ? RecordToolbarButtonPresentation.TooltipFor(overlayState, isReadyToDictate: false)
                    : RecordToolbarButtonPresentation.TooltipFor(overlayState));
        }

        if (RecordToolbarButtonText is not null)
        {
            RecordToolbarButtonText.Text = RecordToolbarButtonPresentation.LabelFor(overlayState);
        }

        if (RecordToolbarButtonIcon is not null)
        {
            RecordToolbarButtonIcon.Glyph = isRecording ? "\uE71A" : "\uE720";
        }
    }

    private void UpdateToolbarStatusBadge(DictationOverlayState overlayState)
    {
        if (ToolbarStatusBadge is null || ToolbarStatusBadgeText is null ||
            ToolbarStatusRing is null || ToolbarStatusIcon is null)
        {
            return;
        }

        switch (overlayState)
        {
            case DictationOverlayState.Recording:
                ToolbarStatusBadge.Visibility = Visibility.Visible;
                ToolbarStatusIcon.Visibility = Visibility.Visible;
                ToolbarStatusRing.IsActive = false;
                ToolbarStatusRing.Visibility = Visibility.Collapsed;
                ToolbarStatusBadgeText.Text = Loc.T("Listening");
                break;

            case DictationOverlayState.Processing:
                ToolbarStatusBadge.Visibility = Visibility.Visible;
                ToolbarStatusIcon.Visibility = Visibility.Collapsed;
                ToolbarStatusRing.Visibility = Visibility.Visible;
                ToolbarStatusRing.IsActive = true;
                ToolbarStatusBadgeText.Text = Loc.T("Transcribing");
                break;

            case DictationOverlayState.ColdStart:
                ToolbarStatusBadge.Visibility = Visibility.Visible;
                ToolbarStatusIcon.Visibility = Visibility.Collapsed;
                ToolbarStatusRing.Visibility = Visibility.Visible;
                ToolbarStatusRing.IsActive = true;
                ToolbarStatusBadgeText.Text = Loc.T("Warming up");
                break;

            case DictationOverlayState.Recovering:
                ToolbarStatusBadge.Visibility = Visibility.Visible;
                ToolbarStatusIcon.Visibility = Visibility.Collapsed;
                ToolbarStatusRing.Visibility = Visibility.Visible;
                ToolbarStatusRing.IsActive = true;
                ToolbarStatusBadgeText.Text = Loc.T("Recovering");
                break;

            default:
                ToolbarStatusBadge.Visibility = Visibility.Collapsed;
                ToolbarStatusRing.IsActive = false;
                ToolbarStatusRing.Visibility = Visibility.Collapsed;
                ToolbarStatusIcon.Visibility = Visibility.Collapsed;
                ToolbarStatusBadgeText.Text = string.Empty;
                break;
        }
    }

    public void SetLivePreview(string? text) =>
        _overlayWindow.SetPreview(text);

    public void ShowApproachingCapNotice()
    {
        if (!_overlayWindow.IsPreviewVisible)
        {
            _overlayWindow.ShowApproachingCapNotice();
        }
    }

    public void SetRecordingSilentMicNotice(MicSilenceLevel level, bool isEndpointMuted = false)
    {
        if (!_overlayWindow.IsPreviewVisible)
        {
            _overlayWindow.SetSilentMicNotice(level, isEndpointMuted);
        }
    }

    public void SetAudioLevel(AudioLevel level)
    {
        _overlayWindow.SetAudioLevel(level.RootMeanSquare);
        ObserveAudioLevelForOnboarding(level.RootMeanSquare);
    }

    /// <summary>Answers a press on the pill's button by showing the page that fixes it.</summary>
    /// <remarks>
    /// THE INTENT IS TRANSLATED HERE AND NOWHERE ELSE. The overlay's vocabulary lives in Core and
    /// the pages live in this file's markup, so a page tag travelling through Core would make the
    /// pill depend on the spelling of a navigation row.
    ///
    /// The default arm exists because an enum can hold a value nobody declared, and it lands on
    /// Appearance rather than throwing: a button that opens the wrong settings page is a bad day,
    /// and a button that crashes the app during someone's dictation is a worse one. A gate holds
    /// this switch to naming every declared member, so the default is genuinely unreachable.
    /// </remarks>

    /// <summary>Does the one thing a pill button promised.</summary>
    /// <remarks>
    /// ONE SWITCH WITH LABELLED CASES, AND THE SHAPE IS WHAT THE GATE CAN READ. An arrangement that
    /// answered one action with an early return and the rest from an expression left the gate reading
    /// the whole method for any mention of a name - so an action named only in a comment counted as
    /// answered while still falling through to the default page. A case label cannot be written by
    /// accident and cannot be a comment.
    ///
    /// Called directly rather than through the dispatcher. The overlay is created in this window's
    /// constructor, so its click handler already runs on this thread, and TryEnqueue returns a bool
    /// nobody reads - a silent way for a button press to go nowhere.
    /// </remarks>
    private void OnPillActionInvoked(PillActionKind kind)
    {
        switch (kind)
        {
            case PillActionKind.OpenPolishSettings:
                BringToFront();
                OpenPage("settings-ai-polish");
                break;
            case PillActionKind.OpenTranscriptionSettings:
                BringToFront();
                OpenPage("settings-transcription");
                break;
            case PillActionKind.OpenMicrophoneSettings:
                OpenMicrophoneSettings();
                break;
            case PillActionKind.OpenMicrophonePrivacySettings:
                OpenMicrophonePrivacySettings();
                break;
            case PillActionKind.OpenFileTranscription:
                BringToFront();
                OpenPage("settings-transcribe-file");
                break;
            case PillActionKind.OpenHistory:
                BringToFront();
                OpenPage("history");
                break;
            case PillActionKind.OpenClipboardSettings:
                OpenClipboardSettings();
                break;

            // NOT NAVIGATION. Sending it to a page would open the settings and leave the thing the
            // button said it would do undone.
            case PillActionKind.LockDetectedLanguage:
                LockOfferedLanguage();
                break;

            case PillActionKind.UndoEscapeRecovery:
                InvokeEscapeRecoveryUndo();
                break;

            case PillActionKind.UndoLearnedCorrection:
                InvokeLearnedCorrectionUndo();
                break;

            case PillActionKind.DiscardRecovery:
                InvokeRecoveryDiscard();
                break;

            case PillActionKind.DismissRemoteDesktopDiscovery:
                DismissRemoteDesktopDiscovery();
                break;

            case PillActionKind.StarOnGitHub:
                StarCardStarChosen?.Invoke();
                break;

            case PillActionKind.DismissStarCard:
                StarCardDeclined?.Invoke();
                break;

            case PillActionKind.DismissOverlayCard:
                DismissActiveOverlayCard();
                break;

            case PillActionKind.StartDetectedMeeting:
                InvokeStartDetectedMeetingAction();
                break;

            case PillActionKind.DismissMeetingCallPrompt:
                InvokeDismissMeetingCallPromptAction();
                break;

            case PillActionKind.StopDetectedMeetingNow:
                InvokeStopDetectedMeetingNowAction();
                break;

            case PillActionKind.KeepDetectedMeetingRecording:
                InvokeKeepDetectedMeetingRecordingAction();
                break;

            // An enum can hold a value nobody declared. Appearance is the harmless page: it changes
            // nothing and shows the person something they can read.
            default:
                OpenPage("settings-appearance");
                break;
        }
    }

    private void OpenMicrophoneSettings()
    {
        BringToFront();
        OpenPage("settings-dictation", "microphone");
    }

    private void OpenClipboardSettings()
    {
        BringToFront();
        OpenPage("settings-dictation", "clipboard");
    }

    private async void OpenMicrophonePrivacySettings()
    {
        try
        {
            var opened = await Windows.System.Launcher.LaunchUriAsync(
                new Uri("ms-settings:privacy-microphone"));
            if (!opened)
            {
                OpenMicrophoneSettings();
            }
        }
        catch
        {
            OpenMicrophoneSettings();
        }
    }

    private void InvokeEscapeRecoveryUndo() => RecoveryUndoRequested?.Invoke();

    private void InvokeLearnedCorrectionUndo() => LearnedPillUndoActiveRequested?.Invoke();

    private void InvokeRecoveryDiscard() => RecoveryDiscardRequested?.Invoke();

    private void DismissActiveOverlayCard() => _overlayWindow.DismissNonPreviewCard();

    private void DismissRemoteDesktopDiscovery()
    {
        _overlayWindow.DismissNonPreviewCard();
        DismissRemoteDesktopDiscoveryPermanently?.Invoke();
    }

    public void InvokeOverlayCardActionFromTray(PillActionKind kind)
    {
        _overlayWindow.DismissNonPreviewCard();
        OnPillActionInvoked(kind);
    }

    public event Action<DictationStatus?>? OverlayStatusChanged;

    public Action? DismissRemoteDesktopDiscoveryPermanently { get; set; }

    public Func<Guid, CancellationToken, Task<string?>>? ReadHistoryEntryText { get; set; }

    public bool TryShowBluetoothAwarenessCard()
    {
        if (_overlayWindow.IsActiveNonPreview || _overlayWindow.IsPreviewVisible)
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.BluetoothCard());
        return true;
    }

    public bool TryShowRemoteDesktopDiscoveryCard(string? appName)
    {
        if (_overlayWindow.IsActiveNonPreview || _overlayWindow.IsPreviewVisible)
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.RemoteDesktopDiscovery(appName));
        return true;
    }

    public bool DismissRemoteDesktopDiscoveryIfVisible() =>
        _overlayWindow.IsShowingRemoteDesktopDiscovery && _overlayWindow.DismissNonPreviewCard();

    private void OnOverlayActiveStatusChanged(DictationStatus? status) => OverlayStatusChanged?.Invoke(status);

    public int? TakeOverlayCaptureRefusal() => _overlayWindow.TakeCaptureRefusal();

    public bool TryShowPolishSetupCard(string title, string buttonLabel)
    {
        if (_overlayWindow.IsActiveNonPreview || _overlayWindow.IsPreviewVisible)
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.PolishSetupCard(title, buttonLabel));
        return true;
    }

    public Func<(bool HasStoredMemory, int BlockedCount)>? QueryLearnMemoryState { get; set; }

    public Func<bool>? ForgetLearnMemory { get; set; }

    public Func<IReadOnlyList<EnviousWispr.Core.Learning.LearnBlockedPair>>? QueryBlockedLearnPairs { get; set; }

    public Func<string, EnviousWispr.Core.Learning.LearnUnblockToken?>? RemoveBlockedLearnPair { get; set; }

    public Func<EnviousWispr.Core.Learning.LearnUnblockToken, bool>? RestoreBlockedLearnPair { get; set; }

    public Func<EnviousWispr.Core.Learning.LearnUnblockToken, bool>? IsBlockedLearnPairRestorable { get; set; }

    public Action<IReadOnlyList<CustomWordEntry>>? WordsRemovedFromDictionary { get; set; }

    public Action<string, IReadOnlyList<string>>? LearnedAliasesRemovedFromDictionary { get; set; }

    public Func<IReadOnlyDictionary<string, EnviousWispr.Core.Learning.LearnMemoryEntry>?>? ExportLearnMemory { get; set; }

    public Action<IReadOnlyDictionary<string, EnviousWispr.Core.Learning.LearnMemoryEntry>>? ImportLearnMemory { get; set; }

    internal PortableProfile BuildExportablePortableProfile()
    {
        var baseProfile = _settings.ToPortableProfile();
        var learnMemory = ExportLearnMemory?.Invoke();
        return learnMemory is { Count: > 0 }
            ? baseProfile with { LearnMemory = learnMemory }
            : baseProfile;
    }

    public event Action<Guid>? LearnedPillUndoRequested;

    public event Action? LearnedPillUndoActiveRequested;

    public event Action? RecoveryDiscardRequested;

    public event Action<Guid>? LearnedPillEnded;

    public void OfferLearnedCorrectionPill(EnviousWispr.Core.Learning.LearnedCorrectionPillModel model, Action shown, Action dropped) =>
        _overlayWindow.OfferLearnedCorrection(model, shown, dropped);

    public void UpdateLearnedCorrectionPill(EnviousWispr.Core.Learning.LearnedCorrectionPillModel model) =>
        _overlayWindow.UpdateLearnedCorrection(model);

    public void CloseLearnedCorrectionPill(Guid pillId) =>
        _overlayWindow.CloseLearnedCorrection(pillId);

    public void ShowLearnedCorrectionSaveErrorPill(string canonical) =>
        _overlayWindow.ShowLearnedSaveError(canonical);

    public event Action? ManualDictationToggleRequested;

    public event Action<PolishProvider>? CloudKeyCheckInvalidated;

    public event Action? CloudKeyActivationRetryRequested;


    public void ShutdownProductWindows()
    {
        _shuttingDownProductWindows = true;
        StartMeetingPageExitSave(); // before the pages are torn down: it reads their boxes
        MeetingPageExitSave = Task.WhenAll(MeetingPageExitSave, SaveMeetingTitleAsync(_titleEdit.Commit()), _titleWrite);
        // Tear down loaded pages and detach any queued timers or CTS instances before shutdown.
        _pageRegistry.ShutdownLoadedPages();
        ShutdownMeetingsUi();
        ShutdownHistoryUi();
        ShutdownUserDataUi();
        _audioPlayback.StateChanged -= OnAudioPlaybackStateChanged;
        _audioPlayback.PlaybackFailed -= OnAudioPlaybackFailed;
        _audioPlayback.Dispose();
        _filePlayer?.Dispose();
        _shareService?.Dispose();
        AppWindow.Changed -= OnMainAppWindowChanged;
        DisposeSunlitThemeObserver();
        StopOllamaLivePollTimer();
        StopEgOneMemoryTimer();
        StopOnboardingTimers();
        ClearPendingSettingsSearchNavigation();
        StopSettingsSearchHighlight();
        // THE WRITER IS NOT DISPOSED HERE, AND THAT IS DELIBERATE. Shutdown is synchronous and a
        // save may still be inside it; disposing its gate makes the release throw. The session that
        // owns the writer is closed by the shell's lifetime after the drain, once the save is over.
        _soundPreviewCancellation?.Cancel();
        _soundPreviewCancellation?.Dispose();
        _soundPreviewCancellation = null;
        _recordingSoundPlayer.Dispose();
        // THE CATALOGUE IS THE SESSION'S TO DISPOSE, with the writer, after the drain; the window
        // only stops listening to it here.
        if (_deviceCatalog is not null)
        {
            _deviceCatalog.DevicesChanged -= OnAudioDevicesChanged;
            _deviceCatalog = null;
        }

        _overlayWindow.ActiveStatusChanged -= OnOverlayActiveStatusChanged;
        _overlayWindow.PreviewActionPressed -= OnOverlayPreviewActionPressed;
        _overlayWindow.Shutdown();
        ShutdownToolbarPopovers();
    }

    public void Dispose() => ShutdownProductWindows();
}
