using System.Collections.ObjectModel;
using EnviousWispr.App.Controls;
using EnviousWispr.App.Pages;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>The Summaries tab of EnviousMeet: which engine writes summaries, what that engine needs, and who you are.</summary>
/// <remarks>
/// The engine and its model are the meetings' own. The keys are the ones AI Polish uses: one store, so a key saved on
/// either page is saved on both.
/// </remarks>
public sealed partial class MainWindow
{
    private sealed record SummaryEngineCard(
        PolishProvider Provider,
        RadioButton Button,
        ProviderLogoTile Logo,
        TextBlock Group,
        FontIcon Check);

    private readonly Dictionary<PolishProvider, MeetingSummaryKeyHealth> _summaryKeyHealth = [];
    private readonly Dictionary<PolishProvider, IReadOnlyList<string>> _summaryModelIds = [];
    private readonly ObservableCollection<OllamaRowItem> _summaryOllamaRows = [];
    private SummaryEngineCard[] _summaryEngineCards = [];
    private IReadOnlyList<string> _summaryPlanModelIds = [];
    private OllamaSetupAction _summaryOllamaSetupAction;
    private PolishProvider? _summaryListing;
    private PolishProvider? _summaryKeyTypedFor;
    private PolishModelDiscoveryStatus? _summaryListingAnswer;
    private string? _summaryOllamaEndpointSeen;
    private int _summaryKeyVersion;
    private bool _isMeetingSummaryChoicesOpen;
    private bool _isMeetingSummarySectionHovered;
    private bool _isUpdatingSummaryControls;

    private MeetingSummariesView? MeetingSummaries => _meetingsPageView?.MeetingsPanelSummaries;

    private MeetingPreferences SavedMeetingPreferences() =>
        _meetingHost?.GetRuntimeSnapshot().Preferences ?? _settings.Preferences.EffectiveMeetings;

    private OpenAiAuthMode SummaryOpenAiAuthMode =>
        IsSettingsPageLoaded ? _openAiAuthMode : _settings.Preferences.Polish.OpenAiAuthMode;

    private string? SummaryOllamaEndpoint(MeetingPreferences prefs) =>
        string.IsNullOrWhiteSpace(prefs.SummaryOllamaEndpoint)
            ? _settings.Preferences.Polish.OllamaEndpoint
            : prefs.SummaryOllamaEndpoint;

    private bool IsMeetingSummariesTabShown =>
        _meetingsPageView is { } page &&
        page.MeetingsPage.Visibility == Visibility.Visible &&
        page.MeetingsPanelSummaries.Visibility == Visibility.Visible;

    // ---- Showing the tab -------------------------------------------------------------------------------------------

    /// <summary>The tab came on screen: the chosen engine is asked again how it is.</summary>
    internal void MeetingSummariesShown()
    {
        if (!IsMeetingSummariesTabShown || _shuttingDownProductWindows)
        {
            return;
        }

        RequestEgMInventoryRefresh();
        RenderMeetingSummaries();
        if (_summaryListing != SavedMeetingPreferences().SummaryProvider)
        {
            _ = RefreshSummaryModelsAsync();
        }
    }

    private static void ShowSavedMeetingSummaryFields(MeetingSummariesView view, MeetingPreferences prefs)
    {
        view.WriteSummaryWhenMeetingEndsToggle.IsOn = prefs.WriteSummaryWhenMeetingEnds;
        ShowSavedSetting(view.MeetingSummaryOllamaEndpointBox, prefs.SummaryOllamaEndpoint);
        ShowSavedSetting(view.MeetingSummaryUserNameBox, prefs.SummaryUserName);
        ShowSavedSetting(view.MeetingSummaryUserContextBox, prefs.SummaryUserContext);
    }

    /// <summary>Draws the tab from what is saved. It asks no service anything.</summary>
    private void RenderMeetingSummaries()
    {
        if (MeetingSummaries is not { } view)
        {
            return;
        }

        var prefs = SavedMeetingPreferences();
        var context = BuildMeetingSummaryReadinessContext(prefs);
        var card = MeetingSummaryCardPresentation.DescribeSettings(context);
        var engine = MeetingSummaryEngineCatalog.Find(prefs.SummaryProvider);

        view.MeetingSummaryCurrentLogo.Provider = prefs.SummaryProvider;
        view.MeetingSummaryCurrentEngineText.Text = engine?.Name ?? card.EngineTitle;
        view.MeetingSummaryCurrentDetailText.Text = engine?.Group ?? card.DetailText;
        view.MeetingSummaryStatusChip.Visibility = ShownIf(card.StatusBadgeText.Length > 0);
        view.SayStatus(card.StatusBadgeText);
        ApplySummaryChipStyle(view.MeetingSummaryStatusChip, card.ChipStyleKey);
        ApplySummaryChipStyle(view.MeetingSummaryStatusChipText, card.ChipTextStyleKey);

        ShowSummaryEngineCards(view, prefs.SummaryProvider);
        ShowSummarySectionState(view, prefs.SummaryProvider);

        if (_summaryKeyTypedFor != prefs.SummaryProvider)
        {
            // A key typed for one service is never left standing in another's box.
            _summaryKeyTypedFor = prefs.SummaryProvider;
            view.MeetingSummaryKeyView.Clear();
        }

        var usesAModel = engine is not null && ProviderSettingsPresenter.UsesAModel(engine.Provider);
        view.MeetingSummarySetupPanel.Visibility = ShownIf(engine is not null);
        view.MeetingSummarySetupCard.Visibility = ShownIf(usesAModel);
        view.MeetingSummarySetupHeading.Text = engine is null
            ? string.Empty
            : Loc.Format("{0} SETUP", engine.Name.ToUpperInvariant());
        RefreshMeetingEgMCard();
        if (usesAModel)
        {
            ShowSummaryKey(view, prefs, context, card);
            ShowSummaryModel(view, prefs, context);
        }

        var isOllama = prefs.SummaryProvider == PolishProvider.Ollama;
        view.MeetingSummaryOllamaEndpointRow.Visibility = ShownIf(isOllama);
        view.MeetingSummaryOllamaPanel.OllamaModelsRow.Visibility = ShownIf(isOllama && _session.SummaryOllama is not null);
        if (isOllama)
        {
            ShowSummaryOllama(view);
        }
    }

