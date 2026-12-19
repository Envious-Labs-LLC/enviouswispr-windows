using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand page for <see cref="WhatsNewPage"/>.</summary>
public sealed partial class WhatsNewPageView : UserControl
{
    private readonly List<FontIcon> _showcaseIcons = [];
    private long _visibilityCallbackToken;
    private bool _isDetached;

    public WhatsNewPageView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        PopulateShowcase();
        Visibility = WhatsNewPage.Visibility;
        _visibilityCallbackToken = WhatsNewPage.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (s, args) => Visibility = WhatsNewPage.Visibility);
        ActualThemeChanged += OnActualThemeChanged;
    }

    internal MainWindow Host { get; }

    internal void Detach()
    {
        if (_isDetached)
        {
            return;
        }

        _isDetached = true;
        ActualThemeChanged -= OnActualThemeChanged;
        if (_visibilityCallbackToken != 0)
        {
            WhatsNewPage.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }

        _showcaseIcons.Clear();
        WhatsNewShowcasePanel?.Children.Clear();
    }

    private void PopulateShowcase()
    {
        var showcase = WhatsNewPresentation.BuildShowcase();
        if (WhatsNewReleaseVersionText is not null)
        {
            WhatsNewReleaseVersionText.Text = showcase.ReleaseVersionTitle;
        }

        if (WhatsNewReleaseChipText is not null)
        {
            WhatsNewReleaseChipText.Text = showcase.PlatformChipText;
        }

        if (WhatsNewReleaseSummaryText is not null)
        {
            WhatsNewReleaseSummaryText.Text = showcase.ReleaseSummaryText;
        }

        if (WhatsNewShowcasePanel is null)
        {
            return;
        }

        WhatsNewShowcasePanel.Children.Clear();
        _showcaseIcons.Clear();

        var cardStyle = (Style)Application.Current.Resources["BrandSectionCardStyle"];
        var sectionTitleStyle = (Style)Application.Current.Resources["BrandRowTitleStyle"];
        var rowLabelStyle = (Style)Application.Current.Resources["BrandRowLabelStyle"];
        var helperStyle = (Style)Application.Current.Resources["BrandHelperStyle"];
        var spacingM = MainWindow.LayoutDouble("BrandSpacingM");
        var spacingXs = MainWindow.LayoutDouble("BrandSpacingXs");
        var iconWidth = MainWindow.LayoutDouble("BrandRowIconColumnWidth");
        var iconInset = (Thickness)Application.Current.Resources["BrandRowIconInset"];
        var accentBrush = ThemeResourceLookup.Resolve<Brush>(this, "BrandAccentBrush");

        foreach (var section in showcase.Sections)
        {
            var sectionStack = new StackPanel { Spacing = spacingM };
            var heading = new TextBlock
            {
                Style = sectionTitleStyle,
                Text = section.Heading,
                TextWrapping = TextWrapping.Wrap,
            };
            sectionStack.Children.Add(heading);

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
                AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                _showcaseIcons.Add(icon);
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

            var card = new Border
            {
                Padding = new Thickness(20),
                Style = cardStyle,
                Child = sectionStack,
            };
            AutomationProperties.SetName(card, section.Heading);
            WhatsNewShowcasePanel.Children.Add(card);
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isDetached)
        {
            return;
        }

        var accentBrush = ThemeResourceLookup.Resolve<Brush>(this, "BrandAccentBrush");
        foreach (var icon in _showcaseIcons)
        {
            icon.Foreground = accentBrush;
        }
    }

    private void WhatsNewOpenUpdatesButton_Click(object sender, RoutedEventArgs e) =>
        Host.OpenPage("settings-app", "updates-licenses");
}
