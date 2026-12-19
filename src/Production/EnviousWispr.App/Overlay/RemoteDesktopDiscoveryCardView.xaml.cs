using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App.Overlay;

/// <summary>Load-on-demand floating discovery card explaining copy-first remote desktop paste behavior.</summary>
public sealed partial class RemoteDesktopDiscoveryCardView : UserControl
{
    private bool _detached;

    public RemoteDesktopDiscoveryCardView()
    {
        InitializeComponent();
    }

    public event Action? OpenSettingsClicked;

    public event Action? DontShowAgainClicked;

    public void Configure(
        string title,
        string subtitle,
        string openSettingsLabel,
        string openSettingsSpokenLabel,
        string dontShowAgainLabel,
        string dontShowAgainSpokenLabel)
    {
        RemoteDesktopCardTitle.Text = title;
        RemoteDesktopCardSubtitle.Text = subtitle;
        RemoteDesktopOpenSettingsButton.Content = openSettingsLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            RemoteDesktopOpenSettingsButton,
            openSettingsSpokenLabel);
        RemoteDesktopDontShowAgainButton.Content = dontShowAgainLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            RemoteDesktopDontShowAgainButton,
            dontShowAgainSpokenLabel);
    }

    public double MeasureDesiredHeight(double cardWidth)
    {
        RemoteDesktopCardPanel.InvalidateMeasure();
        RemoteDesktopCardPanel.Measure(new Windows.Foundation.Size(cardWidth, double.PositiveInfinity));
        return RemoteDesktopCardPanel.DesiredSize.Height > 0
            ? RemoteDesktopCardPanel.DesiredSize.Height
            : 210;
    }

    public void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;
        RemoteDesktopOpenSettingsButton.Click -= OpenSettingsButton_Click;
        RemoteDesktopDontShowAgainButton.Click -= DontShowAgainButton_Click;
        OpenSettingsClicked = null;
        DontShowAgainClicked = null;
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsClicked?.Invoke();

    private void DontShowAgainButton_Click(object sender, RoutedEventArgs e) => DontShowAgainClicked?.Invoke();
}
