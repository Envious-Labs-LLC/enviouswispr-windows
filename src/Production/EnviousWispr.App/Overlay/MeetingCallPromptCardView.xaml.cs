using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Overlay;

/// <summary>Load-on-demand floating card for EnviousMeet call start prompts and end-of-call countdowns.</summary>
public sealed partial class MeetingCallPromptCardView : UserControl
{
    private bool _detached;

    public MeetingCallPromptCardView()
    {
        InitializeComponent();
    }

    public event Action? PrimaryClicked;

    public event Action? SecondaryClicked;

    public void Configure(
        string title,
        string subtitle,
        string primaryLabel,
        string primarySpokenLabel,
        string secondaryLabel,
        string secondarySpokenLabel)
    {
        MeetingCallCardTitle.Text = title;
        MeetingCallCardSubtitle.Text = subtitle;
        MeetingCallCardSubtitle.Visibility = subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        MeetingCallPrimaryButton.Content = primaryLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            MeetingCallPrimaryButton,
            primarySpokenLabel);
        MeetingCallSecondaryButton.Content = secondaryLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            MeetingCallSecondaryButton,
            secondarySpokenLabel);
    }

    public double MeasureDesiredHeight(double cardWidth)
    {
        MeetingCallCardPanel.InvalidateMeasure();
        MeetingCallCardPanel.Measure(new Windows.Foundation.Size(cardWidth, double.PositiveInfinity));
        return MeetingCallCardPanel.DesiredSize.Height > 0
            ? MeetingCallCardPanel.DesiredSize.Height
            : 204;
    }

    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        MeetingCallPrimaryButton.Click -= PrimaryButton_Click;
        MeetingCallSecondaryButton.Click -= SecondaryButton_Click;
        PrimaryClicked = null;
        SecondaryClicked = null;
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e) => PrimaryClicked?.Invoke();

    private void SecondaryButton_Click(object sender, RoutedEventArgs e) => SecondaryClicked?.Invoke();
}
