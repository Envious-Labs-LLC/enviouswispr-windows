using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Computed visibility, button prominence, and font state for the AI Polish model row.</summary>
public sealed record PolishModelRowState(
    bool ShowPickerRow,
    bool PickerEnabled,
    bool ShowKeyRequiredRow,
    string KeyRequiredMessage,
    bool ShowNotLoadedRow,
    string NotLoadedMessage,
    bool ShowRefreshRow,
    bool RefreshEnabled,
    string RefreshButtonText,
    bool UsePrimaryRefreshButton);

/// <summary>Pure state projection for the AI Polish model row and raw-ID monospace rendering.</summary>
public static class PolishModelRowPresentation
{
    public static string KeyRequiredApiKeyMessage => Loc.T("Save your API key to load available models");
    public static string KeyRequiredChatGptPlanMessage => Loc.T("Sign in with ChatGPT to load available models");
    public static string KeySavedNoModelsLoadedMessage => Loc.T("Key saved. No models loaded.");
    public static string RefreshModelsButtonText => Loc.T("Refresh models");
    public static string SecondaryRefreshButtonText => Loc.T("Refresh");

    /// <summary>
    /// Computes which row controls are visible and how the refresh button is styled.
    /// Keeps an existing saved model visible even when discovery has not loaded or is refreshing.
    /// </summary>
    public static PolishModelRowState Describe(
        PolishProvider provider,
        bool hasSavedCredential,
        bool isPlanMode,
        bool hasLoadedModels,
        bool hasSavedModelForProvider,
        bool isRefreshing,
        bool pickerHasItems)
    {
        if (!ProviderSettingsPresenter.UsesAModel(provider))
        {
            return new PolishModelRowState(
                ShowPickerRow: false,
                PickerEnabled: false,
                ShowKeyRequiredRow: false,
                KeyRequiredMessage: KeyRequiredApiKeyMessage,
                ShowNotLoadedRow: false,
                NotLoadedMessage: KeySavedNoModelsLoadedMessage,
                ShowRefreshRow: false,
                RefreshEnabled: false,
                RefreshButtonText: SecondaryRefreshButtonText,
                UsePrimaryRefreshButton: false);
        }

        var isCloudProvider = ProviderSettingsPresenter.IsCloudProvider(provider);
        if (isCloudProvider && !hasSavedCredential)
        {
            return new PolishModelRowState(
                ShowPickerRow: false,
                PickerEnabled: false,
                ShowKeyRequiredRow: true,
                KeyRequiredMessage: isPlanMode ? KeyRequiredChatGptPlanMessage : KeyRequiredApiKeyMessage,
                ShowNotLoadedRow: false,
                NotLoadedMessage: KeySavedNoModelsLoadedMessage,
                ShowRefreshRow: false,
                RefreshEnabled: false,
                RefreshButtonText: SecondaryRefreshButtonText,
                UsePrimaryRefreshButton: false);
        }

        var showPickerRow = !isCloudProvider || isPlanMode || hasLoadedModels || hasSavedModelForProvider;
        var showNotLoadedRow = isCloudProvider && !isPlanMode && !hasLoadedModels && !hasSavedModelForProvider;
        var refreshButtonText = showNotLoadedRow ? RefreshModelsButtonText : SecondaryRefreshButtonText;
        var usePrimaryRefreshButton = showNotLoadedRow && !isRefreshing;

        return new PolishModelRowState(
            ShowPickerRow: showPickerRow,
            PickerEnabled: showPickerRow && pickerHasItems,
            ShowKeyRequiredRow: false,
            KeyRequiredMessage: isPlanMode ? KeyRequiredChatGptPlanMessage : KeyRequiredApiKeyMessage,
            ShowNotLoadedRow: showNotLoadedRow,
            NotLoadedMessage: KeySavedNoModelsLoadedMessage,
            ShowRefreshRow: true,
            RefreshEnabled: !isRefreshing,
            RefreshButtonText: refreshButtonText,
            UsePrimaryRefreshButton: usePrimaryRefreshButton);
    }

    /// <summary>
    /// Returns true when the displayed label is an unmapped raw model ID rather than a separated
    /// friendly display name or placeholder prompt, so it should be rendered in monospace.
    /// </summary>
    public static bool IsRawModelId(string? modelId, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        return string.Equals(modelId.Trim(), displayName.Trim(), StringComparison.Ordinal);
    }
}
