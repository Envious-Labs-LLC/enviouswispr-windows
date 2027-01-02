using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>EnviousMeet built-in EG-M model card, download/cancel/remove handlers, and 16 GB memory gate.</summary>
public sealed partial class MainWindow
{
    private EgMModelState? _egMModelState;
    private bool _hasEgMInventorySnapshot;
    private bool _isOtherModelDownloadForEgM;
    private bool _isRemovingEgM;
    private string? _latestEgMNotice;
    private DateTimeOffset _lastEgMInventoryRefreshUtc;
    private static readonly TimeSpan EgMInventoryRefreshDebounce = TimeSpan.FromSeconds(2);

    /// <summary>Refreshes local EG-M disk and memory eligibility state from the app host.</summary>
    public Func<Task>? RefreshEgMInventoryRequested { get; set; }

    private TextBlock? MeetingSummaryEgMDetailText => _meetingsPageView?.MeetingSummaryEgMDetailText;
    private TextBlock? MeetingSummaryEgMNoticeText => _meetingsPageView?.MeetingSummaryEgMNoticeText;

    /// <summary>The person asked to download the local EG-M meeting summary model.</summary>
    public event Action? EgMModelDownloadRequested;

    /// <summary>The person asked for the running EG-M download to stop.</summary>
    public event Action? EgMModelDownloadCancelRequested;

    /// <summary>The person confirmed removing the installed EG-M model.</summary>
    public event Action? EgMModelRemoveRequested;

    public void SetEgMModel(EgMModelState state, bool otherDownloadInFlight = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        _egMModelState = state;
        _hasEgMInventorySnapshot = true;
        _lastEgMInventoryRefreshUtc = DateTimeOffset.UtcNow;
        _isOtherModelDownloadForEgM = otherDownloadInFlight;
        _isRemovingEgM = false;
        RefreshMeetingEgMCard();
        RefreshMeetingsSummarySettingsCard();
        RefreshActiveMeetingDetailSummaryCard();
    }

    internal void RequestEgMInventoryRefresh(bool force = false)
    {
        if (_shuttingDownProductWindows || RefreshEgMInventoryRequested is not { } refresh)
        {
            return;
        }

        if (_hasEgMInventorySnapshot && _egMModelState?.DeliveryStage == SpeechModelDelivery.Downloading)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!force && now - _lastEgMInventoryRefreshUtc < EgMInventoryRefreshDebounce)
        {
            return;
        }

