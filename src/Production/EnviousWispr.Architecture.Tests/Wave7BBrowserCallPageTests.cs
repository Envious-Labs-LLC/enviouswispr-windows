using EnviousWispr.Core.Meetings;
using EnviousWispr.Services.Meetings;
using Window = (string Program, string Title, EnviousWispr.Core.Meetings.CallSelfMuteState Button);

namespace EnviousWispr.Architecture.Tests;

// Part of the mute-following class so these run one at a time with the tests that set the override variable.
public sealed partial class Wave7BEnviousMeetMuteAndClarityTests
{
    // The button names are the ones each service's page gave on a live call.
    [Theory]
    [InlineData("Google Meet", CallSelfMuteState.Muted, "Leave call", "Turn on microphone (ctrl + d)")]
    [InlineData("Google Meet", CallSelfMuteState.Unmuted, "Leave call", "Turn off microphone", "Mute Sam's microphone")]
    [InlineData("Google Meet", CallSelfMuteState.Unknown, "Join now", "Turn off microphone")] // Not joined yet.
    [InlineData("Google Meet", CallSelfMuteState.Unknown, "Turn on microphone")] // No call to leave.
    [InlineData("Google Meet", CallSelfMuteState.Unknown, "Leave call", "Unmute")] // Not the page's own words.
    [InlineData("Zoom", CallSelfMuteState.Muted, "End", "unmute my microphone")] // The host has "End".
    [InlineData("Zoom", CallSelfMuteState.Unmuted, "Leave", "mute my microphone")]
    [InlineData("Zoom", CallSelfMuteState.Unknown, "Leave", "mute my microphone", "unmute my microphone")]
    [InlineData("Slack", CallSelfMuteState.Muted, "Leave Huddle", "Unmute microphone")]
    [InlineData("Slack", CallSelfMuteState.Unmuted, "Leave Huddle", "Mute microphone")]
    [InlineData("Slack", CallSelfMuteState.Unknown, "End", "Mute microphone")]
    public void ABrowserCallPageIsReadByItsOwnWords(string app, CallSelfMuteState expected, params string[] buttons) =>
        Assert.Equal(expected, WindowsCallMuteReader.EvaluateBrowserPage(app, buttons));

    [Fact]
    public async Task ASlackHuddleInABrowserIsReadAloneAndStopsAnotherCallBeingTrusted()
    {
        var slack = new DetectedCallSignal("Slack", "chrome", IsBrowser: true, ProcessId: 100);
        var meet = slack with { AppName = "Google Meet" };
        Window huddle = ("chrome", "general - Acme - Slack - Google Chrome", CallSelfMuteState.Muted);
        Window chat = ("chrome", "random - Acme - Slack - Google Chrome", CallSelfMuteState.Unknown);
        Window meeting = ("chrome", "Meet - abc-defg-hij", CallSelfMuteState.Muted);

        Assert.Equal(CallSelfMuteState.Muted, await ReadMuteAsync(slack, ["chrome"], huddle, chat));
        Assert.Equal(CallSelfMuteState.Muted, await ReadMuteAsync(meet, ["chrome"], meeting, chat));
        Assert.Equal(CallSelfMuteState.Unknown, await ReadMuteAsync(meet, ["chrome"], meeting, huddle));
    }

    [Fact]
    public async Task ASlackHuddlePageIsSearchedBesideThePollAndAskedAgain()
    {
        var clock = new ManualClock();
        var shown = true;
        var page = new SlackHuddlePage(_ => shown, clock);

        Assert.Null(page.Shows(1, "a"));
        await page.Searching(1);
        Assert.True(page.Shows(1, "a"));
        shown = false;
        foreach (var expected in new bool?[] { null, false }) // One miss is not yet a "no".
        {
            clock.Now += TimeSpan.FromSeconds(3);
            _ = page.Shows(1, "a");
            await page.Searching(1);
            Assert.Equal(expected, page.Shows(1, "a"));
        }
    }

    [Fact]
    public void ASlackHuddleInABrowserIsACallOnlyWhenItsPageShowsTheLeaveButton()
    {
        const string Huddle = "general - Acme - Slack - Google Chrome";
        var source = new WindowsVisibleWindowSource(
            enumerateWindows: () => [new(1, 200, "chrome", Huddle), new(2, 200, "chrome", "New Tab - Google Chrome")],
            extractUrl: (_, _, _) => "about:blank",
            showsSlackHuddle: (window, _) => window == 1);
        ActiveCaptureProcess[] onMicrophone = [new(200, "chrome")];

        var windows = source.GetVisibleWindows(onMicrophone, CancellationToken.None);

        Assert.Equal("Slack", CallAppCatalog.MatchActiveCall(onMicrophone, windows)?.AppName);
        Assert.Null(CallAppCatalog.ClassifyBrowserWindow(new OpenWindowInfo(200, "chrome", Huddle, "about:blank")));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
