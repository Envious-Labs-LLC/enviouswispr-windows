using System.Xml.Linq;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class MeetingRecordingNoticeTests
{
    [Fact]
    public void NothingRecordsUntilTheNoticeIsAccepted()
    {
        // The default is also what a missing or unreadable preference file gives.
        Assert.False(AppSettings.Default.Preferences.EffectiveMeetings.RecordingNoticeAccepted);
        Assert.NotNull(MeetingRecordingNotice.StartBlocker(MeetingPreferences.Default));
        Assert.Null(MeetingRecordingNotice.StartBlocker(MeetingPreferences.Default with { RecordingNoticeAccepted = true }));
    }

    [Theory]
    [InlineData(MeetingCallDetectionMode.Off, false, false)]
    [InlineData(MeetingCallDetectionMode.Ask, false, true)]
    [InlineData(MeetingCallDetectionMode.AutoStart, false, true)]
    [InlineData(MeetingCallDetectionMode.AutoStart, true, false)]
    public void BannerShowsOnlyWhileACallCouldComeBeforeTheNotice(
        MeetingCallDetectionMode mode, bool accepted, bool expected) =>
        Assert.Equal(expected, MeetingRecordingNotice.NeedsAttention(
            MeetingPreferences.Default with { CallDetectionMode = mode, RecordingNoticeAccepted = accepted }));

    [Theory]
    [InlineData(MeetingCallDetectionMode.Off, false, MeetingCallDetectionMode.Ask)]
    [InlineData(MeetingCallDetectionMode.Ask, false, MeetingCallDetectionMode.Ask)]
    [InlineData(MeetingCallDetectionMode.AutoStart, false, MeetingCallDetectionMode.AutoStart)]
    [InlineData(MeetingCallDetectionMode.Off, true, MeetingCallDetectionMode.Off)] // Switched off after accepting.
    public void AcceptingTheNoticeStartsAskingUnlessAModeWasChosen(
        MeetingCallDetectionMode mode, bool accepted, MeetingCallDetectionMode expected)
    {
        var saved = MeetingRecordingNotice.Accept(
            MeetingPreferences.Default with { CallDetectionMode = mode, RecordingNoticeAccepted = accepted });

        Assert.Equal((true, expected), (saved.RecordingNoticeAccepted, saved.CallDetectionMode));
        // Somebody who never accepts the notice is not watched.
        Assert.Equal(MeetingCallDetectionMode.Off, MeetingPreferences.Default.CallDetectionMode);
    }

    [Fact]
    public void AcceptanceNeverTravelsInAProfile()
    {
        var accepted = WithAcceptance(AppSettings.Default, true);
        var fresh = AppSettings.Default;

        Assert.False(accepted.ToPortableProfile().Preferences.EffectiveMeetings.RecordingNoticeAccepted);

        var carried = accepted.ToPortableProfile() with { Preferences = accepted.Preferences };
        Assert.False(fresh.Apply(carried).Preferences.EffectiveMeetings.RecordingNoticeAccepted);
        Assert.True(accepted.Apply(fresh.ToPortableProfile()).Preferences.EffectiveMeetings.RecordingNoticeAccepted);
    }

    [Fact]
    public void PageShowsTheMacWordingBeforeTheBox()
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
                "Got it. I'll get consent where the law needs it.",
                "Record a meeting",
            ],
            words);
    }

    private static AppSettings WithAcceptance(AppSettings settings, bool accepted) => settings with
    {
        Preferences = settings.Preferences with
        {
            Meetings = settings.Preferences.EffectiveMeetings with { RecordingNoticeAccepted = accepted },
        },
    };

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
