using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Pipeline.Meetings;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    /// <summary>A meeting row's words headed in the app's language; History stores them in English.</summary>
    public sealed record MeetingLines(string Text, string? OriginalText);

    private readonly Dictionary<Guid, (DictationHistoryEntry Entry, MeetingLines Lines)> _meetingLines = [];

    private MeetingLines? ShownMeetingLines(DictationHistoryEntry entry) =>
        _meetingLines.TryGetValue(entry.Id, out var known) && known.Entry.Equals(entry) ? known.Lines : null;

    // Read before the page is drawn, so that a card never changes its words after it is on the screen.
    private async Task LoadMeetingLinesAsync(IReadOnlyList<DictationHistoryEntry> entries, CancellationToken cancellationToken)
    {
        // An English row already reads as it is stored.
        if (Loc.Language == "en" || _meetingHost is not { } host)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry.MeetingId is not { } meetingId || ShownMeetingLines(entry) is not null)
            {
                continue;
            }

            try
            {
                if (await host.LoadDetailAsync(meetingId, cancellationToken).ConfigureAwait(true) is { Record: var record })
                {
                    _meetingLines[entry.Id] = (entry, new(
                        MeetingTextUtilities.ShownTranscript(record, entry.Text),
                        entry.OriginalText is { } original
                            ? MeetingTextUtilities.ShownTranscript(record, original, asHeard: true)
                            : null));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // The card shows the words as they are stored.
            }
        }
    }
}
