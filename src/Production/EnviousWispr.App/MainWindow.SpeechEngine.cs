using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App;

/// <summary>Speech recognition engine cards, model/graphics delivery, Live Preview controls, and language-lock offers.</summary>
public sealed partial class MainWindow
{
    /// <summary>The language code the pill is currently offering to pin, or null when it offers none.</summary>
    private string? _offeredLanguageCode;

    private string _selectedWhisperLanguage = LanguageCatalog.AutomaticCode;

    /// <summary>Notices a language being spoken over and over, and offers to pin it.</summary>
    /// <remarks>
    /// IT LIVES HERE BECAUSE THE ANSWER HAS TO BE WRITTEN DOWN, and this is where the settings and
    /// the one save path are. Owning it from the app meant the count of offers already made could be
    /// read at launch and never updated, so the promise to stop after three lasted only until the
    /// next relaunch.
    /// </remarks>
    private readonly LanguageLockSuggester _languageSuggestions;

    /// <summary>True while a pin started from the pill is still being written.</summary>
    private bool _lockingLanguage;

    private FinalAsrEngine? _lastActiveEngine;

    /// <summary>The person asked for the speech model this build pins to be downloaded.</summary>
    public event Action? ModelDownloadRequested;

    /// <summary>The person asked for the running download to stop.</summary>
    public event Action? ModelDownloadCancelRequested;

    /// <summary>The person asked to download the Parakeet or Whisper final speech model.</summary>
    public event Action<FinalAsrEngine>? SpeechEngineDownloadRequested;

    /// <summary>The person confirmed removing the Parakeet or Whisper final speech model.</summary>
    public event Action<FinalAsrEngine>? SpeechEngineRemoveRequested;

    /// <summary>Returns whether dictation or file transcription currently holds the engine.</summary>
    public Func<bool>? IsSpeechEngineBusy { get; set; }

    private SpeechEngineModelState _parakeetModelState = SpeechEngineModelState.Unknown(EnginePolishPresentation.ParakeetBundleSizeLabel);
    private SpeechEngineModelState _whisperModelState = SpeechEngineModelState.Unknown(EnginePolishPresentation.WhisperBundleSizeLabel);
    private FinalAsrEngine? _activeSpeechDownloadEngine;
    private bool _activeEngineCardPointerOver;
    private bool _activeLivePreviewCardPointerOver;

    /// <summary>The person asked for the 190 MB Whisper Live Preview model to be downloaded (#127).</summary>
    public event Action? PreviewModelDownloadRequested;

    /// <summary>The person asked for the downloaded Whisper Live Preview model to be removed (#127).</summary>
    public event Action? PreviewModelRemoveRequested;

    private bool _livePreviewParakeetInstalled = true;
    private bool _livePreviewWhisperInstalled;
    private bool _livePreviewCanRemoveWhisper;
    private SpeechModelDelivery _livePreviewWhisperDeliveryStage = SpeechModelDelivery.Unknown;
    private double? _livePreviewWhisperDownloadPercent;
    private string? _livePreviewWhisperDeliveryDetail;
    private LivePreviewActionKind _livePreviewActionKind = LivePreviewActionKind.None;

    /// <summary>The person asked for the NVIDIA graphics runtime to be downloaded.</summary>
    public event Action? GraphicsRuntimeDownloadRequested;

    /// <summary>The person asked for the running graphics runtime download to stop.</summary>
    public event Action? GraphicsRuntimeDownloadCancelRequested;

    /// <summary>The person asked for the NVIDIA graphics runtime pack to be removed.</summary>
    public event Action? GraphicsRuntimeRemoveRequested;

    /// <summary>Shows where the words went, and asks about the language if this is the moment to.</summary>
    /// <remarks>
    /// ONE ENTRY POINT SO THE PILL CANNOT BE SET TWICE. The offer takes the pill INSTEAD of the
    /// delivery sentence rather than after it, and it carries that sentence along when the sentence
    /// had a pill of its own, so somebody who asked for the clipboard is still told the text went to
    /// the clipboard. Onboarding and the offer read where the words went from the delivery, never
    /// from the pill: a landed paste raises no pill at all.
    /// </remarks>
    public bool ShowRemoteDesktopDiscoveryForDelivery(DeliveryReport delivered)
    {
        ArgumentNullException.ThrowIfNull(delivered);
        ObserveDeliveryForOnboarding(delivered.Landing);
        if (_overlayWindow.IsPreviewVisible)
        {
            return false;
        }

        SetSessionStatus(DictationStatus.RemoteDesktopDiscovery(delivered.RemoteDesktopAppName));
        return true;
    }

    public void ReportDeliveryAndMaybeOfferLanguage(DeliveryReport delivered, string? detectedLanguage)
    {
        ObserveDeliveryForOnboarding(delivered.Landing);
        var offer = delivered.InvitesLanguageOffer
            ? _languageSuggestions.Observe(
                detectedLanguage,
                _settings.Preferences.Dictation.WhisperLanguage,
                _settings.Preferences.Dictation.FinalEngine,
                delivered.DetectedLanguageConfidence,
                delivered.DetectedLanguageMargin)
            : null;
        if (offer is null)
        {
            SetSessionStatus(delivered.Status());
            return;
        }

        ShowLanguageLockOffer(offer, delivered);

        // WRITTEN DOWN THE MOMENT IT IS SHOWN, not when it is answered. Most offers are never
        // answered at all - the pill lapses - and that is exactly the case the count exists to
        // limit, so waiting for an answer would record only the offers that did not need recording.
        _ = RememberLanguageOffersAsync();
    }

    private async Task RememberLanguageOffersAsync()
    {
        var history = _languageSuggestions.OfferHistory;
        if (string.Equals(_settings.LanguageOfferHistory, history, StringComparison.Ordinal))
        {
            return;
        }

        // NO NOTICE ON FAILURE, DELIBERATELY. Nobody asked for this write and nobody is waiting on
        // it; the worst a lost one costs is being asked about a language once more than intended,
        // which is quieter than an error about bookkeeping over somebody's work.
        await UpdateSettingsAsync(current => current with { LanguageOfferHistory = history })
            .ConfigureAwait(true);
    }

