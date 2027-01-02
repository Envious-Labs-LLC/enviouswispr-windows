using System.ComponentModel;
using System.Globalization;
using EnviousWispr.App.Controls;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace EnviousWispr.App;

/// <summary>
/// One card in a choice list. Carries its own selection, because the list that shows it does not.
/// </summary>
/// <remarks>
/// The choice lists were <c>RadioButtons</c> controls and are now plain <c>ItemsControl</c>s. That
/// change was forced by layout: RadioButtons arranges each item at the item's own desired size and
/// never consults the item's alignment, so six provider cards rendered at six different widths
/// tracking six description lengths. Three attempts to make the container hand its width down -
/// stretching the control, stretching the items, a minimum width bound to the list - all failed,
/// the last one inertly, producing byte-identical measurements across two builds.
///
/// An ItemsControl over a StackPanel gives each item the panel's full width, which is all that was
/// ever wanted. The items are still RadioButtons, so the card style and its template are untouched.
/// What an ItemsControl does not have is a selection, so selection moved here, onto the data, where
/// two-way binding keeps it and the card in step without anyone reaching into a container.
/// </remarks>
public sealed class SelectableChoiceOption : INotifyPropertyChanged
{
    private bool _isSelected;

    public SelectableChoiceOption(string name, string description, string? badgeText = null)
    {
        Name = name;
        Description = description;
        BadgeText = badgeText;
    }

    public event PropertyChangedEventHandler? PropertyChanged;


    public string Name { get; }

    public string Description { get; }

    public string? BadgeText { get; }

    /// <summary>The AI service whose logo the card shows; null where the choice is not a service with a logo.</summary>
    public PolishProvider? Logo { get; init; }

    public PolishProvider LogoOrNone => Logo ?? PolishProvider.None;

    public Visibility LogoVisibility => Logo is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Stands where the logo would, for our own models and for None.</summary>
    public string Glyph { get; init; } = string.Empty;

    public Visibility GlyphVisibility => Logo is null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility BadgeVisibility =>
        string.IsNullOrWhiteSpace(BadgeText) ? Visibility.Collapsed : Visibility.Visible;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public override string ToString() => Name;
}

