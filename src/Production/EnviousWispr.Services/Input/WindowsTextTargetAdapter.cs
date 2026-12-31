using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace EnviousWispr.Services.Input;

public sealed class WindowsTextTargetAdapter : ITextTargetAdapter, IDisposable
{
    private static readonly TimeSpan TargetActivationTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ArrivalPollInterval = TimeSpan.FromMilliseconds(35);
    private static readonly TimeSpan ArrivalSilentPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ArrivalFastPollWindow = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan HeldKeyPollInterval = TimeSpan.FromMilliseconds(15);
    internal static readonly TimeSpan HeldKeyLimit = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _automationGate = new(1, 1);
    private readonly PasteRevealPatience _revealPatience = new();
    private readonly IAppLogger? _logger;
    private readonly Action? _notifyRetainedPaste;
    private readonly ClipboardBoardOwnership _boardOwnership;
    private readonly ClipboardCleanupTracker _cleanupTracker;
    private readonly TimeProvider _clock;
    private readonly PasteKeyGate? _keyGate;
    private int _arrivalProbeInFlight;

    public WindowsTextTargetAdapter()
        : this(logger: null)
    {
    }

    public WindowsTextTargetAdapter(
        IAppLogger? logger,
        Action? notifyRetainedPaste = null,
        TimeProvider? clock = null,
        ClipboardBoardOwnership? boardOwnership = null,
        PasteKeyGate? keyGate = null)
    {
        _keyGate = keyGate;
        _logger = logger;
        _notifyRetainedPaste = notifyRetainedPaste;
        _boardOwnership = boardOwnership ?? ClipboardBoardOwnership.Shared;
        _clock = clock ?? TimeProvider.System;
        _cleanupTracker = new ClipboardCleanupTracker(_boardOwnership, _clock);
    }

    public bool HasPendingCleanup => _cleanupTracker.HasPendingCleanup;

    public Task PreemptPendingCleanupAsync(CancellationToken cancellationToken = default) =>
        _cleanupTracker.PreemptAsync(cancellationToken);

    public Task<bool> DrainPendingCleanupAsync(TimeSpan timeout) =>
        _cleanupTracker.DrainAsync(timeout);

    public void Dispose()
    {
        _ = _cleanupTracker.PreemptAsync(CancellationToken.None);
        _automationGate.Dispose();
    }

    public Task<TextCommitResult> CopyOnlyAsync(
        ProcessedText text,
        bool keepOutOfHistory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WindowsClipboardPaste.CopyRequestedAsync(text.Text, keepOutOfHistory, cancellationToken, _boardOwnership);
    }

    public async Task<TargetContextResult> CaptureContextAsync(
        TargetWindowId target,
        TextDeliveryOptions options,
        CancellationToken cancellationToken = default)
    {
        var (result, _) = await CaptureContextWithFocusAsync(
            target,
            options,
            activate: true,
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<(TargetContextResult Result, FocusedElementFacts? Focus)> CaptureContextWithFocusAsync(
        TargetWindowId target,
        TextDeliveryOptions options,
        bool activate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        try
        {
            await _automationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await Task.Run(
                    () => CaptureContextWithFocus(target, options, activate),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _automationGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsExpectedAutomationFailure(exception))
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.AccessibilityUnavailable,
                    RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                null);
        }
    }

    /// <summary>
    /// Asks the focused app for its selection with a synthetic Copy, and puts the clipboard back.
    /// </summary>
    /// <remarks>
    /// For apps that publish no selection. The outcome says why nothing came back where the person can act on it.
    /// </remarks>
    public static Task<SelectionRead> TryReadSelectionWithCopyAsync(
        TargetWindowId target,
        Func<bool> stillWanted,
        CancellationToken cancellationToken) =>
        WindowsClipboardPaste.ReadSelectionFromAsync(target, stillWanted, cancellationToken, ClipboardBoardOwnership.Shared);

    public async Task<TextCommitResult> CommitAsync(
        TextCommitRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Options);
        ValidateOptions(request.Options);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.ForcedRefusalReason != TextDeliveryRefusalReason.None)
        {
            var forcedCopy = await WindowsClipboardPaste.CopyOnlyAsync(
                request.FallbackText.Text,
                request.ForcedRefusalReason,
                cancellationToken,
                _boardOwnership).ConfigureAwait(false);
            return request.ForcedRefusalReason == TextDeliveryRefusalReason.RemoteDesktopTarget
                ? forcedCopy with
                {
                    RemoteDesktopAppName = RemoteDesktopTargetCatalog.DescribeAppName(ResolveProcessName(request.Target)),
                }
                : forcedCopy;
        }

        if (request.ExpectedContext is null)
        {
            return await WindowsClipboardPaste.CopyOnlyAsync(
                request.FallbackText.Text,
                TextDeliveryRefusalReason.AccessibilityUnavailable,
                cancellationToken,
                _boardOwnership).ConfigureAwait(false);
        }

        var verifyCaretText = WindowsTextDeliveryPolicy.ShouldCheckCaretTextUnchanged(
            request.ExpectedContext,
            request.CandidateDeletesDictatedText);
        var (current, focus) = await CaptureContextWithFocusAsync(
            request.Target,
            request.Options,
            activate: true,
            cancellationToken).ConfigureAwait(false);
        if (current.Status != TargetContextStatus.Available ||
            current.Context is null ||
            !CaretUnchanged(
                request.ExpectedContext,
                current.Context,
                checkCaretTextUnchanged: verifyCaretText))
        {
            return await WindowsClipboardPaste.CopyOnlyAsync(
                request.FallbackText.Text,
                RevalidationRefusal(current),
                cancellationToken,
                _boardOwnership).ConfigureAwait(false);
        }

        var currentContext = current.Context;

        // A first read that ran out of time has no text to hold the field to, so this read does from here on (#713).
        if (request.ExpectedContext.TextUnread)
        {
            request = request with { ExpectedContext = currentContext };
            verifyCaretText = WindowsTextDeliveryPolicy.ShouldCheckCaretTextUnchanged(
                currentContext,
                request.CandidateDeletesDictatedText);
        }

        var commitRule = ResolveTargetPolicy(
            request.Target,
            elementClassName: focus?.ClassName ?? currentContext.ElementClassName,
            isControlEdit: focus?.IsControlEdit ?? currentContext.IsControlEdit ?? (currentContext.TargetKind == TextTargetKind.StandardEdit));

        if (CanUseDirectValueWrite(currentContext, request, commitRule))
        {
            var direct = TryDirectValueWrite(request, currentContext);
            if (direct is not null)
            {
                if (direct.Delivered)
                {
                    return direct;
                }

                if (direct.RefusalReason == TextDeliveryRefusalReason.DirectWriteUnverified)
                {
                    return direct;
                }
            }
        }

        var policyRefusal = CompatibilityRefusal(request.TargetKind, request.Text.Text);
        if (policyRefusal != TextDeliveryRefusalReason.None)
        {
            return await WindowsClipboardPaste.CopyOnlyAsync(
                request.FallbackText.Text,
                policyRefusal,
                cancellationToken,
                _boardOwnership).ConfigureAwait(false);
        }

        // KEYS STILL DOWN (#499): the paste waits for them instead of refusing, and asks about the field again after.
        uint noted = 0;
        if (_keyGate is not null && WindowsTargetWindowNative.AnyInputKeyHeld() &&
            _keyGate.BeginWait(request.Text.SessionId) is { } keyWait)
        {
            using (keyWait)
            {
                var started = _clock.GetTimestamp();
                noted = await WindowsClipboardPaste.SettledSequenceAsync(_boardOwnership, cancellationToken).ConfigureAwait(false);
                var ended = await SettleHeldKeysAsync(
                    keyWait,
                    WindowsTargetWindowNative.AnyInputKeyHeld,
                    () => ReadFrontWindow(request.Target),
                    async () =>
                    {
                        // LOOKS ONLY: a window the person has left is never brought back to the front.
                        var (now, _) = await CaptureContextWithFocusAsync(request.Target, request.Options, activate: false, cancellationToken).ConfigureAwait(false);
                        return now.Status == TargetContextStatus.Available && now.Context is not null &&
                            CaretUnchanged(request.ExpectedContext, now.Context, checkCaretTextUnchanged: verifyCaretText)
                                ? TextDeliveryRefusalReason.None
                                : RevalidationRefusal(now);
                    },
                    reason => WindowsClipboardPaste.CopyUnlessCopiedSinceAsync(
                        request.FallbackText.Text, reason, noted, _boardOwnership, cancellationToken),
                    _clock,
                    cancellationToken).ConfigureAwait(false);
                _logger?.Write(new AppLogEntry(
                    _clock.GetUtcNow(),
                    AppEventCode.TextDeliveryWaitedForKeys,
                    ElapsedMilliseconds: (long)_clock.GetElapsedTime(started).TotalMilliseconds));
                if (ended is not null)
                {
                    return ended;
                }
            }
        }

