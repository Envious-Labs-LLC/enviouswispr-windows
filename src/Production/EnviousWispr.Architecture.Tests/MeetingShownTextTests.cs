using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.NoteApps;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline.Meetings;
using EnviousWispr.Pipeline.NoteApps;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

[Collection("AppLanguage")]
public sealed class MeetingShownTextTests
{
    private const string Said = "He wrote You: and Speaker 2: on the board.";

    private static MeetingRecord Meeting(IReadOnlyDictionary<int, string>? names = null) =>
        MeetingRecord.CreateNew(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, FinalAsrEngine.Parakeet) with
        {
            State = MeetingLifecycleState.Ready,
            Turns =
            [
                new(Guid.NewGuid(), MeetingTrackKind.Microphone, 1_000, 2_000, Said),
                new(Guid.NewGuid(), MeetingTrackKind.System, 3_000, 4_000, "Fine.", Voice: 1),
                new(Guid.NewGuid(), MeetingTrackKind.System, 5_000, 6_000, "Agreed.", Voice: 2),
            ],
            SpeakerNames = names,
        };

    private static void InGerman(Action check)
    {
        Loc.Use("de");
        try
        {
            check();
        }
        finally
        {
            Loc.Use("en");
        }
    }

    [Fact]
    public void EachLineIsHeadedFromItsOwnTurnAndTheWordsAreLeftAlone() => InGerman(() =>
    {
        var meeting = Meeting();
        var stored = MeetingTextUtilities.ComposePlainTranscript(meeting.Turns, meeting.SpeakerNames);

        var shown = MeetingTextUtilities.ShownTranscript(meeting, stored);

        Assert.Equal(
            $"[00:01] Du: {Said}{Environment.NewLine}[00:03] Sprecher 1: Fine.{Environment.NewLine}[00:05] Sprecher 2: Agreed.",
            shown);
        Assert.StartsWith("[00:01] You: ", stored, StringComparison.Ordinal);
    });

    [Fact]
    public void ATypedNameThatReadsLikeALabelStaysAsTyped() => InGerman(() =>
    {
        var meeting = Meeting(new Dictionary<int, string> { [MeetingSpeakerLabel.You] = "You", [1] = "Speaker 2" });

        var blocks = MeetingTextUtilities.ComposeTranscriptBlocks(meeting.Turns, meeting.SpeakerNames, shown: true);

        Assert.Equal(["You", "Speaker 2", "Sprecher 2"], blocks.Select(block => block.Speaker));
    });

    [Fact]
    public void WordsThatAreNotTheMeetingsLinesAreShownAsTheyAre() => InGerman(() =>
    {
        const string polishedAgain = "[00:01] You: He wrote on the board.";

        Assert.Equal(polishedAgain, MeetingTextUtilities.ShownTranscript(Meeting(), polishedAgain));
    });

    [Fact]
    public void AHistoryRowCutShortIsStillHeadedInTheAppsLanguage() => InGerman(() =>
    {
        var meeting = Meeting();
        var cut = MeetingTextUtilities.ComposePlainTranscript(meeting.Turns)[..40] + "...";

        Assert.StartsWith("[00:01] Du: ", MeetingTextUtilities.ShownTranscript(meeting, cut), StringComparison.Ordinal);
    });

    [Fact]
    public void TheSentenceStoredInPlaceOfATranscriptIsShownInTheAppsLanguage() => InGerman(() =>
    {
        var failed = Meeting() with { Turns = [], State = MeetingLifecycleState.Failed };
        string[] stored =
        [
            (failed with { AudioKept = false }).FailedTranscriptText,
            (failed with { FailureCode = "ModelPackUnavailable" }).FailedTranscriptText,
            (failed with { FailureCode = "InvalidData" }).FailedTranscriptText,
            (failed with { MicSegments = [new(1, "mic-1.wav", 0, 16_000)] }).FailedTranscriptText,
            MeetingCoordinator.BuildHistoryEntry(failed with { State = MeetingLifecycleState.Queued }).Text,
            MeetingCoordinator.BuildHistoryEntry(failed with { State = MeetingLifecycleState.Ready }).Text,
        ];

        Assert.Equal(6, stored.Distinct().Count());
        Assert.All(stored, sentence => Assert.NotEqual(sentence, MeetingShownText.Sentence(sentence)));
    });

    [Fact]
    public void TheStoredNoteAboutAnotherEngineIsShownInTheAppsLanguage() => InGerman(() =>
    {
        var missing = MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper, notInstalled: true);
        var unavailable = MeetingTranscriptEngineCatalog.BuildUnavailableFallbackNote(FinalAsrEngine.Parakeet, FinalAsrEngine.Whisper, notInstalled: false);
        var language = MeetingTranscriptEngineCatalog.BuildUnsupportedLanguageFallbackNote(FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet, "ja");

        Assert.EndsWith("nicht auf diesem PC installiert ist.", MeetingShownText.FallbackNote(missing), StringComparison.Ordinal);
        Assert.EndsWith("nicht verfügbar war.", MeetingShownText.FallbackNote(unavailable), StringComparison.Ordinal);
        Assert.Contains(" kein Japanisch versteht.", MeetingShownText.FallbackNote(language), StringComparison.Ordinal);
        Assert.Equal(
            MeetingShownText.FallbackNote(missing),
            MeetingFormatters.FormatTrackWarning(Meeting() with { SystemStatus = MeetingTrackStatus.Off, EngineFallbackNote = missing }));
    });

    [Fact]
    public void TheExportIsWrittenInTheAppsLanguage() => InGerman(() =>
    {
        var document = MeetingExportService.BuildMarkdownDocument(Meeting(), notes: "Mine.", summary: "Short.");

        Assert.StartsWith("# Unbenanntes Meeting", document, StringComparison.Ordinal);
        Assert.Contains("Datum: ", document, StringComparison.Ordinal);
        Assert.Contains("## KI-Zusammenfassung", document, StringComparison.Ordinal);
        Assert.Contains("## Notizen", document, StringComparison.Ordinal);
        Assert.Contains($"## Transkript{Environment.NewLine}{Environment.NewLine}[00:01] Du: {Said}", document, StringComparison.Ordinal);
    });

    [Fact]
    public void ASentNoteIsWrittenInTheAppsLanguageAndTheLanguageAloneDoesNotChangeIt()
    {
        var meeting = Meeting() with { CallParties = [new("Dana", null)], CreatedAtUtc = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero) };
        var parts = new NoteParts(Summary: false, OwnNotes: true, Transcript: true);
        var english = MeetingNoteSource.From(meeting, "Mine.", string.Empty, parts).Hash();

        InGerman(() =>
        {
            var source = MeetingNoteSource.From(meeting, "Mine.", string.Empty, parts);
            var note = source.Note()!;

            Assert.Equal(english, source.Hash());
            Assert.Equal("Unbenanntes Meeting", note.Title);
            Assert.Contains(note.Blocks, block => block.Text == "Meine Notizen");
            Assert.Contains(note.Blocks, block => block.Text == $"00:01 Du: {Said}");
            // Notion writes the same blocks; its date and people lines are its own.
            var notion = NotionNoteText.Text(note, Guid.Empty);
            // The day and month are German; their order is the Windows region's.
            Assert.StartsWith("Mittwoch", notion, StringComparison.Ordinal);
            Assert.Contains("Dezember", notion, StringComparison.Ordinal);
            Assert.Contains("\n\nPersonen: Dana\n\n## Meine Notizen\n\nMine.\n\n## Transkript", notion, StringComparison.Ordinal);
        });
    }
}