    private MeetingSummaryReadinessContext BuildMeetingSummaryReadinessContext(MeetingPreferences prefs)
    {
        var provider = prefs.SummaryProvider;
        var isOllamaEndpointValid = provider == PolishProvider.Ollama &&
            OllamaEndpointPolicy.TryNormalize(SummaryOllamaEndpoint(prefs), out _);

        var openAiAuthMode = SummaryOpenAiAuthMode;
        var isPlanMode = provider == PolishProvider.OpenAI && openAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var usesKey = ProviderSettingsPresenter.IsCloudProvider(provider) && !isPlanMode;
        var keyStatus = usesKey ? _session.Provider.KeyStatus(provider) : ApiKeyReadStatus.Missing;
        var hasAnswer = _summaryKeyHealth.TryGetValue(provider, out var health);

        ChatGptSessionSnapshot? chatGptSession = null;
        var chatGptStorageUnreadable = false;
        if (isPlanMode)
        {
            (chatGptSession, _, chatGptStorageUnreadable) = GetChatGptAuthState();
        }

        return new MeetingSummaryReadinessContext(
            SummaryProvider: provider,
            SummaryModelId: prefs.SummaryModelId,
            IsOllamaEndpointValid: isOllamaEndpointValid,
            HasCloudCredential: keyStatus == ApiKeyReadStatus.Found,
            IsCloudKeyRejected: usesKey &&
                (hasAnswer ? health == MeetingSummaryKeyHealth.Rejected : _cloudKeyRejectedProvider == provider),
            OpenAiAuthMode: provider == PolishProvider.OpenAI ? openAiAuthMode : OpenAiAuthMode.ApiKey,
            ChatGptSession: chatGptSession,
            ChatGptStorageUnreadable: chatGptStorageUnreadable,
            EgMState: CurrentEgMModelState(),
            IsCredentialStoreUnreadable: usesKey && keyStatus == ApiKeyReadStatus.Unavailable,
            KeyHealth: usesKey && _summaryListing == provider ? MeetingSummaryKeyHealth.Checking : health,
            Ollama: provider == PolishProvider.Ollama ? SummaryOllamaState(prefs) : null);
    }

    private MeetingSummaryOllamaState? SummaryOllamaState(MeetingPreferences prefs)
    {
        if (_session.SummaryOllama is not { } models ||
            !string.Equals(_summaryOllamaEndpointSeen, SummaryOllamaEndpoint(prefs), StringComparison.Ordinal))
        {
            return null;
        }

        var setup = models.View.Setup;
        return new MeetingSummaryOllamaState(
            setup.Server,
            IsOllamaMissing: setup.Action == OllamaSetupAction.DownloadOllama,
            IsDownloading: models.Downloading,
            IsModelListed: _summaryModelIds.TryGetValue(PolishProvider.Ollama, out var ids)
                ? ids.Any(id => OllamaModelCatalog.SameModel(id, prefs.SummaryModelId))
                : null);
    }

    private static void ApplySummaryChipStyle(FrameworkElement element, string resourceKey)
    {
        if (Application.Current?.Resources is { } resources &&
            resources.TryGetValue(resourceKey, out var value) &&
            value is Style style)
        {
            element.Style = style;
        }
    }

    private static Visibility ShownIf(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    // ---- Choosing an engine ----------------------------------------------------------------------------------------

    private void ShowSummarySectionState(MeetingSummariesView view, PolishProvider saved)
    {
        var none = saved == PolishProvider.None;
        view.MeetingSummaryChoicesPanel.Visibility = ShownIf(_isMeetingSummaryChoicesOpen);
        // Open, the cards say what is chosen; with nothing chosen the line above them still says that.
        view.MeetingSummaryCurrentRow.Visibility = ShownIf(!_isMeetingSummaryChoicesOpen || none);
        view.MeetingSummaryChangeButton.Visibility = ShownIf(!_isMeetingSummaryChoicesOpen);
        AutomationProperties.SetName(
            view.MeetingSummaryChangeButton,
            none ? Loc.T("Choose summary model") : Loc.T("Change summary engine"));
        ApplyDisclosureSummaryCardVisual(
            view.MeetingSummarySection,
            view.MeetingSummaryChoicesPanel,
            view.MeetingSummaryChangeButton,
            _isMeetingSummarySectionHovered,
            closedToggleLabel: none ? Loc.T("Choose model") : Loc.T("Change"));
    }

    internal void ShowMeetingSummarySectionHover(bool isPointerOver)
    {
        _isMeetingSummarySectionHovered = isPointerOver;
        if (MeetingSummaries is { } view && !_shuttingDownProductWindows)
        {
            ShowSummarySectionState(view, SavedMeetingPreferences().SummaryProvider);
        }
    }

    internal void MeetingSummarySection_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // A click in the list may just have closed it, and its tap still arrives here: that one never opens the list again.
        if (!IsTapFromNestedActionButton(e.OriginalSource) && !IsTapFromSummaryChoices(e.OriginalSource))
        {
            OpenMeetingSummaryChoices();
        }
    }