    /// <summary>Offers to pin the language the app keeps hearing.</summary>
    /// <remarks>
    /// THE OFFERED LANGUAGE IS REMEMBERED HERE RATHER THAN CARRIED ON THE BUTTON, because the pill's
    /// vocabulary names intents and a language code in it would tie the overlay to the list of
    /// languages the settings page happens to hold.
    /// </remarks>
    private void ShowLanguageLockOffer(LanguageLockOffer offer, DeliveryReport delivered)
    {
        ArgumentNullException.ThrowIfNull(offer);
        _offeredLanguageCode = offer.LanguageCode;
        var (question, action) = offer.Kind == LanguageOfferKind.AskToLock
            ? ($"Detected {offer.DisplayName}. Lock it?",
                new PillAction(
                    "Lock",
                    PillActionKind.LockDetectedLanguage,
                    $"Always use {offer.DisplayName} for speech recognition"))
            : ($"Detected {offer.DisplayName}. This can be changed in Settings.",
                new PillAction(
                    "Open settings",
                    PillActionKind.OpenTranscriptionSettings,
                    "Open transcription settings"));

        // THE OFFER TAKES THE PILL, SO IT HAS TO CARRY WHAT THE PILL WOULD HAVE SAID. Where the
        // words went is not always the same sentence: somebody using the clipboard setting was told
        // "Copied to your clipboard", and replacing that with a question about languages leaves them
        // believing the text was inserted into the window in front of them. A landed paste had no
        // pill, so the question stands alone.
        SetSessionStatus(DictationStatus.Suggestion(delivered.SuggestionText(question), action));
    }

    /// <summary>Saves the language the pill offered, and tells the app it was taken.</summary>
    /// <remarks>
    /// THE OFFER IS HELD UNTIL THE SAVE SUCCEEDS. Clearing it first meant a save that failed left
    /// nothing: the pill was already gone, the setting was unchanged, and the only report was an
    /// InfoBar inside a window that is usually not on screen when somebody dictates. A guard rather
    /// than the cleared field is what stops a second press starting a second save.
    /// </remarks>
    private async void LockOfferedLanguage()
    {
        var languageCode = _offeredLanguageCode;
        if (string.IsNullOrWhiteSpace(languageCode) || _lockingLanguage)
        {
            return;
        }

        _lockingLanguage = true;
        try
        {
            await LockLanguageAsync(languageCode).ConfigureAwait(true);
        }
        finally
        {
            _lockingLanguage = false;
        }
    }

    private async Task LockLanguageAsync(string languageCode)
    {
        var displayName = LanguageLockSuggester.DisplayName(languageCode);
        if (await TrySaveAsync(
            current => current with
            {
                RecentLanguages = LanguageCatalog.RecordRecentLanguage(current.RecentLanguages, languageCode),
                Preferences = current.Preferences with
                {
                    Dictation = current.Preferences.Dictation with { WhisperLanguage = languageCode },
                },
            },
            "Language pinned",
            $"Recognition will use {displayName}.").ConfigureAwait(true))
        {
            _offeredLanguageCode = null;
            _languageSuggestions.Accepted(languageCode);
            await RememberLanguageOffersAsync().ConfigureAwait(true);
            return;
        }

        // THE PILL SAYS SO, BECAUSE THE PILL IS WHERE THEY WERE LOOKING. A settings page notice is
        // the right place for a save somebody started on the settings page; this one started on an
        // overlay over their work, and a button that appears to do nothing is worse than no button.
        SetSessionStatus(DictationStatus.Warning(
            $"{displayName} could not be pinned. Open Dictation Settings "
                + "to set it there."));
    }

