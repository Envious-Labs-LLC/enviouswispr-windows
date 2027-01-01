using EnviousWispr.Presentation;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.App;

/// <summary>A meeting's name on its History card: the pencil, the field and the one write it makes.</summary>
public sealed partial class MainWindow
{
    private static string MeetingRenameFailed => Loc.T("The new name couldn't be saved.");
    private readonly MeetingTitleEdit _titleEdit = new();
    private Task _titleWrite = Task.CompletedTask; // the last write sent, which the exit waits for

    private async void CardRenameMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HistoryItemViewModel card } button || !card.CanRename)
        {
            return;
        }

        var meetingId = card.MeetingId;
        // The field opens with the words the card shows; left as they are, nothing is written.
        var stored = card.NameToRename;
        // The History row holds a cut copy of a very long name. The field takes the whole one, or saving it would
        // throw the rest away.
        if (stored?.EndsWith("...", StringComparison.Ordinal) == true && _meetingHost is { } host)
        {
            var openBefore = _titleEdit.MeetingId;
            stored = null;
            try
            {
                stored = (await host.LoadDetailAsync(meetingId).ConfigureAwait(true)) is { Record: var record } ? MeetingShownText.Title(record) : null;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Said below: with no whole name there is no field.
            }

            if (_titleEdit.MeetingId is { } openNow && openNow != openBefore)
            {
                return; // another field was opened while the name was read
            }

            if (stored is null)
            {
                ShowMessage(MeetingRenameFailed, string.Empty, InfoBarSeverity.Warning);
                return;
            }
        }

        var left = _titleEdit.Begin(meetingId, stored);
        NotifyTitleCards();
        _ = SaveMeetingTitleAsync(left);
        if ((button.Parent as FrameworkElement)?.FindName("MeetingTitleBox") is TextBox box)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            });
        }
    }

    // The list hands its cards from meeting to meeting, so a box speaks only for the meeting it now shows.
    private void CardMeetingTitleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: HistoryItemViewModel { IsRenaming: true } card } box)
        {
            _titleEdit.Typed(card.MeetingId, box.Text);
        }
    }

    private async void CardMeetingTitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)
            || sender is not TextBox { DataContext: HistoryItemViewModel { IsRenaming: true } card } box)
        {
            return;
        }

        e.Handled = true;
        var meetingId = card.MeetingId;
        await (e.Key == VirtualKey.Escape ? CancelMeetingTitleEditAsync() : CommitMeetingTitleAsync()).ConfigureAwait(true);

        // By keyboard the field opened from the name, so the keyboard goes back to it.
        if (!_titleEdit.IsOpenFor(meetingId))
        {
            DispatcherQueue.TryEnqueue(() => FocusMeetingTitle(meetingId));
        }
    }

    // Closing the field reloads the list, which can draw the card again: it is looked up by its meeting.
    private void FocusMeetingTitle(Guid meetingId)
    {
        HistoryList.UpdateLayout();
        if (_renderedHistoryItems.FirstOrDefault(card => card.MeetingId == meetingId) is { } card
            && HistoryList.ContainerFromItem(card) is { } container)
        {
            FindDescendantByName<Button>(container, "MeetingTitleButton")?.Focus(FocusState.Keyboard);
        }
    }

    // Back from a meeting returns to that meeting's card, or to the Meetings tab when it is not listed (#798).
    private async Task ReturnToMeetingCardAsync(Guid? meetingId)
    {
        await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
        if (_shuttingDownProductWindows || Content?.XamlRoot is not { } root || _historyKindFilter != HistoryKindFilter.Meeting)
        {
            return;
        }

        // Only the page switch may have moved the focus since the press: a person who has gone elsewhere stays there.
        var now = FocusManager.GetFocusedElement(root) as UIElement;
        if (now is not null && IsStillOnScreen(now) && !ReferenceEquals(now, SidebarResizeHandle) &&
            !ReferenceEquals(now, FocusManager.FindFirstFocusableElement(MainContentGrid)))
        {
            return;
        }

        HistoryList.UpdateLayout();
        if (meetingId is { } id && _renderedHistoryItems.FirstOrDefault(card => card.MeetingId == id) is { } shown)
        {
            HistoryList.ScrollIntoView(shown);
            HistoryList.UpdateLayout();
            if (HistoryList.ContainerFromItem(shown) is Control container && container.Focus(FocusState.Programmatic))
            {
                return;
            }
        }

        HistoryFilterMeetingButton?.Focus(FocusState.Programmatic);
    }

    private void CardMeetingTitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // Not for the box's own right-click menu, and not for a box that now shows another meeting.
        if (sender is TextBox { DataContext: HistoryItemViewModel { IsRenaming: true } } box
            && box.ContextFlyout?.IsOpen != true
            && box.SelectionFlyout?.IsOpen != true)
        {
            LeaveMeetingTitleEdit();
        }
    }

    private void CardMeetingTitleRetry_Click(object sender, RoutedEventArgs e) => _ = CommitMeetingTitleAsync();

    private void CardMeetingTitleCancel_Click(object sender, RoutedEventArgs e) => _ = CancelMeetingTitleEditAsync();

    private void CardMeetingTitle_PointerEntered(object sender, PointerRoutedEventArgs e) => ShowPencil(sender, true);

    private void CardMeetingTitle_PointerExited(object sender, PointerRoutedEventArgs e) =>
        ShowPencil(sender, sender is Button { FocusState: FocusState.Keyboard });

    private void CardMeetingTitle_GotFocus(object sender, RoutedEventArgs e) =>
        ShowPencil(sender, sender is Button { FocusState: FocusState.Keyboard });

    private void CardMeetingTitle_LostFocus(object sender, RoutedEventArgs e) => ShowPencil(sender, false);

    private static void ShowPencil(object sender, bool shown)
    {
        if ((sender as FrameworkElement)?.FindName("MeetingTitlePencil") is UIElement pencil)
        {
            pencil.Opacity = shown ? 1 : 0;
        }
    }

    private void LeaveMeetingTitleEdit()
    {
        if (_titleEdit.MeetingId is null)
        {
            return;
        }

        var save = _titleEdit.Leave();
        NotifyTitleCards();
        _ = save is null ? ReloadAfterRenameAsync() : SaveMeetingTitleAsync(save);
    }

    // The card being renamed can be filtered or searched away by the page just drawn.
    private void DropMeetingTitleEditIfCardGone(IReadOnlyList<HistoryItemViewModel> renderedCards)
    {
        if (_titleEdit.MeetingId is { } renaming && !renderedCards.Any(card => card.MeetingId == renaming))
        {
            DropMeetingTitleEdit();
        }
    }

    /// <summary>The card is gone: what was typed is saved to its meeting, a name that already failed is dropped.</summary>
    private void DropMeetingTitleEdit()
    {
        var save = _titleEdit.Leave();
        _titleEdit.Cancel();
        _ = SaveMeetingTitleAsync(save);
    }

    /// <summary>Return and Try again. With nothing to write the field still closes, so the cards are told.</summary>
    private Task CommitMeetingTitleAsync()
    {
        var save = _titleEdit.Commit();
        NotifyTitleCards();
        return save is null ? ReloadAfterRenameAsync() : SaveMeetingTitleAsync(save);
    }

    private Task CancelMeetingTitleEditAsync()
    {
        _titleEdit.Cancel();
        NotifyTitleCards();
        return ReloadAfterRenameAsync();
    }

    private async Task SaveMeetingTitleAsync(MeetingTitleSave? save)
    {
        if (save is null || _meetingHost is not { } host)
        {
            return;
        }

        NotifyTitleCards();
        var saved = false;
        var gone = false;
        try
        {
            var write = host.RenameMeetingAsync(save.MeetingId, save.Title);
            _titleWrite = write;
            saved = await write.ConfigureAwait(true);
            gone = !saved && !_shuttingDownProductWindows
                && await host.LoadDetailAsync(save.MeetingId).ConfigureAwait(true) is not { Record.DeletionRequested: false };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Whatever refused the write, the field says so and can be used again.
        }

        if (saved)
        {
            _meetingEdits?.ForgetTitle(save.MeetingId);
        }

        if (_shuttingDownProductWindows)
        {
            return;
        }

        var stillOpen = _titleEdit.Finish(save.MeetingId, saved || gone);
        NotifyTitleCards();
        if (!saved && !gone)
        {
            if (stillOpen && _renderedHistoryItems.Any(card => card.IsRenaming))
            {
                Announce(MeetingRenameFailed);
            }
            else
            {
                ShowMessage(MeetingRenameFailed, string.Empty, InfoBarSeverity.Warning);
            }
        }

        await ReloadAfterRenameAsync().ConfigureAwait(true);
    }

    private void NotifyTitleCards()
    {
        foreach (var card in _renderedHistoryItems)
        {
            card.NotifyTitleEdit();
        }
    }

    // A card held back while its field was open takes what changed meanwhile.
    private Task ReloadAfterRenameAsync() =>
        _titleEdit.MeetingId is null && !_shuttingDownProductWindows ? ReloadHistoryAsync() : Task.CompletedTask;

    public sealed partial class HistoryItemViewModel
    {
        public Guid MeetingId => _entry.MeetingId ?? Guid.Empty;

        public string? StoredMeetingTitle => HistoryMeetingTitle.Stored(_entry.TargetAppName);

        public string MeetingTitle => IsMeeting ? HistoryMeetingTitle.Shown(NameToRename, _entry.CreatedAt) : string.Empty;

        /// <summary>The entry a saved file is named from: a meeting by the name its card shows.</summary>
        public DictationHistoryEntry ExportEntry => IsMeeting ? _entry with { TargetAppName = NameToRename ?? Loc.T("Untitled meeting") } : _entry;

        /// <summary>The name in the app's language where the app gave it, else the stored one.</summary>
        public string? NameToRename =>
            MeetingShown is { Title: { } shown } read && read.StoredTitle == StoredMeetingTitle ? shown : StoredMeetingTitle;

        public bool IsRenaming => IsMeeting && _titleEdit.IsOpenFor(MeetingId);

        public Visibility MeetingTitleButtonVisibility =>
            IsMeeting && !IsRenaming ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MeetingTitleEditorVisibility => IsRenaming ? Visibility.Visible : Visibility.Collapsed;

        public bool CanRename => !_isSelectionMode;

        public string RenameMeetingName => Loc.Format("{0}, Rename meeting", MeetingTitle);

        public string OpenMeetingName => Loc.Format("Open {0}", MeetingTitle);

        public string TitleDraft => IsRenaming ? _titleEdit.Draft : string.Empty;

        public bool IsSavingTitle => IsRenaming && _titleEdit.IsSaving;

        public Visibility RenameFailedVisibility =>
            IsRenaming && _titleEdit.IsFailed ? Visibility.Visible : Visibility.Collapsed;

        public void NotifyTitleEdit() => Notify(
            nameof(MeetingTitleButtonVisibility),
            nameof(MeetingTitleEditorVisibility),
            nameof(TitleDraft),
            nameof(IsSavingTitle),
            nameof(RenameFailedVisibility));
    }
}
