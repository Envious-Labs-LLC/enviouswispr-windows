using EnviousWispr.Core.Localization;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace EnviousWispr.App;

/// <summary>What the copy buttons say after a press: "Copied" only once the words are on the clipboard (#618).</summary>
public sealed partial class MainWindow
{
    /// <summary>What every copy button says when another program kept the clipboard busy (#618).</summary>
    internal static string ClipboardBusyMessage => Loc.T("Another app is using the clipboard. Try again.");

    /// <summary>Reads the busy answer aloud from a control that stays on the page.</summary>
    internal static void AnnounceClipboardBusy(FrameworkElement source) =>
        Speak(source, ClipboardBusyMessage, AutomationNotificationKind.ActionAborted);

    /// <summary>Says what a button's "Copied" shows: a changed label inside a button is not read out.</summary>
    internal static void AnnounceCopied(FrameworkElement source) => Speak(source, Loc.T("Copied"));

    /// <summary>Reads words aloud once, from a control on the page the person is looking at.</summary>
    /// <remarks>
    /// A NOTIFICATION, NOT A LIVE REGION: the words sit in a different place on each page, one of them inside a
    /// card's template, and a live region does not read the same words a second time.
    /// </remarks>
    private static void Speak(
        FrameworkElement source,
        string words,
        AutomationNotificationKind kind = AutomationNotificationKind.ActionCompleted)
    {
        if (!IsOnAVisiblePage(source))
        {
            return;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(source)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(source);
        peer?.RaiseNotificationEvent(
            kind,
            AutomationNotificationProcessing.ImportantMostRecent,
            words,
            "EnviousWisprNotice");
    }

    private static string OriginalCopiedNotice => Loc.T("Original words copied to clipboard.");

    /// <summary>Copies a card's words. Busy: says so on the card and aloud, and never "Copied".</summary>
    private async Task<bool> TryCopyFromCardAsync(Guid entryId, string text)
    {
        ClearCardCopyAnswer(entryId);
        var copied = await WindowsClipboardText.TryCopyAsync(text).ConfigureAwait(true);
        if (_shuttingDownProductWindows)
        {
            return false;
        }

        // Again: an earlier press on this card may have answered while this one waited.
        ClearCardCopyAnswer(entryId);
        if (!copied)
        {
            SetCardInlineNotice(entryId, ClipboardBusyMessage);
            AnnounceClipboardBusy(HistoryList);
        }

        return copied;
    }

    /// <summary>Removes the card's last copy answer, so "Copied" and the busy message are never up together.</summary>
    private void ClearCardCopyAnswer(Guid entryId)
    {
        // The card has one notice line, and a playback or save message on it is not a copy's to remove.
        if (_cardInlineNotices.TryGetValue(entryId, out var notice)
            && (notice == ClipboardBusyMessage || notice == OriginalCopiedNotice))
        {
            ClearCardInlineNotice(entryId);
        }

        _copyPrimaryResetVersions.Remove(entryId);
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetCopiedPrimary(false);
        }
    }

    /// <summary>One count for every card, so a late reset never matches a newer "Copied".</summary>
    private int _copyPrimaryResetSequence;

    private async Task ResetPrimaryCopyBadgeAfterDelayAsync(Guid entryId, int expectedVersion)
    {
        await Task.Delay(2000).ConfigureAwait(true);
        if (_shuttingDownProductWindows
            || !_copyPrimaryResetVersions.TryGetValue(entryId, out var current)
            || current != expectedVersion)
        {
            return;
        }

        _copyPrimaryResetVersions.Remove(entryId);
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetCopiedPrimary(false);
        }
    }

    /// <summary>The copy answer on the card and the explanation it covered, which the next press puts back.</summary>
    private (string Answer, string Body)? _recoveryCopyAnswer;

    private void ShowRecoveryCopyAnswer(string answer)
    {
        ClearRecoveryCopyAnswer();
        _recoveryCopyAnswer = (answer, RecoveryBodyText.Text);
        RecoveryBodyText.Text = answer;
    }

    private void ClearRecoveryCopyAnswer()
    {
        // Only while the answer is still what the card says: other paths write this line too.
        if (_recoveryCopyAnswer is { } shown && string.Equals(RecoveryBodyText.Text, shown.Answer, StringComparison.Ordinal))
        {
            RecoveryBodyText.Text = shown.Body;
        }

        _recoveryCopyAnswer = null;
    }

    /// <summary>Removes the last copy answer, so "Copied" and the busy message are never up together.</summary>
    private void ClearTranscribeFileCopyAnswer()
    {
        ResetTranscribeFileCopyVisual();
        if (OperationInfoBar.IsOpen
            && string.Equals(OperationInfoBar.Message, ClipboardBusyMessage, StringComparison.Ordinal))
        {
            CancelNotificationEntrance();
            OperationInfoBar.IsOpen = false;
        }
    }

    private async Task ResetTranscribeFileCopyBadgeAfterDelayAsync(int expectedVersion)
    {
        await Task.Delay(2000).ConfigureAwait(true);
        if (_shuttingDownProductWindows || _transcribeFileCopyVersion != expectedVersion)
        {
            return;
        }

        ResetTranscribeFileCopyVisual();
    }

    private void ResetTranscribeFileCopyVisual()
    {
        _transcribeFileCopyVersion++;
        if (TranscribeFileCopyIcon is not null && TranscribeFileCopyText is not null)
        {
            TranscribeFileCopyIcon.Glyph = "\uE8C8";
            TranscribeFileCopyText.Text = Loc.T("Copy");
        }
    }
}
