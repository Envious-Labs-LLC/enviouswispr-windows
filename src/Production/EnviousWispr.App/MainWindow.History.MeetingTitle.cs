using EnviousWispr.Presentation;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>A meeting's name on its History card: the pencil, the field and the one write it makes.</summary>
public sealed partial class MainWindow
{
    private const string MeetingRenameFailed = "The new name couldn't be saved.";
    private readonly MeetingTitleEdit _titleEdit = new();
    private Task _titleWrite = Task.CompletedTask; // the last write sent, which the exit waits for

    private void CardRenameMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HistoryItemViewModel card } button || !card.CanRename)
        {
            return;
        }

        var left = _titleEdit.Begin(card.MeetingId, card.StoredMeetingTitle);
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
        var editor = box.Parent as FrameworkElement;
        if (e.Key == VirtualKey.Escape)
        {
            CancelMeetingTitleEdit();
        }
        else
        {
            await SaveMeetingTitleAsync(_titleEdit.Commit()).ConfigureAwait(true);
        }

        // By keyboard the field opened from the name, so the keyboard goes back to it.
        if (!card.IsRenaming && editor?.Parent is Panel panel)
        {
            DispatcherQueue.TryEnqueue(() => panel.Children.OfType<Button>()
                .FirstOrDefault(button => button.Visibility == Visibility.Visible)?.Focus(FocusState.Keyboard));
        }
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

    private void CardMeetingTitleRetry_Click(object sender, RoutedEventArgs e) =>
        _ = SaveMeetingTitleAsync(_titleEdit.Commit());

    private void CardMeetingTitleCancel_Click(object sender, RoutedEventArgs e) => CancelMeetingTitleEdit();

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

    /// <summary>The card is gone: what was typed is saved to its meeting, a name that already failed is dropped.</summary>
    private void DropMeetingTitleEdit()
    {
        var save = _titleEdit.Leave();
        _titleEdit.Cancel();
        _ = SaveMeetingTitleAsync(save);
    }

    private void CancelMeetingTitleEdit()
    {
        _titleEdit.Cancel();
        NotifyTitleCards();
        _ = ReloadAfterRenameAsync();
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
}
