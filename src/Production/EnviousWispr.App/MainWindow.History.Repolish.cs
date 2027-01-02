using EnviousWispr.App.Controls;
using EnviousWispr.Core.History;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using EnviousWispr.Core.Localization;
using Words = EnviousWispr.Presentation.HistoryRepolishPresentation;

namespace EnviousWispr.App;

/// <summary>
/// "Re-polish" on a History entry: the new version is shown beside the current one and saved only on "Keep new",
/// in the Mac's words. Ref: #653.
/// </summary>
public sealed partial class MainWindow
{
    private async void CardRepolishButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepolishing || _isBulkDeletingHistory)
        {
            return;
        }

        if (ResolveCardDataContext(sender) is not { } selected)
        {
            return;
        }

        if (selected.IsTemporary)
        {
            SetCardInlineNotice(selected.Id, Loc.T("Choose Keep first before re-polishing an Escape Recovery dictation."));
            return;
        }

        var readiness = GetCurrentPolishReadiness();
        if (!readiness.IsEnabled || !readiness.IsReady)
        {
            SetCardInlineNotice(
                selected.Id,
                readiness.IsEnabled
                    ? Loc.Format("AI Polish is not ready ({0}). Finish setup in AI Polish settings.", readiness.StatusText)
                    : Loc.T("AI Polish is off. Enable an AI Polish provider in settings first."));
            UpdateHistoryPolishState();
            return;
        }

        _activeHistoryCardId = selected.Id;
        ClearCardInlineNotice(selected.Id);
        _isRepolishing = true;
        _repolishingHistoryEntryId = selected.Id;
        UpdateHistorySelectionDependentButtons();

        // The card's running line and its button are the ones "Transcribe again" uses; what it said before comes back.
        (string Text, string? Action)? earlier = _rerunLines.TryGetValue(selected.Id, out var line) ? line : null;
        using var cancel = new CancellationTokenSource();
        _rerunCancel = cancel;
        // An earlier Undo must not be pressed as this run's Cancel.
        ShowRerunLine(selected.Id, null);
        var announced = false;
        var run = new HistoryRepolishRun(OnPart: progress => DispatcherQueue.TryEnqueue(() =>
        {
            if (_rerunCancel != cancel || cancel.IsCancellationRequested)
            {
                return;
            }

            SetRerunLine(selected.Id, Words.RunningLine(progress), Words.CancelText);
            if (!announced)
            {
                announced = true;
                AnnounceRerunLine(selected.Id);
            }
        }));

        void EndRunningLine()
        {
            if (_rerunCancel != cancel)
            {
                return;
            }

            _rerunCancel = null;
            // Leaving History ends an Undo offer, and its button must not come back without it.
            ShowRerunLine(selected.Id, earlier is { Action: not null } && !_rerunUndos.Has(selected.Id) ? null : earlier);
        }

        try
        {
            var written = await _session.History.PrepareRepolishAsync(selected.Id, run, cancel.Token).ConfigureAwait(true);
            while (written.Question is { } question && !_session.Closing)
            {
                if (!await AskToRepolishLongEntryAsync(question).ConfigureAwait(true))
                {
                    return;
                }

                written = await _session.History
                    .PrepareRepolishAsync(selected.Id, run with { Approved = question }, cancel.Token)
                    .ConfigureAwait(true);
            }

            EndRunningLine();
            if (written.Status == HistoryRepolishStatus.Stopped)
            {
                return;
            }

            if (written.Status == HistoryRepolishStatus.Closing || _session.Closing)
            {
                return;
            }

            if (written.Proposal is not { } proposal)
            {
                SetCardInlineNotice(selected.Id, RepolishFailureText(written.Status));
                return;
            }

            // The version is written: the card stops showing work while the person compares.
            _repolishingHistoryEntryId = null;
            UpdateHistorySelectionDependentButtons();

            var choice = await ShowCompareVersionsAsync(proposal).ConfigureAwait(true);
            if (choice is null)
            {
                SetCardInlineNotice(selected.Id, Loc.T("The new version was not shown, so nothing changed."));
                return;
            }

            if (choice != ContentDialogResult.Primary || _session.Closing)
            {
                return;
            }

            var kept = await _session.History.KeepRepolishAsync(proposal).ConfigureAwait(true);
            if (kept.Status == HistoryRepolishStatus.Closing || _session.Closing)
            {
                return;
            }

            if (kept.Succeeded)
            {
                // An earlier "Transcribe again" result and its Undo are about the text that was just replaced.
                _rerunUndos.Forget(selected.Id);
                ShowRerunLine(selected.Id, null);
                _editsViewModes.Remove(selected.Id);
                await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
            }
            else
            {
                SetCardInlineNotice(selected.Id, RepolishFailureText(kept.Status));
            }
        }
        finally
        {
            EndRunningLine();
            _isRepolishing = false;
            _repolishingHistoryEntryId = null;
            UpdateHistorySelectionDependentButtons();
        }
    }

    private static string RepolishFailureText(HistoryRepolishStatus status) => status switch
    {
        HistoryRepolishStatus.NoProviderConfigured => Loc.T("Enable an AI polish provider in settings first."),
        HistoryRepolishStatus.EscapeRecoveryEntryMustBeKept => Loc.T("Choose Keep before re-polishing this entry."),
        HistoryRepolishStatus.PolishRefused => Loc.T("The active AI polish provider returned no updated transcript."),
        HistoryRepolishStatus.SnippetPolishRejected => Loc.T("AI Polish changed your snippet text, so this dictation was left as it was."),
        HistoryRepolishStatus.SnippetOnly => Loc.T("This dictation is only snippet text, so there is nothing to polish."),
        HistoryRepolishStatus.AiChanged => Loc.T("AI Polish did not run because the AI changed after this started. Your words were kept."),
        HistoryRepolishStatus.StaleEntry => Loc.T("The saved text changed."),
        HistoryRepolishStatus.EntryNotFound => Loc.T("This entry may have already been removed."),
        HistoryRepolishStatus.EntryExpired => Loc.T("This entry is past retention."),
        _ => Loc.T("The AI polish service encountered an error."),
    };

    private void ShowRerunLine(Guid entryId, (string Text, string? Action)? line)
    {
        if (line is { } said)
        {
            SetRerunLine(entryId, said.Text, said.Action);
            return;
        }

        _rerunLines.Remove(entryId);
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetRerunLine(null, null);
        }
    }

    private async Task<bool> AskToRepolishLongEntryAsync(HistoryRepolishQuestion question)
    {
        if (WindowRoot.XamlRoot is not { } root)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Words.QuestionTitle,
            Content = new TextBlock { Text = Words.QuestionBody(question), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Words.ConfirmText,
            CloseButtonText = Words.CancelText,
            DefaultButton = ContentDialogButton.Close,
        };
        return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>Null when the dialog could not be shown. Escape and Enter both keep the current version.</summary>
    private async Task<ContentDialogResult?> ShowCompareVersionsAsync(HistoryRepolishProposal proposal)
    {
        var content = new StackPanel { Spacing = 12 };
        var model = HistoryDiaryPresentation.FormatPolishModelLabel(
                proposal.ModelId,
                HistoryDiaryPresentation.ParsePolishProviderId(proposal.ProviderId))
            ?? HistoryDiaryPresentation.FormatPolishProviderLabel(proposal.ProviderId);
        if (!string.IsNullOrWhiteSpace(model))
        {
            content.Children.Add(CompareNote(Loc.Format("New version written with {0}.", model)));
        }

        if (proposal.LeavesTranslation)
        {
            content.Children.Add(CompareNote(Loc.T("The new text is in the language you spoke, not the translation.")));
        }

        if (proposal.Note is { } note)
        {
            content.Children.Add(CompareNote(note));
        }

        var panes = new Grid { ColumnSpacing = 16 };
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panes.Children.Add(ComparePane(Loc.T("Current", "version compare"), proposal.Entry.Text, 0));
        panes.Children.Add(ComparePane(Loc.T("New", "version compare"), proposal.NewText, 1));
        content.Children.Add(panes);

        if (Math.Max(proposal.Entry.Text.Length, proposal.NewText.Length) > HistoryDiaryPresentation.MaximumShownLength)
        {
            content.Children.Add(CompareNote(Loc.T("Only the first part is shown here. Keep new saves all of it.")));
        }

        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot,
            Title = Loc.T("Compare versions"),
            Content = content,
            PrimaryButtonText = Loc.T("Keep new"),
            CloseButtonText = Loc.T("Keep current"),
            DefaultButton = ContentDialogButton.Close,
        };
        BrandDialog.UseDocumentWidth(dialog);
        return await TryShowContentDialogAsync(dialog).ConfigureAwait(true);
    }

    private static TextBlock CompareNote(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["BrandHelperStyle"],
        TextWrapping = TextWrapping.Wrap,
    };

    // Each version scrolls on its own and takes the keyboard, so a long one can be read without a mouse.
    private static StackPanel ComparePane(string heading, string text, int column)
    {
        var body = new TextBlock
        {
            Text = HistoryDiaryPresentation.ShownText(text),
            Style = (Style)Application.Current.Resources["BrandBodyStyle"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        var scroller = new ScrollViewer
        {
            Content = body,
            MaxHeight = 320,
            IsTabStop = true,
            UseSystemFocusVisuals = true,
            // Room for the focus outline, which is drawn inside and would cover the first letter of each line.
            Padding = new Thickness(8, 4, 12, 4),
        };
        AutomationProperties.SetName(scroller, heading);
        var pane = new StackPanel { Spacing = 8 };
        pane.Children.Add(new TextBlock { Text = heading, Style = (Style)Application.Current.Resources["BrandRowLabelStyle"] });
        pane.Children.Add(scroller);
        Grid.SetColumn(pane, column);
        return pane;
    }
}
