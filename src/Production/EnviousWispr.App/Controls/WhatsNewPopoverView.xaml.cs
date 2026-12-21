using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Controls;

public sealed partial class WhatsNewPopoverView : UserControl
{
    public WhatsNewPopoverView(string? buildInfoText)
    {
        InitializeComponent();
        BuildInfoText.Text = buildInfoText ?? string.Empty;
        PopulateShowcase();
    }

    public event Action? CloseRequested;

    public event Action? OpenUpdatesRequested;

    private void PopulateShowcase()
    {
        var showcase = WhatsNewPresentation.BuildShowcase();
        ReleaseVersionText.Text = showcase.ReleaseVersionTitle;
        ReleaseChipText.Text = showcase.PlatformChipText;
        ReleaseSummaryText.Text = showcase.ReleaseSummaryText;

        var sectionTitleStyle = Application.Current.Resources["BrandRowLabelStyle"] as Style;
        var rowLabelStyle = Application.Current.Resources["BrandRowLabelStyle"] as Style;
        var helperStyle = Application.Current.Resources["BrandHelperStyle"] as Style;
        var spacingM = MainWindow.LayoutDouble("BrandSpacingM");
        var spacingS = MainWindow.LayoutDouble("BrandSpacingS");
        var spacingXs = MainWindow.LayoutDouble("BrandSpacingXs");
        var iconWidth = MainWindow.LayoutDouble("BrandRowIconColumnWidth");
        var iconInset = (Thickness)Application.Current.Resources["BrandRowIconInset"];
        var accentBrush = ThemeResourceLookup.Resolve<Brush>(this, "BrandAccentBrush");

        HighlightsStackPanel.Children.Clear();
        foreach (var section in showcase.Sections)
        {
            var sectionStack = new StackPanel { Spacing = spacingS };
            sectionStack.Children.Add(new TextBlock
            {
                Style = sectionTitleStyle,
                Foreground = accentBrush,
                Text = section.Heading,
                TextWrapping = TextWrapping.Wrap,
            });

            foreach (var item in section.Items)
            {
                var rowGrid = new Grid { ColumnSpacing = spacingM };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new FontIcon
                {
                    Width = iconWidth,
                    Margin = iconInset,
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = accentBrush,
                    Glyph = item.Glyph,
                };
                AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
                rowGrid.Children.Add(icon);

                var textStack = new StackPanel { Spacing = spacingXs };
                textStack.Children.Add(new TextBlock
                {
                    Style = rowLabelStyle,
                    Text = item.Title,
                    TextWrapping = TextWrapping.Wrap,
                });
                textStack.Children.Add(new TextBlock
                {
                    Style = helperStyle,
                    Text = item.Description,
                    TextWrapping = TextWrapping.Wrap,
                });
                Grid.SetColumn(textStack, 1);
                rowGrid.Children.Add(textStack);
                sectionStack.Children.Add(rowGrid);
            }

            HighlightsStackPanel.Children.Add(sectionStack);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke();

    private void OpenUpdatesButton_Click(object sender, RoutedEventArgs e) =>
        OpenUpdatesRequested?.Invoke();
}
