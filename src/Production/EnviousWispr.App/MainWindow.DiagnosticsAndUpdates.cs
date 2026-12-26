using System.Globalization;
using System.Reflection;
using EnviousWispr.App.Controls;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Feedback;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using EnviousWispr.Services.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace EnviousWispr.App;

/// <summary>Speed check, diagnostics export, Microsoft Store updates, startup registration, feedback dialog, and portable profile transfer.</summary>
public sealed partial class MainWindow
{
    // Whether the last Store answer offered an update. A busy refusal leaves it as it was, so the
    // person can install once the dictation or the file has finished without checking again.
    private bool _updateOffered;
    private string? _latestOfferedUpdateVersion;
    private string? _dismissedUpdateBannerVersionKey;
    private UpdateUrgency _currentUpdateBannerUrgency;
    private bool _updateApplyTriggeredFromBanner;
    private Border? _updateBannerCard;
    private Border? _updateBannerAccentStripe;
    private TextBlock? _updateBannerTitleText;
    private TextBlock? _updateBannerBodyText;
    private long _operationInfoBarOpenCallbackToken;
    private long _operationInfoBarMarginCallbackToken;
    private bool _operationInfoBarCallbacksHooked;

    // True between asking for a speed check and being handed the answer. Without it, any status
    // change arriving mid-run hands the button back and lets a second check start over the first.
    private bool _speedCheckRunning;

    public event Action<bool, int>? DiagnosticsExportCompleted;

    public event Action? UpdateCheckRequested;

    public event Action? UpdateApplyRequested;

    public event Action<bool>? StartupToggleRequested;

    public Func<Task<StartupRegistrationResult>>? LoadStartupRegistration { get; set; }

    public Func<FeedbackSubmission, CancellationToken, Task<FeedbackSendResult>>? SubmitFeedback { get; set; }

    public Func<FeedbackDiagnosticsSnapshot>? BuildFeedbackDiagnosticsSnapshot { get; set; }

    public FeedbackDraftStore? FeedbackDraftStore { get; set; }

    public string? FeedbackDataDirectory { get; set; }

    public Func<CancellationToken, Task>? FlushFeedbackOutbox { get; set; }

    public Func<CancellationToken, Task<bool>>? CheckUndeliverableFeedback { get; set; }

    private Flyout? _feedbackFlyout;
    private Controls.FeedbackPopoverView? _feedbackPopoverView;

    private bool _isUpdatingStartupRegistration;
    private bool _startupOperationInProgress;
    private int _startupOperationGeneration;

    /// <summary>Raised when the user asks for a speed check.</summary>
    public event Action? SpeedCheckRequested;

    private async Task LoadStartupRegistrationAsync()
    {
        ApplyUatUpdateBehindOverrideIfConfigured();
        if (_startupOperationInProgress || LoadStartupRegistration is not { } loadStartup)
        {
            return;
        }

        var generation = _startupOperationGeneration;
        var startup = await loadStartup().ConfigureAwait(true);
        if (_session.Closing || _startupOperationInProgress || generation != _startupOperationGeneration)
        {
            return;
        }

        SetStartupRegistration(startup);
    }

    public void SetUpdateCheckInProgress()
    {
        _updateCheckInProgress = true;
        _updateInstallInProgress = false;
        if (!IsSettingsPageLoaded || CheckForUpdatesButton is null || ApplyUpdateButton is null || UpdateStatusText is null)
        {
            return;
        }

        CheckForUpdatesButton.IsEnabled = false;
        ApplyUpdateButton.IsEnabled = false;
        SetLiveText(UpdateStatusText, "Checking the Microsoft Store for updates…");
    }

    public void SetUpdateInstallInProgress()
    {
        _updateInstallInProgress = true;
        _updateCheckInProgress = false;
        RefreshUpdateUrgencyBanner(UpdateOperationStatus.Installing);
        if (!IsSettingsPageLoaded || CheckForUpdatesButton is null || ApplyUpdateButton is null || UpdateStatusText is null)
        {
            return;
        }

        CheckForUpdatesButton.IsEnabled = false;
        ApplyUpdateButton.IsEnabled = false;
        SetLiveText(UpdateStatusText, "Asking the Microsoft Store to install the update…");
    }