/// <summary>AI Polish provider selection, EG-1 cards and asset checks, model discovery, and cloud API key management.</summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// The index of the chosen card, or 0 when nothing is chosen yet.
    /// </summary>
    /// <remarks>
    /// Falls back to 0 rather than -1 deliberately: every caller feeds this straight into an enum
    /// or a clamp, and a -1 would either throw or quietly become a different setting. The first
    /// option in each of these lists is the safe default - Parakeet, None, System, Top.
    /// </remarks>
    private static int SelectedIndexOf(SelectableChoiceOption[] choices)
    {
        var index = RawSelectedIndexOf(choices);
        return index >= 0 ? index : 0;
    }

    /// <summary>The selected index as it is, -1 for nothing selected: what the General save hands the presenter, which decides what a missing choice means.</summary>
    private static int RawSelectedIndexOf(SelectableChoiceOption[] choices) =>
        Array.FindIndex(choices, choice => choice.IsSelected);

    private static void SelectChoice(SelectableChoiceOption[] choices, int index)
    {
        for (var i = 0; i < choices.Length; i++)
        {
            choices[i].IsSelected = i == index;
        }
    }

    // INSTANCE-OWNED, NOT STATIC. A selection is state, and state shared between two windows is a
    // choice made in one appearing in the other. There is one window today; the rule costs nothing
    // and the second instance would otherwise be a defect nobody wrote.
    private readonly SelectableChoiceOption[] PolishProviderChoices =
    [
        new(Loc.T("None", "polish provider"), Loc.T("Basic cleanup only.")) { Glyph = "\uE711" },
        new("EG-1", Loc.T("Polishes on this PC with our own Envious Grammar model."), Loc.T("Recommended")) { Glyph = "\uE70F" },
        new("S1-mini", Loc.T("Small model by Superwhisper, on this PC and happiest in English.")) { Glyph = "\uE8D2" },
        new("Ollama", Loc.T("Polishes with an Ollama model you choose: local ones run on this PC, hosted ones send text to Ollama's servers.")) { Logo = PolishProvider.Ollama },
        new("OpenAI", Loc.T("Sends transcript text directly to your OpenAI account.")) { Logo = PolishProvider.OpenAI },
        new("Anthropic", Loc.T("Sends transcript text directly to your Anthropic account.")) { Logo = PolishProvider.Anthropic },
        new("Gemini", Loc.T("Sends transcript text directly to your Google Gemini account.")) { Logo = PolishProvider.Gemini },
    ];

    private PolishProvider _lastNonNonePolishProvider = PolishProvider.EgOne;
    private PolishProvider? _lastActivePolishProvider;

    private sealed record PolishModelChoice(string Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private static readonly FontFamily PolishModelBodyFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily PolishModelRawIdFont = new("Cascadia Mono, Consolas, Courier New");

    private string _selectedPolishModelId = string.Empty;
    private string? _selectedEgOneModelId;
    private PolishProvider? _cloudKeyRejectedProvider;
    private (PolishProvider Provider, string ModelId)? _cloudUnavailableModel;
    private readonly Dictionary<PolishProvider, IReadOnlyList<string>> _discoveredCloudModelIds = [];
    private bool _openAiFasterPolish;
    private bool _anthropicFasterPolish;
    private bool _isUpdatingFasterPolishToggle;
    private bool _isUpdatingPolishModelPicker;
    private bool _isUpdatingEgOneCards;
    private HardwareProfile? _hardwareProfile;
    private SystemMemorySampler? _egOneMemorySampler;
    private DispatcherQueueTimer? _egOneMemoryTimer;
    private bool _wasEgOneMemorySamplingVisible;
    private readonly Dictionary<string, EgOneMemoryPresentation> _latestEgOneMemoryPresentations = new(StringComparer.Ordinal);

    /// <summary>Queries the live EG-1 helper server lifecycle state keyed by normalized model ID.</summary>
    public Func<IReadOnlyDictionary<string, EgOneServerActivity>>? GetEgOneServerActivities { get; set; }

    /// <summary>Probes or wakes the active local EG-1 helper server and reports its status.</summary>
    public Func<string, Task<EgOneTestLiveOutcome>>? EgOneTestLiveRequested { get; set; }

    /// <summary>Refreshes EG-1 card memory attribution immediately when the local helper starts, reaches ready, or stops.</summary>
    public void NotifyEgOneActivityChanged()
    {
        if (!IsEgOneMemorySamplingVisible())
        {
            return;
        }

        UpdateEgOneCards();
    }

    /// <summary>The person asked to download an EG-1 model size.</summary>
    public event Action<string>? EgOneModelDownloadRequested;

    /// <summary>The person asked for the running EG-1 model download to stop.</summary>
    public event Action<string>? EgOneModelDownloadCancelRequested;

    /// <summary>The person confirmed removing an installed EG-1 model size.</summary>
    public event Action<string>? EgOneModelRemoveRequested;

    private readonly Dictionary<string, EgOneModelState> _egOneModelStates = new(StringComparer.Ordinal)
    {
        [EnginePolishPresentation.EgOneFullModelId] = EgOneModelState.Unknown(EnginePolishPresentation.EgOneFullModelId),
        [EnginePolishPresentation.EgOneMiniModelId] = EgOneModelState.Unknown(EnginePolishPresentation.EgOneMiniModelId),
        [EnginePolishPresentation.EgOneMicroModelId] = EgOneModelState.Unknown(EnginePolishPresentation.EgOneMicroModelId),
    };
    private bool _egOneServerExecutableExists;
    private string? _activeEgOneDownloadModelId;
    private bool _hasEgOneInventorySnapshot;
    private string? _cloudPolishNotice;
    private string? _ollamaPolishNotice;
    private string? _lastOllamaModelsNotice;
    private bool _activePolishProviderCardPointerOver;

    public void SetCloudPolishNotice(string? notice)
    {
        _cloudPolishNotice = string.IsNullOrWhiteSpace(notice) ? null : notice.Trim();
        UpdateActivePolishProviderDisplay();
        RefreshTranscribeFilePage();
    }

    public void SetOllamaPolishNotice(string? notice)
    {
        _ollamaPolishNotice = string.IsNullOrWhiteSpace(notice) ? null : notice.Trim();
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

        UpdateActivePolishProviderDisplay();
    }

    internal async void EnableAiPolishToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        var isEnabled = EnableAiPolishToggle.IsOn;
        if (AiPolishEnabledContent is not null)
        {
            AiPolishEnabledContent.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        PolishProvider targetProvider;
        if (isEnabled)
        {
            targetProvider = _lastNonNonePolishProvider == PolishProvider.None
                ? PolishProvider.EgOne
                : _lastNonNonePolishProvider;
        }
        else
        {
            var current = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
            if (current != PolishProvider.None)
            {
                _lastNonNonePolishProvider = current;
            }

            targetProvider = PolishProvider.None;
        }

        _lastActivePolishProvider = targetProvider;
        await ApplySelectedPolishProviderCardAsync(
            PolishProviderIndex(targetProvider),
            targetProvider,
            allowDefaultModel: false).ConfigureAwait(true);
    }

    internal void ChangePolishProviderButton_Click(object sender, RoutedEventArgs e) =>
        SetPolishProviderChooserOpen(PolishProviderChooserPanel?.Visibility != Visibility.Visible);

    internal void ActivePolishProviderSummaryCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (TryOpenDisclosureSummaryCard(
                e.OriginalSource,
                ActivePolishProviderSummaryCard,
                PolishProviderChooserPanel,
                ChangePolishProviderButton,
                _activePolishProviderCardPointerOver))
        {
            e.Handled = true;
        }
    }

    internal void ActivePolishProviderSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _activePolishProviderCardPointerOver = true;
        UpdateActivePolishProviderSummaryCardVisual();
    }

    internal void ActivePolishProviderSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _activePolishProviderCardPointerOver = false;
        UpdateActivePolishProviderSummaryCardVisual();
    }

    internal void ActivePolishProviderSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _activePolishProviderCardPointerOver = false;
        UpdateActivePolishProviderSummaryCardVisual();
    }

    internal void SetPolishProviderChooserOpen(bool open) =>
        SetDisclosureChooserOpen(
            ActivePolishProviderSummaryCard,
            PolishProviderChooserPanel,
            ChangePolishProviderButton,
            open,
            _activePolishProviderCardPointerOver);

    private void UpdateActivePolishProviderSummaryCardVisual() =>
        ApplyDisclosureSummaryCardVisual(
            ActivePolishProviderSummaryCard,
            PolishProviderChooserPanel,
            ChangePolishProviderButton,
            _activePolishProviderCardPointerOver);

    internal void EgOneChooseProviderButton_Click(object sender, RoutedEventArgs e)
    {
        SetPolishProviderChooserOpen(true);
        PolishProviderComboBox?.Focus(FocusState.Programmatic);
    }

    private void UpdateActivePolishProviderDisplay()
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        if (provider != PolishProvider.None)
        {
            _lastNonNonePolishProvider = provider;
        }

        var isPolishEnabled = provider != PolishProvider.None;
        if (EnableAiPolishToggle is not null && EnableAiPolishToggle.IsOn != isPolishEnabled)
        {
            EnableAiPolishToggle.IsOn = isPolishEnabled;
        }
        if (AiPolishEnabledContent is not null)
        {
            AiPolishEnabledContent.Visibility = isPolishEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ActivePolishProviderNameText is not null)
        {
            ActivePolishProviderNameText.Text = PolishProviderCopy.DisplayName(provider);
        }
        if (ActivePolishProviderRecommendedBadge is not null)
        {
            ActivePolishProviderRecommendedBadge.Visibility = provider == PolishProvider.EgOne
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        var selectedEgOneState = ResolveBuiltInPolishState(provider);
        var isOllamaHosted = provider == PolishProvider.Ollama && IsSelectedOllamaModelHosted();
        var openAiAuthMode = provider == PolishProvider.OpenAI ? _openAiAuthMode : OpenAiAuthMode.ApiKey;
        var (chatGptSnapshot, _, chatGptStorageUnreadable) = GetChatGptAuthState();
        var isPlanMode = provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var activeCloudNotice = provider switch
        {
            PolishProvider.OpenAI when isPlanMode &&
                ChatGptSignInPresentation.IsPlanReady(chatGptSnapshot, chatGptStorageUnreadable) =>
                    CloudPolishConsent.For(PolishProvider.OpenAI, OpenAiAuthMode.ChatGptPlan).Notice,
            PolishProvider.OpenAI when isPlanMode => null,
            PolishProvider.OpenAI => CloudPolishConsent.For(PolishProvider.OpenAI, OpenAiAuthMode.ApiKey).Notice,
            _ => _cloudPolishNotice,
        };
        var summaryBadge = HistoryPlaybackPresentation.ApplyPolishNoticeToBadge(
            EnginePolishPresentation.DescribeActivePolishProvider(
                provider,
                selectedEgOneState,
                _egOneServerExecutableExists,
                isOllamaHosted,
                openAiAuthMode,
                chatGptSnapshot,
                chatGptStorageUnreadable),
            provider,
            isOllamaHosted,
            activeCloudNotice);
        var unavailableModelId = IsCloudProvider(provider) &&
            _cloudUnavailableModel is { } unavailable &&
            unavailable.Provider == provider
                ? unavailable.ModelId
                : null;
        summaryBadge = HistoryPlaybackPresentation.ApplyCloudKeyHealthToBadge(
            summaryBadge,
            provider,
            isKeyRejected: IsCloudProvider(provider) && !isPlanMode && _cloudKeyRejectedProvider == provider,
            unavailableModelId);
        ApplyActivePolishProviderBadge(summaryBadge);
        UpdateOpenAiAuthModeUi();
        UpdateFasterPolishUi();

        if (ActivePolishProviderIcon is not null)
        {
            ActivePolishProviderIcon.Glyph = provider switch
            {
                PolishProvider.EgOne => "\uE70F",
                PolishProvider.S1Mini => "\uE8D2",
                _ => "\uE753",
            };
        }

        if (_settingsPageView?.AiPolishSectionView is { } section)
        {
            // The same logo as on the meeting summaries tab; our own two polish models have none and keep their glyph.
            var hasLogo = ProviderLogoTile.HasLogo(provider);
            section.ActivePolishProviderLogo.Provider = provider;
            section.ActivePolishProviderLogo.Visibility = hasLogo ? Visibility.Visible : Visibility.Collapsed;
            section.ActivePolishProviderGlyphTile.Visibility = hasLogo ? Visibility.Collapsed : Visibility.Visible;
        }

        var outputLanguage = EnginePolishPresentation.DescribeDictationOutputLanguage(
            provider, EvaluateRecordTranslateAvailabilityForUi().IsAvailable, GetCurrentPolishReadiness().IsReady);
        if (DictationOutputLanguageCard is not null)
        {
            DictationOutputLanguageCard.Visibility = outputLanguage.IsVisible
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        if (DictationOutputLanguageStatusText is not null && outputLanguage.IsVisible)
        {
            DictationOutputLanguageStatusText.Text = outputLanguage.StatusText;
        }

        if (BuiltInPolishPanel is not null)
        {
            BuiltInPolishPanel.Visibility = provider.IsBuiltInLocal() ? Visibility.Visible : Visibility.Collapsed;
        }
        var egOneVisibility = provider == PolishProvider.EgOne ? Visibility.Visible : Visibility.Collapsed;
        var s1MiniVisibility = provider == PolishProvider.S1Mini ? Visibility.Visible : Visibility.Collapsed;
        if (EgOneSettingsPanel is not null)
        {
            EgOneSettingsPanel.Visibility = egOneVisibility;
            EgOneWhyCard.Visibility = egOneVisibility;
        }
        if (S1MiniSettingsPanel is not null)
        {
            S1MiniSettingsPanel.Visibility = s1MiniVisibility;
            S1MiniWhyCard.Visibility = s1MiniVisibility;
        }
        if (provider == PolishProvider.S1Mini)
        {
            UpdateS1MiniCard();
        }
        if (provider == PolishProvider.EgOne)
        {
            UpdateEgOneMemoryTimer(tickImmediately: true, renderOnChange: false);
            UpdateEgOneCards();
        }
        else
        {
            UpdateEgOneMemoryTimer(tickImmediately: false);
        }
        if (OllamaSettingsPanel is not null)
        {
            OllamaSettingsPanel.Visibility = provider == PolishProvider.Ollama ? Visibility.Visible : Visibility.Collapsed;
        }
        if (CloudPolishSettingsPanel is not null)
        {
            CloudPolishSettingsPanel.Visibility = ProviderSettingsPresenter.UsesAModel(provider)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        UpdateOllamaLivePollTimer();
        UpdateHistoryPolishState();
        UpdateActivePolishProviderSummaryCardVisual();
    }

    public void SetEgOneModels(
        IReadOnlyDictionary<string, EgOneModelState> states,
        bool serverExecutableExists,
        string? downloadingModelId)
    {
        ArgumentNullException.ThrowIfNull(states);
        foreach (var modelId in EgOneModelCatalog.LocalIds)
        {
            if (states.TryGetValue(modelId, out var state))
            {
                _egOneModelStates[modelId] = state;
            }
        }

        _egOneServerExecutableExists = serverExecutableExists;
        _activeEgOneDownloadModelId = downloadingModelId;
        _hasEgOneInventorySnapshot = true;
        UpdateEgOneCards();
        UpdateS1MiniCard();
        RefreshMeetingEgMCard();
        UpdateActivePolishProviderBadgeIfEgOneSelected();
        SyncLiveInventoryToOnboarding();
    }

    public void SetEgOneDelivery(string modelId, ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        var existing = _egOneModelStates.GetValueOrDefault(
            normalizedId,
            EgOneModelState.Unknown(normalizedId));
        _egOneModelStates[normalizedId] = existing with
        {
            DeliveryStage = presentation.Stage,
            DownloadPercent = presentation.Percent,
            StatusDetail = presentation.Text,
        };
        _activeEgOneDownloadModelId = presentation.Stage == SpeechModelDelivery.Downloading
            ? normalizedId
            : null;
        _hasEgOneInventorySnapshot = true;
        UpdateEgOneCards();
        UpdateS1MiniCard();
        RefreshMeetingEgMCard();
        UpdateActivePolishProviderBadgeIfEgOneSelected();
        SyncLiveInventoryToOnboarding();
    }

    private EgOneModelState? ResolveBuiltInPolishState(PolishProvider provider) => provider switch
    {
        PolishProvider.EgOne => ResolveEgOneDisplayState(ResolveSelectedEgOneModelId()),
        PolishProvider.S1Mini => ResolveEgOneDisplayState(EgOneModelCatalog.S1MiniId),
        _ => null,
    };

    private void UpdateS1MiniCard()
    {
        if (S1MiniSettingsPanel is not { Visibility: Visibility.Visible })
        {
            return;
        }

        var state = ResolveEgOneDisplayState(EgOneModelCatalog.S1MiniId);
        var card = S1MiniPresentation.Describe(
            state,
            _activeEgOneDownloadModelId is not null && _activeEgOneDownloadModelId != EgOneModelCatalog.S1MiniId,
            _egOneServerExecutableExists);
        S1MiniDescriptionText.Text = S1MiniPresentation.Description;
        S1MiniSpecsText.Text = card.SpecsText;
        SetLiveText(S1MiniStatusText, card.StatusText);
        S1MiniDownloadButton.Content = card.DownloadButtonText;
        S1MiniDownloadButton.IsEnabled = card.DownloadButtonEnabled;
        S1MiniDownloadButton.Visibility = card.ShowDownloadButton ? Visibility.Visible : Visibility.Collapsed;
        S1MiniCancelButton.Visibility = card.ShowCancelButton ? Visibility.Visible : Visibility.Collapsed;
        S1MiniRemoveButton.IsEnabled = card.RemoveButtonEnabled;
        S1MiniRemoveButton.Visibility = card.ShowRemoveButton ? Visibility.Visible : Visibility.Collapsed;
        S1MiniProgress.Value = card.DownloadPercent;
        S1MiniProgress.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
    }

    private string ResolveSelectedEgOneModelId()
    {
        var rawModelId = _selectedEgOneModelId;
        if (string.IsNullOrWhiteSpace(rawModelId) &&
            _settings?.Preferences.Polish.Provider == PolishProvider.EgOne)
        {
            rawModelId = _settings.Preferences.Polish.ModelId;
        }

        return EnginePolishPresentation.NormalizeEgOneModelId(rawModelId);
    }

    private void UpdateActivePolishProviderBadgeIfEgOneSelected()
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        if (!provider.IsBuiltInLocal())
        {
            return;
        }

        var summaryBadge = EnginePolishPresentation.DescribeActivePolishProvider(
            provider,
            ResolveBuiltInPolishState(provider),
            _egOneServerExecutableExists,
            isOllamaHosted: false);
        ApplyActivePolishProviderBadge(summaryBadge);
        UpdateHistoryPolishState();
    }

    private void ApplyActivePolishProviderBadge(ActivePolishProviderBadgePresentation summaryBadge)
    {
        if (ActivePolishProviderBadge is not null &&
            Application.Current.Resources[summaryBadge.ChipStyleKey] is Style chipStyle)
        {
            ActivePolishProviderBadge.Style = chipStyle;
        }

        if (ActivePolishProviderBadgeText is not null)
        {
            ActivePolishProviderBadgeText.Text = summaryBadge.BadgeText;
            if (Application.Current.Resources[summaryBadge.ChipTextStyleKey] is Style textStyle)
            {
                ActivePolishProviderBadgeText.Style = textStyle;
            }
        }

        if (ActivePolishProviderStatusText is not null)
        {
            ActivePolishProviderStatusText.Text = summaryBadge.StatusText;
        }
    }

    public void ShowEgOneNotice(string message)
    {
        var normalized = message ?? string.Empty;
        _latestEgOneNotice = normalized;
        if (EgOneNoticeText is null || EgOneNoticeBanner is null)
        {
            return;
        }

        SetLiveText(EgOneNoticeText, normalized);
        EgOneNoticeBanner.Visibility = string.IsNullOrWhiteSpace(normalized)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private EgOneModelState ResolveEgOneDisplayState(string modelId)
    {
        var normalizedId = EgOneModelCatalog.NormalizeOrDefault(modelId);
        if (_hasEgOneInventorySnapshot && _egOneModelStates.TryGetValue(normalizedId, out var state))
        {
            return state;
        }

        var configuredModelId = EnginePolishPresentation.NormalizeEgOneModelId(
            _selectedEgOneModelId ?? (_settings?.Preferences.Polish.Provider == PolishProvider.EgOne
                ? _settings.Preferences.Polish.ModelId
                : null));
        var (serverExists, modelExists) = CheckEgOneLocalAssets(normalizedId, configuredModelId);
        _egOneServerExecutableExists = serverExists;
        var hasBundledManifest = ModelDelivery.BundledModelManifests.TryRead(normalizedId) is not null;
        return new EgOneModelState(
            ModelId: normalizedId,
            IsInstalled: modelExists,
            CanRemove: modelExists &&
                EgOneRuntimeLocator.IsModelFileReady(EgOneRuntimeLocator.ResolveModelFile(_dataDirectory, normalizedId)) &&
                Directory.Exists(Path.Combine(_dataDirectory, "models", normalizedId)),
            HasBundledManifest: hasBundledManifest,
            DeliveryStage: modelExists ? SpeechModelDelivery.Installed : SpeechModelDelivery.Missing);
    }

    internal SetupHardwareSnapshot BuildSetupHardwareSnapshot(string? selectedLanguageCode = null)
    {
        var profile = _hardwareProfile ??= HardwareProfileSummary.GetCurrent();
        var languageCode = selectedLanguageCode
            ?? _selectedWhisperLanguage
            ?? _settings?.Preferences.Dictation.WhisperLanguage;
        return new SetupHardwareSnapshot(
            InstalledRamGb: profile.InstalledRamGb,
            GpuKind: profile.GpuKind,
            DedicatedVramGb: profile.DedicatedVramGb,
            PhysicalCoreCount: profile.PhysicalCoreCount,
            PerformanceCoreCount: profile.PerformanceCoreCount,
            Architecture: profile.Architecture,
            AvailableDiskGb: profile.AvailableDiskGb,
            SelectedLanguageCode: languageCode,
            SystemLanguageCode: CultureInfo.CurrentUICulture.Name);
    }

    private SystemMemorySampler EnsureEgOneMemorySampler() =>
        _egOneMemorySampler ??= new SystemMemorySampler(
            SystemMemoryReader.ReadCurrent,
            IsEgOneMemorySamplingVisible);

    private bool IsEgOneMemorySamplingVisible()
    {
        if (_shuttingDownProductWindows ||
            _session.Closing ||
            !IsSettingsPageLoaded ||
            SettingsPage is not { Visibility: Visibility.Visible } ||
            AiPolishSection is not { Visibility: Visibility.Visible } ||
            EgOneSettingsPanel is not { Visibility: Visibility.Visible } ||
            PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) != PolishProvider.EgOne)
        {
            return false;
        }

        if (_onboardingLoaded && OnboardingView is { Visibility: Visibility.Visible })
        {
            return false;
        }

        try
        {
            if (AppWindow is not { IsVisible: true })
            {
                return false;
            }

            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }

        return true;
    }

    internal void UpdateEgOneMemoryTimer(bool tickImmediately, bool renderOnChange = true)
    {
        var isVisible = IsEgOneMemorySamplingVisible();
        if (!isVisible)
        {
            _wasEgOneMemorySamplingVisible = false;
            _egOneMemoryTimer?.Stop();
            return;
        }

        var becameVisible = !_wasEgOneMemorySamplingVisible;
        _wasEgOneMemorySamplingVisible = true;
        var sampler = EnsureEgOneMemorySampler();
        var sampled = tickImmediately && sampler.Tick();
        if (renderOnChange && (sampled || becameVisible))
        {
            UpdateEgOneCards();
        }

        if (_egOneMemoryTimer is null && DispatcherQueue is { } queue)
        {
            _egOneMemoryTimer = queue.CreateTimer();
            _egOneMemoryTimer.Interval = SystemMemorySampler.SampleInterval;
            _egOneMemoryTimer.IsRepeating = true;
            _egOneMemoryTimer.Tick += OnEgOneMemoryTimerTick;
        }

        if (_egOneMemoryTimer is { IsRunning: false })
        {
            _egOneMemoryTimer.Start();
        }
    }

    private void StopEgOneMemoryTimer()
    {
        _wasEgOneMemorySamplingVisible = false;
        if (_egOneMemoryTimer is not null)
        {
            _egOneMemoryTimer.Stop();
            _egOneMemoryTimer.Tick -= OnEgOneMemoryTimerTick;
            _egOneMemoryTimer = null;
        }
    }

    private void OnEgOneMemoryTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!IsEgOneMemorySamplingVisible())
        {
            UpdateEgOneMemoryTimer(tickImmediately: false);
            return;
        }

        var sampler = EnsureEgOneMemorySampler();
        if (sampler.Tick())
        {
            UpdateEgOneCards();
        }
    }

    private sealed record EgOneCardSlot(
        string ModelId,
        RadioButton? Card,
        Border? InUseBadge,
        Border? RecommendedBadge,
        Border? StatusBadge,
        TextBlock? StatusBadgeText,
        TextBlock? TaglineText,
        TextBlock? DescriptionText,
        TextBlock? SpecsText,
        TextBlock? EnglishValueText,
        TextBlock? InternationalValueText,
        TextBlock? ModelMemoryValueText,
        TextBlock? DetailText,
        FrameworkElement? ActionsPanel,
        ProgressBar? ProgressBar,
        Button? DownloadButton,
        Button? CancelButton,
        Button? RemoveButton,
        Button? ChooseProviderButton,
        Button? MoreButton,
        MenuFlyoutItem? RefreshMenuItem,
        MenuFlyoutItem? RemoveMenuItem);

    private void UpdateEgOneCards()
    {
        if (_isUpdatingEgOneCards
            || EgOneSizeFullCard is null
            || EgOneSizeMiniCard is null
            || EgOneSizeMicroCard is null)
        {
            return;
        }

        var profile = _hardwareProfile ??= HardwareProfileSummary.GetCurrent();
        var sampler = EnsureEgOneMemorySampler();
        if (sampler.LatestReading is null && IsEgOneMemorySamplingVisible())
        {
            sampler.Tick();
        }

        var liveReading = sampler.LatestReading;
        if (EgOneMemoryText is not null)
        {
            EgOneMemoryText.Text = EgOneMemoryBarPresentation.FormatCompactPcMemoryHeading(
                profile.TotalRamGb,
                liveReading);
        }

        if (EgOneMeasuredOnText is not null)
        {
            EgOneMeasuredOnText.Text = EnginePolishPresentation.EgOneMeasuredOnFootnote;
        }

        var totalPhysicalBytes = liveReading?.TotalPhysicalBytes ??
            (profile.TotalRamGb > 0d && double.IsFinite(profile.TotalRamGb)
                ? Math.Max(1UL, (ulong)Math.Round(profile.TotalRamGb * EgOneMemoryFacts.BytesPerGiB, MidpointRounding.AwayFromZero))
                : (ulong?)null);
        var recommendation = WindowsSetupRecommender.Recommend(BuildSetupHardwareSnapshot());
        var recommendedModelId = EnginePolishPresentation.NormalizeEgOneModelId(recommendation.Polish.PrimaryModelId);
        var serverActivities = GetEgOneServerActivities?.Invoke();
        var loadedModelId = serverActivities?.FirstOrDefault(pair => pair.Value == EgOneServerActivity.Ready).Key;

        var rawModelId = _selectedEgOneModelId;
        if (string.IsNullOrWhiteSpace(rawModelId) &&
            _settings?.Preferences.Polish.Provider == PolishProvider.EgOne)
        {
            rawModelId = _settings.Preferences.Polish.ModelId;
        }

        var normalizedModelId = EnginePolishPresentation.NormalizeEgOneModelId(rawModelId);

        _isUpdatingEgOneCards = true;
        try
        {
            EgOneSizeFullCard.IsChecked = normalizedModelId == EnginePolishPresentation.EgOneFullModelId;
            EgOneSizeMiniCard.IsChecked = normalizedModelId == EnginePolishPresentation.EgOneMiniModelId;
            EgOneSizeMicroCard.IsChecked = normalizedModelId == EnginePolishPresentation.EgOneMicroModelId;
        }
        finally
        {
            _isUpdatingEgOneCards = false;
        }

        var selectedState = ResolveEgOneDisplayState(normalizedModelId);
        var slots = new[]
        {
            new EgOneCardSlot(
                EnginePolishPresentation.EgOneFullModelId,
                EgOneSizeFullCard,
                EgOneFullInUseBadge,
                EgOneFullRecommendedBadge,
                EgOneFullStatusBadge,
                EgOneFullStatusBadgeText,
                EgOneFullTaglineText,
                EgOneFullDescriptionText,
                EgOneFullSpecsText,
                EgOneFullEnglishValueText,
                EgOneFullInternationalValueText,
                EgOneFullModelMemoryValueText,
                EgOneFullDetailText,
                EgOneFullActionsPanel,
                EgOneFullProgress,
                EgOneFullDownloadButton,
                EgOneFullCancelButton,
                EgOneFullRemoveButton,
                EgOneFullChooseProviderButton,
                EgOneFullMoreButton,
                EgOneFullRefreshMenuItem,
                EgOneFullRemoveMenuItem),
            new EgOneCardSlot(
                EnginePolishPresentation.EgOneMiniModelId,
                EgOneSizeMiniCard,
                EgOneMiniInUseBadge,
                EgOneMiniRecommendedBadge,
                EgOneMiniStatusBadge,
                EgOneMiniStatusBadgeText,
                EgOneMiniTaglineText,
                EgOneMiniDescriptionText,
                EgOneMiniSpecsText,
                EgOneMiniEnglishValueText,
                EgOneMiniInternationalValueText,
                EgOneMiniModelMemoryValueText,
                EgOneMiniDetailText,
                EgOneMiniActionsPanel,
                EgOneMiniProgress,
                EgOneMiniDownloadButton,
                EgOneMiniCancelButton,
                EgOneMiniRemoveButton,
                EgOneMiniChooseProviderButton,
                EgOneMiniMoreButton,
                EgOneMiniRefreshMenuItem,
                EgOneMiniRemoveMenuItem),
            new EgOneCardSlot(
                EnginePolishPresentation.EgOneMicroModelId,
                EgOneSizeMicroCard,
                EgOneMicroInUseBadge,
                EgOneMicroRecommendedBadge,
                EgOneMicroStatusBadge,
                EgOneMicroStatusBadgeText,
                EgOneMicroTaglineText,
                EgOneMicroDescriptionText,
                EgOneMicroSpecsText,
                EgOneMicroEnglishValueText,
                EgOneMicroInternationalValueText,
                EgOneMicroModelMemoryValueText,
                EgOneMicroDetailText,
                EgOneMicroActionsPanel,
                EgOneMicroProgress,
                EgOneMicroDownloadButton,
                EgOneMicroCancelButton,
                EgOneMicroRemoveButton,
                EgOneMicroChooseProviderButton,
                EgOneMicroMoreButton,
                EgOneMicroRefreshMenuItem,
                EgOneMicroRemoveMenuItem),
        };

        foreach (var slot in slots)
        {
            var state = ResolveEgOneDisplayState(slot.ModelId);
            var otherInFlight = _activeEgOneDownloadModelId is not null &&
                !string.Equals(_activeEgOneDownloadModelId, slot.ModelId, StringComparison.Ordinal);
            var activity = serverActivities is not null &&
                serverActivities.TryGetValue(slot.ModelId, out var resolvedActivity)
                    ? resolvedActivity
                    : EgOneServerActivity.Inactive;
            var card = EnginePolishPresentation.DescribeEgOneCard(
                slot.ModelId,
                normalizedModelId,
                recommendedModelId,
                state,
                otherInFlight,
                _egOneServerExecutableExists,
                totalPhysicalBytes,
                liveReading?.UsedBytes,
                activity,
                loadedModelId: loadedModelId);
            // A lost line, or the check after the last byte, is said on the card, as the speech rows say it.
            if (state is { DeliveryStage: SpeechModelDelivery.Downloading }
                && (state.StatusDetail == ModelDownloadWords.ConnectionLost
                    || state.StatusDetail == ModelDownloadWords.Checking))
            {
                card = card with { CompactFooterText = state.StatusDetail };
            }

            if (card.Memory is { } memory)
            {
                _latestEgOneMemoryPresentations[slot.ModelId] = memory;
            }

            ApplyEgOneCardPresentation(card, slot);
            ApplyEgOneMemoryPresentation(slot.ModelId, card);
        }

        if (EgOneInstallStatusText is not null)
        {
            EgOneInstallStatusText.Text = EnginePolishPresentation.FormatEgOneInstallStatus(
                _egOneServerExecutableExists,
                selectedState.IsInstalled);
        }
    }

    internal void EgOneCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveThreeCardGridLayout(
            EgOneCardsGrid,
            e.NewSize.Width,
            stackThreshold: 700,
            [EgOneFullCardContainer, EgOneMiniCardContainer, EgOneMicroCardContainer]);

    private static void ApplyEgOneCardPresentation(
        EgOneCardPresentation card,
        EgOneCardSlot slot)
    {
        if (slot.Card is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slot.Card, card.AutomationName);
            slot.Card.IsEnabled = card.CanSelect;
        }

        if (slot.InUseBadge is not null)
        {
            slot.InUseBadge.Visibility = card.ShowInUsePill ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.RecommendedBadge is not null)
        {
            slot.RecommendedBadge.Visibility = card.ShowRecommendedPill ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.StatusBadge is not null)
        {
            slot.StatusBadge.Visibility = Visibility.Collapsed;
        }

        if (slot.StatusBadgeText is not null)
        {
            slot.StatusBadgeText.Text = card.StatusText;
        }

        if (slot.TaglineText is not null)
        {
            slot.TaglineText.Text = card.Tagline;
        }

        if (slot.DescriptionText is not null)
        {
            slot.DescriptionText.Text = card.Description;
        }

        if (slot.SpecsText is not null)
        {
            slot.SpecsText.Text = $"{card.QualityText} \u00B7 {card.SpeedText} \u00B7 {card.DiskSizeText}";
        }

        if (slot.EnglishValueText is not null)
        {
            slot.EnglishValueText.Text = card.EnglishScoreText;
        }

        if (slot.InternationalValueText is not null)
        {
            slot.InternationalValueText.Text = card.InternationalScoreText;
        }

        if (slot.ModelMemoryValueText is not null)
        {
            slot.ModelMemoryValueText.Text = card.CompactMemoryText;
        }

        if (slot.DetailText is not null)
        {
            slot.DetailText.Text = card.CompactFooterText;
        }

        if (slot.ProgressBar is not null)
        {
            slot.ProgressBar.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            slot.ProgressBar.Value = card.DownloadPercent;
        }

        if (slot.DownloadButton is not null)
        {
            slot.DownloadButton.Content = card.DownloadButtonText;
            slot.DownloadButton.IsEnabled = card.DownloadButtonEnabled;
            slot.DownloadButton.Visibility = card.ShowDownloadButton ? Visibility.Visible : Visibility.Collapsed;
        }

        // The Download button leaves the words beside it too little room, so they take their own line above it.
        if (slot.DetailText is not null && slot.ActionsPanel is not null)
        {
            Grid.SetColumnSpan(slot.DetailText, card.ShowDownloadButton ? 2 : 1);
            Grid.SetRow(slot.ActionsPanel, card.ShowDownloadButton ? 1 : 0);
        }

        if (slot.CancelButton is not null)
        {
            slot.CancelButton.Visibility = card.ShowCancelButton ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.RemoveButton is not null)
        {
            slot.RemoveButton.Visibility = Visibility.Collapsed;
        }

        if (slot.ChooseProviderButton is not null)
        {
            slot.ChooseProviderButton.Visibility = card.ShowChooseProviderButton ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.MoreButton is not null)
        {
            slot.MoreButton.Visibility = card.ShowMoreMenu ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.RefreshMenuItem is not null)
        {
            slot.RefreshMenuItem.Visibility = card.CanRefreshLive ? Visibility.Visible : Visibility.Collapsed;
        }

        if (slot.RemoveMenuItem is not null)
        {
            slot.RemoveMenuItem.Visibility = card.CanRemoveMenu ? Visibility.Visible : Visibility.Collapsed;
            slot.RemoveMenuItem.IsEnabled = card.RemoveButtonEnabled;
        }
    }

    internal void EgOneMemoryPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modelId })
        {
            UpdateEgOneMemoryTrackAndLayout(modelId);
        }
    }

    private void ApplyEgOneMemoryPresentation(string modelId, EgOneCardPresentation card)
    {
        if (card.Memory is not { } memory)
        {
            return;
        }

        var controls = ResolveEgOneMemoryControls(modelId);
        if (controls is null)
        {
            return;
        }

        var (panel, headerGrid, valueRow, valueText, lightestText, track, usedBar, peakBar, keyGrid, inUseEntry, inUseText, sizeEntry, sizeDot, sizeText, percentText, warningText) = controls.Value;
        var warned = memory.Warning != EgOneMemoryWarning.None;

        if (valueText is not null)
        {
            var isLoadedInMemory = memory.Activity is EgOneServerActivity.Starting or EgOneServerActivity.Ready;
            valueText.Text = EgOneMemoryBarPresentation.FormatMemoryUsageSentence(
                memory,
                isLoadedInMemory,
                card.CompactMemoryText);
            var valueStyleKey = warned ? "BrandMemoryWarningTextStyle" : "BrandHelperStyle";
            if (Application.Current.Resources[valueStyleKey] is Style valueStyle)
            {
                valueText.Style = valueStyle;
            }
        }

        if (lightestText is not null)
        {
            lightestText.Visibility = Visibility.Collapsed;
        }

        var fillStyleKey = warned ? "BrandMemoryWarningFillStyle" : "BrandMemoryAccentFillStyle";
        if (Application.Current.Resources[fillStyleKey] is Style fillStyle)
        {
            if (peakBar is not null)
            {
                peakBar.Style = fillStyle;
            }

            if (sizeDot is not null)
            {
                sizeDot.Style = fillStyle;
            }
        }

        if (keyGrid is not null)
        {
            keyGrid.Visibility = Visibility.Collapsed;
        }

        if (warningText is not null)
        {
            warningText.Text = memory.WarningText ?? string.Empty;
            warningText.Visibility = string.IsNullOrWhiteSpace(memory.WarningText)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        UpdateEgOneMemoryTrackAndLayout(modelId);
    }

    private void UpdateEgOneMemoryTrackAndLayout(string modelId)
    {
        if (!_latestEgOneMemoryPresentations.TryGetValue(modelId, out var memory))
        {
            return;
        }

        var controls = ResolveEgOneMemoryControls(modelId);
        if (controls is null)
        {
            return;
        }

        var (_, _, _, _, _, track, usedBar, peakBar, _, _, _, _, _, _, _, _) = controls.Value;
        var trackWidth = track?.ActualWidth ?? 0d;
        if (trackWidth > 0d)
        {
            var usedWidth = memory.UsedFraction > 0d
                ? Math.Clamp(Math.Round(trackWidth * memory.UsedFraction), 0d, trackWidth)
                : 0d;
            if (usedBar is not null)
            {
                usedBar.Width = usedWidth;
                usedBar.Visibility = usedWidth > 0d ? Visibility.Visible : Visibility.Collapsed;
            }

            var peakLeft = Math.Clamp(Math.Round(trackWidth * memory.PeakStart), 0d, trackWidth);
            var peakWidth = memory.PeakFraction > 0d
                ? Math.Clamp(Math.Round(trackWidth * memory.PeakFraction), 0d, Math.Max(0d, trackWidth - peakLeft))
                : 0d;
            if (peakBar is not null)
            {
                peakBar.Margin = new Thickness(peakLeft, 0d, 0d, 0d);
                peakBar.Width = peakWidth;
                peakBar.Visibility = peakWidth > 0d ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private (
        StackPanel? Panel,
        Grid? HeaderGrid,
        StackPanel? ValueRow,
        TextBlock? ValueText,
        TextBlock? LightestText,
        Border? Track,
        Border? UsedBar,
        Border? PeakBar,
        Grid? KeyGrid,
        StackPanel? InUseEntry,
        TextBlock? InUseText,
        StackPanel? SizeEntry,
        Border? SizeDot,
        TextBlock? SizeText,
        TextBlock? PercentText,
        TextBlock? WarningText)? ResolveEgOneMemoryControls(string modelId) =>
        EnginePolishPresentation.NormalizeEgOneModelId(modelId) switch
        {
            EnginePolishPresentation.EgOneMiniModelId => (
                EgOneMiniMemoryPanel,
                EgOneMiniMemoryHeaderGrid,
                EgOneMiniMemoryValueRow,
                EgOneMiniMemoryValueText,
                EgOneMiniMemoryLightestText,
                EgOneMiniMemoryTrack,
                EgOneMiniMemoryUsedBar,
                EgOneMiniMemoryPeakBar,
                EgOneMiniMemoryKeyGrid,
                EgOneMiniMemoryKeyInUseEntry,
                EgOneMiniMemoryKeyInUseText,
                EgOneMiniMemoryKeySizeEntry,
                EgOneMiniMemoryKeySizeDot,
                EgOneMiniMemoryKeySizeText,
                EgOneMiniMemoryKeyPercentText,
                EgOneMiniMemoryWarningText),
            EnginePolishPresentation.EgOneMicroModelId => (
                EgOneMicroMemoryPanel,
                EgOneMicroMemoryHeaderGrid,
                EgOneMicroMemoryValueRow,
                EgOneMicroMemoryValueText,
                EgOneMicroMemoryLightestText,
                EgOneMicroMemoryTrack,
                EgOneMicroMemoryUsedBar,
                EgOneMicroMemoryPeakBar,
                EgOneMicroMemoryKeyGrid,
                EgOneMicroMemoryKeyInUseEntry,
                EgOneMicroMemoryKeyInUseText,
                EgOneMicroMemoryKeySizeEntry,
                EgOneMicroMemoryKeySizeDot,
                EgOneMicroMemoryKeySizeText,
                EgOneMicroMemoryKeyPercentText,
                EgOneMicroMemoryWarningText),
            _ => (
                EgOneFullMemoryPanel,
                EgOneFullMemoryHeaderGrid,
                EgOneFullMemoryValueRow,
                EgOneFullMemoryValueText,
                EgOneFullMemoryLightestText,
                EgOneFullMemoryTrack,
                EgOneFullMemoryUsedBar,
                EgOneFullMemoryPeakBar,
                EgOneFullMemoryKeyGrid,
                EgOneFullMemoryKeyInUseEntry,
                EgOneFullMemoryKeyInUseText,
                EgOneFullMemoryKeySizeEntry,
                EgOneFullMemoryKeySizeDot,
                EgOneFullMemoryKeySizeText,
                EgOneFullMemoryKeyPercentText,
                EgOneFullMemoryWarningText),
        };

    internal void EgOneDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string modelId ||
            !EnginePolishPresentation.IsKnownEgOneModelId(modelId))
        {
            return;
        }

        ShowEgOneNotice(string.Empty);
        EgOneModelDownloadRequested?.Invoke(EnginePolishPresentation.NormalizeEgOneModelId(modelId));
    }

    internal void CancelEgOneDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string modelId)
        {
            EgOneModelDownloadCancelRequested?.Invoke(modelId);
        }
    }

    internal async void EgOneRefreshMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing ||
            (sender as FrameworkElement)?.Tag is not string rawModelId ||
            !EnginePolishPresentation.IsKnownEgOneModelId(rawModelId))
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        var normalizedId = EnginePolishPresentation.NormalizeEgOneModelId(rawModelId);
        var tier = EnginePolishPresentation.DescribeEgOneTier(normalizedId);
        ShowEgOneNotice(Loc.Format("Checking {0}...", tier.Title));
        var outcome = EgOneTestLiveRequested is not null
            ? await EgOneTestLiveRequested(normalizedId).ConfigureAwait(true)
            : new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        if (_session.Closing)
        {
            return;
        }

        var notice = outcome.Status switch
        {
            EgOneTestLiveStatus.Ready => Loc.Format("{0} is running and ready.", tier.Title),
            EgOneTestLiveStatus.Slow => string.Equals(outcome.Reason, "probe_output_unexpected", StringComparison.Ordinal)
                ? Loc.Format("{0} is running, though its self-check output looked unusual.", tier.Title)
                : Loc.Format("{0} is running and ready (warm-up responded slowly).", tier.Title),
            _ => Loc.Format("Could not reach {0}. Restart EnviousWispr and try again.", tier.Title),
        };
        ShowEgOneNotice(notice);
        UpdateEgOneCards();
    }

    internal async void EgOneRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing ||
            (sender as FrameworkElement)?.Tag is not string rawModelId ||
            !EnginePolishPresentation.IsKnownEgOneModelId(rawModelId))
        {
            return;
        }

        var normalizedId = EnginePolishPresentation.NormalizeEgOneModelId(rawModelId);
        ShowEgOneNotice(string.Empty);
        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        var selectedEgOne = EnginePolishPresentation.NormalizeEgOneModelId(
            _selectedEgOneModelId ?? (_settings?.Preferences.Polish.Provider == PolishProvider.EgOne
                ? _settings.Preferences.Polish.ModelId
                : null));
        var activeProvider = _settings?.Preferences.Polish.Provider
            ?? PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var isSelected = string.Equals(normalizedId, selectedEgOne, StringComparison.Ordinal);
        if (isSelected && !await ConfirmBuiltInModelRemovalAsync(
                EnginePolishPresentation.DescribeEgOneRemovalDialog(
                    normalizedId,
                    isCurrentlySelected: true,
                    egOneActiveProvider: activeProvider == PolishProvider.EgOne)).ConfigureAwait(true))
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        EgOneModelRemoveRequested?.Invoke(normalizedId);
    }

    private async Task<bool> ConfirmBuiltInModelRemovalAsync(EgOneRemovalConfirmation confirmation)
    {
        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = confirmation.Title,
            Content = new TextBlock
            {
                Text = confirmation.Message,
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = confirmation.ConfirmButtonText,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = confirmation.CancelButtonText,
            DefaultButton = ContentDialogButton.Close,
        };
        return await TryShowContentDialogAsync(dialog) == ContentDialogResult.Primary && !_session.Closing;
    }

    internal void S1MiniDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        ShowEgOneNotice(string.Empty);
        EgOneModelDownloadRequested?.Invoke(EgOneModelCatalog.S1MiniId);
    }

    internal async void S1MiniRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing)
        {
            return;
        }

        ShowEgOneNotice(string.Empty);
        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        // The card only shows while S1-mini is the chosen provider, so the question is always asked.
        if (!await ConfirmBuiltInModelRemovalAsync(EnginePolishPresentation.DescribeEgOneRemovalDialog(
                EgOneModelCatalog.S1MiniId,
                isCurrentlySelected: true,
                egOneActiveProvider: false)).ConfigureAwait(true))
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        EgOneModelRemoveRequested?.Invoke(EgOneModelCatalog.S1MiniId);
    }

    internal void S1MiniControlComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        _ = TriggerAutoSaveAsync();
    }

    /// <summary>The three settings on the page, or null when the page never built them.</summary>
    private S1ControlSettings? SelectedS1Control() =>
        S1MiniToneComboBox is null || S1MiniStructureComboBox is null || S1MiniContextComboBox is null ||
        S1MiniToneComboBox.SelectedIndex < 0 || S1MiniStructureComboBox.SelectedIndex < 0 ||
        S1MiniContextComboBox.SelectedIndex < 0
            ? null
            : new S1ControlSettings(
                (S1Styling)S1MiniToneComboBox.SelectedIndex,
                (S1Structure)S1MiniStructureComboBox.SelectedIndex,
                (S1Context)S1MiniContextComboBox.SelectedIndex);

    private (bool ServerExists, bool ModelExists) CheckEgOneLocalAssets(string normalizedModelId, string? configuredModelId = null)
    {
        try
        {
            var serverExecutable = EgOneRuntimeLocator.ResolveServerExecutable(
                AppContext.BaseDirectory,
                _dataDirectory,
                _installOrigin.IsReleased(),
                Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_SERVER_EXE"));
            var serverExists = File.Exists(serverExecutable);

            var envOverride = configuredModelId is not null &&
                string.Equals(normalizedModelId, configuredModelId, StringComparison.Ordinal)
                    ? Environment.GetEnvironmentVariable("ENVIOUSWISPR_EG1_MODEL_PATH")
                    : null;
            var modelFile = EgOneRuntimeLocator.ResolveModelFile(
                _dataDirectory,
                normalizedModelId,
                envOverride);
            var modelExists = EgOneRuntimeLocator.IsModelFileReady(modelFile);

            return (serverExists, modelExists);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, false);
        }
    }

    internal void EgOneSizeCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _isUpdatingEgOneCards || _settings is null)
        {
            return;
        }

        var modelId = (sender as FrameworkElement)?.Tag as string;
        if (!EnginePolishPresentation.IsKnownEgOneModelId(modelId))
        {
            return;
        }

        var normalized = EnginePolishPresentation.NormalizeEgOneModelId(modelId);
        _selectedEgOneModelId = normalized;
        _selectedPolishModelId = _polishModelSetByApp = normalized;

        UpdateEgOneCards();
        UpdateActivePolishProviderBadgeIfEgOneSelected();
        _ = TriggerAutoSaveAsync();
    }

    internal void EgOneUnloadPolicyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        UpdateEgOneUnloadImmediatelyNotice();
        _ = TriggerAutoSaveAsync();
    }

    private void UpdateEgOneUnloadImmediatelyNotice()
    {
        if (EgOneUnloadPolicyComboBox is null || EgOneUnloadImmediatelyNotice is null)
        {
            return;
        }

        var selectedPolicy = SettingsPresenter.PolishUnloadPolicyFromIndex(
            EgOneUnloadPolicyComboBox.SelectedIndex);
        EgOneUnloadImmediatelyNotice.Visibility = selectedPolicy == PolishUnloadPolicy.Immediately
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private int ResolvePolishProviderIndexFromCard(object sender) =>
        sender is RadioButton { DataContext: SelectableChoiceOption option }
        && Array.IndexOf(PolishProviderChoices, option) is var idx and >= 0
            ? idx
            : SelectedIndexOf(PolishProviderChoices);

    private async Task ApplySelectedPolishProviderCardAsync(
        int selectedIndex,
        PolishProvider provider,
        bool allowDefaultModel = true)
    {
        SelectChoice(PolishProviderChoices, selectedIndex);
        _lastActivePolishProvider = provider;
        if (provider == PolishProvider.EgOne)
        {
            _selectedEgOneModelId ??= EnginePolishPresentation.EgOneFullModelId;
            _selectedPolishModelId = _polishModelSetByApp = _selectedEgOneModelId;
        }
        else if (provider == PolishProvider.S1Mini)
        {
            _selectedPolishModelId = _polishModelSetByApp = EgOneModelCatalog.S1MiniId;
        }
        else if (ProviderSettingsPresenter.UsesAModel(provider) && _settings is { } saved)
        {
            _selectedPolishModelId = _polishModelSetByApp =
                _session.Provider.RememberedSelection(provider, saved.Preferences.Polish);
        }

        UpdateActivePolishProviderDisplay();
        SetPolishProviderChooserOpen(false);

        ApiKeyPasswordBox.Password = string.Empty;
        _cloudKeyRejectedProvider = null;
        _cloudUnavailableModel = null;
        UpdateFasterPolishUi();
        RefreshApiKeyStatus();
        var chooseDefault = allowDefaultModel && !provider.IsBuiltInLocal();
        await RefreshPolishModelChoicesAsync(
            provider,
            chooseDefault: chooseDefault,
            restored: true).ConfigureAwait(true);
        if (provider == PolishProvider.EgOne)
        {
            UpdateEgOneCards();
        }

        _ = TriggerAutoSaveAsync();
    }

    internal async void PolishProviderCardChecked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        var selectedIndex = ResolvePolishProviderIndexFromCard(sender);
        var provider = PolishProviderFromIndex(selectedIndex);
        if (_lastActivePolishProvider == provider)
        {
            return;
        }

        await ApplySelectedPolishProviderCardAsync(selectedIndex, provider).ConfigureAwait(true);
    }

    internal async void PolishProviderCardClicked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        var selectedIndex = ResolvePolishProviderIndexFromCard(sender);
        var provider = PolishProviderFromIndex(selectedIndex);
        if (_lastActivePolishProvider == provider)
        {
            SetPolishProviderChooserOpen(false);
            return;
        }

        await ApplySelectedPolishProviderCardAsync(selectedIndex, provider).ConfigureAwait(true);
    }

    internal void PolishModelPicker_DropDownOpened(object? sender, object e)
    {
        StylePolishModelDropdownContainers();
        _ = DispatcherQueue?.TryEnqueue(StylePolishModelDropdownContainers);
    }

    internal void PolishModelPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyPolishModelPickerFonts();
        if (_isApplyingSettings || _isUpdatingPolishModelPicker || _settings is null)
        {
            return;
        }

        if (PolishModelPicker.SelectedItem is PolishModelChoice choice &&
            !string.Equals(_selectedPolishModelId, choice.Id, StringComparison.Ordinal))
        {
            var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
            _selectedPolishModelId = _polishModelSetByApp = choice.Id;
            if (_cloudUnavailableModel is { } unavailable && unavailable.Provider == provider)
            {
                _cloudUnavailableModel = null;
            }

            CloudKeyCheckInvalidated?.Invoke(provider);
            UpdateFasterPolishUi();
            UpdateActivePolishProviderDisplay();
            _ = WarmUpSelectedOllamaModelAsync(choice.Id);
            _ = TriggerAutoSaveAsync();
        }
    }

    private bool IsSelectedOllamaModelHosted()
    {
        var current = _selectedPolishModelId.Trim();
        if (string.IsNullOrEmpty(current))
        {
            current = _settings?.Preferences.Polish.ModelId?.Trim() ?? string.Empty;
        }

        if (string.IsNullOrEmpty(current))
        {
            return false;
        }

        if (OllamaModelCatalog.LooksLikeHostedCloudModel(current))
        {
            return true;
        }

        return OllamaModels?.View.HostedRows.Any(row =>
            row.Installed &&
            OllamaModelCatalog.SameModel(row.Id, current)) == true;
    }

    /// <summary>A new Ollama address is saved on leaving the box, so a dictation uses what the list was read from (#665).</summary>
    internal void OllamaEndpointTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isApplyingSettings && _settings is { } saved &&
            !string.Equals(NullIfBlank(OllamaEndpointTextBox.Text), saved.Preferences.Polish.OllamaEndpoint, StringComparison.Ordinal))
        {
            _ = TriggerAutoSaveAsync();
            // The model chosen at the old address may not be at the new one.
            _ = RefreshPolishModelChoicesAsync(PolishProvider.Ollama, chooseDefault: true);
        }
    }

    internal async void SaveApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        switch (_session.Provider.SaveKey(provider, ApiKeyPasswordBox.Password))
        {
            case ApiKeySaveOutcome.NotACloudProvider:
                ShowMessage(
                    Loc.T("No cloud key needed"),
                    Loc.T("Choose OpenAI, Anthropic, or Gemini before storing a provider key."),
                    InfoBarSeverity.Informational);
                return;
            case ApiKeySaveOutcome.EmptyKey:
                ShowMessage(Loc.T("Enter an API key"), Loc.T("The key field is empty."), InfoBarSeverity.Warning);
                ApiKeyPasswordBox.Focus(FocusState.Programmatic);
                return;
            case ApiKeySaveOutcome.Saved:
                ApiKeyPasswordBox.Password = string.Empty;
                if (provider == PolishProvider.OpenAI && _openAiAuthMode != OpenAiAuthMode.ApiKey)
                {
                    _openAiAuthMode = OpenAiAuthMode.ApiKey;
                    UpdateOpenAiAuthModeUi();
                    if (string.Equals(_selectedPolishModelId, ChatGptPlanModels.PreferredModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        _selectedPolishModelId = _polishModelSetByApp = string.Empty;
                    }
                }

                _cloudKeyRejectedProvider = null;
                _cloudUnavailableModel = null;
                _discoveredCloudModelIds.Remove(provider);
                ForgetSummaryKeyAnswers(provider);
                CloudKeyCheckInvalidated?.Invoke(provider);
                RefreshApiKeyStatus();
                UpdateHistoryPolishState();
                ShowMessage(
                    Loc.Format("{0} key saved", PolishProviderCopy.DisplayName(provider)),
                    Loc.T("The key is stored in Windows Credential Manager. It is not part of settings, profiles, history, or diagnostics."),
                    InfoBarSeverity.Success);
                await RefreshPolishModelChoicesAsync(provider, chooseDefault: true)
                    .ConfigureAwait(true);
                UpdateActivePolishProviderDisplay();
                _ = TriggerAutoSaveAsync();
                return;
            default:
                ApiKeyPasswordBox.Password = string.Empty;
                RefreshApiKeyStatus();
                ShowMessage(
                    Loc.T("API key was not saved"),
                    Loc.T("Windows Credential Manager is unavailable. No key was written to settings or exports."),
                    InfoBarSeverity.Error);
                return;
        }
    }

    internal async void RemoveApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        switch (_session.Provider.CheckKeyRemoval(provider))
        {
            case ApiKeyRemovalCheck.NotACloudProvider:
                return;
            case ApiKeyRemovalCheck.NothingStored:
                RefreshApiKeyStatus();
                ShowMessage(
                    Loc.T("No stored key to remove"),
                    Loc.Format("No {0} key is stored for EnviousWispr in Windows Credential Manager.", PolishProviderCopy.DisplayName(provider)),
                    InfoBarSeverity.Informational);
                return;
            default:
                break;
        }

        if (!await ConfirmKeyRemovalAsync(provider).ConfigureAwait(true))
        {
            return;
        }

        if (_session.Provider.RemoveKey(provider) == ApiKeyRemoveOutcome.Removed)
        {
            ApiKeyPasswordBox.Password = string.Empty;
            _cloudKeyRejectedProvider = null;
            _cloudUnavailableModel = null;
            _discoveredCloudModelIds.Remove(provider);
            ForgetSummaryKeyAnswers(provider);
            CloudKeyCheckInvalidated?.Invoke(provider);
            RefreshApiKeyStatus();
            UpdateFasterPolishUi();
            UpdateHistoryPolishState();
            await RefreshPolishModelChoicesAsync(provider, chooseDefault: false)
                .ConfigureAwait(true);
            UpdateActivePolishProviderDisplay();
            ShowMessage(
                Loc.Format("{0} key removed", PolishProviderCopy.DisplayName(provider)),
                Loc.T("The stored credential was removed from Windows Credential Manager."),
                InfoBarSeverity.Success);
        }
        else
        {
            RefreshApiKeyStatus();
            ShowMessage(
                Loc.T("API key could not be removed"),
                Loc.T("Windows Credential Manager is unavailable. Existing settings were not changed."),
                InfoBarSeverity.Error);
        }
    }

    private async Task<bool> ConfirmKeyRemovalAsync(PolishProvider provider)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
            Title = ProviderKeyRemovalCopy.ConfirmTitle(provider),
            Content = ProviderKeyRemovalCopy.ConfirmMessage(provider),
            PrimaryButtonText = ProviderKeyRemovalCopy.ConfirmButtonText,
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = ProviderKeyRemovalCopy.CancelButtonText,
            DefaultButton = ContentDialogButton.Close,
        };
        return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    internal async void RefreshPolishModelsButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        if (provider == PolishProvider.None || provider.IsBuiltInLocal())
        {
            return;
        }

        // A DISTINCT IN-PROGRESS LINE, SO A RETRY IS AUDIBLE. The setter only announces when the
        // words change, which is right - but a refresh that fails the same way twice then produces
        // the same sentence twice and says nothing the second time, leaving somebody who pressed the
        // button with no confirmation it did anything. Saying "refreshing" first guarantees the
        // result is always a change from what preceded it.
        SetLiveText(ApiKeyStatusText, Loc.T("Refreshing the list of available models..."));
        await RefreshPolishModelChoicesAsync(provider, chooseDefault: false)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// What the app itself last wrote into the model field: loaded, chosen as a default, or repaired. The field still
    /// reading it means the person has not edited it, which is what lets a repair replace it. Ref: #213 review.
    /// </summary>
    private string _polishModelSetByApp = string.Empty;

    /// <param name="ollamaChange">A download or removal just made on the Ollama models block, to repair the field against; null otherwise.</param>
    /// <param name="silentPoll">True when triggered by background live polling or startup detection so the Ollama models block is not re-fetched.</param>
    /// <param name="restored">True after a change of provider, when the selection is that provider's remembered model.</param>
    private async Task RefreshPolishModelChoicesAsync(
        PolishProvider provider,
        bool chooseDefault,
        OllamaModelChange? ollamaChange = null,
        bool silentPoll = false,
        bool restored = false,
        bool pickModels = true)
    {
        if (!IsSettingsPageLoaded || PolishModelPicker is null || OllamaEndpointTextBox is null)
        {
            return;
        }

        if (ollamaChange is null && !silentPoll)
        {
            ShowOllamaModels(provider);
        }

        var isCloudProvider = IsCloudProvider(provider);
        var isPlanMode = provider == PolishProvider.OpenAI && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var apiKeyFound = isCloudProvider &&
            !isPlanMode &&
            _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        var hasSavedCloudKey = !isCloudProvider ||
            (isPlanMode ? IsChatGptPlanReadyForModelListing() : apiKeyFound);
        var usesAModel = ProviderSettingsPresenter.UsesAModel(provider);

        OllamaEndpointTextBoxRow.Visibility = provider == PolishProvider.Ollama
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApiKeyPasswordBoxRow.Visibility = isCloudProvider && !isPlanMode
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApiKeyButtonPanel.Visibility = isCloudProvider && !isPlanMode
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (CloudApiKeyPrivacyFootnote is not null)
        {
            CloudApiKeyPrivacyFootnote.Visibility = isCloudProvider && !isPlanMode
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // ANOTHER PROVIDER'S NAME IS NOT AN OLLAMA MODEL (#665): shown, it read as chosen and every dictation failed.
        if (provider == PolishProvider.Ollama && !_session.Provider.CanBeModelOf(provider, _selectedPolishModelId))
        {
            _selectedPolishModelId = _polishModelSetByApp = string.Empty;
        }

        var hasSavedModelForProvider = !isPlanMode && HasSavedModelForProvider(provider);
        IReadOnlyList<string>? cachedCloudIds = null;
        var hasCachedCloudModels = isCloudProvider
            && !isPlanMode
            && _discoveredCloudModelIds.TryGetValue(provider, out cachedCloudIds)
            && cachedCloudIds.Count > 0;
        var initialLoadedModels = isCloudProvider
            ? hasCachedCloudModels
            : PolishModelPicker.ItemsSource is PolishModelChoice[] currentItems && currentItems.Length > 0;

        if (isCloudProvider && (isPlanMode || !hasSavedCloudKey))
        {
            PopulatePolishModelPickerItems(provider, Array.Empty<string>(), selectedIndex: -1);
        }
        else if (isCloudProvider && !isPlanMode && hasSavedCloudKey && (hasCachedCloudModels || hasSavedModelForProvider))
        {
            var preRefreshListing = new PolishModelListing(
                0,
                provider,
                hasCachedCloudModels ? cachedCloudIds! : Array.Empty<string>(),
                null);
            var preRefreshChoices = _session.Provider.Choose(preRefreshListing, _selectedPolishModelId, chooseDefault: false);
            var displayedPreRefresh = ProviderSettingsPresenter.IncludeActiveSelectionIfMissing(
                preRefreshChoices,
                _selectedPolishModelId);
            PopulatePolishModelPickerItems(provider, displayedPreRefresh.Models, displayedPreRefresh.SelectedIndex);
        }
        else if (isCloudProvider && hasSavedCloudKey)
        {
            PopulatePolishModelPickerItems(provider, Array.Empty<string>(), selectedIndex: -1);
        }

        ApplyPolishModelRowState(
            provider,
            hasSavedCloudKey,
            isPlanMode,
            initialLoadedModels,
            hasSavedModelForProvider,
            isRefreshing: usesAModel && (!isCloudProvider || hasSavedCloudKey));

        // THE ENDPOINT AND SELECTION ARE READ HERE, ON THE UI THREAD, BEFORE THE DISCOVERY;
        // if another refresh overtakes this one, or if the person changes provider/selection meanwhile,
        // no stale listing overwrites what they chose last.
        var endpoint = NullIfBlank(OllamaEndpointTextBox.Text);
        var selectionBefore = _selectedPolishModelId;
        var openAiAuthMode = provider == PolishProvider.OpenAI ? _openAiAuthMode : OpenAiAuthMode.ApiKey;
        var (chatGptSession, _, chatGptStorageUnreadable) = GetChatGptAuthState();
        var listing = await _session.Provider.ListModelsAsync(
                provider,
                endpoint,
                openAiAuthMode,
                chatGptSession,
                chatGptStorageUnreadable)
            .ConfigureAwait(true);
        if (listing is null || _session.Closing || !_session.Provider.IsCurrent(listing.Ticket))
        {
            return;
        }

        if (PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) != provider ||
            (provider == PolishProvider.OpenAI && _openAiAuthMode != openAiAuthMode) ||
            (provider == PolishProvider.Ollama &&
             !string.Equals(NullIfBlank(OllamaEndpointTextBox.Text), endpoint, StringComparison.Ordinal)))
        {
            return;
        }

        var stillHasCloudCredential = !isCloudProvider ||
            (isPlanMode
                ? IsChatGptPlanReadyForModelListing()
                : _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found);
        if (isCloudProvider && !stillHasCloudCredential)
        {
            RefreshApiKeyStatus();
            ApplyPolishModelRowState(
                provider,
                hasSavedCredential: false,
                isPlanMode,
                hasLoadedModels: false,
                hasSavedModelForProvider: false,
                isRefreshing: false);
            return;
        }

        var selectedMeanwhile = !string.Equals(_selectedPolishModelId, selectionBefore, StringComparison.Ordinal);
        var discoveryReady = listing.Discovery is { Status: PolishModelDiscoveryStatus.Ready, ModelIds.Count: > 0 };
        if (isCloudProvider && !isPlanMode && discoveryReady && listing.Discovery is { } readyDiscovery)
        {
            _discoveredCloudModelIds[provider] = readyDiscovery.ModelIds;
        }
        else if (isCloudProvider && !isPlanMode)
        {
            _discoveredCloudModelIds.Remove(provider);
        }

        var hasLoadedModelsNow = isCloudProvider
            ? (isPlanMode ? listing.Models.Count > 0 : discoveryReady)
            : listing.Models.Count > 0;

        PolishModelChoices choices;
        if (isCloudProvider && !isPlanMode && !discoveryReady)
        {
            // Avoid auto-selecting an unverified recommended model when key discovery returned nothing.
            choices = new PolishModelChoices(provider, Array.Empty<string>(), -1, null, listing.Discovery);
        }
        else
        {
            // An Ollama field with nothing in it takes the first good list, whenever Ollama answers.
            var mayChoose = pickModels &&
                (chooseDefault || (provider == PolishProvider.Ollama && _selectedPolishModelId.Length == 0));
            choices = _session.Provider.Choose(
                listing,
                _selectedPolishModelId,
                mayChoose && !selectedMeanwhile,
                restored && !isPlanMode && !selectedMeanwhile);
        }

        var replaceUnsupportedPlanModel = pickModels && isPlanMode &&
            choices.Discovery is { Status: PolishModelDiscoveryStatus.Ready } &&
            choices.Models.Count > 0 &&
            choices.SelectedIndex < 0 &&
            string.IsNullOrEmpty(choices.ModelToApply);
        if (replaceUnsupportedPlanModel)
        {
            choices = choices with
            {
                SelectedIndex = 0,
                ModelToApply = choices.Models[0],
            };
        }

        var providerUsesAModel = ProviderSettingsPresenter.UsesAModel(provider);
        var pickerReady = providerUsesAModel && (!isCloudProvider || stillHasCloudCredential);
        var skipInjectingActiveSelection = isPlanMode &&
            choices.Discovery is { Status: PolishModelDiscoveryStatus.Ready } &&
            choices.Models.Count > 0;
        var displayedChoices = pickerReady && !skipInjectingActiveSelection
            ? ProviderSettingsPresenter.IncludeActiveSelectionIfMissing(choices, _selectedPolishModelId)
            : choices;
        var appliedAutoModel = false;
        var resolvedIndex = displayedChoices.SelectedIndex;
        if (displayedChoices.ModelToApply is { } model)
        {
            appliedAutoModel = !string.Equals(_selectedPolishModelId, model, StringComparison.Ordinal);
            _selectedPolishModelId = _polishModelSetByApp = model;
        }

        if (ollamaChange is not null &&
            !selectedMeanwhile &&
            displayedChoices.Discovery is { Status: PolishModelDiscoveryStatus.Ready } &&
            OllamaModelsPresenter.RepairSelection(
                displayedChoices.Models,
                _selectedPolishModelId,
                _polishModelSetByApp,
                ollamaChange) is { } repaired)
        {
            _selectedPolishModelId = _polishModelSetByApp = repaired;
            resolvedIndex = -1;
            for (var i = 0; i < displayedChoices.Models.Count && resolvedIndex < 0; i++)
            {
                resolvedIndex = OllamaModelCatalog.SameModel(displayedChoices.Models[i], repaired) ? i : -1;
            }
        }

        PopulatePolishModelPickerItems(provider, displayedChoices.Models, resolvedIndex);
        ApplyPolishModelRowState(
            provider,
            stillHasCloudCredential,
            isPlanMode,
            hasLoadedModelsNow,
            !isPlanMode && HasSavedModelForProvider(provider),
            isRefreshing: false);

        // WHAT THE APP PUT INTO THE OLLAMA FIELD IS SAVED (#665): a downloaded model was shown as chosen and not kept.
        if ((replaceUnsupportedPlanModel && appliedAutoModel) ||
            (provider == PolishProvider.Ollama && !selectedMeanwhile &&
             !string.Equals(_selectedPolishModelId, selectionBefore, StringComparison.Ordinal)))
        {
            _ = TriggerAutoSaveAsync();
        }

        if (choices.Discovery is { } discovery)
        {
            _cloudKeyRejectedProvider = discovery.Status == PolishModelDiscoveryStatus.KeyRejected
                ? provider
                : null;
            if (isCloudProvider && !isPlanMode)
            {
                NoteSummaryKeyHealth(provider, discovery.Status);
            }

            if (discovery.Status == PolishModelDiscoveryStatus.KeyRejected)
            {
                _cloudUnavailableModel = null;
            }
            else if (discovery.Status == PolishModelDiscoveryStatus.Ready &&
                _cloudUnavailableModel is { } unavailable &&
                unavailable.Provider == provider &&
                discovery.ModelIds.Contains(_selectedPolishModelId, StringComparer.OrdinalIgnoreCase))
            {
                _cloudUnavailableModel = null;
            }

            SetLiveText(
                ApiKeyStatusText,
                choices.GoneModelId is { } gone
                    ? PolishProviderCopy.ModelNoLongerAvailable(CloudModelDisplayNames.Format(gone, provider))
                    : PolishProviderCopy.ModelDiscoveryNotice(
                        provider,
                        provider == PolishProvider.OpenAI ? _openAiAuthMode : OpenAiAuthMode.ApiKey,
                        discovery));
            UpdateActivePolishProviderDisplay();
            UpdateHistoryPolishState();
        }
        else
        {
            UpdateFasterPolishUi();
        }
    }

    private bool HasSavedModelForProvider(PolishProvider provider)
    {
        var candidate = _selectedPolishModelId.Trim();
        if (candidate.Length == 0)
        {
            return false;
        }

        return !IsCloudProvider(provider) || _session.Provider.ModelIdBelongsTo(candidate, provider);
    }

    private void PopulatePolishModelPickerItems(
        PolishProvider provider,
        IReadOnlyList<string> modelIds,
        int selectedIndex)
    {
        _isUpdatingPolishModelPicker = true;
        try
        {
            var pickerItems = modelIds
                .Select(id => new PolishModelChoice(id, CloudModelDisplayNames.Format(id, provider)))
                .ToArray();
            PolishModelPicker.ItemsSource = pickerItems;
            PolishModelPicker.PlaceholderText = pickerItems.Length > 0
                ? Loc.T("Choose a model")
                : Loc.T("No models listed");
            PolishModelPicker.SelectedIndex = selectedIndex >= 0 && selectedIndex < pickerItems.Length
                ? selectedIndex
                : -1;
        }
        finally
        {
            _isUpdatingPolishModelPicker = false;
        }

        ApplyPolishModelPickerFonts();
    }

    private void ApplyPolishModelRowState(
        PolishProvider provider,
        bool hasSavedCredential,
        bool isPlanMode,
        bool hasLoadedModels,
        bool hasSavedModelForProvider,
        bool isRefreshing)
    {
        if (PolishModelPicker is null || PolishModelPickerRow is null || CloudModelsKeyRequiredRow is null || RefreshPolishModelsButton is null || RefreshPolishModelsButtonRow is null)
        {
            return;
        }

        var pickerItemsCount = PolishModelPicker.Items.Count;
        var state = PolishModelRowPresentation.Describe(
            provider,
            hasSavedCredential,
            isPlanMode,
            hasLoadedModels,
            hasSavedModelForProvider,
            isRefreshing,
            pickerHasItems: pickerItemsCount > 0);

        if (_settingsPageView?.AiPolishSectionView?.ModelView is { } view)
        {
            ShowModelRows(view, state);
        }
    }

    /// <summary>Puts a model row's state on the page it belongs to: AI Polish or meeting summaries.</summary>
    private static void ShowModelRows(ProviderModelView view, PolishModelRowState state)
    {
        view.PolishModelPickerRow.Visibility = state.ShowPickerRow ? Visibility.Visible : Visibility.Collapsed;
        view.PolishModelPicker.IsEnabled = state.PickerEnabled;
        view.CloudModelsKeyRequiredRow.Visibility = state.ShowKeyRequiredRow ? Visibility.Visible : Visibility.Collapsed;
        view.CloudModelsKeyRequiredText.Text = state.KeyRequiredMessage;
        view.CloudModelsNotLoadedRow.Visibility = state.ShowNotLoadedRow ? Visibility.Visible : Visibility.Collapsed;
        view.CloudModelsNotLoadedText.Text = state.NotLoadedMessage;
        view.RefreshPolishModelsButtonRow.Visibility = state.ShowRefreshRow ? Visibility.Visible : Visibility.Collapsed;
        view.RefreshPolishModelsButton.IsEnabled = state.RefreshEnabled;
        view.RefreshPolishModelsButton.Content = state.RefreshButtonText;
        var styleKey = state.UsePrimaryRefreshButton ? "BrandPrimaryButtonStyle" : "BrandQuietButtonStyle";
        if (Application.Current.Resources[styleKey] is Style buttonStyle)
        {
            view.RefreshPolishModelsButton.Style = buttonStyle;
        }
    }

    private void ApplyPolishModelPickerFonts()
    {
        if (PolishModelPicker is not null)
        {
            ApplyModelPickerFonts(PolishModelPicker);
        }
    }

    private static void ApplyModelPickerFonts(ComboBox picker)
    {
        var isRawSelected = picker.SelectedItem is PolishModelChoice choice
            && PolishModelRowPresentation.IsRawModelId(choice.Id, choice.DisplayName);
        picker.FontFamily = isRawSelected ? PolishModelRawIdFont : PolishModelBodyFont;
    }

    private void StylePolishModelDropdownContainers()
    {
        if (PolishModelPicker is not null)
        {
            StyleModelDropdownContainers(PolishModelPicker);
        }
    }

    private static void StyleModelDropdownContainers(ComboBox picker)
    {
        for (var i = 0; i < picker.Items.Count; i++)
        {
            if (picker.ContainerFromIndex(i) is ComboBoxItem container
                && picker.Items[i] is PolishModelChoice choice)
            {
                container.FontFamily = PolishModelRowPresentation.IsRawModelId(choice.Id, choice.DisplayName)
                    ? PolishModelRawIdFont
                    : PolishModelBodyFont;
            }
        }
    }

    internal void HandleFasterPolishToggleChanged()
    {
        if (_isApplyingSettings || _isUpdatingFasterPolishToggle || FasterPolishToggle is null)
        {
            return;
        }

        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        if (provider == PolishProvider.OpenAI)
        {
            _openAiFasterPolish = FasterPolishToggle.IsOn;
            _ = TriggerAutoSaveAsync();
        }
        else if (provider == PolishProvider.Anthropic)
        {
            _anthropicFasterPolish = FasterPolishToggle.IsOn;
            _ = TriggerAutoSaveAsync();
        }
    }

    internal void UpdateFasterPolishUi()
    {
        if (!IsSettingsPageLoaded ||
            FasterPolishRow is null ||
            FasterPolishToggle is null ||
            FasterPolishSubtitleText is null ||
            FasterPolishHelpText is null)
        {
            return;
        }

        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var isPlanMode = provider == PolishProvider.OpenAI && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var listed = !isPlanMode && _discoveredCloudModelIds.TryGetValue(provider, out var ids) ? ids : null;
        var state = FasterPolishPresentation.Describe(
            provider,
            _selectedPolishModelId,
            _openAiFasterPolish,
            _anthropicFasterPolish,
            isPlanMode ? OpenAiAuthMode.ChatGptPlan : OpenAiAuthMode.ApiKey,
            listed);

        FasterPolishRow.Visibility = state.RowVisible ? Visibility.Visible : Visibility.Collapsed;
        FasterPolishSubtitleText.Text = state.SubtitleText;
        FasterPolishHelpText.Text = state.HelpText;
        _isUpdatingFasterPolishToggle = true;
        try
        {
            FasterPolishToggle.IsEnabled = state.ToggleEnabled;
            FasterPolishToggle.IsOn = state.ToggleOn;
        }
        finally
        {
            _isUpdatingFasterPolishToggle = false;
        }
    }

    public void ApplyCloudKeyLaunchOutcome(CloudKeyLaunchOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (_session.Closing || _shuttingDownProductWindows)
        {
            return;
        }

        if (outcome.Status is CloudKeyHealthStatus.Inconclusive or CloudKeyHealthStatus.NotApplicable)
        {
            return;
        }

        var isPlanOutcome = outcome.Provider == PolishProvider.OpenAI && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        if (outcome.AvailableModelIds.Count > 0 && !isPlanOutcome)
        {
            _discoveredCloudModelIds[outcome.Provider] = outcome.AvailableModelIds;
        }

        if (!isPlanOutcome)
        {
            NoteSummaryKeyHealth(
                outcome.Provider,
                outcome.Status == CloudKeyHealthStatus.KeyRejected ? PolishModelDiscoveryStatus.KeyRejected : PolishModelDiscoveryStatus.Ready);
        }

        if (outcome.Status == CloudKeyHealthStatus.KeyRejected)
        {
            _cloudKeyRejectedProvider = outcome.Provider;
            if (_cloudUnavailableModel is { Provider: var unavailableProvider } && unavailableProvider == outcome.Provider)
            {
                _cloudUnavailableModel = null;
            }
        }
        else if (outcome.Status == CloudKeyHealthStatus.ModelUnavailable)
        {
            if (_cloudKeyRejectedProvider == outcome.Provider)
            {
                _cloudKeyRejectedProvider = null;
            }

            _cloudUnavailableModel = (outcome.Provider, outcome.CheckedModelId ?? string.Empty);
        }
        else if (outcome.Status == CloudKeyHealthStatus.Accepted)
        {
            if (_cloudKeyRejectedProvider == outcome.Provider)
            {
                _cloudKeyRejectedProvider = null;
            }

            if (_cloudUnavailableModel is { Provider: var acceptedProvider } && acceptedProvider == outcome.Provider)
            {
                _cloudUnavailableModel = null;
            }
        }

        if (IsSettingsPageLoaded &&
            ApiKeyStatusText is not null &&
            PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) == outcome.Provider)
        {
            if (outcome.Status == CloudKeyHealthStatus.KeyRejected)
            {
                SetLiveText(
                    ApiKeyStatusText,
                    PolishProviderCopy.ModelDiscoveryNotice(
                        outcome.Provider,
                        new PolishModelDiscovery(PolishModelDiscoveryStatus.KeyRejected, [])));
            }
            else if (outcome.Status == CloudKeyHealthStatus.ModelUnavailable)
            {
                var displayName = CloudModelDisplayNames.Format(outcome.CheckedModelId, outcome.Provider);
                SetLiveText(
                    ApiKeyStatusText,
                    Loc.Format("{0} no longer lists {1} on your account. Choose another model.", PolishProviderCopy.DisplayName(outcome.Provider), displayName));
            }
        }

        UpdateActivePolishProviderDisplay();
        UpdateHistoryPolishState();
    }

    private void RefreshApiKeyStatus()
    {
        if (!IsSettingsPageLoaded
            || ApiKeyPasswordBox is null
            || SaveApiKeyButton is null
            || RemoveApiKeyButton is null
            || ApiKeyStatusText is null)
        {
            return;
        }

        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var isCloudProvider = IsCloudProvider(provider);
        ApiKeyPasswordBox.IsEnabled = isCloudProvider;
        SaveApiKeyButton.IsEnabled = isCloudProvider;
        ApiKeyPasswordBox.PlaceholderText = isCloudProvider
            ? Loc.Format("Enter {0} API key", PolishProviderCopy.DisplayName(provider))
            : Loc.T("Choose a direct cloud provider to manage its key");

        if (!isCloudProvider)
        {
            RemoveApiKeyButton.IsEnabled = false;
            RemoveApiKeyButton.Visibility = Visibility.Collapsed;
            SetLiveText(
                ApiKeyStatusText,
                PolishProviderCopy.DirectProviderKeyStatus(provider));
            return;
        }

        if (provider == PolishProvider.OpenAI && _openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            RemoveApiKeyButton.IsEnabled = false;
            RemoveApiKeyButton.Visibility = Visibility.Collapsed;
            UpdateOpenAiAuthModeUi();
            return;
        }

        var keyStatus = _session.Provider.KeyStatus(provider);
        var hasRemovableKey = keyStatus != ApiKeyReadStatus.Missing;
        RemoveApiKeyButton.Content = ProviderKeyRemovalCopy.RemoveKeyButtonText;
        RemoveApiKeyButton.IsEnabled = hasRemovableKey;
        RemoveApiKeyButton.Visibility = hasRemovableKey ? Visibility.Visible : Visibility.Collapsed;
        SetLiveText(
            ApiKeyStatusText,
            PolishProviderCopy.CloudKeyStatus(provider, keyStatus));
    }

    private static PolishProvider PolishProviderFromIndex(int index) => SettingsPresenter.PolishProviderFromIndex(index);

    private static bool IsCloudProvider(PolishProvider provider) => ProviderSettingsPresenter.IsCloudProvider(provider);

    private static int PolishProviderIndex(PolishProvider provider) => SettingsPresenter.PolishProviderIndex(provider);
}
