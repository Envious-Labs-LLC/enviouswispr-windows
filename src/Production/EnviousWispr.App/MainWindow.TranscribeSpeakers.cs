using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;

namespace EnviousWispr.App;

/// <summary>The Transcribe a File page when a recording has two voices or more: who said what, and their names in what leaves the page. Ref: #836.</summary>
public sealed partial class MainWindow
{
    private bool ShowTranscribeFileFindingSpeakers(FileTranscriptionProgress progress)
    {
        if (!progress.IsFindingSpeakers)
        {
            return false;
        }

        var heard = progress.AudioTotal is { TotalSeconds: > 0 } length
            ? Math.Clamp(progress.AudioDone / length, 0, 1)
            : 0;
        TranscribeFileProgress.IsIndeterminate = heard <= 0;
        TranscribeFileProgress.Value = heard;
        ShowTranscribeFileStatus(Loc.T("Finding who said what"));
        return true;
    }

    // With speakers the turns are shown in place of the one block of words, which keeps the same words without names.
    private void ShowTranscribeFileSpeakers(FileTranscriptionResult? result, bool asHeard)
    {
        var labels = result?.Speakers;
        var turns = labels is null ? Visibility.Collapsed : Visibility.Visible;
        TranscribeFileResultText.Visibility = labels is null ? Visibility.Visible : Visibility.Collapsed;
        TranscribeFileResultTurns.Visibility = turns;
        TranscribeFileSpeakerNamesCheck.Visibility = turns;
        TranscribeFileResultTurns.ItemsSource = labels is null
            ? null
            : SpeakerTranscriptPresentation.Rows(labels, result!.UnpolishedText ?? result.Text, asHeard).ToList();
        _transcribeFileShowsAsHeard = asHeard;
        ApplyTranscribeFileResultHeading();
        ShowTranscribeFilePeople(labels);

        var notice = result?.SpeakerNotice switch
        {
            SpeakerNotice.Failed => SpeakerTranscriptPresentation.FailedSentence,
            SpeakerNotice.DidNotFinish => SpeakerTranscriptPresentation.DidNotFinishSentence,
            SpeakerNotice.NoWordTimes => SpeakerTranscriptPresentation.NoWordTimesSentence,
            _ => null,
        };
        SetLiveRegion(
            TranscribeFileSpeakerNoticeText,
            notice ?? string.Empty,
            notice is null ? Visibility.Collapsed : Visibility.Visible);
    }

    // THE ONE PLACE the heading is written: what happened to the save, and how many speakers were heard.
    private void ApplyTranscribeFileResultHeading()
    {
        if (TranscribeFileResultHeadingText is not null)
        {
            TranscribeFileResultHeadingText.Text = SpeakerTranscriptPresentation.Heading(
                _transcribeFileSaveGuard.DoneHeading,
                _lastTranscribeFileResult?.Speakers);
        }
    }

    // WHO IS TALKING is the card's; this page says which transcript it is for and saves what is entered.
    private Task _speakerNameWrites = Task.CompletedTask;
    private bool _transcribeFileShowsAsHeard;
    private bool _namesFromTheCard;

    private void ShowTranscribeFilePeople(SpeakerLabels? labels)
    {
        if (!_namesFromTheCard && TranscribeFileSpeakersCard is { } card)
        {
            _namesFromTheCard = true;
            card.NameEntered += (_, voice, name) => RenameTranscribeFileSpeaker(voice, name);
        }

        TranscribeFileSpeakersCard?.Show(
            labels?.TextSha256,
            labels is null ? [] : SpeakerTranscriptPresentation.People(labels));
    }

