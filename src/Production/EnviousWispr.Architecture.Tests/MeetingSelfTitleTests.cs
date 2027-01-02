using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Services.Meetings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A suggested name saying the meeting was with its own user is not used.</summary>
public sealed class MeetingSelfTitleTests
{
    private const string User = "Guest Vera";

    [Theory]
    [InlineData("Call with Guest Vera", null)]
    [InlineData("call WITH guest vera.", null)]
    [InlineData("Telefonat mit Guest Vera", null)]
    [InlineData("Llamada con Guest Vera", null)]
    [InlineData("Appel avec Guest Vera", null)]
    [InlineData("Therapy with Guest Vera", null)]
    [InlineData("Guest Vera", null)]
    [InlineData("Launch sync with Guest Vera", "Launch sync")]
    [InlineData("Call with Priya and Guest Vera", "Call with Priya and Guest Vera")]
    [InlineData("Call with Guest Priya", "Call with Guest Priya")]
    [InlineData("Windows launch and contract", "Windows launch and contract")]
    public void TheUserIsNotWhoTheMeetingWasWith(string title, string? used) =>
        Assert.Equal(used, MeetingSelfTitle.TitleToUse(title, User, Record(speakers: null)));

    [Theory]
    // The first name alone is the user only while nobody else has it.
    [InlineData("Call with Sam", "Sam Lee", null, null, null)]
    [InlineData("Call with Sam", "Sam Lee", "Sam Ortiz", null, "Call with Sam")]
    [InlineData("Call with Guest", User, "Guest Priya", null, "Call with Guest")]
    [InlineData("Call with Sam Lee", "Sam Lee", null, "Sam Lee", "Call with Sam Lee")]
    // A name typed for the user's own lines counts as the user's.
    [InlineData("Call with Vee", null, null, null, null)]
    public void AnotherPersonOfTheSameNameKeepsTheTitle(
        string title, string? userName, string? speaker, string? caller, string? used)
    {
        var speakers = new Dictionary<int, string> { [MeetingSpeakerLabel.You] = "Vee" };
        if (speaker is not null)
        {
            speakers[1] = speaker;
        }

        var record = Record(speakers) with
        {
            CallParties = caller is null ? null : [new MeetingCallParty(caller, null)],
        };

        Assert.Equal(used, MeetingSelfTitle.TitleToUse(title, userName, record));
    }

    [Theory]
    [InlineData(PolishProvider.Ollama)]
    [InlineData(PolishProvider.EgM)]
    public async Task TheSummaryIsSavedWithoutANameThatIsTheUsersOwn(PolishProvider kind)
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            using var store = new MeetingStore(directory);
            var record = Record(speakers: null);
            await store.SaveRecordAsync(record);
            (string? Title, string? Line)? applied = null;
            var answer = new Answer("Title: Call with Guest Vera\nSubtitle: The release is set.\n\n## Overview\nRelease.");
            var service = new MeetingSummaryService(
                store,
                () => new MeetingPreferences(kind, "model", SummaryUserName: User),
                _ => kind == PolishProvider.EgM ? new EgMAnswer(answer) : answer,
                (_, title, line, _, _) =>
                {
                    applied = (title, line);
                    return Task.CompletedTask;
                });

            var outcome = await service.GenerateSummaryAsync(record.Id);

            Assert.True(outcome.Succeeded);
            Assert.Equal((null, "The release is set."), applied);
            Assert.Equal("## Overview\nRelease.", await store.LoadSummaryAsync(record.Id));
        });
    }

    private static MeetingRecord Record(Dictionary<int, string>? speakers) => new(
        MeetingRecord.CurrentFormatVersion,
        Guid.NewGuid(),
        Guid.NewGuid(),
        "Microsoft Teams call",
        DateTimeOffset.UtcNow.AddMinutes(-10),
        DateTimeOffset.UtcNow,
        MeetingLifecycleState.Ready,
        FinalAsrEngine.Parakeet,
        MeetingTrackStatus.Captured,
        MeetingTrackStatus.Captured,
        [],
        [],
        [],
        "You: We release on Friday.\nCall audio: Agreed.",
        SpeakerNames: speakers);

    private sealed class Answer(string content) : IPromptCompletionProvider
    {
        public string ProviderId => "answer";

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PromptCompletionResult(PromptCompletionStatus.Succeeded, content));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EgMAnswer(Answer answer) : IEgMSummaryProvider
    {
        public string ProviderId => answer.ProviderId;

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("EG-M is asked through SummarizeAsync.");

        public Task<PromptCompletionResult> SummarizeAsync(
            EgMSummaryRequest request,
            IPromptCompletionProvider? callTransport,
            CancellationToken cancellationToken = default) =>
            answer.CompletePromptAsync(string.Empty, string.Empty, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
