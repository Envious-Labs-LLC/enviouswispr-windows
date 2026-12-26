using EnviousWispr.Presentation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace EnviousWispr.App.Controls;

/// <summary>
/// A meeting summary shown with headings, bullets and bold (#611). Each heading is its own line, so a screen reader
/// announces it as one; the lines under it are one text, so a selection runs across them.
/// </summary>
public sealed class MeetingSummaryView : StackPanel
{
    private const string Bullet = "\u2022\u2002";
    private string _shown = string.Empty;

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

        var markup = MeetingSummaryMarkup.Read(summary);
        FlowDirection = markup.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var bulletWidth = MeasureBullet();
        foreach (var section in markup.Sections)
        {
            var block = new StackPanel { Spacing = Token("BrandSpacingXs") };
            if (section.Heading is { } heading)
            {
                block.Children.Add(Heading(heading, markup.IsRightToLeft));
            }

            if (section.Lines.Count > 0)
            {
                block.Children.Add(Body(section.Lines, bulletWidth, markup.IsRightToLeft));
            }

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
            var paragraph = new Paragraph
            {
                // A wrapped bullet line starts under its words, not under the mark.
                Margin = new Thickness(line.IsBullet ? bulletWidth * (line.Depth + 1) : 0, top, 0, 0),
                TextIndent = line.IsBullet ? -bulletWidth : 0,
            };
            if (line.IsBullet)
            {
                paragraph.Inlines.Add(new Run { Text = Bullet });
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
    private static double MeasureBullet() => MeasureBody(Bullet + "x") - MeasureBody("x");

    private static double MeasureBody(string text)
    {
        var probe = new TextBlock { Style = (Style)Application.Current.Resources["BrandBodyStyle"], Text = text };
        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static double Token(string key) => (double)Application.Current.Resources[key];
}
