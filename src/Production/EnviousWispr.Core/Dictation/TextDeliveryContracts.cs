using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Dictation;

public enum TextTargetKind
{
    StandardEdit,
    Browser,
    Office,
    Chat,
    Terminal,
    Game,
    Unknown,
}

public enum TargetContextStatus
{
    Available,
    TargetUnavailable,
    TargetChanged,
    Protected,
    Elevated,
    AccessibilityUnavailable,
}

public enum TextDeliveryRoute
{
    None,
    UiAutomationValue,
    ClipboardPaste,
    ClipboardOnly,
}

/// <summary>Outcome of post-paste UI Automation verification after a synthetic clipboard paste.</summary>
public enum PasteArrivalStatus
{
    NotAttempted,
    Confirmed,
    NotObserved,
    Unreadable,
    BudgetExhausted,

    /// <summary>The target window did not answer, so it has not handled the paste yet.</summary>
    TargetNotResponding,
}

public enum TextDeliveryRefusalReason
{
    /// <summary>Nothing was refused.</summary>
    /// <remarks>
    /// A REQUESTED COPY ENDS HERE, AND THAT IS THE WHOLE POINT. It briefly had a name of its own,
    /// which was the wrong shape: every other value in this enum says something went wrong and the
    /// clipboard caught it, so a member for the ordinary case would have reported a refusal in the
    /// diagnostics every time somebody used the setting exactly as intended. Where the text went is
    /// carried by <see cref="TextDeliveryRoute"/>, which already has a value for the clipboard.
    /// </remarks>
    None,
    TargetUnavailable,
    TargetChanged,
    ProtectedField,
    ElevatedTarget,
    AccessibilityUnavailable,
    UnsupportedTarget,
    UnsafeMultilineTarget,
    ClipboardUnavailable,
    InputStateUnsafe,
    InputBlocked,
    DirectWriteUnverified,
    Cancelled,

    /// <summary>The adapter had been disposed under the delivery: the app was leaving. Not an accessibility failure.</summary>
    DeliveryDisposed,

    /// <summary>A defect inside the delivery - an exception nobody expected - stopped it; <see cref="DeliveryResult.Fault"/> says which, content-free.</summary>
    DeliveryFaulted,

    /// <summary>Target is a recognized remote desktop or VM viewer and auto-paste is Off (text kept on clipboard).</summary>
    RemoteDesktopTarget,
}

/// <summary>Where in a delivery an unexpected exception was thrown.</summary>
public enum DeliveryStage
{
    /// <summary>The requested copy to the clipboard.</summary>
    Copy,

    /// <summary>Reading the target's caret context.</summary>
    ContextCapture,

    /// <summary>Committing the text to the target.</summary>
    Commit,
}

/// <summary>The family an unexpected exception belongs to: a fixed list, so it can be logged where a type name cannot.</summary>
/// <remarks>
/// LOW-CARDINALITY ON PURPOSE. The log's data dictionary allows enums and forbids free-form strings,
/// and a type name is a string; this is the type name's shape, coarse enough to be a category and
/// fine enough to say whether the fault was a null, a cast, a disposed object or Windows refusing.
/// </remarks>
public enum DeliveryFaultKind
{
    Other,
    InvalidOperation,
    ObjectDisposed,
    NullReference,
    InvalidCast,
    Argument,
    IndexOrKey,
    NotSupported,
    Com,
    Win32,
    UnauthorizedAccess,
    InputOutput,
    Timeout,
    Cancelled,
}

/// <summary>
/// A defect inside a delivery, described without the words: the stage it was thrown in, the family
/// of the exception and its type name. The transcript is never part of it.
/// </summary>
/// <remarks>
/// TYPED, AND CONTENT-FREE (plan-2 step 13). Every exception out of the adapter used to be relabelled
/// "accessibility unavailable", which named an environment for what was a bug - a disposed gate, a
/// null the adapter did not expect - so the diagnostics pointed at Windows and the defect went
/// unfound. The stage and the kind reach the log; the type name stays in the result for a test or a
/// debugger. None of it carries anything that was said.
/// </remarks>
public sealed record DeliveryFault(DeliveryStage Stage, DeliveryFaultKind Kind, string ExceptionType)
{
    /// <summary>Describes an exception by its stage and family; the message is never read.</summary>
    public static DeliveryFault Of(DeliveryStage stage, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new DeliveryFault(stage, KindOf(exception), exception.GetType().Name);
    }

