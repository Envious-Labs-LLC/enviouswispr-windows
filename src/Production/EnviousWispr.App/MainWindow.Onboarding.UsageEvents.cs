using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>Which setup screens were shown, and how setup ended, for usage counts.</summary>
public sealed partial class MainWindow
{
    private bool _onboardingResumed;
    private OnboardingStep? _onboardingPinnedScreen;

    private void WatchOnboardingScreens()
    {
        if (OnboardingView is not null)
        {
            OnboardingView.LayoutUpdated -= OnOnboardingScreenLaidOut;
            OnboardingView.LayoutUpdated += OnOnboardingScreenLaidOut;
        }
    }

    // Taking the page out of the window is one more layout, and by then there is no page.
    private void StopWatchingOnboardingScreens()
    {
        if (OnboardingView is not null)
        {
            OnboardingView.LayoutUpdated -= OnOnboardingScreenLaidOut;
        }
    }

    // A first run's service has counted nothing yet; Run setup again counts from the start.
    private void BeginOnboardingUsageVisit(bool again)
    {
        _onboardingResumed = false;
        App.CurrentUsage?.BeginOnboardingVisit(again);
    }

    // What was laid out is what the person saw: a screen passed over within one turn never gets here.
    private void OnOnboardingScreenLaidOut(object? sender, object e)
    {
        if (!_onboardingStateLoaded ||
            _onboardingPageView?.OnboardingView is not { Visibility: Visibility.Visible } ||
            _drawnStep is not { } step)
        {
            return;
        }

        if (_onboardingUatPinnedStep is not null)
        {
            _onboardingPinnedScreen = step;
        }
        else if (step != _onboardingPinnedScreen)
        {
            App.CurrentUsage?.RecordOnboardingScreen(step, _onboardingResumed);
        }
    }

    private void ReportOnboardingCompleted(OnboardingChoices choices) =>
        App.CurrentUsage?.RecordOnboardingCompleted(
            _onboarding.PracticeSucceeded,
            SpeechModels.For(choices.SpeechEngine).ModelId,
            choices.PolishChoice);
}
