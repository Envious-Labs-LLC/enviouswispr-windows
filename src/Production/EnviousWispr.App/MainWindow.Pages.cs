using EnviousWispr.App.Pages;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Globalization.NumberFormatting;

namespace EnviousWispr.App;

/// <summary>Load-on-demand page registration, deferred control materialization, and snapshot replay for MainWindow.</summary>
public sealed partial class MainWindow
{
    private readonly WindowPageRegistry _pageRegistry = new();

    private bool _onboardingLoaded;
    private bool _whatsNewLoaded;
    private bool _dictionaryLoaded;
    private bool _snippetsLoaded;
    private bool _settingsLoaded;
    private bool _meetingsLoaded;
    private bool _meetingDetailLoaded;

    private string _buildInfoText = string.Empty;
    private string _installedVersionDisplay = string.Empty;
    private bool _updateCheckInProgress;
    private bool _updateInstallInProgress;
    private UpdateOperationResult? _latestUpdateResult;
    private StartupRegistrationResult? _latestStartupRegistration;
    private bool _hasGraphicsRuntimeSnapshot;
    private ModelDeliveryPresentation? _latestGraphicsRuntimeDelivery;
    private bool? _latestGraphicsRuntimeInstalled;
    private bool _hasSpeedCheckResult;
    private LatencySummary? _latestSpeedCheckSummary;
    private MicrophoneChoice? _selectedMicrophoneChoice;
    private MicrophoneReadiness? _latestMicrophoneReadiness;
    private MicrophoneConsent _latestMicrophoneConsent = MicrophoneConsent.Unknown;
    private string? _latestSpeechEngineNotice;
    private string? _latestEgOneNotice;
    private (string Title, string Message)? _pendingOnboardingReliabilityNotice;

    internal bool IsOnboardingLoaded => _onboardingLoaded;

    internal bool IsWhatsNewPageLoaded => _whatsNewLoaded;

    internal bool IsDictionaryPageLoaded => _dictionaryLoaded;

    internal bool IsSnippetsPageLoaded => _snippetsLoaded;

    internal bool IsSettingsPageLoaded => _settingsLoaded;

    internal bool IsMeetingsPageLoaded => _meetingsLoaded;

    internal bool IsMeetingDetailPageLoaded => _meetingDetailLoaded;

