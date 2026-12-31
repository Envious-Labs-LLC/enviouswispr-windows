using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Presentation;

/// <summary>The one sentence the user reads about where their words went.</summary>
/// <remarks>
/// MOVED OUT OF THE APP SO A TEST CAN READ IT. Every sentence here is user-facing copy, and while it
/// lived beside the window it was reachable only by a gate that read the source as text. That is the
/// weaker instrument: it can see that an arm was written and cannot see what the arm ANSWERS. The
/// defect that caused the move is exactly the kind text cannot catch - a copy the user asked for
/// fell through to "Pasted safely", which named a paste that never happened, and every arm involved
/// was present and correctly spelled.
///
/// ORDER IS THE WHOLE BEHAVIOUR. A requested copy IS delivered, so it reaches the delivered arms and
/// has to be answered before the two that talk about pasting.
///
/// WORDS THAT LANDED RAISE NO PILL, as on macOS (`PipelineStateChangePlanner.swift`, the `.complete`
/// arm resolves to the pipeline's hidden overlay): the words appearing in front of the person already
/// say it, and a "Dictation complete" card over their work after every take is noise. The sentence
/// still reaches the status line and the tray. A requested copy keeps a short pill because nothing
/// visible happened where the person is looking; every warning and error keeps its pill.
/// </remarks>
public static class DeliveryStatusReport
{
    /// <summary>Whether this delivery's message is the one about polish, so its reason is seen.</summary>
    /// <remarks>
    /// ONLY WHERE THE WORDS WENT INTO THE APP: a copy-only ending has its own sentence, which is the one the person
    /// must act on. Not for a remote desktop: whether the keystroke arrived is unknown, which its own line says.
    /// </remarks>
    public static bool SaysShortfall(DeliveryResult result) => result is
    {
        Delivered: true,
        ClipboardUncertain: false,
        Route: not TextDeliveryRoute.ClipboardOnly,
        RemoteDesktopAppName: null or "",
    };

    /// <summary>Said while the words are on their way, naming where this take sends them.</summary>
    public static DictationStatus Delivering(TextDeliveryOptions options) => DictationStatus.Processing(options switch
    {
        { CopyInsteadOfPaste: true } => Loc.T("Copying to your clipboard..."),
        { TargetMode: PasteTargetMode.WhereCursorIsAtRelease } => Loc.T("Delivering to the app you finished in..."),
        _ => Loc.T("Delivering to the app you started in..."),
    });

    /// <summary>Turns a delivery into the sentence shown on the status line, and the pill when one is due.</summary>
    public static DictationStatus For(DeliveryResult result, PolishShortfall? shortfall = null) => result switch
    {
        // A CLIPBOARD THAT COULD NOT BE GIVEN BACK IS SAID FIRST (#242): the paste borrowed it, the restore
        // failed, and it may now hold these words instead of what the person had copied. Every other arm
        // would read as a clean finish. A newer write left alone is not this - that clipboard is theirs.
        { Delivered: true, ClipboardUncertain: true } =>
            DictationStatus.Warning(Loc.T("Pasted, but your clipboard could not be restored")),
        { ClipboardUncertain: true } =>
            DictationStatus.Warning(Loc.T("Clipboard unavailable and could not be restored. Text is held safely in memory")).OfferingHeldText(),
        // THE MAC'S LINES, FOUNDER-LOCKED THERE (`DictationNarrator`, `.polishFailed`, `.translationFailed`).
        _ when shortfall is not null && SaysShortfall(result) => DictationStatus.WithoutPolish(shortfall),
        { Delivered: true, Route: TextDeliveryRoute.UiAutomationValue } =>
            DictationStatus.Quiet(Loc.T("Inserted safely")),

        // BEFORE THE TWO PASTE SENTENCES, because a requested copy is delivered and would otherwise
        // fall into them and tell the user it pasted somewhere it never went.
        { Delivered: true, Route: TextDeliveryRoute.ClipboardOnly } =>
            DictationStatus.Success(Loc.T("Copied to your clipboard")),
        { Delivered: true, RemoteDesktopAppName.Length: > 0 } =>
            DictationStatus.Quiet(Loc.T("Sent Ctrl+V; text kept on clipboard")),
        { Delivered: true, ClipboardRestored: true } =>
            DictationStatus.Quiet(Loc.T("Pasted safely and restored your clipboard")),
        { Delivered: true } => DictationStatus.Quiet(Loc.T("Pasted safely")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.ProtectedField } =>
            DictationStatus.Warning(Loc.T("Protected field: copied only. Paste manually if intended")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.ElevatedTarget } =>
            DictationStatus.CopiedOnly(Loc.T("Windows blocked the elevated app, so the text was copied only. Press Ctrl+V")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.TargetChanged } =>
            DictationStatus.CopiedOnly(Loc.T("The target changed, so the text was copied only to protect it. Press Ctrl+V")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.UnsafeMultilineTarget } =>
            DictationStatus.CopiedOnly(Loc.T("Line breaks can run commands here, so the text was copied only. Paste it yourself")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.UnsupportedTarget } =>
            DictationStatus.CopiedOnly(Loc.T("Automatic paste is unsafe here, so the text was copied only. Press Ctrl+V")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.InputStateUnsafe } =>
            DictationStatus.Warning(Loc.T("A key was held, so the text was copied only. Paste manually")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.RemoteDesktopTarget } =>
            DictationStatus.Warning(Loc.T("Copied. Paste it yourself.")),
        { ClipboardFallback: true, RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable } =>
            DictationStatus.Warning(Loc.T("Windows accessibility did not answer, so the text was copied only. Press Ctrl+V")),
        { ClipboardFallback: true } => DictationStatus.Warning(Loc.T("Copied. Press Ctrl+V")),
        // NOT "COPIED" AND NOT CTRL+V (#499): the clipboard holds the person's own newer copy, and pasting would
        // put that down instead of what they said.
        { PasteStopped: true } => DictationStatus.Warning(Loc.T("Paste stopped. Text is held safely in memory")).OfferingHeldText(),
        { RefusalReason: TextDeliveryRefusalReason.ClipboardUnavailable } =>
            DictationStatus.Warning(Loc.T("Clipboard unavailable. Text is held safely in memory")).OfferingHeldText(),
        { RefusalReason: TextDeliveryRefusalReason.DirectWriteUnverified } =>
            DictationStatus.Warning(Loc.T("Insertion could not be verified. Text is held safely in memory")).OfferingHeldText(),
        // EACH WAY THE WORDS DID NOT LAND HAS ITS OWN SENTENCE (plan-2 step 13), and every one ends
        // the same way: the text is held. Accessibility that did not answer, a delivery cancelled, a
        // delivery whose Windows link was already closed, a fault - the person reads which, and the
        // log carries the same name.
        { RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable } =>
            DictationStatus.Warning(Loc.T("Windows accessibility did not answer. Text is held safely in memory")).OfferingHeldText(),
        { RefusalReason: TextDeliveryRefusalReason.Cancelled } =>
            DictationStatus.Warning(Loc.T("Text delivery was cancelled. Text is held safely in memory")).OfferingHeldText(),
        { RefusalReason: TextDeliveryRefusalReason.DeliveryDisposed } =>
            DictationStatus.Warning(Loc.T("Text delivery was no longer available. Text is held safely in memory")).OfferingHeldText(),
        { RefusalReason: TextDeliveryRefusalReason.DeliveryFaulted } =>
            DictationStatus.Error(Loc.T("Text delivery failed unexpectedly. Text is held safely in memory")).OfferingHeldText(),
        _ => DictationStatus.Error(Loc.T("Text delivery stopped safely")),
    };
}
