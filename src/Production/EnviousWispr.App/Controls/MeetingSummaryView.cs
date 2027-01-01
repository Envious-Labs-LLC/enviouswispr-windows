using EnviousWispr.Presentation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace EnviousWispr.App.Controls;

/// <summary>
/// A meeting summary shown with headings, bullets and bold (#611). Each heading is its own line, so a screen reader
/// announces it as one; the lines under it are one text, so a selection runs across them.
/// </summary>
public sealed class MeetingSummaryView : StackPanel
{
    private const string Bullet = "\u2022\u2002";
    private const string TickedSign = "\u2611\u2002";
    private const string UntickedSign = "\u2610\u2002";
    // Both signs from one font: from the text font the ticked one comes out as a coloured emoji.
    private const string SignFont = "Segoe UI Symbol";
    private const double BoxSize = 32;
    private readonly Dictionary<int, CheckBox> _boxes = [];
    private string _shown = string.Empty;

    /// <summary>
    /// The person ticked or unticked the action item on a line. Set before the first summary is shown: with nobody
    /// listening the marks are shown as signs and take no clicks (#911).
    /// </summary>
    public event Action<int, bool>? ActionItemTicked;

    /// <summary>The summary drawn here, which is the one a tick is about.</summary>
    public string ShownSummary => _shown;

    /// <summary>The summary as a tick saved it. The boxes already show it, so focus, selection and scroll stay.</summary>
    public void Accept(string saved) => _shown = saved;

    /// <summary>Puts a box back after a tick that was not saved, which is not a tick of the person's.</summary>
    public void SetBox(int line, bool ticked)
    {
        if (_boxes.TryGetValue(line, out var box))
        {
            box.Tag = ticked;
            box.IsChecked = ticked;
        }
    }

    public void Show(string? summary)
    {
        summary ??= string.Empty;
        if (string.Equals(summary, _shown, StringComparison.Ordinal))
        {
            // The page reloads on a rename or a new transcript: the text, the scroll position and a selection stay.
            return;
        }

        _shown = summary;
        Children.Clear();
        _boxes.Clear();

        var markup = MeetingSummaryMarkup.Read(summary);
        FlowDirection = markup.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var bulletWidth = MeasureMark(Bullet);
        foreach (var section in markup.Sections)
        {
            var block = new StackPanel { Spacing = Token("BrandSpacingXs") };
            if (section.Heading is { } heading)
            {
                block.Children.Add(Heading(heading, markup.IsRightToLeft));
            }

            AddLines(block, section.Lines, bulletWidth, markup.IsRightToLeft);

            Children.Add(block);
        }
    }

    private static TextBlock Heading(string written, bool rightToLeft)
    {
        var capitals = MeetingSummaryMarkup.ShowsInCapitals(written);
        var heading = new TextBlock
        {
            Style = (Style)Application.Current.Resources["BrandSubsectionEyebrowStyle"],
            Text = capitals ? written.ToUpperInvariant() : written,
            IsTextSelectionEnabled = true,
        };
        if (!capitals)
        {
            // The wide letter spacing belongs to capitals, and it pulls joined scripts apart.
            heading.CharacterSpacing = 0;
        }

        if (rightToLeft)
        {
            heading.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        }

        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        AutomationProperties.SetName(heading, written);
        return heading;
    }

    // Lines that are no action item stay one text, so a selection runs across them; each item is a row of its own.
    private void AddLines(StackPanel block, IReadOnlyList<MeetingSummaryLine> lines, double bulletWidth, bool rightToLeft)
    {
        var text = new List<MeetingSummaryLine>();
        foreach (var line in lines)
        {
            if (ActionItemTicked is null || line.Item is null)
            {
                text.Add(line);
                continue;
            }

            AddText();
            block.Children.Add(Row(line, line.Item.Value, rightToLeft));
        }

        AddText();

        void AddText()
        {
            if (text.Count > 0)
            {
                block.Children.Add(Body(text, bulletWidth, rightToLeft));
                text.Clear();
            }
        }
    }

