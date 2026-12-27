using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App;

/// <summary>
/// Leave-confirmation guards for leaving Dictation > Engine or AI Polish while setup is
/// incomplete or a download is still running (#357, macOS SpeechSetupLeave + PolishSetupLeaveDialog parity).
/// </summary>
public sealed partial class MainWindow
{
    private SettingsRoute _currentSettingsRoute = new("history", null);
    private FinalAsrEngine? _speechEngineWhenVisitBegan;
    private PolishProvider? _polishProviderWhenVisitBegan;
    private bool _isHandlingGuardedNavigation;
    private bool _isLeaveDialogOpen;
    private SettingsRoute? _pendingSupersededRoute;
    private string? _suppressedSelectionChangedPageTag;

    private bool CanGuardLeave =>
        !_session.Closing &&
        !_shuttingDownProductWindows &&
        OnboardingView?.Visibility != Visibility.Visible;

    private void CommitNavigationRouteState(SettingsRoute route)
    {
        var previous = _currentSettingsRoute;
        _currentSettingsRoute = route;

        if (!previous.IsDictationEngine && route.IsDictationEngine)
        {
            _speechEngineWhenVisitBegan = SelectedFinalEngine();
        }
        else if (!route.IsDictationEngine)
        {
            _speechEngineWhenVisitBegan = null;
        }

        if (!previous.IsAiPolish && route.IsAiPolish)
        {
            _polishProviderWhenVisitBegan = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        }
        else if (!route.IsAiPolish)
        {
            _polishProviderWhenVisitBegan = null;
        }
    }

    private void NavigateToDictationTab(string tabKey)
    {
        var targetRoute = SettingsRoute.Normalize("settings-dictation", tabKey);
        if (TryBeginGuardedLeave(targetRoute, revertSidebarSelection: false))
        {
            return;
        }

        CommitNavigationRouteState(targetRoute);
        ClearPendingSettingsSearchNavigation();
        SelectDictationTab(tabKey);
    }

