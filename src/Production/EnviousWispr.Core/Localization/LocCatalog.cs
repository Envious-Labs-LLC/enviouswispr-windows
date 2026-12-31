using System.Globalization;
using System.Text.Json;

namespace EnviousWispr.Core.Localization;

/// <summary>One language's answers, keyed by the English sentence (#834; macOS keys its catalog the same way).</summary>
/// <remarks>
/// NOTHING HERE FAILS OUT LOUD. A sentence with no row, an empty translation or a translation whose
/// placeholders do not fit comes back in English, and a table that cannot be read makes the whole run English:
/// a language is a limb, and a key or an empty button on screen is worse than English.
/// </remarks>
public sealed class LocCatalog
{
    private const string ResourcePrefix = "EnviousWispr.Core.Localization.";

    private readonly Dictionary<(string English, string Context), string> _rows;

    private LocCatalog(string language, Dictionary<(string, string), string> rows)
    {
        Language = language;
        _rows = rows;
    }

    public static LocCatalog English { get; } = new("en", []);

    /// <summary>The languages that have tables, by their two letters.</summary>
    public static IReadOnlyList<string> Translated { get; } = ["de", "es", "fr"];

    public string Language { get; }

    /// <summary>The tables shipped inside this assembly, one per part of the app, as their JSON text.</summary>
    public static IReadOnlyList<(string Name, string Json)> EmbeddedTables()
    {
        var assembly = typeof(LocCatalog).Assembly;
        var tables = new List<(string, string)>();
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            tables.Add((name[ResourcePrefix.Length..], reader.ReadToEnd()));
        }

        return tables;
    }

    public static LocCatalog Load(string language) =>
        Parse(language, EmbeddedTables().Select(table => table.Json));

    /// <summary>A catalog from table texts. English for a language without tables or for any unreadable one.</summary>
    public static LocCatalog Parse(string language, IEnumerable<string> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
        if (!Translated.Contains(language))
        {
            return English;
        }

        var rows = new Dictionary<(string, string), string>();
        try
        {
            foreach (var table in tables)
            {
                using var document = JsonDocument.Parse(table);
                foreach (var row in document.RootElement.EnumerateArray())
                {
                    var english = Text(row, "en");
                    var translated = Text(row, language);
                    if (english.Length > 0 && !string.IsNullOrWhiteSpace(translated))
                    {
                        rows.TryAdd((english, Text(row, "context")), translated);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return English;
        }

        return new LocCatalog(language, rows);
    }

    public string T(string english, string context = "") =>
        _rows.TryGetValue((english, context), out var translated) ? translated : english;

    /// <summary>A sentence with <c>{0}</c>-style values in it. Values are written the Windows region's way.</summary>
    public string Format(string english, params object?[] args) => Fill(T(english), english, args);

    /// <summary>The singular or plural sentence for a count; <c>{0}</c> is the count, further values follow.</summary>
    /// <remarks>French says the singular for 0 as well as 1. English, shown or fallen back to, never does.</remarks>
    public string Plural(long count, string one, string other, params object?[] args)
    {
        var values = new object?[(args?.Length ?? 0) + 1];
        values[0] = count;
        args?.CopyTo(values, 1);

        var singular = count == 1 || (count == 0 && Language == "fr");
        var key = singular ? one : other;
        if (_rows.TryGetValue((key, ""), out var translated))
        {
            return Fill(translated, key, values);
        }

        var english = count == 1 ? one : other;
        return Fill(english, english, values);
    }

    private static string Fill(string template, string english, object?[] args)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            try
            {
                return string.Format(CultureInfo.CurrentCulture, english, args);
            }
            catch (FormatException)
            {
                return english;
            }
        }
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
}