    private void InitializePageRegistry()
    {
        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.History,
            isContentPage: true,
            isLoaded: () => HistoryPage is not null,
            ensureLoaded: () => { },
            getElement: () => HistoryPage,
            onThemeChanged: UpdateHistoryFilterSegmentButtons,
            onShutdown: ShutdownHistoryUi));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.WhatsNew,
            isContentPage: true,
            isLoaded: () => _whatsNewLoaded,
            ensureLoaded: EnsureWhatsNewPageLoaded,
            getElement: () => WhatsNewPage,
            onShutdown: () =>
            {
                if (_whatsNewPageView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _whatsNewPageView = null;
                }
                _whatsNewLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.Dictionary,
            isContentPage: true,
            isLoaded: () => _dictionaryLoaded,
            ensureLoaded: EnsureDictionaryPageLoaded,
            getElement: () => DictionaryPage,
            onShutdown: () =>
            {
                InvalidateAliasSuggestions(clearSurface: false);
                if (_dictionaryPageView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _dictionaryPageView = null;
                }
                _dictionaryLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.Snippets,
            isContentPage: true,
            isLoaded: () => _snippetsLoaded,
            ensureLoaded: EnsureSnippetsPageLoaded,
            getElement: () => SnippetsPage,
            onShutdown: () =>
            {
                _snippetRefreshCts?.Cancel();
                _snippetRefreshCts?.Dispose();
                _snippetRefreshCts = null;
                if (_snippetsPageView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _snippetsPageView = null;
                }
                _snippetsLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.Settings,
            isContentPage: true,
            isLoaded: () => _settingsLoaded,
            ensureLoaded: EnsureSettingsPageLoaded,
            getElement: () => SettingsPage,
            onThemeChanged: OnSettingsPageThemeChanged,
            onShutdown: () =>
            {
                CancelKeybindCapture();
                StopOllamaLivePollTimer();
                StopEgOneMemoryTimer();
                if (_settingsPageView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _settingsPageView = null;
                }
                _settingsLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.Meetings,
            isContentPage: true,
            isLoaded: () => _meetingsLoaded,
            ensureLoaded: EnsureMeetingsPageLoaded,
            getElement: () => MeetingsPage,
            onShutdown: () =>
            {
                if (_meetingsPageView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _meetingsPageView = null;
                }
                _meetingsLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.MeetingDetail,
            isContentPage: true,
            isLoaded: () => _meetingDetailLoaded,
            ensureLoaded: EnsureMeetingDetailPageLoaded,
            getElement: () => MeetingDetailPage,
            onShutdown: () =>
            {
                ShutdownMeetingsUi();
                if (_meetingDetailView is { } view)
                {
                    view.Detach();
                    MainContentGrid.Children.Remove(view);
                    _meetingDetailView = null;
                }
                _meetingDetailLoaded = false;
            }));

        _pageRegistry.Register(new WindowPageRegistration(
            WindowPageKey.Onboarding,
            isContentPage: false,
            isLoaded: () => _onboardingLoaded,
            ensureLoaded: EnsureOnboardingViewLoaded,
            getElement: () => OnboardingView,
            onThemeChanged: RefreshOnboardingThemeBrushes,
            onShutdown: () =>
            {
                StopOnboardingTimers();
                if (_onboardingPageView is { } view)
                {
                    view.Detach();
                    ShellContentGrid.Children.Remove(view);
                    _onboardingPageView = null;
                }
                _onboardingLoaded = false;
            }));
    }

    private void OnSettingsPageThemeChanged()
    {
        UpdateChimeCardsVisuals();
        UpdateRecordingModeButtons();
        UpdateThemeSegmentButtons();
        RenderSpeechEngineCards();
        UpdateEgOneCards();
        RefreshLivePreviewSectionPresentation();
        UpdateOverlayPositionSegmentButtons();
    }

    private static WindowPageKey PageKeyForTag(string resolvedTag) => resolvedTag switch
    {
        "meetings" => WindowPageKey.Meetings,
        "meeting-detail" => WindowPageKey.MeetingDetail,
        "whats-new" => WindowPageKey.WhatsNew,
        "dictionary" => WindowPageKey.Dictionary,
        "snippets" => WindowPageKey.Snippets,
        _ when resolvedTag.StartsWith("settings-", StringComparison.Ordinal) => WindowPageKey.Settings,
        _ => WindowPageKey.History,
    };

    private void EnsureOnboardingViewLoaded()
    {
        if (_onboardingLoaded)
        {
            return;
        }

        _onboardingPageView = new OnboardingPageView(this);
        ShellContentGrid.Children.Insert(0, _onboardingPageView);
        _onboardingLoaded = OnboardingView is not null;
        if (!_onboardingLoaded)
        {
            return;
        }

        if (_pendingOnboardingReliabilityNotice is { } notice && OnboardingReliabilityInfoBar is not null)
        {
            OnboardingReliabilityInfoBar.Title = notice.Title;
            OnboardingReliabilityInfoBar.Message = notice.Message;
            OnboardingReliabilityInfoBar.IsOpen = true;
        }

        ApplySunlitBackdrop();
        RenderOnboarding();
    }

    private void EnsureWhatsNewPageLoaded()
    {
        if (_whatsNewLoaded)
        {
            return;
        }

        _whatsNewPageView = new WhatsNewPageView(this);
        Grid.SetRow(_whatsNewPageView, 1);
        MainContentGrid.Children.Add(_whatsNewPageView);
        _whatsNewLoaded = WhatsNewPage is not null;
        if (!_whatsNewLoaded)
        {
            return;
        }

        if (string.IsNullOrEmpty(_buildInfoText) == false && WhatsNewBuildInfoText is not null)
        {
            WhatsNewBuildInfoText.Text = _buildInfoText;
        }
    }

    private void EnsureMeetingsPageLoaded()
    {
        if (_meetingsLoaded)
        {
            return;
        }

        _meetingsPageView = new MeetingsPageView(this);
        Grid.SetRow(_meetingsPageView, 1);
        MainContentGrid.Children.Add(_meetingsPageView);
        _meetingsLoaded = MeetingsPage is not null;
        if (_meetingsLoaded)
        {
            InitializeMeetingsPageControls();
        }
    }

    private void EnsureMeetingDetailPageLoaded()
    {
        if (_meetingDetailLoaded)
        {
            return;
        }

        _meetingDetailView = new MeetingDetailView(this);
        Grid.SetRow(_meetingDetailView, 1);
        MainContentGrid.Children.Add(_meetingDetailView);
        _meetingDetailLoaded = MeetingDetailPage is not null;
    }

    private void EnsureDictionaryPageLoaded()
    {
        if (_dictionaryLoaded)
        {
            return;
        }

        _dictionaryPageView = new DictionaryPageView(this);
        Grid.SetRow(_dictionaryPageView, 1);
        MainContentGrid.Children.Add(_dictionaryPageView);
        _dictionaryLoaded = DictionaryPage is not null;
        if (!_dictionaryLoaded)
        {
            return;
        }

        ResetMatchStrictness();
        WireDictionaryPageAutoSave();
        ApplySettingsToDictionaryPageControls();
        RefreshVocabularyPacksPanel();
        UppercaseEyebrowsIn(DictionaryPage);
    }

    private void EnsureSnippetsPageLoaded()
    {
        if (_snippetsLoaded)
        {
            return;
        }

        _snippetsPageView = new SnippetsPageView(this);
        Grid.SetRow(_snippetsPageView, 1);
        MainContentGrid.Children.Add(_snippetsPageView);
        _snippetsLoaded = SnippetsPage is not null;
        if (!_snippetsLoaded)
        {
            return;
        }

        if (SnippetList is not null)
        {
            SnippetList.ItemsSource = _snippetRows;
        }

        RefreshSnippetKeywordViews(force: true);
        UpdateSelectionDependentButtons();
        _snippetsViewDirty = true;
        UppercaseEyebrowsIn(SnippetsPage);
    }

    private void EnsureSettingsPageLoaded()
    {
        if (_settingsLoaded)
        {
            return;
        }

        _settingsPageView = new SettingsPageView(this);
        Grid.SetRow(_settingsPageView, 1);
        MainContentGrid.Children.Add(_settingsPageView);
        _settingsLoaded = SettingsPage is not null;
        if (!_settingsLoaded)
        {
            return;
        }

        UppercaseSectionEyebrows();

        if (PolishProviderComboBox is not null)
        {
            PolishProviderComboBox.ItemsSource = PolishProviderChoices;
        }

        if (DiagnosticRetentionDaysBox is not null)
        {
            // Whole days only: FractionDigits without IncrementNumberRounder leaves fractional displays intact.
            DiagnosticRetentionDaysBox.NumberFormatter = new DecimalFormatter
            {
                FractionDigits = 0,
                IsDecimalPointAlwaysDisplayed = false,
                IsGrouped = false,
                NumberRounder = new IncrementNumberRounder
                {
                    Increment = 1,
                    RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp,
                },
            };
        }

        if (AutoStopSecondsBox is not null)
        {
            AutoStopSecondsBox.NumberFormatter = new DecimalFormatter
            {
                IntegerDigits = 1,
                FractionDigits = 0,
                IsDecimalPointAlwaysDisplayed = false,
                IsGrouped = false,
                NumberRounder = new IncrementNumberRounder
                {
                    Increment = 0.01,
                    RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp,
                },
            };
        }

        // A keybind field waiting for a keystroke must notify the global hook on focus changes.
        foreach (var box in new[] { HotkeyTextBox, RecordUnpolishedHotkeyTextBox, RecordTranslateHotkeyTextBox, CancelHotkeyTextBox, QuickAddHotkeyTextBox, PasteLastHotkeyTextBox, CopyLastHotkeyTextBox })
        {
            box.GotFocus += (_, _) =>
            {
                ForgetKeybindChord();
                if (_suppressFocusKeybindCapture)
                {
                    _suppressFocusKeybindCapture = false;
                    return;
                }

                KeybindCaptureActiveChanged?.Invoke(true);
            };
            box.LostFocus += (_, _) =>
            {
                ForgetKeybindChord();
                if (_keybindCaptureSession is not null && ReferenceEquals(box, _capturingBox))
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_keybindCaptureSession is null || _capturingBox is null)
                        {
                            return;
                        }

                        var focused = Content?.XamlRoot is { } root
                            ? FocusManager.GetFocusedElement(root)
                            : null;
                        if (!ReferenceEquals(focused, _capturingBox) && !ReferenceEquals(focused, _capturingButton))
                        {
                            CancelKeybindCapture();
                        }
                    });
                    return;
                }

                KeybindCaptureActiveChanged?.Invoke(false);
                _ = TriggerAutoSaveAsync();
            };
        }

        foreach (var list in ChoiceLists())
        {
            if (list is not null)
            {
                list.AddHandler(
                    UIElement.KeyDownEvent,
                    new KeyEventHandler(ChoiceListKeyDown),
                    handledEventsToo: true);
            }
        }

        InitializeChimeCards();
        SetTranscribeFileStep(1);
        UpdateTranscribeFilePolishToggleUi();
        InitializePillPreview();
        WireSettingsPageAutoSave();

        if (BuildInfoText is not null)
        {
            BuildInfoText.Text = _buildInfoText;
        }

        ApplySettingsToSettingsPageControls();
        ReplayCachedSettingsPageSnapshots();
    }

    private void ReplayCachedSettingsPageSnapshots()
    {
        if (RunSetupAgainButton is not null)
        {
            RunSetupAgainButton.IsEnabled = !_dictationActive;
        }

        foreach (var button in _chimePlayButtons.Values)
        {
            button.IsEnabled = _currentOverlayState != DictationOverlayState.Recording;
        }

        if (_microphones.Length > 0 && MicrophoneComboBox is not null)
        {
            _isRefreshingMicrophones = true;
            try
            {
                MicrophoneComboBox.ItemsSource = _microphones;
                MicrophoneComboBox.SelectedItem = _selectedMicrophoneChoice ?? _microphones[0];
            }
            finally
            {
                _isRefreshingMicrophones = false;
            }
        }

        if (_latestMicrophoneReadiness is { } readiness)
        {
            ApplyMicrophoneReadinessToControls(readiness, _latestMicrophoneConsent);
        }

        RefreshMicrophoneInputChannelUi();

        if (_hasSpeedCheckResult)
        {
            SetSpeedCheckResult(_latestSpeedCheckSummary);
        }
        else
        {
            SetSpeedCheckAvailability(_currentOverlayState != DictationOverlayState.Recording);
        }

        if (_updateInstallInProgress)
        {
            SetUpdateInstallInProgress();
        }
        else if (_updateCheckInProgress)
        {
            SetUpdateCheckInProgress();
        }
        else if (_latestUpdateResult is { } updateResult)
        {
            SetUpdateStatus(updateResult);
        }
        else
        {
            if (UpdateStatusText is not null)
            {
                SetLiveText(
                    UpdateStatusText,
                    _storeInstalled
                        ? $"Version {_installedVersionDisplay} is installed from the Microsoft Store."
                        : NotFromStoreSentence);
            }

            if (CheckForUpdatesButton is not null)
            {
                CheckForUpdatesButton.IsEnabled = _storeInstalled;
            }
        }

        if (_startupOperationInProgress)
        {
            SetStartupRegistrationInProgress();
        }
        else if (_latestStartupRegistration is { } startupResult)
        {
            SetStartupRegistration(startupResult);
        }

        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        RefreshLivePreviewSectionPresentation();
        UpdateActivePolishProviderDisplay();
        UpdateEgOneCards();
        RefreshRecordingsStorageUi();

        if (_hasGraphicsRuntimeSnapshot)
        {
            SetGraphicsRuntimeDelivery(_latestGraphicsRuntimeDelivery, _latestGraphicsRuntimeInstalled);
        }

        if (!string.IsNullOrEmpty(_latestSpeechEngineNotice))
        {
            ShowSpeechEngineNotice(_latestSpeechEngineNotice);
        }

        if (!string.IsNullOrEmpty(_latestEgOneNotice))
        {
            ShowEgOneNotice(_latestEgOneNotice);
        }

        if (OllamaNoticeText is not null)
        {
            var effectiveNotice = HistoryPlaybackPresentation.ResolveOllamaNoticeDisplay(
                _ollamaPolishNotice,
                _lastOllamaModelsNotice);
            SetLiveRegion(
                OllamaNoticeText,
                effectiveNotice ?? string.Empty,
                effectiveNotice is null ? Visibility.Collapsed : Visibility.Visible);
        }

        if (ApiKeyPasswordBox is not null)
        {
            ApiKeyPasswordBox.Password = string.Empty;
        }

        RefreshApiKeyStatus();
        _ = RefreshPolishModelChoicesAsync(
            _settings.Preferences.Polish.Provider,
            chooseDefault: false);
    }

    private void ClearOnboardingReliabilityNotice()
    {
        _pendingOnboardingReliabilityNotice = null;
        if (OnboardingReliabilityInfoBar is not null)
        {
            OnboardingReliabilityInfoBar.IsOpen = false;
        }
    }

    private void SetTranscribeFileStep(int step, bool isDone = false)
    {
        if (TranscribeStep1Badge is null)
        {
            return;
        }

        var accentSolidBrush = (Brush)Application.Current.Resources["BrandAccentSolidBrush"];
        var accentBrush = (Brush)Application.Current.Resources["BrandAccentBrush"];
        var onAccentBrush = (Brush)Application.Current.Resources["BrandOnAccentBrush"];
        var dividerBrush = (Brush)Application.Current.Resources["BrandDividerBrush"];
        var tertiaryBrush = (Brush)Application.Current.Resources["BrandTextTertiaryBrush"];
        var successBrush = (Brush)Application.Current.Resources["BrandSuccessBrush"];
        var secondaryBrush = (Brush)Application.Current.Resources["BrandTextSecondaryBrush"];
        var transparentBrush = (Brush)Application.Current.Resources["BrandHitTestBrush"];
        var textFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var symbolFont = new FontFamily("Segoe Fluent Icons");

        var activeStep = FileTranscriptionStepState.ClampStep(step);
        var steps = new (Border? Container, Border? Badge, TextBlock? Num, TextBlock? Label, string NumberText)[]
        {
            (TranscribeStep1Container, TranscribeStep1Badge, TranscribeStep1Num, TranscribeStep1Label, "1"),
            (TranscribeStep2Container, TranscribeStep2Badge, TranscribeStep2Num, TranscribeStep2Label, "2"),
            (TranscribeStep3Container, TranscribeStep3Badge, TranscribeStep3Num, TranscribeStep3Label, "3"),
        };

        for (var i = 0; i < steps.Length; i++)
        {
            var (container, badge, num, label, numberText) = steps[i];
            if (badge is null || num is null || label is null)
            {
                continue;
            }

            var stepNum = i + 1;
            var isStepCompleted = stepNum < activeStep || (isDone && stepNum == 3);
            var isStepActive = stepNum == activeStep;

            if (container is not null)
            {
                container.BorderBrush = isStepActive ? accentSolidBrush : transparentBrush;
            }

            if (isStepCompleted)
            {
                badge.Background = successBrush;
                num.FontFamily = symbolFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = "\uE73E";
                num.Foreground = onAccentBrush;
                label.Foreground = isStepActive ? accentBrush : secondaryBrush;
                label.FontWeight = isStepActive ? FontWeights.SemiBold : FontWeights.Normal;
            }
            else if (isStepActive)
            {
                badge.Background = accentSolidBrush;
                num.FontFamily = textFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = numberText;
                num.Foreground = onAccentBrush;
                label.Foreground = accentBrush;
                label.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                badge.Background = dividerBrush;
                num.FontFamily = textFont;
                num.FontSize = 14;
                num.FontWeight = FontWeights.Bold;
                num.Text = numberText;
                num.Foreground = tertiaryBrush;
                label.Foreground = tertiaryBrush;
                label.FontWeight = FontWeights.Normal;
            }
        }
    }

    private void UpdateTranscribeDropZoneVisualState()
    {
        if (TranscribeFileDropZone is null || TranscribeFileDashedBorder is null)
        {
            return;
        }

        var highlighted = (_transcribeFileDropZoneDragActive
            || (_transcribeFileDropZoneHovering && _stagedTranscribeFilePath is null))
            && _transcribeFileRun is null;
        if (highlighted)
        {
            TranscribeFileDashedBorder.Stroke = (Brush)Application.Current.Resources["BrandAccentBrush"];
            TranscribeFileDashedBorder.StrokeThickness = 2.0;
            TranscribeFileDropZone.Background = (Brush)Application.Current.Resources["BrandAccentLightBrush"];
        }
        else
        {
            TranscribeFileDashedBorder.ClearValue(Microsoft.UI.Xaml.Shapes.Shape.StrokeProperty);
            TranscribeFileDashedBorder.StrokeThickness = 1.5;
            TranscribeFileDropZone.ClearValue(Panel.BackgroundProperty);
        }
    }

    private static bool IsInsideInteractiveChildButton(DependencyObject source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is Button or TextBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    /// <summary>Why a file could not start, in macOS's words where macOS has them. Ref: #211.</summary>
    private static string RefusalSentence(SessionHoldAttempt? refusal) => refusal switch
    {
        { Refusal: SessionHoldRefusal.Dictation } => "A dictation is running. Try again when it finishes.",
        { HeldBy: SessionHolder.UpdateApply } => "EnviousWispr is updating. Try again when it finishes.",
        { HeldBy: SessionHolder.LastDictationReuse } => "EnviousWispr is pasting your last dictation. Try again in a moment.",
        { HeldBy: SessionHolder.FileTranscription } => "Another file is being transcribed right now.",
        { HeldBy: SessionHolder.DataDeletion } => "EnviousWispr is deleting your data and will close.",
        { HeldBy: SessionHolder.GraphicsRuntimeSwitch } => "EnviousWispr is moving dictation to your graphics card. Try again in a moment.",
        { HeldBy: SessionHolder.SpeechEngineSwitch } => "EnviousWispr is updating its speech engine. Try again in a moment.",
        { HeldBy: SessionHolder.SavedDictationPaste } => "EnviousWispr is pasting your dictation. Try again in a moment.",
        _ => "EnviousWispr is closing.",
    };

    private static string Minutes(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";

    private async Task RefreshTranscribeFileHistoryPresenceAsync()
    {
        if (_transcribeFilePresenceRefresh is { IsCompleted: false } existing)
        {
            await existing.ConfigureAwait(true);
            return;
        }

        var refreshTask = ExecuteTranscribeFilePresenceRefreshAsync();
        _transcribeFilePresenceRefresh = refreshTask;
        try
        {
            await refreshTask.ConfigureAwait(true);
        }
        finally
        {
            if (ReferenceEquals(_transcribeFilePresenceRefresh, refreshTask))
            {
                _transcribeFilePresenceRefresh = null;
            }
        }
    }

    private async Task ExecuteTranscribeFilePresenceRefreshAsync()
    {
        var generation = ++_transcribeFileGuardGeneration;
        if (!_transcribeFileSaveGuard.HasDocument ||
            _transcribeFileSaveGuard.HistoryEntryId is not { } entryId ||
            ReadHistoryEntryText is not { } readHistory)
        {
            return;
        }

        string? persisted;
        try
        {
            persisted = await readHistory(entryId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            return;
        }

        if (_shuttingDownProductWindows || generation != _transcribeFileGuardGeneration)
        {
            return;
        }

        _transcribeFileSaveGuard.UpdateHistoryPresence(persisted);
    }

    private async Task RefreshAndApplyTranscribeFileHistoryNoticeAsync()
    {
        await RefreshTranscribeFileHistoryPresenceAsync().ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            ApplyTranscribeFileSaveNoticeUi();
        }
    }

    private void ApplyTranscribeFileSaveNoticeUi()
    {
        if (TranscribeFileResultHeadingText is not null)
        {
            TranscribeFileResultHeadingText.Text = _transcribeFileSaveGuard.DoneHeading ?? "Transcript";
        }

        if (TranscribeFileUnsavedNoticeBar is null || TranscribeFileUnsavedNoticeText is null)
        {
            return;
        }

        var notice = _transcribeFileSaveGuard.HistorySaveNotice;
        var showNotice = !string.IsNullOrWhiteSpace(notice);
        TranscribeFileUnsavedNoticeBar.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        SetLiveRegion(
            TranscribeFileUnsavedNoticeText,
            notice ?? string.Empty,
            showNotice ? Visibility.Visible : Visibility.Collapsed);

        if (TranscribeFileGoToReviewButton is not null)
        {
            TranscribeFileGoToReviewButton.Visibility = _transcribeFileSaveGuard.ShowGoToReviewAction
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async Task<bool> ConfirmDiscardUnsavedTranscribeFileAsync()
    {
        if (_isConfirmingDiscardTranscribe)
        {
            return false;
        }

        _isConfirmingDiscardTranscribe = true;
        try
        {
            await RefreshAndApplyTranscribeFileHistoryNoticeAsync().ConfigureAwait(true);
            if (!_transcribeFileSaveGuard.StartOverDiscardsUnsavedWork)
            {
                return true;
            }

            var xamlRoot = WindowRoot.XamlRoot ?? Content?.XamlRoot;
            if (xamlRoot is null)
            {
                return false;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = WindowRoot.ActualTheme,
                Title = FileTranscriptionSaveGuard.DiscardDialogTitle,
                Content = new TextBlock
                {
                    Text = _transcribeFileSaveGuard.DiscardWarning,
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = FileTranscriptionSaveGuard.DiscardDialogConfirmLabel,
                PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
                CloseButtonText = FileTranscriptionSaveGuard.DiscardDialogCancelLabel,
                DefaultButton = ContentDialogButton.Close,
            };
            return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
        }
        finally
        {
            _isConfirmingDiscardTranscribe = false;
        }
    }
}
