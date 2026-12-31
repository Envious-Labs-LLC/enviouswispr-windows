using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>What the app says when it could not use the saved settings or words (#647).</summary>
public static class SavedFilesCopy
{
    public static string NotSavedTitle => Loc.T("This change was not saved");

    /// <summary>The notice for this start, or null when nothing was recovered or lost: an update says nothing.</summary>
    public static (string Title, string Message)? AtStart(SettingsLoadResult load)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (load.Status is SettingsLoadStatus.NewerVersion)
        {
            return (Loc.T("Settings from a newer version"),
                Loc.T("Your settings were saved by a newer version of EnviousWispr. Nothing was changed or deleted. Changes made now are not saved. Update EnviousWispr."));
        }

        if (load.Status is SettingsLoadStatus.Unavailable)
        {
            return (Loc.T("Saved settings not read"),
                Loc.T("Your saved settings and words couldn't be read this time. Nothing was changed or deleted. Changes made now are not saved. Try relaunching."));
        }

        var settings = load.DamagedSettingsCopy;
        var words = load.DamagedWordsCopy;
        var keptWords = load.Settings.UserData.CustomWords.Count > 0 || load.Settings.UserData.Snippets.Count > 0;
        // Default settings turn History on, so someone who had it off is told.
        var history = " " + Loc.T("History is on and keeps dictations until you delete them.");
        (string Title, string Message)? notice = (settings is not null, words is not null, load.WordsFileMissing) switch
        {
            (true, true, _) => (Loc.T("Saved files set aside"),
                Loc.T("Your settings and saved words files were damaged and set aside for recovery. EnviousWispr started with default settings and an empty saved list.") + history),
            (true, false, true) => (Loc.T("Settings file set aside"),
                Loc.T("Your settings file was damaged and set aside for recovery, and your saved words file could not be found. EnviousWispr started with default settings and an empty saved list.") + history),
            (true, false, false) => (Loc.T("Settings file set aside"),
                Loc.T("Your settings file was damaged and set aside for recovery. EnviousWispr started with default settings.") +
                (keptWords ? " " + Loc.T("Your words were kept.") : "") + history),
            (false, true, _) => (Loc.T("Saved words file set aside"),
                Loc.T("Your saved words file was damaged and moved aside for recovery. EnviousWispr started with an empty saved list.")),
            (false, false, true) => (Loc.T("Saved words file not found"),
                Loc.T("Your saved words file could not be found. EnviousWispr started with an empty saved list.")),
            _ => null,
        };

        var copies = new[] { settings, words }.OfType<string>().ToArray();
        return notice is { } found && copies.Length > 0
            ? (found.Title, found.Message + " " + (copies.Length == 1
                ? Loc.Format("Kept as {0} in {1}", Path.GetFileName(copies[0]), Path.GetDirectoryName(copies[0]))
                : Loc.Format("Kept as {0} and {1} in {2}", Path.GetFileName(copies[0]), Path.GetFileName(copies[1]), Path.GetDirectoryName(copies[0]))))
            : notice;
    }

    /// <summary>Why a change cannot be saved on this start, or null when it can.</summary>
    public static string? WhyNotSaved(SettingsLoadStatus status) => status switch
    {
        SettingsLoadStatus.NewerVersion =>
            Loc.T("Your settings were saved by a newer version of EnviousWispr, so this version does not write over them. Update EnviousWispr."),
        SettingsLoadStatus.Unavailable =>
            Loc.T("EnviousWispr could not read your saved settings when it started, so it does not write over them. Try relaunching."),
        _ => null,
    };
}