        var processName = ResolveProcessName(request.Target);
        var isRemoteDesktopSend = !request.Options.CopyInsteadOfPaste &&
            request.Options.RemoteDesktopPasteMode == RemoteDesktopPasteMode.SendCtrlV &&
            RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(processName);
        var keystroke = isRemoteDesktopSend
            ? PasteKeystrokeKind.CtrlV
            : ResolveCommitKeystroke(currentContext, commitRule);
        // A bare line break never takes the place of what the person had copied (#770).
        var restoreClipboard = !isRemoteDesktopSend &&
            (request.Options.RestoreClipboardAfterPaste || string.IsNullOrWhiteSpace(request.FallbackText.Text));
        var settleFloor = TimeSpan.FromMilliseconds(commitRule.MinimumPasteSettleMilliseconds);
        var settleDelay = _revealPatience.GetSettleDelay(processName, settleFloor);
        var dispatchToken = _revealPatience.RecordDispatch(processName);
        Stopwatch? dispatchedWatch = null;

        var dispatch = await WindowsClipboardPaste.PasteDeferredRestoreAsync(
            WindowsTextDeliveryPolicy.PasteText(request.Text.Text, focus?.ClassName ?? currentContext.ElementClassName),
            request.FallbackText.Text,
            restoreClipboard,
            keystroke,
            () => GuardedPreflight(() => PreflightInput(
                request.Target,
                request.ExpectedContext,
                request.Options,
                verifyCaretText)),
            cancellationToken,
            onPasteDispatched: () => dispatchedWatch = Stopwatch.StartNew(),
            boardOwnership: _boardOwnership,
            // Text shaped from the screen is never kept in clipboard history.
            excludeFromClipboardHistory: request.Options.ExcludeFromClipboardHistory || request.ScreenShaped,
            noted: noted,
            replacedSpaces: request.ReplacedSpaces).ConfigureAwait(false);

        if (!dispatch.Result.Delivered || dispatch.Result.Route != TextDeliveryRoute.ClipboardPaste)
        {
            return dispatch.Result;
        }

        if (isRemoteDesktopSend)
        {
            return dispatch.Result with
            {
                ClipboardCleanupPending = false,
                RemoteDesktopAppName = RemoteDesktopTargetCatalog.DescribeAppName(processName),
            };
        }

        // Schedule settle delay + UIA arrival observation (ahead of conditional GiveBack) asynchronously
        // so CommitAsync returns promptly after SendInput while tracking cleanup for preemption & shutdown.
        var eligibleForRetention = !isRemoteDesktopSend &&
            request.ExpectedContext is { IsScreenDerived: false } &&
            request.TargetKind != TextTargetKind.Terminal;
        // The arrival is read after this call returns; whoever needs it (a name to learn) can wait for it.
        var laterArrival = new TaskCompletionSource<PasteArrivalStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cleanupTracker.SchedulePostPaste(new PendingPostPasteCleanup
        {
            Request = request,
            EligibleForCheckedMissRetention = eligibleForRetention,
            SnapshotPresent = dispatch.Snapshot is not null,
            OwnedSequence = dispatch.OwnedSequence,
            FallbackText = dispatch.FallbackText,
            SettleDelay = settleDelay,
            SettleFloor = settleFloor,
            DispatchedWatch = dispatchedWatch,
            DispatchToken = dispatchToken,
            ObserveArrivalAsync = token => ObserveArrivalSafelyAsync(
                request,
                dispatchedWatch,
                dispatchToken,
                settleFloor,
                token),
            IsSequenceStillOurs = () =>
                dispatch.OwnedSequence is { } seq && WindowsClipboardPaste.IsSequenceMatch(seq),
            RestoreClipboardAsync = () =>
                dispatch.Snapshot is not null && dispatch.OwnedSequence is { } seq
                    ? WindowsClipboardPaste.RestoreSnapshotOnStaAsync(dispatch.Snapshot, seq, CancellationToken.None)
                    : Task.FromResult((false, false)),
            RewriteUnmarkedFallbackAsync = () =>
                dispatch.OwnedSequence is { } seq
                    ? WindowsClipboardPaste.RewriteUnmarkedWhileOursOnStaAsync(dispatch.FallbackText, seq, CancellationToken.None)
                    : Task.FromResult((false, false)),
            ReplaceScreenTextAsync = request.ScreenShaped && dispatch.OwnedSequence is { } shapedSequence
                ? () => WindowsClipboardPaste.RewriteTransientWhileOursOnStaAsync(
                    dispatch.FallbackText, request.Options.ExcludeFromClipboardHistory, shapedSequence, CancellationToken.None)
                : null,
            OnCompleted = outcome =>
            {
                laterArrival.TrySetResult(outcome.ArrivalStatus);
                RecordDeferredCleanupOutcome(request, outcome, snapshotPresent: dispatch.Snapshot is not null);
            },
        });

