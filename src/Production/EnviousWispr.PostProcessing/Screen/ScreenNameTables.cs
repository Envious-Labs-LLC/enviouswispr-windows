using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// Names that are not said as they are written, each with one or two respellings in plain English letters; "ow" is
/// the sound in "cow". A name is here only when the letter rules of <see cref="ScreenNameSound"/> read it wrong.
/// Port of macOS <c>ScreenHardNames</c>.
/// </summary>
internal static class ScreenHardNames
{
    internal static readonly FrozenDictionary<string, string[]> Respellings = ScreenNameTables.Lines("screen-hard-names.txt")
        .Select(line => line.Split(':'))
        .DistinctBy(sides => sides[0])
        .ToFrozenDictionary(sides => sides[0], sides => sides[1].Split('+'), StringComparer.Ordinal);
}

/// <summary>
/// First names that people have, each with " +" behind it when the speech engine writes that name right by itself.
/// Port of macOS <c>ScreenGivenNames</c>. The list never supplies a spelling: it only says whether a heard word is a
/// real name, and so perhaps somebody else than the person on screen.
/// </summary>
internal static class ScreenGivenNames
{
    private static readonly FrozenDictionary<string, bool> Marks = ScreenNameTables.Lines("screen-given-names.txt")
        .Select(line => (Name: line.Split(' ')[0], Writable: line.EndsWith('+')))
        .DistinctBy(entry => entry.Name)
        .ToFrozenDictionary(entry => entry.Name, entry => entry.Writable, StringComparer.Ordinal);

    internal static bool Contains(string word) => Marks.ContainsKey(ScreenNameSound.Plain(word));

    /// <summary>Does the speech engine write this name right by itself? No for a name that is not on the list.</summary>
    internal static bool IsWritable(string word) => Marks.GetValueOrDefault(ScreenNameSound.Plain(word));

    /// <summary>
    /// Was somebody else named? A real first name was heard, and the engine would have written the visible one right,
    /// so the heard one was really said: "Danielle" is not Daniela. A visible name the engine cannot write ("Anaïs")
    /// may well come out as another one ("Agnes").
    /// </summary>
    internal static bool IsAnother(string said, string shown) =>
        Contains(said) && IsWritable(shown) && !SoundTheSame(said, shown);

    /// <summary>"Lindsay" and "Lindsey", "Kristen" and "Kristin". Not "Caroline" and "Carolyn", "Ellen" and "Alan".</summary>
    internal static bool SoundTheSame(string said, string shown)
    {
        if (ScreenNameSound.Plain(said) == ScreenNameSound.Plain(shown))
        {
            return true;
        }

        var (heard, visible) = (ScreenNameSound.Readings(said), ScreenNameSound.Readings(shown));
        if (ScreenNameSound.Similarity(heard, visible) >= 1)
        {
            return true;
        }

        // A real name is said as it is normally said. A visible name that is on no list may be said in any way.
        if (heard.Count == 0)
        {
            return false;
        }

        var first = WithWeakVowels(heard[0].Text);
        return (Contains(shown) ? visible.Take(1) : visible).Any(reading => WithWeakVowels(reading.Text) == first);
    }

    // Every short vowel after the first vowel counts as the same weak one.
    private static string WithWeakVowels(string reading)
    {
        var isFirst = true;
        return string.Concat(reading.Select(sound =>
        {
            if (!"aeiouAEIOU@".Contains(sound))
            {
                return sound;
            }

            var keep = isFirst || char.IsUpper(sound);
            isFirst = false;
            return keep ? sound : '@';
        }));
    }
}

internal static class ScreenNameTables
{
    /// <summary>The lines of an embedded table. A table that is missing is a broken build, so it throws.</summary>
    internal static string[] Lines(string name)
    {
        var resource = "EnviousWispr.PostProcessing.Resources." + name;
        using var stream = typeof(ScreenNameTables).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The table {resource} is not in the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
