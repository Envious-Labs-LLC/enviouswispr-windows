using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EnviousWispr.Presentation;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A meeting summary is shown with headings, bullets and bold, and no word of it is lost (#611).</summary>
public sealed class MeetingSummaryMarkupTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] SummaryViews = ["MeetingSummaryBody", "MeetingCompareCurrentBody", "MeetingCompareNewBody"];

    [Fact]
    public void TheShapeThePromptAsksForReadsAsHeadingsBulletsAndBoldOwners()
    {
        var markup = MeetingSummaryMarkup.Read(
            "## Overview\r\nThe team agreed to ship.\r\n\r\n## Key points\r\n- The installer is ready.\r\n\r\n## Decisions\r\n- Ship on Thursday.\r\n\r\n## Action items\r\n- **Anna:** write the note.\r\n");

        Assert.Equal(["Overview", "Key points", "Decisions", "Action items"], markup.Sections.Select(section => section.Heading));
        Assert.False(markup.IsRightToLeft);
        var overview = Assert.Single(markup.Sections[0].Lines);
        Assert.False(overview.IsBullet);
        Assert.False(overview.AfterGap);
        var owner = Assert.Single(markup.Sections[3].Lines);
        Assert.True(owner.IsBullet);
        Assert.Equal([new MeetingSummaryRun("Anna:", true), new MeetingSummaryRun(" write the note.", false)], owner.Runs);
    }

    [Fact]
    public void ASummaryWithNoMarkdownKeepsItsLinesAndItsGap()
    {
        var markup = MeetingSummaryMarkup.Read("The call was about the plan.\n\n\n\nNo decisions were made.\n");

        var section = Assert.Single(markup.Sections);
        Assert.Null(section.Heading);
        Assert.Equal(["The call was about the plan.", "No decisions were made."], section.Lines.Select(Text));
        Assert.Equal([false, true], section.Lines.Select(line => line.AfterGap));
        Assert.DoesNotContain(section.Lines, line => line.IsBullet);
    }

    [Fact]
    public void WhatIsNotAHeadingBulletOrBoldStaysAsTyped()
    {
        string[] typed =
        [
            "1. First numbered item", "| Owner | Task |", "|---|---|", "* * *", "- - -", "##", "#hashtag",
            "A line with an unmatched ** pair", "a ** b ** c", "Use `**kwargs**` here", "*italic* and [a link](https://example.com)", "```",
        ];

        var markup = MeetingSummaryMarkup.Read(string.Join('\n', typed));

        var section = Assert.Single(markup.Sections);
        Assert.Equal(typed, section.Lines.Select(Text));
        Assert.DoesNotContain(section.Lines, line => line.IsBullet || line.Runs.Any(run => run.IsBold));
    }

    [Theory]
    [InlineData("- item", true, 0, "item")]
    [InlineData("* item", true, 0, "item")]
    [InlineData("+ item", true, 0, "item")]
    [InlineData("  - item", true, 1, "item")]
    [InlineData("      - item", true, 1, "item")]
    [InlineData("-item", false, 0, "-item")]
    public void ABulletMarkIsTakenOnlyWhenASpaceFollowsIt(string typed, bool bullet, int depth, string shown)
    {
        var line = Assert.Single(Assert.Single(MeetingSummaryMarkup.Read(typed).Sections).Lines);

        Assert.Equal(bullet, line.IsBullet);
        Assert.Equal(depth, line.Depth);
        Assert.Equal(shown, Text(line));
    }

    [Theory]
    [InlineData("# Weekly sync", "Weekly sync")]
    [InlineData("###### Six signs", "Six signs")]
    [InlineData("## **Decisions**", "Decisions")]
    [InlineData("####### Seven signs", null)]
    public void OneToSixSignsAndASpaceMakeAHeading(string typed, string? heading)
    {
        var section = Assert.Single(MeetingSummaryMarkup.Read(typed).Sections);

        Assert.Equal(heading, section.Heading);
    }

    [Fact]
    public void AnOddAnswerLosesNoWord()
    {
        const string typed = "```\n# Weekly sync\n### Sub-heading\n1. First\n- **bold**, *italic*, `code`\n  - under it\n| Anna | Notes |\n**only bold**\n***both***\n```";

        var markup = MeetingSummaryMarkup.Read(typed);

        var shown = string.Join(' ', markup.Sections.SelectMany(section => section.Lines.Select(Text).Prepend(section.Heading)));
        Assert.All(Regex.Matches(typed, @"\w+").Select(match => match.Value), word => Assert.Contains(word, shown));
    }

    [Fact]
    public void CodeInsideTheSummaryStaysAsTyped()
    {
        var markup = MeetingSummaryMarkup.Read("## Key points\n```bash\n# restart the worker\n- **not** a bullet\n```\n- a bullet");

        var section = Assert.Single(markup.Sections);
        Assert.Equal(["```bash", "# restart the worker", "- **not** a bullet", "```", "a bullet"], section.Lines.Select(Text));
        Assert.Equal([false, false, false, false, true], section.Lines.Select(line => line.IsBullet));
    }

    [Theory]
    [InlineData("```markdown\n## Overview\n- done\n```")]
    [InlineData("```markdown\n## Overview\n- done")]
    public void AFenceAroundTheWholeAnswerDoesNotStopItBeingRead(string typed)
    {
        var markup = MeetingSummaryMarkup.Read(typed);

        Assert.Equal([null, "Overview"], markup.Sections.Select(section => section.Heading));
        Assert.True(markup.Sections[1].Lines[0].IsBullet);
    }

    [Fact]
    public void ALongSummaryKeepsEveryLine()
    {
        var typed = string.Join("\n\n", Enumerable.Range(1, 4).Select(section =>
            $"## Part {section}\n" + string.Join('\n', Enumerable.Range(1, 49).Select(line => $"- **Item {line}:** a made-up line."))));

        var markup = MeetingSummaryMarkup.Read(typed);

        Assert.Equal(4, markup.Sections.Count);
        Assert.All(markup.Sections, section => Assert.Equal(49, section.Lines.Count));
    }

    [Theory]
    [InlineData("## משימות\n- לכתוב את הערות הגרסה.", true)]
    [InlineData("## Overview\n- سنرسل الملاحظات يوم الأربعاء إلى الفريق بأكمله.", true)]
    [InlineData("## Overview\nThe word שלום came up once.", false)]
    public void TheWholeSummaryRunsRightToLeftWhenMostOfItsLettersDo(string typed, bool rightToLeft) =>
        Assert.Equal(rightToLeft, MeetingSummaryMarkup.Read(typed).IsRightToLeft);

    [Theory]
    [InlineData("Key points", true)]
    [InlineData("Action items (2)", true)]
    [InlineData("Maßnahmen", false)]
    [InlineData("Αποφάσεις", false)]
    [InlineData("İşler", false)]
    public void OnlyAHeadingWrittenInAToZIsShownInCapitals(string heading, bool capitals) =>
        Assert.Equal(capitals, MeetingSummaryMarkup.ShowsInCapitals(heading));

    [Fact]
    public void TheMeetingPageShowsAllThreeSummariesFormattedAndOffersACopy()
    {
        var page = XDocument.Load(Path.Combine(
            FindRepositoryRoot(), "src", "Production", "EnviousWispr.App", "Pages", "MeetingDetailView.xaml"));
        var named = page.Descendants()
            .Where(element => element.Attribute(XamlNamespace + "Name") is not null)
            .ToDictionary(element => (string)element.Attribute(XamlNamespace + "Name")!, StringComparer.Ordinal);

        Assert.All(SummaryViews, name => Assert.Equal("MeetingSummaryView", named[name].Name.LocalName));
        var copy = named["MeetingSummaryCopyButton"];
        Assert.Equal("{l:T Text='Copy summary'}", (string?)copy.Attribute("AutomationProperties.Name"));
        Assert.Equal("{StaticResource BrandQuietButtonStyle}", (string?)copy.Attribute("Style"));
        Assert.Equal("Collapsed", (string?)copy.Attribute("Visibility"));
        Assert.Contains(named["MeetingGenerateSummaryButton"], copy.ElementsAfterSelf());
    }

    private static string Text(MeetingSummaryLine line) => string.Concat(line.Runs.Select(run => run.Text));

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "EnviousWispr.Windows.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing EnviousWispr.Windows.slnx.");
    }
}
