using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>"New line" said at the start or end of a take (#770): written, and only where a box takes it.</summary>
public sealed class EdgeLineBreakTests
{
    [Theory]
    [InlineData("thanks new line", "thanks\n")]
    [InlineData("thanks new line.", "thanks\n")]
    [InlineData("new line thanks", "\nthanks")]
    [InlineData("New paragraph. The next step is review.", "\n\nThe next step is review.")]
    [InlineData("New line, thanks.", "\nthanks.")]
    [InlineData("New line.", "\n")]
    public void ABreakSaidAtAnEndOfATakeIsWrittenWithNoStrayMark(string said, string written) =>
        Assert.Equal(written, InverseTextNormalizer.Normalize(said, spokenPunctuation: true));

    [Theory]
    [InlineData("\nthanks for that\n\n", "Thanks for that.", "\nThanks for that.\n\n")]
    [InlineData("thanks for that\n", "Thanks for that.\n", "Thanks for that.\n")]
    public void APolishedAnswerKeepsTheTakesEdgeBreaks(string sent, string answer, string expected) =>
        Assert.Equal(expected, PolishOutputGuard.Review(sent, answer, inferQuestionFromOpening: true).Text);

    [Theory]
    [InlineData("\nThanks", "\nThanks ")]
    [InlineData("thanks\n", " thanks\n")]
    public void NoSpaceFollowsABreakAndATakeThatOpensWithOneKeepsItsCapital(string take, string inserted)
    {
        var target = new TargetWindowId(1, 2, FocusedElementId: "box");
        var context = new CaretContext(target, "box", TextTargetKind.StandardEdit, "hello", "", "", true, true);

        var repair = CursorInsertionRepair.Apply(new ProcessedText(new DictationSessionId(Guid.NewGuid()), take), context, "en");

        Assert.Equal(inserted, repair.Insertion.Text);
    }

    [Fact]
    public void APeriodOnTheLineAboveABreakIsNotTakenForADoubledOne()
    {
        var target = new TargetWindowId(1, 2, FocusedElementId: "box");
        var context = new CaretContext(target, "box", TextTargetKind.StandardEdit, "", ".", "", true, true);

        var repair = CursorInsertionRepair.Apply(
            new ProcessedText(new DictationSessionId(Guid.NewGuid()), "Thanks.\n"), context, "en");

        Assert.Equal("Thanks.\n", repair.Insertion.Text);
    }

    [Theory]
    [InlineData("thanks\n", "WindowsForms10.RICHEDIT50W.app.0.1", "thanks\n\n")]
    [InlineData("\n", "RichEdit20W", "\n\n")]
    [InlineData("thanks\n", "RichEditD2DPT", "thanks\n")]
    [InlineData("thanks\n", "RichEdit20WPT", "thanks\n")]
    [InlineData("\nthanks ", "RICHEDIT50W", "\nthanks ")]
    public void ARichBoxThatDropsTheLastPastedBreakGetsOneMore(string text, string boxClass, string pasted) =>
        Assert.Equal(pasted, WindowsTextDeliveryPolicy.PasteText(text, boxClass));

    [Theory]
    // No text pattern. Only a box that was asked, showed nothing and is no edit box loses its breaks.
    [InlineData(true, null, false, TextEdges.None)]
    [InlineData(true, "", false, TextEdges.Both)]
    [InlineData(true, null, true, TextEdges.Both)]
    [InlineData(false, null, false, TextEdges.Both)]
    internal void ABoxThatShowsNoTextGetsNoEdgeBreak(bool asked, string? value, bool isControlEdit, TextEdges kept) =>
        Assert.Equal(kept, WindowsTextDeliveryPolicy.KeptWithoutText(TextEdges.Both, asked, value, isControlEdit));

    [Theory]
    // Where a break would run a line, move a cell, not show, or lose the take: neither end.
    [InlineData(TextTargetKind.Terminal, "WindowsTerminal", "TermControl", "", "XAML", null, TextEdges.None)]
    [InlineData(TextTargetKind.Unknown, "code", "xterm-helper-textarea", "Terminal 1", "Chrome", null, TextEdges.None)]
    [InlineData(TextTargetKind.Browser, "msedge", "", "Terminal input", "Chrome", null, TextEdges.None)]
    [InlineData(TextTargetKind.Unknown, "idea64", "", "", "Win32", null, TextEdges.None)]
    [InlineData(TextTargetKind.Unknown, "devenv", "", "", "WPF", null, TextEdges.None)]
    [InlineData(TextTargetKind.Office, "EXCEL.EXE", "", "", "Win32", null, TextEdges.None)]
    [InlineData(TextTargetKind.StandardEdit, "app", "Edit", "", "Win32", false, TextEdges.None)]
    [InlineData(TextTargetKind.StandardEdit, "app", "Edit", "", "Win32", null, TextEdges.None)]
    [InlineData(TextTargetKind.Office, "outlook", "RichEdit20WPT", "Subject", "Win32", false, TextEdges.None)]
    [InlineData(TextTargetKind.Unknown, "app", "RICHEDIT50W", "", "Win32", null, TextEdges.None)]
    // A box that does not say whether it takes lines: only the break at the start can lose the take.
    [InlineData(TextTargetKind.StandardEdit, "app", "TextBox", "", "WPF", null, TextEdges.End)]
    [InlineData(TextTargetKind.StandardEdit, "app", "TextBox", "", "XAML", null, TextEdges.End)]
    // Several lines: a classic box, a rich box, Notepad's, a web box, a chat, Word.
    [InlineData(TextTargetKind.StandardEdit, "app", "Edit", "", "Win32", true, TextEdges.Both)]
    [InlineData(TextTargetKind.Unknown, "app", "RICHEDIT50W", "", "Win32", true, TextEdges.Both)]
    [InlineData(TextTargetKind.Unknown, "notepad", "RichEditD2DPT", "", "Win32", true, TextEdges.Both)]
    [InlineData(TextTargetKind.Browser, "chrome", "", "", "Chrome", null, TextEdges.Both)]
    [InlineData(TextTargetKind.Chat, "slack", "ql-editor", "", "Chrome", null, TextEdges.Both)]
    [InlineData(TextTargetKind.Office, "winword", "_WwG", "", "Win32", null, TextEdges.Both)]
    internal void ABoxGetsTheEdgeBreaksItCanTake(
        TextTargetKind kind,
        string process,
        string boxClass,
        string boxName,
        string framework,
        bool? multiline,
        TextEdges kept)
    {
        var focus = new WindowsTextTargetAdapter.FocusedElementFacts(
            1, "box", true, false, true, true, IsControlEdit: true, boxClass, Name: boxName, FrameworkId: framework);

        Assert.Equal(kept, WindowsTextDeliveryPolicy.KeptEdgeBreaks(kind, process, focus, multiline));
    }

    [Theory]
    // A classic box by the system class it is built on, whatever a toolkit names it (#786).
    [InlineData(TextTargetKind.StandardEdit, "Edit", "Edit", true, LineBreakForm.CarriageReturnLineFeed)]
    [InlineData(TextTargetKind.Unknown, "TMemo", "Edit", true, LineBreakForm.CarriageReturnLineFeed)]
    [InlineData(TextTargetKind.Unknown, "TEdit", "Edit", false, LineBreakForm.Space)]
    [InlineData(TextTargetKind.Unknown, "RICHEDIT50W", "RICHEDIT50W", false, LineBreakForm.Space)]
    [InlineData(TextTargetKind.Unknown, "RICHEDIT50W", "RICHEDIT50W", true, LineBreakForm.AsWritten)]
    // A style that was not read is never taken for one line, or for several.
    [InlineData(TextTargetKind.StandardEdit, "Edit", "Edit", null, LineBreakForm.AsWritten)]
    [InlineData(TextTargetKind.Unknown, "RICHEDIT50W", "RICHEDIT50W", null, LineBreakForm.AsWritten)]
    // No edit window at all, and a terminal whatever its box.
    [InlineData(TextTargetKind.StandardEdit, "TextBox", null, true, LineBreakForm.AsWritten)]
    [InlineData(TextTargetKind.Browser, "", "Chrome_RenderWidgetHostHWND", false, LineBreakForm.AsWritten)]
    [InlineData(TextTargetKind.Terminal, "Edit", "Edit", false, LineBreakForm.AsWritten)]
    [InlineData(TextTargetKind.Game, "Edit", "Edit", true, LineBreakForm.AsWritten)]
    [InlineData(TextTargetKind.Unknown, "xterm-helper-textarea", "Edit", true, LineBreakForm.AsWritten)]
    internal void ABoxIsToldHowItTakesABreak(
        TextTargetKind kind, string boxClass, string? systemClass, bool? multiline, LineBreakForm form)
    {
        var focus = new WindowsTextTargetAdapter.FocusedElementFacts(
            1, "box", true, false, true, true, IsControlEdit: true, boxClass);

        Assert.Equal(form, WindowsTextDeliveryPolicy.BreakForm(kind, focus, multiline, systemClass));
    }

    [Theory]
    // Carriage return and line feed for every kind of break, never two for one.
    [InlineData(LineBreakForm.CarriageReturnLineFeed, "a\nb\rc\r\nd\n\ne", "a\r\nb\r\nc\r\nd\r\n\r\ne")]
    // One line: one space for a run of breaks, none before a mark that closes, one before a word that opens with a dot.
    [InlineData(LineBreakForm.Space, "one \n\n two ", "one two ")]
    [InlineData(LineBreakForm.Space, "one,\r\ntwo\n.", "one, two.")]
    [InlineData(LineBreakForm.Space, "see\n.env now", "see .env now")]
    [InlineData(LineBreakForm.AsWritten, "one\rtwo\n", "one\rtwo\n")]
    public void TheBreaksAreWrittenInTheFormAsked(LineBreakForm form, string take, string written) =>
        Assert.Equal(written, LineBreakForms.Apply(take, form));
}
