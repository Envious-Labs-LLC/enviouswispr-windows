using EnviousWispr.Core.IO;

namespace EnviousWispr.Core.Localization;

/// <summary>Which language the app itself speaks, and how the person's choice of it is kept (#834).</summary>
/// <remarks>
/// NOT OFFERED YET. Until every page is translated, <see cref="Offered"/> is false: there is no picker, the choice is
/// not read and Windows is not followed, so a person sees English as before. A test copy asks for the released
/// behaviour by name.
/// <para/>
/// THE CHOICE IS ITS OWN ONE-WORD FILE IN THE DATA FOLDER, read before anything is drawn and before the settings are
/// loaded. An older version ignores it, and a settings backup does not carry it from one PC to another.
/// </remarks>
public static class InterfaceLanguages
{
    /// <summary>The choice "follow Windows", and what an absent or unreadable choice means.</summary>
    public const string SystemDefault = "system";

    /// <summary>The file in the data folder that holds the choice.</summary>
    public const string FileName = "interface-language";

    // The longest a file that holds one of the known words can be, with a byte order mark and a line end.
    private const int LongestFile = 16;

    /// <summary>Turned on by the step that offers the languages to people.</summary>
    public static bool Offered => false;

    /// <summary>The languages the app speaks, English first, as the picker lists them.</summary>
    public static IReadOnlyList<string> Shipped { get; } = ["en", "de", "fr", "es"];

    /// <summary>A language named in itself, never translated.</summary>
    public static string OwnName(string language) => language switch
    {
        "de" => "Deutsch",
        "fr" => "Fran\u00E7ais",
        "es" => "Espa\u00F1ol",
        _ => "English",
    };

    /// <summary>The chosen language; else the first of Windows' preferred languages that ships; else English.</summary>
    /// <param name="choice">A shipped language or <see cref="SystemDefault"/>.</param>
    /// <param name="windowsLanguages">The person's Windows display languages, preferred first, such as "de-AT".</param>
    public static string Resolve(string choice, IReadOnlyList<string> windowsLanguages)
    {
        ArgumentNullException.ThrowIfNull(windowsLanguages);
        return Shipped.Contains(choice)
            ? choice
            : windowsLanguages.Select(Main).FirstOrDefault(language => language is not null) ?? "en";
    }

    /// <summary>The full tag Windows is told. The person's own region stays where their list names one.</summary>
    public static string WindowsTag(string language, IReadOnlyList<string> windowsLanguages)
    {
        ArgumentNullException.ThrowIfNull(windowsLanguages);
        return windowsLanguages.FirstOrDefault(tag => tag.Contains('-', StringComparison.Ordinal) && Main(tag) == language)
            ?? language switch
            {
                "de" => "de-DE",
                "fr" => "fr-FR",
                "es" => "es-ES",
                _ => "en-US",
            };
    }

    /// <summary>The saved choice. Absent, unreadable, too long or unknown is "follow Windows"; the file is left alone.</summary>
    public static string ReadChoice(string dataDirectory)
    {
        try
        {
            var file = new FileInfo(Path.Combine(dataDirectory, FileName));
            if (!file.Exists || file.Length > LongestFile)
            {
                return SystemDefault;
            }

            var word = File.ReadAllText(file.FullName).Trim();
            return IsChoice(word) ? word : SystemDefault;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SystemDefault;
        }
    }

    /// <summary>Saves the choice whole or not at all. False when it was not saved.</summary>
    public static bool TrySaveChoice(string dataDirectory, string choice)
    {
        if (!IsChoice(choice))
        {
            return false;
        }

        try
        {
            return AtomicFileWriter.WriteText(Path.Combine(dataDirectory, FileName), choice);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsChoice(string word) => word == SystemDefault || Shipped.Contains(word);

    // "de-AT" is "de"; a language that does not ship is nothing.
    private static string? Main(string tag)
    {
        var main = tag.Split('-')[0];
        return Shipped.FirstOrDefault(language => language.Equals(main, StringComparison.OrdinalIgnoreCase));
    }
}
