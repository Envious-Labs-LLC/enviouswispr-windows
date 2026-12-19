namespace EnviousWispr.Core.Input;

/// <summary>
/// Matches recognized Windows remote desktop and virtual machine viewer processes so
/// automatic paste stays copy-only by default unless experimental Ctrl+V paste is opted in.
/// </summary>
public static class RemoteDesktopTargetCatalog
{
    private const string QemuProcessPrefix = "qemu-system-";

    private static readonly Dictionary<string, string> KnownAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mstsc"] = "Remote Desktop",
        ["msrdc"] = "Remote Desktop",
        ["WindowsApp"] = "Windows App",
        ["vmconnect"] = "Hyper-V",
        ["vmware"] = "VMware",
        ["vmware-view"] = "VMware Horizon",
        ["VirtualBoxVM"] = "VirtualBox",
        ["wfica32"] = "Citrix Workspace",
        ["CDViewer"] = "Citrix Workspace",
        ["AnyDesk"] = "AnyDesk",
        ["TeamViewer"] = "TeamViewer",
        ["rustdesk"] = "RustDesk",
        ["parsecd"] = "Parsec",
        ["moonlight"] = "Moonlight",
        ["vncviewer"] = "VNC Viewer",
        ["tvnviewer"] = "TightVNC",
        ["remoting_desktop"] = "Chrome Remote Desktop",
    };

    public static IReadOnlyCollection<string> KnownProcessNames => KnownAppNames.Keys;

    /// <summary>Normalizes a process path or executable name into its bare lower/case-preserved stem.</summary>
    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var trimmed = Path.GetFileName(processName.Trim());
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.Trim();
    }

    /// <summary>True when <paramref name="processName"/> belongs to a supported remote desktop or VM viewer.</summary>
    public static bool IsRemoteDesktopProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        if (normalized.Length == 0)
        {
            return false;
        }

        return KnownAppNames.ContainsKey(normalized) ||
            normalized.StartsWith(QemuProcessPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the human-readable client name for discovery copy, or null when unrecognized.</summary>
    public static string? DescribeAppName(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (KnownAppNames.TryGetValue(normalized, out var label))
        {
            return label;
        }

        if (normalized.StartsWith(QemuProcessPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "QEMU";
        }

        return null;
    }
}