    internal void LivePreviewToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isApplyingSettings)
        {
            UpdatePillDesignControls();
            RefreshLivePreviewSectionPresentation();
        }
    }

    internal void ChangeLivePreviewEngineButton_Click(object sender, RoutedEventArgs e) =>
        SetLivePreviewEngineChooserOpen(LivePreviewChooserPanel?.Visibility != Visibility.Visible);

    internal void ActiveLivePreviewEngineSummaryCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (TryOpenDisclosureSummaryCard(
                e.OriginalSource,
                ActiveLivePreviewEngineSummaryCard,
                LivePreviewChooserPanel,
                ChangeLivePreviewEngineButton,
                _activeLivePreviewCardPointerOver))
        {
            e.Handled = true;
        }
    }

    internal void ActiveLivePreviewEngineSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _activeLivePreviewCardPointerOver = true;
        UpdateActiveLivePreviewEngineSummaryCardVisual();
    }

    internal void ActiveLivePreviewEngineSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _activeLivePreviewCardPointerOver = false;
        UpdateActiveLivePreviewEngineSummaryCardVisual();
    }

    internal void ActiveLivePreviewEngineSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _activeLivePreviewCardPointerOver = false;
        UpdateActiveLivePreviewEngineSummaryCardVisual();
    }

    private void SetLivePreviewEngineChooserOpen(bool open) =>
        SetDisclosureChooserOpen(
            ActiveLivePreviewEngineSummaryCard,
            LivePreviewChooserPanel,
            ChangeLivePreviewEngineButton,
            open,
            _activeLivePreviewCardPointerOver);

    private void UpdateActiveLivePreviewEngineSummaryCardVisual() =>
        ApplyDisclosureSummaryCardVisual(
            ActiveLivePreviewEngineSummaryCard,
            LivePreviewChooserPanel,
            ChangeLivePreviewEngineButton,
            _activeLivePreviewCardPointerOver);

    internal async void LivePreviewEngineCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }

        RefreshLivePreviewSectionPresentation();
        if (ReferenceEquals(sender, LivePreviewWhisperEngineCard)
            && LivePreviewWhisperEngineCard?.IsChecked == true
            && !_livePreviewWhisperInstalled
            && _livePreviewWhisperDeliveryStage is not (SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating)
            && IsSpeechEngineBusy?.Invoke() != true)
        {
            PreviewModelDownloadRequested?.Invoke();
        }

        await TriggerAutoSaveAsync().ConfigureAwait(true);
    }

    internal void DownloadLivePreviewWhisperButton_Click(object sender, RoutedEventArgs e) =>
        PreviewModelDownloadRequested?.Invoke();

    internal void CancelLivePreviewWhisperDownloadButton_Click(object sender, RoutedEventArgs e) =>
        ModelDownloadCancelRequested?.Invoke();

    internal async void RemoveLivePreviewWhisperButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing)
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowMessage(
                "Finish dictation first",
                EnginePolishPresentation.RemovalBlockedBusyNotice,
                InfoBarSeverity.Warning);
            return;
        }

        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var confirmation = LivePreviewSettingsPresentation.DescribeWhisperRemovalDialog(
            whisperSelected: LivePreviewWhisperEngineCard?.IsChecked == true,
            livePreviewEnabled: LivePreviewToggle?.IsOn == true,
            parakeetInstalled: _livePreviewParakeetInstalled);
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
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

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _session.Closing)
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowMessage(
                "Finish dictation first",
                EnginePolishPresentation.RemovalBlockedBusyNotice,
                InfoBarSeverity.Warning);
            return;
        }

        PreviewModelRemoveRequested?.Invoke();
    }

    internal void LivePreviewParakeetCardContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsTapFromNestedActionButton(e.OriginalSource) || _settings is null)
        {
            return;
        }

        if (LivePreviewParakeetEngineCard is not null && LivePreviewParakeetEngineCard.IsChecked != true)
        {
            LivePreviewParakeetEngineCard.IsChecked = true;
        }
    }

    internal void LivePreviewWhisperCardContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsTapFromNestedActionButton(e.OriginalSource) || _settings is null)
        {
            return;
        }

        if (LivePreviewWhisperEngineCard is not null && LivePreviewWhisperEngineCard.IsChecked != true)
        {
            LivePreviewWhisperEngineCard.IsChecked = true;
        }
    }

    internal void LivePreviewEngineCardsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (LivePreviewEngineCardsPanel is null || LivePreviewParakeetCardContainer is null || LivePreviewWhisperCardContainer is null ||
            LivePreviewParakeetCardColumn is null || LivePreviewWhisperCardColumn is null)
        {
            return;
        }

        var stacked = e.NewSize.Width < 540;
        if (stacked)
        {
            LivePreviewWhisperCardColumn.Width = new GridLength(0);
            Grid.SetRow(LivePreviewWhisperCardContainer, 1);
            Grid.SetColumn(LivePreviewWhisperCardContainer, 0);
        }
        else
        {
            LivePreviewWhisperCardColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(LivePreviewWhisperCardContainer, 0);
            Grid.SetColumn(LivePreviewWhisperCardContainer, 1);
        }
    }

    private int SelectedLivePreviewEngineIndex() =>
        LivePreviewWhisperEngineCard?.IsChecked == true
            ? 1
            : LivePreviewParakeetEngineCard?.IsChecked == true
                ? 0
                : -1;

    public void SetLivePreviewModelInventory(
        bool parakeetInstalled,
        bool whisperPreviewInstalled,
        bool canRemoveWhisperModel)
    {
        _livePreviewParakeetInstalled = parakeetInstalled;
        _livePreviewWhisperInstalled = whisperPreviewInstalled;
        _livePreviewCanRemoveWhisper = canRemoveWhisperModel;
        if (whisperPreviewInstalled)
        {
            _livePreviewWhisperDeliveryStage = SpeechModelDelivery.Installed;
            _livePreviewWhisperDownloadPercent = null;
            _livePreviewWhisperDeliveryDetail = null;
        }
        else if (_livePreviewWhisperDeliveryStage is SpeechModelDelivery.Installed or SpeechModelDelivery.Activating)
        {
            _livePreviewWhisperDeliveryStage = SpeechModelDelivery.Missing;
            _livePreviewWhisperDownloadPercent = null;
            _livePreviewWhisperDeliveryDetail = null;
        }

        RefreshLivePreviewSectionPresentation();
    }

    public void SetLivePreviewWhisperDelivery(ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        _livePreviewWhisperDeliveryStage = presentation.Stage;
        _livePreviewWhisperDownloadPercent = presentation.Percent;
        _livePreviewWhisperDeliveryDetail = presentation.Text;
        RefreshLivePreviewSectionPresentation();
    }

    private void RefreshLivePreviewSectionPresentation()
    {
        if (LivePreviewToggle is null || LivePreviewParakeetEngineCard is null || LivePreviewWhisperEngineCard is null)
        {
            return;
        }

        var selectedEngine = LivePreviewWhisperEngineCard.IsChecked == true
            ? LivePreviewEngineChoice.Whisper
            : LivePreviewEngineChoice.Parakeet;
        var presentation = LivePreviewSettingsPresentation.Present(
            LivePreviewToggle.IsOn,
            selectedEngine,
            _livePreviewParakeetInstalled,
            _livePreviewWhisperInstalled,
            _livePreviewWhisperDeliveryStage,
            _livePreviewWhisperDownloadPercent,
            _livePreviewWhisperDeliveryDetail,
            _livePreviewCanRemoveWhisper);

        LivePreviewReadyBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewWarningBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewErrorBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewOffBadgeText.Text = presentation.StatusBadgeText;

        LivePreviewReadyBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Ready ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewWarningBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Warning ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewErrorBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Error ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewOffBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Off ? Visibility.Visible : Visibility.Collapsed;

        var accentBrush = Application.Current.Resources["BrandAccentBrush"] as Brush;
        var dividerBrush = Application.Current.Resources["BrandDividerBrush"] as Brush;
        if (LivePreviewParakeetCardContainer is not null)
        {
            LivePreviewParakeetCardContainer.BorderBrush = presentation.ParakeetCard.IsSelected ? accentBrush : dividerBrush;
            LivePreviewParakeetCardContainer.BorderThickness = new Thickness(presentation.ParakeetCard.IsSelected ? 2 : 1);
        }

        if (LivePreviewWhisperCardContainer is not null)
        {
            LivePreviewWhisperCardContainer.BorderBrush = presentation.WhisperCard.IsSelected ? accentBrush : dividerBrush;
            LivePreviewWhisperCardContainer.BorderThickness = new Thickness(presentation.WhisperCard.IsSelected ? 2 : 1);
        }

        if (LivePreviewParakeetHeadlineText is not null)
        {
            SetLiveText(LivePreviewParakeetHeadlineText, presentation.ParakeetCard.StatusHeadline);
        }

        if (LivePreviewWhisperHeadlineText is not null)
        {
            SetLiveText(LivePreviewWhisperHeadlineText, presentation.WhisperCard.StatusHeadline);
        }

        SetLiveText(LivePreviewStatusDetailText, presentation.StatusDetailText);
        _livePreviewActionKind = presentation.ActionKind;
        if (LivePreviewActionButton is not null)
        {
            var hasAction = presentation.ActionKind != LivePreviewActionKind.None &&
                !string.IsNullOrWhiteSpace(presentation.ActionButtonText);
            LivePreviewActionButton.Content = presentation.ActionButtonText ?? string.Empty;
            LivePreviewActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateRecordingPillBlockerBanner(presentation);
        LivePreviewPrivacyText.Text = presentation.PrivacyReassuranceText;
        LivePreviewParakeetStatusText.Text = presentation.ParakeetCard.StatusText;
        LivePreviewWhisperStatusText.Text = presentation.WhisperCard.StatusText;

        LivePreviewWhisperDownloadProgress.Visibility = presentation.WhisperCard.ProgressPercent is null
            ? Visibility.Collapsed
            : Visibility.Visible;
        LivePreviewWhisperDownloadProgress.Value = presentation.WhisperCard.ProgressPercent ?? 0;

        DownloadLivePreviewWhisperButton.Content = presentation.WhisperCard.DownloadButtonText;
        DownloadLivePreviewWhisperButton.Visibility = presentation.WhisperCard.CanDownload
            ? Visibility.Visible
            : Visibility.Collapsed;
        CancelLivePreviewWhisperDownloadButton.Visibility = presentation.WhisperCard.CanCancel
            ? Visibility.Visible
            : Visibility.Collapsed;
        LivePreviewWhisperMoreButton.Visibility = presentation.WhisperCard.CanRemove
            ? Visibility.Visible
            : Visibility.Collapsed;
        RemoveLivePreviewWhisperMenuItem.IsEnabled = IsSpeechEngineBusy?.Invoke() != true;

        RefreshLivePreviewEngineSummaryCard(selectedEngine, presentation);
    }

    private void RefreshLivePreviewEngineSummaryCard(
        LivePreviewEngineChoice selectedEngine,
        LivePreviewSectionPresentation presentation)
    {
        var isWhisper = selectedEngine == LivePreviewEngineChoice.Whisper;
        if (ActiveLivePreviewEngineIcon is not null)
        {
            ActiveLivePreviewEngineIcon.Glyph = isWhisper ? "\uE774" : "\uE890";
        }

        if (ActiveLivePreviewEngineNameText is not null)
        {
            ActiveLivePreviewEngineNameText.Text = isWhisper
                ? "Whisper (Higher accuracy)"
                : "Parakeet (Fast - Default)";
        }

        ApplySpeechEngineChipBadge(
            ActiveLivePreviewEngineBadge,
            ActiveLivePreviewEngineBadgeText,
            isWhisper ? "99+ languages" : "Recommended",
            isRecommended: !isWhisper);

        if (ActiveLivePreviewEngineDescriptionText is not null)
        {
            ActiveLivePreviewEngineDescriptionText.Text = isWhisper
                ? "Multilingual live preview powered by local Whisper Small (190 MB)."
                : "Fast everyday live preview in 25 languages with 0 MB extra download.";
        }

        var (statusText, statusChipStyleKey, statusTextBrushKey) = isWhisper
            ? _livePreviewWhisperDeliveryStage switch
            {
                SpeechModelDelivery.Installed => (presentation.WhisperCard.StatusHeadline, "BrandSuccessChipStyle", "BrandSuccessBrush"),
                SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating => (presentation.WhisperCard.StatusHeadline, "BrandAccentChipStyle", "BrandAccentBrush"),
                SpeechModelDelivery.Failed => (presentation.WhisperCard.StatusHeadline, "BrandErrorChipStyle", "BrandErrorBrush"),
                _ => (presentation.WhisperCard.StatusHeadline, "BrandWarningChipStyle", "BrandWarningBrush"),
            }
            : (_livePreviewParakeetInstalled
                ? ("Included", "BrandSuccessChipStyle", "BrandSuccessBrush")
                : ("Needs Parakeet", "BrandWarningChipStyle", "BrandWarningBrush"));

        if (ActiveLivePreviewEngineStatusBadge is not null &&
            Application.Current.Resources[statusChipStyleKey] is Style chipStyle)
        {
            ActiveLivePreviewEngineStatusBadge.Style = chipStyle;
        }

        if (ActiveLivePreviewEngineStatusText is not null)
        {
            ActiveLivePreviewEngineStatusText.Text = statusText;
            if (Application.Current.Resources[statusTextBrushKey] is Brush brush)
            {
                ActiveLivePreviewEngineStatusText.Foreground = brush;
            }
        }

        UpdateActiveLivePreviewEngineSummaryCardVisual();
    }

    internal void LivePreviewActionButton_Click(object sender, RoutedEventArgs e)
    {
        switch (_livePreviewActionKind)
        {
            case LivePreviewActionKind.OpenEngineSettings:
                NavigateToDictationTab("engine");
                break;
            case LivePreviewActionKind.DownloadWhisper:
            case LivePreviewActionKind.RetryWhisperDownload:
                SetLivePreviewEngineChooserOpen(true);
                DownloadLivePreviewWhisperButton_Click(sender, e);
                break;
        }
    }

    private int SelectedFinalEngineRawIndex() =>
        ParakeetEngineCard?.IsChecked == true
            ? 0
            : WhisperEngineCard?.IsChecked == true
                ? 1
                : -1;

    private FinalAsrEngine SelectedFinalEngine() =>
        WhisperEngineCard is null
            ? (_settings?.Preferences.Dictation.FinalEngine ?? _lastActiveEngine ?? FinalAsrEngine.Parakeet)
            : WhisperEngineCard.IsChecked == true
                ? FinalAsrEngine.Whisper
                : FinalAsrEngine.Parakeet;

    private void SetSelectedFinalEngineCards(FinalAsrEngine selectedEngine)
    {
        if (ParakeetEngineCard is not null)
        {
            ParakeetEngineCard.IsChecked = selectedEngine == FinalAsrEngine.Parakeet;
        }

        if (WhisperEngineCard is not null)
        {
            WhisperEngineCard.IsChecked = selectedEngine == FinalAsrEngine.Whisper;
        }

        RenderSpeechEngineCards();
    }

    private FinalAsrEngine ResolveEngineFromCard(object sender) =>
        sender is RadioButton radio && ReferenceEquals(radio, WhisperEngineCard)
            ? FinalAsrEngine.Whisper
            : ReferenceEquals(sender, ParakeetEngineCard)
                ? FinalAsrEngine.Parakeet
                : SelectedFinalEngine();

    private void ApplySelectedEngineCard(FinalAsrEngine selectedEngine)
    {
        _lastActiveEngine = selectedEngine;
        SetSelectedFinalEngineCards(selectedEngine);
        UpdateActiveEngineDisplay(selectedEngine);
        UpdateHistoryStatusCards();
        ShowSpeechEngineNotice(string.Empty);
        _ = TriggerAutoSaveAsync();
    }

    internal void EngineCardChecked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        var selectedEngine = ResolveEngineFromCard(sender);
        if (_lastActiveEngine == selectedEngine)
        {
            RenderSpeechEngineCards();
            return;
        }

        ApplySelectedEngineCard(selectedEngine);
    }

    internal void EngineCardClicked(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings || _settings is null)
        {
            return;
        }

        var selectedEngine = ResolveEngineFromCard(sender);
        if (_lastActiveEngine == selectedEngine)
        {
            return;
        }

        ApplySelectedEngineCard(selectedEngine);
    }

    internal void ChangeEngineButton_Click(object sender, RoutedEventArgs e) =>
        SetEngineChooserOpen(EngineChooserPanel?.Visibility != Visibility.Visible);

    internal void ActiveEngineSummaryCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (TryOpenDisclosureSummaryCard(
                e.OriginalSource,
                ActiveEngineSummaryCard,
                EngineChooserPanel,
                ChangeEngineButton,
                _activeEngineCardPointerOver))
        {
            e.Handled = true;
        }
    }

    internal void ActiveEngineSummaryCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _activeEngineCardPointerOver = true;
        UpdateActiveEngineSummaryCardVisual();
    }

    internal void ActiveEngineSummaryCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _activeEngineCardPointerOver = false;
        UpdateActiveEngineSummaryCardVisual();
    }

    internal void ActiveEngineSummaryCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _activeEngineCardPointerOver = false;
        UpdateActiveEngineSummaryCardVisual();
    }

    private void SetEngineChooserOpen(bool open) =>
        SetDisclosureChooserOpen(
            ActiveEngineSummaryCard,
            EngineChooserPanel,
            ChangeEngineButton,
            open,
            _activeEngineCardPointerOver);

    private void UpdateActiveEngineSummaryCardVisual() =>
        ApplyDisclosureSummaryCardVisual(
            ActiveEngineSummaryCard,
            EngineChooserPanel,
            ChangeEngineButton,
            _activeEngineCardPointerOver);

    internal void ParakeetEngineCardContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsTapFromNestedActionButton(e.OriginalSource) || _settings is null)
        {
            return;
        }

        if (ParakeetEngineCard is not null && ParakeetEngineCard.IsChecked != true)
        {
            ParakeetEngineCard.IsChecked = true;
        }
    }

    internal void WhisperEngineCardContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsTapFromNestedActionButton(e.OriginalSource) || _settings is null)
        {
            return;
        }

        if (WhisperEngineCard is not null && WhisperEngineCard.IsChecked != true)
        {
            WhisperEngineCard.IsChecked = true;
        }
    }

    internal void EngineCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (EngineCardsGrid is null || ParakeetEngineCardContainer is null || WhisperEngineCardContainer is null ||
            ParakeetCardColumn is null || WhisperCardColumn is null)
        {
            return;
        }

        var stacked = e.NewSize.Width < 540;
        if (stacked)
        {
            WhisperCardColumn.Width = new GridLength(0);
            Grid.SetRow(WhisperEngineCardContainer, 1);
            Grid.SetColumn(WhisperEngineCardContainer, 0);
        }
        else
        {
            WhisperCardColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(WhisperEngineCardContainer, 0);
            Grid.SetColumn(WhisperEngineCardContainer, 1);
        }
    }

    internal void ParakeetDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        ShowSpeechEngineNotice(string.Empty);
        SpeechEngineDownloadRequested?.Invoke(FinalAsrEngine.Parakeet);
    }

    internal void WhisperDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        ShowSpeechEngineNotice(string.Empty);
        SpeechEngineDownloadRequested?.Invoke(FinalAsrEngine.Whisper);
    }

    internal async void ParakeetRemoveButton_Click(object sender, RoutedEventArgs e) =>
        await HandleSpeechEngineRemoveClickAsync(FinalAsrEngine.Parakeet).ConfigureAwait(true);

    internal async void WhisperRemoveButton_Click(object sender, RoutedEventArgs e) =>
        await HandleSpeechEngineRemoveClickAsync(FinalAsrEngine.Whisper).ConfigureAwait(true);

    private async Task HandleSpeechEngineRemoveClickAsync(FinalAsrEngine engine)
    {
        if (_session.Closing)
        {
            return;
        }

        ShowSpeechEngineNotice(string.Empty);
        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        var activeEngine = _settings?.Preferences.Dictation.FinalEngine ?? SelectedFinalEngine();
        var isSelectedFinalEngine = engine == activeEngine;
        var livePreviewUsesParakeet = _settings?.Preferences.LivePreviewEnabled == true &&
            (!_livePreviewWhisperInstalled || _settings.Preferences.LivePreviewEngine == LivePreviewEngineChoice.Parakeet);
        // THE RULE LIVES IN EnginePolishPresentation beside the dialog text it describes, so the
        // question and the words can never drift apart. The window still reads the settings.
        var requiresConfirm = EnginePolishPresentation.RequiresRemovalConfirmation(
            engine,
            livePreviewUsesParakeet,
            isSelectedFinalEngine);
        if (requiresConfirm)
        {
            if (Content?.XamlRoot is not { } xamlRoot)
            {
                return;
            }

            var confirmation = EnginePolishPresentation.DescribeActiveEngineRemovalDialog(
                engine,
                livePreviewUsesParakeet,
                isSelectedFinalEngine);
            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
                Title = confirmation.Title,
                Content = new TextBlock
                {
                    Text = confirmation.Message,
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = confirmation.ConfirmButtonText,
                CloseButtonText = confirmation.CancelButtonText,
                DefaultButton = ContentDialogButton.Close,
            };

            if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _session.Closing)
            {
                return;
            }
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        SpeechEngineRemoveRequested?.Invoke(engine);
    }

    public void SetSpeechEngineModels(
        SpeechEngineModelState parakeet,
        SpeechEngineModelState whisper,
        FinalAsrEngine? downloadingEngine)
    {
        ArgumentNullException.ThrowIfNull(parakeet);
        ArgumentNullException.ThrowIfNull(whisper);
        _parakeetModelState = parakeet;
        _whisperModelState = whisper;
        _activeSpeechDownloadEngine = downloadingEngine;
        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        SyncLiveInventoryToOnboarding();
    }

    public void SetSpeechEngineDelivery(FinalAsrEngine engine, ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        if (engine == FinalAsrEngine.Whisper)
        {
            _whisperModelState = _whisperModelState with
            {
                DeliveryStage = presentation.Stage,
                DownloadPercent = presentation.Percent,
                StatusDetail = presentation.Text,
            };
        }
        else
        {
            _parakeetModelState = _parakeetModelState with
            {
                DeliveryStage = presentation.Stage,
                DownloadPercent = presentation.Percent,
                StatusDetail = presentation.Text,
            };
        }

        _activeSpeechDownloadEngine = presentation.Stage == SpeechModelDelivery.Downloading
            ? engine
            : null;
        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        SyncLiveInventoryToOnboarding();
    }

    public void ShowSpeechEngineNotice(string message)
    {
        var normalized = message ?? string.Empty;
        _latestSpeechEngineNotice = normalized;
        if (SpeechEngineNoticeText is null || SpeechEngineNoticeBanner is null)
        {
            return;
        }

        SetLiveText(SpeechEngineNoticeText, normalized);
        SpeechEngineNoticeBanner.Visibility = string.IsNullOrWhiteSpace(normalized)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void RenderSpeechEngineCards()
    {
        var selectedEngine = SelectedFinalEngine();
        var recommendation = WindowsSetupRecommender.Recommend(BuildSetupHardwareSnapshot());
        var recommendedEngine = recommendation.Speech.PrimaryEngine;
        var recommendedBadge = recommendation.Speech.PrimaryLabel;
        var parakeetOtherInFlight = _activeSpeechDownloadEngine is not null && _activeSpeechDownloadEngine != FinalAsrEngine.Parakeet;
        var whisperOtherInFlight = _activeSpeechDownloadEngine is not null && _activeSpeechDownloadEngine != FinalAsrEngine.Whisper;
        var parakeetCard = EnginePolishPresentation.DescribeEngineCard(
            FinalAsrEngine.Parakeet,
            selectedEngine,
            _parakeetModelState,
            parakeetOtherInFlight,
            recommendedEngine,
            recommendedBadge);
        var whisperCard = EnginePolishPresentation.DescribeEngineCard(
            FinalAsrEngine.Whisper,
            selectedEngine,
            _whisperModelState,
            whisperOtherInFlight,
            recommendedEngine,
            recommendedBadge);

        if (ParakeetCardStatusText is not null)
        {
            SetLiveText(ParakeetCardStatusText, parakeetCard.StatusText);
        }

        if (WhisperCardStatusText is not null)
        {
            SetLiveText(WhisperCardStatusText, whisperCard.StatusText);
        }

        ApplySpeechEngineChipBadge(
            ParakeetEngineBadge,
            ParakeetEngineBadgeText,
            parakeetCard.BadgeText,
            parakeetCard.IsRecommended);
        ApplySpeechEngineChipBadge(
            WhisperEngineBadge,
            WhisperEngineBadgeText,
            whisperCard.BadgeText,
            whisperCard.IsRecommended);

        ApplySpeechEngineCardPresentation(
            parakeetCard,
            ParakeetEngineCardContainer,
            ParakeetCardSizeText,
            ParakeetCardDetailText,
            ParakeetCardProgress,
            ParakeetDownloadButton,
            ParakeetCancelButton,
            ParakeetRemoveButton);
        ApplySpeechEngineCardPresentation(
            whisperCard,
            WhisperEngineCardContainer,
            WhisperCardSizeText,
            WhisperCardDetailText,
            WhisperCardProgress,
            WhisperDownloadButton,
            WhisperCancelButton,
            WhisperRemoveButton);
    }

    private static void ApplySpeechEngineChipBadge(
        Border? badge,
        TextBlock? badgeText,
        string text,
        bool isRecommended)
    {
        if (badge is not null)
        {
            var chipKey = isRecommended ? "BrandAccentChipStyle" : "BrandNeutralChipStyle";
            if (Application.Current.Resources[chipKey] is Style chipStyle)
            {
                badge.Style = chipStyle;
            }
        }

        if (badgeText is not null)
        {
            badgeText.Text = text;
            var textKey = isRecommended ? "BrandAccentChipTextStyle" : "BrandNeutralChipTextStyle";
            if (Application.Current.Resources[textKey] is Style textStyle)
            {
                badgeText.Style = textStyle;
            }
        }
    }

    private static void ApplySpeechEngineCardPresentation(
        SpeechEngineCardPresentation card,
        Border? container,
        TextBlock? sizeText,
        TextBlock? detailText,
        ProgressBar? progressBar,
        Button? downloadButton,
        Button? cancelButton,
        Button? removeButton)
    {
        if (container is not null)
        {
            var accentBrush = Application.Current.Resources["BrandAccentBrush"] as Brush;
            var dividerBrush = Application.Current.Resources["BrandDividerBrush"] as Brush;
            container.BorderBrush = card.IsSelected ? accentBrush : dividerBrush;
            container.BorderThickness = new Thickness(card.IsSelected ? 2 : 1);
        }

        if (sizeText is not null)
        {
            sizeText.Text = card.BundleSizeText;
        }

        if (detailText is not null)
        {
            detailText.Text = card.StatusDetail ?? string.Empty;
            detailText.Visibility = string.IsNullOrWhiteSpace(card.StatusDetail)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (progressBar is not null)
        {
            progressBar.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
            progressBar.Value = card.DownloadPercent;
        }

        if (downloadButton is not null)
        {
            downloadButton.Content = card.DownloadButtonText;
            downloadButton.IsEnabled = card.DownloadButtonEnabled;
            downloadButton.Visibility = card.ShowDownloadButton ? Visibility.Visible : Visibility.Collapsed;
        }

        if (cancelButton is not null)
        {
            cancelButton.Visibility = card.ShowCancelButton ? Visibility.Visible : Visibility.Collapsed;
        }

        if (removeButton is not null)
        {
            removeButton.IsEnabled = card.RemoveButtonEnabled;
            removeButton.Visibility = card.ShowRemoveButton ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateActiveEngineDisplay(FinalAsrEngine? engineOverride = null)
    {
        var engine = engineOverride ?? SelectedFinalEngine();
        var recommendation = WindowsSetupRecommender.Recommend(BuildSetupHardwareSnapshot());
        var summary = EnginePolishPresentation.DescribeEngine(
            engine,
            recommendation.Speech.PrimaryEngine,
            recommendation.Speech.PrimaryLabel);

        if (ActiveEngineNameText is not null)
        {
            ActiveEngineNameText.Text = summary.Name;
        }

        ApplySpeechEngineChipBadge(
            ActiveEngineBadge,
            ActiveEngineBadgeText,
            summary.BadgeText,
            summary.IsRecommended);

        if (ActiveEngineDescriptionText is not null)
        {
            ActiveEngineDescriptionText.Text = summary.Description;
        }

        if (ActiveEngineIcon is not null)
        {
            ActiveEngineIcon.Glyph = summary.IconGlyph;
        }

        if (ActiveEngineStatusText is not null)
        {
            var activeState = engine == FinalAsrEngine.Whisper ? _whisperModelState : _parakeetModelState;
            var activeCard = EnginePolishPresentation.DescribeEngineCard(
                engine,
                engine,
                activeState,
                otherDownloadInFlight: false);
            ActiveEngineStatusText.Text = activeState.DeliveryStage == SpeechModelDelivery.Unknown
                ? "Checking..."
                : activeCard.StatusText;
        }

        if (WhisperLanguageRow is not null)
        {
            WhisperLanguageRow.Visibility = summary.ShowWhisperLanguage
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        RefreshLanguageControls(engine);
        UpdateSpeechEngineOptionsCardVisibility();
        UpdateActiveEngineSummaryCardVisual();
    }

    private EnglishSpelling SelectedEnglishSpelling() =>
        EnglishSpellingComboBox is null
            ? _settings?.Preferences.Dictation.EnglishSpelling ?? EnglishSpelling.American
            : EnglishSpellingComboBox.SelectedIndex == 1
                ? EnglishSpelling.British
                : EnglishSpelling.American;

    internal async void WhisperLanguageButton_Click(object sender, RoutedEventArgs e) =>
        await OpenLanguagePickerAsync().ConfigureAwait(true);

    internal async void PickParakeetLanguageButton_Click(object sender, RoutedEventArgs e) =>
        await OpenLanguagePickerAsync(FinalAsrEngine.Parakeet).ConfigureAwait(true);

    internal async void ResetLanguageToAutoButton_Click(object sender, RoutedEventArgs e) =>
        await ApplyPickedLanguageAsync(LanguageCatalog.AutomaticCode).ConfigureAwait(true);

    private async Task OpenLanguagePickerAsync(FinalAsrEngine? engineOverride = null)
    {
        if (_session.Closing || Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var dialog = new LanguagePickerDialog(
            engineOverride ?? SelectedFinalEngine(),
            _selectedWhisperLanguage,
            SelectedEnglishSpelling(),
            _settings?.RecentLanguages)
        {
            XamlRoot = xamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
        };

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) is not null &&
            !string.IsNullOrWhiteSpace(dialog.SelectedPickerCode))
        {
            await ApplyPickedLanguageAsync(dialog.SelectedPickerCode).ConfigureAwait(true);
        }
    }

    private async Task ApplyPickedLanguageAsync(string pickerCode)
    {
        if (_session.Closing || _settings is null)
        {
            return;
        }

        var (newLanguage, newSpelling) = LanguageCatalog.ApplyPickerSelection(
            pickerCode,
            SelectedEnglishSpelling());

        if (await UpdateSettingsAsync(current => current with
        {
            RecentLanguages = LanguageCatalog.RecordRecentLanguage(current.RecentLanguages, pickerCode),
            Preferences = current.Preferences with
            {
                Dictation = current.Preferences.Dictation with
                {
                    WhisperLanguage = newLanguage,
                    EnglishSpelling = newSpelling,
                },
            },
        }).ConfigureAwait(true))
        {
            _selectedWhisperLanguage = newLanguage;
            ApplySettingsToControls();
        }
    }

    private void RefreshLanguageControls(FinalAsrEngine? engineOverride = null)
    {
        var engine = engineOverride ?? SelectedFinalEngine();
        var spelling = SelectedEnglishSpelling();
        var displayName = LanguageCatalog.DisplayNameFor(_selectedWhisperLanguage, spelling);

        if (WhisperLanguageValueText is not null)
        {
            WhisperLanguageValueText.Text = displayName;
        }

        if (WhisperLanguageHelperText is not null)
        {
            WhisperLanguageHelperText.Text = engine == FinalAsrEngine.Parakeet
                ? "Choose Automatic detection, or pick one of Parakeet's 25 European languages to guide script recognition."
                : "Choose Automatic detection, or pick from 99+ languages to lock recognition to a single language.";
        }

        var unsupportedOnParakeet = engine == FinalAsrEngine.Parakeet &&
            !LanguageCatalog.IsSupported(FinalAsrEngine.Parakeet, _selectedWhisperLanguage);
        if (ParakeetLanguageUnsupportedCard is not null && ParakeetLanguageUnsupportedText is not null)
        {
            if (unsupportedOnParakeet)
            {
                ParakeetLanguageUnsupportedCard.Visibility = Visibility.Visible;
                SetLiveText(
                    ParakeetLanguageUnsupportedText,
                    $"{displayName} is saved for Whisper. Parakeet supports 25 European languages, so it is detecting automatically right now.");
            }
            else
            {
                ParakeetLanguageUnsupportedCard.Visibility = Visibility.Collapsed;
                SetLiveText(ParakeetLanguageUnsupportedText, string.Empty);
            }
        }
    }

    internal void CancelModelDownloadButton_Click(object sender, RoutedEventArgs e) =>
        ModelDownloadCancelRequested?.Invoke();

    internal void DownloadGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e) =>
        GraphicsRuntimeDownloadRequested?.Invoke();

    internal void CancelGraphicsRuntimeDownloadButton_Click(object sender, RoutedEventArgs e) =>
        GraphicsRuntimeDownloadCancelRequested?.Invoke();

    internal async void RemoveGraphicsRuntimeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Closing)
        {
            return;
        }

        ShowSpeechEngineNotice(string.Empty);
        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            Title = "Remove NVIDIA graphics support?",
            Content = new TextBlock
            {
                Text = "Removing this optional 1.3 GB speedup pack frees disk space. Whisper will keep working on your processor, and you can download graphics support again any time.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Remove",
            PrimaryButtonStyle = Application.Current.Resources["BrandDestructiveButtonStyle"] as Style,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary || _session.Closing)
        {
            return;
        }

        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.RemovalBlockedBusyNotice);
            return;
        }

        GraphicsRuntimeRemoveRequested?.Invoke();
    }

    /// <summary>
    /// Shows the standalone NVIDIA graphics runtime card when Whisper is selected on an NVIDIA PC, or hides it otherwise.
    /// </summary>
    /// <remarks>
    /// HIDDEN UNLESS IT APPLIES. Parakeet stays on CPU and non-NVIDIA PCs never see the card, while
    /// <paramref name="cudaRuntimeInstalled"/> preserves accurate CUDA availability for AI Polish.
    /// </remarks>
    public void SetGraphicsRuntimeDelivery(ModelDeliveryPresentation? presentation, bool? cudaRuntimeInstalled = null)
    {
        _hasGraphicsRuntimeSnapshot = true;
        _latestGraphicsRuntimeDelivery = presentation;
        _latestGraphicsRuntimeInstalled = cudaRuntimeInstalled;
        var previousCudaAvailable = _cudaRuntimeAvailable;
        _cudaRuntimeAvailable = cudaRuntimeInstalled ?? (presentation?.Stage == SpeechModelDelivery.Installed);
        if (!IsSettingsPageLoaded
            || GraphicsRuntimeCard is null
            || GraphicsRuntimeRow is null
            || GraphicsRuntimeOptionalBadge is null
            || GraphicsRuntimeStatusText is null
            || GraphicsRuntimeProgress is null
            || DownloadGraphicsRuntimeButton is null
            || CancelGraphicsRuntimeDownloadButton is null
            || RemoveGraphicsRuntimeButton is null)
        {
            return;
        }

        if (previousCudaAvailable != _cudaRuntimeAvailable)
        {
            RenderSpeechEngineCards();
            UpdateActiveEngineDisplay();
            UpdateEgOneCards();
        }

        if (presentation is null)
        {
            GraphicsRuntimeCard.Visibility = Visibility.Collapsed;
            GraphicsRuntimeRow.Visibility = Visibility.Collapsed;
            UpdateSpeechEngineOptionsCardVisibility();
            return;
        }

        GraphicsRuntimeCard.Visibility = Visibility.Visible;
        GraphicsRuntimeRow.Visibility = Visibility.Visible;
        GraphicsRuntimeOptionalBadge.Visibility = presentation.Stage == SpeechModelDelivery.Installed
            ? Visibility.Collapsed
            : Visibility.Visible;
        SetLiveText(GraphicsRuntimeStatusText, presentation.Text);
        GraphicsRuntimeProgress.Visibility = presentation.Percent is null ? Visibility.Collapsed : Visibility.Visible;
        GraphicsRuntimeProgress.Value = presentation.Percent ?? 0;
        DownloadGraphicsRuntimeButton.Visibility = presentation.CanDownload ? Visibility.Visible : Visibility.Collapsed;
        CancelGraphicsRuntimeDownloadButton.Visibility = presentation.CanCancel ? Visibility.Visible : Visibility.Collapsed;
        RemoveGraphicsRuntimeButton.Visibility = presentation.CanRemove ? Visibility.Visible : Visibility.Collapsed;
        UpdateSpeechEngineOptionsCardVisibility();
    }

    private void UpdateSpeechEngineOptionsCardVisibility()
    {
        if (SpeechEngineOptionsCard is null)
        {
            return;
        }

        var showWhisperLanguage = WhisperLanguageRow?.Visibility == Visibility.Visible;
        SpeechEngineOptionsCard.Visibility = showWhisperLanguage
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Forwards active speech-model delivery state to the onboarding flow (#92, #357).
    /// </summary>
    /// <remarks>
    /// Per-engine download progress and actions live inside each Engine card in EngineCardsGrid;
    /// forwarding the active presentation here keeps first-run onboarding tracking in sync.
    /// </remarks>
    public void SetModelDelivery(ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        ObserveModelForOnboarding(presentation);
    }

    private void SyncAppliedWhisperLanguageStatus(string? languageCode, EnglishSpelling spelling)
    {
        if (WhisperLanguageButton is null)
        {
            return;
        }

        var appliedLabel = LanguageCatalog.DisplayNameFor(languageCode, spelling);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(WhisperLanguageButton, appliedLabel);
    }
}
