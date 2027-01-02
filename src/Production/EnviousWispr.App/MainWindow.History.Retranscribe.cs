using EnviousWispr.App.Controls;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using EnviousWispr.Core.Localization;
using Words = EnviousWispr.Presentation.HistoryRetranscriptionPresentation;

namespace EnviousWispr.App;

/// <summary>"Transcribe again with" on a History entry: the menu, the question, the running line and Undo. Ref: #522.</summary>
/// <remarks>
/// THE RUN'S LINE AND THE UNDO OFFER LIVE HERE, NOT ON THE CARD: the card is rebuilt when its entry changes. The offer is
/// held in memory until the person leaves History.
/// </remarks>
public sealed partial class MainWindow
{
    private readonly Dictionary<Guid, (string Text, string? Action)> _rerunLines = [];
    private readonly HistoryUndoOffers _rerunUndos = new();
    private CancellationTokenSource? _rerunCancel;
    private bool _wasOnHistory;

    public Func<Guid, FinalAsrEngine, FileTranscriptionPolishConsent, CancellationToken, Task<HistoryRetranscriptionResult>>? TranscribeHistoryAgain { get; set; }

    public Func<HistoryRetranscriptionUndo, Task<HistoryRetranscriptionStatus>>? UndoHistoryTranscription { get; set; }

