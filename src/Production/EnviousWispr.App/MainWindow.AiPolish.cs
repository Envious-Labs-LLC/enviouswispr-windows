using System.ComponentModel;
using System.Globalization;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using EnviousWispr.Services.Distribution;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        new("None", "Leaves the deterministic transcript unchanged."),
        new("EG-1", "Polishes locally with the bundled Envious Grammar model.", "Recommended"),
        new("Ollama", "Polishes locally with an Ollama model on this PC."),
        new("OpenAI", "Sends transcript text directly to your OpenAI account."),
        new("Anthropic", "Sends transcript text directly to your Anthropic account."),
        new("Gemini", "Sends transcript text directly to your Google Gemini account."),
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
    public event Action? EgOneModelDownloadCancelRequested;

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
        UpdateTranscribeFilePolishToggleUi();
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

    internal void ChangePolishProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (PolishProviderChooserPanel is not null)
        {
            PolishProviderChooserPanel.Visibility =
                PolishProviderChooserPanel.Visibility == Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        UpdateActivePolishProviderSummaryCardVisual();
    }

    internal void ActivePolishProviderSummaryCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (TryOpenDisclosureSummaryCard(e.OriginalSource, PolishProviderChooserPanel))
        {
            e.Handled = true;
            UpdateActivePolishProviderSummaryCardVisual();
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

    internal void UpdateActivePolishProviderSummaryCardVisual() =>
        ApplyDisclosureSummaryCardVisual(
            ActivePolishProviderSummaryCard,
            PolishProviderChooserPanel,
            ChangePolishProviderButton,
            _activePolishProviderCardPointerOver);

    internal void EgOneChooseProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (PolishProviderChooserPanel is not null)
        {
            PolishProviderChooserPanel.Visibility = Visibility.Visible;
        }

        UpdateActivePolishProviderSummaryCardVisual();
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

        var selectedEgOneState = provider == PolishProvider.EgOne
            ? ResolveEgOneDisplayState(ResolveSelectedEgOneModelId())
            : null;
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
        if (ActivePolishProviderHeaderGrid is { ActualWidth: > 0 } headerGrid)
        {
            UpdateActivePolishProviderHeaderLayout(headerGrid.ActualWidth);
        }

        if (ActivePolishProviderIcon is not null)
        {
            ActivePolishProviderIcon.Glyph = provider switch
            {
                PolishProvider.EgOne => "\uE70F",
                PolishProvider.Ollama => "\uE968",
                _ => "\uE753",
            };
        }

        var outputLanguage = EnginePolishPresentation.DescribeDictationOutputLanguage(provider);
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

        if (EgOneSettingsPanel is not null)
        {
            EgOneSettingsPanel.Visibility = provider == PolishProvider.EgOne ? Visibility.Visible : Visibility.Collapsed;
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
        foreach (var modelId in EgOneModelCatalog.AllIds)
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
        UpdateActivePolishProviderBadgeIfEgOneSelected();
        SyncLiveInventoryToOnboarding();
    }

    public void SetEgOneDelivery(string modelId, ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        var normalizedId = EnginePolishPresentation.NormalizeEgOneModelId(modelId);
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
        UpdateActivePolishProviderBadgeIfEgOneSelected();
        SyncLiveInventoryToOnboarding();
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
        if (PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) != PolishProvider.EgOne)
        {
            return;
        }

        var selectedState = ResolveEgOneDisplayState(ResolveSelectedEgOneModelId());
        var summaryBadge = EnginePolishPresentation.DescribeActivePolishProvider(
            PolishProvider.EgOne,
            selectedState,
            _egOneServerExecutableExists,
            isOllamaHosted: false);
        ApplyActivePolishProviderBadge(summaryBadge);
        if (ActivePolishProviderHeaderGrid is { ActualWidth: > 0 } headerGrid)
        {
            UpdateActivePolishProviderHeaderLayout(headerGrid.ActualWidth);
        }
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
        var normalizedId = EnginePolishPresentation.NormalizeEgOneModelId(modelId);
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
            TotalRamGb: profile.TotalRamGb,
            GpuKind: profile.GpuKind,
            DedicatedVramGb: profile.DedicatedVramGb,
            PhysicalCoreCount: profile.PhysicalCoreCount,
            PerformanceCoreCount: profile.PerformanceCoreCount,
            Architecture: profile.Architecture,
            AvailableDiskGb: profile.AvailableDiskGb,
            SelectedLanguageCode: languageCode,
            SystemLanguageCode: CultureInfo.CurrentUICulture.Name,
            CudaRuntimeInstalled: _cudaRuntimeAvailable);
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
        TextBlock? PolishTimeValueText,
        TextBlock? ModelMemoryValueText,
        TextBlock? DetailText,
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
            if (EgOneSectionHeaderGrid is { ActualWidth: > 0 } sectionHeaderGrid)
            {
                UpdateEgOneSectionHeaderLayout(sectionHeaderGrid.ActualWidth);
            }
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
                EgOneFullPolishTimeValueText,
                EgOneFullModelMemoryValueText,
                EgOneFullDetailText,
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
                EgOneMiniPolishTimeValueText,
                EgOneMiniModelMemoryValueText,
                EgOneMiniDetailText,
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
                EgOneMicroPolishTimeValueText,
                EgOneMicroModelMemoryValueText,
                EgOneMicroDetailText,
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
                activity);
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

    internal void ActivePolishProviderHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateActivePolishProviderHeaderLayout(e.NewSize.Width);

    private void UpdateActivePolishProviderHeaderLayout(double available)
    {
        if (ActivePolishProviderNameText is null || ActivePolishProviderBadgesPanel is null || available <= 0)
        {
            return;
        }

        var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        ActivePolishProviderNameText.Measure(infinite);
        var recWidth = 0d;
        var recVisible = ActivePolishProviderRecommendedBadge is { Visibility: Visibility.Visible };
        if (recVisible)
        {
            ActivePolishProviderRecommendedBadge!.Measure(infinite);
            recWidth = ActivePolishProviderRecommendedBadge.DesiredSize.Width;
        }

        var statusWidth = 0d;
        if (ActivePolishProviderBadge is { Visibility: Visibility.Visible })
        {
            ActivePolishProviderBadge.Measure(infinite);
            statusWidth = ActivePolishProviderBadge.DesiredSize.Width;
        }

        var badgesHorizontalWidth = recVisible && statusWidth > 0d
            ? recWidth + 8d + statusWidth
            : recWidth + statusWidth;

        var inline = ActivePolishProviderNameText.DesiredSize.Width + 8d + badgesHorizontalWidth <= available;
        if (inline)
        {
            ActivePolishProviderBadgesPanel.Orientation = Orientation.Horizontal;
            Grid.SetRow(ActivePolishProviderBadgesPanel, 0);
            Grid.SetColumn(ActivePolishProviderBadgesPanel, 1);
            Grid.SetColumnSpan(ActivePolishProviderBadgesPanel, 1);
            return;
        }

        ActivePolishProviderBadgesPanel.Orientation = badgesHorizontalWidth <= available
            ? Orientation.Horizontal
            : Orientation.Vertical;
        Grid.SetRow(ActivePolishProviderBadgesPanel, 1);
        Grid.SetColumn(ActivePolishProviderBadgesPanel, 0);
        Grid.SetColumnSpan(ActivePolishProviderBadgesPanel, 2);
    }

    internal void EgOneSectionHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateEgOneSectionHeaderLayout(e.NewSize.Width);

    internal void EgOneSharedMemoryFooterGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateEgOneSharedMemoryFooterLayout(e.NewSize.Width);

    private void UpdateEgOneSharedMemoryFooterLayout(double available)
    {
        if (EgOneSharedLegendPanel is null || EgOneMeasuredOnText is null || available <= 0)
        {
            return;
        }

        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
        EgOneSharedLegendPanel.Measure(infinite);
        EgOneMeasuredOnText.Measure(infinite);
        var stack = EgOneSharedLegendPanel.DesiredSize.Width + EgOneMeasuredOnText.DesiredSize.Width + 16d > available;
        Grid.SetRow(EgOneMeasuredOnText, stack ? 1 : 0);
        Grid.SetColumn(EgOneMeasuredOnText, stack ? 0 : 1);
        Grid.SetColumnSpan(EgOneMeasuredOnText, stack ? 2 : 1);
        EgOneMeasuredOnText.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        EgOneMeasuredOnText.TextAlignment = stack ? TextAlignment.Left : TextAlignment.Right;
    }

    private void UpdateEgOneSectionHeaderLayout(double available)
    {
        if (EgOneSectionTitleText is null || EgOneMemoryText is null || available <= 0)
        {
            return;
        }

        var infinite = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        EgOneSectionTitleText.Measure(infinite);
        EgOneMemoryText.Measure(infinite);
        var stack = EgOneSectionTitleText.DesiredSize.Width + EgOneMemoryText.DesiredSize.Width + 16d > available;
        Grid.SetRow(EgOneMemoryText, stack ? 1 : 0);
        Grid.SetColumn(EgOneMemoryText, stack ? 0 : 1);
        Grid.SetColumnSpan(EgOneMemoryText, stack ? 2 : 1);
        EgOneMemoryText.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    internal void EgOneCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveThreeCardGridLayout(
            EgOneCardsGrid,
            e.NewSize.Width,
            stackThreshold: 700,
            [EgOneFullCardContainer, EgOneMiniCardContainer, EgOneMicroCardContainer]);

    internal void EgOneCardFooter_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || e.NewSize.Height <= 0)
        {
            return;
        }

        var targetCard = tag switch
        {
            "eg-1" => EgOneSizeFullCard,
            "eg-1-mini" => EgOneSizeMiniCard,
            "eg-1-micro" => EgOneSizeMicroCard,
            _ => null,
        };
        if (targetCard is not null)
        {
            targetCard.Padding = new Thickness(16, 16, 16, Math.Ceiling(e.NewSize.Height) + 22);
        }
    }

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

        if (slot.PolishTimeValueText is not null)
        {
            slot.PolishTimeValueText.Text = card.PolishTimeText;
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

        var (panel, headerGrid, valueRow, _, _, track, usedBar, peakBar, keyGrid, inUseEntry, _, sizeEntry, _, _, percentText, _) = controls.Value;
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

        var panelWidth = panel?.ActualWidth ?? 0d;
        if (panelWidth <= 0d)
        {
            return;
        }

        if (headerGrid is not null && valueRow is not null)
        {
            valueRow.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var stackHeader = valueRow.DesiredSize.Width + 72d > panelWidth;
            Grid.SetRow(valueRow, stackHeader ? 1 : 0);
            Grid.SetColumn(valueRow, stackHeader ? 0 : 1);
            Grid.SetColumnSpan(valueRow, stackHeader ? 2 : 1);
            valueRow.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }

        if (keyGrid is { Visibility: Visibility.Visible } &&
            inUseEntry is not null &&
            sizeEntry is not null &&
            percentText is not null)
        {
            var keyWidth = keyGrid.ActualWidth > 0d ? keyGrid.ActualWidth : panelWidth;
            var infinity = new Size(double.PositiveInfinity, double.PositiveInfinity);
            inUseEntry.Measure(infinity);
            sizeEntry.Measure(infinity);
            percentText.Measure(infinity);

            var gap = 12d;
            var firstTwoWidth = inUseEntry.DesiredSize.Width + gap + sizeEntry.DesiredSize.Width;
            var oneLineFits = firstTwoWidth + gap + percentText.DesiredSize.Width <= keyWidth;
            var twoLinesFit = firstTwoWidth <= keyWidth;

            if (oneLineFits)
            {
                Grid.SetRow(inUseEntry, 0);
                Grid.SetColumn(inUseEntry, 0);
                Grid.SetColumnSpan(inUseEntry, 1);

                Grid.SetRow(sizeEntry, 0);
                Grid.SetColumn(sizeEntry, 1);
                Grid.SetColumnSpan(sizeEntry, 1);

                Grid.SetRow(percentText, 0);
                Grid.SetColumn(percentText, 2);
                Grid.SetColumnSpan(percentText, 1);
                percentText.HorizontalAlignment = HorizontalAlignment.Right;
            }
            else if (twoLinesFit)
            {
                Grid.SetRow(inUseEntry, 0);
                Grid.SetColumn(inUseEntry, 0);
                Grid.SetColumnSpan(inUseEntry, 1);

                Grid.SetRow(sizeEntry, 0);
                Grid.SetColumn(sizeEntry, 1);
                Grid.SetColumnSpan(sizeEntry, 2);

                Grid.SetRow(percentText, 1);
                Grid.SetColumn(percentText, 0);
                Grid.SetColumnSpan(percentText, 3);
                percentText.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                Grid.SetRow(inUseEntry, 0);
                Grid.SetColumn(inUseEntry, 0);
                Grid.SetColumnSpan(inUseEntry, 3);

                Grid.SetRow(sizeEntry, 1);
                Grid.SetColumn(sizeEntry, 0);
                Grid.SetColumnSpan(sizeEntry, 3);

                Grid.SetRow(percentText, 2);
                Grid.SetColumn(percentText, 0);
                Grid.SetColumnSpan(percentText, 3);
                percentText.HorizontalAlignment = HorizontalAlignment.Left;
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

    internal void CancelEgOneDownloadButton_Click(object sender, RoutedEventArgs e) =>
        EgOneModelDownloadCancelRequested?.Invoke();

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
        ShowEgOneNotice($"Checking {tier.Title}...");
        var outcome = EgOneTestLiveRequested is not null
            ? await EgOneTestLiveRequested(normalizedId).ConfigureAwait(true)
            : new EgOneTestLiveOutcome(EgOneTestLiveStatus.Unreachable);
        if (_session.Closing)
        {
            return;
        }

        var notice = outcome.Status switch
        {
            EgOneTestLiveStatus.Ready => $"{tier.Title} is running and ready.",
            EgOneTestLiveStatus.Slow => string.Equals(outcome.Reason, "probe_output_unexpected", StringComparison.Ordinal)
                ? $"{tier.Title} is running, though its self-check output looked unusual."
                : $"{tier.Title} is running and ready (warm-up responded slowly).",
            _ => $"Could not reach {tier.Title}. Open Diagnostics for details.",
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
        if (isSelected)
        {
            if (Content?.XamlRoot is not { } xamlRoot)
            {
                return;
            }

            var confirmation = EnginePolishPresentation.DescribeEgOneRemovalDialog(
                normalizedId,
                isCurrentlySelected: true,
                egOneActiveProvider: activeProvider == PolishProvider.EgOne);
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

            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _session.Closing)
            {
                return;
            }
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowEgOneNotice(EnginePolishPresentation.EgOneRemovalBlockedBusyNotice);
            return;
        }

        EgOneModelRemoveRequested?.Invoke(normalizedId);
    }

    private (bool ServerExists, bool ModelExists) CheckEgOneLocalAssets(string normalizedModelId, string? configuredModelId = null)
    {
        try
        {
            var serverExecutable = EgOneRuntimeLocator.ResolveServerExecutable(
                AppContext.BaseDirectory,
                _dataDirectory,
                _storeInstalled,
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

        UpdateActivePolishProviderDisplay();
        if (PolishProviderChooserPanel is not null)
        {
            PolishProviderChooserPanel.Visibility = Visibility.Collapsed;
        }

        UpdateActivePolishProviderSummaryCardVisual();

        ApiKeyPasswordBox.Password = string.Empty;
        _cloudKeyRejectedProvider = null;
        _cloudUnavailableModel = null;
        UpdateFasterPolishUi();
        RefreshApiKeyStatus();
        var chooseDefault = allowDefaultModel && provider != PolishProvider.EgOne;
        await RefreshPolishModelChoicesAsync(
            provider,
            chooseDefault: chooseDefault).ConfigureAwait(true);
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
            if (PolishProviderChooserPanel is not null)
            {
                PolishProviderChooserPanel.Visibility = Visibility.Collapsed;
            }

            UpdateActivePolishProviderSummaryCardVisual();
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

    internal async void SaveApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        switch (_session.Provider.SaveKey(provider, ApiKeyPasswordBox.Password))
        {
            case ApiKeySaveOutcome.NotACloudProvider:
                ShowMessage(
                    "No cloud key needed",
                    "Choose OpenAI, Anthropic, or Gemini before storing a provider key.",
                    InfoBarSeverity.Informational);
                return;
            case ApiKeySaveOutcome.EmptyKey:
                ShowMessage("Enter an API key", "The key field is empty.", InfoBarSeverity.Warning);
                ApiKeyPasswordBox.Focus(FocusState.Programmatic);
                return;
            case ApiKeySaveOutcome.Saved:
                ApiKeyPasswordBox.Password = string.Empty;
                if (provider == PolishProvider.OpenAI && _openAiAuthMode != OpenAiAuthMode.ApiKey)
                {
                    _openAiAuthMode = OpenAiAuthMode.ApiKey;
                    UpdateOpenAiAuthModeUi();
                }

                _cloudKeyRejectedProvider = null;
                _cloudUnavailableModel = null;
                _discoveredCloudModelIds.Remove(provider);
                CloudKeyCheckInvalidated?.Invoke(provider);
                RefreshApiKeyStatus();
                UpdateHistoryPolishState();
                ShowMessage(
                    $"{PolishProviderCopy.DisplayName(provider)} key saved",
                    "The key is stored in Windows Credential Manager. It is not part of settings, profiles, history, or diagnostics.",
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
                    "API key was not saved",
                    "Windows Credential Manager is unavailable. No key was written to settings or exports.",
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
                    "No stored key to remove",
                    $"No {PolishProviderCopy.DisplayName(provider)} key is stored for EnviousWispr in Windows Credential Manager.",
                    InfoBarSeverity.Informational);
                return;
            default:
                break;
        }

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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        if (_session.Provider.RemoveKey(provider) == ApiKeyRemoveOutcome.Removed)
        {
            ApiKeyPasswordBox.Password = string.Empty;
            _cloudKeyRejectedProvider = null;
            _cloudUnavailableModel = null;
            _discoveredCloudModelIds.Remove(provider);
            CloudKeyCheckInvalidated?.Invoke(provider);
            RefreshApiKeyStatus();
            UpdateFasterPolishUi();
            UpdateHistoryPolishState();
            await RefreshPolishModelChoicesAsync(provider, chooseDefault: false)
                .ConfigureAwait(true);
            UpdateActivePolishProviderDisplay();
            ShowMessage(
                $"{PolishProviderCopy.DisplayName(provider)} key removed",
                "The stored credential was removed from Windows Credential Manager.",
                InfoBarSeverity.Success);
        }
        else
        {
            RefreshApiKeyStatus();
            ShowMessage(
                "API key could not be removed",
                "Windows Credential Manager is unavailable. Existing settings were not changed.",
                InfoBarSeverity.Error);
        }
    }

    internal async void RefreshPolishModelsButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        if (provider is PolishProvider.None or PolishProvider.EgOne)
        {
            return;
        }

        // A DISTINCT IN-PROGRESS LINE, SO A RETRY IS AUDIBLE. The setter only announces when the
        // words change, which is right - but a refresh that fails the same way twice then produces
        // the same sentence twice and says nothing the second time, leaving somebody who pressed the
        // button with no confirmation it did anything. Saying "refreshing" first guarantees the
        // result is always a change from what preceded it.
        SetLiveText(ApiKeyStatusText, "Refreshing the list of available models...");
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
    private async Task RefreshPolishModelChoicesAsync(
        PolishProvider provider,
        bool chooseDefault,
        OllamaModelChange? ollamaChange = null,
        bool silentPoll = false)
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
        var apiKeyFound = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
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

        var stillHasCloudCredential = isPlanMode
            ? IsChatGptPlanReadyForModelListing()
            : _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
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
            choices = _session.Provider.Choose(listing, _selectedPolishModelId, chooseDefault && !selectedMeanwhile);
        }

        var replaceUnsupportedPlanModel = isPlanMode &&
            choices.Discovery is { Status: PolishModelDiscoveryStatus.Ready } &&
            choices.Models.Count > 0 &&
            choices.SelectedIndex < 0 &&
            choices.ModelToApply is null;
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

        if (replaceUnsupportedPlanModel && appliedAutoModel)
        {
            _ = TriggerAutoSaveAsync();
        }

        if (choices.Discovery is { } discovery)
        {
            _cloudKeyRejectedProvider = discovery.Status == PolishModelDiscoveryStatus.KeyRejected
                ? provider
                : null;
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
                PolishProviderCopy.ModelDiscoveryNotice(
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
                ? "Choose an available model"
                : "No models listed";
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

        PolishModelPickerRow.Visibility = state.ShowPickerRow ? Visibility.Visible : Visibility.Collapsed;
        PolishModelPicker.IsEnabled = state.PickerEnabled;
        CloudModelsKeyRequiredRow.Visibility = state.ShowKeyRequiredRow ? Visibility.Visible : Visibility.Collapsed;
        if (CloudModelsKeyRequiredText is not null)
        {
            CloudModelsKeyRequiredText.Text = state.KeyRequiredMessage;
        }

        if (CloudModelsNotLoadedRow is not null)
        {
            CloudModelsNotLoadedRow.Visibility = state.ShowNotLoadedRow ? Visibility.Visible : Visibility.Collapsed;
        }

        if (CloudModelsNotLoadedText is not null)
        {
            CloudModelsNotLoadedText.Text = state.NotLoadedMessage;
        }

        RefreshPolishModelsButtonRow.Visibility = state.ShowRefreshRow ? Visibility.Visible : Visibility.Collapsed;
        RefreshPolishModelsButton.IsEnabled = state.RefreshEnabled;
        RefreshPolishModelsButton.Content = state.RefreshButtonText;
        var styleKey = state.UsePrimaryRefreshButton ? "BrandAccentButtonStyle" : "BrandQuietButtonStyle";
        if (Application.Current.Resources[styleKey] is Style buttonStyle)
        {
            RefreshPolishModelsButton.Style = buttonStyle;
        }
    }

    private void ApplyPolishModelPickerFonts()
    {
        if (PolishModelPicker is null)
        {
            return;
        }

        var isRawSelected = PolishModelPicker.SelectedItem is PolishModelChoice choice
            && PolishModelRowPresentation.IsRawModelId(choice.Id, choice.DisplayName);
        PolishModelPicker.FontFamily = isRawSelected ? PolishModelRawIdFont : PolishModelBodyFont;
    }

    private void StylePolishModelDropdownContainers()
    {
        if (PolishModelPicker is null)
        {
            return;
        }

        for (var i = 0; i < PolishModelPicker.Items.Count; i++)
        {
            if (PolishModelPicker.ContainerFromIndex(i) is ComboBoxItem container
                && PolishModelPicker.Items[i] is PolishModelChoice choice)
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
                    $"{PolishProviderCopy.DisplayName(outcome.Provider)} no longer lists {displayName} on your account. Choose another model.");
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
            ? $"Enter {PolishProviderCopy.DisplayName(provider)} API key"
            : "Choose a direct cloud provider to manage its key";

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
