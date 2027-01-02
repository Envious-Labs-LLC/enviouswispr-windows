using EnviousWispr.Core.Localization;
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
    private NoteLine? _oneNoteLine;
    private NoteLine? _autoNoteLine;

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
        // Only this one: the two compare columns show their marks and take no clicks.
        MeetingSummaryBody.ActionItemTicked += Host.MeetingActionItemTicked;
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

    /// <summary>The summary as a tick just saved it: "Copy" takes it, and nothing is drawn again.</summary>
    internal void AcceptSummary(string saved)
    {
        MeetingSummaryBody.Accept(saved);
        ShowSummary(saved);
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
        MeetingSummaryCopyText.Text = copied ? Loc.T("Copied") : Loc.T("Copy");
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
    internal bool ShowNoteLine(NoteApp app, NoteLine? line) => app switch
    {
        NoteApp.Notion => Draw(app, ref _notionLine, line, MeetingNotionLine, MeetingNotionLineRing,
            MeetingNotionLineSavedGlyph, MeetingNotionLineWarningGlyph, MeetingNotionLineText, MeetingNotionLineButtons),
        NoteApp.OneNote => Draw(app, ref _oneNoteLine, line, MeetingOneNoteLine, MeetingOneNoteLineRing,
            MeetingOneNoteLineSavedGlyph, MeetingOneNoteLineWarningGlyph, MeetingOneNoteLineText,
            MeetingOneNoteLineButtons),
        _ => Draw(app, ref _noteLine, line, MeetingNoteLine, MeetingNoteLineRing, MeetingNoteLineSavedGlyph,
            MeetingNoteLineWarningGlyph, MeetingNoteLineText, MeetingNoteLineButtons),
    };

    internal TextBlock NoteLineText(NoteApp app) => app switch
    {
        NoteApp.Notion => MeetingNotionLineText,
        NoteApp.OneNote => MeetingOneNoteLineText,
        _ => MeetingNoteLineText,
    };

    /// <summary>The line about sending this meeting by itself. It is read aloud only when its words change.</summary>
    /// <param name="app">The app its buttons are about.</param>
    internal void ShowAutoNoteLine(NoteApp app, NoteLine? line)
    {
        Draw(app, ref _autoNoteLine, line, MeetingAutoNoteLine, MeetingAutoNoteLineRing,
            MeetingAutoNoteLineSavedGlyph, MeetingAutoNoteLineWarningGlyph, text: null, MeetingAutoNoteLineButtons);
        MainWindow.SetLiveRegion(
            MeetingAutoNoteLineText, line?.Text ?? string.Empty, line is null ? Visibility.Collapsed : Visibility.Visible);
    }

    /// <param name="text">Null: the caller writes the words.</param>
    private bool Draw(
        NoteApp app,
        ref NoteLine? drawn,
        NoteLine? line,
        Grid row,
        ProgressRing ring,
        FontIcon savedGlyph,
        FontIcon warningGlyph,
        TextBlock? text,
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
        if (text is not null)
        {
            text.Text = line?.Text ?? string.Empty;
        }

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

/// <summary>
/// Three children: a heading, the helper line under it and the buttons beside them both. Where the buttons would push
/// the heading onto a second line, as a longer language's do, they go under the words instead.
/// </summary>
public sealed class HeadingRow : Panel
{
    private bool _below;

    public double Spacing { get; set; }

    public double LineSpacing { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (heading, helper, buttons) = (Children[0], Children[1], Children[2]);
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        buttons.Measure(unbounded);
        heading.Measure(unbounded);
        var beside = availableSize.Width - buttons.DesiredSize.Width - Spacing;
        _below = heading.DesiredSize.Width > beside;
        var room = new Size(_below ? availableSize.Width : beside, double.PositiveInfinity);
        heading.Measure(room);
        helper.Measure(room);

        var words = heading.DesiredSize.Height + LineSpacing + helper.DesiredSize.Height;
        var height = _below ? words + Spacing + buttons.DesiredSize.Height : Math.Max(words, buttons.DesiredSize.Height);
        var widest = Math.Max(heading.DesiredSize.Width, helper.DesiredSize.Width);
        var width = _below
            ? Math.Max(widest, buttons.DesiredSize.Width)
            : widest + Spacing + buttons.DesiredSize.Width;
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (heading, helper, buttons) = (Children[0], Children[1], Children[2]);
        var words = heading.DesiredSize.Height + LineSpacing + helper.DesiredSize.Height;
        var room = _below ? finalSize.Width : Math.Max(0, finalSize.Width - buttons.DesiredSize.Width - Spacing);
        var top = _below ? 0 : Math.Max(0, (finalSize.Height - words) / 2);
        heading.Arrange(new Rect(0, top, room, heading.DesiredSize.Height));
        helper.Arrange(new Rect(0, top + heading.DesiredSize.Height + LineSpacing, room, helper.DesiredSize.Height));

        var size = buttons.DesiredSize;
        buttons.Arrange(_below
            ? new Rect(0, words + Spacing, size.Width, size.Height)
            : new Rect(Math.Max(0, finalSize.Width - size.Width), Math.Max(0, (finalSize.Height - size.Height) / 2), size.Width, size.Height));
        return finalSize;
    }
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