    /// <summary>The family an exception belongs to. Subtypes are asked before their bases: a disposed object is not "invalid operation".</summary>
    public static DeliveryFaultKind KindOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            ObjectDisposedException => DeliveryFaultKind.ObjectDisposed,
            OperationCanceledException => DeliveryFaultKind.Cancelled,
            TimeoutException => DeliveryFaultKind.Timeout,
            InvalidOperationException => DeliveryFaultKind.InvalidOperation,
            NullReferenceException => DeliveryFaultKind.NullReference,
            InvalidCastException => DeliveryFaultKind.InvalidCast,
            IndexOutOfRangeException or KeyNotFoundException or ArgumentOutOfRangeException => DeliveryFaultKind.IndexOrKey,
            ArgumentException => DeliveryFaultKind.Argument,
            NotSupportedException or NotImplementedException => DeliveryFaultKind.NotSupported,
            UnauthorizedAccessException => DeliveryFaultKind.UnauthorizedAccess,
            System.ComponentModel.Win32Exception => DeliveryFaultKind.Win32,
            System.Runtime.InteropServices.COMException => DeliveryFaultKind.Com,
            IOException => DeliveryFaultKind.InputOutput,
            _ => DeliveryFaultKind.Other,
        };
    }
}

/// <summary>The repair's decision: whether the insertion was adjusted to the caret's context, or left as the fallback payload.</summary>
/// <remarks>
/// NAMED FOR WHAT IT IS, NOT WHEN IT WAS WRITTEN (plan-2 step 14). The payload used when no context
/// is available - and the one the clipboard gets when the target refuses - was called "legacy",
/// which said only that it came first. It is the fallback: the words as said, with one trailing
/// space appended only where there was none, so a paste can continue a sentence.
///
/// THIS IS WHAT THE REPAIR DECIDED, NOT WHAT THE DELIVERY WROTE. A commit refused after a
/// context-applied repair still copies the fallback to the clipboard; a commit can fail before
/// writing anything, or fail after a write whose effect is uncertain (a direct write lands before
/// its read-back is checked). The disposition establishes neither outcome; the delivery's route and
/// refusal say what happened, and nothing is retried. The numeric values are unchanged
/// (fallback 0, context 1); no production path serialises this enum by name - only the
/// <c>tools/delivery-uat</c> diagnostic prints it to a person.
/// </remarks>
public enum CursorRepairDisposition
{
    /// <summary>No caret context was applied: none was available, or the seam is one the repair does not touch. The insertion is the fallback payload.</summary>
    FallbackPayload,

    /// <summary>The insertion was adjusted to the caret's context.</summary>
    ContextApplied,
}

/// <summary>Low-cardinality disposition of leading continuation-casing repair at a text seam.</summary>
public enum CaseRepairDecision
{
    None,
    LowercasedFirst,
    AlreadyLower,
    KeptNothingLeft,
    KeptLineStart,
    KeptAfterTerminator,
    KeptAfterOpener,
    KeptNonContinuation,
    SkippedSmartInsertionDisabled,
    SkippedLanguageNotSupported,
    SkippedProtectedWord,
    SkippedMixedCaseOrAcronym,
    SkippedContainsDigit,
    SkippedPronounI,
    SkippedAlwaysCapitalized,
    SkippedPoliteForm,
    SkippedRecognizedName,
    SkippedLearnedWord,
    SkippedNotOrdinaryWord,
    SkippedOracleWarming,
    SkippedOracleUnavailable,
    SkippedOracleTimedOut,
    SkippedOracleKeep,
}

/// <param name="IsExplicitHistoryPaste">
/// The target is a window the person left before asking, so no field was frozen and the one in focus there is taken:
/// History's Paste, and a dictation started with the Dictate button in our own window.
/// </param>
public sealed record TextDeliveryOptions(
    bool RestoreClipboardAfterPaste,
    int ContextWindowCharacters,
    int MaximumDirectValueCharacters,
    bool CopyInsteadOfPaste = false,
    bool IsExplicitHistoryPaste = false,
    PasteTargetMode TargetMode = PasteTargetMode.WhereDictationStarted,
    bool SmartInsertionEnabled = true,
    bool ExcludeFromClipboardHistory = true,
    RemoteDesktopPasteMode RemoteDesktopPasteMode = RemoteDesktopPasteMode.Off)
{
    public static TextDeliveryOptions Default { get; } = new(
        RestoreClipboardAfterPaste: true,
        ContextWindowCharacters: 256,
        MaximumDirectValueCharacters: 16_384,
        CopyInsteadOfPaste: false,
        IsExplicitHistoryPaste: false,
        TargetMode: PasteTargetMode.WhereDictationStarted,
        SmartInsertionEnabled: true,
        ExcludeFromClipboardHistory: true,
        RemoteDesktopPasteMode: RemoteDesktopPasteMode.Off);
}

