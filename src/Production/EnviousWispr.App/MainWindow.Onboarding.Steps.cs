using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>13-screen Fluent 2 onboarding walkthrough step handlers, cloud API key setup, and key rehearsal.</summary>
public sealed partial class MainWindow
{
    internal void OnboardingSuggestedLanguageButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_suggestedSystemLanguageCode))
        {
            return;
        }

        SelectOnboardingLanguage(_suggestedSystemLanguageCode);
    }

    internal void OnboardingDetectAutoCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_onboardingIsUpdatingLanguageUi)
        {
            return;
        }

        SelectOnboardingLanguage(LanguageCatalog.AutomaticCode);
    }

    internal void OnboardingLanguageSearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        RefreshOnboardingLanguageList();

    internal void OnboardingLanguageSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        if (OnboardingLanguageListView.ItemsSource is IReadOnlyList<OnboardingLanguageRow> visible && visible.Count == 1)
        {
            SelectOnboardingLanguage(visible[0].Code);
            e.Handled = true;
        }
    }

    internal void OnboardingLanguageListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is OnboardingLanguageRow row)
        {
            SelectOnboardingLanguage(row.Code);
        }
    }

    private void SelectOnboardingLanguage(string? languageCode)
    {
        var rec = ComputeOnboardingRecommendation(languageCode);
        _onboardingRecommendation = rec;
        _onboarding.SelectLanguage(languageCode, rec);
        _onboardingLipsTracker.ObserveLanguageMatched(_onboarding.Choices.LanguageCode);
        SyncLiveInventoryToOnboarding();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
        // A row's status is read when somebody reaches the row, which is not the same as being told. Automatic
        // detection is not a row and says its own state.
        if (_onboardingAllLanguageRows.FirstOrDefault(row =>
                string.Equals(row.Code, _onboarding.Choices.LanguageCode, StringComparison.OrdinalIgnoreCase)) is { } chosen)
        {
            Announce($"{chosen.DisplayTitle}, selected");
        }
    }

    internal void OnboardingOpenSpeechCompareButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        _onboarding.OpenSpeechCompare();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingSpeechCompareCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_onboardingIsUpdatingCards || sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        var engine = Enum.Parse<FinalAsrEngine>(tag);
        var modelId = SpeechModels.For(engine).ModelId;
        _onboarding.SelectSpeech(engine, modelId);
        _onboardingLipsTracker.ObserveSpeechSelected(_onboarding.Choices.SpeechEngine, _onboarding.Choices.SpeechModelId);
        SyncLiveInventoryToOnboarding();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingLanguageChipsHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateOnboardingLanguageChipsLayout(e.NewSize.Width);

    private void UpdateOnboardingLanguageChipsLayout(double availableWidth)
    {
        if (OnboardingLanguageChipsGrid is null ||
            OnboardingLanguageChipsCol0 is null ||
            OnboardingLanguageChipsCol1 is null ||
            OnboardingLanguageEngineBadge is null ||
            OnboardingSuggestedLanguageButton is null)
        {
            return;
        }

        var suggestionVisible = OnboardingSuggestedLanguageButton.Visibility == Visibility.Visible;
        var width = availableWidth > 0
            ? availableWidth
            : OnboardingStageHost?.ActualWidth ?? 0;
        var stack = !suggestionVisible || (width > 0 && width < 480);
        var spacing = LayoutDouble("BrandSpacingS");

        OnboardingLanguageChipsGrid.HorizontalAlignment = HorizontalAlignment.Stretch;

        if (stack)
        {
            OnboardingLanguageChipsGrid.ColumnSpacing = 0;
            OnboardingLanguageChipsGrid.RowSpacing = suggestionVisible ? spacing : 0;
            OnboardingLanguageChipsCol0.Width = new GridLength(1, GridUnitType.Star);
            OnboardingLanguageChipsCol1.Width = new GridLength(0);
            OnboardingLanguageEngineBadge.HorizontalAlignment = HorizontalAlignment.Center;
            OnboardingSuggestedLanguageButton.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetRow(OnboardingSuggestedLanguageButton, 1);
            Grid.SetColumn(OnboardingSuggestedLanguageButton, 0);
        }
        else
        {
            OnboardingLanguageChipsGrid.ColumnSpacing = spacing;
            OnboardingLanguageChipsGrid.RowSpacing = 0;
            // Sized to their words and centred as a pair: fixed shares cut off the longer model names.
            OnboardingLanguageChipsGrid.HorizontalAlignment = HorizontalAlignment.Center;
            OnboardingLanguageChipsCol0.Width = GridLength.Auto;
            OnboardingLanguageChipsCol1.Width = GridLength.Auto;
            OnboardingLanguageEngineBadge.HorizontalAlignment = HorizontalAlignment.Right;
            OnboardingSuggestedLanguageButton.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(OnboardingSuggestedLanguageButton, 0);
            Grid.SetColumn(OnboardingSuggestedLanguageButton, 1);
        }
    }

    internal void OnboardingSpeechCompareGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (OnboardingSpeechCompareGrid is null || OnboardingSpeechCompareCol1 is null)
        {
            return;
        }

        var stack = e.NewSize.Width > 0 && e.NewSize.Width < 420;
        OnboardingSpeechCompareCol1.Width = stack ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        FrameworkElement[] cards =
        [
            OnboardingParakeetCompareCard,
            OnboardingCohereLargeCompareCard,
            OnboardingCohereSmallCompareCard,
            OnboardingWhisperCompareCard,
        ];
        var columns = stack ? 1 : 2;
        for (var index = 0; index < cards.Length; index++)
        {
            Grid.SetRow(cards[index], index / columns);
            Grid.SetColumn(cards[index], index % columns);
        }
    }

    internal void OnboardingPolishPickGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveTwoColumnGrid(
            OnboardingPolishPickGrid,
            e.NewSize.Width,
            420,
            OnboardingPolishPickCol1,
            OnboardingPolishSecondaryCard);

    internal void OnboardingSeeAllEgOneGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyResponsiveThreeCardGridLayout(
            OnboardingSeeAllEgOneGrid,
            e.NewSize.Width,
            stackThreshold: 640,
            [OnboardingSeeAllEgOneFullCard, OnboardingSeeAllEgOneMiniCard, OnboardingSeeAllEgOneMicroCard]);

    private static void ApplyResponsiveTwoColumnGrid(
        Grid grid,
        double width,
        double stackThreshold,
        ColumnDefinition secondColumn,
        FrameworkElement secondCard)
    {
        if (grid is null || secondColumn is null || secondCard is null)
        {
            return;
        }

        if (width > 0 && width < stackThreshold)
        {
            secondColumn.Width = new GridLength(0);
            Grid.SetRow(secondCard, 1);
            Grid.SetColumn(secondCard, 0);
        }
        else
        {
            secondColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(secondCard, 0);
            Grid.SetColumn(secondCard, 1);
        }
    }

    internal void OnboardingPolishPrimaryCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_onboardingIsUpdatingCards || sender is not RadioButton { Tag: string modelId })
        {
            return;
        }

        _onboarding.SelectPolish(OnboardingPolishChoiceKind.EgOne, EgOneModelCatalog.NormalizeOrDefault(modelId));
        ObserveOnboardingPolishSelectionForLips();
        SyncLiveInventoryToOnboarding();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingOpenPolishSeeAllButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        _onboardingSeeAllCloudTab = TryGetCloudProvider(_onboarding.Choices.PolishChoice, out var chosen);
        _onboarding.OpenPolishSeeAll();
        if (_onboardingSeeAllCloudTab)
        {
            SelectOnboardingCloudProvider(chosen);
        }

        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal async void OnboardingSkipPolish_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        _onboarding.SelectPolish(OnboardingPolishChoiceKind.None);
        SyncLiveInventoryToOnboarding();
        await AdvanceFromPolishChoiceAsync().ConfigureAwait(true);
    }

    internal void OnboardingPolishLowSpecCloudButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        _onboardingSeeAllCloudTab = true;
        _onboarding.OpenPolishSeeAll();
        SelectOnboardingCloudProvider(_onboardingCloudProvider);
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingPolishTabLocalButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingCloudCheckGeneration++;
        OnboardingCloudApiKeyBox.Password = string.Empty;
        _onboardingSeeAllCloudTab = false;
        RenderOnboarding();
    }

    internal void OnboardingPolishTabCloudButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingSeeAllCloudTab = true;
        SelectOnboardingCloudProvider(_onboardingCloudProvider);
        RenderOnboarding();
    }

    internal void OnboardingSeeAllEgOneCard_Checked(object sender, RoutedEventArgs e)
    {
        if (_onboardingIsUpdatingCards || sender is not RadioButton { Tag: string modelId })
        {
            return;
        }

        _onboardingCloudCheckGeneration++;
        _onboardingSeeAllCloudTab = false;
        _onboarding.SelectPolish(OnboardingPolishChoiceKind.EgOne, EgOneModelCatalog.NormalizeOrDefault(modelId));
        ObserveOnboardingPolishSelectionForLips();
        SyncLiveInventoryToOnboarding();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingCloudProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        var provider = tag switch
        {
            "Gemini" => PolishProvider.Gemini,
            "Claude" => PolishProvider.Anthropic,
            _ => PolishProvider.OpenAI,
        };
        SelectOnboardingCloudProvider(provider);
        RenderOnboarding();
    }

    internal async void OnboardingCloudGetKeyLink_Click(object sender, RoutedEventArgs e)
    {
        var url = _onboardingCloudProvider switch
        {
            PolishProvider.Gemini => "https://aistudio.google.com/apikey",
            PolishProvider.Anthropic => "https://console.anthropic.com/settings/keys",
            _ => "https://platform.openai.com/api-keys",
        };
        try
        {
            await Launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
        }
    }

    private void SelectOnboardingCloudProvider(PolishProvider provider)
    {
        if (_onboardingCloudProvider != provider)
        {
            OnboardingCloudApiKeyBox.Password = string.Empty;
        }

        _onboardingCloudCheckGeneration++;
        _onboardingCloudProvider = provider;
        var kind = ToOnboardingPolishKind(provider);
        // Looking at a service does not choose it: Continue, or a key that checks out, does.
        var defaultModel = _session.Provider.RecommendedModel(provider) ?? GetDefaultCloudModelFallback(provider);
        var currentModel = _onboarding.Choices.PolishChoice == kind &&
            !string.IsNullOrWhiteSpace(_onboarding.Choices.CloudModelId)
            ? _onboarding.Choices.CloudModelId
            : defaultModel;
        PopulateOnboardingCloudModels(provider, new[] { defaultModel }, currentModel);
        RefreshOnboardingCloudKeyStatusText(provider);
        OnboardingCloudCheckKeyButton.IsEnabled = !string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password) ||
            _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
    }

    private static OnboardingPolishChoiceKind ToOnboardingPolishKind(PolishProvider provider) => provider switch
    {
        PolishProvider.Gemini => OnboardingPolishChoiceKind.Gemini,
        PolishProvider.Anthropic => OnboardingPolishChoiceKind.Claude,
        _ => OnboardingPolishChoiceKind.OpenAI,
    };

    private static bool TryGetCloudProvider(OnboardingPolishChoiceKind kind, out PolishProvider provider)
    {
        switch (kind)
        {
            case OnboardingPolishChoiceKind.OpenAI:
                provider = PolishProvider.OpenAI;
                return true;
            case OnboardingPolishChoiceKind.Claude:
                provider = PolishProvider.Anthropic;
                return true;
            case OnboardingPolishChoiceKind.Gemini:
                provider = PolishProvider.Gemini;
                return true;
            default:
                provider = PolishProvider.None;
                return false;
        }
    }

    private static string GetDefaultCloudModelFallback(PolishProvider provider) => provider switch
    {
        PolishProvider.Anthropic => "claude-haiku-4-5",
        PolishProvider.Gemini => "gemini-2.5-flash-lite",
        _ => "gpt-4o-mini",
    };

    private void PopulateOnboardingCloudModels(
        PolishProvider provider,
        IReadOnlyList<string> discoveredModels,
        string? preferredModelId)
    {
        var items = new List<string>();
        foreach (var candidate in discoveredModels)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && !items.Contains(candidate, StringComparer.Ordinal))
            {
                items.Add(candidate);
            }
        }

        var recommended = _session.Provider.RecommendedModel(provider) ?? GetDefaultCloudModelFallback(provider);
        if (!items.Contains(recommended, StringComparer.Ordinal))
        {
            items.Add(recommended);
        }

        if (!string.IsNullOrWhiteSpace(preferredModelId) && !items.Contains(preferredModelId, StringComparer.Ordinal))
        {
            items.Insert(0, preferredModelId);
        }

        _onboardingIsUpdatingCloudModels = true;
        try
        {
            OnboardingCloudModelComboBox.ItemsSource = items;
            var target = !string.IsNullOrWhiteSpace(preferredModelId) ? preferredModelId : recommended;
            OnboardingCloudModelComboBox.SelectedIndex = Math.Max(0, items.IndexOf(target));
        }
        finally
        {
            _onboardingIsUpdatingCloudModels = false;
        }
    }

    private void RefreshOnboardingCloudKeyStatusText(PolishProvider provider)
    {
        var status = _session.Provider.KeyStatus(provider);
        var message = status switch
        {
            ApiKeyReadStatus.Found => $"{PolishProviderCopy.DisplayName(provider)} API key is saved in Windows Credential Manager.",
            ApiKeyReadStatus.Unavailable => "Windows Credential Manager is unavailable right now.",
            _ => $"Paste your {PolishProviderCopy.DisplayName(provider)} API key and click Check my key, or choose a model below.",
        };
        SetLiveText(OnboardingCloudKeyStatusText, message);
    }

    internal void OnboardingCloudApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        var hasText = !string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password);
        var hasStored = _session.Provider.KeyStatus(_onboardingCloudProvider) == ApiKeyReadStatus.Found;
        OnboardingCloudCheckKeyButton.IsEnabled = hasText || hasStored;
    }

    internal async void OnboardingCloudCheckKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = _onboardingCloudProvider;
        if (!string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password) &&
            !await SaveOnboardingCloudKeyAsync(provider).ConfigureAwait(true))
        {
            return;
        }

        if (_session.Provider.KeyStatus(provider) != ApiKeyReadStatus.Found)
        {
            SetLiveText(OnboardingCloudKeyStatusText, $"Enter a {PolishProviderCopy.DisplayName(provider)} API key first.");
            OnboardingCloudApiKeyBox.Focus(FocusState.Programmatic);
            return;
        }

        var generation = ++_onboardingCloudCheckGeneration;
        SetLiveText(OnboardingCloudKeyStatusText, $"Checking {PolishProviderCopy.DisplayName(provider)} key...");
        OnboardingCloudCheckKeyButton.IsEnabled = false;
        try
        {
            var listing = await _session.Provider.ListModelsAsync(
                provider,
                null,
                OpenAiAuthMode.ApiKey).ConfigureAwait(true);
            if (listing is null ||
                _session.Closing ||
                _onboarding.Step != OnboardingStep.PolishSeeAll ||
                !_onboardingSeeAllCloudTab ||
                _onboardingCloudProvider != provider ||
                generation != _onboardingCloudCheckGeneration)
            {
                return;
            }

            if (listing.Models.Count > 0)
            {
                var selected = OnboardingCloudModelComboBox.SelectedItem as string
                    ?? _onboarding.Choices.CloudModelId
                    ?? listing.Models[0];
                PopulateOnboardingCloudModels(provider, listing.Models, selected);
                // The list falls back to a suggested model when the service did not answer, which is no choice.
                if (listing.Discovery is { Status: PolishModelDiscoveryStatus.Ready })
                {
                    _onboarding.SelectPolish(ToOnboardingPolishKind(provider), cloudModelId: selected);
                    QueueOnboardingCheckpointSave();
                }
            }

            if (listing.Discovery is { } discovery)
            {
                SetLiveText(OnboardingCloudKeyStatusText, PolishProviderCopy.ModelDiscoveryNotice(provider, discovery));
            }
        }
        finally
        {
            var canCheck = !string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password) ||
                _session.Provider.KeyStatus(_onboardingCloudProvider) == ApiKeyReadStatus.Found;
            OnboardingCloudCheckKeyButton.IsEnabled = canCheck;
        }
    }

    internal async void OnboardingCloudClearKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = _onboardingCloudProvider;
        if (!string.IsNullOrEmpty(OnboardingCloudApiKeyBox.Password))
        {
            OnboardingCloudApiKeyBox.Password = string.Empty;
            RefreshOnboardingCloudKeyStatusText(provider);
            OnboardingCloudCheckKeyButton.IsEnabled = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
            return;
        }

        if (_session.Provider.CheckKeyRemoval(provider) == ApiKeyRemovalCheck.Confirm)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = WindowRoot.XamlRoot,
                Title = $"Remove the stored {PolishProviderCopy.DisplayName(provider)} key?",
                Content = "This deletes the EnviousWispr credential from Windows Credential Manager. You can add one again anytime.",
                PrimaryButtonText = "Remove key",
                PrimaryButtonStyle = (Style)Application.Current.Resources["BrandDestructiveButtonStyle"],
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary ||
                _session.Closing ||
                _onboardingCloudProvider != provider)
            {
                return;
            }

            _ = _session.Provider.RemoveKey(provider);
        }

        RefreshOnboardingCloudKeyStatusText(provider);
        OnboardingCloudCheckKeyButton.IsEnabled = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
    }

    internal void OnboardingCloudModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_onboardingIsUpdatingCloudModels ||
            OnboardingCloudModelComboBox.SelectedItem is not string modelId ||
            _onboarding.Choices.PolishChoice != ToOnboardingPolishKind(_onboardingCloudProvider))
        {
            return;
        }

        _onboarding.SelectPolish(ToOnboardingPolishKind(_onboardingCloudProvider), cloudModelId: modelId);
        ObserveOnboardingPolishSelectionForLips();
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    /// <summary>Continue on the cloud tab: keeps a pasted key, then makes the service and model on show the choice.</summary>
    /// <returns>False when the person has to read why the key was not kept.</returns>
    private async Task<bool> CommitOnboardingCloudChoiceAsync()
    {
        var provider = _onboardingCloudProvider;
        if (!string.IsNullOrWhiteSpace(OnboardingCloudApiKeyBox.Password))
        {
            FinishOnboardingButton.IsEnabled = false;
            try
            {
                if (!await SaveOnboardingCloudKeyAsync(provider).ConfigureAwait(true))
                {
                    return false;
                }
            }
            finally
            {
                FinishOnboardingButton.IsEnabled = true;
            }
        }

        _onboarding.SelectPolish(
            ToOnboardingPolishKind(provider),
            cloudModelId: OnboardingCloudModelComboBox.SelectedItem as string);
        ObserveOnboardingPolishSelectionForLips();
        SyncLiveInventoryToOnboarding();
        return true;
    }

    /// <summary>Keeps the key in the box unless its service refuses it; the box is emptied either way.</summary>
    private async Task<bool> SaveOnboardingCloudKeyAsync(PolishProvider provider)
    {
        var generation = ++_onboardingCloudCheckGeneration;
        var name = PolishProviderCopy.DisplayName(provider);
        var hadKey = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        SetLiveText(OnboardingCloudKeyStatusText, $"Checking {name} key...");
        OnboardingCloudCheckKeyButton.IsEnabled = false;
        var check = await _session.Provider.CheckThenSaveKeyAsync(provider, OnboardingCloudApiKeyBox.Password)
            .ConfigureAwait(true);
        if (check is null || _session.Closing || generation != _onboardingCloudCheckGeneration ||
            _onboardingCloudProvider != provider)
        {
            return false;
        }

        OnboardingCloudApiKeyBox.Password = string.Empty;
        OnboardingCloudCheckKeyButton.IsEnabled = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        if (check.Refused || check.Saved != ApiKeySaveOutcome.Saved)
        {
            SetLiveText(OnboardingCloudKeyStatusText, check.Refused
                ? OnboardingCopy.KeyRefused(name, hadKey)
                : "Windows Credential Manager could not store the key.");
            OnboardingCloudApiKeyBox.Focus(FocusState.Programmatic);
            return false;
        }

        if (provider == PolishProvider.OpenAI)
        {
            _openAiAuthMode = OpenAiAuthMode.ApiKey;
            _onboardingOpenAiKeyEntered = true;
        }

        return true;
    }

    private async Task AdvanceFromPolishChoiceAsync()
    {
        var egOneTarget = _onboarding.RequiresLocalEgOne
            ? EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)
            : null;
        if (ProbeOnboardingModelsInstalled is { } probeModels)
        {
            _ = await probeModels(_onboarding.Choices.SpeechEngine, egOneTarget).ConfigureAwait(true);
        }

        SyncLiveInventoryToOnboarding();
        var speechInstalled = ModelStateFor(_onboarding.Choices.SpeechEngine).IsInstalled;
        var polishInstalled = !_onboarding.RequiresLocalEgOne ||
            ResolveEgOneDisplayState(EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)).IsInstalled;
        var needsDownload = !speechInstalled || !polishInstalled;

        _onboarding.ContinueFromPolishPick(downloadsNeededOverride: needsDownload);
        QueueOnboardingCheckpointSave();

        if (_onboarding.Step == OnboardingStep.Downloads)
        {
            StartOnboardingDownloadsIfNeeded();
        }
        else if (ApplyOnboardingEnginesChoice is { } applyEngines)
        {
            // A download left running for another choice would switch to its own model when it lands.
            if (_onboardingDownloadSnapshot?.IsRunning == true &&
                _activeRequestedDownloadPair != (_onboarding.Choices.SpeechModelId, egOneTarget))
            {
                CancelOnboardingDualDownload();
            }

            await applyEngines(
                _onboarding.Choices.SpeechEngine,
                _onboarding.Choices.PolishChoice,
                _onboarding.Choices.EgOneModelId,
                _onboarding.Choices.CloudModelId).ConfigureAwait(true);
        }

        RenderOnboarding();
    }

    private void StartOnboardingDownloadsIfNeeded()
    {
        var speechInstalled = ModelStateFor(_onboarding.Choices.SpeechEngine).IsInstalled;
        var polishInstalled = !_onboarding.RequiresLocalEgOne ||
            ResolveEgOneDisplayState(EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)).IsInstalled;
        if (speechInstalled && polishInstalled)
        {
            return;
        }

        var speechModelId = _onboarding.Choices.SpeechModelId;
        var polishModelId = _onboarding.RequiresLocalEgOne
            ? EgOneModelCatalog.NormalizeOrDefault(_onboarding.Choices.EgOneModelId)
            : null;
        var requestedPair = (speechModelId, polishModelId);
        if (!_onboarding.NeedsDownloadStart &&
            _onboardingDownloadSnapshot?.IsRunning == true &&
            _activeRequestedDownloadPair == requestedPair)
        {
            return;
        }

        _onboarding.DownloadStarted();
        _activeRequestedDownloadPair = requestedPair;
        var rec = _onboardingRecommendation ?? ComputeOnboardingRecommendation(_onboarding.Choices.LanguageCode);
        if (OnboardingDualDownloadRequested is not null)
        {
            RequestOnboardingDualDownload(speechModelId, polishModelId, rec.Polish.ParallelDownloads);
        }
        else
        {
            ModelDownloadRequested?.Invoke();
        }
    }

    internal void OnboardingDownloadCancelButton_Click(object sender, RoutedEventArgs e)
    {
        _onboarding.RequestCancel();
        CancelOnboardingDualDownload();
        RenderOnboarding();
    }

    internal void OnboardingDownloadRetryButton_Click(object sender, RoutedEventArgs e)
    {
        _onboarding.RetrySetup();
        if (_onboarding.Model == SpeechModelDelivery.Installed &&
            _onboarding.Engine != SpeechEngineReadiness.Ready &&
            _settings.Preferences.Dictation.FinalEngine != _onboarding.Choices.SpeechEngine &&
            _onboardingDownloadSnapshot?.IsRunning != true &&
            ApplyOnboardingEnginesChoice is { } applySelected)
        {
            _ = applySelected(
                _onboarding.Choices.SpeechEngine,
                _onboarding.Choices.PolishChoice,
                _onboarding.Choices.EgOneModelId,
                _onboarding.Choices.CloudModelId);
        }
        else if (_onboarding.Engine == SpeechEngineReadiness.Unavailable && _onboarding.Model == SpeechModelDelivery.Installed)
        {
            TranscriptionRetryRequested?.Invoke();
        }
        else if (_onboardingDownloadSnapshot is null)
        {
            StartOnboardingDownloadsIfNeeded();
        }
        else
        {
            RetryOnboardingDualDownload();
        }

        RenderOnboarding();
    }

    internal void OnboardingSkipPolishAndAdvance_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        SkipOnboardingPolishDownload();
        _onboarding.SelectPolish(OnboardingPolishChoiceKind.None);
        SyncLiveInventoryToOnboarding();
        if (_onboarding.Step == OnboardingStep.Downloads)
        {
            _onboarding.ContinueFromDownloads();
        }
        else if (_onboarding.Step == OnboardingStep.GettingReady)
        {
            _ = _onboarding.TryAdvanceFromGate();
        }

        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    private bool TrySkipAheadWithDeferredPolish()
    {
        if (!_onboarding.MayFinish(OnboardingExit.SkipAheadWithoutPolish))
        {
            return false;
        }

        // Keep EG-1 downloading in the background while advancing to Practice with basic cleanup.
        if (_onboarding.SkipAheadWithoutPolish())
        {
            _onboardingPolishDeferredInPractice = true;
            _onboardingSlowPolishCardVisible = false;
            _onboardingSlowPolishTimer.Stop();
            return true;
        }

        return false;
    }

    private bool TryContinueWithoutFailedPolishFromGate()
    {
        if (!_onboarding.MayFinish(OnboardingExit.ContinueWithoutPolish))
        {
            return false;
        }

        SkipOnboardingPolishDownload();
        if (_onboarding.ContinueWithoutAiPolish())
        {
            _onboarding.SelectPolish(OnboardingPolishChoiceKind.None);
            SyncLiveInventoryToOnboarding();
            return true;
        }

        return false;
    }

    private bool TryDropPolishAndAdvanceFromGate()
    {
        if (_onboarding.Step != OnboardingStep.GettingReady)
        {
            return false;
        }

        SkipOnboardingPolishDownload();
        _onboarding.SelectPolish(OnboardingPolishChoiceKind.None);
        SyncLiveInventoryToOnboarding();
        return _onboarding.TryAdvanceFromGate();
    }

    internal void OnboardingGateSlowSkipButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingUatPinnedStep = null;
        if (TrySkipAheadWithDeferredPolish())
        {
            QueueOnboardingCheckpointSave();
            RenderOnboarding();
        }
    }

    internal void OnboardingGateSlowWaitButton_Click(object sender, RoutedEventArgs e)
    {
        _onboardingSlowPolishCardVisible = false;
        _onboardingSlowPolishTimer.Stop();
        RenderOnboarding();
    }

    internal void OnboardingKeycapButton_Click(object sender, RoutedEventArgs e)
    {
        if (_onboardingKeyCaptureSession is not null)
        {
            CancelOnboardingKeyCapture();
            RenderOnboarding();
            return;
        }

        StartOnboardingKeyCapture();
    }

    internal async void OnboardingPresetHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset })
        {
            return;
        }

        CancelOnboardingKeyCapture();
        await ApplyOnboardingHotkeySelectionAsync(preset).ConfigureAwait(true);
    }

    private void StartOnboardingKeyCapture()
    {
        CancelOnboardingKeyCapture();
        KeybindCaptureActiveChanged?.Invoke(true);
        OnboardingKeyRehearsalActiveChanged?.Invoke(false);
        SetLiveText(OnboardingKeyStatusText, "Press your new dictation shortcut (press Esc to cancel)...");
        SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);

        try
        {
            _onboardingKeyCaptureSession = new WindowsKeybindCaptureSession(
                allowModifierOnly: true,
                allowEscapeAsBinding: false,
                allowClear: false,
                onCommitted: async gestureText =>
                {
                    StopOnboardingKeyCaptureSession();
                    KeybindCaptureActiveChanged?.Invoke(false);
                    await ApplyOnboardingHotkeySelectionAsync(gestureText).ConfigureAwait(true);
                },
                onCancelled: () =>
                {
                    CancelOnboardingKeyCapture();
                    SetLiveText(OnboardingKeyStatusText, string.Empty);
                    SetLiveVisibility(OnboardingKeyStatusText, Visibility.Collapsed);
                    RenderOnboarding();
                },
                onInvalidAttempt: hint =>
                {
                    SetLiveText(OnboardingKeyStatusText, hint);
                    SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);
                },
                dispatchToUi: action => DispatcherQueue.TryEnqueue(() => action()));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            CancelOnboardingKeyCapture();
            SetLiveText(OnboardingKeyStatusText, "Could not start shortcut capture. Pick a preset or try again.");
            SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);
        }

        RenderOnboarding();
    }

    private void CancelOnboardingKeyCapture()
    {
        if (_onboardingKeyCaptureSession is not null)
        {
            StopOnboardingKeyCaptureSession();
        }

        KeybindCaptureActiveChanged?.Invoke(false);
    }

    private void StopOnboardingKeyCaptureSession()
    {
        _onboardingKeyCaptureSession?.Dispose();
        _onboardingKeyCaptureSession = null;
    }

    private async Task ApplyOnboardingHotkeySelectionAsync(string gestureText)
    {
        var parsed = HotkeyGestureParser.Parse(gestureText);
        if (!parsed.Succeeded || parsed.Gesture is not { } parsedGesture)
        {
            SetLiveText(OnboardingKeyStatusText, "Use a supported shortcut such as Ctrl+Win, RightCtrl, or F8.");
            SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);
            return;
        }

        var canonical = parsedGesture.ToString()!;
        var mode = _onboarding.RecordingMode;

        if (ApplyOnboardingRecordingKey is not null)
        {
            var (applied, error) = await ApplyOnboardingRecordingKey(canonical, mode).ConfigureAwait(true);
            if (!applied)
            {
                SetLiveText(OnboardingKeyStatusText, error ?? "Could not switch shortcut right now.");
                SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);
                return;
            }
        }

        _onboardingHoldRehearsed = false;
        _onboardingDoubleTapRehearsed = false;
        _onboardingRehearsalKeyDown = false;
        _onboardingLastTapUpUtc = null;
        _onboarding.ReportRecordingKey(canonical, mode);
        SetLiveText(OnboardingKeyStatusText, mode == DictationRecordingMode.Toggle
            ? $"Shortcut set to {canonical}. Press it to try it below."
            : $"Shortcut set to {canonical}. Test holding or double-pressing it below.");
        SetLiveVisibility(OnboardingKeyStatusText, Visibility.Visible);
        QueueOnboardingCheckpointSave();
        RenderOnboarding();
    }

    internal void OnboardingView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (OnboardingView.Visibility != Visibility.Visible ||
            _onboarding.Step != OnboardingStep.Key ||
            _onboardingKeyCaptureSession is not null)
        {
            return;
        }

        if (!MatchesCurrentOnboardingHotkey(e.Key))
        {
            return;
        }

        if (!_onboardingRehearsalKeyDown)
        {
            _onboardingRehearsalKeyDown = true;
            _onboardingHoldRehearsed = true;
            _onboardingKeyHoldTimer.Tick -= OnOnboardingKeyHoldTimerTick;
            _onboardingKeyHoldTimer.Tick += OnOnboardingKeyHoldTimerTick;
            _onboardingKeyHoldTimer.Start();

            if (_onboardingLastTapUpUtc is { } lastTap &&
                DateTimeOffset.UtcNow - lastTap <= RehearsalDoubleTapWindow)
            {
                _onboardingDoubleTapRehearsed = true;
            }

            _onboarding.MarkKeyRehearsalCompleted();
            RenderOnboarding();
        }
    }

    internal void OnboardingView_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (OnboardingView.Visibility != Visibility.Visible ||
            _onboarding.Step != OnboardingStep.Key ||
            _onboardingKeyCaptureSession is not null ||
            !_onboardingRehearsalKeyDown)
        {
            return;
        }

        if (MatchesCurrentOnboardingHotkeyKeyUp(e.Key))
        {
            _onboardingRehearsalKeyDown = false;
            _onboardingKeyHoldTimer.Stop();
            _onboardingLastTapUpUtc = DateTimeOffset.UtcNow;
            RenderOnboarding();
        }
    }

    private void OnOnboardingKeyHoldTimerTick(object? sender, object e)
    {
        _onboardingKeyHoldTimer.Stop();
        if (_onboardingRehearsalKeyDown && _onboarding.Step == OnboardingStep.Key)
        {
            _onboardingHoldRehearsed = true;
            _onboarding.MarkKeyRehearsalCompleted();
            RenderOnboarding();
        }
    }

    private bool MatchesCurrentOnboardingHotkey(VirtualKey key)
    {
        var text = _onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? DictationPreferences.Default.PushToTalkGesture;
        var parsed = HotkeyGestureParser.Parse(text);
        if (!parsed.Succeeded || parsed.Gesture is not { } gesture)
        {
            return false;
        }

        var currentModifiers = HeldModifierSet() | ModifierFlagOf(key);
        if (string.IsNullOrEmpty(gesture.Key))
        {
            return currentModifiers.HasFlag(gesture.Modifiers);
        }

        if (gesture.Modifiers == HotkeyModifiers.None)
        {
            return MatchesNamedGestureKey(key, gesture.Key);
        }

        return (currentModifiers & gesture.Modifiers) == gesture.Modifiers &&
            MatchesNamedGestureKey(key, gesture.Key);
    }

    private bool MatchesCurrentOnboardingHotkeyKeyUp(VirtualKey key)
    {
        var text = _onboarding.Choices.HotkeyGestureText ?? _onboarding.RecordingKey ?? DictationPreferences.Default.PushToTalkGesture;
        var parsed = HotkeyGestureParser.Parse(text);
        if (!parsed.Succeeded || parsed.Gesture is not { } gesture)
        {
            return true;
        }

        if (string.IsNullOrEmpty(gesture.Key))
        {
            return ModifierFlagOf(key) != HotkeyModifiers.None;
        }

        return MatchesNamedGestureKey(key, gesture.Key);
    }

    private static bool MatchesNamedGestureKey(VirtualKey key, string gestureKey) => gestureKey switch
    {
        "LeftCtrl" or "RightCtrl" => key == VirtualKey.Control || key == VirtualKey.LeftControl || key == VirtualKey.RightControl,
        "LeftShift" or "RightShift" => key == VirtualKey.Shift || key == VirtualKey.LeftShift || key == VirtualKey.RightShift,
        "LeftAlt" or "RightAlt" => key == VirtualKey.Menu || key == VirtualKey.LeftMenu || key == VirtualKey.RightMenu,
        "LeftWin" => key == VirtualKey.LeftWindows,
        "RightWin" => key == VirtualKey.RightWindows,
        "Space" => key == VirtualKey.Space,
        "Escape" => key == VirtualKey.Escape,
        _ => Enum.TryParse<VirtualKey>(gestureKey, ignoreCase: true, out var mapped) && mapped == key,
    };

    internal void OnboardingPracticeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _onboarding.PracticeTextChanged(OnboardingPracticeBox.Text);
        if (_onboarding.PracticeSucceeded)
        {
            QueueOnboardingCheckpointSave();
        }

        RenderOnboarding();
    }

    internal async void OnboardingPracticeMicComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_onboardingIsUpdatingPracticeMic ||
            _isRefreshingMicrophones ||
            OnboardingPracticeMicComboBox?.SelectedItem is not MicrophoneChoice choice)
        {
            return;
        }

        _selectedMicrophoneChoice = choice;
        if (MicrophoneComboBox is not null)
        {
            _isRefreshingMicrophones = true;
            try
            {
                MicrophoneComboBox.SelectedItem = choice;
            }
            finally
            {
                _isRefreshingMicrophones = false;
            }
        }

        await UpdateSettingsAsync(current => current with { PreferredMicrophoneId = choice.Id }).ConfigureAwait(true);
    }

    private void OnboardingClosingDot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int sceneIndex })
        {
            return;
        }

        _onboarding.SetClosingBeat(sceneIndex);
        OnboardingClosingFilm?.SeekToScene(sceneIndex);
        UpdateOnboardingClosingPausePlayButton();
    }

    internal void OnboardingClosingPausePlayButton_Click(object sender, RoutedEventArgs e)
    {
        OnboardingClosingFilm?.AdvanceOrTogglePause();
        UpdateOnboardingClosingPausePlayButton();
    }

    internal void OnboardingClosingWatchAgainButton_Click(object sender, RoutedEventArgs e)
    {
        _onboarding.RestartClosing();
        OnboardingClosingFilm?.Restart();
        UpdateOnboardingClosingPausePlayButton();
    }
}
