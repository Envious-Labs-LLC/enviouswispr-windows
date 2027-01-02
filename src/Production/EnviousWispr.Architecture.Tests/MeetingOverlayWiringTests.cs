using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Meetings;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The recording overlay in the app: its saved setting, and the notes it shares with the meeting page.</summary>
public sealed class MeetingOverlayWiringTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("EnviousWispr.MeetingOverlay.").FullName;
    private readonly Guid _meeting = Guid.NewGuid();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // When this fails, a window appears during a call for somebody who never asked for one, or a moved one jumps back.
    [Fact]
    public async Task ItStartsAsMaxStealthAndTheChoiceAndPlaceSurviveARestart()
    {
        Assert.Equal(MeetingOverlayMode.MaxStealth, MeetingPreferences.Default.RecordingOverlayMode);
        Assert.Null(MeetingPreferences.Default.RecordingOverlayPlace);

        var store = new JsonSettingsStore(Path.Combine(_directory, "settings.json"));
        await store.SaveAsync(With(new(
            RecordingOverlayMode: MeetingOverlayMode.NotesOverlay, RecordingOverlayPlace: new(-40, 120))));

        var loaded = (await store.LoadAsync()).Settings.Preferences.EffectiveMeetings;
        Assert.Equal(MeetingOverlayMode.NotesOverlay, loaded.RecordingOverlayMode);
        Assert.Equal(new MeetingOverlayPlace(-40, 120), loaded.RecordingOverlayPlace);
        Assert.NotNull(AppSettingsValidator.Validate(
            With(new(RecordingOverlayMode: (MeetingOverlayMode)99)), AppErrorStage.SettingsSave));
    }

    // When this fails, settings written by a newer version are thrown away.
    [Theory]
    [InlineData("\"Hologram\"")]
    [InlineData("\"99\"")]
    [InlineData("7")]
    [InlineData("null")]
    [InlineData("{\"Kind\":[1]}")]
    public async Task AnUnknownModeIsMaxStealthAndKeepsTheOtherSettings(string stored)
    {
        var path = Path.Combine(_directory, "settings.json");
        await new JsonSettingsStore(path).SaveAsync(With(new(
            RecordOnlyMyVoice: true, RecordingOverlayMode: MeetingOverlayMode.FloatingPill)));
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\"FloatingPill\"", json, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, json.Replace("\"FloatingPill\"", stored, StringComparison.Ordinal));

        var loaded = (await new JsonSettingsStore(path).LoadAsync()).Settings.Preferences.EffectiveMeetings;

        Assert.Equal(MeetingOverlayMode.MaxStealth, loaded.RecordingOverlayMode);
        Assert.True(loaded.RecordOnlyMyVoice);
    }

    // When this fails, a profile from another PC puts the overlay where this PC has no display.
    [Fact]
    public void AProfileCarriesTheModeAndNeverThePlace()
    {
        var other = With(new(RecordingOverlayMode: MeetingOverlayMode.FloatingPill, RecordingOverlayPlace: new(5000, 10)));
        var profile = other.ToPortableProfile();
        Assert.Equal(MeetingOverlayMode.FloatingPill, profile.Preferences.EffectiveMeetings.RecordingOverlayMode);
        Assert.Null(profile.Preferences.EffectiveMeetings.RecordingOverlayPlace);

        var here = With(new(RecordingOverlayPlace: new(900, 300))).Apply(profile).Preferences.EffectiveMeetings;
        Assert.Equal(MeetingOverlayMode.FloatingPill, here.RecordingOverlayMode);
        Assert.Equal(new MeetingOverlayPlace(900, 300), here.RecordingOverlayPlace);
    }

    // When this fails, the last words typed before Stop are missing from the meeting's summary.
    [Fact]
    public async Task AStopSavesBothBoxesBeforeTheSummaryIsWritten()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        await SaveMeetingAsync(store, _meeting);
        var notes = Notes(store);
        using var page = await notes.OpenAsync(_meeting);
        using var card = await notes.OpenAsync(_meeting);
        var pageBox = Connect(page);
        var cardBox = Connect(card);

        // Neither box has reported its change yet, as in the moment after the last key.
        pageBox.Text = "from the page";
        cardBox.Text = "from the card";
        Assert.Equal(MeetingPageSave.Saved, await notes.FlushAsync(_meeting));

        var provider = new Provider();
        var summaries = new MeetingSummaryService(
            store, () => new MeetingPreferences(PolishProvider.OpenAI), _ => provider, (_, _, _, _, _) => Task.CompletedTask);
        await summaries.GenerateSummaryAsync(_meeting);
        var sent = string.Join('\n', provider.Sent);
        Assert.Contains("from the page", sent, StringComparison.Ordinal);
        Assert.Contains("from the card", sent, StringComparison.Ordinal);
        Assert.Equal(pageBox.Text, cardBox.Text);

        // The one writer of every summary, pressed for or not, does it in this order.
        var writer = AppSource("MainWindow.MeetingSummary.cs");
        InOrder(writer, "Task<MeetingAutoSummaryResult> WriteMeetingSummaryAsync(", "notes.FlushAsync(id)", ".GenerateSummaryAsync(id,");
    }

    // When this fails, notes typed right before the app closes or restarts for an update are lost.
    [Fact]
    public async Task AQuitSavesWhatEveryBoxHoldsAndWhatWasRefusedBefore()
    {
        using var store = new MeetingStore(Path.Combine(_directory, "Meetings"));
        var other = Guid.NewGuid();
        await SaveMeetingAsync(store, _meeting);
        await SaveMeetingAsync(store, other);
        var refuse = true;
        var notes = new MeetingNotesDraft(
            async id => await store.LoadNotesAsync(id),
            async (id, text) => !(refuse && id == other) && await store.SaveNotesAsync(id, text) > 0);

        var left = await notes.OpenAsync(other);
        Connect(left).Text = "refused before";
        left.Dispose(); // takes the box's words though it never reported them
        Assert.Equal(MeetingPageSave.Refused, await notes.FlushAsync(other));
        using var card = await notes.OpenAsync(_meeting);
        Connect(card).Text = "last words";
        refuse = false;

        Assert.True(await notes.FlushAllAsync());
        Assert.Equal("last words", await store.LoadNotesAsync(_meeting));
        Assert.Equal("refused before", await store.LoadNotesAsync(other));

        InOrder(
            AppSource("MainWindow.MeetingPage.cs"),
            "void StartMeetingPageExitSave()", "CloseMeetingOverlay?.Invoke()", "MeetingPageExitSave = ", "FlushAllAsync()");
    }

    // When this fails, a stop from the overlay that went wrong looks like a good one while the main window is closed.
    [Fact]
    public void AStopFromTheOverlayThatGoesWrongIsAlsoSaidInTheTray()
    {
        Assert.Contains("window.StopMeetingFromOverlayAsync(ShowTrayWarning)", AppSource("App.MeetingOverlay.cs"), StringComparison.Ordinal);
        Assert.Contains("ToggleMeetingRecordingFromUiAsync(warnOutside)", AppSource("MainWindow.MeetingPage.cs"), StringComparison.Ordinal);
        InOrder(
            AppSource("MainWindow.Meetings.cs"),
            "Task ToggleMeetingRecordingFromUiAsync(",
            "if (!stopResult.Succeeded)", "WarnAboutStop(",
            "if (stopResult.UsedMicOnlyFallback)", "WarnAboutStop(",
            "void WarnAboutStop(", "ShowMessage(", "warnOutside?.Invoke(title, message)");
    }

    private static AppSettings With(MeetingPreferences meetings) =>
        AppSettings.Default with { Preferences = AppSettings.Default.Preferences with { Meetings = meetings } };

    private static MeetingNotesDraft Notes(MeetingStore store) =>
        new(async id => await store.LoadNotesAsync(id), async (id, text) => await store.SaveNotesAsync(id, text) > 0);

    // As the page and the overlay connect their text box.
    private static Box Connect(MeetingNotesEditor editor)
    {
        var box = new Box { Text = editor.Take(null) };
        editor.BoxText = () => box.Text;
        editor.TextChanged += () => box.Text = editor.Take(box.Text);
        return box;
    }

    private static async Task SaveMeetingAsync(MeetingStore store, Guid id) =>
        await store.SaveRecordAsync(
            MeetingRecord.CreateNew(id, Guid.NewGuid(), DateTimeOffset.UtcNow, FinalAsrEngine.Parakeet) with
            {
                State = MeetingLifecycleState.Ready,
                TranscriptText = "We ship on Tuesday.",
            });

    private static void InOrder(string source, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var next = source.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(next >= 0, $"'{part}' is missing or comes too early.");
            at = next + part.Length;
        }
    }

    private static string AppSource(string file)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "EnviousWispr.Windows.slnx")))
        {
            folder = folder.Parent;
        }

        return File.ReadAllText(Path.Combine(folder!.FullName, "src", "Production", "EnviousWispr.App", file));
    }

    private sealed class Box
    {
        public string Text { get; set; } = string.Empty;
    }

    private sealed class Provider : IPromptCompletionProvider
    {
        public List<string> Sent { get; } = [];

        public string ProviderId => "fake";

        public Task<PromptCompletionResult> CompletePromptAsync(
            string systemPrompt, string userMessage, CancellationToken cancellationToken = default)
        {
            Sent.Add(userMessage);
            return Task.FromResult(new PromptCompletionResult(PromptCompletionStatus.Succeeded, "- done"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