    private bool IsTapFromSummaryChoices(object? originalSource)
    {
        var choices = MeetingSummaries?.MeetingSummaryChoicesPanel;
        for (var current = originalSource as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, choices))
            {
                return true;
            }
        }

        return false;
    }

    internal void MeetingSummaryChangeButton_Click(object sender, RoutedEventArgs e) => OpenMeetingSummaryChoices();

    internal void MeetingSummaryKeepEngineButton_Click(object sender, RoutedEventArgs e) => CloseMeetingSummaryChoices();

    private void OpenMeetingSummaryChoices()
    {
        if (_shuttingDownProductWindows || _isMeetingSummaryChoicesOpen || MeetingSummaries is null)
        {
            return;
        }

        _isMeetingSummaryChoicesOpen = true;
        RequestEgMInventoryRefresh();
        RenderMeetingSummaries();
        var start = _summaryEngineCards.FirstOrDefault(card => card.Button.IsChecked == true) ??
            _summaryEngineCards.FirstOrDefault(card => card.Button.IsEnabled);
        _ = start?.Button.Focus(FocusState.Programmatic);
    }

    private void CloseMeetingSummaryChoices()
    {
        _isMeetingSummaryChoicesOpen = false;
        RenderMeetingSummaries();
        _ = MeetingSummaries?.MeetingSummaryChangeButton.Focus(FocusState.Programmatic);
    }

    /// <summary>The page left the screen: the list starts closed next time, and a key that was typed and not saved is gone.</summary>
    internal void ResetMeetingSummaryChoicesDisclosure()
    {
        _isMeetingSummaryChoicesOpen = false;
        _isMeetingSummarySectionHovered = false;
        if (MeetingSummaries is { } view)
        {
            view.MeetingSummarySection.Loaded -= OnMeetingSummarySectionLoaded;
            view.MeetingSummaryKeyView.Clear();
            ShowSummarySectionState(view, SavedMeetingPreferences().SummaryProvider);
        }
    }

    private void ShowSummaryEngineCards(MeetingSummariesView view, PolishProvider saved)
    {
        if (_summaryEngineCards.Length == 0 || view.MeetingSummaryEngineCards.Children.Count == 0)
        {
            _summaryEngineCards = [.. MeetingSummaryEngineCatalog.Choices.Select(CreateSummaryEngineCard)];
            view.MeetingSummaryEngineCards.Children.Clear();
            foreach (var card in _summaryEngineCards)
            {
                view.MeetingSummaryEngineCards.Children.Add(card.Button);
            }
        }

        _isUpdatingSummaryControls = true;
        try
        {
            foreach (var card in _summaryEngineCards)
            {
                var choice = MeetingSummaryEngineCatalog.Find(card.Provider)!;
                var chosen = card.Provider == saved;
                var tooLittleMemory = card.Provider == PolishProvider.EgM && IsEgMBlockedByMemory();
                card.Group.Text = tooLittleMemory ? Loc.T("Requires 16 GB memory") : choice.Group;
                card.Logo.IsSelected = chosen;
                // The card's own badge shows the choice, except on a card that is off.
                card.Check.Visibility = ShownIf(chosen && tooLittleMemory);
                card.Button.IsChecked = chosen;
                card.Button.IsEnabled = !tooLittleMemory;
                AutomationProperties.SetName(card.Button, $"{choice.Name}, {card.Group.Text}");
            }
        }
        finally
        {
            _isUpdatingSummaryControls = false;
        }
    }

    private SummaryEngineCard CreateSummaryEngineCard(MeetingSummaryEngineChoice choice)
    {
        var logo = new ProviderLogoTile { TileSize = 26, HorizontalAlignment = HorizontalAlignment.Left };
        logo.Provider = choice.Provider;
        // The card's own colour reaches the tick, so it follows the theme.
        var check = new FontIcon { Glyph = "\uE73E", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetAccessibilityView(check, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var top = new Grid();
        top.Children.Add(logo);
        top.Children.Add(check);
        var name = new TextBlock { Text = choice.Name, Style = (Style)Application.Current.Resources["BrandRowTitleStyle"], TextWrapping = TextWrapping.Wrap };
        var group = new TextBlock { Style = (Style)Application.Current.Resources["BrandHelperStyle"], TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = (double)Application.Current.Resources["BrandSpacingXs"] };
        content.Children.Add(top);
        content.Children.Add(name);
        content.Children.Add(group);

        var button = new RadioButton
        {
            Content = content,
            GroupName = "MeetingSummaryEngine",
            Style = (Style)Application.Current.Resources["BrandSelectableCardStyle"],
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        // A screen reader selects without a click, and a click on the chosen card selects nothing new: both count.
        button.Checked += (_, _) => _ = ChooseSummaryEngineAsync(choice.Provider);
        button.Click += (_, _) => _ = ChooseSummaryEngineAsync(choice.Provider);
        button.PreviewKeyDown += SummaryEngineCard_PreviewKeyDown;
        return new SummaryEngineCard(choice.Provider, button, logo, group, check);
    }

    // Choosing saves and closes, so the arrow keys only walk along the cards; Enter or Space chooses.
    private void SummaryEngineCard_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var index = Array.FindIndex(_summaryEngineCards, card => ReferenceEquals(card.Button, sender));
        if (index < 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = ChooseSummaryEngineAsync(_summaryEngineCards[index].Provider);
            return;
        }

        var step = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Up => -1,
            VirtualKey.Right or VirtualKey.Down => 1,
            _ => 0,
        };
        if (step == 0)
        {
            return;
        }

        e.Handled = true;
        for (var next = index + step; next >= 0 && next < _summaryEngineCards.Length; next += step)
        {
            if (_summaryEngineCards[next].Button.IsEnabled)
            {
                _ = _summaryEngineCards[next].Button.Focus(FocusState.Keyboard);
                return;
            }
        }
    }

    private async Task ChooseSummaryEngineAsync(PolishProvider provider)
    {
        if (_isUpdatingSummaryControls || !_isMeetingSummaryChoicesOpen || _meetingHost is not { } host ||
            _shuttingDownProductWindows || TryRejectUnsupportedEgMSelection(provider))
        {
            return;
        }

        _isMeetingSummaryChoicesOpen = false;
        var before = SavedMeetingPreferences().SummaryProvider;
        if (before != provider)
        {
            if (before == PolishProvider.Ollama)
            {
                _session.SummaryOllama?.Stop();
            }

            await host.SaveMeetingPreferencesAsync(p => MeetingSummaryEngineCatalog.Choose(p, provider)).ConfigureAwait(true);
            if (_shuttingDownProductWindows)
            {
                return;
            }

            if (provider == PolishProvider.OpenAI &&
                MayReplaceUnusedPlan() &&
                _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found)
            {
                await UseOpenAiKeyAsync().ConfigureAwait(true);
            }
        }

        CloseMeetingSummaryChoices();
        await RefreshSummaryModelsAsync().ConfigureAwait(true);
    }

    private bool TryRejectUnsupportedEgMSelection(PolishProvider provider)
    {
        if (provider != PolishProvider.EgM || !IsEgMBlockedByMemory())
        {
            return false;
        }

        ShowEgMNotice(Loc.T("Requires 16 GB memory"));
        RenderMeetingSummaries();
        return true;
    }

    // Settings saved before each service kept its own model may hold one that another service's choice left (#700).
    private async Task DropAnotherServicesSummaryModelAsync(IMeetingUiHost host)
    {
        var saved = host.GetRuntimeSnapshot().Preferences;
        // An OpenAI fine-tune ("ft:...") carries colons like a name from this PC does, and is still OpenAI's.
        if (saved.HasRememberedSummaryModel || saved.SummaryProvider == PolishProvider.None ||
            saved.SummaryModelId is not { } model || _session.Provider.CanBeModelOf(saved.SummaryProvider, model) ||
            (saved.SummaryProvider == PolishProvider.OpenAI && model.StartsWith("ft:", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        await host.SaveMeetingPreferencesAsync(p => p with { SummaryModelId = null }).ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            RefreshMeetingsPage();
        }
    }

    // ---- The switch and the text fields ----------------------------------------------------------------------------

    internal async void WriteSummaryWhenMeetingEndsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || MeetingSummaries is not { } view)
        {
            return;
        }

        var isOn = view.WriteSummaryWhenMeetingEndsToggle.IsOn;
        await _meetingHost.SaveMeetingPreferencesAsync(p => p with { WriteSummaryWhenMeetingEnds = isOn })
            .ConfigureAwait(true);
    }

    internal async void MeetingSummaryField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingMeetingControls || _meetingHost is null || MeetingSummaries is not { } view)
        {
            return;
        }

        var endpointBefore = SummaryOllamaEndpoint(SavedMeetingPreferences());
        await _meetingHost.SaveMeetingPreferencesAsync(CaptureSummaryFieldsFromView(view)).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return;
        }

        var saved = SavedMeetingPreferences();
        if (saved.SummaryProvider == PolishProvider.Ollama &&
            !string.Equals(endpointBefore, SummaryOllamaEndpoint(saved), StringComparison.Ordinal))
        {
            _session.SummaryOllama?.Stop();
            await RefreshSummaryModelsAsync().ConfigureAwait(true);
        }
    }

    private static Func<MeetingPreferences, MeetingPreferences> CaptureSummaryFieldsFromView(MeetingSummariesView view)
    {
        var endpoint = NormalizeOptional(view.MeetingSummaryOllamaEndpointBox.Text);
        var userName = NormalizeOptional(view.MeetingSummaryUserNameBox.Text);
        var userContext = NormalizeOptional(view.MeetingSummaryUserContextBox.Text);
        return preferences => preferences with
        {
            SummaryOllamaEndpoint = endpoint,
            SummaryUserName = userName,
            SummaryUserContext = userContext,
        };
    }

    // ---- The key of a cloud service --------------------------------------------------------------------------------

    private void ShowSummaryKey(
        MeetingSummariesView view,
        MeetingPreferences prefs,
        MeetingSummaryReadinessContext context,
        MeetingSummarySettingsCardModel card)
    {
        var provider = prefs.SummaryProvider;
        var isCloud = ProviderSettingsPresenter.IsCloudProvider(provider);
        var isPlanMode = context.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        view.MeetingSummaryPlanRow.Visibility = ShownIf(isPlanMode);
        view.MeetingSummaryPlanText.Text = card.DetailText;

        var keyView = view.MeetingSummaryKeyView;
        var offersKey = isCloud && (!isPlanMode || MayReplaceUnusedPlan());
        keyView.ApiKeyPasswordBoxRow.Visibility = ShownIf(offersKey);
        keyView.ApiKeyButtonPanel.Visibility = ShownIf(offersKey);
        if (!offersKey)
        {
            return;
        }

        var name = PolishProviderCopy.DisplayName(provider);
        var status = _session.Provider.KeyStatus(provider);
        keyView.ApiKeyPasswordBox.PlaceholderText = Loc.Format("Enter {0} API key", name);
        keyView.RemoveApiKeyButton.Content = ProviderKeyRemovalCopy.RemoveKeyButtonText;
        keyView.RemoveApiKeyButton.Visibility = ShownIf(status != ApiKeyReadStatus.Missing);
        var page = MeetingSummaryEngineCatalog.KeyPage(provider)!;
        keyView.GetApiKeyLink.Content = Loc.Format("Get your API key at {0}", page.Host + page.AbsolutePath);
        keyView.GetApiKeyLink.Visibility = Visibility.Visible;

        var words = MeetingSummaryCopy.KeyState(
            provider,
            status,
            context.IsCloudKeyRejected,
            context.KeyHealth,
            _summaryListingAnswer == PolishModelDiscoveryStatus.ListingDenied);
        keyView.SayStatus(words);
    }

    internal async void MeetingSummaryKeyView_GetKeyRequested(object sender, RoutedEventArgs e)
    {
        if (MeetingSummaryEngineCatalog.KeyPage(SavedMeetingPreferences().SummaryProvider) is { } page)
        {
            _ = await DesktopWebLink.OpenAsync(page).ConfigureAwait(true);
        }
    }

    internal void MeetingSummaryCredentialLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_shuttingDownProductWindows)
        {
            OpenPage("settings-ai-polish");
        }
    }

    internal async void MeetingSummaryKeyView_SaveRequested(object sender, RoutedEventArgs e)
    {
        if (MeetingSummaries?.MeetingSummaryKeyView is not { } keyView || _shuttingDownProductWindows)
        {
            return;
        }

        var provider = SavedMeetingPreferences().SummaryProvider;
        var outcome = _session.Provider.SaveKey(provider, keyView.ApiKeyPasswordBox.Password);
        if (outcome == ApiKeySaveOutcome.EmptyKey)
        {
            ShowMessage(Loc.T("Enter an API key"), Loc.T("The key field is empty."), InfoBarSeverity.Warning);
            _ = keyView.ApiKeyPasswordBox.Focus(FocusState.Programmatic);
            return;
        }

        keyView.Clear();
        if (outcome != ApiKeySaveOutcome.Saved)
        {
            RenderMeetingSummaries();
            ShowMessage(
                Loc.T("API key was not saved"),
                Loc.T("Windows Credential Manager is unavailable. No key was written to settings or exports."),
                InfoBarSeverity.Error);
            return;
        }

        if (provider == PolishProvider.OpenAI && SummaryOpenAiAuthMode == OpenAiAuthMode.ChatGptPlan && MayReplaceUnusedPlan())
        {
            await UseOpenAiKeyAsync().ConfigureAwait(true);
        }

        ShowMessage(
            Loc.Format("{0} key saved", PolishProviderCopy.DisplayName(provider)),
            Loc.T("The key is stored in Windows Credential Manager. It is not part of settings, profiles, history, or diagnostics."),
            InfoBarSeverity.Success);
        await AfterSummaryKeyChangeAsync(provider).ConfigureAwait(true);
    }

    internal async void MeetingSummaryKeyView_RemoveRequested(object sender, RoutedEventArgs e)
    {
        var provider = SavedMeetingPreferences().SummaryProvider;
        if (_shuttingDownProductWindows ||
            _session.Provider.CheckKeyRemoval(provider) is ApiKeyRemovalCheck.NotACloudProvider or ApiKeyRemovalCheck.NothingStored)
        {
            RenderMeetingSummaries();
            return;
        }

        if (!await ConfirmKeyRemovalAsync(provider).ConfigureAwait(true) || _shuttingDownProductWindows)
        {
            return;
        }

        MeetingSummaries?.MeetingSummaryKeyView.Clear();
        if (_session.Provider.RemoveKey(provider) != ApiKeyRemoveOutcome.Removed)
        {
            RenderMeetingSummaries();
            ShowMessage(
                Loc.T("API key could not be removed"),
                Loc.T("Windows Credential Manager is unavailable. Existing settings were not changed."),
                InfoBarSeverity.Error);
            return;
        }

        ShowMessage(
            Loc.Format("{0} key removed", PolishProviderCopy.DisplayName(provider)),
            Loc.T("The stored credential was removed from Windows Credential Manager."),
            InfoBarSeverity.Success);
        await AfterSummaryKeyChangeAsync(provider).ConfigureAwait(true);
    }

    /// <summary>The key is the one AI Polish uses too, so that page and everything that reads it hears of the change.</summary>
    private async Task AfterSummaryKeyChangeAsync(PolishProvider provider)
    {
        if (_cloudKeyRejectedProvider == provider)
        {
            _cloudKeyRejectedProvider = null;
        }

        if (_cloudUnavailableModel is { Provider: var unavailable } && unavailable == provider)
        {
            _cloudUnavailableModel = null;
        }

        _discoveredCloudModelIds.Remove(provider);
        ForgetSummaryKeyAnswers(provider);
        CloudKeyCheckInvalidated?.Invoke(provider);
        RefreshApiKeyStatus();
        UpdateFasterPolishUi();
        UpdateHistoryPolishState();
        await RefreshSummaryModelsAsync().ConfigureAwait(true);
        if (IsSettingsPageLoaded && !_session.Closing &&
            PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) == provider)
        {
            await RefreshPolishModelChoicesAsync(provider, chooseDefault: false, pickModels: false).ConfigureAwait(true);
            UpdateActivePolishProviderDisplay();
        }
    }

    /// <summary>
    /// Whether an OpenAI key may take the place of a ChatGPT plan nobody is signed in to. The two pages share that one
    /// choice, so it stays as it is while dictation itself runs on OpenAI.
    /// </summary>
    private bool MayReplaceUnusedPlan()
    {
        var (session, _, storageUnreadable) = GetChatGptAuthState();
        return SummaryOpenAiAuthMode == OpenAiAuthMode.ChatGptPlan &&
            !storageUnreadable &&
            session is { Status: not ChatGptSessionStatus.Ready, Block: null } &&
            _settings.Preferences.Polish.Provider != PolishProvider.OpenAI &&
            (!IsSettingsPageLoaded || PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices)) != PolishProvider.OpenAI);
    }

    private async Task UseOpenAiKeyAsync()
    {
        _openAiAuthMode = OpenAiAuthMode.ApiKey;
        UpdateOpenAiAuthModeUi();
        await UpdateSettingsAsync(current => current with
        {
            Preferences = current.Preferences with
            {
                Polish = current.Preferences.Polish with
                {
                    OpenAiAuthMode = OpenAiAuthMode.ApiKey,
                    // The plan's own model is not one an API key names.
                    OpenAiModelId = string.Equals(current.Preferences.Polish.OpenAiModelId, ChatGptPlanModels.PreferredModelId, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : current.Preferences.Polish.OpenAiModelId,
                },
            },
        }).ConfigureAwait(true);
        if (_meetingHost is { } host)
        {
            await host.SaveMeetingPreferencesAsync(p =>
                p.SummaryProvider == PolishProvider.OpenAI &&
                string.Equals(p.SummaryModelId, ChatGptPlanModels.PreferredModelId, StringComparison.OrdinalIgnoreCase)
                    ? p with { SummaryModelId = null }
                    : p).ConfigureAwait(true);
        }
    }

    /// <summary>The stored key changed on either page: nothing a service said about the one before counts any more.</summary>
    private void ForgetSummaryKeyAnswers(PolishProvider provider)
    {
        _summaryKeyVersion++;
        _summaryKeyHealth.Remove(provider);
        _summaryModelIds.Remove(provider);
        if (_summaryListing == provider)
        {
            _summaryListing = null;
        }

        if (SavedMeetingPreferences().SummaryProvider == provider)
        {
            RenderMeetingSummaries();
            RefreshActiveMeetingDetailSummaryCard();
        }
    }

    /// <summary>A service answered a question about the stored key, on this page, on AI Polish or at start.</summary>
    private void NoteSummaryKeyHealth(PolishProvider provider, PolishModelDiscoveryStatus status)
    {
        _summaryKeyHealth[provider] = status switch
        {
            PolishModelDiscoveryStatus.Ready => MeetingSummaryKeyHealth.Accepted,
            PolishModelDiscoveryStatus.KeyRejected => MeetingSummaryKeyHealth.Rejected,
            PolishModelDiscoveryStatus.ProviderUnavailable or PolishModelDiscoveryStatus.InvalidResponse =>
                MeetingSummaryKeyHealth.CouldNotCheck,
            _ => MeetingSummaryKeyHealth.NotChecked,
        };
        if (SavedMeetingPreferences().SummaryProvider == provider)
        {
            RenderMeetingSummaries();
            RefreshActiveMeetingDetailSummaryCard();
        }
    }

    // ---- The model -------------------------------------------------------------------------------------------------

    private void ShowSummaryModel(MeetingSummariesView view, MeetingPreferences prefs, MeetingSummaryReadinessContext context)
    {
        var provider = prefs.SummaryProvider;
        var isPlanMode = context.OpenAiAuthMode == OpenAiAuthMode.ChatGptPlan;
        var isCloud = ProviderSettingsPresenter.IsCloudProvider(provider);
        var saved = NormalizeOptional(prefs.SummaryModelId);
        var hasCredential = !isCloud || (isPlanMode ? IsChatGptPlanReadyForModelListing() : context.HasCloudCredential);
        IReadOnlyList<string> listed = isPlanMode
            ? _summaryPlanModelIds
            : _summaryModelIds.TryGetValue(provider, out var known) ? known : [];
        var choices = MeetingSummaryModelChoices.Build(provider, listed, saved);

        var picker = view.MeetingSummaryModelView.PolishModelPicker;
        var items = choices
            .Select(id => new PolishModelChoice(
                id,
                id.Length == 0 ? Loc.T("Default model") : CloudModelDisplayNames.Format(id, provider)))
            .ToArray();
        _isUpdatingSummaryControls = true;
        try
        {
            if (picker.ItemsSource is not PolishModelChoice[] shown || !shown.SequenceEqual(items))
            {
                picker.ItemsSource = items;
            }

            picker.PlaceholderText = items.Length > 0 ? Loc.T("Choose a model") : Loc.T("No models listed");
            picker.SelectedIndex = MeetingSummaryModelChoices.IndexOf(provider, choices, saved);
        }
        finally
        {
            _isUpdatingSummaryControls = false;
        }

        ApplyModelPickerFonts(picker);
        ShowModelRows(
            view.MeetingSummaryModelView,
            PolishModelRowPresentation.Describe(
                provider,
                hasCredential,
                isPlanMode,
                hasLoadedModels: listed.Count > 0,
                hasSavedModelForProvider: saved is not null,
                isRefreshing: _summaryListing == provider,
                pickerHasItems: items.Length > 0));
    }

    internal void MeetingSummaryModelView_DropDownOpened(object? sender, object e)
    {
        if (MeetingSummaries?.MeetingSummaryModelView.PolishModelPicker is { } picker)
        {
            StyleModelDropdownContainers(picker);
        }
    }

    internal async void MeetingSummaryModelView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingSummaryControls || _meetingHost is null ||
            sender is not ComboBox { SelectedItem: PolishModelChoice choice })
        {
            return;
        }

        var provider = SavedMeetingPreferences().SummaryProvider;
        await SaveSummaryModelAsync(provider, _ => true, NormalizeOptional(choice.Id)).ConfigureAwait(true);
    }

    internal async void MeetingSummaryModelView_RefreshRequested(object sender, RoutedEventArgs e) =>
        await RefreshSummaryModelsAsync().ConfigureAwait(true);

    /// <summary>Saves the model for summaries while the service it is for is still the chosen one. Dictation's model is not touched.</summary>
    private async Task SaveSummaryModelAsync(PolishProvider provider, Func<string?, bool> replaces, string? modelId)
    {
        if (_meetingHost is not { } host)
        {
            return;
        }

        await host.SaveMeetingPreferencesAsync(p =>
            p.SummaryProvider == provider && replaces(p.SummaryModelId)
                ? p with { SummaryModelId = modelId }
                : p).ConfigureAwait(true);
        if (!_shuttingDownProductWindows)
        {
            RenderMeetingSummaries();
            RefreshActiveMeetingDetailSummaryCard();
        }
    }

    /// <summary>Asks the chosen engine for its models, and so how it is. No transcript is sent.</summary>
    /// <param name="change">What was just downloaded, added or removed on this page, or null.</param>
    private async Task RefreshSummaryModelsAsync(OllamaModelChange? change = null)
    {
        var prefs = SavedMeetingPreferences();
        var provider = prefs.SummaryProvider;
        var mode = provider == PolishProvider.OpenAI ? SummaryOpenAiAuthMode : OpenAiAuthMode.ApiKey;
        var isPlanMode = mode == OpenAiAuthMode.ChatGptPlan;
        if (MeetingSummaries is null || _session.Closing || !ProviderSettingsPresenter.UsesAModel(provider) ||
            (ProviderSettingsPresenter.IsCloudProvider(provider) &&
             !(isPlanMode ? IsChatGptPlanReadyForModelListing() : _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found)))
        {
            _summaryListing = null;
            RenderMeetingSummaries();
            return;
        }

        var endpoint = provider == PolishProvider.Ollama ? SummaryOllamaEndpoint(prefs) : null;
        if (provider == PolishProvider.Ollama &&
            !string.Equals(_summaryOllamaEndpointSeen, endpoint, StringComparison.Ordinal))
        {
            _summaryModelIds.Remove(provider);
        }

        var keyVersion = _summaryKeyVersion;
        _summaryListing = provider;
        _summaryListingAnswer = null;
        RenderMeetingSummaries();

        if (provider == PolishProvider.Ollama && change is null && _session.SummaryOllama is { } models)
        {
            _ = await models.RefreshAsync(endpoint).ConfigureAwait(true);
        }

        var (session, _, storageUnreadable) = GetChatGptAuthState();
        var listing = await _session.SummaryProvider
            .ListModelsAsync(provider, endpoint, mode, session, storageUnreadable)
            .ConfigureAwait(true);
        if (listing is null || _session.Closing || !_session.SummaryProvider.IsCurrent(listing.Ticket))
        {
            return;
        }

        if (keyVersion != _summaryKeyVersion || SavedMeetingPreferences().SummaryProvider != provider ||
            (provider == PolishProvider.OpenAI && SummaryOpenAiAuthMode != mode) ||
            (provider == PolishProvider.Ollama &&
             !string.Equals(SummaryOllamaEndpoint(SavedMeetingPreferences()), endpoint, StringComparison.Ordinal)))
        {
            // The answer is about a key, a service or an address that is no longer the one on the page.
            _summaryListing = null;
            RenderMeetingSummaries();
            return;
        }

        _summaryListing = null;
        if (listing.Discovery is not { } discovery)
        {
            RenderMeetingSummaries();
            return;
        }

        _summaryListingAnswer = discovery.Status;
        var ready = discovery.Status == PolishModelDiscoveryStatus.Ready;
        if (isPlanMode)
        {
            _summaryPlanModelIds = listing.Models;
            RenderMeetingSummaries();
        }
        else if (provider == PolishProvider.Ollama)
        {
            _summaryOllamaEndpointSeen = endpoint;
            if (ready)
            {
                _summaryModelIds[provider] = discovery.ModelIds;
                await ChooseOllamaSummaryModelAsync(discovery, change).ConfigureAwait(true);
            }
            else
            {
                _summaryModelIds.Remove(provider);
            }

            RenderMeetingSummaries();
            RefreshActiveMeetingDetailSummaryCard();
        }
        else
        {
            if (ready)
            {
                _summaryModelIds[provider] = discovery.ModelIds;
            }
            else if (discovery.Status == PolishModelDiscoveryStatus.KeyRejected)
            {
                _summaryModelIds.Remove(provider);
            }

            NoteSummaryKeyHealth(provider, discovery.Status);
        }
    }

    private async Task ChooseOllamaSummaryModelAsync(PolishModelDiscovery discovery, OllamaModelChange? change)
    {
        var saved = NormalizeOptional(SavedMeetingPreferences().SummaryModelId);
        if (MeetingSummaryModelChoices.OllamaPick(discovery, change, saved) is { } pick)
        {
            await SaveSummaryModelAsync(
                PolishProvider.Ollama,
                current => NormalizeOptional(current) == saved,
                pick.Length == 0 ? null : pick).ConfigureAwait(true);
        }
    }

    // ---- Ollama ----------------------------------------------------------------------------------------------------

    private OllamaBlock? SummaryOllamaBlock => _session.SummaryOllama is { } models
        ? new OllamaBlock(
            models,
            () => SummaryOllamaEndpoint(SavedMeetingPreferences()),
            RenderMeetingSummaries,
            ApplySummaryOllamaChangeAsync,
            async endpoint =>
            {
                if (string.Equals(endpoint, SummaryOllamaEndpoint(SavedMeetingPreferences()), StringComparison.Ordinal))
                {
                    await RefreshSummaryModelsAsync().ConfigureAwait(true);
                }
            })
        : null;

    private void ShowSummaryOllama(MeetingSummariesView view)
    {
        if (_session.SummaryOllama is not { } models)
        {
            return;
        }

        var block = models.View;
        _summaryOllamaSetupAction = block.Setup.Action;
        var panel = view.MeetingSummaryOllamaPanel;
        panel.OllamaModelList.ItemsSource ??= _summaryOllamaRows;
        ShowOllamaPanel(
            panel,
            _summaryOllamaRows,
            block,
            block.Setup.Server == OllamaServerState.NoModels
                ? Loc.T("Ollama is running without a model. Download one to write summaries.")
                : block.Setup.Sentence,
            string.IsNullOrWhiteSpace(block.Notice) ? string.Empty : block.Notice.Trim(),
            models.Changing);
    }

    private async Task ApplySummaryOllamaChangeAsync(OllamaModelChange change)
    {
        RenderMeetingSummaries();
        var prefs = SavedMeetingPreferences();
        if (prefs.SummaryProvider == PolishProvider.Ollama &&
            string.Equals(change.Endpoint, SummaryOllamaEndpoint(prefs), StringComparison.Ordinal))
        {
            await RefreshSummaryModelsAsync(change).ConfigureAwait(true);
        }
    }

    /// <summary>The window came back to the front, perhaps from Ollama itself: a quiet look at what it has now.</summary>
    private void LookAtSummaryOllamaAgain()
    {
        if (!_session.Closing && IsMeetingSummariesTabShown && _summaryListing is null &&
            SavedMeetingPreferences().SummaryProvider == PolishProvider.Ollama)
        {
            _ = PollSummaryOllamaAsync();
        }
    }

    private async Task PollSummaryOllamaAsync()
    {
        if (_session.SummaryOllama is not { } models)
        {
            return;
        }

        var version = models.Context?.Version;
        var badge = models.View.Setup.StatusBadge;
        var polled = await models.PollAsync(SummaryOllamaEndpoint(SavedMeetingPreferences())).ConfigureAwait(true);
        if (polled is null || _session.Closing)
        {
            return;
        }

        RenderMeetingSummaries();
        if (models.Context?.Version != version || models.View.Setup.StatusBadge != badge)
        {
            await RefreshSummaryModelsAsync().ConfigureAwait(true);
        }
    }

    internal async void MeetingSummaryOllamaPanel_ActionRequested(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OllamaRowItem row } && SummaryOllamaBlock is { } block)
        {
            await RunOllamaRowActionAsync(block, row).ConfigureAwait(true);
        }
    }

    internal async void MeetingSummaryOllamaPanel_SetupActionRequested(object sender, RoutedEventArgs e)
    {
        if (SummaryOllamaBlock is { } block)
        {
            await RunOllamaSetupActionAsync(block, _summaryOllamaSetupAction).ConfigureAwait(true);
        }
    }

    internal async void MeetingSummaryOllamaPanel_CheckAgainRequested(object sender, RoutedEventArgs e) =>
        await RefreshSummaryModelsAsync().ConfigureAwait(true);

    internal void MeetingSummaryOllamaPanel_SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box && _session.SummaryOllama is { } models)
        {
            _ = models.SetSearchQuery(box.Text);
            RenderMeetingSummaries();
        }
    }
}
