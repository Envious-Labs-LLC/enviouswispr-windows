using EnviousWispr.Core.History;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;
using EnviousWispr.Presentation;
using Microsoft.UI.Xaml;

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
            : SpeakerTranscriptPresentation.Rows(labels, result!.UnpolishedText ?? result.Text, asHeard);
        ApplyTranscribeFileResultHeading();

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