        return dispatch.Result with { LaterArrival = laterArrival.Task };
    }

    /// <summary>What is in front, as a wait for held keys reads it.</summary>
    internal enum FrontWindow
    {
        Target,
        Other,
        None,
    }

    private static FrontWindow ReadFrontWindow(TargetWindowId target) =>
        WindowsTargetWindowNative.CurrentForegroundWindow() == 0 ? FrontWindow.None
        : WindowsTargetWindowNative.IsSameForegroundWindowAndProcess(target) ? FrontWindow.Target
        : FrontWindow.Other;

    /// <summary>Waits out held keys for one paste: null to go on and paste, otherwise how the delivery ended. Ref: #499.</summary>
    /// <remarks>
    /// EVERY ENDING THAT WRITES CLAIMS THE WRITE FIRST, so a stop (Escape, the record key, lock, sleep, quit) that
    /// got there first leaves the clipboard untouched. NO FRONT WINDOW is a locked or secure desktop, where keys
    /// read as up: nothing is pasted or copied on its word.
    /// </remarks>
    internal static async Task<TextCommitResult?> SettleHeldKeysAsync(
        PasteKeyGate.PasteKeyWait wait,
        Func<bool> keyHeld,
        Func<FrontWindow> frontWindow,
        Func<Task<TextDeliveryRefusalReason>> recheckField,
        Func<TextDeliveryRefusalReason, Task<TextCommitResult>> copyUnlessCopied,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        TextDeliveryRefusalReason refusal;
        while (true)
        {
            if (wait.IsStopped)
            {
                return Held(TextDeliveryRefusalReason.Cancelled);
            }

            var held = keyHeld();
            var front = frontWindow();
            if (front == FrontWindow.Other)
            {
                refusal = TextDeliveryRefusalReason.TargetChanged;
                break;
            }

            if (!held || clock.GetElapsedTime(started) >= HeldKeyLimit)
            {
                if (front == FrontWindow.None)
                {
                    return Held(TextDeliveryRefusalReason.TargetUnavailable);
                }

                refusal = held ? TextDeliveryRefusalReason.InputStateUnsafe : await recheckField().ConfigureAwait(false);
                break;
            }

            await Task.Delay(HeldKeyPollInterval, clock, cancellationToken).ConfigureAwait(false);
        }

        if (!wait.TryClaimWrite())
        {
            return Held(TextDeliveryRefusalReason.Cancelled);
        }

        return refusal == TextDeliveryRefusalReason.None ? null : await copyUnlessCopied(refusal).ConfigureAwait(false);

        static TextCommitResult Held(TextDeliveryRefusalReason reason) =>
            new(TextDeliveryRoute.None, Delivered: false, ClipboardFallback: false, ClipboardRestored: false, reason, PasteStopped: true);
    }

    private async Task<(PasteArrivalStatus Status, int ElapsedMilliseconds)> ObserveArrivalSafelyAsync(
        TextCommitRequest request,
        Stopwatch? dispatchedWatch,
        PasteRevealPatience.DispatchToken? dispatchToken,
        TimeSpan settleFloor,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ObserveArrivalAsync(
                request,
                dispatchedWatch,
                dispatchToken,
                settleFloor,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            var elapsedMs = dispatchedWatch is { } w
                ? (int)Math.Min(int.MaxValue, w.ElapsedMilliseconds)
                : 0;
            return (PasteArrivalStatus.Unreadable, elapsedMs);
        }
    }

    private void RecordDeferredCleanupOutcome(TextCommitRequest request, ClipboardCleanupOutcome outcome, bool snapshotPresent)
    {
        var now = DateTimeOffset.UtcNow;
        var arrivalEvent = outcome.ArrivalStatus switch
        {
            PasteArrivalStatus.Confirmed => (AppEventCode?)AppEventCode.TextDeliveryArrivalConfirmed,
            PasteArrivalStatus.NotObserved => AppEventCode.TextDeliveryArrivalNotObserved,
            PasteArrivalStatus.Unreadable => AppEventCode.TextDeliveryArrivalUnreadable,
            PasteArrivalStatus.BudgetExhausted => AppEventCode.TextDeliveryArrivalTimedOut,
            PasteArrivalStatus.TargetNotResponding => AppEventCode.TextDeliveryTargetNotResponding,
            _ => null,
        };
        if (arrivalEvent is { } arrivalCode)
        {
            _logger?.Write(new AppLogEntry(
                now,
                arrivalCode,
                AppFailureCategory.None,
                outcome.ArrivalElapsedMilliseconds));
        }

        // No notice: the Ctrl+V is still waiting in that program, and pasting again would give the words twice.
        if (outcome.ArrivalStatus == PasteArrivalStatus.TargetNotResponding && outcome.RetainedOnClipboard)
        {
            return;
        }

        if (outcome.RetainedOnClipboard)
        {
            _logger?.Write(new AppLogEntry(
                now,
                AppEventCode.TextDeliveryClipboardFallback,
                AppFailureCategory.TextDelivery));
            _notifyRetainedPaste?.Invoke();
            return;
        }

        // With nothing kept there is nothing to give back, and the delivery already said so (#646).
        if (!request.Options.RestoreClipboardAfterPaste || !snapshotPresent || outcome.Preempted)
        {
            return;
        }

        if (outcome.ClipboardUncertain)
        {
            _logger?.Write(new AppLogEntry(
                now,
                AppEventCode.TextDeliveryClipboardNotRestored,
                AppFailureCategory.TextDelivery));
        }
        else if (!outcome.ClipboardRestored)
        {
            _logger?.Write(new AppLogEntry(
                now,
                AppEventCode.TextDeliveryClipboardRestoreDeclined));
        }
    }

    private async Task<(PasteArrivalStatus Status, int ElapsedMilliseconds)> ObserveArrivalAsync(
        TextCommitRequest request,
        Stopwatch? dispatchedWatch,
        PasteRevealPatience.DispatchToken? dispatchToken,
        TimeSpan settleFloor,
        CancellationToken cancellationToken)
    {
        var contextWindow = Math.Max(request.Options.ContextWindowCharacters, request.Text.Text.Length + 64);
        var previousLeft = request.ExpectedContext?.HasTextContext == true ? request.ExpectedContext.Left : null;
        var previousValue = request.ExpectedContext?.BaselineValue;

        var cannotSayNotThere = CannotSayNotThere(
            ResolveProcessName(request.Target), request.ExpectedContext is { TakesNoText: true });
        Func<TimeSpan> sinceDispatch = dispatchedWatch is { } watch
            ? () => watch.Elapsed
            : StartElapsed(_clock);
        var firstRead = true;
        var confirmedOnFirstRead = false;

        var (status, targetWasSilent) = await WatchArrivalAsync(
            () =>
            {
                if (Interlocked.CompareExchange(ref _arrivalProbeInFlight, 1, 0) != 0)
                {
                    return null;
                }

                var first = firstRead;
                firstRead = false;
                return Task.Run(() =>
                {
                    try
                    {
                        var read = ObserveArrivalOnce(request, contextWindow, previousLeft, previousValue);
                        confirmedOnFirstRead |= first && read == PasteArrivalStatus.Confirmed;
                        return cannotSayNotThere && read == PasteArrivalStatus.NotObserved
                            ? PasteArrivalStatus.Unreadable
                            : read;
                    }
                    catch (Exception exception) when (IsExpectedAutomationFailure(exception))
                    {
                        return PasteArrivalStatus.Unreadable;
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _arrivalProbeInFlight, 0);
                    }
                }, CancellationToken.None);
            },
            () => WindowsTargetWindowNative.AskWindow(request.Target),
            sinceDispatch,
            _clock,
            cancellationToken).ConfigureAwait(false);

        var elapsedMs = (int)Math.Min(int.MaxValue, sinceDispatch().TotalMilliseconds);

        // A program that froze says nothing about how fast it usually shows a paste.
        if (status == PasteArrivalStatus.Confirmed && !targetWasSilent)
        {
            // First-check confirmation landed inside the already-waited settle delay: report 0 ms
            // so fast confirmations never multiply the prior wait upward into the 1.2 s ceiling.
            var revealSampleMs = confirmedOnFirstRead ? 0 : elapsedMs;
            _ = _revealPatience.RecordSighting(dispatchToken, revealSampleMs, settleFloor);
        }

        return (status, elapsedMs);
    }

    /// <summary>How long one read of the field is waited on before the window is asked again.</summary>
    private static readonly TimeSpan ArrivalReadPatience = TimeSpan.FromMilliseconds(250);

    /// <summary>How long after the paste a field that says "not there" keeps being read.</summary>
    internal static readonly TimeSpan ArrivalNotThereLimit = TimeSpan.FromSeconds(2);

    /// <summary>How long after the paste a window that does not answer keeps being asked.</summary>
    internal static readonly TimeSpan ArrivalSilentLimit = TimeSpan.FromSeconds(5);

    /// <summary>The wait after a silent window answers again. An answer is a sent message, which Windows serves before the queued Ctrl+V.</summary>
    internal static readonly TimeSpan ArrivalRecoveryMargin = TimeSpan.FromMilliseconds(150);

    /// <summary>How long a window that answered again has to show the words.</summary>
    private static readonly TimeSpan ArrivalRecoveryLook = TimeSpan.FromMilliseconds(500);

    private static Func<TimeSpan> StartElapsed(TimeProvider clock)
    {
        var started = clock.GetTimestamp();
        return () => clock.GetElapsedTime(started);
    }

    // The editors built from VS Code are read from the Mac's measurement (#713), not measured here.
    private static readonly HashSet<string> VsCodeFamily = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders", "cursor", "windsurf", "vscodium", "codium", "antigravity",
    };

    internal static bool IsVsCodeFamily(string? processName) =>
        Path.GetFileNameWithoutExtension(processName?.Trim()) is { } name && VsCodeFamily.Contains(name);

    // VS Code's family is read as "can't tell" rather than "not there". This follows the Mac, whose check
    // of VS Code answered wrongly; it has not been measured on Windows (#520). NOT WHERE THE PASTE WENT AT
    // SOMETHING THAT TAKES NO TEXT: "not there" then means it still takes none, which no editor view hides (#715).
    internal static bool CannotSayNotThere(string? processName, bool pastedAtNoText) =>
        !pastedAtNoText && IsVsCodeFamily(processName);

    /// <summary>
    /// Watches for the pasted words and says when the old clipboard may come back. One rule (#520):
    /// never while the paste may still be on its way.
    /// </summary>
    /// <param name="startRead">Starts one read of the field; null while an earlier read is still stuck.</param>
    /// <remarks>
    /// "There" ends at once. "Not there" is read again until <see cref="ArrivalNotThereLimit"/>. "Can't tell"
    /// ends at once while the window answers. A window that does not answer has not handled the Ctrl+V yet,
    /// so it is asked until <see cref="ArrivalSilentLimit"/> and the words are then kept. A closed window
    /// ends the watch, and the old clipboard comes back.
    /// </remarks>
    internal static async Task<(PasteArrivalStatus Status, bool TargetWasSilent)> WatchArrivalAsync(
        Func<Task<PasteArrivalStatus>?> startRead,
        Func<TargetWindowReply> askWindow,
        Func<TimeSpan> sinceDispatch,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var deadline = Later(ArrivalNotThereLimit, sinceDispatch() + ArrivalReadPatience);
        Task<PasteArrivalStatus>? pending = null;
        var silent = false;
        var wasSilent = false;
        var sawNotThere = false;
        var sawCannotTell = false;

        // Every ask records a silence, whichever step asked: the next answer then gets the margin.
        TargetWindowReply Ask()
        {
            var answer = askWindow();
            if (answer == TargetWindowReply.Silent)
            {
                silent = true;
                wasSilent = true;
            }

            return answer;
        }

        while (true)
        {
            var reply = Ask();
            if (reply == TargetWindowReply.Gone)
            {
                return (PasteArrivalStatus.Unreadable, wasSilent);
            }

            if (reply == TargetWindowReply.Silent)
            {
                if (sinceDispatch() >= ArrivalSilentLimit)
                {
                    return (PasteArrivalStatus.TargetNotResponding, true);
                }

                await Task.Delay(ArrivalSilentPoll, clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (silent)
            {
                silent = false;
                await Task.Delay(ArrivalRecoveryMargin, clock, cancellationToken).ConfigureAwait(false);
                deadline = Earlier(
                    Later(deadline, sinceDispatch() + ArrivalRecoveryLook),
                    ArrivalSilentLimit + ArrivalRecoveryLook);
                continue;
            }

            pending ??= startRead();
            if (pending is not null)
            {
                await Task.WhenAny(pending, Task.Delay(ArrivalReadPatience, clock, cancellationToken))
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (pending.IsCompleted)
                {
                    var read = await pending.ConfigureAwait(false);
                    pending = null;
                    if (read == PasteArrivalStatus.Confirmed)
                    {
                        return (read, wasSilent);
                    }

                    sawNotThere |= read == PasteArrivalStatus.NotObserved;
                    sawCannotTell |= read == PasteArrivalStatus.Unreadable;
                    if (!sawNotThere && Ask() == TargetWindowReply.Answers)
                    {
                        return (PasteArrivalStatus.Unreadable, wasSilent);
                    }
                }
            }

            if (sinceDispatch() >= deadline)
            {
                // A silence recorded just before the deadline still gets its wait and its margin.
                if (silent)
                {
                    continue;
                }

                var last = Ask();
                if (last == TargetWindowReply.Silent)
                {
                    continue;
                }

                var verdict = last == TargetWindowReply.Gone ? PasteArrivalStatus.Unreadable
                    : sawNotThere ? PasteArrivalStatus.NotObserved
                    : sawCannotTell ? PasteArrivalStatus.Unreadable
                    : PasteArrivalStatus.BudgetExhausted;
                return (verdict, wasSilent);
            }

            var poll = sinceDispatch() < ArrivalFastPollWindow ? ArrivalPollInterval : ArrivalSilentPoll;
            await Task.Delay(poll, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private static TimeSpan Later(TimeSpan first, TimeSpan second) => first > second ? first : second;

    private static TimeSpan Earlier(TimeSpan first, TimeSpan second) => first < second ? first : second;

    private sealed record ObservedArrivalText(
        uint FocusProcessId,
        bool IsPassword,
        string? LeftBeforeCaret,
        string? FullValue,
        bool TakesNoText = false,
        bool EmptiedTerminalInput = false);

    private static PasteArrivalStatus ObserveArrivalOnce(
        TextCommitRequest request,
        int contextCharacters,
        string? previousLeft,
        string? previousValue)
    {
        if (WindowsTargetWindowNative.CurrentForegroundWindow() != request.Target.Value)
        {
            return PasteArrivalStatus.Unreadable;
        }

        var observed = Automation(() =>
        {
            if (AutomationElement.FocusedElement is not { } element)
            {
                return null;
            }

            var pid = checked((uint)element.Current.ProcessId);
            if (element.Current.IsPassword)
            {
                return new ObservedArrivalText(pid, IsPassword: true, null, null);
            }

            string? leftBeforeCaret = null;
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var textPatternObj) &&
                textPatternObj is TextPattern textPattern)
            {
                var selections = textPattern.GetSelection();
                if (selections.Length == 1)
                {
                    var document = textPattern.DocumentRange;
                    var selection = selections[0];
                    var leftRange = selection.Clone();
                    leftRange.MoveEndpointByRange(
                        TextPatternRangeEndpoint.End,
                        selection,
                        TextPatternRangeEndpoint.Start);
                    leftRange.MoveEndpointByUnit(
                        TextPatternRangeEndpoint.Start,
                        TextUnit.Character,
                        -contextCharacters);
                    if (leftRange.CompareEndpoints(
                        TextPatternRangeEndpoint.Start,
                        document,
                        TextPatternRangeEndpoint.Start) < 0)
                    {
                        leftRange.MoveEndpointByRange(
                            TextPatternRangeEndpoint.Start,
                            document,
                            TextPatternRangeEndpoint.Start);
                    }

                    if (leftRange.CompareEndpoints(
                        TextPatternRangeEndpoint.Start,
                        leftRange,
                        TextPatternRangeEndpoint.End) > 0)
                    {
                        leftRange.MoveEndpointByRange(
                            TextPatternRangeEndpoint.Start,
                            leftRange,
                            TextPatternRangeEndpoint.End);
                    }

                    var readLeft = leftRange.GetText(contextCharacters * 2);
                    leftBeforeCaret = readLeft.Length > contextCharacters
                        ? readLeft[^contextCharacters..]
                        : readLeft;
                }
            }

            string? fullValue = null;
            if (leftBeforeCaret is null &&
                element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePatternObj) &&
                valuePatternObj is ValuePattern valuePattern)
            {
                var raw = valuePattern.Current.Value;
                if (raw is not null)
                {
                    var maxSlice = contextCharacters * 2;
                    fullValue = raw.Length > maxSlice ? raw[^maxSlice..] : raw;
                }
            }

            // The terminal inside VS Code and programs built like it: a small field by this name that every paste
            // empties, so empty afterwards says nothing. As the Mac measured it; ours is a stand-in page (#713).
            var emptiedTerminalInput = element.Current.Name == "Terminal input" &&
                element.TryGetCurrentPattern(ValuePattern.Pattern, out var inputPatternObj) &&
                inputPatternObj is ValuePattern inputPattern && inputPattern.Current.Value.Length == 0;

            return new ObservedArrivalText(
                pid,
                IsPassword: false,
                leftBeforeCaret,
                fullValue,
                request.ExpectedContext is { TakesNoText: true } && TakesNoText(element, element.Current.ControlType),
                emptiedTerminalInput);
        });

        if (observed is null ||
            observed.IsPassword ||
            !WindowsWindowIdentity.IsMatchingFocusProcess(
                request.Target.Value,
                request.Target.ProcessId,
                observed.FocusProcessId) ||
            observed.EmptiedTerminalInput)
        {
            return PasteArrivalStatus.Unreadable;
        }

        if (request.ExpectedContext is { TakesNoText: true })
        {
            return WindowsTextDeliveryPolicy.EvaluateArrivalFromNoText(
                request.Text.Text,
                observed.TakesNoText,
                observed.LeftBeforeCaret,
                observed.FullValue);
        }

        return EvaluateArrival(
            request.Text.Text,
            observed.LeftBeforeCaret,
            observed.FullValue,
            previousLeft,
            previousValue);
    }

    internal static PasteArrivalStatus EvaluateArrival(
        string insertedText,
        string? observedLeft,
        string? observedValue,
        string? previousLeft,
        string? previousValue = null) =>
        WindowsTextDeliveryPolicy.EvaluateArrival(
            insertedText,
            observedLeft,
            observedValue,
            previousLeft,
            previousValue);

    internal static PasteKeystrokeKind ResolveCommitKeystroke(
        CaretContext context,
        WindowsPasteRule commitRule) =>
        WindowsTextDeliveryPolicy.ResolveCommitKeystroke(context, commitRule);

    /// <summary>What the commit refuses with when the target, read again just before the write, is not the one the context was captured from - or cannot be read.</summary>
    /// <remarks>
    /// THE SECOND READ KEEPS ITS OWN NAME (plan-2 step 13, round three). An elevated or protected
    /// target says so; accessibility that did not answer the second time says that, with the reason
    /// the capture gave; a target that is gone, or whose caret moved, is a changed target.
    /// </remarks>
    internal static TextDeliveryRefusalReason RevalidationRefusal(TargetContextResult current) =>
        WindowsTextDeliveryPolicy.RevalidationRefusal(current);

    /// <summary>The preflight the paste runs on its own thread, with what accessibility refused translated here, inside the adapter; anything else it throws is a defect and comes out.</summary>
    internal static TextDeliveryRefusalReason GuardedPreflight(Func<TextDeliveryRefusalReason> preflight) =>
        WindowsTextDeliveryPolicy.GuardedPreflight(preflight);

    internal static bool CaretUnchanged(
        CaretContext expected,
        CaretContext actual,
        bool checkCaretTextUnchanged = true) =>
        WindowsTextDeliveryPolicy.CaretUnchanged(expected, actual, checkCaretTextUnchanged);

    internal static TextDeliveryRefusalReason CompatibilityRefusal(
        TextTargetKind targetKind,
        string text) =>
        WindowsTextDeliveryPolicy.CompatibilityRefusal(targetKind, text);

    internal static bool CanUseDirectValueWrite(
        CaretContext context,
        TextCommitRequest request,
        WindowsPasteRule rule) =>
        WindowsTextDeliveryPolicy.CanUseDirectValueWrite(context, request, rule);

    private static TextCommitResult? TryDirectValueWrite(
        TextCommitRequest request,
        CaretContext expected)
    {
        var invoked = false;
        try
        {
            var preflight = PreflightInput(request.Target, expected, request.Options);
            if (preflight != TextDeliveryRefusalReason.None)
            {
                return null;
            }

            var target = Automation(static () => AutomationElement.FocusedElement);
            var valuePattern = Automation(() =>
                target is not null &&
                target.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObject) &&
                patternObject is ValuePattern pattern &&
                !pattern.Current.IsReadOnly
                    ? pattern
                    : null);
            if (target is null || valuePattern is null)
            {
                return null;
            }

            var existing = Automation(() => valuePattern.Current.Value) ?? string.Empty;
            if (existing.Length > request.Options.MaximumDirectValueCharacters ||
                !existing.EndsWith(expected.Left, StringComparison.Ordinal))
            {
                return null;
            }

            var replacement = existing[..^request.ReplacedSpaces] + request.Text.Text;
            if (replacement.Length > request.Options.MaximumDirectValueCharacters)
            {
                return null;
            }

            // A CLASSIC EDIT BOX IS TOLD TO ADD AT ITS CARET, which keeps Ctrl+Z; SetValue replaces the whole text and
            // empties Undo (#758). Same route and same read back; once either is issued, no paste follows.
            var box = Automation(() => (nint)target.Current.NativeWindowHandle);
            var keepsUndo = WindowsTargetWindowNative.PrepareAppend(
                box, request.Target, existing.Length, request.Text.Text.Length, request.ReplacedSpaces);

            invoked = true;
            var readBack = Automation(() =>
            {
                if (!keepsUndo)
                {
                    valuePattern.SetValue(replacement);
                }
                else if (!WindowsTargetWindowNative.AppendKeepingUndo(box, request.Text.Text))
                {
                    return null;
                }

                return valuePattern.Current.Value;
            });
            var verified = string.Equals(readBack, replacement, StringComparison.Ordinal);
            if (verified && !keepsUndo)
            {
                try
                {
                    _ = Automation(static () =>
                    {
                        var focused = AutomationElement.FocusedElement;
                        if (focused is not null &&
                            focused.TryGetCurrentPattern(TextPattern.Pattern, out var textPatternObj) &&
                            textPatternObj is TextPattern textPattern &&
                            textPattern.SupportedTextSelection is not SupportedTextSelection.None)
                        {
                            // Win32 EDIT ValuePattern.SetValue sends WM_SETTEXT, which resets the caret
                            // to index 0; move selection back to the end so consecutive dictations append.
                            var document = textPattern.DocumentRange;
                            var endRange = document.Clone();
                            endRange.MoveEndpointByRange(
                                TextPatternRangeEndpoint.Start,
                                document,
                                TextPatternRangeEndpoint.End);
                            endRange.Select();
                        }

                        return true;
                    });
                }
                catch (Exception exception) when (IsExpectedAutomationFailure(exception))
                {
                    // SetValue already verified; best-effort caret positioning at end.
                }
            }

            return new TextCommitResult(
                TextDeliveryRoute.UiAutomationValue,
                Delivered: verified,
                ClipboardFallback: false,
                ClipboardRestored: false,
                verified
                    ? TextDeliveryRefusalReason.None
                    : TextDeliveryRefusalReason.DirectWriteUnverified);
        }
        catch (Exception exception) when (IsExpectedAutomationFailure(exception))
        {
            return invoked
                ? new TextCommitResult(
                    TextDeliveryRoute.UiAutomationValue,
                    Delivered: false,
                    ClipboardFallback: false,
                    ClipboardRestored: false,
                    TextDeliveryRefusalReason.DirectWriteUnverified)
                : null;
        }
    }

    private static TargetContextResult CaptureContext(
        TargetWindowId target,
        TextDeliveryOptions options) =>
        CaptureContextWithFocus(target, options).Result;

    private static (TargetContextResult Result, FocusedElementFacts? Focus) CaptureContextWithFocus(
        TargetWindowId target,
        TextDeliveryOptions options,
        bool activate = true)
    {
        var budget = new UiaPreparationBudget(TargetActivationTimeout);
        var windowStatus = ActivateAndValidateWindow(target, budget, out var wasReactivated, activate);
        if (windowStatus != TargetContextStatus.Available)
        {
            return (
                new TargetContextResult(
                    windowStatus,
                    RefusalReason: RefusalFor(windowStatus)),
                null);
        }

        var processName = ResolveProcessName(target);
        if (!options.CopyInsteadOfPaste &&
            options.RemoteDesktopPasteMode == RemoteDesktopPasteMode.Off &&
            RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(processName))
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    RefusalReason: TextDeliveryRefusalReason.RemoteDesktopTarget),
                null);
        }

        if (wasReactivated)
        {
            while (!budget.IsExhausted && !IsFocusSettledForProcess(target.Value, target.ProcessId))
            {
                if (budget.IsExhausted)
                {
                    break;
                }

                Thread.Sleep(25);
                if (WindowsTargetWindowNative.CurrentForegroundWindow() != target.Value)
                {
                    return (
                        new TargetContextResult(
                            TargetContextStatus.TargetChanged,
                            RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                        null);
                }
            }
        }

        var win32ChildFocusId = WindowsWindowIdentity.TryCaptureDistinctWin32ChildFocusId(target.Value, target.ProcessId);
        if (target.ProcessId == (uint)Environment.ProcessId &&
            win32ChildFocusId is null &&
            !options.CopyInsteadOfPaste)
        {
            // Also resolve UIA focus on own process so non-editable UI elements refuse Ctrl+V safely.
        }

        if (!options.CopyInsteadOfPaste &&
            options.RemoteDesktopPasteMode == RemoteDesktopPasteMode.SendCtrlV &&
            RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(processName))
        {
            FocusedElementFacts? remoteFocus = null;
            if (budget.TryAdmit())
            {
                try
                {
                    var focusedElement = Automation(static () =>
                    {
                        using (WindowsWindowIdentity.ActivateFocusCache())
                        {
                            return AutomationElement.FocusedElement;
                        }
                    });
                    remoteFocus = ReadFocusedElementFacts(focusedElement);
                }
                catch (AutomationRefusalException)
                {
                    remoteFocus = null;
                }
            }

            var focusMatchesProcess = remoteFocus is null ||
                WindowsWindowIdentity.IsMatchingFocusProcess(target.Value, target.ProcessId, remoteFocus.ProcessId);
            var evaluation = WindowsTextDeliveryPolicy.EvaluateRemoteDesktopFocus(
                target,
                remoteFocus,
                win32ChildFocusId,
                focusMatchesProcess);
            if (evaluation.Failure is not null)
            {
                return (evaluation.Failure, remoteFocus);
            }

            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    EmptyContext(target, evaluation.EffectiveFocusId, TextTargetKind.Unknown)),
                remoteFocus);
        }

        if (!budget.TryAdmit())
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.AccessibilityUnavailable,
                    RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                null);
        }

        try
        {
            return CaptureFocusedElementAttempt(
                target,
                options,
                budget,
                win32ChildFocusId,
                allowColdChromiumRetry: true);
        }
        catch (AutomationRefusalException) when (
            WindowsTextDeliveryPolicy.IsChromiumWindowClass(WindowsWindowIdentity.TryGetClassName(target.Value)) &&
            budget.TryAdmit())
        {
            WakeColdChromiumAccessibilityTree(target.Value);
            Thread.Sleep(15);
            return CaptureFocusedElementAttempt(
                target,
                options,
                budget,
                win32ChildFocusId,
                allowColdChromiumRetry: false);
        }
    }

    private static (TargetContextResult Result, FocusedElementFacts? Focus) CaptureFocusedElementAttempt(
        TargetWindowId target,
        TextDeliveryOptions options,
        UiaPreparationBudget budget,
        string? win32ChildFocusId,
        bool allowColdChromiumRetry)
    {
        var element = Automation(static () =>
        {
            using (WindowsWindowIdentity.ActivateFocusCache())
            {
                return AutomationElement.FocusedElement;
            }
        });
        var focus = ReadFocusedElementFacts(element);
        if (allowColdChromiumRetry)
        {
            var targetWindowClassName = focus is null || !focus.HasKeyboardFocus
                ? WindowsWindowIdentity.TryGetClassName(target.Value)
                : null;
            if (WindowsTextDeliveryPolicy.ShouldRetryColdChromiumFocus(focus, targetWindowClassName) && budget.TryAdmit())
            {
                WakeColdChromiumAccessibilityTree(target.Value);
                Thread.Sleep(15);
                var retriedElement = Automation(static () =>
                {
                    using (WindowsWindowIdentity.ActivateFocusCache())
                    {
                        return AutomationElement.FocusedElement;
                    }
                });
                var retriedFocus = ReadFocusedElementFacts(retriedElement);
                return CaptureFromFocusedElement(
                    target,
                    options,
                    budget,
                    win32ChildFocusId,
                    retriedElement,
                    retriedFocus);
            }
        }

        return CaptureFromFocusedElement(
            target,
            options,
            budget,
            win32ChildFocusId,
            element,
            focus);
    }

    internal static void WakeColdChromiumAccessibilityTree(nint windowHandle)
    {
        _ = WindowsTargetWindowNative.TryWakeAccessibilityTree(windowHandle);
        try
        {
            _ = Automation(() =>
            {
                var root = AutomationElement.FromHandle(windowHandle);
                return root is not null && !string.IsNullOrEmpty(root.Current.ClassName);
            });
        }
        catch (Exception exception) when (IsExpectedAutomationFailure(exception))
        {
        }
    }

    private static (TargetContextResult Result, FocusedElementFacts? Focus) CaptureFromFocusedElement(
        TargetWindowId target,
        TextDeliveryOptions options,
        UiaPreparationBudget budget,
        string? win32ChildFocusId,
        AutomationElement? element,
        FocusedElementFacts? focus)
    {
        if (element is null || focus is null)
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.AccessibilityUnavailable,
                    RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                focus);
        }

        var focusMatchesProcess = WindowsWindowIdentity.IsMatchingFocusProcess(target.Value, target.ProcessId, focus.ProcessId);
        var evaluation = EvaluateFocusedElement(
            target,
            focus,
            win32ChildFocusId,
            options.IsExplicitHistoryPaste || options.TargetMode == Core.Settings.PasteTargetMode.WhereCursorIsAtRelease,
            (className, isControlEdit) => ResolveTargetPolicy(target, className, isControlEdit),
            allowSameWindowEditableReplacement: options.TargetMode == Core.Settings.PasteTargetMode.WhereDictationStarted,
            focusProcessMatchesTarget: focusMatchesProcess,
            ownProcessId: (uint)Environment.ProcessId);
        if (evaluation.Failure is not null)
        {
            return (evaluation.Failure, focus);
        }

        var focusedId = evaluation.EffectiveFocusId;
        var rule = evaluation.Rule!;
        var targetKind = rule.TargetKind;
        var noRead = evaluation.WindowFallbackOnly || !focus.IsEnabled || !focus.IsKeyboardFocusable;
        // A box that was not read gets no edge break (#770), and its breaks as the take carries them (#786).
        var multilineBox = noRead ? null : WindowsTargetWindowNative.IsMultilineBox(focus.NativeWindowHandle);
        var systemClass = noRead ? null : WindowsWindowIdentity.TryGetSystemClassName(focus.NativeWindowHandle);
        var keptEdgeBreaks = noRead
            ? TextEdges.None
            : WindowsTextDeliveryPolicy.KeptEdgeBreaks(
                targetKind,
                ResolveFocusProcessName(target, focus.ProcessId),
                focus,
                multilineBox,
                systemClass);
        var lineBreaks = noRead
            ? LineBreakForm.AsWritten
            : WindowsTextDeliveryPolicy.BreakForm(targetKind, focus, multilineBox, systemClass);
        var outOfTime = !noRead && !budget.TryAdmit();
        if (noRead || outOfTime)
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    EmptyContext(target, focusedId, targetKind) with
                    {
                        ElementClassName = focus.ClassName,
                        IsControlEdit = focus.IsControlEdit,
                        TakesNoText = focus.TakesNoText,
                        TextUnread = outOfTime,
                        KeptEdgeBreaks = keptEdgeBreaks,
                        LineBreaks = lineBreaks,
                    }),
                focus);
        }

        var textPattern = Automation(() =>
            element.TryGetCurrentPattern(TextPattern.Pattern, out var patternObject) && patternObject is TextPattern pattern
                ? pattern
                : null);
        if (textPattern is null)
        {
            string? baselineValue = null;
            var valueAsked = budget.TryAdmit();
            if (valueAsked)
            {
                var maxBaseline = options.ContextWindowCharacters * 2;
                baselineValue = Automation(() =>
                    element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePatternObj) &&
                    valuePatternObj is ValuePattern valuePattern
                        ? valuePattern.Current.Value is { } raw
                            ? (raw.Length > maxBaseline ? raw[^maxBaseline..] : raw)
                            : string.Empty
                        : null);
            }

            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    EmptyContext(target, focusedId, targetKind, baselineValue) with
                    {
                        ElementClassName = focus.ClassName,
                        IsControlEdit = focus.IsControlEdit,
                        TakesNoText = focus.TakesNoText,
                        KeptEdgeBreaks = WindowsTextDeliveryPolicy.KeptWithoutText(
                            keptEdgeBreaks, valueAsked, baselineValue, focus.IsControlEdit),
                        LineBreaks = lineBreaks,
                    }),
                focus);
        }

        var (caret, terminalScreenTail) = Automation(() =>
        {
            var caretResult = ReadCaret(textPattern, options);
            if (targetKind != TextTargetKind.Terminal || caretResult is null || caretResult.NoSelection)
            {
                return (caretResult, (string?)null);
            }

            string? screenTail = null;
            var selections = textPattern.GetSelection();
            if (selections.Length == 1)
            {
                var document = textPattern.DocumentRange;
                var tailRange = selections[0].Clone();
                tailRange.MoveEndpointByUnit(
                    TextPatternRangeEndpoint.Start,
                    TextUnit.Character,
                    -2048);
                if (tailRange.CompareEndpoints(
                    TextPatternRangeEndpoint.Start,
                    document,
                    TextPatternRangeEndpoint.Start) < 0)
                {
                    tailRange.MoveEndpointByRange(
                        TextPatternRangeEndpoint.Start,
                        document,
                        TextPatternRangeEndpoint.Start);
                }

                tailRange.MoveEndpointByUnit(
                    TextPatternRangeEndpoint.End,
                    TextUnit.Character,
                    1024);
                if (tailRange.CompareEndpoints(
                    TextPatternRangeEndpoint.End,
                    document,
                    TextPatternRangeEndpoint.End) > 0)
                {
                    tailRange.MoveEndpointByRange(
                        TextPatternRangeEndpoint.End,
                        document,
                        TextPatternRangeEndpoint.End);
                }

                if (tailRange.CompareEndpoints(
                    TextPatternRangeEndpoint.Start,
                    tailRange,
                    TextPatternRangeEndpoint.End) <= 0)
                {
                    screenTail = tailRange.GetText(4096);
                }
            }

            return (caretResult, screenTail);
        });

        if (targetKind == TextTargetKind.Terminal)
        {
            var terminalUi = new WindowsTerminalContextResolver.TerminalUiSnapshot(
                caret?.Left,
                caret?.Selected,
                caret?.Right,
                caret is null || caret.NoSelection,
                terminalScreenTail);
            var terminalContext = WindowsTerminalContextResolver.Resolve(
                target,
                focusedId,
                focus.ProcessId,
                terminalUi) with
            {
                ElementClassName = focus.ClassName,
                IsControlEdit = focus.IsControlEdit,
            };
            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    terminalContext),
                focus);
        }

        if (caret is null || caret.NoSelection)
        {
            return (
                new TargetContextResult(
                    TargetContextStatus.Available,
                    EmptyContext(target, focusedId, targetKind) with
                    {
                        ElementClassName = focus.ClassName,
                        IsControlEdit = focus.IsControlEdit,
                        KeptEdgeBreaks = keptEdgeBreaks,
                        LineBreaks = lineBreaks,
                    }),
                focus);
        }

        var supportsValue = !rule.SkipDirectValueWrite &&
            targetKind == TextTargetKind.StandardEdit &&
            Automation(() =>
                element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePatternObject) &&
                valuePatternObject is ValuePattern valuePattern &&
                !valuePattern.Current.IsReadOnly);
        var focusProcessName = targetKind == TextTargetKind.Browser
            ? ResolveFocusProcessName(target, focus.ProcessId)
            : null;
        var urlBar = IsUrlBarField(element, targetKind, focusProcessName);
        return (
            new TargetContextResult(
                TargetContextStatus.Available,
                new CaretContext(
                    target,
                    focusedId,
                    targetKind,
                    caret.Left,
                    caret.Selected,
                    caret.Right,
                    caret.LeftAtStart,
                    caret.RightAtEnd,
                    HasTextContext: true,
                    SupportsDirectValueWrite: supportsValue,
                    DirectValueWriteAtEnd: caret.RightAtEnd && caret.Right.Length == 0,
                    IsScreenDerived: false,
                    IsUrlBarField: urlBar,
                    ElementClassName: focus.ClassName,
                    IsControlEdit: focus.IsControlEdit,
                    KeptEdgeBreaks: keptEdgeBreaks,
                    LineBreaks: lineBreaks,
                    CaretStartsLine: caret.StartsLine)),
            focus);
    }

    private static bool IsFocusSettledForProcess(nint windowHandle, uint targetProcessId)
    {
        var win32ChildFocusId = WindowsWindowIdentity.TryCaptureDistinctWin32ChildFocusId(windowHandle, targetProcessId);
        var focusedPid = Automation(() =>
            AutomationElement.FocusedElement is { } focused &&
            WindowsWindowIdentity.HasKeyboard(
                focused.Current.HasKeyboardFocus, focused.Current.NativeWindowHandle, win32ChildFocusId)
                ? checked((uint)focused.Current.ProcessId)
                : 0u);
        return focusedPid != 0 &&
            WindowsWindowIdentity.IsMatchingFocusProcess(windowHandle, targetProcessId, focusedPid);
    }

    private static FocusedElementFacts? ReadFocusedElementFacts(AutomationElement? element) =>
        element is null
            ? null
            : Automation(() =>
            {
                var cached = element.Cached;
                var controlType = cached.ControlType;
                return new FocusedElementFacts(
                    checked((uint)cached.ProcessId),
                    RuntimeId(element),
                    cached.HasKeyboardFocus,
                    cached.IsPassword,
                    cached.IsEnabled,
                    cached.IsKeyboardFocusable,
                    controlType == ControlType.Edit,
                    cached.ClassName ?? string.Empty,
                    controlType == ControlType.Document,
                    TakesNoText(element, controlType),
                    cached.Name ?? string.Empty,
                    cached.FrameworkId ?? string.Empty,
                    cached.NativeWindowHandle);
            });

    // A focused entry of these kinds takes no typing unless it says it holds text or a value (#713). An editor
    // reports a field or a document, so "can't tell" for a real editor is untouched (#520).
    private static bool TakesNoText(AutomationElement element, ControlType type) =>
        (type == ControlType.Button || type == ControlType.ListItem || type == ControlType.TreeItem ||
         type == ControlType.TabItem || type == ControlType.MenuItem || type == ControlType.Image) &&
        Automation(() =>
            !(element.TryGetCurrentPattern(TextPattern.Pattern, out var text) && text is TextPattern _) &&
            !(element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern _));

    internal static FocusEvaluationResult EvaluateFocusedElement(
        TargetWindowId target,
        FocusedElementFacts? focus,
        string? win32ChildFocusId,
        bool isExplicitHistoryPaste,
        Func<string?, bool, WindowsPasteRule> resolvePolicy,
        bool allowSameWindowEditableReplacement = true,
        bool? focusProcessMatchesTarget = null,
        uint? ownProcessId = null) =>
        WindowsTextDeliveryPolicy.EvaluateFocusedElement(
            target,
            focus,
            win32ChildFocusId,
            isExplicitHistoryPaste,
            resolvePolicy,
            allowSameWindowEditableReplacement,
            focusProcessMatchesTarget,
            ownProcessId);

    internal sealed record FocusEvaluationResult(
        TargetContextResult? Failure,
        bool WindowFallbackOnly,
        string EffectiveFocusId,
        WindowsPasteRule? Rule);

    /// <summary>What the focused element says about itself, read in one automation call.</summary>
    internal sealed record FocusedElementFacts(
        uint ProcessId,
        string RuntimeId,
        bool HasKeyboardFocus,
        bool IsPassword,
        bool IsEnabled,
        bool IsKeyboardFocusable,
        bool IsControlEdit,
        string ClassName,
        bool IsControlDocument = false,
        bool TakesNoText = false,
        string Name = "",
        string FrameworkId = "",
        int NativeWindowHandle = 0);

    /// <summary>The text around the caret, as the text pattern reports it.</summary>
    private sealed record CaretText(
        string Selected,
        string Left,
        bool LeftAtStart,
        string Right,
        bool RightAtEnd,
        bool NoSelection = false,
        bool StartsLine = false);

    /// <summary>Reads the selection and the bounded text on either side of it; null when the control's selection is not one range within the window.</summary>
    /// <remarks>UI AUTOMATION CALLS ONLY, so the caller can put the whole read behind one boundary.</remarks>
    private static CaretText? ReadCaret(TextPattern textPattern, TextDeliveryOptions options)
    {
        var selections = textPattern.GetSelection();
        if (selections.Length == 0)
        {
            return new CaretText(string.Empty, string.Empty, false, string.Empty, false, NoSelection: true);
        }

        if (selections.Length != 1)
        {
            return null;
        }

        var selection = selections[0];
        var selected = selection.GetText(options.ContextWindowCharacters + 1);
        if (selected.Length > options.ContextWindowCharacters)
        {
            return null;
        }

        var document = textPattern.DocumentRange;
        var leftRange = selection.Clone();
        leftRange.MoveEndpointByRange(
            TextPatternRangeEndpoint.End,
            selection,
            TextPatternRangeEndpoint.Start);
        leftRange.MoveEndpointByUnit(
            TextPatternRangeEndpoint.Start,
            TextUnit.Character,
            -options.ContextWindowCharacters);
        var leftAtStart = leftRange.CompareEndpoints(
            TextPatternRangeEndpoint.Start,
            document,
            TextPatternRangeEndpoint.Start) <= 0;
        if (leftAtStart)
        {
            leftRange.MoveEndpointByRange(
                TextPatternRangeEndpoint.Start,
                document,
                TextPatternRangeEndpoint.Start);
        }

        if (leftRange.CompareEndpoints(
            TextPatternRangeEndpoint.Start,
            leftRange,
            TextPatternRangeEndpoint.End) > 0)
        {
            leftRange.MoveEndpointByRange(
                TextPatternRangeEndpoint.Start,
                leftRange,
                TextPatternRangeEndpoint.End);
        }

        var maxReadLength = options.ContextWindowCharacters * 2;
        var left = leftRange.GetText(maxReadLength);
        if (left.Length > options.ContextWindowCharacters)
        {
            left = left[^options.ContextWindowCharacters..];
            leftAtStart = false;
        }

        var rightRange = selection.Clone();
        rightRange.MoveEndpointByRange(
            TextPatternRangeEndpoint.Start,
            selection,
            TextPatternRangeEndpoint.End);
        rightRange.MoveEndpointByUnit(
            TextPatternRangeEndpoint.End,
            TextUnit.Character,
            options.ContextWindowCharacters);
        var rightAtEnd = rightRange.CompareEndpoints(
            TextPatternRangeEndpoint.End,
            document,
            TextPatternRangeEndpoint.End) >= 0;
        if (rightAtEnd)
        {
            rightRange.MoveEndpointByRange(
                TextPatternRangeEndpoint.End,
                document,
                TextPatternRangeEndpoint.End);
        }

        if (rightRange.CompareEndpoints(
            TextPatternRangeEndpoint.Start,
            rightRange,
            TextPatternRangeEndpoint.End) > 0)
        {
            rightRange.MoveEndpointByRange(
                TextPatternRangeEndpoint.End,
                rightRange,
                TextPatternRangeEndpoint.Start);
        }

        var right = rightRange.GetText(maxReadLength);
        if (right.Length > options.ContextWindowCharacters)
        {
            right = right[..options.ContextWindowCharacters];
            rightAtEnd = false;
        }
        var startsLine = selected.Length == 0 && left.Length > 0 && string.IsNullOrWhiteSpace(right) &&
            StartsLine(selection);
        return new CaretText(selected, left, leftAtStart, right, rightAtEnd, StartsLine: startsLine);
    }

    /// <summary>Whether the caret stands at the start of its line. A control that cannot say counts as yes, so nothing is taken back there.</summary>
    private static bool StartsLine(TextPatternRange caret)
    {
        try
        {
            return Automation(() =>
            {
                var line = caret.Clone();
                line.ExpandToEnclosingUnit(TextUnit.Line);
                return line.CompareEndpoints(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.Start) >= 0;
            });
        }
        catch (Exception exception) when (exception is AutomationRefusalException or ArgumentException or NotImplementedException)
        {
            return true;
        }
    }

    private static CaretContext EmptyContext(
        TargetWindowId target,
        string focusedId,
        TextTargetKind targetKind,
        string? baselineValue = null) =>
        WindowsTextDeliveryPolicy.EmptyContext(target, focusedId, targetKind, baselineValue);

    internal static WindowsPasteRule ResolveTargetPolicy(
        TargetWindowId target,
        string? elementClassName,
        bool isControlEdit) =>
        WindowsTextDeliveryPolicy.ResolveTargetPolicy(target, elementClassName, isControlEdit);

    private static string? ResolveFocusProcessName(TargetWindowId target, uint focusProcessId)
    {
        if (focusProcessId == target.ProcessId && !string.IsNullOrWhiteSpace(target.ProcessName))
        {
            return target.ProcessName;
        }

        var focusName = WindowsWindowIdentity.TryGetProcessName(focusProcessId);
        return !string.IsNullOrWhiteSpace(focusName) ? focusName : target.ProcessName;
    }

    private static bool IsUrlBarField(
        AutomationElement element,
        TextTargetKind targetKind,
        string? processName)
    {
        if (targetKind != TextTargetKind.Browser ||
            !WindowsBrowserAddressBarDetector.IsRecognizedChromiumBrowserProcess(processName))
        {
            return false;
        }

        return Automation(() => WindowsBrowserAddressBarDetector.IsChromiumAddressBar(element, processName));
    }

    private static string? ResolveProcessName(TargetWindowId target) =>
        !string.IsNullOrWhiteSpace(target.ProcessName)
            ? target.ProcessName
            : WindowsWindowIdentity.TryGetProcessName(target.ProcessId);

    private static TargetContextStatus ActivateAndValidateWindow(
        TargetWindowId target,
        UiaPreparationBudget budget,
        out bool wasReactivated,
        bool activate) =>
        WindowsTargetWindowNative.ActivateAndValidateWindow(target, budget, out wasReactivated, activate);

    private static TextDeliveryRefusalReason PreflightInput(
        TargetWindowId target,
        CaretContext expected,
        TextDeliveryOptions options,
        bool checkCaretTextUnchanged = true)
    {
        if (!WindowsTargetWindowNative.IsSameForegroundWindowAndProcess(target))
        {
            return TextDeliveryRefusalReason.TargetChanged;
        }

        if (WindowsTargetWindowNative.AnyInputKeyHeld())
        {
            return TextDeliveryRefusalReason.InputStateUnsafe;
        }

        return PreflightRefusal(CaptureContext(target, options), expected, checkCaretTextUnchanged);
    }

    /// <summary>What the paste's last look at the target, a moment before the keystroke, refuses with.</summary>
    /// <remarks>
    /// THE CAPTURE'S OWN REFUSAL COMES FIRST (plan-2 step 13, round four). A selection that became
    /// unsupported between the commit's read and this one is UnsupportedTarget, which the capture
    /// says; mapping its status alone read it as "accessibility unavailable". The status is the
    /// answer only when the capture gave no reason of its own.
    /// </remarks>
    internal static TextDeliveryRefusalReason PreflightRefusal(
        TargetContextResult current,
        CaretContext expected,
        bool checkCaretTextUnchanged = true) =>
        WindowsTextDeliveryPolicy.PreflightRefusal(current, expected, checkCaretTextUnchanged);

    private static void ValidateOptions(TextDeliveryOptions options) =>
        WindowsTextDeliveryPolicy.ValidateOptions(options);

    private static string RuntimeId(AutomationElement element) =>
        element.GetRuntimeId() is { Length: > 0 } runtimeId
            ? string.Join('.', runtimeId)
            : string.Empty;

    private static TextDeliveryRefusalReason RefusalFor(TargetContextStatus status) =>
        WindowsTextDeliveryPolicy.RefusalFor(status);

    /// <summary>
    /// The boundary of one UI Automation call: what Windows accessibility refuses inside it is thrown
    /// on as <see cref="AutomationRefusalException"/>, which the adapter answers "accessibility
    /// unavailable"; a disposal, and anything not in accessibility's vocabulary, comes out unchanged.
    /// </summary>
    /// <remarks>
    /// THE ENVIRONMENT IS NAMED AT THE CALL, NOT BY THE EXCEPTION'S TYPE (plan-2 step 13). UI Automation
    /// answers a refused operation as InvalidOperationException, and so does this adapter's own code
    /// when it has a bug; the type cannot tell them apart, and neither can the throwing assembly -
    /// UI Automation hands most failures to Marshal.ThrowExceptionForHR, which raises the exception
    /// from the runtime itself. What tells them apart is where the exception came out: inside a
    /// call that is nothing but UI Automation, it is the control refusing; outside one, it is ours.
    /// So every call into UI Automation is made through here and nothing else is. An
    /// ObjectDisposedException is never a refusal: it derives from InvalidOperationException, and
    /// it is the adapter's gate gone under the delivery because the app is leaving.
    /// </remarks>
    internal static T Automation<T>(Func<T> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return call();
        }
        catch (Exception exception) when (IsAutomationRefusal(exception))
        {
            throw new AutomationRefusalException(exception);
        }
    }

    /// <summary>The families accessibility refuses in, when they come out of a UI Automation call; a disposal is not one.</summary>
    internal static bool IsAutomationRefusal(Exception exception) => exception switch
    {
        ObjectDisposedException => false,
        ElementNotAvailableException or ElementNotEnabledException or NoClickablePointException or ProxyAssemblyNotLoadedException => true,
        InvalidOperationException or COMException or UnauthorizedAccessException or Win32Exception => true,
        _ => false,
    };

    /// <summary>Whether an exception is one a UI Automation call refused, answered as "accessibility unavailable" rather than escaping.</summary>
    internal static bool IsExpectedAutomationFailure(Exception exception) => exception is AutomationRefusalException;
}

/// <summary>What Windows accessibility refused inside one UI Automation call, with the refusal it gave; raised only by <see cref="WindowsTextTargetAdapter.Automation{T}"/>.</summary>
public sealed class AutomationRefusalException : Exception
{
    public AutomationRefusalException()
    {
    }

    public AutomationRefusalException(string message)
        : base(message)
    {
    }

    public AutomationRefusalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal AutomationRefusalException(Exception refusal)
        : base("Windows accessibility refused a UI Automation call.", refusal)
    {
    }
}