/// <summary>A take delivered with Casual mode on.</summary>
/// <param name="LeftOffMark">The full stop left off its end, which the next take in the same place puts back; null when there was none.</param>
public sealed record CasualTake(char? LeftOffMark);

/// <param name="SnippetExpanded">
/// True when the text carries a snippet's saved words. The cursor-aware repair is then not applied:
/// it owns seam spacing, seam capitalisation and cross-seam de-duplication, any of which would silently
/// edit a saved email address or signature, and "exactly as written" is the promise snippets are for
/// (macOS <c>KernelFinalizationWiring</c>, #628). The words are delivered as the fallback payload, by
/// the same routes as any other text, line breaks included. Stated at every call site rather than
/// defaulted, so no caller can deliver a snippet through the repair by leaving it out.
/// </param>
/// <param name="Screen">What was read from the window of this take, or null. It changes only what goes into the box that was read.</param>
/// <param name="TextBeforePolish">The same words before the AI polish, which may have taken a word out of a file name or a sentence apart.</param>
/// <param name="SavedWords">The spellings the user added, in any case. Another name read from the screen never replaces one.</param>
/// <param name="Casual">What Casual mode did to this take, or null when it is off.</param>
public sealed record TextDeliveryRequest(
    ProcessedText Text,
    TargetWindowId Target,
    string? LanguageCode,
    TextDeliveryOptions Options,
    bool SnippetExpanded,
    IReadOnlyList<string>? ProtectedWords = null,
    string? LockedLanguageCode = null,
    bool? EngineDetectsLanguage = null,
    ScreenTake? Screen = null,
    string? TextBeforePolish = null,
    IReadOnlyList<string>? SavedWords = null,
    CasualTake? Casual = null);

public sealed record CaretContext(
    TargetWindowId Target,
    string FocusedElementId,
    TextTargetKind TargetKind,
    string Left,
    string Selection,
    string Right,
    bool LeftReachedDocumentStart,
    bool RightReachedDocumentEnd,
    bool HasTextContext = true,
    bool SupportsDirectValueWrite = false,
    bool DirectValueWriteAtEnd = false,
    bool IsScreenDerived = false,
    bool IsUrlBarField = false,
    string? BaselineValue = null,
    string? ElementClassName = null,
    bool? IsControlEdit = null,
    // The focus is on a list entry, a button or the like, with no text and no value: nothing to paste into (#713).
    bool TakesNoText = false,
    // There is a text field, but its read ran out of time, so only the window and field can be compared (#713).
    bool TextUnread = false,
    // The ends of a take where a line break may be written into this box. Unread means neither (#770).
    TextEdges KeptEdgeBreaks = TextEdges.None,
    // How this box takes a line break. Unread means as the take carries it (#786).
    LineBreakForm LineBreaks = LineBreakForm.AsWritten,
    // The caret stands at the start of a line though text stands before it. Chrome leaves a new empty paragraph
    // out of Left, so only this tells it from the end of the line above. Asked only with nothing after the caret.
    bool CaretStartsLine = false,
    // Set on the context a full stop is put back in: a caret found on a new line at the commit has left it.
    bool StaysOnLine = false);

public sealed record TargetContextResult(
    TargetContextStatus Status,
    CaretContext? Context = null,
    TextDeliveryRefusalReason RefusalReason = TextDeliveryRefusalReason.None);

/// <param name="Text">The insertion adjusted to the caret's context: what a direct write or a paste puts at the caret.</param>
/// <param name="FallbackText">The fallback payload: what goes to the clipboard when the target refuses, or is pasted where no context could be read - the words as said, with a trailing space.</param>
public sealed record TextCommitRequest(
    ProcessedText Text,
    ProcessedText FallbackText,
    TargetWindowId Target,
    CaretContext? ExpectedContext,
    TextTargetKind TargetKind,
    TextDeliveryOptions Options,
    TextDeliveryRefusalReason ForcedRefusalReason = TextDeliveryRefusalReason.None,
    bool CandidateDeletesDictatedText = false,
    // The text carries changes read from the screen, or the full stop of the take before it: it stays out of
    // clipboard history, and the plain words take its place on a clipboard that is not restored.
    bool ScreenShaped = false,
    // The spaces right before the caret that the text takes the place of, seen there in ExpectedContext.
    int ReplacedSpaces = 0);

