using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Screen;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class ContextAwareTextDeliveryTests
{
    private static readonly DictationSessionId SessionId = new(Guid.Parse(
        "557ec3af-65f9-4f87-894c-8a8204879a08"));
    private static readonly TargetWindowId Target = new(42, 7, "1.2.3");

    [Fact]
    public async Task AppliesRepairBeforeCommit()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "hello,", right: "again"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("world"));

        Assert.Equal(" world ", adapter.LastCommit?.Text.Text);
        Assert.Equal("world ", adapter.LastCommit?.FallbackText.Text);
        Assert.Equal(CursorRepairDisposition.ContextApplied, result.RepairDisposition);
        Assert.True(result.Delivered);
        Assert.Null(delivery.RecoveryText);
    }

    /// <summary>
    /// A break at an end of a take is committed only where the box takes one (#770). A terminal's box takes none,
    /// so "git status" is typed there and nothing runs.
    /// </summary>
    [Theory]
    [InlineData("git status\n", TextEdges.None, "git status ")]
    [InlineData("\nthanks", TextEdges.End, "thanks ")]
    [InlineData("thanks\n", TextEdges.End, "thanks\n")]
    [InlineData("\n", TextEdges.Both, "\n")]
    public async Task ABreakAtAnEndIsCommittedOnlyWhereTheBoxTakesIt(string take, TextEdges kept, string committed)
    {
        var context = AvailableContext(left: "", right: "");
        var adapter = new FakeTargetAdapter(context with { Context = context.Context! with { KeptEdgeBreaks = kept } });

        await new ContextAwareTextDelivery(adapter).DeliverAsync(Request(take));

        Assert.Equal(committed, adapter.LastCommit?.Text.Text);
        Assert.Equal(committed, adapter.LastCommit?.FallbackText.Text);
    }

    /// <summary>
    /// The written text takes the box's own form of a break, and is what learning watches; the clipboard copy of a
    /// refused take keeps the breaks as said (#786). A terminal gets exactly what it was given, a lone CR included.
    /// </summary>
    [Theory]
    [InlineData(LineBreakForm.CarriageReturnLineFeed, "one\ntwo", "one\r\ntwo ")]
    [InlineData(LineBreakForm.Space, "one,\ntwo", "one, two ")]
    [InlineData(LineBreakForm.AsWritten, "git status\rdir\nls", "git status\rdir\nls ")]
    public async Task ABreakIsWrittenTheWayTheBoxTakesIt(LineBreakForm form, string take, string written)
    {
        var context = AvailableContext(left: "", right: "");
        var adapter = new FakeTargetAdapter(context with { Context = context.Context! with { LineBreaks = form } });

        var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(Request(take) with { SnippetExpanded = true });

        Assert.Equal(written, adapter.LastCommit?.Text.Text);
        Assert.Equal(written, result.DeliveredText);
        Assert.Equal(take + " ", adapter.LastCommit?.FallbackText.Text);
    }

    /// <summary>"New line" alone, where no break goes: nothing is pasted and nothing replaces the clipboard.</summary>
    [Fact]
    public async Task ATakeThatIsOnlyABreakDoesNothingWhereTheBoxTakesNone()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "git status", right: ""));

        var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(Request("\n"));

        Assert.True(result.NothingToWrite);
        Assert.Null(adapter.LastCommit);
        Assert.Null(adapter.LastCopied);
    }

    /// <summary>A break-only take refused after the field was read ends quietly: no notice, nothing to recover.</summary>
    [Fact]
    public async Task ATakeThatIsOnlyABreakAndIsRefusedLateEndsQuietly()
    {
        var context = AvailableContext(left: "", right: "");
        var adapter = new FakeTargetAdapter(
            context with { Context = context.Context! with { KeptEdgeBreaks = TextEdges.Both } },
            new TextCommitResult(TextDeliveryRoute.None, false, false, false, TextDeliveryRefusalReason.TargetChanged));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("\n"));

        Assert.True(result.NothingToWrite);
        Assert.Null(delivery.RecoveryText);
    }

    /// <summary>
    /// A TAKE THAT EXPANDED A SNIPPET IS NOT REPAIRED: the words are committed as the fallback payload,
    /// with no seam space added before them and nothing re-cased, while the target is still read and
    /// handed to the commit, which routes on it. The twin above, with the same caret, is repaired.
    /// </summary>
    [Fact]
    public async Task ASnippetTakeSkipsTheCursorRepairButTheTargetIsStillRead()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "hello,", right: "again"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("Sam.Smith@Example.com") with { SnippetExpanded = true });

        Assert.Equal("Sam.Smith@Example.com ", adapter.LastCommit?.Text.Text);
        Assert.Equal("Sam.Smith@Example.com ", adapter.LastCommit?.FallbackText.Text);
        Assert.Equal(CursorRepairDisposition.FallbackPayload, result.RepairDisposition);
        Assert.Equal(1, adapter.Captures);
        Assert.NotNull(adapter.LastCommit?.ExpectedContext);
        Assert.Equal(TextTargetKind.StandardEdit, adapter.LastCommit?.TargetKind);
        Assert.True(result.Delivered);
    }

    /// <summary>
    /// What the screen changes goes into the box that was read: a file name is spelled as shown, an email gets its
    /// lines, and the clipboard copy of a refused take keeps the words as said (#810).
    /// </summary>
    [Fact]
    public async Task TheBoxThatWasReadGetsTheSpellingAndTheEmailLayout()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(Target, Target.FocusedElementId!, IsMailBody: true, [new ScreenItem(ScreenPart.Text, "SessionStore.swift")]);

        var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(
            Request("Hi Ana, please open session store dot swift.") with { Screen = take });

        Assert.Equal("Hi Ana,\n\nPlease open SessionStore.swift. ", adapter.LastCommit?.Text.Text);
        Assert.Equal("Hi Ana, please open session store dot swift. ", adapter.LastCommit?.FallbackText.Text);
        Assert.True(adapter.LastCommit?.ScreenShaped);
        Assert.True(result.ScreenSpellingApplied);
    }

    /// <summary>
    /// A name the window spells is written and offered to the Dictionary; the clipboard copy keeps the words as
    /// said (#810).
    /// </summary>
    [Fact]
    public async Task ANameOnScreenIsWrittenAndOfferedToTheDictionary()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(
            Target, Target.FocusedElementId!, IsMailBody: false, [new ScreenItem(ScreenPart.To, "Vincenzo Cipollina")]);
        var names = new ScreenNameStep(
            checker: null, () => ScreenSpellingTests.Sample, time: new Deterministic.ManualClock());

        var result = await new ContextAwareTextDelivery(adapter, screenNames: names).DeliverAsync(
            Request("Hi Kipolina, are you free?") with { Screen = take });

        Assert.Equal("Hi Cipollina, are you free? ", adapter.LastCommit?.Text.Text);
        Assert.Equal("Hi Kipolina, are you free? ", adapter.LastCommit?.FallbackText.Text);
        Assert.True(result.ScreenSpellingApplied);
        Assert.Equal(new ScreenNamePair("Kipolina", "Cipollina"), result.ScreenNameToLearn);
    }

    /// <summary>The name check reads the sentence as it was said; the name goes into the list line the polish made.</summary>
    [Fact]
    public async Task TheNameCheckReadsWhatWasSaidBeforeThePolish()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(
            Target, Target.FocusedElementId!, IsMailBody: false, [new ScreenItem(ScreenPart.Text, "Joaquin Keller")]);
        var check = new ApprovesAll();
        var names = new ScreenNameStep(check, () => ScreenSpellingTests.Sample, time: new Deterministic.ManualClock());

        await new ContextAwareTextDelivery(adapter, screenNames: names).DeliverAsync(
            Request("- Pay Joakim $1,800.") with { Screen = take, TextBeforePolish = "Second, pay Joakim $1,800." });

        Assert.Equal(["Second, pay Joakim $1,800."], check.Asked);
        Assert.Equal("- Pay Joaquin $1,800. ", adapter.LastCommit?.Text.Text);
    }

    /// <summary>A terminal shows code, so a code name in it is written; a mail program does not (#810).</summary>
    [Theory]
    [InlineData("WindowsTerminal", "Set the retryCount to five. ")]
    [InlineData("OUTLOOK", "Set the retry count to five. ")]
    public async Task ACodeNameOnScreenIsWrittenInAnAppThatShowsCode(string process, string written)
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var target = Target with { ProcessName = process };
        var take = new ScreenTake(target, target.FocusedElementId!, IsMailBody: false, [new ScreenItem(ScreenPart.Text, "let retryCount = 3")]);
        var names = new ScreenNameStep(
            checker: null, () => ScreenSpellingTests.Sample, codeChecker: new ApprovesAll(),
            time: new Deterministic.ManualClock());

        await new ContextAwareTextDelivery(adapter, screenNames: names).DeliverAsync(
            Request("Set the retry count to five.") with { Target = target, Screen = take });

        Assert.Equal(written, adapter.LastCommit?.Text.Text);
    }

    private sealed class ApprovesAll : ILearnedWordChecker
    {
        public string ArmName => "test";

        public bool ScoresAreComparable => true;

        public List<string> Asked { get; } = [];

        public Task<LearnedWordCheckResult?> DecideAsync(
            IReadOnlyList<LearnedWordCheckQuestion> questions,
            string? language,
            CancellationToken cancellationToken = default)
        {
            Asked.AddRange(questions.Select(question => question.ContextText));
            return Task.FromResult<LearnedWordCheckResult?>(new LearnedWordCheckResult(
                [.. questions.Select(question => new LearnedWordCheckDecision(question.Id, true, 0.99))]));
        }
    }

    /// <summary>Another box, another window, a snippet: what was read is used in none of them.</summary>
    [Theory]
    [InlineData("9.9.9", 42, false)]
    [InlineData("1.2.3", 43, false)]
    [InlineData("1.2.3", 42, true)]
    public async Task WhatWasReadIsUsedInNoOtherBoxAndNotOnASnippet(string box, int window, bool snippet)
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(Target with { Value = window }, box, IsMailBody: true, [new ScreenItem(ScreenPart.Text, "SessionStore.swift")]);

        var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(
            Request("Hi Ana, please open session store dot swift.") with { Screen = take, SnippetExpanded = snippet });

        Assert.Equal("Hi Ana, please open session store dot swift. ", adapter.LastCommit?.Text.Text);
        Assert.False(adapter.LastCommit?.ScreenShaped);
        Assert.False(result.ScreenSpellingApplied);
    }

    /// <summary>A word the person added stays as they wrote it, in any case; without it the file name is spelled.</summary>
    [Theory]
    [InlineData(null, "Open invoice_parser.go. ")]
    [InlineData("invoice pass", "Open invoice pass at.go. ")]
    public async Task ASavedWordIsNotReplacedByAFileNameOnScreen(string? saved, string written)
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(Target, Target.FocusedElementId!, IsMailBody: false, [new ScreenItem(ScreenPart.Text, "invoice_parser.go")]);

        await new ContextAwareTextDelivery(adapter).DeliverAsync(
            Request("Open invoice pass at.go.") with { Screen = take, SavedWords = saved is null ? null : [saved] });

        Assert.Equal(written, adapter.LastCommit?.Text.Text);
    }

    /// <summary>File names are read in English only, and a layout alone is not a new spelling to skip learning for.</summary>
    [Fact]
    public async Task ALayoutAloneIsNotASpellingFromTheScreen()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var take = new ScreenTake(Target, Target.FocusedElementId!, IsMailBody: true, [new ScreenItem(ScreenPart.Text, "SessionStore.swift")]);

        var result = await new ContextAwareTextDelivery(adapter).DeliverAsync(
            Request("Hi Ana, please send it today.") with { Screen = take });

        Assert.Equal("Hi Ana,\n\nPlease send it today. ", adapter.LastCommit?.Text.Text);
        Assert.True(adapter.LastCommit?.ScreenShaped);
        Assert.False(result.ScreenSpellingApplied);
    }

    [Fact]
    public async Task ProtectedFieldForcesClipboardOnlyWithoutReadingContext()
    {
        var adapter = new FakeTargetAdapter(new TargetContextResult(
            TargetContextStatus.Protected,
            RefusalReason: TextDeliveryRefusalReason.ProtectedField));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("secret"));

        Assert.Equal(
            TextDeliveryRefusalReason.ProtectedField,
            adapter.LastCommit?.ForcedRefusalReason);
        Assert.Equal(TextDeliveryRoute.ClipboardOnly, result.Route);
        Assert.True(result.ClipboardFallback);
        Assert.False(result.Delivered);
    }

    [Fact]
    public async Task ChangedTargetForcesClipboardOnly()
    {
        var adapter = new FakeTargetAdapter(new TargetContextResult(
            TargetContextStatus.TargetChanged,
            RefusalReason: TextDeliveryRefusalReason.TargetChanged));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("private text"));

        Assert.Equal(TextDeliveryRefusalReason.TargetChanged, result.RefusalReason);
        Assert.Equal(CursorRepairDisposition.FallbackPayload, result.RepairDisposition);
    }

    [Fact]
    public async Task InvalidFrozenTargetNeverCallsTheAdapter()
    {
        var adapter = new FakeTargetAdapter(AvailableContext(left: "", right: ""));
        var delivery = new ContextAwareTextDelivery(adapter);
        var request = new TextDeliveryRequest(
            new ProcessedText(SessionId, "hello"),
            default,
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false);

        var result = await delivery.DeliverAsync(request);

        Assert.Null(adapter.LastCommit);
        Assert.Equal(TextDeliveryRefusalReason.TargetUnavailable, result.RefusalReason);
        Assert.Equal("hello", delivery.RecoveryText?.Text);
    }

    [Fact]
    public async Task ClipboardFailureRetainsTheLastValidTextInMemory()
    {
        var adapter = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            commitResult: new TextCommitResult(
                TextDeliveryRoute.None,
                Delivered: false,
                ClipboardFallback: false,
                ClipboardRestored: false,
                TextDeliveryRefusalReason.ClipboardUnavailable));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("recover me"));

        Assert.False(result.Delivered);
        Assert.Equal("recover me", delivery.RecoveryText?.Text);
    }

    [Theory]
    [InlineData(true, true, false, "Pasted, but your clipboard could not be restored")]
    [InlineData(true, false, false, "Pasted safely")]
    [InlineData(true, false, true, "Pasted safely and restored your clipboard")]
    [InlineData(false, true, false, "Clipboard unavailable and could not be restored. Text is held safely in memory")]
    [InlineData(false, false, false, "Clipboard unavailable. Text is held safely in memory")]
    public async Task AClipboardThePasteCouldNotGiveBackTravelsToTheDeliveryAndIsSaidPlainly(
        bool delivered,
        bool uncertain,
        bool restored,
        string expectedSentence)
    {
        // #242: THE COMMIT'S WORD THAT THE CLIPBOARD WAS NOT GIVEN BACK REACHES THE CALLER, and the sentence
        // the person reads says so instead of reading as a clean finish. A declined restore (a newer write
        // left alone) is still "Pasted safely": that clipboard belongs to whoever wrote it.
        var adapter = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            commitResult: new TextCommitResult(
                delivered ? TextDeliveryRoute.ClipboardPaste : TextDeliveryRoute.None,
                Delivered: delivered,
                ClipboardFallback: false,
                ClipboardRestored: restored,
                delivered ? TextDeliveryRefusalReason.None : TextDeliveryRefusalReason.ClipboardUnavailable,
                ClipboardUncertain: uncertain));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("borrowed"));

        Assert.Equal(delivered, result.Delivered);
        Assert.Equal(uncertain, result.ClipboardUncertain);
        Assert.Equal(restored, result.ClipboardRestored);
        Assert.Equal(expectedSentence, DeliveryStatusReport.For(result).Text);
    }

    [Theory]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, true, false, null)]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, false, true, "TextDeliveryClipboardNotRestored")]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, false, false, "TextDeliveryClipboardRestoreDeclined")]
    [InlineData(false, TextDeliveryRoute.None, false, true, "TextDeliveryClipboardNotRestored")]
    [InlineData(false, TextDeliveryRoute.None, false, false, null)]
    [InlineData(true, TextDeliveryRoute.UiAutomationValue, false, false, null)]
    [InlineData(true, TextDeliveryRoute.ClipboardOnly, false, false, null)]
    public void EveryCallerOfADeliveryLogsAClipboardThatWasNotGivenBack(
        bool delivered,
        TextDeliveryRoute route,
        bool restored,
        bool uncertain,
        string? expectedEvent)
    {
        // THE LINE A DICTATION, PASTE LAST DICTATION, UNDO AND HISTORY'S PASTE ALL WRITE BESIDE THEIR OWN (#242).
        // A failed give-back is a delivery failure; a declined one is named and is not; a direct write and a
        // requested copy never borrowed the clipboard and say nothing.
        var entry = DeliveryClipboardDiagnostics.EntryFor(
            new DeliveryResult(SessionId, delivered, ClipboardFallback: false, route, ClipboardRestored: restored, ClipboardUncertain: uncertain),
            DateTimeOffset.UnixEpoch);

        Assert.Equal(expectedEvent, entry?.Event.ToString());
        if (entry is not null)
        {
            Assert.Equal(
                uncertain ? EnviousWispr.Core.Diagnostics.AppFailureCategory.TextDelivery : EnviousWispr.Core.Diagnostics.AppFailureCategory.None,
                entry.Failure);
        }
    }

    [Theory]
    [InlineData(DeliveryStage.Copy)]
    [InlineData(DeliveryStage.ContextCapture)]
    [InlineData(DeliveryStage.Commit)]
    public async Task UnexpectedDeliveryFailureRetainsRecoveryAndCategory(DeliveryStage stage)
    {
        // A DEFECT IS A DEFECT, WHEREVER IT IS THROWN. An InvalidOperationException out of the adapter
        // used to come back as "accessibility unavailable" - Windows blamed for a bug. It is named
        // now: DeliveryFaulted, with the stage and the exception's type and not a word of the text,
        // the words kept for recovery, nothing on the clipboard, and no second attempt at the target -
        // a commit that threw may have landed, and a retry could double it.
        var defect = new InvalidOperationException("synthetic defect - transcript must not travel");
        var adapter = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            captureException: stage == DeliveryStage.ContextCapture ? defect : null,
            commitException: stage == DeliveryStage.Commit ? defect : null,
            copyException: stage == DeliveryStage.Copy ? defect : null);
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(stage == DeliveryStage.Copy ? CopyRequest("recover me") : Request("recover me"));

        Assert.Equal(TextDeliveryRefusalReason.DeliveryFaulted, result.RefusalReason);
        Assert.Equal(new DeliveryFault(stage, DeliveryFaultKind.InvalidOperation, nameof(InvalidOperationException)), result.Fault);
        Assert.DoesNotContain("recover me", result.Fault!.ExceptionType, StringComparison.Ordinal);
        Assert.False(result.Delivered);
        Assert.False(result.ClipboardFallback);
        Assert.Equal("recover me", delivery.RecoveryText?.Text);
        Assert.Equal(stage == DeliveryStage.Commit ? 1 : 0, adapter.Commits);
        Assert.Equal("Text delivery failed unexpectedly. Text is held safely in memory", DeliveryStatusReport.For(result).Text);
    }

    [Fact]
    public async Task DisposedAdapterIsNotAccessibilityUnavailable()
    {
        // THE APP LEAVING IS NOT WINDOWS FAILING. A delivery that finds the adapter's gate disposed
        // under it is the exit's doing; it is named as such, the words are kept, and the log will not
        // send anyone to look at accessibility settings.
        var adapter = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            captureException: new ObjectDisposedException("automation gate"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("recover me"));

        Assert.Equal(TextDeliveryRefusalReason.DeliveryDisposed, result.RefusalReason);
        Assert.Equal(new DeliveryFault(DeliveryStage.ContextCapture, DeliveryFaultKind.ObjectDisposed, nameof(ObjectDisposedException)), result.Fault);
        Assert.NotEqual(TextDeliveryRefusalReason.AccessibilityUnavailable, result.RefusalReason);
        Assert.Equal("recover me", delivery.RecoveryText?.Text);
        Assert.Equal(0, adapter.Commits);
    }

    [Fact]
    public async Task CancellationRemainsCancellation()
    {
        // THE CALLER'S CANCELLATION IS THE ONE THING THAT IS NOT A FAULT: it was asked for. An
        // OperationCanceledException nobody asked for is a defect like any other, because the only
        // token that can cancel a delivery is the caller's.
        using var cancellation = new CancellationTokenSource();
        var asked = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            commitException: new OperationCanceledException(cancellation.Token));
        var delivery = new ContextAwareTextDelivery(asked);
        cancellation.Cancel();

        var cancelled = await delivery.DeliverAsync(Request("recover me"), cancellation.Token);

        Assert.Equal(TextDeliveryRefusalReason.Cancelled, cancelled.RefusalReason);
        Assert.Null(cancelled.Fault);
        Assert.Equal("recover me", delivery.RecoveryText?.Text);

        var unasked = new FakeTargetAdapter(
            AvailableContext(left: "", right: ""),
            commitException: new TaskCanceledException("nobody asked"));
        var faulted = await new ContextAwareTextDelivery(unasked).DeliverAsync(Request("recover me"));

        Assert.Equal(TextDeliveryRefusalReason.DeliveryFaulted, faulted.RefusalReason);
        Assert.Equal(new DeliveryFault(DeliveryStage.Commit, DeliveryFaultKind.Cancelled, nameof(TaskCanceledException)), faulted.Fault);
    }

    [Fact]
    public async Task ExpectedAccessibilityFailuresKeepTheirName()
    {
        // WHAT THE ADAPTER NAMES AS THE ENVIRONMENT STAYS NAMED SO. The adapter answers an expected
        // accessibility failure as a result, not an exception; the delivery carries that name to the
        // commit as the forced refusal and back to the caller, with no fault attached.
        var adapter = new FakeTargetAdapter(new TargetContextResult(
            TargetContextStatus.AccessibilityUnavailable,
            RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(Request("copied instead"));

        Assert.Equal(TextDeliveryRefusalReason.AccessibilityUnavailable, result.RefusalReason);
        Assert.Equal(TextDeliveryRefusalReason.AccessibilityUnavailable, adapter.LastCommit?.ForcedRefusalReason);
        Assert.Null(result.Fault);
        Assert.True(result.ClipboardFallback);
    }

    [Fact]
    public async Task AskingToCopyNeverTouchesTheWindowTheTextIsNotGoingTo()
    {
        // Reading the caret of a window nothing will be typed into can bring that window back to the
        // front, and it can fail and stop the copy that was the whole point.
        var adapter = new FakeTargetAdapter(AvailableContext("before", "after"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(CopyRequest("hello"));

        Assert.Equal(0, adapter.Captures);
        Assert.Null(adapter.LastCommit);
        Assert.True(result.Delivered);
        Assert.Null(delivery.RecoveryText);
    }

    [Fact]
    public async Task RequestedCopyUsesOriginalText()
    {
        // The repair adds spacing for where the text was going to land - the insertion for the seam,
        // the fallback's trailing space for a paste. Nothing is landing anywhere, so "hello" must
        // arrive as "hello": neither payload, the words as said.
        var adapter = new FakeTargetAdapter(AvailableContext("before", "after"));
        var delivery = new ContextAwareTextDelivery(adapter);

        await delivery.DeliverAsync(CopyRequest("hello"));

        Assert.Equal("hello", adapter.LastCopied?.Text);
        Assert.Null(adapter.LastCommit);
    }

    [Fact]
    public async Task TheCommitCarriesBothPayloadsUnderTheirOwnNames()
    {
        // THE ADAPTER IS HANDED THE INSERTION AND THE FALLBACK, AND THEY DIFFER: the insertion
        // adjusted to the caret's seam, the fallback the words as said with a trailing space.
        var adapter = new FakeTargetAdapter(AvailableContext(left: "hello,", right: "again"));
        var delivery = new ContextAwareTextDelivery(adapter);

        await delivery.DeliverAsync(Request("world"));

        Assert.Equal(" world ", adapter.LastCommit?.Text.Text);
        Assert.Equal("world ", adapter.LastCommit?.FallbackText.Text);
    }

    [Fact]
    public async Task ACopyStillHappensWhenThereIsNoWindowToPasteInto()
    {
        // The target check refused this before the choice was ever read, so a copy that needs no
        // target was refused for the lack of one.
        var adapter = new FakeTargetAdapter(AvailableContext("before", "after"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(SessionId, "hello"),
            new TargetWindowId(0),
            "en",
            TextDeliveryOptions.Default with { CopyInsteadOfPaste = true },
            SnippetExpanded: false));

        Assert.True(result.Delivered);
        Assert.Equal("hello", adapter.LastCopied?.Text);
    }

    [Fact]
    public async Task AnIntendedCopyIsNotReportedAsAPasteThatFailed()
    {
        // Delivered false with a clipboard fallback is the shape every reader downstream treats as a
        // failure that was caught: a refusal in the log, an error code, a warning notice, and a
        // history entry reading "held safely".
        var adapter = new FakeTargetAdapter(AvailableContext("before", "after"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(CopyRequest("hello"));

        Assert.True(result.Delivered);
        Assert.False(result.ClipboardFallback);
        Assert.Equal(TextDeliveryRefusalReason.None, result.RefusalReason);
    }

    [Fact]
    public void TheSentenceForARequestedCopyNamesTheClipboardAndNotAPaste()
    {
        // The route is the only thing that says WHERE the text went, so a delivered copy that loses
        // it falls through to the paste sentences and tells the user it pasted into a window it
        // never touched.
        var copied = DeliveryStatusReport.For(new DeliveryResult(
            SessionId,
            Delivered: true,
            ClipboardFallback: false,
            TextDeliveryRoute.ClipboardOnly));

        Assert.Equal("Copied to your clipboard", copied.Text);
        // A REQUESTED COPY KEEPS ITS SHORT PILL: nothing visible happened where the person is looking.
        Assert.Equal(DictationOverlayState.Success, copied.State);
    }

    [Theory]
    [InlineData(TextDeliveryRoute.UiAutomationValue, false, "Inserted safely")]
    [InlineData(TextDeliveryRoute.ClipboardPaste, true, "Pasted safely and restored your clipboard")]
    [InlineData(TextDeliveryRoute.ClipboardPaste, false, "Pasted safely")]
    public void WordsThatLandedRaiseNoPillButStillReachTheStatusLine(
        TextDeliveryRoute route,
        bool restored,
        string expectedSentence)
    {
        // macOS hides the overlay the moment a take lands (PipelineStateChangePlanner.swift, the
        // `.complete` arm): the words in front of the person say it. The sentence still goes to the
        // status line and the tray, so it is Quiet rather than absent.
        var status = DeliveryStatusReport.For(new DeliveryResult(
            SessionId,
            Delivered: true,
            ClipboardFallback: false,
            route,
            ClipboardRestored: restored));

        Assert.Equal(expectedSentence, status.Text);
        Assert.Equal(DictationOverlayState.Hidden, status.State);
    }

    [Theory]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, false, false, DeliveryLanding.Landed, true)]
    [InlineData(true, TextDeliveryRoute.UiAutomationValue, false, false, DeliveryLanding.Landed, true)]
    [InlineData(true, TextDeliveryRoute.ClipboardPaste, false, true, DeliveryLanding.Landed, false)]
    [InlineData(true, TextDeliveryRoute.ClipboardOnly, false, false, DeliveryLanding.Clipboard, true)]
    [InlineData(false, TextDeliveryRoute.ClipboardOnly, true, false, DeliveryLanding.Clipboard, false)]
    [InlineData(false, TextDeliveryRoute.None, false, false, DeliveryLanding.Failed, false)]
    public void WhereTheWordsWentIsReadFromTheDeliveryNotThePill(
        bool delivered,
        TextDeliveryRoute route,
        bool fallback,
        bool uncertain,
        DeliveryLanding expectedLanding,
        bool expectedOffer)
    {
        // ONBOARDING AND THE LANGUAGE OFFER USED TO ASK WHETHER THE PILL WAS A SUCCESS. A landed paste
        // now raises no pill, so that question would read every good take as a failure.
        var report = DeliveryReport.For(new DeliveryResult(
            SessionId,
            Delivered: delivered,
            ClipboardFallback: fallback,
            route,
            ClipboardUncertain: uncertain));

        Assert.Equal(expectedLanding, report.Landing);
        Assert.Equal(expectedOffer, report.InvitesLanguageOffer);
        Assert.Equal(
            expectedLanding switch
            {
                DeliveryLanding.Landed => OnboardingTakeDelivery.Delivered,
                DeliveryLanding.Clipboard => OnboardingTakeDelivery.Clipboard,
                _ => OnboardingTakeDelivery.Failed,
            },
            OnboardingTakeDeliveries.For(report.Landing));
    }

    [Fact]
    public void ALanguageSuggestionAfterALandedPasteStandsAlone()
    {
        // The paste had no pill to replace, so the question is not opened with "Pasted safely.".
        // A requested copy did have one, and the suggestion keeps its sentence.
        const string question = "You keep speaking French. Pin it so recognition stops guessing?";
        var landed = DeliveryReport.For(new DeliveryResult(
            SessionId, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste, ClipboardRestored: true));
        var copied = DeliveryReport.For(new DeliveryResult(
            SessionId, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardOnly));

        Assert.Equal(question, landed.SuggestionText(question));
        Assert.Equal($"Copied to your clipboard. {question}", copied.SuggestionText(question));
    }

    [Fact]
    public async Task ARequestedCopyCarriesTheClipboardRouteBackToTheUser()
    {
        var adapter = new FakeTargetAdapter(AvailableContext("before", "after"));
        var delivery = new ContextAwareTextDelivery(adapter);

        var result = await delivery.DeliverAsync(CopyRequest("hello"));

        Assert.Equal(TextDeliveryRoute.ClipboardOnly, result.Route);
        Assert.Equal("Copied to your clipboard", DeliveryStatusReport.For(result).Text);
    }

    [Fact]
    public async Task SmartInsertionHonorsProtectedWordsDisabledToggleAndLowConfidenceHybridAgreement()
    {
        SeamCasingOracleRuntime.Shared.Prewarm();

        // 1. Smart insertion enabled lowers continuation and surfaces decision flags.
        var lowerAdapter = new FakeTargetAdapter(AvailableContext(left: "Can you ", right: string.Empty));
        var delivery = new ContextAwareTextDelivery(lowerAdapter);
        var lowered = await delivery.DeliverAsync(Request("Ask them today."));
        Assert.Equal("ask them today. ", lowered.DeliveredText);
        Assert.True(lowered.LowercasedFirst);
        Assert.Equal(CaseRepairDecision.LowercasedFirst, lowered.CaseDecision);
        Assert.False(lowered.CandidateDeletesDictatedText);

        // 2. SmartInsertionEnabled = false falls back cleanly without seam recasing.
        var disabledAdapter = new FakeTargetAdapter(AvailableContext(left: "Can you ", right: "later"));
        var disabled = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(SessionId, "Ask them"),
            Target,
            "en",
            TextDeliveryOptions.Default with { SmartInsertionEnabled = false },
            SnippetExpanded: false));
        Assert.Equal(CursorRepairDisposition.FallbackPayload, disabled.RepairDisposition);
        Assert.Equal(CaseRepairDecision.SkippedSmartInsertionDisabled, disabled.CaseDecision);
        Assert.Equal("Ask them ", disabled.DeliveredText);

        // 3. ProtectedWords keeps protected custom word capitalized.
        var protectedAdapter = new FakeTargetAdapter(AvailableContext(left: "Open ", right: string.Empty));
        var protectedResult = await delivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(SessionId, "Apple pie"),
            Target,
            "en",
            TextDeliveryOptions.Default,
            SnippetExpanded: false,
            ProtectedWords: ["apple"]));
        Assert.False(protectedResult.LowercasedFirst);
        Assert.Equal(CaseRepairDecision.SkippedProtectedWord, protectedResult.CaseDecision);
        Assert.Equal("Apple pie ", protectedResult.DeliveredText);

        // 4. LanguageCode null resolves via L4 Hybrid when fake OS detector agrees on mid-confidence phrase.
        var hybridAdapter = new FakeTargetAdapter(AvailableContext(left: "Please ", right: string.Empty));
        var hybridDelivery = new ContextAwareTextDelivery(
            hybridAdapter,
            osLanguageDetector: new FakeOsLanguageDetector(["en-US"]));
        var hybridResult = await hybridDelivery.DeliverAsync(new TextDeliveryRequest(
            new ProcessedText(SessionId, "Complete your tests."),
            Target,
            LanguageCode: null,
            TextDeliveryOptions.Default,
            SnippetExpanded: false));
        Assert.True(hybridResult.LowercasedFirst);
        Assert.Equal("complete your tests. ", hybridResult.DeliveredText);
    }

    [Fact]
    public async Task CancellationDuringColdDictionaryWaitReturnsNamedCancellationWithRecoveryText()
    {
        using var cts = new CancellationTokenSource();
        var adapter = new CancelingCaptureAdapter(AvailableContext(left: "Vi ska ", right: string.Empty), cts);
        var isolatedRuntime = new SeamCasingOracleRuntime();
        var delivery = new ContextAwareTextDelivery(adapter, seamCasingOracle: isolatedRuntime);

        var result = await delivery.DeliverAsync(
            new TextDeliveryRequest(
                new ProcessedText(SessionId, "Gå hem."),
                Target,
                LanguageCode: "da",
                TextDeliveryOptions.Default,
                SnippetExpanded: false),
            cts.Token);

        Assert.False(result.Delivered);
        Assert.Equal(TextDeliveryRefusalReason.Cancelled, result.RefusalReason);
        Assert.Null(result.Fault);
        Assert.Equal("Gå hem.", delivery.RecoveryText?.Text);
    }

    [Fact]
    public async Task CancellationAfterContextCaptureOnWarmOracleStopsBeforeCommitWithRecoveryText()
    {
        using var cts = new CancellationTokenSource();
        var adapter = new CancelingCaptureAdapter(AvailableContext(left: "Can you ", right: string.Empty), cts);
        var isolatedRuntime = new SeamCasingOracleRuntime();
        Assert.True(isolatedRuntime.WarmLanguage("en"));
        var delivery = new ContextAwareTextDelivery(adapter, seamCasingOracle: isolatedRuntime);

        var result = await delivery.DeliverAsync(
            new TextDeliveryRequest(
                new ProcessedText(SessionId, "Ask them."),
                Target,
                LanguageCode: "en",
                TextDeliveryOptions.Default,
                SnippetExpanded: false),
            cts.Token);

        Assert.False(result.Delivered);
        Assert.Equal(TextDeliveryRefusalReason.Cancelled, result.RefusalReason);
        Assert.Null(result.Fault);
        Assert.Equal("Ask them.", delivery.RecoveryText?.Text);
    }

    private sealed class CancelingCaptureAdapter(TargetContextResult capture, CancellationTokenSource cts) : ITextTargetAdapter
    {
        public Task<TargetContextResult> CaptureContextAsync(TargetWindowId target, TextDeliveryOptions options, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return Task.FromResult(capture);
        }

        public Task<TextCommitResult> CommitAsync(TextCommitRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Commit should not run after cancellation.");

        public Task<TextCommitResult> CopyOnlyAsync(ProcessedText text, bool keepOutOfHistory, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("CopyOnly should not run after cancellation.");
    }

    private sealed class FakeOsLanguageDetector(IReadOnlyList<string> tags) : IOsLanguageDetector
    {
        public IReadOnlyList<string> DetectBaseTags(string text) => tags;
    }

    private static TextDeliveryRequest CopyRequest(string text) => new(
        new ProcessedText(SessionId, text),
        Target,
        "en",
        TextDeliveryOptions.Default with { CopyInsteadOfPaste = true },
        SnippetExpanded: false);

    private static TextDeliveryRequest Request(string text) => new(
        new ProcessedText(SessionId, text),
        Target,
        "en",
        TextDeliveryOptions.Default,
        SnippetExpanded: false);

    private static TargetContextResult AvailableContext(string left, string right) => new(
        TargetContextStatus.Available,
        new CaretContext(
            Target,
            Target.FocusedElementId!,
            TextTargetKind.StandardEdit,
            left,
            Selection: string.Empty,
            right,
            LeftReachedDocumentStart: true,
            RightReachedDocumentEnd: right.Length == 0,
            HasTextContext: true,
            SupportsDirectValueWrite: true,
            DirectValueWriteAtEnd: right.Length == 0));

    private sealed class FakeTargetAdapter(
        TargetContextResult context,
        TextCommitResult? commitResult = null,
        Exception? captureException = null,
        Exception? commitException = null,
        Exception? copyException = null) : ITextTargetAdapter
    {
        public TextCommitRequest? LastCommit { get; private set; }

        /// <summary>How many times the target was written to; a delivery that threw must not try again.</summary>
        public int Commits { get; private set; }

        /// <summary>How many times the target was asked for its caret context.</summary>
        /// <remarks>
        /// COUNTED SO A TEST CAN SAY "NOT AT ALL". A choice to copy must not read the caret of a
        /// window the text is not going to, and the only way to assert that is to notice the call
        /// that should never happen.
        /// </remarks>
        public int Captures { get; private set; }

        public ProcessedText? LastCopied { get; private set; }

        public Task<TextCommitResult> CopyOnlyAsync(
            ProcessedText text,
            bool keepOutOfHistory,
            CancellationToken cancellationToken = default)
        {
            if (copyException is not null)
            {
                return Task.FromException<TextCommitResult>(copyException);
            }

            LastCopied = text;
            return Task.FromResult(new TextCommitResult(
                TextDeliveryRoute.ClipboardOnly,
                Delivered: true,
                ClipboardFallback: false,
                ClipboardRestored: false,
                TextDeliveryRefusalReason.None));
        }

        public Task<TargetContextResult> CaptureContextAsync(
            TargetWindowId target,
            TextDeliveryOptions options,
            CancellationToken cancellationToken = default)
        {
            Captures++;
            return captureException is null
                ? Task.FromResult(context)
                : Task.FromException<TargetContextResult>(captureException);
        }

        public Task<TextCommitResult> CommitAsync(
            TextCommitRequest request,
            CancellationToken cancellationToken = default)
        {
            LastCommit = request;
            Commits++;
            if (commitException is not null)
            {
                return Task.FromException<TextCommitResult>(commitException);
            }

            if (commitResult is not null)
            {
                return Task.FromResult(commitResult);
            }

            var clipboardOnly =
                request.ForcedRefusalReason != TextDeliveryRefusalReason.None;
            return Task.FromResult(new TextCommitResult(
                clipboardOnly
                    ? TextDeliveryRoute.ClipboardOnly
                    : TextDeliveryRoute.ClipboardPaste,
                Delivered: !clipboardOnly,
                ClipboardFallback: clipboardOnly,
                ClipboardRestored: !clipboardOnly,
                request.ForcedRefusalReason));
        }
    }
}
