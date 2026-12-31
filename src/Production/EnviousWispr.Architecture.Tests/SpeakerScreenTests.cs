using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a person reads, copies and exports for a recording of two voices. Ref: #836.</summary>
public sealed class SpeakerScreenTests
{
    private const string Heard = "hello there everyone\n\nhi how are you";

    private static readonly SpeakerTurn[] Turns =
    [
        new(1, 0, 20, 0, 2_000, "Hello there, everyone."),
        new(2, 22, 36, 65_000, 67_000, "Hi, how are you?"),
    ];

    private static SpeakerLabels Labels(Dictionary<int, string>? names = null) =>
        new(TranscriptTimingSidecar.ComputeTextSha256(Heard), Turns, names ?? []);

    [Fact]
    public void EachTurnReadsUnderItsSpeakerAndTime()
    {
        Assert.Equal(
            "Speaker 1 (0:00)\nHello there, everyone.\n\nSpeaker 2 (1:05)\nHi, how are you?",
            SpeakerTranscriptPresentation.Document(Labels(), Heard));
        Assert.Equal(
            "Speaker 1 (0:00)\nhello there everyone\n\nPriya (1:05)\nhi how are you",
            SpeakerTranscriptPresentation.Document(Labels(new() { [2] = "Priya" }), Heard, asHeard: true));
        Assert.Equal("Your transcript is ready \u00b7 2 speakers", SpeakerTranscriptPresentation.Heading("Your transcript is ready", Labels()));
        Assert.Equal("Transcript", SpeakerTranscriptPresentation.Heading(null, null));
        Assert.Equal("1:02:03", SpeakerTranscriptPresentation.Clock(3_723_000));
    }

    [Fact]
    public void WordsNobodyInParticularIsGivenReadAsBothAndTakeNoColour()
    {
        var labels = Labels() with { Turns = [Turns[0], Turns[1] with { Voice = SpeakerTurn.Both }] };

        var rows = SpeakerTranscriptPresentation.Rows(labels, Heard);

        Assert.Equal(("Speaker 1", (int?)0), (rows[0].Name, rows[0].Colour));
        Assert.Equal(("Both", (int?)null), (rows[1].Name, rows[1].Colour));
    }

    [Theory]
    [InlineData(-1, 36)]
    [InlineData(30, 22)]
    [InlineData(22, 37)]
    [InlineData(19, 36)]
    public void SavedPlacesThatDoNotFitTheWordsDropTheLabels(int start, int end)
    {
        var damaged = Labels() with { Turns = [Turns[0], Turns[1] with { Start = start, End = end }] };

        Assert.True(Labels().Describes(Heard, SpeakerLabels.Join(Turns)));
        Assert.False(damaged.Describes(Heard, SpeakerLabels.Join(Turns)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SubtitlesNameWhoIsSpeaking(bool cleaned)
    {
        var shown = SpeakerLabels.Join(Turns);
        var sidecar = TranscriptTimingSidecarBuilder.Build(
            Heard,
            [new TimedTranscriptPiece("hello there everyone", 0, 2_000), new TimedTranscriptPiece("hi how are you", 65_000, 67_000)],
            70_000);
        var labels = Labels(new() { [2] = "Priya" });

        var exported = SubtitleExporter.Export(
            Heard,
            cleaned ? shown : null,
            sidecar,
            cleaned ? SubtitleTextMode.Cleaned : SubtitleTextMode.Original,
            SubtitleFormat.Srt,
            speakers: SpeakerSubtitles.Segments(labels, cleaned));

        Assert.True(exported.Succeeded, exported.FailureReason?.ToString());
        var text = exported.Value!.Text.ReplaceLineEndings("\n");
        Assert.Contains(cleaned ? "Speaker 1: Hello there, everyone." : "Speaker 1: hello there everyone", text, StringComparison.Ordinal);
        Assert.Contains(cleaned ? "Priya: Hi, how are you?" : "Priya: hi how are you", text, StringComparison.Ordinal);
    }
}
