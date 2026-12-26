using EnviousWispr.ASR;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Where pieces of text are joined: between pieces of a take, inside the clean-up, and at the cursor. Ref: #657.</summary>
public sealed class TextSeamTests
{
    private static readonly DictationSessionId SessionId = new(Guid.Parse("00000000-0000-0000-0000-000000000657"));

    [Theory]
    [InlineData("send this to", "Sarah tomorrow.", "send this to Sarah tomorrow.")]
    [InlineData("Ich sehe jeden Tag das", "Haus am See.", "Ich sehe jeden Tag das Haus am See.")]
    [InlineData("今日は天気がいい。", "散歩に行きます。", "今日は天気がいい。散歩に行きます。")]
    [InlineData("วันนี้อากาศดี", "ไปเดินเล่น", "วันนี้อากาศดีไปเดินเล่น")]
    [InlineData("오늘은 날씨가 좋아서", "산책을 갑니다.", "오늘은 날씨가 좋아서 산책을 갑니다.")]
    [InlineData("Wczoraj wieczorem poszliśmy razem z dziećmi do", "Sklepu po świeży chleb.", "Wczoraj wieczorem poszliśmy razem z dziećmi do sklepu po świeży chleb.")]
    public void PiecesOfATakeJoinWithTheirCapitalsAndSpacing(string first, string second, string joined)
    {
        var pieces = new StreamingTranscriptAccumulator();
        pieces.Append(first, PieceSeamCasing.For(null));
        pieces.Append(second, PieceSeamCasing.For(null));
        Assert.Equal(joined, pieces.ToString());
    }

    [Theory]
    [InlineData("I talked to ", "Mark about the budget.", "Mark about the budget. ")]
    [InlineData("I want to ", "Bill the client today.", "bill the client today. ")]
    [InlineData("- ", "Send the report to Sarah.", "Send the report to Sarah. ")]
    [InlineData("Ask @", "Maria today.", "Maria today. ")]
    [InlineData("Filed as #", "Urgent for Monday.", "Urgent for Monday. ")]
    public void WordsAtTheCursorKeepTheirCapital(string left, string said, string inserted)
    {
        SeamCasingOracleRuntime.Shared.WarmLanguage("en");
        var context = new CaretContext(
            new TargetWindowId(42, 7, "1.2.3"), "1.2.3", TextTargetKind.StandardEdit, left, Selection: string.Empty,
            Right: string.Empty, LeftReachedDocumentStart: true, RightReachedDocumentEnd: true);

        var result = CursorInsertionRepair.Apply(new ProcessedText(SessionId, said), context, "en");

        Assert.Equal(inserted, result.Insertion.Text);
    }

    [Theory]
    [InlineData("Hello there. New line. World is big.", "Hello there.\nWorld is big.")]
    [InlineData("Thanks for the update. New paragraph. The next step is review.", "Thanks for the update.\n\nThe next step is review.")]
    public void ASpokenBreakTakesTheEnginesOwnMarkWithIt(string said, string expected) =>
        Assert.Equal(expected, InverseTextNormalizer.Normalize(said, spokenPunctuation: true));

    [Theory]
    [InlineData("I don't know, uh. Let me check.", "I don't know. Let me check.")]
    [InlineData("Are you coming, um?", "Are you coming?")]
    [InlineData("We are done um. Next item.", "We are done. Next item.")]
    [InlineData("Um, so I think we should go.", "So I think we should go.")]
    [InlineData("Yes. Um, so we go.", "Yes. So we go.")]
    [InlineData("Um. Uh.", "")]
    [InlineData("Um. Uh. We go.", "We go.")]
    public void AHesitationDoesNotTakeTheSentenceEndWithIt(string said, string expected) =>
        Assert.Equal(expected, FillerWordRemover.Remove(said, "en"));

    [Theory]
    [InlineData("The meeting is at 9 a.m. on Tuesday.")]
    [InlineData("He lives in the U.S. and works in Canada.")]
    [InlineData("Bring snacks, drinks, etc. to the party.")]
    [InlineData("Wait... what?")]
    [InlineData("It is done. iPhone sales are up.")]
    [InlineData("Open the .env file.")]
    [InlineData("We use .NET for that.")]
    [InlineData("It is .5 inches.")]
    public void CleanUpLeavesTheseSentencesAsTheyAre(string said) =>
        Assert.Equal(said, InverseTextNormalizer.Normalize(said, spokenPunctuation: false));

    [Theory]
    [InlineData(" We use .NET for that .", "We use .NET for that.")]
    [InlineData(" Use the .Json extension .", "Use the .Json extension.")]
    public void ParakeetKeepsTheSpaceBeforeALeadingDot(string raw, string expected) =>
        Assert.Equal(expected, ParakeetTranscriptionEngine.NormalizeDecodedTokenText(raw));
}
