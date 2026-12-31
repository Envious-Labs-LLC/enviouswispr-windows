using EnviousWispr.Core.Feedback;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Controls;

public sealed partial class FeedbackPopoverView : UserControl, IDisposable
{
    public const string GitHubIssuesUrl = "https://github.com/Envious-Labs-LLC/enviouswispr-windows/issues";

    private readonly FeedbackDraftStore? _draftStore;
    private readonly Func<FeedbackDiagnosticsSnapshot> _buildDiagnosticsSnapshot;
    private readonly Func<FeedbackSubmission, CancellationToken, Task<FeedbackSendResult>> _submitFeedback;
    private readonly Func<CancellationToken, Task<bool>>? _checkUndeliverableFeedback;
    private readonly FeedbackDiagnosticsSnapshot _diagnosticsSnapshot;

    private CancellationTokenSource? _submitCts;
    private DispatcherTimer? _autoCloseTimer;
    private FeedbackKind _selectedKind = FeedbackKind.Bug;
    private bool _isSubmitting;
    private bool _isRestoringDraft;
    private bool _disposed;
    private readonly FeedbackHelpOffer _helpOffer = new();
    private FeedbackSubmission? _waitingOnHelp;
    private Uri? _helpArticle;

    public FeedbackPopoverView(
        FeedbackDraftStore? draftStore,
        Func<FeedbackDiagnosticsSnapshot> buildDiagnosticsSnapshot,
        Func<FeedbackSubmission, CancellationToken, Task<FeedbackSendResult>> submitFeedback,
        bool defaultIncludeDiagnostics = true,
        Func<CancellationToken, Task<bool>>? checkUndeliverableFeedback = null)
    {
        ArgumentNullException.ThrowIfNull(buildDiagnosticsSnapshot);
        ArgumentNullException.ThrowIfNull(submitFeedback);

        _draftStore = draftStore;
        _buildDiagnosticsSnapshot = buildDiagnosticsSnapshot;
        _submitFeedback = submitFeedback;
        _checkUndeliverableFeedback = checkUndeliverableFeedback;

        InitializeComponent();

        _diagnosticsSnapshot = _buildDiagnosticsSnapshot();
        RestoreDraft(defaultIncludeDiagnostics);
        UpdateCategoryVisuals(announceSelection: false);
        UpdateDiagnosticsPreview();
        UpdateCharacterCount();
        UpdateValidationAndSubmitState();
        Loaded += FeedbackPopoverView_Loaded;
    }

    public event Action? CloseRequested;

    public void FocusInitialInput()
    {
        MessageTextBox?.Focus(FocusState.Programmatic);
    }

