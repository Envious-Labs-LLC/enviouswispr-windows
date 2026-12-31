using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>First setup's cloud tab: keeping a pasted key and making the service on show the choice.</summary>
public sealed partial class MainWindow
{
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
        var entered = OnboardingCloudApiKeyBox.Password;
        var step = _onboarding.Step;
        // Back, another service, an edited box or a closing window: the answer is no longer wanted.
        bool StillWanted() => !_session.Closing && generation == _onboardingCloudCheckGeneration &&
            _onboarding.Step == step && _onboardingCloudProvider == provider &&
            OnboardingCloudApiKeyBox.Password == entered;
        var name = PolishProviderCopy.DisplayName(provider);
        var hadKey = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        SetLiveText(OnboardingCloudKeyStatusText, Loc.Format("Checking {0} key...", name));
        OnboardingCloudCheckKeyButton.IsEnabled = false;
        var check = await _session.Provider.CheckThenSaveKeyAsync(provider, entered, StillWanted).ConfigureAwait(true);
        if (check is null || !StillWanted())
        {
            if (!_session.Closing)
            {
                RefreshOnboardingCloudKeyStatusText(_onboardingCloudProvider);
                OnboardingCloudApiKeyBox_PasswordChanged(OnboardingCloudApiKeyBox, new RoutedEventArgs());
            }

            return false;
        }

        OnboardingCloudApiKeyBox.Password = string.Empty;
        OnboardingCloudCheckKeyButton.IsEnabled = _session.Provider.KeyStatus(provider) == ApiKeyReadStatus.Found;
        if (check.Refused || check.Saved != ApiKeySaveOutcome.Saved)
        {
            SetLiveText(OnboardingCloudKeyStatusText, check.Refused
                ? OnboardingCopy.KeyRefused(name, hadKey)
                : Loc.T("Windows Credential Manager could not store the key."));
            OnboardingCloudApiKeyBox.Focus(FocusState.Programmatic);
            return false;
        }

        if (provider == PolishProvider.OpenAI)
        {
            // A model saved under the ChatGPT plan may not exist for a key, so the one suggested for keys is shown.
            if (_settings.Preferences.Polish is { Provider: PolishProvider.OpenAI, OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan } plan &&
                OnboardingCloudModelComboBox.SelectedItem as string == plan.ModelId)
            {
                var suggested = _session.Provider.RecommendedModel(provider, OpenAiAuthMode.ApiKey) ??
                    GetDefaultCloudModelFallback(provider);
                PopulateOnboardingCloudModels(provider, new[] { suggested }, suggested);
            }

            _openAiAuthMode = OpenAiAuthMode.ApiKey;
            _onboardingOpenAiKeyEntered = true;
        }

        return true;
    }
}
