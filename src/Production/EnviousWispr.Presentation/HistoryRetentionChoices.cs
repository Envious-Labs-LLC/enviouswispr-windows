using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>One selectable history-retention duration option for Settings.</summary>
public sealed record HistoryRetentionOption(int Days, string DisplayName)
{
    /// <inheritdoc />
    public override string ToString() => DisplayName;
}

/// <summary>The dropdown choices and active selection for history retention duration.</summary>
public sealed record HistoryRetentionChoiceState(
    IReadOnlyList<HistoryRetentionOption> Options,
    int SelectedIndex);

/// <summary>What a shorter keep time would delete at once: History entries, and how many have a saved recording.</summary>
public sealed record HistoryRemoval(int Entries, int Recordings);

/// <summary>
/// Builds preset retention options while preserving any custom day count loaded from existing settings.
/// </summary>
public static class HistoryRetentionChoices
{
    // Made on each read, so the words are in the app's language.
    private static HistoryRetentionOption[] Presets =>
    [
        new(0, Loc.T("Keep until you delete it")),
        new(7, Loc.T("After 7 days")),
        new(30, Loc.T("After 30 days")),
        new(90, Loc.T("After 90 days")),
        new(365, Loc.T("After 1 year")),
    ];

    /// <summary>Resolves dropdown items and selected index for a stored retention value.</summary>
    public static HistoryRetentionChoiceState Resolve(int storedDays)
    {
        var normalized = RetentionDays.FromField(
            storedDays,
            HistoryPreferences.Default.RetentionDays,
            RetentionDays.HistoryMinimum,
            RetentionDays.HistoryMaximum);

        var options = new List<HistoryRetentionOption>(Presets.Length + 1);
        var insertedCustom = false;
        var selectedIndex = -1;

        foreach (var preset in Presets)
        {
            if (preset.Days == normalized)
            {
                selectedIndex = options.Count;
            }
            else if (!insertedCustom && normalized < preset.Days && !IsPreset(normalized))
            {
                selectedIndex = options.Count;
                options.Add(new HistoryRetentionOption(normalized, FormatCustomLabel(normalized)));
                insertedCustom = true;
            }

            options.Add(preset);
        }

        if (selectedIndex < 0)
        {
            selectedIndex = options.Count;
            options.Add(new HistoryRetentionOption(normalized, FormatCustomLabel(normalized)));
        }

        return new HistoryRetentionChoiceState(options, selectedIndex);
    }

    /// <summary>Extracts the day count to save from the selected dropdown item.</summary>
    public static int SelectedDaysOrFallback(object? selectedItem, int fallbackDays) =>
        selectedItem is HistoryRetentionOption option
            ? option.Days
            : RetentionDays.FromField(
                fallbackDays,
                HistoryPreferences.Default.RetentionDays,
                RetentionDays.HistoryMinimum,
                RetentionDays.HistoryMaximum);

    /// <summary>
    /// What is asked before a shorter keep time is saved. A null <paramref name="removal"/> means History could not
    /// be counted, which is said rather than shown as none. Ref: #651.
    /// </summary>
    public static (string Title, string Body) ShorterKeepTimeQuestion(int days, HistoryRemoval? removal)
    {
        // Each case is one whole sentence: joined halves cannot be translated.
        var title = days == 365
            ? Loc.T("Keep for 1 year?")
            : Loc.Plural(days, "Keep for {0} day?", "Keep for {0} days?");
        var body = removal switch
        {
            null => Loc.T("The entries this deletes can't be counted right now."),
            { Entries: 1, Recordings: 0 } => Loc.T("1 History entry is older and will be deleted."),
            { Entries: 1 } => Loc.T("1 History entry is older and will be deleted, with its saved recording."),
            { Recordings: 0 } => Loc.Format("{0} History entries are older and will be deleted.", removal.Entries),
            { Recordings: 1 } => Loc.Format("{0} History entries are older and will be deleted, with 1 saved recording.", removal.Entries),
            _ => Loc.Format("{0} History entries are older and will be deleted, with {1} saved recordings.", removal.Entries, removal.Recordings),
        };
        return (title, body + " " + Loc.T("This can't be undone."));
    }

    private static bool IsPreset(int days) => Array.Exists(Presets, preset => preset.Days == days);

    private static string FormatCustomLabel(int days) =>
        Loc.Plural(days, "After {0} day (custom)", "After {0} days (custom)");
}