        _lastEgMInventoryRefreshUtc = now;
        _ = refresh();
    }

    public void SetEgMDelivery(ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        var existing = CurrentEgMModelState();
        _egMModelState = existing with
        {
            DeliveryStage = presentation.Stage,
            DownloadPercent = presentation.Percent,
            StatusDetail = presentation.Text,
        };
        _hasEgMInventorySnapshot = true;
        _isOtherModelDownloadForEgM = false;
        RefreshMeetingEgMCard();
        RefreshMeetingsSummarySettingsCard();
        RefreshActiveMeetingDetailSummaryCard();
    }

    public void SetEgMOtherDownloadInFlight(bool inFlight)
    {
        if (_shuttingDownProductWindows || _isOtherModelDownloadForEgM == inFlight)
        {
            return;
        }

        _isOtherModelDownloadForEgM = inFlight;
        RefreshMeetingEgMCard();
    }

    public void ShowEgMNotice(string message)
    {
        _latestEgMNotice = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (!string.IsNullOrEmpty(_latestEgMNotice))
        {
            _isRemovingEgM = false;
        }

        if (MeetingSummaryEgMNoticeText is not null)
        {
            SetLiveRegion(
                MeetingSummaryEgMNoticeText,
                _latestEgMNotice ?? string.Empty,
                string.IsNullOrWhiteSpace(_latestEgMNotice)
                    ? Visibility.Collapsed
                    : Visibility.Visible);
        }

        if (!string.IsNullOrEmpty(_latestEgMNotice))
        {
            RefreshMeetingEgMCard();
        }
    }

    private EgMModelState CurrentEgMModelState()
    {
        if (_hasEgMInventorySnapshot && _egMModelState is not null)
        {
            return _egMModelState;
        }

        var profile = _hardwareProfile ??= HardwareProfileSummary.GetCurrent();
        return new EgMModelState(
            IsInstalled: false,
            CanRemove: false,
            HasBundledManifest: true,
            HasServerExecutable: false,
            IsRamSupported: EgMModelCatalog.IsRamSupported(profile.InstalledRamGb),
            InstalledRamGb: profile.InstalledRamGb,
            DeliveryStage: SpeechModelDelivery.Missing,
            BundleSizeText: MeetingEgMCardPresentation.DefaultBundleSizeLabel);
    }

    private PolishProvider SelectedMeetingSummaryProvider()
    {
        if (_meetingsPageView is { } view && view.MeetingSummaryProviderComboBox.SelectedIndex >= 0)
        {
            return MeetingSummaryEngineCatalog.ProviderForIndex(view.MeetingSummaryProviderComboBox.SelectedIndex);
        }

        return (_meetingHost?.GetRuntimeSnapshot().Preferences ?? _settings.Preferences.EffectiveMeetings).SummaryProvider;
    }

    private void RefreshMeetingsSummarySettingsCard()
    {
        if (_shuttingDownProductWindows || _isUpdatingMeetingControls || _meetingsPageView is not { } view)
        {
            return;
        }

        var basePrefs = _meetingHost?.GetRuntimeSnapshot().Preferences ?? _settings.Preferences.EffectiveMeetings;
        var prefs = CaptureSummaryFieldsFromView(view)(basePrefs);
        ApplyMeetingSummarySettingsCard(prefs);
    }

    internal void RefreshMeetingEgMCard(PolishProvider? selectedProviderOverride = null)
    {
        var view = _meetingsPageView;
        if (view is null)
        {
            return;
        }

        var state = CurrentEgMModelState();
        var selectedProvider = selectedProviderOverride ?? SelectedMeetingSummaryProvider();
        var showCard = selectedProvider == PolishProvider.EgM ||
            (!state.IsRamSupported && _isMeetingSummaryChoicesOpen);
        if (!showCard)
        {
            view.MeetingSummaryEgMCard.Visibility = Visibility.Collapsed;
            return;
        }

        var otherDownloadInFlight = _isOtherModelDownloadForEgM || _activeEgOneDownloadModelId is not null;
        var card = MeetingEgMCardPresentation.Describe(
            state,
            otherDownloadInFlight: otherDownloadInFlight,
            isRemoving: _isRemovingEgM);

        view.MeetingSummaryEgMCard.Visibility = Visibility.Visible;
        view.MeetingSummaryEgMTitleText.Text = card.Title;
        view.MeetingSummaryEgMSubtitleText.Text = card.Subtitle;
        view.MeetingSummaryEgMSpecsText.Text = card.SpecsText;
        view.MeetingSummaryEgMStatusChipText.Text = card.StatusText;
        ApplySummaryChipStyle(view.MeetingSummaryEgMStatusChip, card.ChipStyleKey);
        ApplySummaryChipStyle(view.MeetingSummaryEgMStatusChipText, card.ChipTextStyleKey);
        if (MeetingSummaryEgMDetailText is not null)
        {
            SetLiveText(MeetingSummaryEgMDetailText, card.StatusDetail);
        }

        view.MeetingSummaryEgMProgress.Value = card.DownloadPercent;
        view.MeetingSummaryEgMProgressText.Text = card.ProgressText;
        view.MeetingSummaryEgMProgressRow.Visibility = card.ShowProgress
            ? Visibility.Visible
            : Visibility.Collapsed;

        view.MeetingSummaryEgMDownloadButton.Content = card.DownloadButtonText;
        view.MeetingSummaryEgMDownloadButton.IsEnabled = card.DownloadButtonEnabled;
        view.MeetingSummaryEgMDownloadButton.Visibility = card.ShowDownloadButton
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutomationProperties.SetName(view.MeetingSummaryEgMDownloadButton, card.DownloadButtonAccessibleName);

        view.MeetingSummaryEgMCancelButton.Content = card.CancelButtonText;
        view.MeetingSummaryEgMCancelButton.Visibility = card.ShowCancelButton
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutomationProperties.SetName(view.MeetingSummaryEgMCancelButton, card.CancelButtonAccessibleName);

        view.MeetingSummaryEgMRemoveButton.Content = card.RemoveButtonText;
        view.MeetingSummaryEgMRemoveButton.IsEnabled = card.RemoveButtonEnabled && !_isRemovingEgM;
        view.MeetingSummaryEgMRemoveButton.Visibility = card.ShowRemoveButton
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutomationProperties.SetName(view.MeetingSummaryEgMRemoveButton, card.RemoveButtonAccessibleName);

        view.MeetingSummaryEgMActionsPanel.Visibility =
            card.ShowDownloadButton || card.ShowCancelButton || card.ShowRemoveButton
                ? Visibility.Visible
                : Visibility.Collapsed;

        AutomationProperties.SetName(view.MeetingSummaryEgMCard, card.AutomationName);

        if (MeetingSummaryEgMNoticeText is not null)
        {
            SetLiveRegion(
                MeetingSummaryEgMNoticeText,
                _latestEgMNotice ?? string.Empty,
                string.IsNullOrWhiteSpace(_latestEgMNotice)
                    ? Visibility.Collapsed
                    : Visibility.Visible);
        }
    }

    internal void MeetingSummaryProviderComboBox_DropDownOpened(object sender, object e)
    {
        var view = _meetingsPageView;
        if (view is null || _shuttingDownProductWindows)
        {
            return;
        }

        var egmIndex = MeetingSummaryEngineCatalog.IndexFor(PolishProvider.EgM);
        var ramSupported = CurrentEgMModelState().IsRamSupported;
        if (view.MeetingSummaryProviderComboBox.ContainerFromIndex(egmIndex) is ComboBoxItem item)
        {
            item.IsEnabled = ramSupported;
        }
    }

    private bool TryRejectUnsupportedEgMSelection(PolishProvider selectedProvider)
    {
        if (selectedProvider != PolishProvider.EgM ||
            CurrentEgMModelState().IsRamSupported ||
            _meetingsPageView is not { } view ||
            _meetingHost is null)
        {
            return false;
        }

        var saved = _meetingHost.GetRuntimeSnapshot().Preferences;
        var revertProvider = saved.SummaryProvider == PolishProvider.EgM
            ? PolishProvider.None
            : saved.SummaryProvider;
        _isUpdatingMeetingControls = true;
        try
        {
            view.MeetingSummaryProviderComboBox.SelectedIndex =
                MeetingSummaryEngineCatalog.IndexFor(revertProvider);
            ShowSavedSetting(
                view.MeetingSummaryModelBox,
                revertProvider == saved.SummaryProvider
                    ? saved.SummaryModelId
                    : saved.RememberedSummaryModel(revertProvider));
            UpdateSummaryEngineFieldVisibility(revertProvider);
        }
        finally
        {
            _isUpdatingMeetingControls = false;
        }

        ShowEgMNotice(Loc.T("Requires 16 GB memory on this PC. Choose another summary engine."));
        RefreshMeetingEgMCard(revertProvider);
        ApplyMeetingSummarySettingsCard(saved with { SummaryProvider = revertProvider });
        return true;
    }

    internal void MeetingSummaryEgMDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        ShowEgMNotice(string.Empty);
        if (!CurrentEgMModelState().IsRamSupported)
        {
            ShowEgMNotice(Loc.T("Requires 16 GB memory"));
            RefreshMeetingEgMCard();
            return;
        }

        EgMModelDownloadRequested?.Invoke();
    }

    internal void MeetingSummaryEgMCancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        EgMModelDownloadCancelRequested?.Invoke();
    }

    internal async void MeetingSummaryEgMRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDownProductWindows || _isRemovingEgM)
        {
            return;
        }

        ShowEgMNotice(string.Empty);
        var state = CurrentEgMModelState();
        var confirmation = MeetingEgMCardPresentation.DescribeRemovalDialog(state.BundleSizeText);
        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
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
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary ||
            _shuttingDownProductWindows)
        {
            return;
        }

        _isRemovingEgM = true;
        _meetingSummaries.CancelProvider(PolishProvider.EgM);

        RefreshMeetingEgMCard();
        EgMModelRemoveRequested?.Invoke();
    }
}
