using EnviousWispr.App.Pages.Settings;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Localization;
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

    // One entry for every listed speech model, so a new model needs no new field.
    private readonly Dictionary<FinalAsrEngine, SpeechEngineModelState> _speechModelStates = SpeechModels.All.ToDictionary(
        model => model.Engine,
        model => SpeechEngineModelState.Unknown(EnginePolishPresentation.DefaultBundleSizeLabel(model.Engine)));
    private FinalAsrEngine? _activeSpeechDownloadEngine;
    private bool _activeEngineCardPointerOver;
    private bool _activeLivePreviewCardPointerOver;

    /// <summary>The person asked for the 190 MB Whisper Live Preview model to be downloaded (#127).</summary>
    public event Action? PreviewModelDownloadRequested;

    /// <summary>The person asked for the downloaded Whisper Live Preview model to be removed (#127).</summary>
    public event Action? PreviewModelRemoveRequested;

    private bool _livePreviewParakeetInstalled = true;
    private bool _livePreviewNoSpeechModel;
    private bool _livePreviewWhisperInstalled;
    private bool _livePreviewCanRemoveWhisper;
    private SpeechModelDelivery _livePreviewWhisperDeliveryStage = SpeechModelDelivery.Unknown;
    private double? _livePreviewWhisperDownloadPercent;
    private string? _livePreviewWhisperDeliveryDetail;
    private LivePreviewActionKind _livePreviewActionKind = LivePreviewActionKind.None;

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
                delivered.DetectedLanguageConfidence)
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
        var name = LanguageScreenNames.InSentence(offer.LanguageCode, offer.DisplayName);
        var (question, action) = offer.Kind == LanguageOfferKind.AskToLock
            ? (Loc.Format("Detected {0}. Lock it?", name),
                new PillAction(
                    Loc.T("Lock"),
                    PillActionKind.LockDetectedLanguage,
                    Loc.Format("Always use {0} for speech recognition", name)))
            : (Loc.Format("Detected {0}. This can be changed in Settings.", name),
                new PillAction(
                    Loc.T("Open settings"),
                    PillActionKind.OpenTranscriptionSettings,
                    Loc.T("Open transcription settings")));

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
        var displayName = LanguageScreenNames.InSentence(languageCode, LanguageLockSuggester.DisplayName(languageCode));
        if (await TrySaveAsync(
            current => current with
            {
                RecentLanguages = LanguageCatalog.RecordRecentLanguage(current.RecentLanguages, languageCode),
                Preferences = current.Preferences with
                {
                    Dictation = current.Preferences.Dictation with { WhisperLanguage = languageCode },
                },
            },
            Loc.T("Language pinned"),
            Loc.Format("Recognition will use {0}.", displayName)).ConfigureAwait(true))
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
            Loc.Format("{0} could not be pinned. Open Dictation Settings to set it there.", displayName)));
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
        var download = ReferenceEquals(sender, LivePreviewWhisperEngineCard)
            && LivePreviewWhisperEngineCard?.IsChecked == true
            && !_livePreviewWhisperInstalled
            && _livePreviewWhisperDeliveryStage is not (SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating)
            && IsSpeechEngineBusy?.Invoke() != true;

        // Downloaded only once the choice is saved: a refused one puts the card back (#783).
        if (await TriggerAutoSaveAsync().ConfigureAwait(true) && download)
        {
            PreviewModelDownloadRequested?.Invoke();
        }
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
                Loc.T("Finish dictation first"),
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
        var meetingNote = MeetingRemovalNote(removed: null);
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            Title = confirmation.Title,
            Content = new TextBlock
            {
                Text = JoinSentences(confirmation.Message, meetingNote),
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
                Loc.T("Finish dictation first"),
                EnginePolishPresentation.RemovalBlockedBusyNotice,
                InfoBarSeverity.Warning);
            return;
        }

        // A refusal of the last press does not outlive this one.
        OperationInfoBar.IsOpen = false;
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
        _livePreviewInventoryKnown = true;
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
        RefreshMeetingTranscriptionTab();
    }

    public void ShowLivePreviewNotice(string message) =>
        ShowMessage(string.Empty, message, InfoBarSeverity.Warning);

    public void SetLivePreviewWhisperDelivery(ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        _livePreviewWhisperDeliveryStage = presentation.Stage;
        _livePreviewWhisperDownloadPercent = presentation.Percent;
        _livePreviewWhisperDeliveryDetail = presentation.Text;
        RefreshLivePreviewSectionPresentation();
        RefreshMeetingTranscriptionTab();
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
            _livePreviewCanRemoveWhisper,
            _livePreviewNoSpeechModel);

        LivePreviewReadyBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewWarningBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewErrorBadgeText.Text = presentation.StatusBadgeText;
        LivePreviewOffBadgeText.Text = presentation.StatusBadgeText;

        LivePreviewReadyBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Ready ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewWarningBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Warning ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewErrorBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Error ? Visibility.Visible : Visibility.Collapsed;
        LivePreviewOffBadge.Visibility = presentation.StatusTone == LivePreviewStatusTone.Off ? Visibility.Visible : Visibility.Collapsed;

        var accentBrush = ResolveWindowThemeBrush("BrandAccentBrush");
        var dividerBrush = ResolveWindowThemeBrush("BrandDividerBrush");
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
                ? Loc.T("Whisper (Higher accuracy)")
                : Loc.T("Parakeet (Fast - Default)");
        }

        ApplySpeechEngineChipBadge(
            ActiveLivePreviewEngineBadge,
            ActiveLivePreviewEngineBadgeText,
            isWhisper ? Loc.T("99+ languages") : Loc.T("Recommended"),
            isRecommended: !isWhisper);

        if (ActiveLivePreviewEngineDescriptionText is not null)
        {
            ActiveLivePreviewEngineDescriptionText.Text = isWhisper
                ? Loc.T("Multilingual live preview powered by local Whisper Small (190 MB).")
                : Loc.T("Fast everyday live preview in 25 languages with 0 MB extra download.");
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
                ? (Loc.T("Included"), "BrandSuccessChipStyle", "BrandSuccessBrush")
                : (Loc.T("Needs Parakeet"), "BrandWarningChipStyle", "BrandWarningBrush"));

        if (ActiveLivePreviewEngineStatusBadge is not null &&
            Application.Current.Resources[statusChipStyleKey] is Style chipStyle)
        {
            ActiveLivePreviewEngineStatusBadge.Style = chipStyle;
        }

        if (ActiveLivePreviewEngineStatusText is not null)
        {
            ActiveLivePreviewEngineStatusText.Text = statusText;
            ActiveLivePreviewEngineStatusText.Foreground = ResolveWindowThemeBrush(statusTextBrushKey);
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

    private SpeechModelRowView[] SpeechModelRows()
    {
        var view = _settingsPageView?.EngineSectionView;
        return view is null
            ? []
            : [view.ParakeetModelRow, view.CohereLargeModelRow, view.CohereSmallModelRow, view.WhisperModelRow];
    }

    // No row checked means the page is not built yet: keep the saved model, never replace it.
    private FinalAsrEngine SelectedFinalEngine() =>
        SpeechModelRows().FirstOrDefault(row => row.IsChosen)?.Engine
            ?? _settings?.Preferences.Dictation.FinalEngine ?? _lastActiveEngine ?? FinalAsrEngine.Parakeet;

    private Task<bool> ApplySelectedEngineCard(FinalAsrEngine selectedEngine)
    {
        _lastActiveEngine = selectedEngine;
        RenderSpeechEngineCards(selectedEngine);
        UpdateActiveEngineDisplay(selectedEngine);
        UpdateHistoryStatusCards();
        ShowSpeechEngineNotice(string.Empty);
        return TriggerAutoSaveAsync();
    }

    /// <summary>
    /// A model already on this PC is used from the next recording. One that is not starts its download,
    /// and the model that is running keeps taking dictation until the new one is ready.
    /// </summary>
    internal async void SpeechModelChosen(FinalAsrEngine engine)
    {
        if (_renderingSpeechModels || _isApplyingSettings || _settings is null || _lastActiveEngine == engine)
        {
            return;
        }

        var state = ModelStateFor(engine);
        var previous = _lastActiveEngine ?? _settings.Preferences.Dictation.FinalEngine;
        var notice = state.IsInstalled
            ? null
            : state.DeliveryStage == SpeechModelDelivery.CannotDownload
                ? Loc.T("This build cannot download this speech model. Reinstall EnviousWispr.")
                : _activeSpeechDownloadEngine is { } busy && busy != engine
                    ? Loc.T("Finish or cancel the current download first.")
                    : null;
        if (notice is not null)
        {
            RenderSpeechEngineCards(previous);
            ShowSpeechEngineNotice(notice);
            return;
        }

        // Downloaded only once the choice is saved: a refused one puts the card back (#783).
        if (await ApplySelectedEngineCard(engine).ConfigureAwait(true) &&
            !state.IsInstalled && state.CanDownload && _activeSpeechDownloadEngine != engine)
        {
            SpeechEngineDownloadRequested?.Invoke(engine);
        }
    }

    internal void SpeechModelDownload(FinalAsrEngine engine)
    {
        ShowSpeechEngineNotice(string.Empty);
        SpeechEngineDownloadRequested?.Invoke(engine);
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
        var isRunningStandIn = !isSelectedFinalEngine &&
            _latestEngineReadiness == SpeechEngineReadiness.Ready &&
            _latestEngineReadinessEngine == engine;
        var requiresConfirm = EnginePolishPresentation.RequiresRemovalConfirmation(
            engine,
            livePreviewUsesParakeet,
            isSelectedFinalEngine || isRunningStandIn);
        var meetingNote = MeetingRemovalNote(engine);
        if (requiresConfirm || meetingNote is not null)
        {
            if (Content?.XamlRoot is not { } xamlRoot)
            {
                return;
            }

            var confirmation = !requiresConfirm
                ? EnginePolishPresentation.DescribeMeetingModelRemovalDialog(engine, meetingNote!)
                : isRunningStandIn
                ? EnginePolishPresentation.DescribeRunningModelRemovalDialog(engine)
                : EnginePolishPresentation.DescribeActiveEngineRemovalDialog(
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
                    Text = requiresConfirm ? JoinSentences(confirmation.Message, meetingNote) : confirmation.Message,
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = confirmation.ConfirmButtonText,
                PrimaryButtonStyle = (Style)Application.Current.Resources["BrandDestructiveButtonStyle"],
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
        IReadOnlyDictionary<FinalAsrEngine, SpeechEngineModelState> states,
        FinalAsrEngine? downloadingEngine)
    {
        ArgumentNullException.ThrowIfNull(states);
        foreach (var (engine, state) in states)
        {
            _speechModelStates[engine] = state;
        }

        _activeSpeechDownloadEngine = downloadingEngine;
        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        RefreshTranscribeFilePage();
        RefreshMeetingTranscriptionTab();
        SyncLiveInventoryToOnboarding();
    }

    private SpeechEngineModelState ModelStateFor(FinalAsrEngine engine) => _speechModelStates[engine];

    public void SetSpeechEngineDelivery(FinalAsrEngine engine, ModelDeliveryPresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        var next = ModelStateFor(engine) with
        {
            DeliveryStage = presentation.Stage,
            DownloadPercent = presentation.Percent,
            StatusDetail = presentation.Text,
        };
        _speechModelStates[engine] = next;

        _activeSpeechDownloadEngine = presentation.Stage == SpeechModelDelivery.Downloading
            ? engine
            : null;
        RenderSpeechEngineCards();
        UpdateActiveEngineDisplay();
        RefreshTranscribeFilePage();
        RefreshMeetingTranscriptionTab();
        SyncLiveInventoryToOnboarding();
    }

    public void ShowSpeechEngineNotice(string message)
    {
        var normalized = message ?? string.Empty;
        _latestSpeechEngineNotice = normalized;
        RefreshMeetingTranscriptionTab();
        if (SpeechEngineNoticeText is null || SpeechEngineNoticeBanner is null)
        {
            return;
        }

        // A card short on memory is said whenever nothing more urgent is, until it is not short.
        var shown = string.IsNullOrWhiteSpace(normalized) ? _graphicsMemoryNotice : normalized;
        SetLiveText(SpeechEngineNoticeText, shown);
        SpeechEngineNoticeBanner.Visibility = string.IsNullOrWhiteSpace(shown)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private string _graphicsMemoryNotice = string.Empty;

    /// <summary>The standing sentence about a card short on memory, or null to take it down (#549).</summary>
    public void ShowGraphicsMemoryNotice(string? notice)
    {
        _graphicsMemoryNotice = notice ?? string.Empty;
        ShowSpeechEngineNotice(_latestSpeechEngineNotice ?? string.Empty);
    }

    private bool _renderingSpeechModels;

    private void RenderSpeechEngineCards(FinalAsrEngine? selected = null)
    {
        var selectedEngine = selected ?? SelectedFinalEngine();
        var installedBytes = 0L;
        _renderingSpeechModels = true;
        try
        {
            foreach (var row in SpeechModelRows())
            {
                var state = ModelStateFor(row.Engine);
                var card = EnginePolishPresentation.DescribeEngineCard(
                    row.Engine,
                    selectedEngine,
                    state,
                    _activeSpeechDownloadEngine is not null && _activeSpeechDownloadEngine != row.Engine);
                row.Show(
                    card,
                    EnginePolishPresentation.WaitTimeText(row.Engine, state.RunsOnGraphics),
                    ResolveWindowThemeBrush("BrandAccentLightBrush"),
                    ResolveWindowThemeBrush("BrandAccentBrush"),
                    ResolveWindowThemeBrush("BrandDividerBrush"));
                if (state.IsInstalled)
                {
                    installedBytes += EnginePolishPresentation.ModelBytes(row.Engine);
                }
            }
        }
        finally
        {
            _renderingSpeechModels = false;
        }

        if (SpeechModelFootnoteText is not null)
        {
            SpeechModelFootnoteText.Text = EnginePolishPresentation.SpeechModelFootnote(installedBytes);
        }

        RenderRemoveSpeechModelMenu();
    }

    private void RenderRemoveSpeechModelMenu()
    {
        if (RemoveSpeechModelButton is null || RemoveSpeechModelFlyout is null)
        {
            return;
        }

        RemoveSpeechModelFlyout.Items.Clear();
        foreach (var model in SpeechModels.All)
        {
            var state = ModelStateFor(model.Engine);
            if (!state.IsInstalled || !state.CanRemove)
            {
                continue;
            }

            var item = new MenuFlyoutItem
            {
                Text = Loc.Format("Remove {0}", model.Name),
                IsEnabled = _activeSpeechDownloadEngine is null,
            };
            var engine = model.Engine;
            item.Click += async (_, _) => await HandleSpeechEngineRemoveClickAsync(engine).ConfigureAwait(true);
            RemoveSpeechModelFlyout.Items.Add(item);
        }

        RemoveSpeechModelButton.Visibility = RemoveSpeechModelFlyout.Items.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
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
            var activeState = ModelStateFor(engine);
            var activeCard = EnginePolishPresentation.DescribeEngineCard(
                engine,
                engine,
                activeState,
                otherDownloadInFlight: false);
            ActiveEngineStatusText.Text = activeState.DeliveryStage == SpeechModelDelivery.Unknown
                ? Loc.T("Checking...")
                : activeCard.StatusText;
        }

        if (WhisperLanguageRow is not null)
        {
            WhisperLanguageRow.Visibility = summary.ShowWhisperLanguage
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        RefreshLanguageControls();
        UpdateSpeechEngineOptionsCardVisibility();
        UpdateActiveEngineSummaryCardVisual();
        UpdateSpeechLoadRetry();
    }

    // "Try again" was pressed and that load has not ended. Ref: #755.
    private bool _speechRetryAsked;

    /// <summary>The page's word on a speech model that did not load, and the button that loads it again (#755).</summary>
    private void UpdateSpeechLoadRetry()
    {
        if (RetrySpeechEngineButton is null || ActiveEngineLoadText is null)
        {
            return;
        }

        var loading = _speechRetryAsked && _latestEngineReadiness != SpeechEngineReadiness.Ready;
        var shown = (loading || _latestEngineReadiness == SpeechEngineReadiness.Unavailable) &&
            _activeSpeechDownloadEngine is null
                ? Visibility.Visible
                : Visibility.Collapsed;
        RetrySpeechEngineButton.Visibility = shown;
        RetrySpeechEngineButton.IsEnabled = !loading;
        SetLiveRegion(
            ActiveEngineLoadText,
            loading ? Loc.T("Loading the speech model") : Loc.T("Local transcription could not start"),
            shown);
    }

    internal void RetrySpeechEngineButton_Click(object sender, RoutedEventArgs e)
    {
        // Loading again replaces the engine: never under a dictation, and never by stopping a download.
        if (IsSpeechEngineBusy?.Invoke() == true)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.SpeechRetryBlockedBusyNotice);
            return;
        }

        if (_activeSpeechDownloadEngine is not null || _activeEgOneDownloadModelId is not null)
        {
            ShowSpeechEngineNotice(EnginePolishPresentation.ModelDeliveryBusyNotice);
            return;
        }

        if (_speechRetryAsked)
        {
            return;
        }

        ShowSpeechEngineNotice(string.Empty);
        _speechRetryAsked = true;
        UpdateSpeechLoadRetry();
        TranscriptionRetryRequested?.Invoke();
    }

    /// <summary>A load asked for again has ended, however it ended.</summary>
    public void EndSpeechRetry()
    {
        _speechRetryAsked = false;
        UpdateSpeechLoadRetry();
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
        await OpenLanguagePickerAsync(LanguageEngine()).ConfigureAwait(true);

    internal async void ResetLanguageToAutoButton_Click(object sender, RoutedEventArgs e) =>
        await ApplyPickedLanguageAsync(LanguageCatalog.AutomaticCode).ConfigureAwait(true);

    private async Task OpenLanguagePickerAsync(FinalAsrEngine? engineOverride = null)
    {
        if (_session.Closing || Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        var dialog = new LanguagePickerDialog(
            engineOverride ?? LanguageEngine(),
            _selectedWhisperLanguage,
            SelectedEnglishSpelling(),
            _settings?.RecentLanguages,
            engineOverride is null ? engine => ModelStateFor(engine).IsInstalled : null)
        {
            XamlRoot = xamlRoot,
            RequestedTheme = WindowRoot.ActualTheme,
        };

        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) is not null &&
            !string.IsNullOrWhiteSpace(dialog.SelectedPickerCode))
        {
            if (dialog.UseModel is { } model)
            {
                SpeechModelChosen(model);
                if (_lastActiveEngine != model)
                {
                    return;
                }
            }

            await ApplyPickedLanguageAsync(dialog.SelectedPickerCode).ConfigureAwait(true);
        }

        if (dialog.SeeModels)
        {
            SetEngineChooserOpen(true);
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

        if (await UpdateSettingsAsync(say: true, change: current => current with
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

    /// <summary>The model the language has to suit: the chosen one, or the one standing in for it.</summary>
    private FinalAsrEngine LanguageEngine()
    {
        var chosen = SelectedFinalEngine();
        return _latestEngineReadiness == SpeechEngineReadiness.Ready &&
            _latestEngineReadinessEngine is { } running &&
            running != chosen &&
            !ModelStateFor(chosen).IsInstalled
                ? running
                : chosen;
    }

    private void RefreshLanguageControls(FinalAsrEngine? engineOverride = null)
    {
        var engine = engineOverride ?? LanguageEngine();
        var spelling = SelectedEnglishSpelling();
        var displayName = LanguageScreenNames.ForChoice(_selectedWhisperLanguage, spelling);

        if (WhisperLanguageValueText is not null)
        {
            WhisperLanguageValueText.Text = displayName;
        }

        if (WhisperLanguageHelperText is not null)
        {
            WhisperLanguageHelperText.Text = engine switch
            {
                FinalAsrEngine.Parakeet => Loc.T("Choose Automatic detection, or pick one of Parakeet's 25 European languages to guide script recognition."),
                FinalAsrEngine.Whisper => Loc.T("Choose Automatic detection, or pick from 99+ languages to lock recognition to a single language."),
                FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => Loc.T("Choose Automatic detection, or pick one of Cohere's 14 languages."),
            };
        }

        var unsupported = !LanguageCatalog.IsSupported(engine, _selectedWhisperLanguage);
        if (ParakeetLanguageUnsupportedCard is not null && ParakeetLanguageUnsupportedText is not null)
        {
            if (unsupported)
            {
                ParakeetLanguageUnsupportedCard.Visibility = Visibility.Visible;
                var saved = LanguageScreenNames.InSentence(
                    _selectedWhisperLanguage, LanguageCatalog.DisplayNameFor(_selectedWhisperLanguage, spelling));
                SetLiveText(
                    ParakeetLanguageUnsupportedText,
                    engine == FinalAsrEngine.Parakeet && SelectedFinalEngine() == engine
                        ? Loc.Format("{0} is saved for Whisper. Parakeet supports 25 European languages, so it is detecting automatically right now.", saved)
                        : Loc.Format("{0} is saved, but {1} does not support it, so the language is not locked right now.", saved, SpeechModels.For(engine).Name));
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

        var appliedLabel = LanguageScreenNames.ForChoice(languageCode, spelling);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(WhisperLanguageButton, appliedLabel);
    }
}
