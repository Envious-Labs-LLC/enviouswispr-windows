using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
        ShowTranscribeFileStatus("Finding who said what");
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

    // WHO IS TALKING: one box per voice. The list is replaced only when it says something else, so a box being
    // typed in keeps the keyboard when the page redraws around it.
    private IReadOnlyList<SpeakerPersonRow> _transcribeFilePeople = [];
    private string? _transcribeFilePeopleOf;
    private bool _showEveryTranscribeFilePerson;
    private Task _speakerNameWrites = Task.CompletedTask;
    private bool _transcribeFileShowsAsHeard;
    private bool _watchingPresses;
    // Voices whose name History did not take: entering the same name again sends it again.
    private readonly HashSet<int> _unsavedSpeakerVoices = [];

    private void ShowTranscribeFilePeople(SpeakerLabels? labels)
    {
        var people = labels is null ? [] : SpeakerTranscriptPresentation.People(labels);
        TranscribeFileSpeakersCard.Visibility = labels is null ? Visibility.Collapsed : Visibility.Visible;
        if (_transcribeFilePeopleOf != labels?.TextSha256)
        {
            _showEveryTranscribeFilePerson = false;
            _unsavedSpeakerVoices.Clear();
            SetLiveRegion(TranscribeFileSpeakerNameErrorText, string.Empty, Visibility.Collapsed);
        }
        else if (people.Select(person => (person.Voice, person.Typed))
            .SequenceEqual(_transcribeFilePeople.Select(person => (person.Voice, person.Typed))))
        {
            return;
        }

        _transcribeFilePeopleOf = labels?.TextSha256;
        _transcribeFilePeople = people;
        ListTranscribeFilePeople();
    }

    private void ListTranscribeFilePeople()
    {
        WatchPressesAwayFromANameBox();
        var all = _transcribeFilePeople;
        var hidden = all.Count - SpeakerTranscriptPresentation.PeopleShownAtFirst;
        TranscribeFileSpeakerPeople.ItemsSource = hidden <= 0 || _showEveryTranscribeFilePerson
            ? all
            : all.Take(SpeakerTranscriptPresentation.PeopleShownAtFirst).ToArray();
        TranscribeFileSpeakersMoreButton.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        TranscribeFileSpeakersMoreButton.Content = _showEveryTranscribeFilePerson
            ? SpeakerTranscriptPresentation.ShowLess
            : SpeakerTranscriptPresentation.ShowMore(Math.Max(0, hidden));
    }

    // A PRESS ON BLANK SPACE MOVES NO FOCUS, so the box never hears that the person has left it. Every press in
    // the window is watched, once, and one outside a name box that has the focus keeps what is in it.
    private void WatchPressesAwayFromANameBox()
    {
        if (_watchingPresses)
        {
            return;
        }

        _watchingPresses = true;
        Content.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(KeepNameOnPressAway), handledEventsToo: true);
    }

    private void KeepNameOnPressAway(object sender, PointerRoutedEventArgs e)
    {
        if (FocusManager.GetFocusedElement(Content.XamlRoot) is not TextBox { Tag: SpeakerPersonRow person } box)
        {
            return;
        }

        for (var at = e.OriginalSource as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (ReferenceEquals(at, box))
            {
                return;
            }
        }

        CommitTranscribeFileSpeakerBox(box, person);
    }

    internal void TranscribeFileSpeakersMoreButton_Click(object sender, RoutedEventArgs e)
    {
        _showEveryTranscribeFilePerson = !_showEveryTranscribeFilePerson;
        ListTranscribeFilePeople();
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

    internal void TranscribeFileSpeakerBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: SpeakerPersonRow person } box || e.Key is not (VirtualKey.Enter or VirtualKey.Escape))
        {
            return;
        }

        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            box.Text = person.Typed;
            return;
        }

        CommitTranscribeFileSpeakerBox(box, person);
    }

    internal void TranscribeFileSpeakerBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // Not for the box's own right-click menu.
        if (sender is TextBox { Tag: SpeakerPersonRow person } box &&
            box.ContextFlyout?.IsOpen != true &&
            box.SelectionFlyout?.IsOpen != true)
        {
            CommitTranscribeFileSpeakerBox(box, person);
        }
    }

    private void CommitTranscribeFileSpeakerBox(TextBox box, SpeakerPersonRow person)
    {
        var name = SpeakerLabels.CleanName(box.Text);
        box.Text = name;
        if (name == person.Typed && !_unsavedSpeakerVoices.Contains(person.Voice))
        {
            return;
        }

        // The row learns the name first, so the list is not replaced under the box.
        person.Typed = name;
        RenameTranscribeFileSpeaker(person.Voice, name);
    }

    // The page, Copy and the files take the name at once; History is written behind it, one name at a time.
    private void RenameTranscribeFileSpeaker(int voice, string typed)
    {
        if (_lastTranscribeFileResult is not { Speakers: { } labels } result)
        {
            return;
        }

        var renamed = labels.WithName(voice, typed);
        var again = _unsavedSpeakerVoices.Remove(voice);
        if (renamed.Equals(labels) && !again)
        {
            return;
        }

        _lastTranscribeFileResult = result with { Speakers = renamed };
        SetLiveRegion(TranscribeFileSpeakerNameErrorText, string.Empty, Visibility.Collapsed);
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
        if (saved)
        {
            _unsavedSpeakerVoices.Remove(voice);
        }
        else
        {
            _unsavedSpeakerVoices.Add(voice);
        }

        var anyUnsaved = _unsavedSpeakerVoices.Count > 0;
        SetLiveRegion(
            TranscribeFileSpeakerNameErrorText,
            anyUnsaved ? SpeakerTranscriptPresentation.NameNotSavedSentence : string.Empty,
            anyUnsaved ? Visibility.Visible : Visibility.Collapsed);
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
