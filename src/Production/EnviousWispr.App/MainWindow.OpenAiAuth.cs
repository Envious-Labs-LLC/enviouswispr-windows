using System.ComponentModel;
using System.Diagnostics;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    private OpenAiAuthMode _openAiAuthMode = OpenAiAuthMode.ChatGptPlan;
    private bool _chatGptPlanNoticeAcknowledged;
    private bool _chatGptPrivacyExpanded = true;
    private bool _isUpdatingOpenAiAuthCards;

    public Func<(ChatGptSessionSnapshot Snapshot, ChatGptSignInUiPhase Phase, bool StorageUnreadable)>? QueryChatGptAuthState { get; set; }

    public Func<bool, Task>? ChatGptSignInRequested { get; set; }

    public Action? ChatGptOpenBrowserAgainRequested { get; set; }

    public Action? ChatGptCancelSignInRequested { get; set; }

    public Func<Task>? ChatGptSignOutRequested { get; set; }

    public Func<Task>? ChatGptRetryPlanRequested { get; set; }

    public Func<Task>? ChatGptDismissRevocationNoticeRequested { get; set; }

    internal void NotifyChatGptAuthStateChanged()
    {
        if (_session.Closing || _shuttingDownProductWindows)
        {
            return;
        }

        UpdateOpenAiAuthModeUi();
        UpdateActivePolishProviderDisplay();
        UpdateHistoryPolishState();
        if (IsSettingsPageLoaded &&
            PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) == PolishProvider.OpenAI &&
            _openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            _ = RefreshPolishModelChoicesAsync(PolishProvider.OpenAI, chooseDefault: true);
        }
    }

    private (ChatGptSessionSnapshot Snapshot, ChatGptSignInUiPhase Phase, bool StorageUnreadable) GetChatGptAuthState() =>
        QueryChatGptAuthState is { } query
            ? query()
            : (ChatGptSessionSnapshot.Empty, new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle), false);

    private bool IsChatGptPlanReadyForModelListing()
    {
        var (snapshot, _, storageUnreadable) = GetChatGptAuthState();
        return ChatGptSignInPresentation.IsPlanReady(snapshot, storageUnreadable);
    }

    internal void UpdateOpenAiAuthModeUi()
    {
        if (!IsSettingsPageLoaded)
        {
            return;
        }

        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var isOpenAi = provider == PolishProvider.OpenAI;
        var isPlanMode = isOpenAi && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan;

        if (OpenAiAuthModeCard is not null)
        {
            OpenAiAuthModeCard.Visibility = isOpenAi ? Visibility.Visible : Visibility.Collapsed;
        }

        if (OpenAiChatGptPlanAuthCard is not null && OpenAiApiKeyAuthCard is not null)
        {
            _isUpdatingOpenAiAuthCards = true;
            try
            {
                OpenAiChatGptPlanAuthCard.IsChecked = _openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
                OpenAiApiKeyAuthCard.IsChecked = _openAiAuthMode == OpenAiAuthMode.ApiKey;
            }
            finally
            {
                _isUpdatingOpenAiAuthCards = false;
            }
        }

        if (ChatGptPlanPanel is not null)
        {
            ChatGptPlanPanel.Visibility = isPlanMode ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ChatGptPlanDivider is not null)
        {
            ChatGptPlanDivider.Visibility = isPlanMode ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!isPlanMode)
        {
            return;
        }

        var (snapshot, phase, storageUnreadable) = GetChatGptAuthState();
        var model = ChatGptSignInPresentation.DescribePanel(
            snapshot,
            phase,
            storageUnreadable,
            _chatGptPlanNoticeAcknowledged);

        if (ChatGptStatusBadge is not null &&
            Application.Current.Resources[model.StatusChipStyleKey] is Style chipStyle)
        {
            ChatGptStatusBadge.Style = chipStyle;
        }

        if (ChatGptStatusBadgeText is not null)
        {
            ChatGptStatusBadgeText.Text = model.StatusBadgeText;
            if (Application.Current.Resources[model.StatusChipTextStyleKey] is Style textStyle)
            {
                ChatGptStatusBadgeText.Style = textStyle;
            }
        }

        if (ChatGptPrimaryTitleText is not null)
        {
            ChatGptPrimaryTitleText.Text = model.PrimaryTitle;
        }

        if (ChatGptSubtitleText is not null)
        {
            ChatGptSubtitleText.Text = model.SubtitleText;
        }

        SetControlVisibility(ChatGptContinueButton, model.ShowContinueButton);
        SetControlVisibility(ChatGptSignInAgainButton, model.ShowSignInAgainButton);
        SetControlVisibility(ChatGptOpenBrowserButton, model.ShowOpenBrowserButton);
        SetControlVisibility(ChatGptRetryButton, model.ShowRetryButton);
        if (ChatGptRetryButton is not null)
        {
            ChatGptRetryButton.Content = snapshot.Block is ChatGptPlanBlock.LimitReached or ChatGptPlanBlock.PlanUseDisabled &&
                phase.Kind == ChatGptSignInPhaseKind.Idle
                    ? "Try plan again"
                    : "Try again";
        }

        SetControlVisibility(ChatGptTurnOnPlanUseButton, model.ShowTurnOnPlanUseButton);
        SetControlVisibility(ChatGptUseLocalPolishButton, model.ShowUseLocalPolishButton);
        SetControlVisibility(ChatGptUseAnotherAccountButton, model.ShowUseAnotherAccountButton);
        SetControlVisibility(ChatGptManageUsageButton, model.ShowManageUsageButton);
        SetControlVisibility(ChatGptCancelSignInButton, model.ShowCancelSignInButton);
        SetControlVisibility(ChatGptSignOutButton, model.ShowSignOutButton);

        if (ChatGptFirstUseBanner is not null)
        {
            ChatGptFirstUseBanner.Visibility = model.ShowFirstUseBanner ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ChatGptFirstUseTitleText is not null)
        {
            ChatGptFirstUseTitleText.Text = model.FirstUseTitleText;
        }

        if (ChatGptFirstUseBodyText is not null)
        {
            ChatGptFirstUseBodyText.Text = model.FirstUseBodyText;
        }

        if (ChatGptRevocationNoticeBanner is not null)
        {
            ChatGptRevocationNoticeBanner.Visibility = model.ShowRevocationUnconfirmedNotice
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (ChatGptRevocationNoticeText is not null)
        {
            ChatGptRevocationNoticeText.Text = model.RevocationNoticeText;
        }

        if (ChatGptPrivacyPanel is not null)
        {
            ChatGptPrivacyPanel.Visibility = model.ShowPrivacyBlock ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ChatGptPrivacyLineText is not null)
        {
            ChatGptPrivacyLineText.Text = model.PrivacyLineText;
        }

        var showPrivacyDetails = model.ShowPrivacyBlock && _chatGptPrivacyExpanded;
        if (ChatGptPrivacyDetailsText is not null)
        {
            ChatGptPrivacyDetailsText.Text = model.PrivacyDetailsText;
            ChatGptPrivacyDetailsText.Visibility = showPrivacyDetails
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (ChatGptPrivacyDetailsButton is not null)
        {
            ChatGptPrivacyDetailsButton.Content = "Privacy details";
            ChatGptPrivacyDetailsButton.Visibility = model.ShowPrivacyBlock && !_chatGptPrivacyExpanded
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (ChatGptPrivacyHideButton is not null)
        {
            ChatGptPrivacyHideButton.Visibility = showPrivacyDetails
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    internal async void OpenAiAuthModeCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _isUpdatingOpenAiAuthCards || _settings is null)
        {
            return;
        }

        if (sender is not RadioButton radio || radio.Tag is not string tag)
        {
            return;
        }

        var nextMode = string.Equals(tag, "api-key", StringComparison.Ordinal)
            ? OpenAiAuthMode.ApiKey
            : OpenAiAuthMode.ChatGptPlan;
        if (_openAiAuthMode == nextMode)
        {
            return;
        }

        _openAiAuthMode = nextMode;
        if (nextMode == OpenAiAuthMode.ChatGptPlan)
        {
            _cloudKeyRejectedProvider = null;
            _cloudUnavailableModel = null;
            if (string.IsNullOrWhiteSpace(_selectedPolishModelId) ||
                string.Equals(_selectedPolishModelId, "gpt-4o-mini", StringComparison.OrdinalIgnoreCase))
            {
                _selectedPolishModelId = _polishModelSetByApp = ChatGptPlanModels.PreferredModelId;
            }
        }
        else if (string.Equals(_selectedPolishModelId, ChatGptPlanModels.PreferredModelId, StringComparison.OrdinalIgnoreCase))
        {
            _selectedPolishModelId = _polishModelSetByApp = CloudPolishOptions.DefaultModel(PolishProvider.OpenAI);
        }

        UpdateOpenAiAuthModeUi();
        UpdateActivePolishProviderDisplay();
        UpdateFasterPolishUi();
        RefreshApiKeyStatus();
        UpdateHistoryPolishState();
        await RefreshPolishModelChoicesAsync(PolishProvider.OpenAI, chooseDefault: true).ConfigureAwait(true);
        _ = TriggerAutoSaveAsync();
    }

    internal void ShowChatGptSignOutStorageError()
    {
        ShowMessage(
            "Could not remove ChatGPT sign-in",
            "Could not remove the saved ChatGPT sign-in. Try again.",
            InfoBarSeverity.Error);
    }

    internal async void ChatGptContinueButton_Click(object sender, RoutedEventArgs e)
    {
        if (ChatGptSignInRequested is { } signIn)
        {
            try
            {
                await signIn(false).ConfigureAwait(true);
            }
            catch (ChatGptSessionStorageException)
            {
                ShowChatGptSignOutStorageError();
            }
        }
    }

    internal async void ChatGptUseAnotherAccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (ChatGptSignInRequested is { } signIn)
        {
            try
            {
                await signIn(true).ConfigureAwait(true);
            }
            catch (ChatGptSessionStorageException)
            {
                ShowChatGptSignOutStorageError();
            }
        }
    }

    internal void ChatGptOpenBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        ChatGptOpenBrowserAgainRequested?.Invoke();
    }

    internal void ChatGptCancelSignInButton_Click(object sender, RoutedEventArgs e)
    {
        ChatGptCancelSignInRequested?.Invoke();
    }

    internal async void ChatGptRetryButton_Click(object sender, RoutedEventArgs e)
    {
        var (snapshot, phase, _) = GetChatGptAuthState();
        if (snapshot.Block is ChatGptPlanBlock.LimitReached or ChatGptPlanBlock.PlanUseDisabled &&
            phase.Kind == ChatGptSignInPhaseKind.Idle &&
            ChatGptRetryPlanRequested is { } retryPlan)
        {
            await retryPlan().ConfigureAwait(true);
            return;
        }

        if (ChatGptSignInRequested is { } signIn)
        {
            try
            {
                await signIn(false).ConfigureAwait(true);
            }
            catch (ChatGptSessionStorageException)
            {
                ShowChatGptSignOutStorageError();
            }
        }
    }

    internal async void ChatGptSignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (ChatGptSignOutRequested is { } signOut)
        {
            try
            {
                await signOut().ConfigureAwait(true);
            }
            catch (ChatGptSessionStorageException)
            {
                ShowChatGptSignOutStorageError();
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler")]
    internal void ChatGptManageUsageButton_Click(object sender, RoutedEventArgs e)
    {
        LaunchBrowserUri(ChatGptSignInPresentation.ManageUsageUrl);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML event handler")]
    internal void ChatGptOpenSettingsLinkButton_Click(object sender, RoutedEventArgs e)
    {
        LaunchBrowserUri(ChatGptSignInPresentation.ChatGptSecuritySettingsUrl);
    }

    internal async void ChatGptDismissRevocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (ChatGptDismissRevocationNoticeRequested is { } dismiss)
        {
            await dismiss().ConfigureAwait(true);
        }
    }

    internal async void ChatGptUseLocalPolishButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplySelectedPolishProviderCardAsync(
            PolishProviderIndex(PolishProvider.EgOne),
            PolishProvider.EgOne).ConfigureAwait(true);
    }

    internal async void ChatGptGotItButton_Click(object sender, RoutedEventArgs e)
    {
        _chatGptPlanNoticeAcknowledged = true;
        UpdateOpenAiAuthModeUi();
        if (_session.Closing)
        {
            return;
        }

        await _session.Settings.SaveAsync(current => current with
        {
            ChatGptPlanNoticeAcknowledged = true,
        }).ConfigureAwait(true);
    }

    internal void ChatGptPrivacyDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        _chatGptPrivacyExpanded = true;
        UpdateOpenAiAuthModeUi();
    }

    internal void ChatGptPrivacyHideButton_Click(object sender, RoutedEventArgs e)
    {
        _chatGptPrivacyExpanded = false;
        UpdateOpenAiAuthModeUi();
    }

    private static void SetControlVisibility(UIElement? element, bool visible)
    {
        if (element is not null)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void LaunchBrowserUri(string uri)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo(uri)
            {
                UseShellExecute = true,
            });
            process?.Dispose();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
        }
    }
}