    public void SetUpdateStatus(UpdateOperationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var effectiveResult = NormalizeUpdateResultWithUatOverride(result);
        _updateCheckInProgress = false;
        _updateInstallInProgress = false;
        _latestUpdateResult = effectiveResult;

        var isBusyRefusal = effectiveResult.Status is UpdateOperationStatus.BusyDictating
            or UpdateOperationStatus.BusyTranscribingFile
            or UpdateOperationStatus.BusyRecordingMeeting;

        // A BUSY REFUSAL CHANGES NOTHING ABOUT WHAT THE STORE OFFERED. Every other answer is the Store's
        // latest word, and only an available update can be installed.
        if (!isBusyRefusal)
        {
            _updateOffered = effectiveResult.CanApply;
            _latestOfferedUpdateVersion = effectiveResult.Status == UpdateOperationStatus.UpdateAvailable
                ? effectiveResult.Version
                : null;
            if (_latestOfferedUpdateVersion is not null &&
                !UpdateUrgencyPolicy.IsDismissedForVersion(_latestOfferedUpdateVersion, _dismissedUpdateBannerVersionKey))
            {
                _dismissedUpdateBannerVersionKey = null;
            }
        }

        if (_updateApplyTriggeredFromBanner &&
            effectiveResult.Status is not (UpdateOperationStatus.UpdateAvailable or UpdateOperationStatus.Installing))
        {
            _updateApplyTriggeredFromBanner = false;
            if (isBusyRefusal)
            {
                if (UpdateUrgencyPolicy.ResolveBusyMessage(effectiveResult.Status) is { } busyMessage)
                {
                    ShowMessage("Update deferred", busyMessage, InfoBarSeverity.Informational);
                }
            }
            else if (UpdateUrgencyPolicy.ResolveBannerOutcomeNotice(effectiveResult.Status, IsStoreCopy) is { } notice)
            {
                ShowMessage(notice.Title, notice.Message, notice.IsWarning ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
            }
        }

        RefreshUpdateUrgencyBanner(effectiveResult.Status);
        if (!IsSettingsPageLoaded || CheckForUpdatesButton is null || ApplyUpdateButton is null || UpdateStatusText is null)
        {
            return;
        }

        // WINDOWS IS ABOUT TO CLOSE THE APP ONCE THE STORE IS INSTALLING, so nothing is offered after it.
        var installing = effectiveResult.Status == UpdateOperationStatus.Installing;
        CheckForUpdatesButton.IsEnabled = IsStoreCopy && !installing;
        ApplyUpdateButton.IsEnabled = IsStoreCopy && _updateOffered && !installing;
        SetLiveText(
            UpdateStatusText,
            effectiveResult.Status == UpdateOperationStatus.NotPackaged
                ? UpdateSourcePresentation.InstalledSentence(_installOrigin, _installedVersionDisplay)
                : UpdateUrgencyPolicy.BuildSettingsUpdateStatusText(effectiveResult, CurrentVersionForUpdatePolicy(), ReadUatBehindOverride()));
    }

    private void ApplyUatUpdateBehindOverrideIfConfigured()
    {
        if (_latestUpdateResult is null && UpdateUrgencyPolicy.TryCreateUatUpdateResult(CurrentVersionForUpdatePolicy(), Environment.GetEnvironmentVariable(UpdateUrgencyPolicy.UatBehindEnvironmentVariable), out var uatResult))
        {
            SetUpdateStatus(uatResult);
        }
    }

    private UpdateOperationResult NormalizeUpdateResultWithUatOverride(UpdateOperationResult result) =>
        result.Status == UpdateOperationStatus.UpdateAvailable && string.IsNullOrWhiteSpace(result.Version) && ReadUatBehindOverride() is { } uatBehind
            ? result with { Version = UpdateUrgencyPolicy.SynthesizeUatTargetVersion(CurrentVersionForUpdatePolicy(), uatBehind) }
            : result;

    private string CurrentVersionForUpdatePolicy() =>
        !string.IsNullOrWhiteSpace(_installedVersionDisplay) ? _installedVersionDisplay : Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.19.0.0";

    private static int? ReadUatBehindOverride() =>
        UpdateUrgencyPolicy.TryReadUatBehindCount(Environment.GetEnvironmentVariable(UpdateUrgencyPolicy.UatBehindEnvironmentVariable), out var behindCount) ? behindCount : null;

    private void RefreshUpdateUrgencyBanner(UpdateOperationStatus status)
    {
        var assessment = UpdateUrgencyPolicy.Evaluate(_updateOffered, CurrentVersionForUpdatePolicy(), _latestOfferedUpdateVersion, _dismissedUpdateBannerVersionKey, status, _updateInstallInProgress, ReadUatBehindOverride());
        _currentUpdateBannerUrgency = assessment.Urgency;
        if ((!assessment.ShouldShowBanner && _updateBannerCard is null) || !EnsureUpdateUrgencyBannerBuilt())
        {
            return;
        }

        if (!assessment.ShouldShowBanner)
        {
            SetLiveRegion(_updateBannerBodyText!, string.Empty, Visibility.Collapsed);
            _updateBannerCard!.Visibility = Visibility.Collapsed;
            return;
        }

        _updateBannerTitleText!.Text = assessment.Title;
        RefreshUpdateBannerThemeBrushes();
        SyncUpdateBannerPlacement();
        _updateBannerCard!.Visibility = Visibility.Visible;
        SetLiveRegion(_updateBannerBodyText!, assessment.Message, Visibility.Visible);
    }

    private bool EnsureUpdateUrgencyBannerBuilt()
    {
        if (_updateBannerCard is not null)
        {
            return _updateBannerTitleText is not null && _updateBannerBodyText is not null;
        }
        if (MainContentGrid is null)
        {
            return false;
        }

        _updateBannerAccentStripe = new Border { Width = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 2, 0, 2), IsHitTestVisible = false };
        _updateBannerTitleText = new TextBlock { Style = (Style)Application.Current.Resources["BrandRowLabelStyle"], TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_updateBannerTitleText, "UpdateUrgencyTitleText");
        _updateBannerBodyText = new TextBlock { Style = (Style)Application.Current.Resources["BrandHelperStyle"], TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(_updateBannerBodyText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_updateBannerBodyText, "UpdateUrgencyBodyText");

        var textPanel = new StackPanel { Spacing = LayoutDouble("BrandSpacingXs"), VerticalAlignment = VerticalAlignment.Center };
        textPanel.Children.Add(_updateBannerTitleText);
        textPanel.Children.Add(_updateBannerBodyText);

        var actionsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = LayoutDouble("BrandSpacingS"), VerticalAlignment = VerticalAlignment.Center };
        actionsPanel.Children.Add(CreateBannerButton(UpdateUrgencyPolicy.UpdateNowActionLabel, "BrandPrimaryButtonStyle", "UpdateUrgencyNowButton", OnUpdateBannerPrimaryClicked));
        actionsPanel.Children.Add(CreateBannerButton(UpdateUrgencyPolicy.LaterActionLabel, "BrandQuietButtonStyle", "UpdateUrgencyLaterButton", OnUpdateBannerLaterClicked));

        var layoutGrid = new Grid { ColumnSpacing = LayoutDouble("BrandSpacingM") };
        layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layoutGrid.Children.Add(textPanel);
        Grid.SetColumn(actionsPanel, 1);
        layoutGrid.Children.Add(actionsPanel);
        layoutGrid.SizeChanged += (s, args) => ApplyResponsiveTwoClusterRowLayout(layoutGrid, textPanel, actionsPanel, args.NewSize.Width, stackThreshold: 540);

        var outerGrid = new Grid { ColumnSpacing = LayoutDouble("BrandSpacingS") };
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outerGrid.Children.Add(_updateBannerAccentStripe);
        Grid.SetColumn(layoutGrid, 1);
        outerGrid.Children.Add(layoutGrid);

        _updateBannerCard = new Border { Style = (Style)Application.Current.Resources["BrandSectionCardStyle"], BorderThickness = new Thickness(1), Padding = new Thickness(14, 10, 14, 10), VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed, Child = outerGrid };
        AutomationProperties.SetAutomationId(_updateBannerCard, "UpdateUrgencyBanner");
        AutomationProperties.SetName(_updateBannerCard, "Update availability");
        _updateBannerCard.ActualThemeChanged += (s, args) => RefreshUpdateBannerThemeBrushes();
        Grid.SetRow(_updateBannerCard, 0);
        MainContentGrid.Children.Add(_updateBannerCard);
        HookOperationInfoBarCallbacksForUpdateBanner();
        return true;
    }

