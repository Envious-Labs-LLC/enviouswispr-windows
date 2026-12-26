using System.Globalization;

namespace EnviousWispr.Presentation;

/// <summary>The words of a delete question: its title, its body and the button that says yes.</summary>
public sealed record HistoryDeleteQuestion(string Title, string Body, string Confirm);

/// <summary>
/// What History asks before it deletes. Deleting a meeting's entry deletes the whole meeting, so every
/// question that reaches one says so, with how many.
/// </summary>
public static class HistoryDeleteCopy
{
    private const string Unaffected = "Settings, dictionary entries, and snippets are not affected.";

    /// <summary>One meeting: from its own page, from its card, or a selection of just that one.</summary>
    public static HistoryDeleteQuestion Meeting { get; } = new(
        "Delete this meeting?",
        "This permanently removes the meeting audio, transcript, notes, and summary from this PC.",
        "Delete meeting");

    /// <summary>"Delete all history".</summary>
    /// <param name="meetings">How many meetings History holds.</param>
    public static HistoryDeleteQuestion All(int meetings) => new(
        "Delete all history?",
        meetings <= 0
            ? $"This permanently removes every locally saved transcript. {Unaffected}"
            : $"This permanently removes every saved transcript, including {Meetings(meetings)}. {Unaffected}",
        "Delete all");

    /// <summary>"Delete selected".</summary>
    /// <param name="entries">How many entries are selected.</param>
    /// <param name="meetings">How many of them are meetings.</param>
    public static HistoryDeleteQuestion Selected(int entries, int meetings)
    {
        var count = Number(entries);
        if (meetings <= 0)
        {
            return new(
                entries == 1 ? "Delete 1 selected dictation?" : $"Delete {count} selected dictations?",
                $"This permanently removes the selected transcripts from local history. {Unaffected}",
                entries == 1 ? "Delete dictation" : $"Delete {count} dictations");
        }

        if (meetings >= entries)
        {
            return entries == 1
                ? Meeting
                : new(
                    $"Delete {count} meetings?",
                    "This permanently removes the audio, transcripts, notes, and summaries of these meetings from this PC.",
                    $"Delete {count} meetings");
        }

        return new(
            $"Delete {count} selected items?",
            $"This permanently removes the selected transcripts, including {Meetings(meetings)}. {Unaffected}",
            $"Delete {count} items");
    }

    /// <summary>The line History shows after a bulk delete.</summary>
    public static string Deleted(int entries, int meetings)
    {
        var noun = meetings <= 0 ? "dictation" : meetings >= entries ? "meeting" : "item";
        return entries == 1 ? $"1 {noun} deleted." : $"{Number(entries)} {noun}s deleted.";
    }

    private static string Meetings(int meetings) => meetings == 1
        ? "1 meeting with its audio, notes, and summary"
        : $"{Number(meetings)} meetings with their audio, notes, and summaries";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
