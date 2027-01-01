using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Pipeline;

/// <summary>Delivers a dictation to the window it was started in, through the target adapter, and keeps the words if it cannot.</summary>
/// <remarks>
/// A FAILURE KEEPS ITS NAME (plan-2 step 13). The adapter names the accessibility failures it
/// expects - a window that vanished, a pattern the control does not support, a COM call Windows
/// refused - and answers them as results, never exceptions. What still throws out of it is one of
/// three things, each answered by its own name: the caller's cancellation
/// (<see cref="TextDeliveryRefusalReason.Cancelled"/>), a disposal under the delivery because the
/// app is leaving (<see cref="TextDeliveryRefusalReason.DeliveryDisposed"/>), or a defect
/// (<see cref="TextDeliveryRefusalReason.DeliveryFaulted"/>, with the stage and the exception's type
/// in <see cref="DeliveryResult.Fault"/>). None of them is relabelled "accessibility unavailable"
/// any more; that name pointed a bug at Windows. In every case the words are kept in
/// <see cref="RecoveryText"/>, nothing is retried, and nothing further is written to the target:
/// a commit that threw may or may not have landed, and a second attempt could double it.
/// </remarks>
public sealed class ContextAwareTextDelivery : ITextDelivery
{
    private static readonly TimeSpan DefaultOracleColdLoadBudget = TimeSpan.FromMilliseconds(250);

    private readonly ITextTargetAdapter _targetAdapter;
    private readonly ISeamCasingOracle _seamCasingOracle;
    private readonly IOsLanguageDetector? _osLanguageDetector;
    private readonly LanguageIdentifier? _languageIdentifier;
    private readonly TimeSpan _oracleColdLoadBudget;
    private readonly ScreenNameStep? _screenNames;
    private readonly Func<TargetWindowId, CancellationToken, Task<TargetWindowId?>>? _reacquire;
    private PendingFullStop? _pendingFullStop;

    public ContextAwareTextDelivery(ITextTargetAdapter targetAdapter)
        : this(targetAdapter, seamCasingOracle: null, osLanguageDetector: null, languageIdentifier: null, oracleColdLoadBudget: null)
    {
    }

    public ContextAwareTextDelivery(
        ITextTargetAdapter targetAdapter,
        ISeamCasingOracle? seamCasingOracle = null,
        IOsLanguageDetector? osLanguageDetector = null,
        LanguageIdentifier? languageIdentifier = null,
        TimeSpan? oracleColdLoadBudget = null,
        ScreenNameStep? screenNames = null,
        Func<TargetWindowId, CancellationToken, Task<TargetWindowId?>>? reacquire = null)
    {
        _screenNames = screenNames;
        _reacquire = reacquire;
        ArgumentNullException.ThrowIfNull(targetAdapter);
        _targetAdapter = targetAdapter;
        _seamCasingOracle = seamCasingOracle ?? SeamCasingOracleRuntime.Shared;
        _osLanguageDetector = osLanguageDetector;
        _languageIdentifier = languageIdentifier;
        _oracleColdLoadBudget = oracleColdLoadBudget ?? DefaultOracleColdLoadBudget;
    }

    public ProcessedText? RecoveryText { get; private set; }

    private DeliveryResult NothingWritten(TextDeliveryRequest request)
    {
        RecoveryText = null;
        return new DeliveryResult(request.Text.SessionId, Delivered: true, ClipboardFallback: false, NothingToWrite: true);
    }

