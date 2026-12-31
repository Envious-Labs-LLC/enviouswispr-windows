using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Which words go to which voice. Ref: #836.</summary>
public sealed class SpeakerTurnAssemblerTests
{
    [Fact]
    public void TwoPeopleGetTwoLabelsOnTheRightParts()
    {
        var result = Assemble(
            "hello there how are you fine thank you",
            [Second(1, 0, 2_500), Second(2, 2_500, 4_500)],
            [0, 500, 1_000, 1_500, 2_000, 2_600, 3_100, 3_600]);

        Assert.Equal(SpeakerAssemblyOutcome.Labelled, result.Outcome);
        Assert.Equal([(1, "hello there how are you"), (2, "fine thank you")], Said(result));
        Assert.Equal((0L, 2_400L), (result.Turns[0].StartMs, result.Turns[0].EndMs));
    }

    [Fact]
    public void VoicesAreNumberedInTheOrderTheyAreHeardNotAsTheModelNumberedThem()
    {
        var result = Assemble(
            "one two three four five six",
            [Second(7, 0, 3_000), Second(3, 3_000, 6_000)],
            [0, 1_000, 2_000, 3_000, 4_000, 5_000]);

        Assert.Equal([1, 2], result.Turns.Select(turn => turn.Voice));
    }

    [Fact]
    public void AFewWordsInAPauseJoinTheNearerSide()
    {
        // "um" sits in the gap, far from both voices, nearer the second.
        var result = Assemble(
            "a b um c d",
            [Second(1, 0, 2_200), Second(2, 3_600, 6_000)],
            [0, 1_100, 2_900, 3_600, 4_700],
            wordMs: 400);

        Assert.Equal([(1, "a b"), (2, "um c d")], Said(result));
    }

    [Fact]
    public void ALongRunNobodyIsHeardInBetweenTwoPeopleIsMarkedBoth()
    {
        var result = Assemble(
            "a b c d e f g h i",
            [Second(1, 0, 2_000), Second(2, 12_000, 14_000)],
            [0, 1_000, 3_000, 4_000, 5_000, 6_000, 7_000, 12_000, 13_000]);

        Assert.Equal([(1, "a b"), (SpeakerTurn.Both, "c d e f g"), (2, "h i")], Said(result));
    }

    [Fact]
    public void ALongerRunInsideOnePersonsSpeechStaysWithThem()
    {
        var result = Assemble(
            "a b c d e f g h i j k",
            [Second(1, 0, 2_000), Second(1, 7_000, 9_000), Second(2, 9_000, 12_000)],
            [0, 1_000, 2_500, 3_300, 4_100, 4_900, 5_700, 7_000, 8_000, 9_000, 10_000]);

        Assert.Equal([(1, "a b c d e f g h i"), (2, "j k")], Said(result));
    }

    [Fact]
    public void AVoiceHeardForUnderTwoSecondsIsNotASpeaker()
    {
        var result = Assemble(
            "a b c d",
            [Second(1, 0, 4_000), Second(2, 4_000, 5_900)],
            [0, 1_000, 4_000, 5_000]);

        Assert.Equal(SpeakerAssemblyOutcome.OneVoice, result.Outcome);
        Assert.Empty(result.Turns);
    }

    [Fact]
    public void EveryCharacterIsInOneTurnEvenWhenAWordHasNoTime()
    {
        const string raw = "first lost words second";
        var timing = Sidecar(raw, [new(0, 5, 0, 900, TranscriptTimingProvenance.Word), new(17, 23, 3_000, 3_900, TranscriptTimingProvenance.Word)]);

        var result = SpeakerTurnAssembler.Assemble(raw, timing, [Second(1, 0, 2_500), Second(2, 2_500, 5_000)]);

        Assert.Equal([(1, "first lost words"), (2, "second")], Said(result));
    }

    [Fact]
    public void BlocksOfTimeWithoutWordTimesGiveNoLabels()
    {
        const string raw = "a whole piece with one time";
        var timing = Sidecar(raw, [new(0, raw.Length, 0, 8_000, TranscriptTimingProvenance.Segment)]);

        var result = SpeakerTurnAssembler.Assemble(raw, timing, [Second(1, 0, 4_000), Second(2, 4_000, 8_000)]);

        Assert.Equal(SpeakerAssemblyOutcome.NoWordTimes, result.Outcome);
    }

    [Theory]
    [InlineData(1, SpeakerAssemblyOutcome.OneVoice)]
    [InlineData(0, SpeakerAssemblyOutcome.NoVoices)]
    public void OneVoiceAndNoVoiceAreToldApartWithoutWordTimes(int voices, SpeakerAssemblyOutcome expected)
    {
        var heard = Enumerable.Range(1, voices).Select(voice => Second(voice, 0, 5_000)).ToArray();

        var result = SpeakerTurnAssembler.Assemble("words", timing: null, heard);

        Assert.Equal(expected, result.Outcome);
    }

    private static SpeakerSegment Second(int voice, long start, long end) => new(voice, start, end);

    private static SpeakerAssembly Assemble(string raw, SpeakerSegment[] heard, int[] starts, int wordMs = 400)
    {
        var spans = new List<TranscriptTimingSpan>();
        var cursor = 0;
        var words = raw.Split(' ');
        for (var index = 0; index < words.Length; index++)
        {
            spans.Add(new(cursor, cursor + words[index].Length, starts[index], starts[index] + wordMs, TranscriptTimingProvenance.Word));
            cursor += words[index].Length + 1;
        }

        return SpeakerTurnAssembler.Assemble(raw, Sidecar(raw, spans), heard);
    }

    private static TranscriptTimingSidecar Sidecar(string raw, IReadOnlyList<TranscriptTimingSpan> spans) =>
        new(TranscriptTimingSidecar.CurrentVersion, TranscriptTimingSidecar.ComputeTextSha256(raw), 60_000, spans);

    private static IEnumerable<(int Voice, string Text)> Said(SpeakerAssembly assembly) =>
        assembly.Turns.Select(turn => (turn.Voice, turn.Text));
}
