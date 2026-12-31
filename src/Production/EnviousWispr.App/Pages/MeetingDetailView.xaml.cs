using EnviousWispr.Core.NoteApps;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace EnviousWispr.App.Pages;

/// <summary>Standalone load-on-demand page for <see cref="MeetingDetailPage"/>.</summary>
public sealed partial class MeetingDetailView : UserControl
{
    private long _visibilityCallbackToken;

    /// <summary>The saved summary as written, which is what "Copy" puts on the clipboard.</summary>
    private string _summary = string.Empty;
    private int _summaryCopyVersion;

    private NoteLine? _noteLine;
    private NoteLine? _notionLine;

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

    private void MeetingSendNotesFlyout_Opening(object sender, object e) =>
        Host.MeetingSendNotesFlyout_Opening(sender, e);

    /// <summary>Draws the line about the meeting's note in one app; null hides it. True when its words changed.</summary>
    internal bool ShowNoteLine(NoteApp app, NoteLine? line) => app == NoteApp.Notion
        ? Draw(app, ref _notionLine, line, MeetingNotionLine, MeetingNotionLineRing, MeetingNotionLineSavedGlyph,
            MeetingNotionLineWarningGlyph, MeetingNotionLineText, MeetingNotionLineButtons)
        : Draw(app, ref _noteLine, line, MeetingNoteLine, MeetingNoteLineRing, MeetingNoteLineSavedGlyph,
            MeetingNoteLineWarningGlyph, MeetingNoteLineText, MeetingNoteLineButtons);

    internal TextBlock NoteLineText(NoteApp app) => app == NoteApp.Notion ? MeetingNotionLineText : MeetingNoteLineText;

    private bool Draw(
        NoteApp app,
        ref NoteLine? drawn,
        NoteLine? line,
        Grid row,
        ProgressRing ring,
        FontIcon savedGlyph,
        FontIcon warningGlyph,
        TextBlock text,
        WrapRow buttons)
    {
        if (line is null ? drawn is null : drawn is { } shown && shown.Kind == line.Kind
            && shown.Text == line.Text && shown.Buttons.SequenceEqual(line.Buttons))
        {
            // Redrawing the same buttons would take the keyboard's place from them.
            return false;
        }

        var wordsChanged = line?.Text != drawn?.Text;
        drawn = line;
        row.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        ring.IsActive = line?.Kind == NoteLineKind.Sending;
        ring.Visibility = ring.IsActive ? Visibility.Visible : Visibility.Collapsed;
        savedGlyph.Visibility = line?.Kind == NoteLineKind.Saved ? Visibility.Visible : Visibility.Collapsed;
        warningGlyph.Visibility = line?.Kind == NoteLineKind.Warning ? Visibility.Visible : Visibility.Collapsed;
        text.Text = line?.Text ?? string.Empty;
        buttons.Children.Clear();
        foreach (var choice in line?.Buttons ?? [])
        {
            var button = new Button
            {
                Content = choice.Label,
                Tag = (app, choice.Action),
                Style = (Style)Application.Current.Resources["BrandQuietButtonStyle"],
            };
            button.Click += MeetingNoteLineButton_Click;
            buttons.Children.Add(button);
        }

        return wordsChanged;
    }

    private void MeetingNoteLineButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ValueTuple<NoteApp, NoteLineAction> (var app, var action) })
        {
            Host.MeetingNoteLineButton_Click(app, action);
        }
    }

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

/// <summary>Buttons side by side at their own widths, onto further lines when one line cannot hold them.</summary>
public sealed class WrapRow : Panel
{
    public double Spacing { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return Lay(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Lay(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Lay(double width, bool arrange)
    {
        double x = 0, y = 0, lineHeight = 0, widest = 0;
        foreach (var child in Children.Where(child => child.Visibility == Visibility.Visible))
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                y += lineHeight + Spacing;
                x = lineHeight = 0;
            }

            if (arrange)
            {
                child.Arrange(new Rect(x, y, size.Width, size.Height));
            }

            widest = Math.Max(widest, x + size.Width);
            x += size.Width + Spacing;
            lineHeight = Math.Max(lineHeight, size.Height);
        }

        return new Size(widest, y + lineHeight);
    }
}
