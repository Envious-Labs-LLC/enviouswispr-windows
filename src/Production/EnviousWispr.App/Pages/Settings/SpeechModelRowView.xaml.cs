using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Pages.Settings;

/// <summary>One speech model in the chooser: its radio mark, what it costs, and its download.</summary>
public sealed partial class SpeechModelRowView : UserControl
{
    public SpeechModelRowView() => InitializeComponent();

    /// <summary>Narrower than this, the three costs go under the name, which would otherwise break mid-word.</summary>
    internal const double CompactBelow = 460;

    /// <summary>The person picked this model.</summary>
    internal event Action<FinalAsrEngine>? Chosen;

    internal event Action<FinalAsrEngine>? DownloadRequested;

    internal event Action? CancelRequested;

    internal event Action<bool>? CompactChanged;

    internal FinalAsrEngine Engine { get; private set; }

    internal bool IsChosen => Choice.IsChecked == true;

    internal void Describe(FinalAsrEngine engine, string name, string glyph, string tagline, string languages)
    {
        Engine = engine;
        NameText.Text = name;
        Icon.Glyph = glyph;
        TaglineText.Text = tagline;
        LanguagesText.Text = languages;
        AutomationProperties.SetName(Progress, $"{name} speech model download");
        AutomationProperties.SetName(CancelButton, $"Cancel {name} download");
    }

    internal void Show(SpeechEngineCardPresentation card, string waitTime, Brush? selectedBackground, Brush? selectedBorder, Brush? border)
    {
        Choice.IsChecked = card.IsSelected;
        RowContainer.Background = card.IsSelected ? selectedBackground : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        RowContainer.BorderBrush = card.IsSelected ? selectedBorder : border;
        RowContainer.BorderThickness = new Thickness(card.IsSelected ? 2 : 1);
        WaitText.Text = waitTime;
        SizeText.Text = card.BundleSizeText;
        AutomationProperties.SetName(
            Choice,
            $"{card.Name}, {card.Tagline}, wait {waitTime}, {card.LanguagesText}, {card.BundleSizeText}, {card.StatusText}");

        // An installed, idle model needs no second line.
        var quiet = card.IsInstalled && !card.ShowProgress && !card.ShowCancelButton;
        DeliveryRow.Visibility = quiet ? Visibility.Collapsed : Visibility.Visible;
        CompactCostText.Text = $"Wait {waitTime} · {LanguagesText.Text} languages · {card.BundleSizeText}";

        // A detail that already opens with the status says it once.
        var status = card.StatusDetail is { Length: > 0 } detail
            ? detail.StartsWith(card.StatusText.TrimEnd('.', '…'), StringComparison.OrdinalIgnoreCase)
                ? detail
                : $"{card.StatusText}. {detail}"
            : card.StatusText;
        if (StatusText.Text != status)
        {
            StatusText.Text = status;
            FrameworkElementAutomationPeer.FromElement(StatusText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        Progress.Visibility = card.ShowProgress ? Visibility.Visible : Visibility.Collapsed;
        Progress.Value = card.DownloadPercent;
        DownloadButton.Content = card.DownloadButtonText;
        DownloadButton.IsEnabled = card.DownloadButtonEnabled;
        DownloadButton.Visibility = card.ShowDownloadButton ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(DownloadButton, $"Download {card.Name} speech model");
        CancelButton.Visibility = card.ShowCancelButton ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Row_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < CompactBelow;
        WaitColumn.Width = new GridLength(compact ? 0 : 72);
        LanguagesColumn.Width = new GridLength(compact ? 0 : 72);
        SizeColumn.Width = new GridLength(compact ? 0 : 64);
        var columns = compact ? Visibility.Collapsed : Visibility.Visible;
        WaitText.Visibility = LanguagesText.Visibility = SizeText.Visibility = columns;
        CompactCostText.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        CompactChanged?.Invoke(compact);
    }

    private void Choice_Checked(object sender, RoutedEventArgs e) => Chosen?.Invoke(Engine);

    private void RowContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var source = e.OriginalSource as DependencyObject; source is not null; source = VisualTreeHelper.GetParent(source))
        {
            if (source is Button or RadioButton)
            {
                return;
            }
        }

        Choice.IsChecked = true;
    }

    private void DownloadButton_Click(object sender, RoutedEventArgs e) => DownloadRequested?.Invoke(Engine);

    private void CancelButton_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
