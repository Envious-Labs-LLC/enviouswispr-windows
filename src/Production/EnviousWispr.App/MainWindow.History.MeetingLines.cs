using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Pipeline.Meetings;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    /// <summary>A meeting row's words and name in the app's language; History stores them in English.</summary>
    public sealed record MeetingLines(string Text, string? OriginalText, string? StoredTitle, string? Title);

    // Only the page on the screen, so words deleted or paged away are not kept.
    private Dictionary<Guid, (DictationHistoryEntry Entry, MeetingLines Lines)> _meetingLines = [];

    private MeetingLines? ShownMeetingLines(DictationHistoryEntry entry) =>
        _meetingLines.TryGetValue(entry.Id, out var known) && known.Entry.Equals(entry) ? known.Lines : null;

    // What each summarised meeting on the screen was about.
    private Dictionary<Guid, string> _meetingSummaryLines = [];

    private string? ShownSummaryLine(DictationHistoryEntry entry) => _meetingSummaryLines.GetValueOrDefault(entry.Id);

    // Read before the page is drawn, so that a card never changes its words after it is on the screen, and read again
    // for every page: a name or a summary can be changed while the words History stores stay the same.
    private async Task LoadMeetingLinesAsync(IReadOnlyList<DictationHistoryEntry> entries, CancellationToken cancellationToken)
    {
        if (_meetingHost is not { } host || !entries.Any(entry => entry.MeetingId is not null))
        {
            _meetingLines = [];
            _meetingSummaryLines = [];
            return;
        }

        // An English row already reads as it is stored, so its meeting is looked at only for the line about it.
        var translate = Loc.Language != "en";

        // Away from the window's thread: each meeting's files are read and its lines put together.
        var (read, summaries) = await Task.Run(
            async () =>
            {
                var lines = new Dictionary<Guid, (DictationHistoryEntry Entry, MeetingLines Lines)>();
                var about = new Dictionary<Guid, string>();
                foreach (var entry in entries)
                {
                    if (entry.MeetingId is not { } meetingId)
                    {
                        continue;
                    }

                    try
                    {
                        if (!translate)
                        {
                            if (await host.LoadSummaryLineAsync(meetingId, cancellationToken).ConfigureAwait(false) is { } line)
                            {
                                about[entry.Id] = line;
                            }
                        }
                        else if (await host.LoadDetailAsync(meetingId, cancellationToken).ConfigureAwait(false) is
                            { Record: var record, SummaryLine: var summaryLine })
                        {
                            if (summaryLine is not null)
                            {
                                about[entry.Id] = summaryLine;
                            }

                            lines[entry.Id] = (entry, new(
                                MeetingTextUtilities.ShownTranscript(record, entry.Text),
                                entry.OriginalText is { } original
                                    ? MeetingTextUtilities.ShownTranscript(record, original, asHeard: true)
                                    : null,
                                record.Title,
                                MeetingShownText.Title(record)));
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // The card shows the words as they are stored.
                    }
                }

                return (lines, about);
            },
            cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        _meetingLines = read;
        _meetingSummaryLines = summaries;
    }
}