/// <param name="ClipboardRestored">The person's clipboard was put back after the paste borrowed it.</param>
/// <param name="ClipboardUncertain">
/// The paste borrowed the clipboard, it was still ours to give back, and the restore failed: it may hold
/// the dictated words, or nothing, in place of what the person had. False when the restore landed, when
/// a newer write was left alone (not ours to undo), and when nothing was borrowed.
/// </param>
public sealed record TextCommitResult(
    TextDeliveryRoute Route,
    bool Delivered,
    bool ClipboardFallback,
    bool ClipboardRestored,
    TextDeliveryRefusalReason RefusalReason = TextDeliveryRefusalReason.None,
    bool ClipboardUncertain = false,
    PasteArrivalStatus ArrivalStatus = PasteArrivalStatus.NotAttempted,
    int? ArrivalElapsedMilliseconds = null,
    bool ClipboardCleanupPending = false,
    string? RemoteDesktopAppName = null,
    PasteKeyDiagnostic? PasteKeys = null,
    bool PasteStopped = false)
{
    /// <summary>For a paste whose arrival is read after the call returns: what was seen, once it is known.</summary>
    public Task<PasteArrivalStatus>? LaterArrival { get; init; }
}

/// <summary>A name that was heard one way and written as the screen shows it.</summary>
public sealed record ScreenNamePair(string Heard, string Shown);

/// <param name="PasteStopped">Somebody else wrote to the clipboard, while a paste was being tried again (#499) or before the words could be left on it for the person (#555): nothing was sent, written or restored over theirs.</param>
/// <param name="Fault">The defect that stopped the delivery, for <see cref="TextDeliveryRefusalReason.DeliveryFaulted"/> and <see cref="TextDeliveryRefusalReason.DeliveryDisposed"/>; null otherwise.</param>
/// <param name="ClipboardUncertain">Carried from <see cref="TextCommitResult.ClipboardUncertain"/>: the clipboard could not be given back, and the person is told.</param>
/// <param name="DeliveredText">The actual text delivered into the target (after seam repair), when delivered, without a full stop put back for the take before it; never logged.</param>
public sealed record DeliveryResult(
    DictationSessionId SessionId,
    bool Delivered,
    bool ClipboardFallback,
    TextDeliveryRoute Route = TextDeliveryRoute.None,
    TextDeliveryRefusalReason RefusalReason = TextDeliveryRefusalReason.None,
    CursorRepairDisposition RepairDisposition = CursorRepairDisposition.FallbackPayload,
    bool ClipboardRestored = false,
    DeliveryFault? Fault = null,
    bool ClipboardUncertain = false,
    PasteArrivalStatus ArrivalStatus = PasteArrivalStatus.NotAttempted,
    int? ArrivalElapsedMilliseconds = null,
    string? DeliveredText = null,
    bool LowercasedFirst = false,
    CaseRepairDecision CaseDecision = CaseRepairDecision.None,
    bool CandidateDeletesDictatedText = false,
    bool ClipboardCleanupPending = false,
    string? RemoteDesktopAppName = null,
    PasteKeyDiagnostic? PasteKeys = null,
    bool PasteStopped = false,
    // A spelling read from the screen went into the box, so what happens to it there teaches nothing.
    bool ScreenSpellingApplied = false,
    // The take was only line breaks and this target takes none, so nothing was done (#770).
    bool NothingToWrite = false,
    // A name read from the screen that is worth a place in the Dictionary; never logged.
    ScreenNamePair? ScreenNameToLearn = null)
{
    /// <summary>Carried from <see cref="TextCommitResult.LaterArrival"/>.</summary>
    public Task<PasteArrivalStatus>? LaterArrival { get; init; }
}

public interface ITextTargetAdapter
{
    Task<TargetContextResult> CaptureContextAsync(
        TargetWindowId target,
        TextDeliveryOptions options,
        CancellationToken cancellationToken = default);

    Task<TextCommitResult> CommitAsync(
        TextCommitRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Puts the text on the clipboard and leaves every window alone.</summary>
    /// <remarks>
    /// A DELIVERY IN ITS OWN RIGHT, NOT A FALLBACK. The fallback path reaches the clipboard THROUGH
    /// the target: it validates the window, reads the caret context, repairs the spacing for where
    /// the text was going to land, and only then gives up. Somebody who asked for the clipboard is
    /// not going anywhere, so all of that is work done for a destination that does not exist - and
    /// it is not free. Capturing the context can bring the old window back to the front, it can fail
    /// and stop the copy that was the whole point, and the repaired text is not the text that was
    /// said.
    /// </remarks>
    /// <param name="keepOutOfHistory">Marks the copy so Windows' clipboard history and cloud clipboard skip it.</param>
    Task<TextCommitResult> CopyOnlyAsync(
        ProcessedText text,
        bool keepOutOfHistory,
        CancellationToken cancellationToken = default);
}

public interface ITextDelivery
{
    Task<DeliveryResult> DeliverAsync(
        TextDeliveryRequest request,
        CancellationToken cancellationToken = default);
}