    private async void FeedbackPopoverView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_checkUndeliverableFeedback is null || _disposed)
        {
            return;
        }

        try
        {
            var hasUndeliverable = await _checkUndeliverableFeedback(CancellationToken.None).ConfigureAwait(true);
            if (!_disposed &&
                hasUndeliverable &&
                !_isSubmitting &&
                FeedbackStatusBorder.Visibility != Visibility.Visible)
            {
                ShowStatusBanner(
                    Loc.T("Some previously saved feedback could not be sent and remains on this PC."),
                    isProgress: false,
                    backgroundKey: "BrandWarningSoftBrush",
                    borderKey: "BrandWarningBrush");
            }
        }
        catch
        {
            // Best-effort status check.
        }
    }

    private void RestoreDraft(bool defaultIncludeDiagnostics)
    {
        _isRestoringDraft = true;
        try
        {
            IncludeDiagnosticsToggle.IsOn = defaultIncludeDiagnostics;
            var draft = _draftStore?.Load();
            if (draft is null)
            {
                return;
            }

            _selectedKind = draft.Kind;
            MessageTextBox.Text = draft.Message;
            EmailTextBox.Text = draft.ContactEmail ?? string.Empty;
            // A saved draft can turn diagnostics off, never on against the privacy setting (#659).
            IncludeDiagnosticsToggle.IsOn = defaultIncludeDiagnostics && draft.IncludeDiagnostics;
        }
        catch
        {
            // Draft loading is best-effort; fallback cleanly to empty draft.
        }
        finally
        {
            _isRestoringDraft = false;
        }
    }

    private void PersistDraft()
    {
        if (_isRestoringDraft || _isSubmitting || _draftStore is null)
        {
            return;
        }

        try
        {
            _draftStore.Save(new FeedbackDraft(
                Kind: _selectedKind,
                Message: MessageTextBox.Text ?? string.Empty,
                ContactEmail: string.IsNullOrWhiteSpace(EmailTextBox.Text) ? null : EmailTextBox.Text,
                IncludeDiagnostics: IncludeDiagnosticsToggle.IsOn));
        }
        catch
        {
            // Draft persistence is best-effort while typing.
        }
    }

    private void CategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSubmitting)
        {
            return;
        }

        _selectedKind = ReferenceEquals(sender, FeatureCategoryButton)
            ? FeedbackKind.Feature
            : ReferenceEquals(sender, GeneralCategoryButton)
                ? FeedbackKind.General
                : FeedbackKind.Bug;

        UpdateCategoryVisuals(announceSelection: true);
        PersistDraft();
    }

    private void UpdateCategoryVisuals(bool announceSelection)
    {
        var activeStyle = ResolveStyle("BrandSegmentedActiveButtonStyle");
        var normalStyle = ResolveStyle("BrandSegmentedButtonStyle");
        SetCategoryButtonState(BugCategoryButton, _selectedKind == FeedbackKind.Bug, activeStyle, normalStyle);
        SetCategoryButtonState(FeatureCategoryButton, _selectedKind == FeedbackKind.Feature, activeStyle, normalStyle);
        SetCategoryButtonState(GeneralCategoryButton, _selectedKind == FeedbackKind.General, activeStyle, normalStyle);

        if (announceSelection)
        {
            var selectedButton = _selectedKind switch
            {
                FeedbackKind.Feature => FeatureCategoryButton,
                FeedbackKind.General => GeneralCategoryButton,
                _ => BugCategoryButton,
            };
            FrameworkElementAutomationPeer.FromElement(selectedButton)
                ?.RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);
        }
    }

    private static void SetCategoryButtonState(
        Button button,
        bool isSelected,
        Style? activeStyle,
        Style? normalStyle)
    {
        button.Style = isSelected ? activeStyle : normalStyle;
        AutomationProperties.SetItemStatus(button, isSelected ? Loc.T("Selected") : string.Empty);
    }

    private void MessageTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateCharacterCount();
        UpdateValidationAndSubmitState();
        PersistDraft();
    }

    private void EmailTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateValidationAndSubmitState();
        PersistDraft();
    }

    private void IncludeDiagnosticsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (DiagnosticsPreviewTextBlock is null)
        {
            return;
        }

        UpdateDiagnosticsPreview();
        PersistDraft();
    }

    private void UpdateDiagnosticsPreview()
    {
        if (IncludeDiagnosticsToggle.IsOn)
        {
            DiagnosticsPreviewTextBlock.Text = _diagnosticsSnapshot.FormatPreviewText();
            DiagnosticsPreviewExpander.IsEnabled = true;
            return;
        }

        DiagnosticsPreviewExpander.IsExpanded = false;
        DiagnosticsPreviewExpander.IsEnabled = false;
        DiagnosticsPreviewTextBlock.Text =
            Loc.T("Diagnostics are disabled for this report. Only your category, message, optional email, and app version will be included.");
    }

    private void UpdateCharacterCount()
    {
        var length = MessageTextBox.Text?.Length ?? 0;
        CharacterCountText.Text = $"{length} / {FeedbackSubmission.MaxMessageLength}";
    }

    private void UpdateValidationAndSubmitState()
    {
        var emailValid = FeedbackSubmission.IsValidOptionalEmail(EmailTextBox.Text, out var emailError);
        var showEmailError = !emailValid && !string.IsNullOrWhiteSpace(emailError);

        // Said when it appears or changes, not at every letter typed.
        MainWindow.SetLiveRegion(
            EmailValidationText,
            showEmailError ? EmailErrorText() : string.Empty,
            showEmailError ? Visibility.Visible : Visibility.Collapsed);

        var messageTrimmedLength = MessageTextBox.Text?.Trim().Length ?? 0;
        var messageValid = messageTrimmedLength > 0 && messageTrimmedLength <= FeedbackSubmission.MaxMessageLength;
        SendFeedbackButton.IsEnabled = !_isSubmitting && messageValid && emailValid;
    }

    // Core's sentence is also the text of an exception, so it stays English there. These are the same two cases.
    private string EmailErrorText() => EmailTextBox.Text.Trim().Length > FeedbackSubmission.MaxContactEmailLength
        ? Loc.Format("Email must be {0} characters or fewer.", FeedbackSubmission.MaxContactEmailLength)
        : Loc.T("Enter a valid email address.");

    private async void SendFeedbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSubmitting || _disposed)
        {
            return;
        }

        if (!FeedbackSubmission.TryCreate(
                _selectedKind,
                MessageTextBox.Text,
                EmailTextBox.Text,
                IncludeDiagnosticsToggle.IsOn,
                IncludeDiagnosticsToggle.IsOn ? _diagnosticsSnapshot : null,
                out var submission,
                out var validationError) ||
            submission is null)
        {
            ShowStatusBanner(
                validationError ?? Loc.T("Please check your feedback message and try again."),
                isProgress: false,
                backgroundKey: "BrandErrorSoftBrush",
                borderKey: "BrandErrorBrush");
            UpdateValidationAndSubmitState();
            return;
        }

        SetLiveText(NotSentText, string.Empty);
        if (_helpOffer.Next(submission.Message) is { } help)
        {
            ShowHelp(help, submission);
            return;
        }

        await SubmitCoreAsync(submission).ConfigureAwait(true);
    }

    /// <summary>Shows one help answer in place of the form. Nothing is sent until the person says so.</summary>
    private void ShowHelp(FeedbackHelpArticle help, FeedbackSubmission submission)
    {
        _waitingOnHelp = submission;
        _helpArticle = help.Link;
        HelpTitleText.Text = help.Title;
        HelpAnswerText.Text = help.Answer;
        HelpArticleLink.Visibility = help.Link is null ? Visibility.Collapsed : Visibility.Visible;
        SetHelpShown(true);
        SetLiveText(HelpHeaderText, Loc.T("We found an article that might help"));
        // Not "Send my message": a second press of Enter, meant for "Send feedback", would send the message unread.
        EditMessageButton.Focus(FocusState.Programmatic);
    }

    private void SetHelpShown(bool shown)
    {
        FormPanel.Visibility = FormFooter.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
        HelpPanel.Visibility = HelpFooter.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        ContentScroller.ChangeView(null, 0, null, disableAnimation: true);
        UpdateLayout();
    }

    private async void SendMyMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed || _waitingOnHelp is not { } submission)
        {
            return;
        }

        _waitingOnHelp = null;
        SetHelpShown(false);
        await SubmitCoreAsync(submission).ConfigureAwait(true);
    }

    private void EditMessageButton_Click(object sender, RoutedEventArgs e)
    {
        _waitingOnHelp = null;
        SetHelpShown(false);
        FocusInitialInput();
        // Beside the buttons, not under the form: nothing has to scroll, so the message box stays in sight.
        SetLiveText(NotSentText, Loc.T("Not sent yet."));
    }

    private void HelpArticleLink_Click(object sender, RoutedEventArgs e)
    {
        if (_helpArticle is { } article)
        {
            _ = DesktopWebLink.OpenAsync(article);
        }
    }

    private async Task SubmitCoreAsync(FeedbackSubmission submission)
    {
        _isSubmitting = true;
        SetInputsEnabled(false);
        UpdateValidationAndSubmitState();
        ShowStatusBanner(
            Loc.T("Sending feedback..."),
            isProgress: true,
            backgroundKey: "BrandAccentLightBrush",
            borderKey: "BrandDividerBrush");

        _submitCts?.Cancel();
        _submitCts?.Dispose();
        _submitCts = new CancellationTokenSource();

        try
        {
            var result = await _submitFeedback(submission, _submitCts.Token).ConfigureAwait(true);
            if (!_disposed)
            {
                HandleSubmitResult(result);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
            {
                ShowStatusBanner(
                    Loc.T("Sending cancelled. Your draft is still saved."),
                    isProgress: false,
                    backgroundKey: "BrandWarningSoftBrush",
                    borderKey: "BrandWarningBrush");
            }
        }
        catch
        {
            if (!_disposed)
            {
                ShowStatusBanner(
                    Loc.T("Could not send feedback right now. Your draft is still saved."),
                    isProgress: false,
                    backgroundKey: "BrandErrorSoftBrush",
                    borderKey: "BrandErrorBrush");
            }
        }
        finally
        {
            _isSubmitting = false;
            if (!_disposed)
            {
                SetInputsEnabled(true);
                UpdateValidationAndSubmitState();
            }
        }
    }

    private void HandleSubmitResult(FeedbackSendResult result)
    {
        switch (result.Outcome)
        {
            case FeedbackSendOutcome.Sent:
                ClearFormAfterAccepted();
                ShowStatusBanner(
                    Loc.T("Feedback sent. Thank you!"),
                    isProgress: false,
                    backgroundKey: "BrandSuccessSoftBrush",
                    borderKey: "BrandSuccessBrush");
                ScheduleAutoClose();
                break;

            case FeedbackSendOutcome.QueuedOffline:
                ClearFormAfterAccepted();
                ShowStatusBanner(
                    Loc.T("Saved offline and will send automatically once connected."),
                    isProgress: false,
                    backgroundKey: "BrandAccentLightBrush",
                    borderKey: "BrandAccentBrush");
                ScheduleAutoClose();
                break;

            case FeedbackSendOutcome.Unavailable:
                ShowStatusBanner(
                    Loc.T("Feedback delivery isn't configured right now. You can open GitHub Issues below to share this report."),
                    isProgress: false,
                    backgroundKey: "BrandWarningSoftBrush",
                    borderKey: "BrandWarningBrush");
                break;

            case FeedbackSendOutcome.OutboxFull:
                ShowStatusBanner(
                    Loc.T("Too many feedback reports are waiting offline. Please try again later or open GitHub Issues below."),
                    isProgress: false,
                    backgroundKey: "BrandErrorSoftBrush",
                    borderKey: "BrandErrorBrush");
                break;

            case FeedbackSendOutcome.Rejected:
            default:
                ShowStatusBanner(
                    Loc.T("Feedback couldn't be accepted right now. Your draft is still here, or you can open GitHub Issues below."),
                    isProgress: false,
                    backgroundKey: "BrandErrorSoftBrush",
                    borderKey: "BrandErrorBrush");
                break;
        }
    }

    private void ScheduleAutoClose()
    {
        _autoCloseTimer?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_disposed)
            {
                CloseRequested?.Invoke();
            }
        };
        _autoCloseTimer = timer;
        timer.Start();
    }

    private void ClearFormAfterAccepted()
    {
        _isRestoringDraft = true;
        try
        {
            MessageTextBox.Text = string.Empty;
            EmailTextBox.Text = string.Empty;
            UpdateCharacterCount();
        }
        finally
        {
            _isRestoringDraft = false;
        }
    }

    private void SetInputsEnabled(bool enabled)
    {
        BugCategoryButton.IsEnabled = enabled;
        FeatureCategoryButton.IsEnabled = enabled;
        GeneralCategoryButton.IsEnabled = enabled;
        MessageTextBox.IsEnabled = enabled;
        EmailTextBox.IsEnabled = enabled;
        IncludeDiagnosticsToggle.IsEnabled = enabled;
    }

    private void ShowStatusBanner(
        string message,
        bool isProgress,
        string backgroundKey,
        string borderKey)
    {
        FeedbackStatusBorder.Visibility = Visibility.Visible;
        FeedbackStatusBorder.Background = ResolveBrush(backgroundKey);
        FeedbackStatusBorder.BorderBrush = ResolveBrush(borderKey);
        SubmittingProgressRing.IsActive = isProgress;
        SubmittingProgressRing.Visibility = isProgress ? Visibility.Visible : Visibility.Collapsed;
        SetLiveText(FeedbackStatusText, message);
        // The status and the link some messages point to sit under the form, out of sight until scrolled to. The link
        // is the lower of the two, so bringing it into view shows both. Lay them out first, or there is nothing to scroll to.
        UpdateLayout();
        GitHubIssuesLink.StartBringIntoView();
    }

    private static void SetLiveText(TextBlock target, string text)
    {
        target.Text = text;
        // A region that was hidden until now has no peer yet, and nothing is announced without one.
        (FrameworkElementAutomationPeer.FromElement(target) ?? FrameworkElementAutomationPeer.CreatePeerForElement(target))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        CancelAndDisposeSubmitCts();
        CloseRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Loaded -= FeedbackPopoverView_Loaded;
        _autoCloseTimer?.Stop();
        _autoCloseTimer = null;
        CancelAndDisposeSubmitCts();
    }

    private void CancelAndDisposeSubmitCts()
    {
        var cts = _submitCts;
        _submitCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private void GitHubIssuesLink_Click(object sender, RoutedEventArgs e) =>
        _ = DesktopWebLink.OpenAsync(new Uri(GitHubIssuesUrl));

    private Style? ResolveStyle(string key) =>
        ResolveThemeResource<Style>(key);

    private Brush? ResolveBrush(string key) =>
        ResolveThemeResource<Brush>(key);

    private T? ResolveThemeResource<T>(string key) where T : class =>
        ThemeResourceLookup.Resolve<T>(this, key);
}
