using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand page for <see cref="MeetingDetailPage"/>.</summary>
public sealed partial class MeetingDetailView : UserControl
{
    private long _visibilityCallbackToken;

    /// <summary>The saved summary as written, which is what "Copy" puts on the clipboard.</summary>
    private string _summary = string.Empty;
    private int _summaryCopyVersion;

    /// <summary>What the busy message covered on the status line, such as a failed new summary.</summary>
    private (string Text, Visibility Visibility)? _coveredSummaryStatus;

    public MeetingDetailView(MainWindow host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        InitializeComponent();
        // The card's "which transcript" is the meeting and how its voices were dealt, as the page set it.
        MeetingDetailSpeakersCard.NameEntered += (of, voice, name) =>
            Host.MeetingSpeakerNameEntered(Guid.ParseExact(of[..32], "N"), Guid.ParseExact(of[32..], "N"), voice, name);
        Visibility = MeetingDetailPage.Visibility;
        _visibilityCallbackToken = MeetingDetailPage.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (_, _) =>
            {
                Visibility = MeetingDetailPage.Visibility;
                if (MeetingDetailPage.Visibility == Visibility.Visible)
                {
                    Host.RefreshActiveMeetingDetailSummaryCard();
                }
            });
    }

    internal MainWindow Host { get; }

    internal void Detach()
    {
        if (_visibilityCallbackToken != 0)
        {
            MeetingDetailPage.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
    }

    internal void ShowSummary(string? summary)
    {
        summary ??= string.Empty;
        if (!string.Equals(summary, _summary, StringComparison.Ordinal))
        {
            _summary = summary;
            // The last copy answer was about the summary that is leaving.
            _coveredSummaryStatus = null;
            ClearSummaryCopyAnswer();
        }

        var visibility = string.IsNullOrWhiteSpace(summary) ? Visibility.Collapsed : Visibility.Visible;
        MeetingSummaryBody.Show(summary);
        MeetingSummaryBody.Visibility = visibility;
        MeetingSummaryCopyButton.Visibility = visibility;
    }

    private async void MeetingSummaryCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var summary = _summary;
        ClearSummaryCopyAnswer();
        var copied = await WindowsClipboardText.TryCopyAsync(summary).ConfigureAwait(true);

        // Again: an earlier press may have answered while this one waited.
        ClearSummaryCopyAnswer();
        if (!copied)
        {
            _coveredSummaryStatus = (MeetingSummaryStatusText.Text, MeetingSummaryStatusText.Visibility);
            MeetingSummaryStatusText.Text = MainWindow.ClipboardBusyMessage;
            MeetingSummaryStatusText.Visibility = Visibility.Visible;
            MainWindow.AnnounceClipboardBusy(MeetingSummaryCopyButton);
            return;
        }

        // A summary that replaced this one while the copy waited was not copied.
        if (!string.Equals(summary, _summary, StringComparison.Ordinal))
        {
            return;
        }

        ShowSummaryCopied(true);
        MainWindow.AnnounceCopied(MeetingSummaryCopyButton);
        var version = ++_summaryCopyVersion;
        await Task.Delay(2000).ConfigureAwait(true);
        if (version == _summaryCopyVersion)
        {
            ShowSummaryCopied(false);
        }
    }

    /// <summary>Removes the last copy answer, so "Copied" and the busy message are never up together.</summary>
    private void ClearSummaryCopyAnswer()
    {
        ShowSummaryCopied(false);
        var covered = _coveredSummaryStatus;
        _coveredSummaryStatus = null;

        // Only while the busy message is what the line shows: a new summary run hides or rewrites it.
        if (MeetingSummaryStatusText.Visibility == Visibility.Visible
            && string.Equals(MeetingSummaryStatusText.Text, MainWindow.ClipboardBusyMessage, StringComparison.Ordinal))
        {
            MeetingSummaryStatusText.Text = covered?.Text ?? string.Empty;
            MeetingSummaryStatusText.Visibility = covered?.Visibility ?? Visibility.Collapsed;
        }
    }

    private void ShowSummaryCopied(bool copied)
    {
        MeetingSummaryCopyGlyph.Glyph = copied ? "\uE73E" : "\uE8C8";
        MeetingSummaryCopyText.Text = copied ? "Copied" : "Copy";
    }

    private void MeetingDetailBackButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailBackButton_Click(sender, e);

    private void MeetingDetailTitleBox_LostFocus(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailTitleBox_LostFocus(sender, e);

    private void MeetingDetailTitleBox_KeyDown(object sender, KeyRoutedEventArgs e) =>
        Host.MeetingDetailTitleBox_KeyDown(sender, e);

    private void MeetingDetailSaveTitleButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailSaveTitleButton_Click(sender, e);

    private void MeetingDetailPlayPauseButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailPlayPauseButton_Click(sender, e);

    private void MeetingDetailPlaybackSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        Host.MeetingDetailPlaybackSlider_ValueChanged(sender, e);

    private void MeetingExportWavMenuItem_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingExportMenuItem_Click(sender, e, Core.Meetings.MeetingExportFormat.MixedWav);

    private void MeetingExportSrtMenuItem_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingExportMenuItem_Click(sender, e, Core.Meetings.MeetingExportFormat.Srt);

    private void MeetingExportVttMenuItem_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingExportMenuItem_Click(sender, e, Core.Meetings.MeetingExportFormat.Vtt);

    private void MeetingExportMarkdownMenuItem_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingExportMenuItem_Click(sender, e, Core.Meetings.MeetingExportFormat.Markdown);

    private void MeetingTranscribeAgainFlyout_Opening(object sender, object e) =>
        Host.MeetingTranscribeAgainFlyout_Opening(sender, e);

    private void MeetingDetailDeleteAudioButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailDeleteAudioButton_Click(sender, e);

    private void MeetingDetailDeleteMeetingButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailDeleteMeetingButton_Click(sender, e);

    private void MeetingGenerateSummaryButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingGenerateSummaryButton_Click(sender, e);

    private void MeetingSummarySettingsLinkButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingSummarySettingsLinkButton_Click(sender, e);

    private void MeetingCompareKeepNewButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingCompareKeepNewButton_Click(sender, e);

    private void MeetingCompareKeepCurrentButton_Click(object sender, RoutedEventArgs e) =>
        Host.MeetingCompareKeepCurrentButton_Click(sender, e);

    private void MeetingDetailNotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        Host.MeetingDetailNotesBox_TextChanged(sender, e);
        Host.RefreshActiveMeetingDetailSummaryCard();
    }

    private void MeetingDetailNotesBox_LostFocus(object sender, RoutedEventArgs e) =>
        Host.MeetingDetailNotesBox_LostFocus(sender, e);
}
