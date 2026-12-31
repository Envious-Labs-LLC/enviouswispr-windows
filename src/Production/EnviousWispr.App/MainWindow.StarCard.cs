using EnviousWispr.Core.Presentation;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

/// <summary>What the one-time GitHub star card asks of the window: the pill, its two answers and setup. Ref: #845.</summary>
public sealed partial class MainWindow
{
    public Action? StarCardStarChosen { get; set; }

    public Action? StarCardDeclined { get; set; }

    /// <summary>The star card takes the pill only when nothing is on it, and only if the showing can be saved.</summary>
    public bool TryShowStarCard(long words, Func<bool> spend)
    {
        if (_overlayWindow.IsActiveNonPreview || _overlayWindow.IsPreviewVisible || !spend())
        {
            return false;
        }

        _overlayWindow.ShowState(DictationStatus.StarCard(words));
        return true;
    }

    public bool IsStarCardUp => _overlayWindow.IsShowingStarCard;

    public bool CloseStarCard() => _overlayWindow.IsShowingStarCard && _overlayWindow.DismissNonPreviewCard();

    public bool OverlayAnimationsEnabled => _overlayWindow.AnimationsEnabled;

    /// <summary>Setup's pages are on screen, so a take is practice.</summary>
    public bool IsSetupOnScreen => OnboardingView is { Visibility: Visibility.Visible };
}