    private static Button CreateBannerButton(string label, string styleKey, string automationId, RoutedEventHandler onClick)
    {
        var button = new Button { Content = label, Style = (Style)Application.Current.Resources[styleKey], Padding = new Thickness(12, 6, 12, 6) };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, label);
        button.Click += onClick;
        return button;
    }

    private void HookOperationInfoBarCallbacksForUpdateBanner()
    {
        if (_operationInfoBarCallbacksHooked || OperationInfoBar is null)
        {
            return;
        }

        _operationInfoBarCallbacksHooked = true;
        _operationInfoBarOpenCallbackToken = OperationInfoBar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (s, args) => SyncUpdateBannerPlacement());
        _operationInfoBarMarginCallbackToken = OperationInfoBar.RegisterPropertyChangedCallback(FrameworkElement.MarginProperty, (s, args) => SyncUpdateBannerPlacement());
        OperationInfoBar.SizeChanged += OnOperationInfoBarSizeChangedForUpdateBanner;
        Closed += OnMainWindowClosedForUpdateBanner;
    }

    private void OnOperationInfoBarSizeChangedForUpdateBanner(object sender, SizeChangedEventArgs e) => SyncUpdateBannerPlacement();

    private void OnMainWindowClosedForUpdateBanner(object sender, WindowEventArgs args)
    {
        Closed -= OnMainWindowClosedForUpdateBanner;
        if (!_operationInfoBarCallbacksHooked || OperationInfoBar is null)
        {
            return;
        }

        OperationInfoBar.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, _operationInfoBarOpenCallbackToken);
        OperationInfoBar.UnregisterPropertyChangedCallback(FrameworkElement.MarginProperty, _operationInfoBarMarginCallbackToken);
        OperationInfoBar.SizeChanged -= OnOperationInfoBarSizeChangedForUpdateBanner;
        _operationInfoBarCallbacksHooked = false;
    }

    private void SyncUpdateBannerPlacement()
    {
        if (_updateBannerCard is null || OperationInfoBar is null)
        {
            return;
        }

        var baseMargin = OperationInfoBar.Margin;
        var extraTop = OperationInfoBar.IsOpen ? Math.Max(0, OperationInfoBar.ActualHeight) + LayoutDouble("BrandSpacingS") : 0;
        _updateBannerCard.Margin = new Thickness(baseMargin.Left, baseMargin.Top + extraTop, baseMargin.Right, baseMargin.Bottom);
    }

    private void RefreshUpdateBannerThemeBrushes()
    {
        if (_updateBannerCard is null || _updateBannerAccentStripe is null || WindowRoot is null)
        {
            return;
        }

        _updateBannerCard.BorderBrush = ThemeResourceLookup.Resolve<Brush>(WindowRoot, "BrandDividerBrush");
        _updateBannerAccentStripe.Background = ThemeResourceLookup.Resolve<Brush>(
            WindowRoot,
            _currentUpdateBannerUrgency == UpdateUrgency.RecommendedWhenTwoPlusBehind ? "BrandWarningBrush" : "BrandAccentBrush");
    }

    private void OnUpdateBannerPrimaryClicked(object sender, RoutedEventArgs e)
    {
        if (_updateInstallInProgress || !_updateOffered)
        {
            return;
        }

        _updateApplyTriggeredFromBanner = true;
        UpdateApplyRequested?.Invoke();
    }

    private void OnUpdateBannerLaterClicked(object sender, RoutedEventArgs e)
    {
        _dismissedUpdateBannerVersionKey = UpdateUrgencyPolicy.NormalizeDismissKey(_latestOfferedUpdateVersion);
        _updateApplyTriggeredFromBanner = false;
        RefreshUpdateUrgencyBanner(_latestUpdateResult?.Status ?? UpdateOperationStatus.UpdateAvailable);
    }

    private void DisposeFeedbackPopover()
    {
        if (_feedbackFlyout is { } flyout)
        {
            _feedbackFlyout = null;
            flyout.Hide();
            flyout.Content = null;
        }

        if (_feedbackPopoverView is { } popover)
        {
            _feedbackPopoverView = null;
            popover.Dispose();
        }
    }

    private void FeedbackToolbarButton_Click(object sender, RoutedEventArgs e)
    {
        if (FeedbackToolbarButton is null || WindowRoot.XamlRoot is null)
        {
            return;
        }

        if (_feedbackFlyout is { IsOpen: true })
        {
            _feedbackFlyout.Hide();
            return;
        }

        if (FlushFeedbackOutbox is { } flushOutbox)
        {
            _ = FlushFeedbackOutboxBestEffortAsync(flushOutbox);
        }

        var draftStore = ResolveFeedbackDraftStore();
        var snapshotBuilder = BuildFeedbackDiagnosticsSnapshot ?? BuildFallbackFeedbackDiagnosticsSnapshot;
        var submitter = SubmitFeedback ?? ((submission, _) => Task.FromResult(new FeedbackSendResult(
            FeedbackSendOutcome.Unavailable,
            submission.SubmissionId,
            "Feedback delivery is not configured.")));

        var defaultIncludeDiagnostics = _settings.Observability?.ShareAnonymousTelemetry ?? true;
        var popover = new Controls.FeedbackPopoverView(
            draftStore,
            snapshotBuilder,
            submitter,
            defaultIncludeDiagnostics,
            CheckUndeliverableFeedback);
        var flyout = new Flyout
        {
            Content = popover,
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom,
            FlyoutPresenterStyle = Application.Current.Resources["BrandPopoverFlyoutPresenterStyle"] as Style,
        };

        popover.CloseRequested += () => flyout.Hide();
        flyout.Opened += (_, _) => popover.FocusInitialInput();
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_feedbackFlyout, flyout))
            {
                _feedbackFlyout = null;
            }
            if (ReferenceEquals(_feedbackPopoverView, popover))
            {
                _feedbackPopoverView = null;
            }

            flyout.Content = null;
            popover.Dispose();
        };

        _feedbackPopoverView = popover;
        _feedbackFlyout = flyout;
        flyout.ShowAt(FeedbackToolbarButton);
    }

    private FeedbackDraftStore? ResolveFeedbackDraftStore()
    {
        if (FeedbackDraftStore is { } existing)
        {
            return existing;
        }

        var directory = !string.IsNullOrWhiteSpace(FeedbackDataDirectory)
            ? FeedbackDataDirectory
            : _dataDirectory;
        return string.IsNullOrWhiteSpace(directory)
            ? null
            : new FeedbackDraftStore(directory);
    }

    private FeedbackDiagnosticsSnapshot BuildFallbackFeedbackDiagnosticsSnapshot()
    {
        var appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.19.0";
        var osVersion = $"Windows {Environment.OSVersion.Version}";
        return new FeedbackDiagnosticsSnapshot(
            appVersion: appVersion,
            osVersion: osVersion,
            finalAsrEngine: _settings.Preferences.Dictation.FinalEngine.ToString(),
            polishProvider: _settings.Preferences.Polish.Provider.ToString(),
            livePreviewEnabled: _settings.Preferences.LivePreviewEnabled,
            livePreviewEngine: _settings.Preferences.LivePreviewEngine.ToString(),
            recordingMode: _settings.Preferences.Dictation.RecordingMode.ToString(),
            autoStopEnabled: _settings.Preferences.Dictation.AutoStopEnabled,
            hardwareClass: DiagnosticHardwareClass.Unknown.ToString(),
            recentEventCodes: []);
    }

    private static async Task FlushFeedbackOutboxBestEffortAsync(Func<CancellationToken, Task> flushOutbox)
    {
        try
        {
            await flushOutbox(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Background outbox flush is best-effort when opening Feedback.
        }
    }

    internal async void ExportProfileButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedFileName = "EnviousWispr-profile",
            DefaultFileExtension = ".json",
        };
        picker.FileTypeChoices.Add("EnviousWispr profile", [".json"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        var result = await _session.Profiles.ExportAsync(BuildExportablePortableProfile(), file.Path).ConfigureAwait(true);
        ShowMessage(
            result.Succeeded ? "Profile exported" : "Profile export failed safely",
            result.Succeeded ? "Settings, dictionary entries, and snippets were written without private machine data." : "No existing destination data was intentionally replaced with an invalid profile.",
            result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    /// <summary>
    /// Asks for a repeatable measurement of the text cleanup, and shows the answer.
    /// </summary>
    /// <remarks>
    /// The window does not own the pipeline, so it asks rather than measures. Building a second
    /// pipeline here to avoid the round trip would measure a DIFFERENT object from the one every
    /// dictation uses, which is the one thing a speed check must not do.
    /// </remarks>
    internal void RunSpeedCheckButton_Click(object sender, RoutedEventArgs e)
    {
        _speedCheckRunning = true;
        RunSpeedCheckButton.IsEnabled = false;
        SetLiveRegion(SpeedCheckResultText, "Running...", Visibility.Visible);
        SpeedCheckRequested?.Invoke();
    }

    /// <summary>
    /// Greys the speed check out while a dictation is running, and says why underneath it.
    /// </summary>
    /// <remarks>
    /// A LIVE BUTTON THAT ANSWERS "NO" IS THE WRONG FEEL ON WINDOWS. The check genuinely cannot run
    /// during a dictation - it would be measuring a machine that is busy doing the thing being
    /// measured - so the honest presentation is a control that is visibly unavailable, not one that
    /// accepts the click and then declines.
    ///
    /// THE REASON GETS ITS OWN LINE RATHER THAN REPLACING THE RESULT. A greyed control with no
    /// explanation is a different bad, and overwriting the last measurement to explain the greying
    /// would destroy the number the user came back to read.
    /// </remarks>
    private void SetSpeedCheckAvailability(bool available)
    {
        if (RunSpeedCheckButton is null || SpeedCheckUnavailableText is null)
        {
            return;
        }

        RunSpeedCheckButton.IsEnabled = available && !_speedCheckRunning;
        SetLiveVisibility(SpeedCheckUnavailableText, available ? Visibility.Collapsed : Visibility.Visible);
    }

    /// <summary>Says a speed check was tried and could not finish, and hands the button back.</summary>
    /// <remarks>
    /// <para>
    /// A CHECK THAT THREW MUST NOT LOOK LIKE A CHECK THAT WAS SKIPPED. The busy refusal below says a
    /// dictation is in progress, and reusing that sentence for a measurement that failed would send
    /// somebody to wait for a dictation that was never running. So this says its own true thing.
    /// </para>
    /// <para>
    /// THE LAST GOOD NUMBER SURVIVES. A failed re-measurement is not a reason to throw away the
    /// measurement somebody came back to read, so unlike the busy path this leaves the stored result
    /// alone and only clears the "running" flag - which is what keeps the button from staying greyed
    /// for the rest of the session.
    /// </para>
    /// </remarks>
    internal void ReportSpeedCheckFailure()
    {
        _speedCheckRunning = false;
        if (!IsSettingsPageLoaded || SpeedCheckResultText is null)
        {
            return;
        }

        SetSpeedCheckAvailability(_currentOverlayState != DictationOverlayState.Recording);
        SetLiveRegion(
            SpeedCheckResultText,
            "The speed check did not finish. Nothing was changed, and you can try it again.",
            Visibility.Visible);
    }

    /// <summary>Shows a finished speed check, or says why it did not run.</summary>
    /// <remarks>
    /// The refusal says WHY, for the same reason Quick Add's does: a check that silently produces
    /// nothing is indistinguishable from a button that does not work.
    /// </remarks>

    public void SetSpeedCheckResult(LatencySummary? summary)
    {
        // Not an unconditional re-enable. A dictation can begin between the click and the answer,
        // and handing the button back then would undo the greying the moment it was needed.
        _speedCheckRunning = false;
        _hasSpeedCheckResult = true;
        _latestSpeedCheckSummary = summary;
        if (!IsSettingsPageLoaded || SpeedCheckResultText is null)
        {
            return;
        }

        SetSpeedCheckAvailability(_currentOverlayState != DictationOverlayState.Recording);
        SetLiveRegion(
            SpeedCheckResultText,
    summary is null || summary.Count == 0
                ? "The speed check did not run. It is skipped while a dictation is in progress."
                : $"{summary.Count} runs. Typical {summary.MedianMilliseconds:0.0}ms, "
                    + $"fastest {summary.MinMilliseconds:0.0}ms, slowest {summary.MaxMilliseconds:0.0}ms. "
                    + (summary.Percentile95IsJustTheMaximum
                        ? "Too few runs to report a slow tail separately."
                        : $"The slowest 5% took {summary.Percentile95Milliseconds:0.0}ms or more."),
            Visibility.Visible);
    }

    internal async void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedFileName = "EnviousWispr-diagnostics",
            DefaultFileExtension = ".jsonl",
        };
        picker.FileTypeChoices.Add("Privacy-safe diagnostics", [".jsonl"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        var retentionDays = _settings.Observability?.DiagnosticRetentionDays ??
            ObservabilityPreferences.Default.DiagnosticRetentionDays;
        var result = await _session.Diagnostics.ExportAsync(
            file.Path,
            retentionDays,
            DateTimeOffset.UtcNow).ConfigureAwait(true);
        DiagnosticsExportCompleted?.Invoke(result.Succeeded, result.ExportedRecordCount);
        ShowMessage(
            result.Succeeded ? "Diagnostics exported" : "Diagnostics export failed safely",
            result.Succeeded
                ? $"{result.ExportedRecordCount.ToString(CultureInfo.CurrentCulture)} content-free operational record{(result.ExportedRecordCount == 1 ? string.Empty : "s")} exported. No dictated text, audio, keys, clipboard, surrounding context, or stable device identifier is included."
                : "The destination was left untouched or replaced only with a valid content-free export.",
            result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    internal void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e) =>
        UpdateCheckRequested?.Invoke();

    internal void ApplyUpdateButton_Click(object sender, RoutedEventArgs e) =>
        UpdateApplyRequested?.Invoke();

    public void SetStartupRegistrationInProgress()
    {
        _startupOperationGeneration++;
        _startupOperationInProgress = true;
        if (!IsSettingsPageLoaded || StartAtLoginToggle is null || StartAtLoginStatusText is null)
        {
            return;
        }

        StartAtLoginToggle.IsEnabled = false;
        SetLiveText(StartAtLoginStatusText, "Updating Windows startup settings…");
    }

    public void SetStartupRegistration(StartupRegistrationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _startupOperationGeneration++;
        _startupOperationInProgress = false;
        _latestStartupRegistration = result;
        if (!IsSettingsPageLoaded
            || StartAtLoginToggle is null
            || OpenStartupSettingsButton is null
            || StartAtLoginStatusText is null)
        {
            return;
        }

        _isUpdatingStartupRegistration = true;
        try
        {
            StartAtLoginToggle.IsOn = result.IsEnabled;
        }
        finally
        {
            _isUpdatingStartupRegistration = false;
        }

        StartAtLoginToggle.IsEnabled = result.CanToggle;
        OpenStartupSettingsButton.Visibility = result.NeedsWindowsStartupSettings
            ? Visibility.Visible
            : Visibility.Collapsed;
        SetLiveText(
            StartAtLoginStatusText,
            result.Status switch
            {
                StartupRegistrationStatus.Enabled =>
                    "EnviousWispr starts when you sign in to Windows.",
                StartupRegistrationStatus.Disabled =>
                    "EnviousWispr starts only when you open it.",
                StartupRegistrationStatus.DisabledByUser =>
                    "Turned off in Windows Settings or Task Manager. Turn EnviousWispr on under Startup Apps in Windows Settings to start when you sign in.",
                StartupRegistrationStatus.DisabledByPolicy =>
                    "Turned off by a Windows policy on this PC.",
                StartupRegistrationStatus.EnabledByPolicy =>
                    "Turned on by a Windows policy on this PC.",
                _ => "Windows could not change the startup setting. Try again, or check Startup Apps in Windows Settings.",
            });
    }

    internal void StartAtLoginToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _isUpdatingStartupRegistration)
        {
            return;
        }

        StartupToggleRequested?.Invoke(StartAtLoginToggle.IsOn);
    }

    internal async void OpenStartupSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var opened = await Windows.System.Launcher.LaunchUriAsync(
                new Uri("ms-settings:startupapps"));
            if (!opened)
            {
                ShowMessage(
                    "Windows startup settings did not open",
                    "Open Windows Settings, then choose Apps > Startup.",
                    InfoBarSeverity.Warning);
            }
        }
        catch
        {
            ShowMessage(
                "Windows startup settings did not open",
                "Open Windows Settings, then choose Apps > Startup.",
                InfoBarSeverity.Warning);
        }
    }

    internal async void ImportProfileButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        await ImportProfileAsync(file.Path).ConfigureAwait(true);
    }

    /// <summary>Asks, keeps a copy of what is about to be replaced, then applies the profile. Ref: #651.</summary>
    private async Task ImportProfileAsync(string path)
    {
        var imported = await _session.Profiles.ImportAsync(path).ConfigureAwait(true);
        if (imported.Status != PortableProfileImportStatus.Imported || imported.Profile is not { } profile)
        {
            ShowMessage("Profile not imported", ImportFailureMessage(imported.Status), InfoBarSeverity.Error);
            return;
        }

        var question = ProfileImportCopy.Question(profile.UserData, _settings.UserData);
        if (!await ConfirmAsync(ProfileImportCopy.QuestionTitle, question, "Replace", "Cancel").ConfigureAwait(true))
        {
            return;
        }

        var copy = await ProfileImportBackups
            .WriteAsync(_session.Profiles, BuildExportablePortableProfile(), _dataDirectory, DateTimeOffset.UtcNow)
            .ConfigureAwait(true);
        if (copy is null)
        {
            ShowMessage("Profile not imported", ProfileImportCopy.NoCopy, InfoBarSeverity.Error);
            return;
        }

        var incomingDays = profile.Preferences.History.RetentionDays;
        var shorter = RetentionDays.Shortens(_settings.Preferences.History.RetentionDays, incomingDays);
        var accepted = shorter && await ConfirmShorterKeepTimeAsync(incomingDays).ConfigureAwait(true);
        var done = ProfileImportCopy.Done(ProfileImportBackups.DirectoryIn(_dataDirectory), keepTimeHeld: shorter && !accepted);

        if (await TrySaveAsync(current => current.Apply(profile, accepted), "Profile imported", done).ConfigureAwait(true))
        {
            if (profile.LearnMemory is { Count: > 0 } memoryEntries)
            {
                ImportLearnMemory?.Invoke(memoryEntries);
            }

            ApplySettingsToControls();
        }
    }

    private void UpdateDiagnosticsStatusText(bool storedSendCrashReports)
    {
        if (DiagnosticsStatusText is null)
        {
            return;
        }

        SetLiveText(
            DiagnosticsStatusText,
            storedSendCrashReports != _launchedCrashReports
                ? "Takes effect when EnviousWispr restarts"
                : "We never collect your audio, dictated or transcribed text, history, snippets, dictionary words, API keys, or any text on your screen.");
    }

    private void InitializePillPreview()
    {
        if (PillPreviewComboBox is null || PillReviewModeToggle is null)
        {
            return;
        }

        PillPreviewComboBox.ItemsSource = PillPreviewCatalog.Entries;
        PillPreviewComboBox.DisplayMemberPath = nameof(PillPreviewEntry.DisplayLabel);
        if (PillPreviewCatalog.Entries.Count > 0)
        {
            PillPreviewComboBox.SelectedIndex = 0;
        }

        PillReviewModeToggle.IsOn = false;
        PillPreviewHoldOpenToggle.IsOn = false;
        PillReviewControlsPanel.Visibility = Visibility.Collapsed;
        SetLiveText(PillPreviewStatusText, "Toggle Pill review mode on to inspect overlay pills.");
        SetLiveRegion(PillPreviewActionEventText, string.Empty, Visibility.Collapsed);
        PillPreviewExclusionsText.Text =
            "Windows exclusions: " +
            string.Join("; ", PillPreviewCatalog.ExcludedFromWindows.Select(item => $"{item.Title} ({item.Reason})"));

        _overlayWindow.PreviewActionPressed += OnOverlayPreviewActionPressed;
    }

    internal void PillReviewModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (PillReviewControlsPanel is null)
        {
            return;
        }

        if (!PillReviewModeToggle.IsOn)
        {
            _overlayWindow.DismissPreview();
            PillReviewControlsPanel.Visibility = Visibility.Collapsed;
            SetLiveRegion(PillPreviewActionEventText, string.Empty, Visibility.Collapsed);
            SetLiveText(PillPreviewStatusText, "Pill review mode is off.");
            return;
        }

        PillReviewControlsPanel.Visibility = Visibility.Visible;
        UpdateSelectedPreviewDescription();
    }

    internal void PillPreviewComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PillReviewModeToggle?.IsOn != true)
        {
            return;
        }

        SetLiveRegion(PillPreviewActionEventText, string.Empty, Visibility.Collapsed);
        UpdateSelectedPreviewDescription();
    }

    internal void PillPreviewPlayButton_Click(object sender, RoutedEventArgs e) =>
        PlaySelectedPreviewPill();

    internal void PillPreviewNextButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryCanUsePillPreview())
        {
            return;
        }

        var current = PillPreviewComboBox.SelectedItem as PillPreviewEntry ?? PillPreviewCatalog.Entries[0];
        var next = PillPreviewCatalog.NextAfter(current.Kind);
        PillPreviewComboBox.SelectedItem = next;
        PlaySelectedPreviewPill();
    }

    internal void PillPreviewDismissButton_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayWindow.IsActiveNonPreview)
        {
            SetLiveText(PillPreviewStatusText, "A live pill is active and was left untouched. Only preview pills can be dismissed here.");
            return;
        }

        SetLiveText(
            PillPreviewStatusText,
            _overlayWindow.DismissPreview()
                ? "Preview pill dismissed."
                : "No preview pill is currently open.");
    }

    internal void PillPreviewHoldOpenToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var holdOpen = PillPreviewHoldOpenToggle.IsOn;
        _overlayWindow.SetPreviewHoldOpen(holdOpen);
        SetLiveText(
            PillPreviewStatusText,
            holdOpen
                ? "Hold open enabled. Preview pills stay visible until dismissed."
                : "Hold open disabled. Preview pills use their normal auto-dismiss dwell.");
    }

    private bool TryCanUsePillPreview()
    {
        if (PillReviewModeToggle?.IsOn != true)
        {
            SetLiveText(PillPreviewStatusText, "Turn Pill review mode on first.");
            return false;
        }

        if (_currentOverlayState is DictationOverlayState.Recording or DictationOverlayState.Processing ||
            _overlayWindow.IsActiveNonPreview)
        {
            SetLiveText(PillPreviewStatusText, "Preview paused while a live dictation or active pill is on screen.");
            return false;
        }

        return true;
    }

    private void PlaySelectedPreviewPill()
    {
        if (!TryCanUsePillPreview())
        {
            return;
        }

        if (PillPreviewComboBox.SelectedItem is not PillPreviewEntry entry)
        {
            return;
        }

        SetLiveRegion(PillPreviewActionEventText, string.Empty, Visibility.Collapsed);
        _overlayWindow.ShowPreviewEntry(entry, PillPreviewHoldOpenToggle.IsOn);
        SetLiveText(
            PillPreviewStatusText,
            $"Showing {entry.DisplayLabel} ({entry.DwellDescription}). {entry.Summary}");
    }

    private void UpdateSelectedPreviewDescription()
    {
        if (PillPreviewComboBox.SelectedItem is not PillPreviewEntry entry)
        {
            return;
        }

        SetLiveText(
            PillPreviewStatusText,
            $"Ready: {entry.DisplayLabel} ({entry.DwellDescription}). {entry.Summary}");
    }

    private void OnOverlayPreviewActionPressed(string readout)
    {
        void Apply() => SetLiveRegion(PillPreviewActionEventText, readout, Visibility.Visible);
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(Apply);
            return;
        }

        Apply();
    }

    private static string ImportFailureMessage(PortableProfileImportStatus status) => status switch
    {
        PortableProfileImportStatus.NewerVersion => "This profile was created by a newer EnviousWispr version. The file was left untouched.",
        PortableProfileImportStatus.Invalid => "This is not a valid EnviousWispr portable profile. The file and current settings were left untouched.",
        _ => "Windows could not read this profile. The file and current settings were left untouched.",
    };
}
