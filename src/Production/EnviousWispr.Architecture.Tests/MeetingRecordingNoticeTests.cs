using System.Xml.Linq;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingRecordingNoticeTests
{
    [Fact]
    public void TheMacWordingIsTheLastThingOnGeneralAndAsksForNothing()
    {
        var document = AppXamlSources.LoadMainWindowAndPagesDocument(FindRepositoryRoot());
        var notice = Assert.Single(document.Descendants(), e => NameOf(e) == "MeetingsRecordingNotice");
        var words = notice.Descendants()
            .Select(e => (string?)e.Attribute("Text") ?? (string?)e.Attribute("Content"))
            .OfType<string>()
            .Select(Words)
            .ToArray();

        Assert.Equal(
            [
                "Recording laws differ by place. In some places, everyone in a call or a room must agree before you record.",
                "You are responsible for telling people and getting their consent where the law requires it. Envious Labs is not responsible for recordings you make without consent.",
                "Check the laws that apply to you and to the people you record.",
            ],
            words);
        // Words only: nothing to tick or press, and nothing under them.
        Assert.DoesNotContain(notice.Descendants(), e => e.Name.LocalName is "CheckBox" or "Button");
        Assert.Equal("MeetingsPanelGeneral", NameOf(notice.Parent!));
        Assert.Same(notice, notice.Parent!.Elements().Last());
    }

    [Fact]
    public void AFileSavedBeforeTheBoxWentStillOpens()
    {
        // The settings file refuses names it does not know, so these two stay though nothing reads them.
        var names = typeof(MeetingPreferences).GetProperties().Select(property => property.Name);

        Assert.Contains("RecordingNoticeAccepted", names);
        Assert.Contains("ShowOnboardingIntro", names);
    }

    // The words on the page, without the mark that has them translated.
    private static string Words(string shown) =>
        shown.StartsWith("{l:T Text='", StringComparison.Ordinal) ? shown["{l:T Text='".Length..^2] : shown;

    private static string? NameOf(XElement element) =>
        element.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name")?.Value;

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
