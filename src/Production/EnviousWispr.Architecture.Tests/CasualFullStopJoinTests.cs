using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Casual mode leaves off a dictation's last full stop; the next dictation in the same place puts it back.
/// When these fail, the person sees two sentences run together, or a full stop where they never ended one.
/// Ref: macOS #5556.
/// </summary>
public sealed class CasualFullStopJoinTests
{
    private static readonly TargetWindowId Target = new(42, 7, "1.2.3");

    [Theory]
    [InlineData("", "I went home", "Then I slept", "en", '.', "I went home. Then I slept ")]
    [InlineData("Hi. ", "ok", "Then I slept", "en", '.', "Hi. ok. Then I slept ")]
    [InlineData("", "मैं घर गया", "फिर सो गया", "hi", '।', "मैं घर गया। फिर सो गया ")]
    [InlineData("", "今日は寒い", "明日は暑い", "ja", '。', "今日は寒い。明日は暑い")]
    // A mark that closes the sentence already does the full stop's work.
    [InlineData("", "I went home", "? Really", "en", '.', "I went home ? Really ")]
    public async Task TheNextTakeEndsTheOneBefore(
        string before, string first, string second, string language, char mark, string expected)
    {
        var box = new Box(before);
        var delivery = new ContextAwareTextDelivery(box);

        await delivery.DeliverAsync(Take(first, mark, language));
        await delivery.DeliverAsync(Take(second, mark, language));

        Assert.Equal(expected, box.Text);
    }

    [Fact]
    public async Task ThreeTakesInARowKeepOnlyTheLastOneOpen()
    {
        var box = new Box("");
        var delivery = new ContextAwareTextDelivery(box);

        await delivery.DeliverAsync(Take("One two", '.'));
        await delivery.DeliverAsync(Take("Three four", '.'));
        var last = await delivery.DeliverAsync(Take("Five six", '.'));

        Assert.Equal("One two. Three four. Five six ", box.Text);
        // What learning watches, and what a refused paste leaves to paste by hand, is this take alone.
        Assert.Equal("Five six ", last.DeliveredText);
        Assert.Equal("Five six ", box.LastCommit!.FallbackText.Text);
        Assert.True(box.LastCommit.ScreenShaped, "the full stop must not stay in clipboard history");
        // Enter pressed while it is on its way: Chrome shows the same text, and the Backspace would take the new line.
        var seen = box.LastCommit.ExpectedContext!;
        Assert.True(WindowsTextDeliveryPolicy.CaretUnchanged(seen, seen));
        Assert.False(WindowsTextDeliveryPolicy.CaretUnchanged(seen, seen with { CaretStartsLine = true }));
    }

    /// <summary>Slack drops the space at the end of a paste, so there is none to take back.</summary>
    [Fact]
    public async Task ABoxThatDropsTheSpaceStillGetsTheFullStop()
    {
        var box = new Box("");
        var delivery = new ContextAwareTextDelivery(box);
        await delivery.DeliverAsync(Take("One two", '.'));
        box.Text = "One two";

        await delivery.DeliverAsync(Take("Three", '.'));

        Assert.Equal("One two. Three ", box.Text);
    }