    // Pressing a name opens a small box on it. Enter, Tab and a press elsewhere keep what was typed; Escape does not.
    internal void TranscribeFileSpeakerName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int voice } button ||
            _lastTranscribeFileResult is not { Speakers: { } labels } opened)
        {
            return;
        }
        var box = new TextBox
        {
            Text = labels.Names.GetValueOrDefault(voice, string.Empty),
            PlaceholderText = SpeakerTranscriptPresentation.NamePlaceholder,
            MaxLength = SpeakerLabels.MaxNameLength,
            MinWidth = 240,
        };
        AutomationProperties.SetName(box, SpeakerTranscriptPresentation.RenameName);
        var flyout = new Flyout
        {
            Content = box,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            FlyoutPresenterStyle = Application.Current.Resources["BrandHelpFlyoutPresenterStyle"] as Style,
        };
        var keep = true;
        box.KeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.Enter or VirtualKey.Tab or VirtualKey.Escape)
            {
                keep = args.Key != VirtualKey.Escape;
                args.Handled = true;
                flyout.Hide();
            }
        };
        flyout.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        flyout.Closed += (_, _) =>
        {
            // A box left open while the page moved on to another result renames nothing.
            if (keep && IsStillOnScreen(opened.SavedHistoryEntryId, labels))
            {
                RenameTranscribeFileSpeaker(voice, box.Text);
            }
        };
        flyout.ShowAt(button);
    }

    // The page, Copy and the files take the name at once; History is written behind it, one name at a time.
    private void RenameTranscribeFileSpeaker(int voice, string typed)
    {
        if (_lastTranscribeFileResult is not { Speakers: { } labels } result)
        {
            return;
        }

        var renamed = labels.WithName(voice, typed);
        var again = TranscribeFileSpeakersCard.TakeUnsaved(voice);
        if (renamed.Equals(labels) && !again)
        {
            return;
        }

        _lastTranscribeFileResult = result with { Speakers = renamed };
        RenameShownTurns(SpeakerTranscriptPresentation.Rows(renamed, result.UnpolishedText ?? result.Text, _transcribeFileShowsAsHeard));
        ShowTranscribeFilePeople(renamed);
        if (result.SavedHistoryEntryId is { } id)
        {
            _speakerNameWrites = SaveSpeakerNameAsync(_speakerNameWrites, id, renamed, voice, typed);
        }
    }

    // THE ROWS ARE CHANGED WHERE THEY STAND. A new list would draw every turn again, which moves the page and
    // drops the keyboard's place.
    private void RenameShownTurns(IReadOnlyList<SpeakerTurnRow> rows)
    {
        if (TranscribeFileResultTurns.ItemsSource is not List<SpeakerTurnRow> shown || shown.Count != rows.Count)
        {
            return;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            // A turn drawn later reads the list, so it is changed for the rows off screen too.
            shown[index] = rows[index];
            if (TranscribeFileResultTurns.TryGetElement(index) is { } element)
            {
                Pages.Settings.TranscribeFileSectionView.NameTurn(element, rows[index]);
            }
        }
    }

    // The transcript on the page, not the page's presence-check counter, which moves while the same words stay.
    private bool IsStillOnScreen(Guid? entryId, SpeakerLabels labels) =>
        _lastTranscribeFileResult is { Speakers: { } now } current &&
        current.SavedHistoryEntryId == entryId &&
        now.SameVoicesAs(labels);

    private async Task SaveSpeakerNameAsync(Task earlier, Guid entryId, SpeakerLabels shown, int voice, string typed)
    {
        var saved = false;
        try
        {
            await earlier.ConfigureAwait(true);
            saved = await _session.History.RenameSpeakerAsync(entryId, shown, voice, typed).ConfigureAwait(true)
                == HistoryMutationResult.Applied;
            if (saved)
            {
                // Not waited for: the next name must not sit behind History's redraw.
                _ = NotifyHistoryChangedAsync();
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }

        if (!IsStillOnScreen(entryId, shown))
        {
            return;
        }

        // Writes run one after another, so the last one for a voice says how that voice stands.
        TranscribeFileSpeakersCard.Saved(voice, saved);
    }

    private bool IncludeSpeakerNames => TranscribeFileSpeakerNamesCheck.IsChecked == true;

    // What Copy and Save give: the words on screen, under their speakers' names when there are any and they are wanted.
    private string CurrentTranscribeFileDocument() =>
        _lastTranscribeFileResult is { Speakers: { } labels } result && IncludeSpeakerNames
            ? SpeakerTranscriptPresentation.Document(
                labels,
                result.UnpolishedText ?? result.Text,
                asHeard: !string.Equals(TranscribeFileResultText.Text, result.Text, StringComparison.Ordinal))
            : TranscribeFileResultText.Text;

    private IReadOnlyList<SubtitleSpeakerSegment>? SubtitleSpeakers(FileTranscriptionResult result, SubtitleTextMode mode) =>
        result.Speakers is { } labels && IncludeSpeakerNames
            ? SpeakerSubtitles.Segments(labels, cleaned: mode == SubtitleTextMode.Cleaned)
            : null;
}
