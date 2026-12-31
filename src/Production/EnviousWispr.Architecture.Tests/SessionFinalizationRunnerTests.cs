using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The record-to-deliver path with no window: the real state machine, the real text pipeline, the real
/// persistence over fake stores, a fake speech engine and a fake delivery route, and a fake shell that
/// writes every effect down in order. What this proves is the ORDER and the COUNT - exactly one
/// delivery, the recovery copy written before the text goes anywhere - which the journeys on the real
/// app cannot assert.
/// </summary>
public sealed class SessionFinalizationRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACaptureBecomesDeliveredTextInTheOrderTheShellHad()
    {
        var world = await World.RecordingFinishedAsync("um hello world");

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal("hello world", report.Finalized?.Processed.Output.Text);
        Assert.Single(world.Delivery.Requests);
        Assert.Equal("hello world", world.Delivery.Requests[0].Text.Text);
        Assert.Equal(new TargetWindowId(101), world.Delivery.Requests[0].Target);
        Assert.Null(world.Controller.CurrentSession);
        Assert.Equal(
            [
                "ShowTranscribing", "RecordTranscriptionStarted", "ArchiveAudio",
                "RecordTranscriptionFinished", "CurrentOptions", "SaveRecovery:hello world", "ShowDelivering", "RecordDeliveryStarted",
                "Deliver:hello world", "RecordDelivery:delivered=True", "ClearRecovery", "ReportDelivery", "HistoryChanged", "RecordDictationCompleted",
            ],
            world.Trace);
        Assert.False(world.Persistence.HasPendingRecovery);
        var entry = Assert.Single(world.History.Added);
        Assert.True(entry.WasDelivered);
    }

    [Fact]
    public async Task NewLineAloneIsDeliveredAndKeptNowhere()
    {
        var world = await World.RecordingFinishedAsync("new line");

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal("\n", Assert.Single(world.Delivery.Requests).Text.Text);
        Assert.Empty(world.History.Added);
        Assert.False(world.Persistence.HasPendingRecovery);
    }

    [Fact]
    public async Task NewLineAloneWhereNoBreakGoesEndsLikeATakeWithNoWords()
    {
        var world = await World.RecordingFinishedAsync("new line");
        world.Delivery.Answer = (id, _) => new DeliveryResult(id, Delivered: true, ClipboardFallback: false, NothingToWrite: true);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Held, report.Outcome);
        Assert.DoesNotContain("ReportDelivery", world.Trace);
        Assert.Empty(world.History.Added);
    }

    /// <summary>A box need not show an edge break as it was sent, so the watcher looks for the words (#770).</summary>
    [Fact]
    public async Task ACorrectionIsStillWatchedForATakeThatEndsWithABreak()
    {
        var world = await World.RecordingFinishedAsync("hello saurab new line");

        await world.RunAsync();

        var watched = Assert.IsType<PasteCompletedEvent>(world.Effects.Completed).PastedText;
        Assert.True(PastedRegionTracker.TryCaptureTarget(
            "hello saurab\r\n", watched, processId: 1, windowHandle: 2, processName: "app", out _, out _));
    }

    /// <summary>
    /// What was read goes to delivery with the words as they were before polish, and a spelling taken from the
    /// screen is not watched as one the person may correct back (#810).
    /// </summary>
    [Fact]
    public async Task WhatWasReadReachesDeliveryAndAScreenSpellingIsNotWatched()
    {
        var world = await World.RecordingFinishedAsync("hello there");
        var take = new ScreenTake(new TargetWindowId(101), "1.2", IsMailBody: false, [new ScreenItem(ScreenPart.Text, "Notes.txt")]);
        world.Effects.Screen = take;
        world.OptionsOverride = () => new FinalizationOptions(
            [
                new CustomWordEntry("invoice pas", "invoice pass"),
                new CustomWordEntry(["built in"], "BuiltIn", origin: CustomWordOrigin.Builtin),
            ],
            new DeterministicTextOptions(true, true, true, true),
            SnippetVocabulary.Empty,
            null);
        world.Delivery.Answer = (id, _) => new DeliveryResult(
            id, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste, ScreenSpellingApplied: true);

        await world.RunAsync();

        var request = Assert.Single(world.Delivery.Requests);
        Assert.Same(take, request.Screen);
        Assert.Equal("hello there", request.TextBeforePolish);
        Assert.Equal(["invoice pass"], request.SavedWords);
        Assert.Null(world.Effects.Completed);
    }

    /// <summary>A name read from the screen is learned only when the words are known to be in the box (#810).</summary>
    [Theory]
    [InlineData(TextDeliveryRoute.ClipboardPaste, PasteArrivalStatus.Confirmed, true)]
    [InlineData(TextDeliveryRoute.ClipboardPaste, PasteArrivalStatus.NotObserved, false)]
    [InlineData(TextDeliveryRoute.ClipboardPaste, PasteArrivalStatus.Unreadable, false)]
    [InlineData(TextDeliveryRoute.UiAutomationValue, PasteArrivalStatus.NotAttempted, true)]
    public async Task ANameFromTheScreenIsLearnedOnlyWhenItArrived(
        TextDeliveryRoute route, PasteArrivalStatus arrival, bool learned)
    {
        var world = await World.RecordingFinishedAsync("hello there");
        var name = new ScreenNamePair("Kipolina", "Cipollina");
        world.Delivery.Answer = (id, _) => new DeliveryResult(
            id, Delivered: true, ClipboardFallback: false, route, ArrivalStatus: arrival,
            ScreenSpellingApplied: true, ScreenNameToLearn: name);

        await world.RunAsync();

        Assert.Equal(learned ? name : null, world.Effects.LearnedName);
    }

    /// <summary>The real paste returns before its arrival is read, so the name waits for that answer.</summary>
    [Theory]
    [InlineData(PasteArrivalStatus.Confirmed, true)]
    [InlineData(PasteArrivalStatus.NotObserved, false)]
    public async Task ANameFromTheScreenWaitsForThePasteToBeSeen(PasteArrivalStatus seen, bool learned)
    {
        var world = await World.RecordingFinishedAsync("hello there");
        var name = new ScreenNamePair("Kipolina", "Cipollina");
        var arrival = new TaskCompletionSource<PasteArrivalStatus>();
        world.Delivery.Answer = (id, _) => new DeliveryResult(
            id, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste,
            ScreenSpellingApplied: true, ScreenNameToLearn: name)
        {
            LaterArrival = arrival.Task,
        };

        await world.RunAsync();
        Assert.Null(world.Effects.LearnedName);
        // Off the test's context, so what waits on the arrival has run when this returns.
        await Task.Run(() => arrival.SetResult(seen));

        Assert.Equal(learned ? name : null, world.Effects.LearnedName);
    }

    /// <summary>
    /// A MULTI-LINE SNIPPET GOES THROUGH THE ORDINARY DELIVERY ROUTE WITH ITS LINE BREAKS, marked so the
    /// route leaves its words alone, and the recovery copy and History hold the saved text - never the
    /// placeholder the text pass carried. macOS #2639: a snippet is delivered like any other text.
    /// </summary>
    [Fact]
    public async Task AMultiLineSnippetIsDeliveredWithItsLineBreaksAndMarkedForTheRoute()
    {
        var world = await World.RecordingFinishedAsync("backslash my sign off");
        world.OptionsOverride = () => new FinalizationOptions(
            [],
            new DeterministicTextOptions(true, true, true, true),
            new SnippetVocabulary([new SnippetEntry("my sign off", "Kind regards,\nSam Smith\nsam@example.com")], "backslash"),
            null);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        var request = Assert.Single(world.Delivery.Requests);
        Assert.Equal("Kind regards,\nSam Smith\nsam@example.com", request.Text.Text);
        Assert.True(request.SnippetExpanded);
        Assert.Equal(1, report.Finalized?.SnippetsExpanded);
        Assert.Contains("SaveRecovery:Kind regards,\nSam Smith\nsam@example.com", world.Trace);
        Assert.DoesNotContain(world.Trace, entry => entry.Contains("EWSNIP", StringComparison.Ordinal));
        var saved = Assert.Single(world.History.Added);
        Assert.Equal("Kind regards,\nSam Smith\nsam@example.com", saved.Text);

        // History also keeps the hidden form, so polishing the entry again can hide the same text.
        Assert.DoesNotContain("Sam Smith", saved.SnippetMask!.Text, StringComparison.Ordinal);
        Assert.Equal(saved.OriginalText, SnippetFinalizer.Resolve(saved.SnippetMask.Text, null, saved.SnippetMask.Slots).Text);
    }

    /// <summary>The twin: an ordinary take is not marked, so the route's cursor-aware repair still runs for it.</summary>
    [Fact]
    public async Task ATakeWithNoSnippetIsNotMarkedForTheRoute()
    {
        var world = await World.RecordingFinishedAsync("my sign off");
        world.OptionsOverride = () => new FinalizationOptions(
            [],
            new DeterministicTextOptions(true, true, true, true),
            new SnippetVocabulary([new SnippetEntry("my sign off", "Kind regards")], "backslash"),
            null);

        await world.RunAsync();

        var request = Assert.Single(world.Delivery.Requests);
        Assert.False(request.SnippetExpanded);
        Assert.DoesNotContain("Kind regards", request.Text.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// WITH HISTORY OFF THE CLIPBOARD IS THE ONLY COPY LEFT: the take reads as sent, so its recovery copy is
    /// cleared. A paste sent at a list entry that nothing took must keep the words there (#713).
    /// </summary>
    [Fact]
    public async Task WithHistoryOffAPasteNothingTookLeavesTheWordsOnTheClipboard()
    {
        var world = await World.RecordingFinishedAsync(
            "hello world",
            history: HistoryPreferences.Default with { IsEnabled = false });
        var delivery = new PasteNothingTakes();
        world.Effects.DeliveryRoute = delivery;

        await world.RunAsync();
        Assert.True(await delivery.Tracker.DrainAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(world.History.Added);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Equal("hello world", delivery.Clipboard);
    }

    [Fact]
    public async Task TheRecoveryCopyIsWrittenBeforeAnythingIsDelivered()
    {
        var world = await World.RecordingFinishedAsync("hello world");

        await world.RunAsync();

        var saved = world.Trace.IndexOf("SaveRecovery:hello world");
        var delivered = world.Trace.IndexOf("Deliver:hello world");
        Assert.True(saved >= 0 && delivered > saved, $"recovery at {saved}, delivery at {delivered}");
    }

    [Fact]
    public async Task ASettingSavedWhileTheEngineWasWorkingReachesThisDictation()
    {
        // The shell always read its custom words and cleanup switches AFTER the speech engine
        // returned, so a word taught during a slow transcription corrected that very dictation. The
        // engine here flips the options source mid-call; the later values must be the ones used.
        var world = await World.RecordingFinishedAsync("envy wisper is here");
        var words = new List<CustomWordEntry>();
        world.OptionsOverride = () => new FinalizationOptions(words.ToArray(), new DeterministicTextOptions(true, true, true, true), SnippetVocabulary.Empty, null);
        world.Engine.BeforeReturning = () => words.Add(new CustomWordEntry("envy wisper", "EnviousWispr"));

        var report = await world.RunAsync();

        Assert.Equal("EnviousWispr is here", world.Delivery.Requests.Single().Text.Text);
        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
    }

    [Fact]
    public async Task NoEngineAcknowledgesTheCaptureAndResetsWithoutTranscribing()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Effects.Engine = null;

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.EngineUnavailable, report.Outcome);
        Assert.Null(world.Controller.CurrentSession);
        Assert.Empty(world.Delivery.Requests);
        Assert.Equal(["RecordTranscriptionUnavailable", "ShowTranscriptionUnavailable"], world.Trace);
    }

    [Fact]
    public async Task AFailedEngineResetsTheSessionAndStillReportsTheWholeWait()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Engine.Failure = new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.TranscriptionFailed, report.Outcome);
        Assert.Equal(AppErrorCode.TranscriptionFailed, report.TranscriptionError?.Code);
        Assert.Null(world.Controller.CurrentSession);
        Assert.Empty(world.Delivery.Requests);
        Assert.Empty(world.History.Added);
        Assert.Equal(
            ["ShowTranscribing", "RecordTranscriptionStarted", "ArchiveAudio", "RecordTranscriptionFailed:TranscriptionFailed", "ShowTranscriptionFailed", "RecordDictationCompleted"],
            world.Trace);
    }

    [Fact]
    public async Task CommittedStreamingSpeechIsDeliveredAndSavedWhenFinalTailFails()
    {
        var world = await World.RecordingFinishedWithCommittedStreamingTailFailureAsync(
            committedText: "um committed streaming sentence",
            tailFailure: new AppError(AppErrorCode.TranscriptionFailed, AppErrorStage.FinalAsr, CanRetry: true));

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.NotNull(report.Transcript);
        Assert.True(report.Transcript.UsedFallback);
        Assert.Equal(AppErrorCode.TranscriptionFailed, report.Transcript.DegradedError?.Code);
        Assert.Equal("committed streaming sentence", Assert.Single(world.Delivery.Requests).Text.Text);
        var entry = Assert.Single(world.History.Added);
        Assert.Equal("committed streaming sentence", entry.Text);
        Assert.True(entry.WasDelivered);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Contains("SaveRecovery:committed streaming sentence", world.Trace);
        Assert.Contains("Deliver:committed streaming sentence", world.Trace);
        Assert.DoesNotContain(world.Trace, item => item.StartsWith("RecordTranscriptionFailed:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AClipboardFallbackCountsAsDeliveredForRecoveryButNotForHistory()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Delivery.Answer = (id, _) => new DeliveryResult(id, Delivered: false, ClipboardFallback: true);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.False(world.Persistence.HasPendingRecovery, "the clipboard caught it, so nothing is pending");
        Assert.False(Assert.Single(world.History.Added).WasDelivered);
        Assert.Contains("ClearRecovery", world.Trace);
    }

    [Fact]
    public async Task ARefusedDeliveryHoldsTheTextAndOffersIt()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Delivery.Answer = (id, _) => new DeliveryResult(id, Delivered: false, ClipboardFallback: false, RefusalReason: TextDeliveryRefusalReason.TargetChanged);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.DeliveryRefused, report.Outcome);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.Contains("ShowPendingRecovery:hello world", world.Trace);
        Assert.DoesNotContain("ClearRecovery", world.Trace);
        Assert.Single(world.Delivery.Requests);
        Assert.Null(world.Controller.CurrentSession);
    }

    [Fact]
    public async Task EscapeRecoveryNeverDelivers()
    {
        var world = await World.RecordingFinishedAsync("hello world");

        var report = await world.RunAsync(recoveryOnly: true);

        Assert.Equal(FinalizationOutcome.EscapeRecovery, report.Outcome);
        Assert.Empty(world.Delivery.Requests);
        Assert.True(world.Persistence.HasPendingRecovery);
        var entry = Assert.Single(world.History.Added);
        Assert.Equal(Now.AddHours(24), entry.ExpiresAt);
        Assert.False(entry.WasDelivered);
        Assert.Equal(
            [
                "ShowTranscribing", "RecordTranscriptionStarted", "ArchiveAudio",
                "RecordTranscriptionFinished", "CurrentOptions", "SaveRecovery:hello world", "HistoryChanged", "ShowPendingRecovery:hello world:undo",
                "ShowEscapeRecoveryFinished:undo=True", "ShowHeldStatus:EscapeRecovery", "RecordDictationCompleted",
            ],
            world.Trace);

        // THE UNDO NAMES THE SAVED ENTRY AND THE TARGET FROZEN AT THE PRESS, beside the take's own copy.
        var offer = world.Persistence.UndoOffer;
        Assert.NotNull(offer);
        Assert.Equal(entry.Id, offer.EntryId);
        Assert.Equal(new TargetWindowId(101), offer.Target);
        Assert.Equal(world.Persistence.PendingRecord!.SessionId, offer.SessionId);
    }

    /// <summary>A take whose History write failed has nothing to read back at the press, so no Undo is offered.</summary>
    [Fact]
    public async Task AnEscapeRecoveryThatHistoryRefusedOffersNoUndo()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.History.RefuseAdds = true;

        var report = await world.RunAsync(recoveryOnly: true);

        Assert.Equal(FinalizationOutcome.EscapeRecovery, report.Outcome);
        Assert.True(world.Persistence.HasPendingRecovery, "Copy on Home still has the words");
        Assert.Null(world.Persistence.UndoOffer);
        Assert.Contains("ShowPendingRecovery:hello world", world.Trace);
        Assert.Contains("ShowEscapeRecoveryFinished:undo=False", world.Trace);
    }

    /// <summary>An ordinary held take is not an Escape Recovery and never offers Undo.</summary>
    [Fact]
    public async Task ARefusedDeliveryOffersNoUndo()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Delivery.Answer = (id, _) => new DeliveryResult(id, Delivered: false, ClipboardFallback: false, RefusalReason: TextDeliveryRefusalReason.TargetChanged);

        await world.RunAsync();

        Assert.Null(world.Persistence.UndoOffer);
    }

    [Fact]
    public async Task UntrustedDetectedLanguageIsNotUsedForInsertion()
    {
        // THE FINAL PARAKEET MODEL REPORTS A LANGUAGE IT DID NOT DETECT. The delivery route is told
        // nothing for its transcript; a Whisper transcript carries the language Whisper detected.
        var parakeet = await World.RecordingFinishedAsync("hallo welt");
        parakeet.Engine.EngineId = ParakeetModelIds.Final;
        parakeet.Engine.DetectedLanguage = "de";
        var whisper = await World.RecordingFinishedAsync("hallo welt");
        whisper.Engine.DetectedLanguage = "de";

        await parakeet.RunAsync();
        await whisper.RunAsync();

        Assert.Null(parakeet.Delivery.Requests.Single().LanguageCode);
        Assert.Equal("de", whisper.Delivery.Requests.Single().LanguageCode);
    }

    [Fact]
    public async Task NoSpeechIsHeldQuietlyWithNothingDeliveredAndNothingSaved()
    {
        var world = await World.RecordingFinishedAsync("um");

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Held, report.Outcome);
        Assert.Empty(world.Delivery.Requests);
        Assert.Empty(world.History.Added);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Contains("ShowHeldStatus:Held", world.Trace);
        Assert.Null(world.Controller.CurrentSession);
    }

    [Fact]
    public async Task RawBlankSpeechIsHeldQuietlyWithNothingDeliveredAndNothingSaved()
    {
        var world = await World.RecordingFinishedAsync("");

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Held, report.Outcome);
        Assert.Empty(world.Delivery.Requests);
        Assert.Empty(world.History.Added);
        Assert.False(world.Persistence.HasPendingRecovery);
        Assert.Contains("ShowHeldStatus:Held", world.Trace);
        Assert.Null(world.Controller.CurrentSession);
    }

    [Fact]
    public async Task WithNoDeliveryRouteTheTextIsHeld()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Effects.DeliveryRoute = null;

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Held, report.Outcome);
        Assert.True(world.Persistence.HasPendingRecovery);
        Assert.False(Assert.Single(world.History.Added).WasDelivered);
    }

    [Fact]
    public async Task ACutTakeThatWasHeldIsSaidAfterItsHeldStatus()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Effects.DeliveryRoute = null;
        var lost = new AppError(AppErrorCode.AudioDeviceLost, AppErrorStage.AudioCapture, CanRetry: true);

        await world.Runner.RunAsync(world.SessionId, world.Audio with { Error = lost }, recoveryOnly: false, CancellationToken.None);

        Assert.Equal(
            ["ShowHeldStatus:Held", "ReportCutShort:AudioDeviceLost"],
            world.Trace.Where(line => line.StartsWith("ShowHeldStatus", StringComparison.Ordinal) ||
                line.StartsWith("ReportCutShort", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ARefusedPolishStillDeliversTheCleanedWords()
    {
        var world = await World.RecordingFinishedAsync("hello world");
        world.Polish = new PolishSetup(new FakePolishProvider(_ => string.Empty), UsesLocalRuntime: false, RuntimeResourceKind.Cpu);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal("hello world", world.Delivery.Requests.Single().Text.Text);
        Assert.False(report.Finalized?.WasPolished);
        Assert.False(Assert.Single(world.History.Added).WasPolished);
    }

    [Fact]
    public async Task WhereCursorIsAtReleaseModeResolvesReleaseTargetAtReleaseBeforeTranscription()
    {
        var releaseTarget = new TargetWindowId(202, 4242, FocusedElementId: "win32:99", ProcessName: "notepad");
        var targetSequence = new Queue<TargetWindowId?>([new TargetWindowId(101), releaseTarget]);
        var world = await World.RecordingFinishedAsync(
            "hello world",
            TextDeliveryOptions.Default with { TargetMode = PasteTargetMode.WhereCursorIsAtRelease },
            () => targetSequence.Count > 0 ? targetSequence.Dequeue() : new TargetWindowId(303, 9999, ProcessName: "later"));

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal(releaseTarget, Assert.Single(world.Delivery.Requests).Target);
    }

    [Fact]
    public async Task WhereDictationStartedModeKeepsStartTargetEvenWhenForegroundChangesBeforeRelease()
    {
        var targetSequence = new Queue<TargetWindowId?>([new TargetWindowId(101), new TargetWindowId(202, 4242, ProcessName: "notepad")]);
        var world = await World.RecordingFinishedAsync(
            "hello world",
            TextDeliveryOptions.Default with { TargetMode = PasteTargetMode.WhereDictationStarted },
            () => targetSequence.Count > 0 ? targetSequence.Dequeue() : null);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal(new TargetWindowId(101), Assert.Single(world.Delivery.Requests).Target);
    }

    [Fact]
    public async Task WhereCursorIsAtReleaseWithNullReleaseTargetDoesNotRedirectToStartTarget()
    {
        var targetSequence = new Queue<TargetWindowId?>([new TargetWindowId(101), null]);
        var world = await World.RecordingFinishedAsync(
            "hello world",
            TextDeliveryOptions.Default with { TargetMode = PasteTargetMode.WhereCursorIsAtRelease },
            () => targetSequence.Count > 0 ? targetSequence.Dequeue() : null);

        var report = await world.RunAsync();

        Assert.Equal(FinalizationOutcome.Delivered, report.Outcome);
        Assert.Equal(default, Assert.Single(world.Delivery.Requests).Target);
    }

    [Theory]
    [InlineData(DictationPolishIntent.Configured, "Pasted without AI polish.", false)]
    [InlineData(DictationPolishIntent.Translate, "Couldn’t translate. Your original-language text was kept.", false)]
    [InlineData(DictationPolishIntent.Configured, "Pasted without AI polish.", true)]
    public async Task ACloudFailureIsNotReportedAsAGoodPaste(DictationPolishIntent intent, string headline, bool copiedOnly)
    {
        var world = await World.RecordingFinishedAsync("we move the meeting to thursday");
        await using var refused = new OpenAiPolishProvider(
            new RefusedKeyStore(), new CloudPolishOptions(PolishProvider.OpenAI, "gpt-4o-mini"), new RefusingHandler());
        world.Polish = new PolishSetup(refused, UsesLocalRuntime: false, RuntimeResourceKind.Cpu);
        if (copiedOnly)
        {
            world.Delivery.Answer = (id, _) => new DeliveryResult(id, Delivered: false, ClipboardFallback: true);
        }

        await world.RunAsync(intent: intent, target: new DictationTranslationTarget("es", "Spanish", "Spanish"));

        var shortfall = Assert.Single(world.Effects.Shortfalls);
        Assert.Equal(headline, shortfall.Headline);
        // A copy-only ending says its own sentence, so the reason is kept for a take whose message can show it.
        Assert.Equal(copiedOnly ? null : "AI polish failed: OpenAI rejected your API key. Check or replace it in Settings.", shortfall.Reason);
    }

    private sealed class RefusedKeyStore : IApiKeyStore
    {
        public ApiKeyReadResult Read(PolishProvider provider) => ApiKeyReadResult.Found("wrong");

        public void Store(PolishProvider provider, string value) => throw new NotSupportedException();

        public void Delete(PolishProvider provider) => throw new NotSupportedException();
    }

    private sealed class RefusingHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
    }

    /// <summary>Everything wired the way the shell wires it, minus the shell.</summary>
    private sealed class World
    {
        public required PushToTalkSessionController Controller { get; init; }

        public required SessionFinalizationRunner Runner { get; init; }

        public required SessionPersistence Persistence { get; init; }

        public required FakeEffects Effects { get; init; }

        public required FakeEngine Engine { get; init; }

        public required FakeDelivery Delivery { get; init; }

        public required FakeHistoryStore History { get; init; }

        public required CapturedAudio Audio { get; init; }

        public required DictationSessionId SessionId { get; init; }

        public PolishSetup? Polish { get; set; }

        public List<string> Trace => Effects.Trace;

        public static async Task<World> RecordingFinishedAsync(
            string spoken,
            TextDeliveryOptions? deliveryOptions = null,
            Func<TargetWindowId?>? nextTarget = null,
            HistoryPreferences? history = null)
        {
            var capture = new FakeAudioCapture();
            var targetProvider = nextTarget is null
                ? (IForegroundTargetProvider)new FakeTargetProvider(101)
                : new SequenceTargetProvider(nextTarget);
            var controller = new PushToTalkSessionController(
                capture,
                targetProvider,
                deliveryOptions: deliveryOptions is null ? null : () => deliveryOptions,
                minimumHoldDuration: TimeSpan.Zero);
            var started = await controller.PressAsync();
            var released = await controller.ReleaseAsync();
            Assert.Equal(SessionTransitionKind.FinalizeReady, released.Kind);

            var effects = new FakeEffects();
            var engine = new FakeEngine(spoken);
            var delivery = new FakeDelivery { Trace = effects.Trace };
            effects.Engine = engine;
            effects.DeliveryRoute = delivery;
            var historyStore = new FakeHistoryStore();
            var persistence = new SessionPersistence(
                new FakeRecoveryStore(),
                historyStore,
                new NullLogger(),
                new FrozenClock(Now),
                () => history ?? HistoryPreferences.Default,
                effects);
            effects.Persistence = persistence;
            var finalizer = new TranscriptFinalizer(
                PatientPipeline.Create(),
                new PolishExecutor(new FakeAdmission(), effects, () => []),
                effects,
                new SnippetExpansionStage(
                    new SnippetExpander(),
                    new FrozenClock(Now),
                    () => System.Globalization.CultureInfo.InvariantCulture,
                    _ => Task.FromResult<string?>(null),
                    TimeSpan.FromSeconds(30)));
            // A streaming owner that was never started: it has no head start, so the runner's
            // transcription is the whole take through the engine, which is what these tests are about.
            var streaming = new StreamingTranscriptionController(new NoStreaming(), new NullLogger(), new FrozenClock(Now));
            var runner = new SessionFinalizationRunner(controller, finalizer, persistence, streaming, effects, new FrozenClock(Now));
            return new World
            {
                Controller = controller,
                Runner = runner,
                Persistence = persistence,
                Effects = effects,
                Engine = engine,
                Delivery = delivery,
                History = historyStore,
                Audio = released.Audio!,
                SessionId = started.Session!.Id,
            };
        }

        public static async Task<World> RecordingFinishedWithCommittedStreamingTailFailureAsync(
            string committedText,
            AppError tailFailure)
        {
            var prefix = new float[70_400];
            Array.Fill(prefix, 0.2f, 3_200, 48_000);
            var whole = new float[prefix.Length + 10_080];
            prefix.CopyTo(whole, 0);
            Array.Fill(whole, 0.2f, prefix.Length, 10_080);

            var capture = new FakeAudioCapture(whole);
            var controller = new PushToTalkSessionController(capture, new FakeTargetProvider(101), minimumHoldDuration: TimeSpan.Zero);
            var started = await controller.PressAsync();
            var sessionId = started.Session!.Id;

            var effects = new FakeEffects();
            var engine = new FakeEngine(committedText);
            var delivery = new FakeDelivery { Trace = effects.Trace };
            effects.Engine = engine;
            effects.DeliveryRoute = delivery;
            var history = new FakeHistoryStore();
            var persistence = new SessionPersistence(
                new FakeRecoveryStore(),
                history,
                new NullLogger(),
                new FrozenClock(Now),
                () => HistoryPreferences.Default,
                effects);
            effects.Persistence = persistence;
            var finalizer = new TranscriptFinalizer(
                PatientPipeline.Create(),
                new PolishExecutor(new FakeAdmission(), effects, () => []),
                effects,
                new SnippetExpansionStage(
                    new SnippetExpander(),
                    new FrozenClock(Now),
                    () => System.Globalization.CultureInfo.InvariantCulture,
                    _ => Task.FromResult<string?>(null),
                    TimeSpan.FromSeconds(30)));

            var streamingClock = new Deterministic.ManualClock();
            var streaming = new StreamingTranscriptionController(
                new LiveStreaming(engine, new FixedSnapshot(sessionId, prefix)),
                new NullLogger(),
                streamingClock);
            streaming.Start(sessionId);
            streamingClock.Advance(TimeSpan.FromMilliseconds(500));
            await streamingClock.WhenRegistered(2).WaitAsync(TimeSpan.FromSeconds(10));
            await streaming.StopAsync();

            var released = await controller.ReleaseAsync();
            Assert.Equal(SessionTransitionKind.FinalizeReady, released.Kind);
            engine.Failure = tailFailure;

            var runner = new SessionFinalizationRunner(controller, finalizer, persistence, streaming, effects, new FrozenClock(Now));
            return new World
            {
                Controller = controller,
                Runner = runner,
                Persistence = persistence,
                Effects = effects,
                Engine = engine,
                Delivery = delivery,
                History = history,
                Audio = released.Audio!,
                SessionId = sessionId,
            };
        }

        public Func<FinalizationOptions>? OptionsOverride { get; set; }

        public Task<FinalizationReport> RunAsync(
            bool recoveryOnly = false,
            DictationPolishIntent intent = DictationPolishIntent.Configured,
            DictationTranslationTarget? target = null)
        {
            var polish = Polish;
            Effects.Options = OptionsOverride
                ?? (() => new FinalizationOptions([], new DeterministicTextOptions(true, true, true, true), SnippetVocabulary.Empty, polish));
            return intent == DictationPolishIntent.Configured
                ? Runner.RunAsync(SessionId, Audio, recoveryOnly, CancellationToken.None)
                : Runner.RunAsync(SessionId, Audio, recoveryOnly, false, intent, target, false, null, CancellationToken.None);
        }
    }

    private sealed class FakeEffects : ISessionFinalizationEffects, ITranscriptFinalizationEffects, ISessionPersistenceEffects
    {
        public List<string> Trace { get; } = [];

        public ITranscriptionEngine? Engine { get; set; }

        public ITextDelivery? DeliveryRoute { get; set; }

        public ITextDelivery? Delivery => DeliveryRoute;

        public PasteCompletedEvent? Completed { get; private set; }

        public ScreenNamePair? LearnedName { get; private set; }

        public void LearnScreenName(ScreenNamePair name) => LearnedName = name;

        public ScreenTake? Screen { get; set; }

        public ScreenTake? CurrentScreenTake(DictationSessionId sessionId) => Screen;

        public void NotifyPasteCompleted(PasteCompletedEvent paste) => Completed = paste;

        public Func<FinalizationOptions> Options { get; set; } =
            () => new FinalizationOptions([], new DeterministicTextOptions(true, true, true, true), SnippetVocabulary.Empty, null);

        public FinalizationOptions CurrentOptions()
        {
            Trace.Add("CurrentOptions");
            return Options();
        }

        public void ArchiveAudio(CapturedAudio audio) => Trace.Add("ArchiveAudio");

        public void RecordTranscriptionUnavailable() => Trace.Add("RecordTranscriptionUnavailable");

        public void ShowTranscriptionUnavailable() => Trace.Add("ShowTranscriptionUnavailable");

        public void ShowTranscribing() => Trace.Add("ShowTranscribing");

        public void RecordTranscriptionStarted(long? sinceRecordingEndedMilliseconds = null) => Trace.Add("RecordTranscriptionStarted");

        public void RecordTranscriptionFinished(Transcript transcript, long elapsedMilliseconds) => Trace.Add("RecordTranscriptionFinished");

        public void RecordTranscriptionFailed(AppError? failure, long elapsedMilliseconds) => Trace.Add($"RecordTranscriptionFailed:{failure?.Code}");

        public void ShowTranscriptionFailed(bool recordingKept) => Trace.Add("ShowTranscriptionFailed");

        public void ShowDelivering(TextDeliveryOptions options) => Trace.Add("ShowDelivering");

        public void RecordDeliveryStarted() => Trace.Add("RecordDeliveryStarted");

        public void RecordDelivery(DeliveryResult delivery, long elapsedMilliseconds) => Trace.Add($"RecordDelivery:delivered={delivery.Delivered}");

        public void ReportDelivery(DeliveryResult delivery, string? language) => Trace.Add("ReportDelivery");

        public List<PolishShortfall> Shortfalls { get; } = [];

        public void ReportDeliveryWithoutPolish(DeliveryResult delivery, string? language, PolishShortfall shortfall) =>
            Shortfalls.Add(shortfall);

        public void ShowEscapeRecoveryFinished(bool undoOffered, bool saved) => Trace.Add($"ShowEscapeRecoveryFinished:undo={undoOffered}");

        public void ReportHistoryNotSaved(DictationSessionId sessionId, AppErrorCode reason) { }
        public void ReportCutShort(DictationSessionId sessionId, AppErrorCode reason) => Trace.Add($"ReportCutShort:{reason}");

        public void ShowHeldStatus(FinalizationReport report) => Trace.Add($"ShowHeldStatus:{report.Outcome}");

        public void RecordDictationCompleted(long waitMilliseconds, DictationTakeOutcome? accepted) => Trace.Add("RecordDictationCompleted");

        // Finalizer effects: only the recovery save is traced; the log lines are the finalizer's own tests' business.
        public void RecordDeterministicProcessingStarted()
        {
        }

        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly)
        {
        }

        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken)
        {
            Trace.Add($"SaveRecovery:{output.Text}");
            return Persistence!.SaveRecoveryTextAsync(output, cancellationToken);
        }

        public SessionPersistence? Persistence { get; set; }

        public void RecordPolishStarted(string providerId)
        {
        }

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds)
        {
        }

        public void RecordPolishRefused() => Trace.Add("PolishRefused");

        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false)
        {
        }

        // Persistence effects.
        public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered) =>
            Trace.Add(undoOffered ? $"ShowPendingRecovery:{record.Text}:undo" : $"ShowPendingRecovery:{record.Text}");

        public void ClearRecoveredText() => Trace.Add("ClearRecovery");

        public void NotifyHistoryChanged() => Trace.Add("HistoryChanged");
    }

    private sealed class FakeEngine(string spoken) : ITranscriptionEngine
    {
        public string EngineId { get; set; } = "whisper";

        public string? DetectedLanguage { get; set; } = "en";

        public AppError? Failure { get; set; }

        public Action? BeforeReturning { get; set; }

        public Task<Transcript> TranscribeAsync(CapturedAudio audio, CancellationToken cancellationToken = default)
        {
            if (Failure is { } failure)
            {
                throw new TranscriptionEngineException(failure);
            }

            BeforeReturning?.Invoke();

            return Task.FromResult(new Transcript(audio.SessionId, spoken, EngineId, DetectedLanguage: DetectedLanguage));
        }
    }

    private sealed class FakeDelivery : ITextDelivery
    {
        public List<TextDeliveryRequest> Requests { get; } = [];

        public List<string>? Trace { get; set; }

        public Func<DictationSessionId, TextDeliveryRequest, DeliveryResult> Answer { get; set; } =
            (id, _) => new DeliveryResult(id, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste);

        public Task<DeliveryResult> DeliverAsync(TextDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Trace?.Add($"Deliver:{request.Text.Text}");
            return Task.FromResult(Answer(request.Text.SessionId, request));
        }
    }

    /// <summary>The paste route's own cleanup and arrival rule, over a clipboard that is a string.</summary>
    private sealed class PasteNothingTakes : ITextDelivery
    {
        public ClipboardCleanupTracker Tracker { get; } = new(new ClipboardBoardOwnership(), TimeProvider.System);

        public string Clipboard { get; private set; } = "the old copy";

        public Task<DeliveryResult> DeliverAsync(TextDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            var text = Clipboard = request.Text.Text;
            Tracker.SchedulePostPaste(new PendingPostPasteCleanup
            {
                Request = new TextCommitRequest(
                    request.Text, request.Text, request.Target, ExpectedContext: null, TextTargetKind.StandardEdit, request.Options),
                EligibleForCheckedMissRetention = true,
                SnapshotPresent = true,
                OwnedSequence = 1,
                FallbackText = text,
                SettleDelay = TimeSpan.Zero,
                SettleFloor = TimeSpan.Zero,
                ObserveArrivalAsync = _ => Task.FromResult((
                    WindowsTextDeliveryPolicy.EvaluateArrivalFromNoText(text, stillTakesNoText: true, null, null), 0)),
                IsSequenceStillOurs = () => true,
                RestoreClipboardAsync = () =>
                {
                    Clipboard = "the old copy";
                    return Task.FromResult((true, false));
                },
                RewriteUnmarkedFallbackAsync = () => Task.FromResult((true, true)),
                OnCompleted = _ => { },
            });
            return Task.FromResult(new DeliveryResult(
                request.Text.SessionId, Delivered: true, ClipboardFallback: false, TextDeliveryRoute.ClipboardPaste));
        }
    }

    private sealed class FakePolishProvider(Func<string, string> answer) : IPolishProvider
    {
        public string ProviderId => "fake";

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PolishResult(request.Input with { Text = answer(request.Input.Text) }, PolishAttemptStatus.Polished));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(RuntimeResourceKind resource, RuntimeWorkloadKind workload, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(Succeeded: true, new NoLease()));

        private sealed class NoLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeRecoveryStore : IRecoveryTextStore
    {
        public Task<RecoveryTextLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Missing));

        public Task<bool> SaveAsync(RecoveryTextRecord record, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class FakeHistoryStore : IHistoryStore
    {
        public List<DictationHistoryEntry> Added { get; } = [];

        /// <summary>The store refuses every write, as one that cannot open its file does.</summary>
        public bool RefuseAdds { get; set; }

        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult(Added, HistoryLoadStatus.Loaded));

        public Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (RefuseAdds)
            {
                return Task.FromResult(new HistoryOperationResult(false));
            }

            Added.Add(entry);
            return Task.FromResult(new HistoryOperationResult(true));
        }

        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HistoryOperationResult(true));
    }

    private sealed class NoStreaming : IStreamingTranscriptionEffects
    {
        public bool LivePreviewEnabled => false;

        public ITranscriptionEngine? Engine => null;

        public IAudioSnapshotSource? Audio => null;
    }

    private sealed class LiveStreaming(ITranscriptionEngine engine, IAudioSnapshotSource audio) : IStreamingTranscriptionEffects
    {
        public bool LivePreviewEnabled => false;

        public ITranscriptionEngine? Engine => engine;

        public IAudioSnapshotSource? Audio => audio;
    }

    private sealed class FixedSnapshot(DictationSessionId sessionId, float[] samples) : IAudioSnapshotSource
    {
        public AudioSnapshot? GetSnapshot(TimeSpan maximumDuration) => new(sessionId, samples, 16_000, 1);
    }

    private sealed class NullLogger : IAppLogger
    {
        public void Write(AppLogEntry entry)
        {
        }
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeTargetProvider(nint window) : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() => new TargetWindowId(window);
    }

    private sealed class SequenceTargetProvider(Func<TargetWindowId?> next) : IForegroundTargetProvider
    {
        public TargetWindowId? CaptureForegroundTarget() => next();
    }

    private sealed class FakeAudioCapture(float[]? samples = null) : IAudioCapture
    {
        private static readonly float[] OneSample = [0.2f];
        private readonly float[] _samples = samples ?? OneSample;
        private DictationSessionId _sessionId;

        public event EventHandler<AudioLevel>? LevelChanged
        {
            add { }
            remove { }
        }

        public bool IsCapturing { get; private set; }

        public Task<AudioOperationResult> StartAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _sessionId = request.SessionId;
            IsCapturing = true;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new CapturedAudio(_sessionId, _samples, SampleRate: 16_000, Channels: 1));
        }

        public Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.FromResult(new AudioOperationResult(Succeeded: true));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
