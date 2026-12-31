using System.Runtime.InteropServices;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.App.Localization;

/// <summary>Sets the app's language before anything is drawn (#834).</summary>
/// <remarks>
/// TEST COPIES ONLY, UNTIL EVERY PAGE IS TRANSLATED. The language comes from
/// <c>ENVIOUSWISPR_UAT_LANGUAGE</c>; without it nothing here runs, so the app behaves as it did before,
/// menus that Windows draws included.
/// <para/>
/// THREE OWNERS OF TEXT, THREE SETTINGS: our sentences (<see cref="Loc"/>), the framework's own controls
/// (the language override) and the menus Windows draws, such as Cut and Paste (the process's preferred UI
/// languages; the override alone left them English in the installed build).
/// <para/>
/// <c>CultureInfo</c> IS DELIBERATELY LEFT ALONE: setup and AI polish read it as the language of the person's
/// Windows, and numbers follow the Windows region.
/// </remarks>
internal static class InterfaceLanguageStartup
{
    public const string TestVariable = "ENVIOUSWISPR_UAT_LANGUAGE";

    private const uint LanguageNames = 0x8;

    public static void Apply(string? requested)
    {
        var tag = requested switch
        {
            "de" => "de-DE",
            "es" => "es-ES",
            "fr" => "fr-FR",
            _ => null,
        };
        if (tag is null)
        {
            return;
        }

        Loc.Use(requested!);

        // A failure here leaves the menus Windows draws as they were. It never stops the app.
#if ENVIOUSWISPR_UNPACKAGED
        // DIRECT BUILD ONLY. Windows REMEMBERS this override for an installed package, so one test run of the
        // Store build would leave its controls in the test language for good. The direct build forgets it on exit.
        try
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = tag;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"Language override failed: {exception.GetType().Name}");
        }
#endif

        // The list ends with two nulls; the marshaller adds the second.
        if (!SetProcessPreferredUILanguages(LanguageNames, tag + "\0", out _))
        {
            System.Diagnostics.Debug.WriteLine("Preferred UI language was refused.");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessPreferredUILanguages(uint flags, string languages, out uint count);
}