    /// <summary>Offered only when the entry's recording or file can still be read and a model is installed.</summary>
    internal void CardActionsFlyout_Opening(object sender, object e)
    {
        // The card comes from the button: an item's own {Binding} is not filled in yet when the menu first opens.
        if (sender is not MenuFlyout { Target: { } button } flyout ||
            ResolveCardDataContext(button) is not { } card ||
            flyout.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault() is not { } menu)
        {
            return;
        }

        var rows = TranscribeHistoryAgain is null ||
            !HistoryRetranscriptionService.MayOffer(card.Entry, ResolveDictationAudioArchive())
                ? []
                : Words.Rows(
                    _speechModelStates.Where(pair => pair.Value.IsInstalled).Select(pair => pair.Key),
                    card.Entry.EngineId);
        menu.Items.Clear();
        foreach (var row in rows)
        {
            var item = new MenuFlyoutItem { Text = row.Label };
            item.Click += async (_, _) => await AskToTranscribeAgainAsync(card.Entry, row).ConfigureAwait(true);
            menu.Items.Add(item);
        }

        menu.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task AskToTranscribeAgainAsync(DictationHistoryEntry entry, HistoryRetranscriptionRow row)
    {
        if (_isRepolishing || _isBulkDeletingHistory || TranscribeHistoryAgain is not { } transcribe ||
            WindowRoot.XamlRoot is not { } root)
        {
            return;
        }

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = Words.ConfirmBody(entry.AudioFileName is null),
            TextWrapping = TextWrapping.Wrap,
        });
        if (Words.LanguageWarning(entry, row.Engine) is { } warning)
        {
            content.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap });
        }

        // Cloud approval is for this run and this provider only. It starts as dictation is set.
        var readiness = GetCurrentPolishReadiness();
        var hosted = IsEffectiveOllamaModelHosted();
        var box = new CheckBox { Content = Words.PolishBoxText, IsEnabled = readiness.IsReady, IsChecked = readiness.IsReady };
        content.Children.Add(box);
        content.Children.Add(new TextBlock
        {
            Text = FileTranscriptionPolishPresentation.DescribePolishBlock(readiness, hosted) ??
                TranscribeFileText.Destination(readiness.Provider, hosted),
            Style = (Style)Application.Current.Resources["BrandHelperStyle"],
            TextWrapping = TextWrapping.Wrap,
        });

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = Words.ConfirmTitle(row.Name),
            Content = content,
            PrimaryButtonText = Words.ConfirmText,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        BrandDialog.Apply(dialog, WindowRoot.ActualTheme);
        if (await TryShowContentDialogAsync(dialog).ConfigureAwait(true) != ContentDialogResult.Primary ||
            _isRepolishing || _isBulkDeletingHistory || _session.Closing)
        {
            return;
        }

        var consent = readiness.IsReady && box.IsChecked == true
            ? new FileTranscriptionPolishConsent(
                Enabled: true,
                AllowCloud: FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(readiness.Provider, hosted),
                ApprovedProvider: readiness.Provider,
                ApprovedModelId: EffectiveFilePolishModelId(readiness.Provider))
            : FileTranscriptionPolishConsent.Disabled;
        await RunTranscribeAgainAsync(entry, row, consent, transcribe).ConfigureAwait(true);
    }

    private async Task RunTranscribeAgainAsync(
        DictationHistoryEntry entry,
        HistoryRetranscriptionRow row,
        FileTranscriptionPolishConsent consent,
        Func<Guid, FinalAsrEngine, FileTranscriptionPolishConsent, CancellationToken, Task<HistoryRetranscriptionResult>> transcribe)
    {
        using var cancel = new CancellationTokenSource();
        _rerunCancel = cancel;
        _isRepolishing = true;
        _repolishingHistoryEntryId = entry.Id;
        ClearCardInlineNotice(entry.Id);
        UpdateHistorySelectionDependentButtons();

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        void ShowRunning() =>
            SetRerunLine(entry.Id, Words.RunningLine(row.Name, elapsed.Elapsed, entry.EngineId), cancel.IsCancellationRequested ? null : Words.StopText);
        var tick = DispatcherQueue.CreateTimer();
        tick.Interval = TimeSpan.FromSeconds(1);
        tick.Tick += (_, _) => ShowRunning();
        ShowRunning();
        AnnounceRerunLine(entry.Id);
        tick.Start();

        HistoryRetranscriptionResult result;
        try
        {
            result = await transcribe(entry.Id, row.Engine, consent, cancel.Token).ConfigureAwait(true);
        }
        finally
        {
            tick.Stop();
            _rerunCancel = null;
            _isRepolishing = false;
            _repolishingHistoryEntryId = null;
            UpdateHistorySelectionDependentButtons();
        }

        if (_session.Closing)
        {
            return;
        }

        // A run that wrote nothing leaves an earlier offer standing; a changed entry can no longer be undone.
        if (result.Status == HistoryRetranscriptionStatus.Changed)
        {
            _rerunUndos.Forget(entry.Id);
        }

        if (result.Undo is { } undo)
        {
            _rerunUndos.Offer(entry.Id, undo);
            _editsViewModes.Remove(entry.Id);
        }

        SetRerunLine(
            entry.Id,
            result.Status switch
            {
                HistoryRetranscriptionStatus.Replaced => Words.DoneLine(row.Name, result.WasPolished, result.PolishReason),
                HistoryRetranscriptionStatus.Stopped => Words.StoppedText,
                HistoryRetranscriptionStatus.UnloadableModel => Words.UnloadableText(row.Name),
                HistoryRetranscriptionStatus.SourceUnreadable => Words.UnreadableText,
                HistoryRetranscriptionStatus.Changed => Words.ChangedText,
                HistoryRetranscriptionStatus.Refused => result.Refusal is { } refusal
                    ? refusal.HeldBy == SessionHolder.FileTranscription ? Words.BusyText : SavedDictationPasteRefusalSentence(refusal)
                    : Words.FailedText,
                _ => Words.FailedText,
            },
            _rerunUndos.Has(entry.Id) ? Words.UndoText : null);
        AnnounceRerunLine(entry.Id);
        await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
    }

    internal async void CardRerunActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveCardDataContext(sender) is not { } card)
        {
            return;
        }

        if (_rerunCancel is { } running && _repolishingHistoryEntryId == card.Id)
        {
            running.Cancel();
            return;
        }

        if (UndoHistoryTranscription is not { } putBack)
        {
            return;
        }

        if (_isRepolishing || _isBulkDeletingHistory)
        {
            SetCardInlineNotice(card.Id, Words.UndoBusyText);
            return;
        }

        ClearCardInlineNotice(card.Id);

        var outcome = await _rerunUndos.UndoAsync(card.Id, putBack).ConfigureAwait(true);
        if (outcome is not { } status || _session.Closing)
        {
            return;
        }

        _editsViewModes.Remove(card.Id);
        SetRerunLine(
            card.Id,
            status switch
            {
                HistoryRetranscriptionStatus.Replaced => Words.UndoneText,
                HistoryRetranscriptionStatus.Changed => Words.UndoChangedText,
                _ => Words.UndoFailedText,
            },
            _rerunUndos.Has(card.Id) ? Words.UndoText : null);
        AnnounceRerunLine(card.Id);
        await RefreshHistoryAsync(showLoadingState: false).ConfigureAwait(true);
    }

    private void SetRerunLine(Guid entryId, string text, string? action)
    {
        _rerunLines[entryId] = (text, action);
        if (_renderedItemsById.TryGetValue(entryId, out var card))
        {
            card.SetRerunLine(text, action);
        }
    }

    /// <summary>
    /// The line sits in a card template and counts seconds, so it is not a live region: it is said once when a run
    /// starts and once when it ends.
    /// </summary>
    private void AnnounceRerunLine(Guid entryId)
    {
        if (!_rerunLines.TryGetValue(entryId, out var line) || !IsOnAVisiblePage(HistoryList))
        {
            return;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(HistoryList)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(HistoryList);
        peer?.RaiseNotificationEvent(
            AutomationNotificationKind.Other,
            AutomationNotificationProcessing.CurrentThenMostRecent,
            line.Text,
            "EnviousWisprHistoryRetranscription");
    }

    /// <summary>Leaving History ends the offers to Undo; a run still going keeps its line and its Stop.</summary>
    private void ForgetRetranscriptionOffers()
    {
        _rerunUndos.ForgetAll();
        foreach (var entryId in _rerunLines.Keys.Where(id => id != _repolishingHistoryEntryId || _rerunCancel is null).ToArray())
        {
            _rerunLines.Remove(entryId);
            if (_renderedItemsById.TryGetValue(entryId, out var card))
            {
                card.SetRerunLine(null, null);
            }
        }
    }
}
