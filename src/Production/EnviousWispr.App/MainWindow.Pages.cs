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
                _chimeCardsInitialized = false;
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
                StopWatchingOnboardingScreens();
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
        SetTranscribeFileStep(_transcribeFileStep.Step, _transcribeFileStep.IsDone);
        UpdateTranscribeDropZoneVisualState();
        PaintTranscribeFilePrivacyBanner();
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

        UppercaseEyebrowsIn(HistoryPage);
        WirePolishProviderChoicesAutoSave();
    }

    private void EnsureTranscribeFileSectionReady()
    {
        EnsureSettingsPageLoaded();
        if (_settingsPageView is null)
        {
            return;
        }

        _settingsPageView.EnsureTranscribeFileSectionView(out var created);
        if (created)
        {
            SetTranscribeFileStep(1);
            UpdateTranscribeFilePolishToggleUi();
        }
    }

    private void ClearOnboardingReliabilityNotice()
    {
        _pendingOnboardingReliabilityNotice = null;
        if (OnboardingReliabilityInfoBar is not null)
        {
            OnboardingReliabilityInfoBar.IsOpen = false;
        }
    }

    private (int Step, bool IsDone) _transcribeFileStep = (FileTranscriptionStepState.ChooseFileStep, false);

    private void SetTranscribeFileStep(int step, bool isDone = false)
    {
        _transcribeFileStep = (step, isDone);
        if (TranscribeStep1Badge is null)
        {
            return;
        }

        var accentSolidBrush = ResolveWindowThemeBrush("BrandAccentSolidBrush");
        var accentBrush = ResolveWindowThemeBrush("BrandAccentBrush");
        var onAccentBrush = ResolveWindowThemeBrush("BrandOnAccentBrush");
        var dividerBrush = ResolveWindowThemeBrush("BrandDividerBrush");
        var tertiaryBrush = ResolveWindowThemeBrush("BrandTextTertiaryBrush");
        var successBrush = ResolveWindowThemeBrush("BrandSuccessBrush");
        var secondaryBrush = ResolveWindowThemeBrush("BrandTextSecondaryBrush");
        var transparentBrush = ResolveWindowThemeBrush("BrandHitTestBrush");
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
            TranscribeFileDashedBorder.Stroke = ResolveWindowThemeBrush("BrandAccentBrush");
            TranscribeFileDashedBorder.StrokeThickness = 2.0;
            TranscribeFileDropZone.Background = ResolveWindowThemeBrush("BrandAccentLightBrush");
        }
        else
        {
            // Set, not cleared: the markup's colours are this element's own values, so clearing them left no outline.
            TranscribeFileDashedBorder.Stroke = ResolveWindowThemeBrush("BrandControlBorderBrush");
            TranscribeFileDashedBorder.StrokeThickness = 1.5;
            TranscribeFileDropZone.Background = ResolveWindowThemeBrush("BrandPageBgBrush");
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

            var dialog = BuildLosingWordsDialog(
                xamlRoot,
                FileTranscriptionSaveGuard.DiscardDialogTitle,
                _transcribeFileSaveGuard.DiscardWarning,
                FileTranscriptionSaveGuard.DiscardDialogConfirmLabel);
            return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
        }
        finally
        {
            _isConfirmingDiscardTranscribe = false;
        }
    }

    private ContentDialog BuildLosingWordsDialog(XamlRoot xamlRoot, string title, string warning, string confirmLabel) => new()
    {
        XamlRoot = xamlRoot,
        RequestedTheme = WindowRoot.ActualTheme,
        Title = title,
        Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
        PrimaryButtonText = confirmLabel,
        PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
        CloseButtonText = FileTranscriptionSaveGuard.DiscardDialogCancelLabel,
        // Enter and Escape keep the words.
        DefaultButton = ContentDialogButton.Close,
    };

    private readonly QuitQuestion _quitQuestion = new();

    /// <summary>Whether leaving now would lose a file's words, with History read again.</summary>
    internal async Task<bool> FileWordsAtRiskAsync()
    {
        await RefreshAndApplyTranscribeFileHistoryNoticeAsync().ConfigureAwait(true);
        return FileWordsLostByLeaving() is not null;
    }

    private string? FileWordsLostByLeaving() => QuitQuestion.WouldLose(
        _transcribeFileSaveGuard,
        running: _transcribeFileRun is not null,
        polishing: _transcribeFilePolishing,
        historyOn: _settings.Preferences.History.IsEnabled);

    /// <summary>Whether the app may leave now: at once when nothing would be lost, else when the person says so.</summary>
    internal Task<bool> MayLeaveFileWordsAsync() => _quitQuestion.MayQuitAsync(
        RefreshAndApplyTranscribeFileHistoryNoticeAsync,
        Task.Delay(TimeSpan.FromSeconds(2)),
        FileWordsLostByLeaving,
        AskToQuitAsync);

    private async Task<bool?> AskToQuitAsync(string warning)
    {
        BringToFront();
        if ((WindowRoot.XamlRoot ?? Content?.XamlRoot) is not { } xamlRoot)
        {
            return null;
        }

        var answer = await TryShowContentDialogAsync(
            BuildLosingWordsDialog(xamlRoot, QuitQuestion.Title, warning, QuitQuestion.ConfirmLabel)).ConfigureAwait(true);
        if (answer == ContentDialogResult.None)
        {
            // Staying: the words are on that page.
            OpenPage("settings-transcribe-file");
        }

        return answer is null ? null : answer == ContentDialogResult.Primary;
    }
}
