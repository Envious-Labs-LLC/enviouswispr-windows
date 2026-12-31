using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>What "Import profile" asks before it replaces anything, and what it says afterwards. Ref: #651.</summary>
public static class ProfileImportCopy
{
    public static string QuestionTitle => Loc.T("Replace your words, snippets and settings?");

    public static string NoCopy =>
        Loc.T("A copy of your current words, snippets and settings could not be saved, so nothing was changed.");

    public static string Question(ReusableUserData incoming, ReusableUserData current)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        return Loc.Format(
            "This file has {0} and {1}. They replace your {2} and {3}, and your settings.",
            Words(incoming.CustomWords.Count),
            Snippets(incoming.Snippets.Count),
            Words(current.CustomWords.Count),
            Snippets(current.Snippets.Count));
    }

    /// <param name="copyDirectory">Where the copy of what was replaced is.</param>
    /// <param name="keepTimeHeld">The file asked for a shorter History keep time and it was not taken.</param>
    public static string Done(string copyDirectory, bool keepTimeHeld) => keepTimeHeld
        ? Loc.Format("Your words, snippets and settings now come from that file. History is still kept as long as before. To go back, import the newest file in {0}", copyDirectory)
        : Loc.Format("Your words, snippets and settings now come from that file. To go back, import the newest file in {0}", copyDirectory);

    private static string Words(int count) => Loc.Plural(count, "{0} word", "{0} words");

    private static string Snippets(int count) => Loc.Plural(count, "{0} snippet", "{0} snippets");
}
