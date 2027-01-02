using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace EnviousWispr.App.Pages;

/// <summary>A large button in the page's footer.</summary>
/// <param name="Arrow">It moves the page on to the next step.</param>
internal sealed record TranscribeFilePageButton(string Text, Action Press, string? Glyph = null, bool Arrow = false, bool IsEnabled = true, bool Quiet = false);

/// <summary>
/// The Transcribe a File page (#924): the step bar, the step on screen and one footer. It holds no state of its own:
/// the window tells it which step to show and hears what was pressed.
/// </summary>
public sealed partial class TranscribeFilePageView : UserControl
{
    private const double NarrowBelow = 900;
    private const double ShortBelow = 520;

    // Under this the step cannot be used, so the whole page scrolls instead.
    private const double LowestStep = 240;

    private readonly Chip[] _chips;
    private TranscribeFileFooter? _footer;
    private TranscribeFilePageButton? _secondary;
    private TranscribeFilePageButton? _primary;
    private TranscribeFileStep _step = TranscribeFileStep.ChooseFile;

    public TranscribeFilePageView()
    {
        InitializeComponent();
        _chips =
        [
            NewChip(TranscribeFileStep.ChooseFile, Loc.T("Choose a file")),
            NewChip(TranscribeFileStep.SetUp, Loc.T("Set up")),
            NewChip(TranscribeFileStep.Working, Loc.T("Working")),
            NewChip(TranscribeFileStep.Done, Loc.T("Done")),
        ];
        // The code-painted circles do not follow a theme change by themselves.
        ActualThemeChanged += (_, _) => PaintChips();
    }

    /// <summary>A step in the bar was pressed. Only the steps a person may go to can be.</summary>
    internal event Action<TranscribeFileStep>? StepRequested;

    /// <summary>Files are dragged over the page and dropped on this.</summary>
    internal UIElement DropTarget => PageFrame;

    internal void Show(TranscribeFilePageState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var moved = _step != state.Step;
        var hadFocus = moved && IsFocusInside();
        _step = state.Step;
        StartStep.Visibility = Shown(_step == TranscribeFileStep.ChooseFile);
        SetupStep.Visibility = Shown(_step == TranscribeFileStep.SetUp);
        WorkingStep.Visibility = Shown(_step == TranscribeFileStep.Working);
        DoneStep.Visibility = Shown(_step == TranscribeFileStep.Done);
        Body.Visibility = Shown(_step != TranscribeFileStep.Done);
        foreach (var chip in _chips)
        {
            var canGo = state.CanGo(chip.Step);
            chip.IsOpen = canGo;
            chip.Button.IsHitTestVisible = canGo;
            chip.Button.IsTabStop = canGo;
        }

        PaintChips();
        FitChips();
        if (!moved)
        {
            return;
        }

        Body.ChangeView(null, 0, null, disableAnimation: true);
        if (hadFocus)
        {
            // The button that was pressed is gone with its step, and the keyboard would start over in the sidebar.
            DispatcherQueue.TryEnqueue(FocusStep);
        }
    }

    internal void ShowFooter(TranscribeFileFooter? footer, TranscribeFilePageButton? secondary = null, TranscribeFilePageButton? primary = null)
    {
        _footer = footer;
        _secondary = secondary;
        _primary = primary;
        Footer.Visibility = Shown(footer is not null);
        SecondaryButton.Visibility = Shown(secondary is not null);
        SecondaryText.Text = secondary?.Text ?? string.Empty;
        SecondaryIcon.Glyph = secondary?.Glyph ?? string.Empty;
        PrimaryButton.Visibility = Shown(primary is not null);
        PrimaryButton.IsEnabled = primary?.IsEnabled ?? false;
        PrimaryText.Text = primary?.Text ?? string.Empty;
        PrimaryIcon.Glyph = primary?.Glyph ?? string.Empty;
        if (primary is not null)
        {
            // Later, as for the steps: a press on this very button may have led here, and its template may not go then.
            DispatcherQueue.TryEnqueue(() => PrimaryButton.Style =
                (Style)Application.Current.Resources[_primary is { Quiet: true } ? "BrandQuietButtonStyle" : "BrandPrimaryButtonStyle"]);
        }

        PrimaryArrow.Visibility = Shown(primary is { Arrow: true, IsEnabled: true });
        PrivacyLead.Text = footer?.Lead ?? string.Empty;
        WarningLine.Visibility = Shown(footer?.Warning is not null);
        FitFooter();
        FitHeight();
    }

