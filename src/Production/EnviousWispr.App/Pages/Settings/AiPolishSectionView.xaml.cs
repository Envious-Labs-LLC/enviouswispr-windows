using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>Lazy modular section control for <see cref="SettingsPageView"/>.</summary>
public sealed partial class AiPolishSectionView : UserControl
{
    public AiPolishSectionView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
    }

    internal MainWindow Host { get; }

    // The rows this page shares with meeting summaries keep the names they have here.
    internal PasswordBox ApiKeyPasswordBox => KeyView.ApiKeyPasswordBox;
    internal Grid ApiKeyPasswordBoxRow => KeyView.ApiKeyPasswordBoxRow;
    internal StackPanel ApiKeyButtonPanel => KeyView.ApiKeyButtonPanel;
    internal Button SaveApiKeyButton => KeyView.SaveApiKeyButton;
    internal Button RemoveApiKeyButton => KeyView.RemoveApiKeyButton;
    internal TextBlock ApiKeyStatusText => KeyView.ApiKeyStatusText;

    internal Grid PolishModelPickerRow => ModelView.PolishModelPickerRow;
    internal ComboBox PolishModelPicker => ModelView.PolishModelPicker;
    internal Grid CloudModelsKeyRequiredRow => ModelView.CloudModelsKeyRequiredRow;
    internal TextBlock CloudModelsKeyRequiredText => ModelView.CloudModelsKeyRequiredText;
    internal Grid CloudModelsNotLoadedRow => ModelView.CloudModelsNotLoadedRow;
    internal TextBlock CloudModelsNotLoadedText => ModelView.CloudModelsNotLoadedText;
    internal Grid RefreshPolishModelsButtonRow => ModelView.RefreshPolishModelsButtonRow;
    internal Button RefreshPolishModelsButton => ModelView.RefreshPolishModelsButton;

    internal Grid OllamaModelsRow => OllamaPanel.OllamaModelsRow;
    internal TextBlock OllamaServerStatusBadgeText => OllamaPanel.OllamaServerStatusBadgeText;
    internal TextBlock OllamaSetupText => OllamaPanel.OllamaSetupText;
    internal Button OllamaSetupActionButton => OllamaPanel.OllamaSetupActionButton;
    internal TextBlock OllamaNoticeText => OllamaPanel.OllamaNoticeText;
    internal TextBlock OllamaCaveatText => OllamaPanel.OllamaCaveatText;
    internal TextBox OllamaModelSearchBox => OllamaPanel.OllamaModelSearchBox;
    internal ItemsControl OllamaModelList => OllamaPanel.OllamaModelList;

    private void ActivePolishProviderSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => Host.ActivePolishProviderSummaryCard_PointerCaptureLost(sender, e);

    private void ActivePolishProviderSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e) => Host.ActivePolishProviderSummaryCard_PointerEntered(sender, e);

    private void ActivePolishProviderSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e) => Host.ActivePolishProviderSummaryCard_PointerExited(sender, e);

    private void ActivePolishProviderSummaryCard_Tapped(object sender, TappedRoutedEventArgs e) => Host.ActivePolishProviderSummaryCard_Tapped(sender, e);

    private void CancelEgOneDownloadButton_Click(object sender, RoutedEventArgs e) => Host.CancelEgOneDownloadButton_Click(sender, e);

    private void ChangePolishProviderButton_Click(object sender, RoutedEventArgs e) => Host.ChangePolishProviderButton_Click(sender, e);

    private void ChatGptCancelSignInButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptCancelSignInButton_Click(sender, e);

    private void ChatGptContinueButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptContinueButton_Click(sender, e);

    private void ChatGptDismissRevocationButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptDismissRevocationButton_Click(sender, e);

    private void ChatGptGotItButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptGotItButton_Click(sender, e);

    private void ChatGptManageUsageButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptManageUsageButton_Click(sender, e);

    private void ChatGptOpenBrowserButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptOpenBrowserButton_Click(sender, e);

    private void ChatGptOpenSettingsLinkButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptOpenSettingsLinkButton_Click(sender, e);

    private void ChatGptPrivacyDetailsButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptPrivacyDetailsButton_Click(sender, e);

    private void ChatGptRetryButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptRetryButton_Click(sender, e);

    private void ChatGptSignOutButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptSignOutButton_Click(sender, e);

    private void ChatGptUseAnotherAccountButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptUseAnotherAccountButton_Click(sender, e);

    private void ChatGptUseLocalPolishButton_Click(object sender, RoutedEventArgs e) => Host.ChatGptUseLocalPolishButton_Click(sender, e);

    private void EgOneCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Host.EgOneCardsGrid_SizeChanged(sender, e);

    private void EgOneChooseProviderButton_Click(object sender, RoutedEventArgs e) => Host.EgOneChooseProviderButton_Click(sender, e);

    private void EgOneDownloadButton_Click(object sender, RoutedEventArgs e) => Host.EgOneDownloadButton_Click(sender, e);

    private void EgOneMemoryPanel_SizeChanged(object sender, SizeChangedEventArgs e) => Host.EgOneMemoryPanel_SizeChanged(sender, e);

    private void EgOneRefreshMenuItem_Click(object sender, RoutedEventArgs e) => Host.EgOneRefreshMenuItem_Click(sender, e);

    private void EgOneRemoveButton_Click(object sender, RoutedEventArgs e) => Host.EgOneRemoveButton_Click(sender, e);

    private void EgOneSizeCard_Checked(object sender, RoutedEventArgs e) => Host.EgOneSizeCard_Checked(sender, e);

    private void EgOneUnloadPolicyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Host.EgOneUnloadPolicyComboBox_SelectionChanged(sender, e);

    private void EnableAiPolishToggle_Toggled(object sender, RoutedEventArgs e) => Host.EnableAiPolishToggle_Toggled(sender, e);

    private void OllamaCheckAgainButton_Click(object sender, RoutedEventArgs e) => Host.OllamaCheckAgainButton_Click(sender, e);

    private void OllamaModelAction_Click(object sender, RoutedEventArgs e) => Host.OllamaModelAction_Click(sender, e);

    private void OllamaModelSearchBox_TextChanged(object sender, TextChangedEventArgs e) => Host.OllamaModelSearchBox_TextChanged(sender, e);

    private void OllamaSetupActionButton_Click(object sender, RoutedEventArgs e) => Host.OllamaSetupActionButton_Click(sender, e);

    private void OpenAiAuthModeCard_Checked(object sender, RoutedEventArgs e) => Host.OpenAiAuthModeCard_Checked(sender, e);

    private void PolishModelPicker_DropDownOpened(object? sender, object e) => Host.PolishModelPicker_DropDownOpened(sender, e);

    private void OllamaEndpointTextBox_LostFocus(object sender, RoutedEventArgs e) => Host.OllamaEndpointTextBox_LostFocus(sender, e);

    private void PolishModelPicker_SelectionChanged(object sender, SelectionChangedEventArgs e) => Host.PolishModelPicker_SelectionChanged(sender, e);

    private void PolishProviderCardChecked(object sender, RoutedEventArgs e) => Host.PolishProviderCardChecked(sender, e);

    private void PolishProviderCardClicked(object sender, RoutedEventArgs e) => Host.PolishProviderCardClicked(sender, e);

    private void RefreshPolishModelsButton_Click(object sender, RoutedEventArgs e) => Host.RefreshPolishModelsButton_Click(sender, e);

    private void RemoveApiKeyButton_Click(object sender, RoutedEventArgs e) => Host.RemoveApiKeyButton_Click(sender, e);

    private void SaveApiKeyButton_Click(object sender, RoutedEventArgs e) => Host.SaveApiKeyButton_Click(sender, e);

    private void SettingRow_Tapped(object sender, TappedRoutedEventArgs e) => Host.SettingRow_Tapped(sender, e);

    private void S1MiniControlComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Host.S1MiniControlComboBox_SelectionChanged(sender, e);

    private void S1MiniDownloadButton_Click(object sender, RoutedEventArgs e) => Host.S1MiniDownloadButton_Click(sender, e);

    private void S1MiniRemoveButton_Click(object sender, RoutedEventArgs e) => Host.S1MiniRemoveButton_Click(sender, e);
}
