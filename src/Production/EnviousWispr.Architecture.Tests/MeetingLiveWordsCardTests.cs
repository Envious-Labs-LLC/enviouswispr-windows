using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The live words on a meeting's own page: whose they are, when they show, and the running time.</summary>
public sealed class MeetingLiveWordsCardTests
{
    [Fact]
    public async Task TheWordsStayTheirMeetingsAfterStopUntilTheNextOneStarts()
    {
        await using var controller = new MeetingLiveWordsController(
            createEngine: () => null,
            isEnabled: () => true,
            isDictationActive: () => false,
            getBackgroundPreemptionToken: () => CancellationToken.None);
        var first = Guid.NewGuid();
        controller.BeginSession(first);
        controller.SeedTranscriptForUat(first, "[00:01] You: hello");

        await controller.StopSessionAsync();

        Assert.Equal(first, controller.TranscriptMeetingId);
        Assert.Equal("[00:01] You: hello", controller.CurrentTranscript);
        var next = Guid.NewGuid();
        controller.BeginSession(next);
        Assert.Equal(next, controller.TranscriptMeetingId);
        Assert.Empty(controller.CurrentTranscript);
    }

    [Theory]
    [InlineData(MeetingLifecycleState.Recording, "", true, true, MeetingLiveWordsShow.Live)]
    [InlineData(MeetingLifecycleState.Processing, "", true, true, MeetingLiveWordsShow.Superseded)]
    [InlineData(MeetingLifecycleState.Failed, "", true, true, MeetingLiveWordsShow.Superseded)]
    [InlineData(MeetingLifecycleState.Ready, "", true, true, MeetingLiveWordsShow.Hidden)]
    [InlineData(MeetingLifecycleState.Queued, "Saved words", true, true, MeetingLiveWordsShow.Hidden)]
    [InlineData(MeetingLifecycleState.Recording, "", false, true, MeetingLiveWordsShow.Hidden)]
    [InlineData(MeetingLifecycleState.Recording, "", true, false, MeetingLiveWordsShow.Hidden)]
    public void APageShowsOnlyItsOwnWordsUntilItsTranscriptReplacesThem(
        MeetingLifecycleState state, string transcript, bool sameMeeting, bool enabled, MeetingLiveWordsShow expected)
    {
        var record = Record(state, transcript);

        var shown = MeetingLiveWordsCard.For(record, sameMeeting ? record.Id : Guid.NewGuid(), enabled, "words");

        Assert.Equal(expected, shown);
    }

    [Fact]
    public void TheRunningTimeStandsWhereTheRecordHasNoLengthYet()
    {
        var record = Record(MeetingLifecycleState.Recording, string.Empty);

        var line = MeetingFormatters.FormatDetailMetadata(record, TimeSpan.FromSeconds(74));

        Assert.Contains("01:14", line, StringComparison.Ordinal);
    }

    private static MeetingRecord Record(MeetingLifecycleState state, string transcript) => new(
        MeetingRecord.CurrentFormatVersion, Guid.NewGuid(), Guid.NewGuid(), "Sync",
        DateTimeOffset.UnixEpoch, null, state, FinalAsrEngine.Parakeet,
        MeetingTrackStatus.Captured, MeetingTrackStatus.Captured, [], [], [], transcript);
}
