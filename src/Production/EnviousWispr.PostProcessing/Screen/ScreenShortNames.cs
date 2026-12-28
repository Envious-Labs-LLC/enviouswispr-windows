using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>Short names people choose for a first name. They stay as said. Port of macOS <c>ScreenShortNames</c>.</summary>
internal static class ScreenShortNames
{
    // Each line of the resource is long forms, then their short forms.
    private static readonly Lazy<(FrozenDictionary<string, HashSet<int>> Longs, FrozenDictionary<string, HashSet<int>> Shorts)> Index =
        new(Load, LazyThreadSafetyMode.PublicationOnly);

    private static readonly string[] Endings = ["ie", "ey", "y", "i", "e"];

    /// <summary>"Dan" and "Danielle", "Kate" and "Katie". Two long forms are two names: "Daniela" and "Danielle".</summary>
    internal static bool AreForms(string a, string b)
    {
        if (a == b)
        {
            return false;
        }

        var (longs, shorts) = Index.Value;
        return Share(longs, a, shorts, b) || Share(longs, b, shorts, a) ||
            (Share(shorts, a, shorts, b) && Stem(a) == Stem(b));
    }

    internal static bool IsLongForm(string name) => Index.Value.Longs.ContainsKey(name);

    private static bool Share(
        FrozenDictionary<string, HashSet<int>> one, string a, FrozenDictionary<string, HashSet<int>> other, string b) =>
        one.TryGetValue(a, out var x) && other.TryGetValue(b, out var y) && x.Overlaps(y);

    // "Danny" and "Dan", "Katie" and "Kate" have one stem.
    private static string Stem(string name)
    {
        var stem = name;
        if (Endings.FirstOrDefault(end => stem.Length > end.Length + 1 && stem.EndsWith(end, StringComparison.Ordinal)) is { } ending)
        {
            stem = stem[..^ending.Length];
        }

        return stem.Length >= 2 && stem[^1] == stem[^2] ? stem[..^1] : stem;
    }

    private static (FrozenDictionary<string, HashSet<int>>, FrozenDictionary<string, HashSet<int>>) Load()
    {
        var longs = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var shorts = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var line = 0;
        foreach (var entry in ScreenNameTables.Lines("screen-short-names.txt"))
        {
            var sides = entry.Split(':');
            Add(longs, sides[0], line);
            Add(shorts, sides[1], line);
            line++;
        }

        return (longs.ToFrozenDictionary(StringComparer.Ordinal), shorts.ToFrozenDictionary(StringComparer.Ordinal));

        static void Add(Dictionary<string, HashSet<int>> index, string names, int line)
        {
            foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!index.TryGetValue(name, out var lines))
                {
                    index[name] = lines = [];
                }

                lines.Add(line);
            }
        }
    }
}
