using EnviousWispr.Core.Input;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>Code editors, by the name of their process. Only there is "session store" also the name of something in the code.</summary>
public static class CodingApps
{
    // The apps of coding agents. Their windows show code.
    private static readonly HashSet<string> Agents = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity", "claude", "codex",
    };

    private static readonly HashSet<string> Editors = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity ide", "code", "code - insiders", "codium", "cursor", "devenv", "nova", "sublime_text", "vscodium",
        "windsurf", "zed",
        // JetBrains, Android Studio included.
        "clion64", "datagrip64", "dataspell64", "goland64", "idea64", "phpstorm64", "pycharm64", "rider64", "rubymine64",
        "rustrover64", "studio64", "webstorm64",
    };

    public static bool Contains(string? processName) =>
        !string.IsNullOrEmpty(processName) && Editors.Contains(Path.GetFileNameWithoutExtension(processName));

    /// <summary>
    /// Apps whose window shows code: the editors, the terminals and the apps of coding agents. Only there can spoken
    /// words become a name from the code.
    /// </summary>
    public static bool ShowsCode(string? processName) =>
        Contains(processName) ||
        WindowsPastePolicy.IsTerminalProcess(processName) ||
        (!string.IsNullOrEmpty(processName) && Agents.Contains(Path.GetFileNameWithoutExtension(processName)));
}
