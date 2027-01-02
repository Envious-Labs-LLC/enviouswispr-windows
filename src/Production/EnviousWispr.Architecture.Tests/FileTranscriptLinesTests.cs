using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.Architecture.Tests;

public sealed class FileTranscriptLinesTests
{
    private const string Heard = "um yes yes yes okay the roadmap review is on friday and yes yes yes";

    [Fact]
    public void APolishedParagraphIsTimedOnlyByWordsTheOriginalSaysOnce()
    {
        const string Shown = "Yes, yes, yes.\n\nThe roadmap review is on Friday.\n\nYes, yes, yes.";

        var lines = FileTranscriptLines.Build(Heard, Shown, Timing(Heard), null, TranscribeFileTextView.Cleaned);

        // "the" is the sixth word heard, one a second.
        Assert.Equal([null, 5000L, null], lines.Select(line => line.StartMs));
        Assert.Equal(1, FileTranscriptLines.LineAt(lines, TimeSpan.FromSeconds(60)));
        Assert.Equal(-1, FileTranscriptLines.LineAt(lines, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ParagraphTimesNeverGoBackwards()
    {
        const string Shown = "On Friday and yes.\n\nThe roadmap review is.";

        var lines = FileTranscriptLines.Build(Heard, Shown, Timing(Heard), null, TranscribeFileTextView.Cleaned);

        Assert.Equal([9000L, null], lines.Select(line => line.StartMs));
    }

    [Fact]
    public void OneVoiceIsCutAtTheFirstSentenceEndOnceItIsLongEnough()
    {
        var first = string.Join(' ', Enumerable.Repeat("word", FileTranscriptLines.ParagraphWords)) + " end.";
        var text = "Short. " + first + " Next one.";

        var lines = FileTranscriptLines.Build(text, text, Timing(text), null, TranscribeFileTextView.Cleaned);

        Assert.Equal(["Short. " + first, "Next one."], lines.Select(line => line.Text));
        Assert.Equal([0L, 42000L], lines.Select(line => line.StartMs));
    }

    [Fact]
    public void TheMarkedUpViewKeepsEveryEditInItsOwnParagraph()
    {
        const string Said = "um the plan is set so we ship";

        var lines = FileTranscriptLines.Build(
            Said, "The plan is set.\n\nWe ship.", null, null, TranscribeFileTextView.MarkedUp);

        Assert.Equal(["um "], Removed(lines[0]));
        Assert.Equal(["so "], Removed(lines[1]));
        Assert.Equal(
            ["um The plan is set.", "so We ship."],
            lines.Select(line => string.Concat(line.Edits!.Select(edit => edit.Text))));
    }

    [Theory]
    [InlineData("\u3002")]
    [InlineData("\uff01")]
    [InlineData("\uff1f")]
    public void TextWithoutSpacesIsCutAtAWideSentenceEndOnceItIsLongEnough(string mark)
    {
        var first = "\u77ED\u3044" + mark + new string('\u3042', 100) + mark + "\u300D";
        var text = first + "\u6B21" + mark;

        var lines = FileTranscriptLines.Build(text, text, null, null, TranscribeFileTextView.Cleaned);

        Assert.Equal([first, "\u6B21" + mark], lines.Select(line => line.Text));
    }

    [Fact]
    public void SpeakerTurnsKeepTheirNamesColoursAndTimes()
    {
        const string Said = "hello there\n\nhi";
        var labels = new SpeakerLabels(
            TranscriptTimingSidecar.ComputeTextSha256(Said),
            [new(1, 0, 11, 0, 900, "Hello there."), new(2, 13, 15, 1000, 1500, "Hi.")],
            new Dictionary<int, string> { [2] = "Sam" });

        var lines = FileTranscriptLines.Build(
            Said, "Hello there.\n\nHi.", null, labels, TranscribeFileTextView.Original);

        Assert.Equal(
            [
                new FileTranscriptLine(1, "Speaker 1", 0, 0, 900, "hello there"),
                new FileTranscriptLine(2, "Sam", 1, 1000, 1500, "hi"),
            ],
            lines);
    }

    private static string[] Removed(FileTranscriptLine line) =>
        [.. line.Edits!.Where(edit => edit.Kind == MarkedUpRunKind.Removed).Select(edit => edit.Text)];

    // One span a word, one second each.
    private static TranscriptTimingSidecar Timing(string text)
    {
        var spans = new List<TranscriptTimingSpan>();
        var at = 0;
        foreach (var word in text.Split(' '))
        {
            var second = spans.Count * 1000;
            spans.Add(new(at, at + word.Length, second, second + 900, TranscriptTimingProvenance.Word));
            at += word.Length + 1;
        }

        return new(TranscriptTimingSidecar.CurrentVersion, TranscriptTimingSidecar.ComputeTextSha256(text), null, spans);
    }
}
