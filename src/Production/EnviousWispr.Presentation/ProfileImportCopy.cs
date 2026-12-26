using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>What "Import profile" asks before it replaces anything, and what it says afterwards. Ref: #651.</summary>
public static class ProfileImportCopy
{
    public const string QuestionTitle = "Replace your words, snippets and settings?";

    public const string NoCopy =
        "A copy of your current words, snippets and settings could not be saved, so nothing was changed.";

    public static string Question(ReusableUserData incoming, ReusableUserData current)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        return $"This file has {Counted(incoming.CustomWords.Count, "word")} and {Counted(incoming.Snippets.Count, "snippet")}. " +
            $"They replace your {Counted(current.CustomWords.Count, "word")} and {Counted(current.Snippets.Count, "snippet")}, " +
            "and your settings.";
    }

    /// <param name="copyDirectory">Where the copy of what was replaced is.</param>
    /// <param name="keepTimeHeld">The file asked for a shorter History keep time and it was not taken.</param>
    public static string Done(string copyDirectory, bool keepTimeHeld) =>
        "Your words, snippets and settings now come from that file. " +
        (keepTimeHeld ? "History is still kept as long as before. " : string.Empty) +
        $"To go back, import the newest file in {copyDirectory}";

    private static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