    internal void SetMotion(bool motion)
    {
        StartStep.SetMotion(motion);
        WorkingStep.SetMotion(motion);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private Chip NewChip(TranscribeFileStep step, string title)
    {
        var number = ((int)step).ToString(CultureInfo.CurrentCulture);
        var digit = new TextBlock
        {
            Text = number,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var check = new FontIcon { Glyph = "\uE73E", FontSize = 14, Visibility = Visibility.Collapsed };
        var face = new Grid();
        face.Children.Add(digit);
        face.Children.Add(check);
        var ring = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1.5), Child = face };
        var words = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(ring);
        line.Children.Add(words);
        AutomationProperties.SetAccessibilityView(ring, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(words, AccessibilityView.Raw);
        var button = new Button { Content = line, Style = (Style)Application.Current.Resources["BrandTopTabButtonStyle"] };
        AutomationProperties.SetName(button, $"{number} {title}");
        AutomationProperties.SetAutomationId(button, $"TranscribeFileStep{(int)step}");
        StepChips.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(button, StepChips.Children.Count);
        StepChips.Children.Add(button);
        var chip = new Chip(step, button, ring, digit, check, words);
        button.Click += (_, _) =>
        {
            if (chip.IsOpen)
            {
                StepRequested?.Invoke(step);
            }
        };
        return chip;
    }

    private void PaintChips()
    {
        var active = (Style)Application.Current.Resources["BrandTopTabActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["BrandTopTabButtonStyle"];
        foreach (var chip in _chips)
        {
            var current = chip.Step == _step;
            var done = chip.Step < _step;
            // The style is changed after the press that led here has ended: its template may not go inside its own click.
            var style = current ? active : normal;
            if (!ReferenceEquals(chip.Button.Style, style))
            {
                DispatcherQueue.TryEnqueue(() => MainWindow.ApplyChosenState(chip.Button, chip.Step == _step, active, normal));
            }

            var colour = Brush(current ? "BrandAccentBrush" : done || chip.IsOpen ? "BrandTextPrimaryBrush" : "BrandTextSecondaryBrush");
            chip.Digit.Visibility = Shown(!done);
            chip.Check.Visibility = Shown(done);
            chip.Ring.Background = done ? Brush("BrandAccentSolidBrush") : null;
            chip.Ring.BorderBrush = done ? Brush("BrandAccentSolidBrush") : colour;
            chip.Check.Foreground = Brush("BrandOnAccentBrush");
            chip.Digit.Foreground = chip.Words.Foreground = colour;
        }
    }

    private Microsoft.UI.Xaml.Media.Brush Brush(string key) =>
        ThemeResourceLookup.Resolve<Microsoft.UI.Xaml.Media.Brush>(this, key)!;

    // All four titles, or the current one alone: a cut title says less than none.
    private void FitChips()
    {
        var column = (StepChips.ActualWidth - 12) / _chips.Length;
        if (column <= 0)
        {
            return;
        }

        foreach (var chip in _chips)
        {
            chip.Words.Visibility = Visibility.Visible;
            chip.Words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        // The circle, its gap and the tab's own side room.
        var fit = _chips.All(chip => chip.Words.DesiredSize.Width + 22 + 8 + 32 <= column);
        foreach (var chip in _chips)
        {
            chip.Words.Visibility = Shown(fit || chip.Step == _step);
        }
    }

    private void FitFooter()
    {
        var width = Whole.ActualWidth;
        if (_footer is not { } footer || width <= 0)
        {
            return;
        }

        var narrow = width < NarrowBelow;
        var detail = narrow ? footer.NarrowDetail : footer.Detail;
        PrivacyDetail.Text = detail is null ? string.Empty : " " + detail;
        WarningText.Text = footer.Warning is null ? string.Empty : narrow ? Loc.T("Dictation is paused") : footer.Warning;
        SecondaryIcon.Visibility = Shown(!narrow && _secondary?.Glyph is not null);
        PrimaryIcon.Visibility = Shown(!narrow && _primary?.Glyph is not null);
        var isShort = Whole.ActualHeight < ShortBelow;
        Footer.MinHeight = isShort ? 52 : 64;
        Footer.Padding = isShort ? new Thickness(24, 6, 24, 6) : new Thickness(24, 10, 24, 10);

        var room = new Size(double.PositiveInfinity, double.PositiveInfinity);
        FooterButtons.Measure(room);
        PrivacyText.Measure(room);
        var words = PrivacyText.DesiredSize.Width + 36;
        var stacked = FooterButtons.DesiredSize.Width > 0 && words + FooterButtons.DesiredSize.Width + 16 > width - 48;
        Grid.SetColumnSpan(FooterWords, stacked ? 2 : 1);
        Grid.SetRow(FooterButtons, stacked ? 1 : 0);
        Grid.SetColumn(FooterButtons, stacked ? 0 : 1);
        Grid.SetColumnSpan(FooterButtons, stacked ? 2 : 1);
        // They were measured without a limit just now, so the panels around them measure them again with the real one.
        ((UIElement)PrivacyText.Parent).InvalidateMeasure();
        ((UIElement)FooterButtons.Parent).InvalidateMeasure();
    }

    private void Whole_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitChips();
        FitFooter();
        FitHeight();
    }

    private void Part_SizeChanged(object sender, SizeChangedEventArgs e) => FitHeight();

    private void FitHeight()
    {
        var footer = Footer.Visibility == Visibility.Visible ? Footer.ActualHeight : 0;
        var height = Math.Max(Whole.ActualHeight, StepBar.ActualHeight + footer + LowestStep);
        if (Math.Abs(PageFrame.Height - height) > 0.5 || double.IsNaN(PageFrame.Height))
        {
            PageFrame.Height = height;
        }
    }

    private void Secondary_Click(object sender, RoutedEventArgs e) => _secondary?.Press();

    private void Primary_Click(object sender, RoutedEventArgs e) => _primary?.Press();

    private bool IsFocusInside()
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused is not null && !ReferenceEquals(focused, this))
        {
            focused = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focused);
        }

        return focused is not null;
    }

    private void FocusStep()
    {
        FrameworkElement step = _step switch
        {
            TranscribeFileStep.SetUp => SetupStep,
            TranscribeFileStep.Working => WorkingStep,
            TranscribeFileStep.Done => DoneStep,
            _ => StartStep,
        };
        step.UpdateLayout();
        (FocusManager.FindFirstFocusableElement(step) as Control)?.Focus(FocusState.Programmatic);
    }

    private sealed class Chip(TranscribeFileStep step, Button button, Border ring, TextBlock digit, FontIcon check, TextBlock words)
    {
        public TranscribeFileStep Step { get; } = step;

        public Button Button { get; } = button;

        public Border Ring { get; } = ring;

        public TextBlock Digit { get; } = digit;

        public FontIcon Check { get; } = check;

        public TextBlock Words { get; } = words;

        public bool IsOpen { get; set; }
    }
}
