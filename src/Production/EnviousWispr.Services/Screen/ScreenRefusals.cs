using EnviousWispr.Core.Input;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Screen;

/// <summary>The apps whose windows are never read.</summary>
internal static class ScreenRefusals
{
    private static readonly HashSet<string> PasswordApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "1Password", "Bitwarden", "KeePass", "KeePassXC", "LastPass", "NordPass", "keeperpasswordmanager", "Enpass",
        "RoboForm", "ProtonPass", "Proton Pass", "Dashlane", "pwsafe",
    };

    // Viewers and virtual machines beyond the ones paste already treats as remote.
    private static readonly HashSet<string> OtherViewers = new(StringComparer.OrdinalIgnoreCase)
    {
        "vmplayer", "VirtualBox", "RDCMan", "mRemoteNG", "nxplayer", "strwinclt",
    };

    /// <summary>True for our own app, a password app, a remote desktop, a skipped app, or an app with no name.</summary>
    public static bool Refuses(string? processName, IReadOnlyList<string> skippedApps)
    {
        var name = RemoteDesktopTargetCatalog.NormalizeProcessName(processName);
        return name.Length == 0 ||
            name.StartsWith("EnviousWispr", StringComparison.OrdinalIgnoreCase) ||
            PasswordApps.Contains(name) ||
            OtherViewers.Contains(name) ||
            RemoteDesktopTargetCatalog.IsRemoteDesktopProcess(name) ||
            WindowsWindowIdentity.IsProtectedProcess(name) ||
            skippedApps.Any(app => string.Equals(
                RemoteDesktopTargetCatalog.NormalizeProcessName(app), name, StringComparison.OrdinalIgnoreCase));
    }
}