    /// <summary>
    /// The entry already marked raises no change of selection. From a page under it, a meeting's, a click on it
    /// goes to the entry's own page.
    /// </summary>
    private void ProductNavigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem { Tag: string tag } item ||
            !ReferenceEquals(item, sender.SelectedItem) ||
            MeetingDetailPage?.Visibility != Visibility.Visible)
        {
            return;
        }

        var targetRoute = SettingsRoute.Normalize(tag, null);
        _switchFromSidebar = true;
        if (!TryBeginGuardedLeave(targetRoute, revertSidebarSelection: false))
        {
            NavigateCommittedRoute(targetRoute);
        }
    }

    private bool TryBeginGuardedLeave(SettingsRoute targetRoute, bool revertSidebarSelection)
    {
        if (!CanGuardLeave)
        {
            return false;
        }

        if (_isLeaveDialogOpen)
        {
            _pendingSupersededRoute = targetRoute;
            if (revertSidebarSelection)
            {
                SelectNavigationItemWithoutNavigation(_currentSettingsRoute.PageTag);
            }

            return true;
        }

        if (!TryEvaluateLeaveRequest(targetRoute, out _, out _, out _))
        {
            return false;
        }

        if (revertSidebarSelection)
        {
            SelectNavigationItemWithoutNavigation(_currentSettingsRoute.PageTag);
        }

        _ = PromptAndHandleSetupLeaveAsync(targetRoute);
        return true;
    }

    private bool TryEvaluateLeaveRequest(
        SettingsRoute targetRoute,
        out SetupLeaveDialogContent? dialogContent,
        out SpeechSetupLeaveRequest? speechRequest,
        out PolishSetupLeaveRequest? polishRequest)
    {
        dialogContent = null;
        speechRequest = null;
        polishRequest = null;

        if (!CanGuardLeave)
        {
            return false;
        }

        if (_currentSettingsRoute.IsDictationEngine && !targetRoute.IsDictationEngine)
        {
            speechRequest = SpeechSetupLeaveGuard.CreateRequest(
                _currentSettingsRoute,
                targetRoute,
                CaptureSpeechSetupFacts(),
                _speechEngineWhenVisitBegan);
            if (speechRequest is not null)
            {
                dialogContent = SpeechSetupLeaveGuard.BuildContent(speechRequest);
                return true;
            }
        }

        if (_currentSettingsRoute.IsAiPolish && !targetRoute.IsAiPolish)
        {
            polishRequest = PolishSetupLeaveGuard.CreateRequest(
                _currentSettingsRoute,
                targetRoute,
                CapturePolishSetupFacts(),
                _polishProviderWhenVisitBegan,
                IsPolishProviderReadyForGoBack);
            if (polishRequest is not null)
            {
                dialogContent = PolishSetupLeaveGuard.BuildContent(polishRequest);
                return true;
            }
        }

        return false;
    }

    private SpeechSetupFacts CaptureSpeechSetupFacts()
    {
        var installed = new Dictionary<FinalAsrEngine, bool?>();
        var downloading = new HashSet<FinalAsrEngine>();
        foreach (var (engine, state) in _speechModelStates)
        {
            installed[engine] = state.DeliveryStage == SpeechModelDelivery.Unknown ? null : state.IsInstalled;
            if (_activeSpeechDownloadEngine == engine ||
                state.DeliveryStage is SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating)
            {
                downloading.Add(engine);
            }
        }

        var running = _latestEngineReadiness == SpeechEngineReadiness.Ready ? _latestEngineReadinessEngine : null;
        return new SpeechSetupFacts(SelectedFinalEngine(), installed, downloading, running);
    }

    private PolishSetupFacts CapturePolishSetupFacts()
    {
        var provider = PolishProviderFromIndex(SelectedIndexOf(PolishProviderChoices));
        var isCloud = IsCloudProvider(provider);
        var hasStoredKey = !isCloud || _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        var keyRejected = isCloud && _cloudKeyRejectedProvider == provider;
        var hasUnsavedKeyDraft = isCloud && !string.IsNullOrWhiteSpace(ApiKeyPasswordBox?.Password);

        var ollamaView = provider == PolishProvider.Ollama ? OllamaModels?.View : null;
        var ollamaDownloading = ollamaView?.Rows.Any(row => row.Downloading) == true;
        var ollamaSnapshotKnown = ollamaView is not null
            && ollamaView.Setup.StatusBadge is not ("Checking" or "Starting");
        OllamaServerState? ollamaServer = null;
        var ollamaFound = false;
        var ollamaSelectedInstalled = false;
        if (ollamaView is not null)
        {
            ollamaFound = ollamaView.Setup.Action != OllamaSetupAction.DownloadOllama;
            ollamaServer = ollamaView.Setup.StatusBadge switch
            {
                "Invalid endpoint" => OllamaServerState.EndpointInvalid,
                "Not responding" => OllamaServerState.NotResponding,
                "Not running" or "Not installed" => OllamaServerState.NotListening,
                "Running" when ollamaView.Setup.Action == OllamaSetupAction.DownloadRecommended => OllamaServerState.NoModels,
                "Running" => OllamaServerState.Ready,
                "Starting" => OllamaServerState.Starting,
                _ => null,
            };
            ollamaSelectedInstalled = !string.IsNullOrWhiteSpace(_selectedPolishModelId)
                && ollamaView.Rows.Any(row =>
                    row.Installed && OllamaModelCatalog.SameModel(row.Id, _selectedPolishModelId));
        }

        var egOneState = provider == PolishProvider.EgOne
            ? ResolveEgOneDisplayState(ResolveSelectedEgOneModelId())
            : null;

        var isCloudUnavailable = isCloud
            && _cloudUnavailableModel is { } unavailable
            && unavailable.Provider == provider
            && string.Equals(unavailable.ModelId, _selectedPolishModelId, StringComparison.OrdinalIgnoreCase);
        var openAiAuthMode = provider == PolishProvider.OpenAI
            ? _openAiAuthMode
            : OpenAiAuthMode.ApiKey;
        var (chatGptSession, chatGptPhase, chatGptStorageUnreadable) = GetChatGptAuthState();
        var chatGptInProgress = chatGptPhase.Kind is ChatGptSignInPhaseKind.Waiting or ChatGptSignInPhaseKind.Finishing;

        return new PolishSetupFacts(
            Provider: provider,
            CloudHasStoredKey: hasStoredKey,
            CloudKeyRejected: keyRejected,
            CloudHasUnsavedKeyDraft: hasUnsavedKeyDraft,
            SelectedModelId: _selectedPolishModelId,
            OllamaSnapshotKnown: ollamaSnapshotKnown,
            OllamaServer: ollamaServer,
            OllamaFound: ollamaFound,
            OllamaDownloading: ollamaDownloading,
            OllamaSelectedModelInstalled: ollamaSelectedInstalled,
            SelectedEgOneState: egOneState,
            EgOneServerExecutableExists: _egOneServerExecutableExists,
            CloudModelUnavailable: isCloudUnavailable,
            OpenAiAuthMode: openAiAuthMode,
            ChatGptSession: chatGptSession,
            ChatGptStorageUnreadable: chatGptStorageUnreadable,
            ChatGptSignInInProgress: chatGptInProgress);
    }

    private bool IsPolishProviderReadyForGoBack(PolishProvider provider)
    {
        if (provider == PolishProvider.None)
        {
            return false;
        }

        if (provider == PolishProvider.OpenAI &&
            _openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
        {
            var (chatGptSession, _, chatGptStorageUnreadable) = GetChatGptAuthState();
            return ChatGptSignInPresentation.IsPlanReady(chatGptSession, chatGptStorageUnreadable) &&
                !(_cloudUnavailableModel is { } unavailable && unavailable.Provider == provider);
        }

        if (IsCloudProvider(provider))
        {
            return _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found
                && _cloudKeyRejectedProvider != provider
                && !(_cloudUnavailableModel is { } unavailable && unavailable.Provider == provider);
        }

        if (provider == PolishProvider.EgOne)
        {
            var state = ResolveEgOneDisplayState(ResolveSelectedEgOneModelId());
            return state.IsInstalled && _egOneServerExecutableExists;
        }

        if (provider == PolishProvider.Ollama && OllamaModels?.View is { } view)
        {
            return string.Equals(view.Setup.StatusBadge, "Running", StringComparison.Ordinal)
                && view.Rows.Any(row => row.Installed);
        }

        return false;
    }

    private async Task PromptAndHandleSetupLeaveAsync(SettingsRoute initialTargetRoute)
    {
        if (_isLeaveDialogOpen)
        {
            _pendingSupersededRoute = initialTargetRoute;
            return;
        }

        if (!TryEvaluateLeaveRequest(initialTargetRoute, out var content, out var speechRequest, out var polishRequest) ||
            content is null)
        {
            NavigateCommittedRoute(initialTargetRoute);
            return;
        }

        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        _isLeaveDialogOpen = true;
        _pendingSupersededRoute = null;
        SetupLeaveDialogAction? chosenAction = null;

        try
        {
            var dialog = BuildSetupLeaveContentDialog(xamlRoot, content, action => chosenAction = action);
            if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) is null)
            {
                ClearPendingSettingsSearchNavigation();
                return;
            }
        }
        finally
        {
            _isLeaveDialogOpen = false;
        }

        if (!CanGuardLeave)
        {
            _pendingSupersededRoute = null;
            ClearPendingSettingsSearchNavigation();
            return;
        }

        var finalTarget = _pendingSupersededRoute ?? initialTargetRoute;
        _pendingSupersededRoute = null;

        if (speechRequest is not null)
        {
            await ApplySpeechLeaveResolutionAsync(
                chosenAction,
                speechRequest with { Target = finalTarget }).ConfigureAwait(true);
            return;
        }

        if (polishRequest is not null)
        {
            await ApplyPolishLeaveResolutionAsync(
                chosenAction,
                polishRequest with { Target = finalTarget }).ConfigureAwait(true);
        }
    }

    private ContentDialog BuildSetupLeaveContentDialog(
        XamlRoot xamlRoot,
        SetupLeaveDialogContent content,
        Action<SetupLeaveDialogAction> onButtonPressed)
    {
        var bodyStack = new StackPanel
        {
            Spacing = 16,
        };
        bodyStack.Children.Add(new TextBlock
        {
            Text = content.Message,
            TextWrapping = TextWrapping.Wrap,
        });

        var actionsPanel = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        Button? primaryButton = null;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = (Content as FrameworkElement)?.RequestedTheme ?? ElementTheme.Default,
            Title = content.Title,
            Content = bodyStack,
        };

        foreach (var buttonSpec in content.Buttons)
        {
            var styleKey = buttonSpec.IsPrimary ? "BrandPrimaryButtonStyle" : "BrandQuietButtonStyle";
            var button = new Button
            {
                Content = buttonSpec.Title,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Style = Application.Current.Resources[styleKey] as Style,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, buttonSpec.Title);
            button.Click += (_, _) =>
            {
                onButtonPressed(buttonSpec.Action);
                dialog.Hide();
            };

            if (buttonSpec.IsPrimary && primaryButton is null)
            {
                primaryButton = button;
            }

            actionsPanel.Children.Add(button);
        }

        bodyStack.Children.Add(actionsPanel);
        if (primaryButton is not null)
        {
            dialog.Opened += (_, _) => primaryButton.Focus(FocusState.Programmatic);
        }

        return dialog;
    }

    private Task ApplySpeechLeaveResolutionAsync(
        SetupLeaveDialogAction? chosenAction,
        SpeechSetupLeaveRequest request)
    {
        var outcome = SpeechSetupLeaveGuard.Resolve(
            chosenAction,
            request,
            CaptureSpeechSetupFacts(),
            _speechEngineWhenVisitBegan);

        switch (outcome.Kind)
        {
            case SpeechSetupLeaveOutcomeKind.SetUp when outcome.Engine is { } engine:
                ClearPendingSettingsSearchNavigation();
                ShowSpeechEngineNotice(string.Empty);
                if (IsSpeechEngineBusy?.Invoke() == true)
                {
                    ShowSpeechEngineNotice(EnginePolishPresentation.SpeechDownloadBlockedBusyNotice);
                }
                else
                {
                    SpeechEngineDownloadRequested?.Invoke(engine);
                }

                break;

            case SpeechSetupLeaveOutcomeKind.RestoreAndNavigate when outcome.Engine is { } previousEngine && outcome.Target is { } restoreTarget:
                _ = ApplySelectedEngineCard(previousEngine);
                NavigateCommittedRoute(restoreTarget);
                break;

            case SpeechSetupLeaveOutcomeKind.Navigate when outcome.Target is { } navigateTarget:
                NavigateCommittedRoute(navigateTarget);
                break;

            default:
                ClearPendingSettingsSearchNavigation();
                break;
        }

        return Task.CompletedTask;
    }

    private async Task ApplyPolishLeaveResolutionAsync(
        SetupLeaveDialogAction? chosenAction,
        PolishSetupLeaveRequest request)
    {
        var outcome = PolishSetupLeaveGuard.Resolve(
            chosenAction,
            request,
            CapturePolishSetupFacts(),
            _polishProviderWhenVisitBegan,
            IsPolishProviderReadyForGoBack);

        switch (outcome.Kind)
        {
            case PolishSetupLeaveOutcomeKind.Stay:
                ClearPendingSettingsSearchNavigation();
                FocusIncompletePolishControl(request.Problem);
                break;

            case PolishSetupLeaveOutcomeKind.RestoreAndNavigate when outcome.Provider is { } previousProvider && outcome.Target is { } restoreTarget:
                await ApplySelectedPolishProviderCardAsync(
                    PolishProviderIndex(previousProvider),
                    previousProvider,
                    allowDefaultModel: true).ConfigureAwait(true);
                NavigateCommittedRoute(restoreTarget);
                break;

            case PolishSetupLeaveOutcomeKind.Navigate when outcome.Target is { } navigateTarget:
                NavigateCommittedRoute(navigateTarget);
                break;

            default:
                ClearPendingSettingsSearchNavigation();
                break;
        }
    }

    private void FocusIncompletePolishControl(PolishSetupProblemKind problem)
    {
        switch (problem)
        {
            case PolishSetupProblemKind.CloudKeyMissing:
            case PolishSetupProblemKind.CloudKeyUnsavedDraft:
            case PolishSetupProblemKind.CloudKeyRejected:
                ApiKeyPasswordBox?.Focus(FocusState.Programmatic);
                break;
            case PolishSetupProblemKind.CloudNoModel:
            case PolishSetupProblemKind.CloudModelUnavailable:
            case PolishSetupProblemKind.OllamaNoModel:
                PolishModelPicker?.Focus(FocusState.Programmatic);
                break;
            case PolishSetupProblemKind.EgOneUnavailable:
                SetPolishProviderChooserOpen(true);
                PolishProviderComboBox?.Focus(FocusState.Programmatic);
                break;
        }
    }

    private void SelectNavigationItemWithoutNavigation(string pageTag)
    {
        var row = NavigationRows()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), pageTag, StringComparison.Ordinal));
        if (row is null && string.Equals(pageTag, "history", StringComparison.Ordinal))
        {
            row = HistoryNavItem;
        }

        _isHandlingGuardedNavigation = true;
        try
        {
            ProductNavigation.SelectedItem = row;
        }
        finally
        {
            _isHandlingGuardedNavigation = false;
        }
    }

    private void NavigateCommittedRoute(SettingsRoute route)
    {
        if (string.Equals(route.PageTag, "whats-new", StringComparison.Ordinal))
        {
            _isHandlingGuardedNavigation = true;
            try
            {
                ProductNavigation.SelectedItem = null;
            }
            finally
            {
                _isHandlingGuardedNavigation = false;
            }

            CommitNavigationRouteState(route);
            ShowPage("whats-new");
            CompletePendingSettingsSearchNavigation(route);
            return;
        }

        var row = NavigationRows()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), route.PageTag, StringComparison.Ordinal));
        if (row is null && string.Equals(route.PageTag, "history", StringComparison.Ordinal))
        {
            row = HistoryNavItem;
        }

        if (row is null)
        {
            ClearPendingSettingsSearchNavigation();
            return;
        }

        _isHandlingGuardedNavigation = true;
        _suppressedSelectionChangedPageTag = route.PageTag;
        try
        {
            if (!ReferenceEquals(ProductNavigation.SelectedItem, row))
            {
                ProductNavigation.SelectedItem = row;
            }
        }
        finally
        {
            _isHandlingGuardedNavigation = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (string.Equals(_suppressedSelectionChangedPageTag, route.PageTag, StringComparison.Ordinal))
                {
                    _suppressedSelectionChangedPageTag = null;
                }
            });
        }

        CommitNavigationRouteState(route);
        ShowPage(route.PageTag, route.TabKey);
        var searching = _pendingSettingsSearch is not null;
        CompletePendingSettingsSearchNavigation(route);
        var fromSidebar = _switchFromSidebar;
        _pendingPageSwitchSettles++;
        // Low priority, so the new page has been laid out and its controls can take focus.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => SettleFocusAfterPageSwitch(fromSidebar, searching));
    }

    /// <summary>Whether the page now showing was chosen in the sidebar, which then keeps the focus.</summary>
    private bool _switchFromSidebar;

    /// <summary>Page switches that have not settled their focus yet. Each decides for itself.</summary>
    private int _pendingPageSwitchSettles;

    /// <summary>
    /// Keeps a page switch from dropping focus on the sidebar's resize handle. The element that had it leaves with the
    /// old page or with the leave prompt. Programmatic focus keeps the last input's kind, so a box shows only for keys.
    /// </summary>
    private void SettleFocusAfterPageSwitch(bool fromSidebar, bool searching)
    {
        _pendingPageSwitchSettles--;
        if (_shuttingDownProductWindows || Content?.XamlRoot is not { } root || OnboardingView?.Visibility == Visibility.Visible)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
        if (fromSidebar)
        {
            // Sending a sidebar choice into the page would stop the arrow keys moving through pages.
            if (focused is null || ReferenceEquals(focused, SidebarResizeHandle))
            {
                (ProductNavigation.SelectedItem as Control)?.Focus(FocusState.Programmatic);
            }

            return;
        }

        // A settings search lands on the exact setting itself; leave it there.
        if (searching && focused is not null && !ReferenceEquals(focused, SidebarResizeHandle))
        {
            return;
        }

        // Every page's host stays visible and only its content collapses, so search the whole content area.
        // A caller that already put focus on a control of the new page, or a dialog that is open, keeps it.
        MainContentGrid.UpdateLayout();
        if ((focused is not null && IsInside(focused, MainContentGrid)) ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog))
        {
            return;
        }

        FocusFirstControlIn(MainContentGrid);
    }

    /// <summary>
    /// The resize handle is the last tab stop, so the window drops focus on it when the control that had it is hidden,
    /// disabled or removed (#571). A move away from a control that is still there, such as Tab, is left alone.
    /// </summary>
    private void SidebarResizeHandle_GettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        // Not decided by args.Direction: the framework's own move off a vanished control can carry one.
        if (args.OldFocusedElement is not UIElement lost)
        {
            return;
        }

        // A hidden or disabled control already shows it here; a removed one is still attached until later.
        var alreadyGone = !IsStillOnScreen(lost);
        var byKeyboard = args.InputDevice == FocusInputDeviceKind.Keyboard;
        var places = new List<DependencyObject>();
        for (var place = VisualTreeHelper.GetParent(lost); place is not null; place = VisualTreeHelper.GetParent(place))
        {
            places.Add(place);
        }

        // Low priority, after the code that hid, disabled or removed the control has finished.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (alreadyGone || !IsStillOnScreen(lost))
            {
                ReturnStrandedFocus(places, byKeyboard);
            }
        });
    }

    private bool IsStillOnScreen(UIElement element)
    {
        if (element is Control { IsEnabled: false })
        {
            return false;
        }

        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed })
            {
                return false;
            }

            if (ReferenceEquals(node, Content))
            {
                return true;
            }
        }

        // A flyout or dialog has its own tree; while it is open, what is in it is still there.
        return Content?.XamlRoot is { } root &&
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is { } child && IsInside(element, child));
    }

    /// <summary>
    /// Keeps the reader's place: the nearest part of the page that is still shown, else the page's first control.
    /// A page switch decides for itself.
    /// </summary>
    private void ReturnStrandedFocus(List<DependencyObject> places, bool byKeyboard)
    {
        if (_pendingPageSwitchSettles > 0 || _shuttingDownProductWindows || Content?.XamlRoot is not { } root ||
            OnboardingView?.Visibility == Visibility.Visible ||
            !ReferenceEquals(FocusManager.GetFocusedElement(root), SidebarResizeHandle))
        {
            return;
        }

        MainContentGrid.UpdateLayout();
        Control? landed = null;
        foreach (var place in places)
        {
            if (IsInside(place, MainContentGrid) && (landed = FocusFirstControlIn(place)) is not null)
            {
                break;
            }
        }

        landed ??= FocusFirstControlIn(MainContentGrid);
        if (landed is not null && byKeyboard)
        {
            IgnoreOneMorePress(landed);
        }
    }

    private static Control? FocusFirstControlIn(DependencyObject scope) =>
        FocusManager.FindFirstFocusableElement(scope) is Control control && control.Focus(FocusState.Programmatic) ? control : null;

    // The second half of a double press must not reach the control that was just given focus: after Start that is
    // Stop. One Enter or Space is ignored there for as long as Windows counts two presses as a double one. Any other
    // key ends it at once, and nothing runs on a timer.
    private Control? _pressGuarded;
    private long _pressGuardEnds;
    private Windows.System.VirtualKey? _ignoredKey;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private void IgnoreOneMorePress(Control control)
    {
        EndPressGuard();
        _pressGuarded = control;
        _pressGuardEnds = Environment.TickCount64 + GetDoubleClickTime();
        control.PreviewKeyDown += PressGuarded_PreviewKeyDown;
        control.PreviewKeyUp += PressGuarded_PreviewKeyUp;
    }

    private void EndPressGuard()
    {
        if (_pressGuarded is not { } control)
        {
            return;
        }

        control.PreviewKeyDown -= PressGuarded_PreviewKeyDown;
        control.PreviewKeyUp -= PressGuarded_PreviewKeyUp;
        _pressGuarded = null;
        _ignoredKey = null;
    }

    private void PressGuarded_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == _ignoredKey)
        {
            e.Handled = true;
        }
        else if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space))
        {
            EndPressGuard();
        }
        else if (e.KeyStatus.WasKeyDown)
        {
            // Still held from the press that removed the old control. A button takes such a repeat for a new press.
            e.Handled = true;
        }
        else if (_ignoredKey is null && Environment.TickCount64 < _pressGuardEnds)
        {
            // A button clicks on the release, so the whole press is ignored: this, its repeats and its release.
            e.Handled = true;
            _ignoredKey = e.Key;
        }
        else
        {
            EndPressGuard();
        }
    }

    private void PressGuarded_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == _ignoredKey)
        {
            e.Handled = true;
            EndPressGuard();
        }
    }
}