    public async Task<DeliveryResult> DeliverAsync(
        TextDeliveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Every delivery ends the last one's claim; only a write below makes a new one.
        var pendingFullStop = _pendingFullStop;
        _pendingFullStop = null;
        // A take that is only "new line" is written into the box; a copy of a bare break would only replace
        // what the person had copied (#770).
        if (request.Options.CopyInsteadOfPaste &&
            string.IsNullOrWhiteSpace(request.Text.Text) && !EdgeLineBreaks.IsNothing(request.Text.Text))
        {
            return NothingWritten(request);
        }

        if (EdgeLineBreaks.IsNothing(request.Text.Text))
        {
            return new DeliveryResult(
                request.Text.SessionId,
                Delivered: true,
                ClipboardFallback: false);
        }

        RecoveryText = request.Text;

        // A REQUESTED COPY NEEDS NO TARGET, so it is answered before the target is validated, its
        // caret read or the spacing repaired: none of that can refuse it, bring another window to the
        // front, or change the words - the clipboard gets what was said, "hello" and not "hello ".
        if (request.Options.CopyInsteadOfPaste)
        {
            TextCommitResult copied;
            try
            {
                copied = await _targetAdapter
                    .CopyOnlyAsync(request.Text, request.Options.ExcludeFromClipboardHistory, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (IsNamed(exception))
            {
                return Stopped(request, DeliveryStage.Copy, exception, cancellationToken);
            }

            if (copied.Delivered || copied.ClipboardFallback)
            {
                RecoveryText = null;
            }

            // THE ROUTE TRAVELS WITH THE RESULT, because the route is the only thing that says
            // WHERE the text went. Dropping it left a requested copy indistinguishable from an
            // ordinary paste at the one place that speaks to the user, so the notice read "Pasted
            // safely" over a delivery that pasted nothing.
            return new DeliveryResult(
                request.Text.SessionId,
                copied.Delivered,
                copied.ClipboardFallback,
                copied.Route,
                copied.RefusalReason);
        }

        if (!request.Target.IsValid)
        {
            return new DeliveryResult(
                request.Text.SessionId,
                Delivered: false,
                ClipboardFallback: false,
                RefusalReason: TextDeliveryRefusalReason.TargetUnavailable);
        }

        if (request.Options.RemoteDesktopPasteMode == RemoteDesktopPasteMode.Off &&
            RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(request.Target.ProcessName))
        {
            // What is pasted there by hand may run in a remote terminal.
            var remoteText = request.Text with { Text = EdgeLineBreaks.Keep(request.Text.Text, TextEdges.None) };
            if (EdgeLineBreaks.IsNothing(remoteText.Text))
            {
                return NothingWritten(request);
            }

            TextCommitResult remoteCopied;
            try
            {
                remoteCopied = await _targetAdapter.CommitAsync(
                    new TextCommitRequest(
                        remoteText,
                        remoteText,
                        request.Target,
                        ExpectedContext: null,
                        TextTargetKind.Unknown,
                        request.Options,
                        ForcedRefusalReason: TextDeliveryRefusalReason.RemoteDesktopTarget),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsNamed(exception))
            {
                return Stopped(request, DeliveryStage.Commit, exception, cancellationToken);
            }

            if (remoteCopied.Delivered || remoteCopied.ClipboardFallback)
            {
                RecoveryText = null;
            }

            return new DeliveryResult(
                request.Text.SessionId,
                remoteCopied.Delivered,
                remoteCopied.ClipboardFallback,
                remoteCopied.Route,
                remoteCopied.RefusalReason,
                ClipboardRestored: remoteCopied.ClipboardRestored,
                ClipboardUncertain: remoteCopied.ClipboardUncertain,
                ArrivalStatus: remoteCopied.ArrivalStatus,
                ArrivalElapsedMilliseconds: remoteCopied.ArrivalElapsedMilliseconds,
                ClipboardCleanupPending: remoteCopied.ClipboardCleanupPending,
                RemoteDesktopAppName: remoteCopied.RemoteDesktopAppName
                    ?? RemoteDesktopTargetCatalog.DescribeAppName(request.Target.ProcessName));
        }

        TargetContextResult capture;
        try
        {
            // A WINDOW REMEMBERED WITHOUT ITS FIELD is brought back first, and the field in focus there is taken.
            // One that does not come back is still asked below, so the refusal names the real reason.
            if (request.Options.IsExplicitHistoryPaste && request.Target.FocusedElementId is null && _reacquire is not null)
            {
                var reacquired = await _reacquire(request.Target, cancellationToken).ConfigureAwait(false);
                request = request with { Target = reacquired ?? request.Target };
            }

            capture = await _targetAdapter.CaptureContextAsync(
                request.Target,
                request.Options,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsNamed(exception))
        {
            return Stopped(request, DeliveryStage.ContextCapture, exception, cancellationToken);
        }

        // THE TARGET'S REFUSAL TRAVELS WITH THE COMMIT. An elevated, protected or changed target is
        // named here from the context capture and handed to the adapter, which then leaves the target
        // alone and puts the text on the clipboard - the same road every refused paste takes. (Copy-
        // only, the person's own choice, took its own early branch above; it does not come through here.)
        var forcedRefusal = RefusalFor(capture);
        // EDGE BREAKS ONLY WHERE THE BOX TAKES THEM (#770). In a terminal a break runs the line, a one-line box
        // can drop the whole take for a break at its start, and a box that was not read gets none.
        var words = request.Text with
        {
            Text = EdgeLineBreaks.Keep(request.Text.Text, capture.Context?.KeptEdgeBreaks ?? TextEdges.None),
        };
        if (EdgeLineBreaks.IsNothing(words.Text) ||
            (string.IsNullOrWhiteSpace(words.Text) && forcedRefusal != TextDeliveryRefusalReason.None))
        {
            return NothingWritten(request);
        }
        var repairContext = capture.Status == TargetContextStatus.Available && !request.SnippetExpanded
            ? capture.Context
            : null;
        var surroundingText = repairContext is { HasTextContext: true }
            ? string.Concat(repairContext.Left, " ", repairContext.Right).Trim()
            : string.Empty;
        var engineDetectsLanguage = request.EngineDetectsLanguage ?? !string.IsNullOrWhiteSpace(request.LanguageCode);
        var resolution = DictationLanguageResolver.Resolve(
            new LanguageEvidence(
                request.LockedLanguageCode,
                engineDetectsLanguage,
                request.LanguageCode),
            request.Text.Text,
            surroundingText,
            identifyTextOnAllPaths: false,
            osDetector: _osLanguageDetector,
            identifier: _languageIdentifier);

        var effectiveOracle = _seamCasingOracle;
        if (_seamCasingOracle is SeamCasingOracleRuntime runtime)
        {
            if (request.Options.SmartInsertionEnabled &&
                repairContext is { HasTextContext: true } &&
                SeamCasingPolicies.NormalizeBaseCode(resolution.Language) is { } baseLanguage &&
                SeamCasingPolicies.PolicyFor(baseLanguage) is not null &&
                !runtime.IsLanguageReady(baseLanguage))
            {
                try
                {
                    await runtime
                        .WaitForLanguageReadyAsync(baseLanguage, _oracleColdLoadBudget, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (IsNamed(exception))
                {
                    return Stopped(request, DeliveryStage.ContextCapture, exception, cancellationToken);
                }
            }

            effectiveOracle = runtime.NonBlockingOracle;
        }

        // A TAKE THAT EXPANDED A SNIPPET IS NOT REPAIRED. Handing the repair no context is its whole
        // bypass - with none it returns the fallback payload - so it needs no branch of its own. The
        // capture still runs: its refusals (a protected field, an elevated or changed window) and the
        // target facts the commit routes on are about WHERE the words go, not what they say.
        var repair = CursorInsertionRepair.Apply(
            words,
            repairContext,
            resolution.Language,
            request.ProtectedWords,
            request.Options.SmartInsertionEnabled,
            effectiveOracle);
        // THE LAST TAKE'S FULL STOP, left off by Casual mode, goes back in front of this one (macOS #5556). Only
        // into the box: the clipboard copy and History keep this take's own words.
        var join = request.Casual is not null &&
            request.Options.SmartInsertionEnabled &&
            forcedRefusal == TextDeliveryRefusalReason.None &&
            repairContext is not null &&
            pendingFullStop?.IsStillBefore(repairContext) == true
                ? CursorInsertionRepair.JoinAfterFullStop(
                    words, repairContext, pendingFullStop.Mark, resolution.Language, request.ProtectedWords, effectiveOracle)
                : null;
        repair = join?.Repair ?? repair;
        if (cancellationToken.IsCancellationRequested)
        {
            return Stopped(
                request,
                DeliveryStage.Commit,
                new OperationCanceledException(cancellationToken),
                cancellationToken,
                repair.Disposition,
                repair.LowercasedFirst,
                repair.CaseDecision,
                repair.CandidateDeletesDictatedText);
        }

        // WHAT THE SCREEN CHANGES goes into this box only; the clipboard copy and History keep the words as said.
        var (shaped, nameToLearn) = forcedRefusal == TextDeliveryRefusalReason.None
            ? await ShapeFromScreenAsync(request, repairContext, resolution, repair.Insertion.Text, cancellationToken)
                .ConfigureAwait(false)
            : (null, null);
        if (cancellationToken.IsCancellationRequested)
        {
            return Stopped(
                request,
                DeliveryStage.Commit,
                new OperationCanceledException(cancellationToken),
                cancellationToken,
                repair.Disposition,
                repair.LowercasedFirst,
                repair.CaseDecision,
                repair.CandidateDeletesDictatedText);
        }

        // THE BOX'S OWN FORM OF A BREAK is written, and it is what correction learning then watches (#786).
        // The clipboard copy of a refused take keeps the breaks as they were said.
        var insertion = repair.Insertion with
        {
            Text = LineBreakForms.Apply(
                shaped?.Text ?? repair.Insertion.Text, capture.Context?.LineBreaks ?? LineBreakForm.AsWritten),
        };
        var written = insertion with { Text = join?.Lead + insertion.Text };
        var targetKind = capture.Context?.TargetKind ?? TextTargetKind.Unknown;
        TextCommitResult commit;
        try
        {
            commit = await _targetAdapter.CommitAsync(
                new TextCommitRequest(
                    written,
                    repair.Fallback,
                    request.Target,
                    capture.Status != TargetContextStatus.Available ? null
                        : join is null ? capture.Context
                        : capture.Context! with { StaysOnLine = true },
                    targetKind,
                    request.Options,
                    forcedRefusal,
                    repair.CandidateDeletesDictatedText,
                    ScreenShaped: shaped?.Changed == true || join is not null,
                    ReplacedSpaces: join?.ReplacedSpaces ?? 0),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsNamed(exception))
        {
            return Stopped(
                request,
                DeliveryStage.Commit,
                exception,
                cancellationToken,
                repair.Disposition,
                repair.LowercasedFirst,
                repair.CaseDecision,
                repair.CandidateDeletesDictatedText);
        }

        // Only line breaks, refused late: nothing was written and nothing is on the clipboard (#770).
        if (string.IsNullOrWhiteSpace(words.Text) && !commit.Delivered && !commit.ClipboardFallback)
        {
            return NothingWritten(request);
        }

        if (commit.Delivered || commit.ClipboardFallback)
        {
            RecoveryText = null;
        }

        if (commit is { Delivered: true, Route: TextDeliveryRoute.ClipboardPaste or TextDeliveryRoute.UiAutomationValue } &&
            repairContext is not null)
        {
            _pendingFullStop = PendingFullStop.After(
                request.Casual?.LeftOffMark,
                repairContext,
                repairContext.Left[..^(join?.ReplacedSpaces ?? 0)],
                written.Text);
        }

        return new DeliveryResult(
            request.Text.SessionId,
            commit.Delivered,
            commit.ClipboardFallback,
            commit.Route,
            commit.RefusalReason,
            repair.Disposition,
            commit.ClipboardRestored,
            ClipboardUncertain: commit.ClipboardUncertain,
            ArrivalStatus: commit.ArrivalStatus,
            ArrivalElapsedMilliseconds: commit.ArrivalElapsedMilliseconds,
            DeliveredText: commit.Delivered ? insertion.Text : null,
            LowercasedFirst: repair.LowercasedFirst,
            CaseDecision: repair.CaseDecision,
            CandidateDeletesDictatedText: repair.CandidateDeletesDictatedText,
            ClipboardCleanupPending: commit.ClipboardCleanupPending,
            PasteKeys: commit.PasteKeys,
            PasteStopped: commit.PasteStopped,
            RemoteDesktopAppName: commit.RemoteDesktopAppName
                ?? (commit.RefusalReason == TextDeliveryRefusalReason.RemoteDesktopTarget
                    ? RemoteDesktopTargetCatalog.DescribeAppName(request.Target.ProcessName)
                    : null),
            ScreenSpellingApplied: commit.Delivered && shaped?.SpellingChanged == true,
            ScreenNameToLearn: commit.Delivered ? nameToLearn : null)
        {
            LaterArrival = commit.LaterArrival,
        };
    }

    /// <summary>
    /// The text with what the screen changes in it, or null. Only for the box that was read, in the window the
    /// take started in; a snippet, or a box that was not read, is left as said.
    /// </summary>
    private async Task<(ScreenShape? Shape, ScreenNamePair? ToLearn)> ShapeFromScreenAsync(
        TextDeliveryRequest request,
        CaretContext? context,
        DictationLanguageResolution resolution,
        string text,
        CancellationToken cancellationToken)
    {
        if (request.Screen is not { } take ||
            context is null ||
            take.Target.Value != request.Target.Value ||
            take.Target.ProcessId != request.Target.ProcessId ||
            take.FocusedElementId.Length == 0 ||
            // A classic Windows box adds its window handle after the element's own id.
            context.FocusedElementId.Split('|')[0] != take.FocusedElementId)
        {
            return (null, null);
        }

        var spoken = request.LockedLanguageCode ?? resolution.LearnLanguage ?? resolution.Language;
        var spellNames = !resolution.EnglishVeto &&
            (spoken is null || SeamCasingPolicies.NormalizeBaseCode(spoken) == "en");
        EmailLanguage? layout = EmailEnvelope.TryLanguage(
            request.LockedLanguageCode ?? resolution.Language ?? resolution.LearnLanguage, out var found)
            ? found
            : null;
        // An end that could not be read counts as the middle of a line.
        var startsLine = context.HasTextContext &&
            (context.Left.Length == 0 ? context.LeftReachedDocumentStart : context.Left[^1] is '\n' or '\r');
        var endsLine = context.HasTextContext &&
            (context.Right.Length == 0 ? context.RightReachedDocumentEnd : context.Right[0] is '\n' or '\r');
        try
        {
            // File names first, then code names, then the other names: a place that is taken stays taken.
            var files = spellNames
                ? ScreenShaping.FileNames(text, take, request.TextBeforePolish, request.SavedWords)
                : [];
            var names = spellNames && _screenNames is not null
                ? await _screenNames.FindAsync(
                    text,
                    take,
                    request.SavedWords,
                    [.. files.Select(edit => edit.Span)],
                    CodingApps.Contains(request.Target.ProcessName),
                    CodingApps.ShowsCode(request.Target.ProcessName)
                        ? new ScreenCodeRequest(request.TextBeforePolish)
                        : null,
                    request.TextBeforePolish,
                    cancellationToken).ConfigureAwait(false)
                : null;
            var shape = ScreenShaping.Apply(
                text, [.. files, .. names?.Edits ?? []], take.IsMailBody, layout, startsLine, endsLine);
            return (shape, names?.ToLearn is { } edit ? new ScreenNamePair(edit.Heard, edit.Shown) : null);
        }
        catch (Exception exception) when (IsNamed(exception))
        {
            // A limb: the take goes in as said.
            return (null, null);
        }
    }

    private static TextDeliveryRefusalReason RefusalFor(TargetContextResult capture) =>
        capture.RefusalReason != TextDeliveryRefusalReason.None
            ? capture.RefusalReason
            : capture.Status switch
            {
                TargetContextStatus.Available => TextDeliveryRefusalReason.None,
                TargetContextStatus.TargetUnavailable => TextDeliveryRefusalReason.TargetUnavailable,
                TargetContextStatus.TargetChanged => TextDeliveryRefusalReason.TargetChanged,
                TargetContextStatus.Protected => TextDeliveryRefusalReason.ProtectedField,
                TargetContextStatus.Elevated => TextDeliveryRefusalReason.ElevatedTarget,
                _ => TextDeliveryRefusalReason.AccessibilityUnavailable,
            };

    /// <summary>Whether an exception out of the adapter is one this delivery answers by name; the process-ending ones are left alone.</summary>
    private static bool IsNamed(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException);

    /// <summary>The result for a delivery an exception stopped: the words kept, the failure named, nothing retried.</summary>
    private static DeliveryResult Stopped(
        TextDeliveryRequest request,
        DeliveryStage stage,
        Exception exception,
        CancellationToken cancellationToken,
        CursorRepairDisposition disposition = CursorRepairDisposition.FallbackPayload,
        bool lowercasedFirst = false,
        CaseRepairDecision caseDecision = CaseRepairDecision.None,
        bool candidateDeletesDictatedText = false)
    {
        // THE CALLER'S CANCELLATION IS CANCELLATION; ANY OTHER OperationCanceledException IS A DEFECT,
        // because nothing else was asked to stop. A disposal is the app leaving. Everything else is a
        // bug, named by its stage and type so it can be found without the words.
        var (reason, fault) = exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested =>
                (TextDeliveryRefusalReason.Cancelled, (DeliveryFault?)null),
            ObjectDisposedException => (TextDeliveryRefusalReason.DeliveryDisposed, DeliveryFault.Of(stage, exception)),
            _ => (TextDeliveryRefusalReason.DeliveryFaulted, DeliveryFault.Of(stage, exception)),
        };
        return new DeliveryResult(
            request.Text.SessionId,
            Delivered: false,
            ClipboardFallback: false,
            RefusalReason: reason,
            RepairDisposition: disposition,
            Fault: fault,
            LowercasedFirst: lowercasedFirst,
            CaseDecision: caseDecision,
            CandidateDeletesDictatedText: candidateDeletesDictatedText);
    }
}
