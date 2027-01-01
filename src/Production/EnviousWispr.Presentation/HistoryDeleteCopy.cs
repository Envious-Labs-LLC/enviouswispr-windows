using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>The words of a delete question: its title, its body and the button that says yes.</summary>
public sealed record HistoryDeleteQuestion(string Title, string Body, string Confirm);

/// <summary>
/// What History asks before it deletes. Deleting a meeting's entry deletes the whole meeting, so every
/// question that reaches one says so, with how many.
/// </summary>
public static class HistoryDeleteCopy
{
    private static string Unaffected => Loc.T("Settings, dictionary entries, and snippets are not affected.");

    /// <summary>One meeting: from its own page, from its card, or a selection of just that one.</summary>
    public static HistoryDeleteQuestion Meeting => new(
        Loc.T("Delete this meeting?"),
        Loc.T("This permanently removes the meeting audio, transcript, notes, and summary from this PC."),
        Loc.T("Delete meeting"));

    /// <summary>"Delete all history".</summary>
    /// <param name="meetings">How many meetings History holds.</param>
    public static HistoryDeleteQuestion All(int meetings) => new(
        Loc.T("Delete all history?"),
        (meetings <= 0
            ? Loc.T("This permanently removes every locally saved transcript.")
            : Loc.Format("This permanently removes every saved transcript, including {0}.", Meetings(meetings)))
            + " " + Unaffected,
        Loc.T("Delete all"));

    /// <summary>"Delete selected".</summary>
    /// <param name="entries">How many entries are selected.</param>
    /// <param name="meetings">How many of them are meetings.</param>
    public static HistoryDeleteQuestion Selected(int entries, int meetings)
    {
        if (meetings <= 0)
        {
            return new(
                Loc.Plural(entries, "Delete {0} selected dictation?", "Delete {0} selected dictations?"),
                Loc.T("This permanently removes the selected transcripts from local history.") + " " + Unaffected,
                entries == 1 ? Loc.T("Delete dictation") : Loc.Format("Delete {0} dictations", entries));
        }

        if (meetings >= entries)
        {
            return entries == 1
                ? Meeting
                : new(
                    Loc.Format("Delete {0} meetings?", entries),
                    Loc.T("This permanently removes the audio, transcripts, notes, and summaries of these meetings from this PC."),
                    Loc.Format("Delete {0} meetings", entries));
        }

        return new(
            Loc.Format("Delete {0} selected items?", entries),
            Loc.Format("This permanently removes the selected transcripts, including {0}.", Meetings(meetings)) + " " + Unaffected,
            Loc.Format("Delete {0} items", entries));
    }

    /// <summary>The line History shows after a bulk delete.</summary>
    public static string Deleted(int entries, int meetings) =>
        meetings <= 0
            ? Loc.Plural(entries, "{0} dictation deleted.", "{0} dictations deleted.")
            : meetings >= entries
                ? Loc.Plural(entries, "{0} meeting deleted.", "{0} meetings deleted.")
                : Loc.Plural(entries, "{0} item deleted.", "{0} items deleted.");

    private static string Meetings(int meetings) =>
        Loc.Plural(meetings, "{0} meeting with its audio, notes, and summary", "{0} meetings with their audio, notes, and summaries");
}