    private Grid Row(MeetingSummaryLine line, MeetingActionItem item, bool rightToLeft)
    {
        var box = new CheckBox
        {
            IsChecked = item.IsDone,
            MinWidth = 0,
            Width = BoxSize,
            MinHeight = BoxSize,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(box, string.Concat(line.Runs.Select(run => run.Text)));
        // Not Click: a screen reader toggles the box without one. The tag is what was last asked for.
        box.Tag = item.IsDone;
        box.Checked += Changed;
        box.Unchecked += Changed;
        _boxes[item.Line] = box;

        var words = Body(new[] { line with { IsBullet = false, AfterGap = false, Item = null } }, 0, rightToLeft);
        // The first line of the words sits level with the box, at whatever text size Windows is set to.
        words.Margin = new Thickness(0, Math.Max(0, (BoxSize - MeasureBodyHeight()) / 2), 0, 0);
        Grid.SetColumn(words, 1);
        var row = new Grid
        {
            // Room for the keyboard's focus outline, which is drawn outside the box.
            ColumnSpacing = Token("BrandSpacingS"),
            Margin = new Thickness(line.Depth * BoxSize, line.AfterGap ? Token("BrandSpacingM") : 0, 0, 0),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(box);
        row.Children.Add(words);
        return row;

        void Changed(object sender, RoutedEventArgs e)
        {
            var ticked = box.IsChecked == true;
            if (ticked != (bool)box.Tag)
            {
                box.Tag = ticked;
                ActionItemTicked?.Invoke(item.Line, ticked);
            }
        }
    }

    private static RichTextBlock Body(IReadOnlyList<MeetingSummaryLine> lines, double bulletWidth, bool rightToLeft)
    {
        var body = new RichTextBlock
        {
            Style = (Style)Application.Current.Resources["BrandBodyRichTextStyle"],
            IsTextSelectionEnabled = true,
        };
        if (rightToLeft)
        {
            body.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        }

        var previousWasBullet = false;
        foreach (var line in lines)
        {
            var top = line.AfterGap ? Token("BrandSpacingM") : line.IsBullet && previousWasBullet ? 2 : 0;
            var mark = line.Item is not { } item ? Bullet : item.IsDone ? TickedSign : UntickedSign;
            var markFont = line.Item is null ? null : new FontFamily(SignFont);
            var width = markFont is null ? bulletWidth : MeasureMark(mark, markFont);
            var paragraph = new Paragraph
            {
                // A wrapped bullet line starts under its words, not under the mark.
                Margin = new Thickness(line.IsBullet ? width * (line.Depth + 1) : 0, top, 0, 0),
                TextIndent = line.IsBullet ? -width : 0,
            };
            if (line.IsBullet)
            {
                var sign = new Run { Text = mark };
                if (markFont is not null)
                {
                    sign.FontFamily = markFont;
                }

                paragraph.Inlines.Add(sign);
            }

            foreach (var run in line.Runs)
            {
                var inline = new Run { Text = run.Text };
                if (run.IsBold)
                {
                    inline.FontWeight = FontWeights.Bold;
                }

                paragraph.Inlines.Add(inline);
            }

            body.Blocks.Add(paragraph);
            previousWasBullet = line.IsBullet;
        }

        return body;
    }

    /// <summary>Measured, so the hanging indent follows the text size the person chose in Windows.</summary>
    private static double MeasureMark(string mark, FontFamily? font = null) =>
        Probe(mark + "x", font).Width - Probe("x", font).Width;

    private static double MeasureBodyHeight() => Probe("x").Height;

    private static Windows.Foundation.Size Probe(string text, FontFamily? font = null)
    {
        var probe = new TextBlock { Style = (Style)Application.Current.Resources["BrandBodyStyle"], Text = text };
        if (font is not null)
        {
            probe.FontFamily = font;
        }

        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize;
    }

    private static double Token(string key) => (double)Application.Current.Resources[key];
}
