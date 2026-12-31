using System.Globalization;
using System.Runtime.InteropServices;
using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App.Localization;

/// <summary>Sets the app's language before anything is drawn (#834).</summary>
/// <remarks>
/// NOT FOR PEOPLE YET (<see cref="InterfaceLanguages.Offered"/>). Without the test variable nothing here runs, so
/// the app behaves as it did before, menus that Windows draws included. <c>ENVIOUSWISPR_UAT_LANGUAGE</c> set to a
/// language forces it; set to <c>released</c> it follows the saved choice and Windows, with the picker shown.
/// <para/>
/// THREE OWNERS OF TEXT, THREE SETTINGS: our sentences (<see cref="Loc"/>), the framework's own controls
/// (the language override) and the menus Windows draws, such as Cut and Paste (the process's preferred UI
/// languages; the override alone left them English in the installed build).
/// <para/>
/// <c>CultureInfo</c> IS DELIBERATELY LEFT ALONE: setup and AI polish read it as the language of the person's
/// Windows, and everything written to a file keeps the formatting it had.
/// </remarks>
internal static class InterfaceLanguageStartup
{
    public const string TestVariable = "ENVIOUSWISPR_UAT_LANGUAGE";

    /// <summary>The test value that means "behave as the app will once the languages are offered".</summary>
    public const string AsReleased = "released";

    private const uint LanguageNames = 0x8;

    private static IReadOnlyList<string> s_windowsLanguages = [];

    private static string s_dataDirectory = "";

    // The language of this run as Windows names it, or null when nothing was set.
    private static string? s_tag;

    /// <summary>Whether the person can choose the language in this run.</summary>
    public static bool Offered { get; private set; }

    /// <summary>The choice as it is saved now.</summary>
    public static string Choice { get; private set; } = InterfaceLanguages.SystemDefault;

    /// <summary>The language the app would start in with this choice, with Windows as it was at this start.</summary>
    public static string LanguageFor(string choice) => InterfaceLanguages.Resolve(choice, s_windowsLanguages);

    /// <summary>Keeps the person's choice for the next start. False when it could not be written.</summary>
    public static bool Save(string choice)
    {
        if (!Offered || !InterfaceLanguages.TrySaveChoice(s_dataDirectory, choice))
        {
            return false;
        }

        Choice = choice;
        return true;
    }

    /// <summary>Tells a window's screen reader which language it reads.</summary>
    public static void Mark(FrameworkElement root)
    {
        if (s_tag is { } tag)
        {
            root.Language = tag;
        }
    }

    /// <param name="requested">The test variable.</param>
    /// <param name="dataDirectory">Asked for only when the saved choice is read.</param>
    public static void Apply(string? requested, Func<string> dataDirectory)
    {
        var forced = requested is "de" or "es" or "fr";
        Offered = !forced && (InterfaceLanguages.Offered || requested == AsReleased);
        if (!forced && !Offered)
        {
            return;
        }

        // Read once before anything is overridden: .NET keeps the first answer, and setup and AI polish take it as
        // the language of the person's Windows.
        _ = CultureInfo.CurrentUICulture;
        s_windowsLanguages = WindowsLanguages();
        if (Offered)
        {
            s_dataDirectory = dataDirectory();
            Choice = InterfaceLanguages.ReadChoice(s_dataDirectory);
        }

        var language = forced ? requested! : LanguageFor(Choice);
        Loc.Use(language);
        s_tag = InterfaceLanguages.WindowsTag(language, s_windowsLanguages);

        // A failure from here on leaves what Windows draws as it was. It never stops the app.
        TellTheControls(s_tag);

        // The list ends with two nulls; the marshaller adds the second.
        if (!SetProcessPreferredUILanguages(LanguageNames, s_tag + "\0", out _))
        {
            System.Diagnostics.Debug.WriteLine("Preferred UI language was refused.");
        }
    }

    private static void TellTheControls(string tag)
    {
#if !ENVIOUSWISPR_UNPACKAGED
        // Windows REMEMBERS the override for an installed package, so a test run of the Store build sets none.
        if (!InterfaceLanguages.Offered)
        {
            return;
        }
#endif

        try
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = tag;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"Language override failed: {exception.GetType().Name}");
        }
    }

    /// <summary>The person's Windows display languages, preferred first; empty when Windows does not say.</summary>
    private static string[] WindowsLanguages()
    {
        uint length = 0;
        if (!GetUserPreferredUILanguages(LanguageNames, out _, null, ref length) || length == 0)
        {
            return [];
        }

        var buffer = new char[length];
        return GetUserPreferredUILanguages(LanguageNames, out _, buffer, ref length)
            ? new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessPreferredUILanguages(uint flags, string languages, out uint count);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserPreferredUILanguages(uint flags, out uint count, [Out] char[]? languages, ref uint length);
}
