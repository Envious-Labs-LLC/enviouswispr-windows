using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>What the app says when it could not use the saved settings or words (#647).</summary>
public static class SavedFilesCopy
{
    public const string NotSavedTitle = "This change was not saved";

    /// <summary>The notice for this start, or null when nothing was recovered or lost: an update says nothing.</summary>
    public static (string Title, string Message)? AtStart(SettingsLoadResult load)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (load.Status is SettingsLoadStatus.NewerVersion)
        {
            return ("Settings from a newer version",
                "Your settings were saved by a newer version of EnviousWispr. Nothing was changed or deleted. Changes made now are not saved. Update EnviousWispr.");
        }

        if (load.Status is SettingsLoadStatus.Unavailable)
        {
            return ("Saved settings not read",
                "Your saved settings and words couldn't be read this time. Nothing was changed or deleted. Changes made now are not saved. Try relaunching.");
        }

        var settings = load.DamagedSettingsCopy;
        var words = load.DamagedWordsCopy;
        var keptWords = load.Settings.UserData.CustomWords.Count > 0 || load.Settings.UserData.Snippets.Count > 0;
        // Default settings turn History on, so someone who had it off is told.
        const string History = " History is on and keeps dictations until you delete them.";
        (string Title, string Message)? notice = (settings is not null, words is not null, load.WordsFileMissing) switch
        {
            (true, true, _) => ("Saved files set aside",
                "Your settings and saved words files were damaged and set aside for recovery. EnviousWispr started with default settings and an empty saved list." + History),
            (true, false, true) => ("Settings file set aside",
                "Your settings file was damaged and set aside for recovery, and your saved words file could not be found. EnviousWispr started with default settings and an empty saved list." + History),
            (true, false, false) => ("Settings file set aside",
                "Your settings file was damaged and set aside for recovery. EnviousWispr started with default settings." +
                (keptWords ? " Your words were kept." : "") + History),
            (false, true, _) => ("Saved words file set aside",
                "Your saved words file was damaged and moved aside for recovery. EnviousWispr started with an empty saved list."),
            (false, false, true) => ("Saved words file not found",
                "Your saved words file could not be found. EnviousWispr started with an empty saved list."),
            _ => null,
        };

        var copies = new[] { settings, words }.OfType<string>().ToArray();
        return notice is { } found && copies.Length > 0
            ? (found.Title, $"{found.Message} Kept as {string.Join(" and ", copies.Select(Path.GetFileName))} in {Path.GetDirectoryName(copies[0])}")
            : notice;
    }

    /// <summary>Why a change cannot be saved on this start, or null when it can.</summary>
    public static string? WhyNotSaved(SettingsLoadStatus status) => status switch
    {
        SettingsLoadStatus.NewerVersion =>
            "Your settings were saved by a newer version of EnviousWispr, so this version does not write over them. Update EnviousWispr.",
        SettingsLoadStatus.Unavailable =>
            "EnviousWispr could not read your saved settings when it started, so it does not write over them. Try relaunching.",
        _ => null,
    };
}