    [Theory]
    [InlineData("One two and ")] // typed on
    [InlineData("One two\n")] // a new line
    [InlineData("")] // sent
    [InlineData("Someone two ")] // a new draft that ends the same way
    [InlineData("One two? ")] // ended by hand
    public async Task AnythingTheUserDidInBetweenLeavesTheirTextAlone(string now)
    {
        var box = new Box("");
        var delivery = new ContextAwareTextDelivery(box);
        await delivery.DeliverAsync(Take("One two", '.'));
        box.Text = now;

        await delivery.DeliverAsync(Take("Three", '.'));

        Assert.StartsWith(now, box.Text, StringComparison.Ordinal);
        Assert.Equal(0, box.LastCommit!.ReplacedSpaces);
        Assert.DoesNotContain(". ", box.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text after")]
    [InlineData("another box")]
    [InlineData("no mark")]
    [InlineData("casual off")]
    [InlineData("snippet")]
    [InlineData("smart insertion off")]
    [InlineData("terminal")]
    [InlineData("new paragraph Chrome does not report")]
    public async Task NoFullStopWhereNoneIsOwed(string why)
    {
        var box = new Box("") { Kind = why == "terminal" ? TextTargetKind.Terminal : TextTargetKind.Browser };
        var delivery = new ContextAwareTextDelivery(box);
        await delivery.DeliverAsync(Take("One two", why == "no mark" ? null : '.'));
        box.CaretStartsLine = why == "new paragraph Chrome does not report";
        box.Right = why == "text after" ? "tail" : "";
        box.ElementId = why == "another box" ? "9.9" : box.ElementId;
        var next = Take("Three", '.');
        next = why switch
        {
            "casual off" => next with { Casual = null },
            "snippet" => next with { SnippetExpanded = true },
            "smart insertion off" => next with { Options = next.Options with { SmartInsertionEnabled = false } },
            _ => next,
        };

        await delivery.DeliverAsync(next);

        Assert.StartsWith("One two ", box.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('.', box.Text);
    }

    /// <summary>
    /// The polish is handed the words without their full stop and may answer without one, with one, or with a
    /// question. The first two owe a full stop; the question owes nothing.
    /// </summary>
    [Theory]
    [InlineData(null, "I went home", '.')]
    [InlineData("I went home", "I went home", '.')]
    [InlineData("I went home.", "I went home", '.')]
    [InlineData("I went home?", "I went home?", null)]
    public async Task TheFullStopLeftOffIsRememberedThroughThePolish(string? polish, string output, char? owed)
    {
        var pipeline = PatientPipeline.Create();
        var request = new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), "I went home.", "test", DetectedLanguage: "en"),
            [],
            new DeterministicTextOptions(
                WordCorrectionEnabled: false,
                FillerRemovalEnabled: false,
                EmojiFormatterEnabled: false,
                SpokenPunctuationEnabled: false,
                EnglishSpelling: EnglishSpelling.American,
                CasualModeEnabled: true));

        var result = await pipeline.ProcessAsync(request);
        if (polish is not null)
        {
            result = await pipeline.ApplyPolishedTextAsync(request, result, polish);
        }

        Assert.Equal(output, result.Output.Text);
        Assert.Equal(owed, result.LeftOffFullStop);
    }

    /// <summary>The space goes in the same send as the paste, and before Ctrl: Ctrl+Backspace would erase a word.</summary>
    [Fact]
    public void TheSpaceIsErasedBeforeCtrlGoesDown()
    {
        var sent = new List<(ushort Key, bool Up)[]>();

        var result = WindowsClipboardPaste.SendHoldAndReleaseChord(
            WindowsClipboardPaste.BuildCtrlVInputs(),
            TimeSpan.Zero,
            keys =>
            {
                sent.Add([.. keys.Select(key => (key.Union.Keyboard.VirtualKey, (key.Union.Keyboard.Flags & 2) != 0))]);
                return true;
            },
            static _ => { },
            WindowsClipboardPaste.BuildBackspaceInputs(1));

        Assert.True(result.Sent);
        Assert.Equal([(0x08, false), (0x08, true), (0x11, false), (0x56, false)], sent[0]);
        Assert.Equal([(0x56, true), (0x11, true)], sent[1]);
    }

    private static TextDeliveryRequest Take(string text, char? leftOff, string language = "en") => new(
        new ProcessedText(DictationSessionId.Create(), text),
        Target,
        language,
        TextDeliveryOptions.Default,
        SnippetExpanded: false,
        Casual: new CasualTake(leftOff));

    /// <summary>A text box with its caret at the end of <see cref="Text"/>: it erases, inserts and is read back.</summary>
    private sealed class Box(string text) : ITextTargetAdapter
    {
        public string Text { get; set; } = text;

        public string Right { get; set; } = "";

        public string ElementId { get; set; } = "1.2.3";

        public bool CaretStartsLine { get; set; }

        public TextTargetKind Kind { get; init; } = TextTargetKind.Browser;

        public TextCommitRequest? LastCommit { get; private set; }

        public Task<TargetContextResult> CaptureContextAsync(
            TargetWindowId target, TextDeliveryOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TargetContextResult(
                TargetContextStatus.Available,
                new CaretContext(
                    target, ElementId, Kind, Text, Selection: "", Right, LeftReachedDocumentStart: true, RightReachedDocumentEnd: true,
                    CaretStartsLine: CaretStartsLine)));

        public Task<TextCommitResult> CommitAsync(TextCommitRequest request, CancellationToken cancellationToken = default)
        {
            LastCommit = request;
            Assert.True(string.IsNullOrWhiteSpace(Text[^request.ReplacedSpaces..]), "only a space may be erased");
            Text = Text[..^request.ReplacedSpaces] + request.Text.Text;
            return Task.FromResult(new TextCommitResult(TextDeliveryRoute.ClipboardPaste, true, false, true));
        }

        public Task<TextCommitResult> CopyOnlyAsync(
            ProcessedText text, bool keepOutOfHistory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
