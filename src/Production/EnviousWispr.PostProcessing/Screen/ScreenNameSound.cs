using System.Collections.Frozen;
using System.Text;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// How a written name sounds in English, roughly, so two spellings of one name can be compared: "Kathy" and
/// "Cathy", "Sean" and "Shaun", "Shivon" and "Siobhan". Port of macOS <c>ScreenNameSound</c>.
/// </summary>
/// <remarks>
/// Pure letter rules, no model and no lookup outside this file and its tables. One name can have several readings
/// ("Joaquin", "Xi"), so <see cref="Readings"/> gives a small set and callers compare the best pair. In a reading
/// a consonant keeps one symbol per sound ("S" = sh, "C" = ch, "T" = th, "N" = ng, "J" = j or soft g), a vowel is
/// "a e i o u" when short and "A E I O U" when long, and "@" when unstressed.
/// </remarks>
internal static partial class ScreenNameSound
{
    private const int FirstSymbol = 64;
    private const int SymbolCount = 59;
    private const string VowelSymbols = "aeiouAEIOU@";

    private static readonly FrozenDictionary<string, string> Irregular = ParseIrregular();

    private static readonly double[] Gaps = [.. Enumerable.Range(0, SymbolCount).Select(i => Gap((char)(i + FirstSymbol)))];

    private static readonly bool[] IsConsonant =
        [.. Enumerable.Range(0, SymbolCount).Select(i => (char)(i + FirstSymbol))
            .Select(c => !VowelSymbols.Contains(c) && !"hwy".Contains(c))];

    // Above the swaps, which read it: fields are set in the order they stand in.
    private static readonly string[] Close = ["sz", "SCJ", "tdT", "kg", "pb", "fv", "mnN", "sS", "Tf", "zJ"];

    private static readonly double[][] Swaps =
        [.. Enumerable.Range(0, SymbolCount).Select(x =>
            Enumerable.Range(0, SymbolCount).Select(y => Swap((char)(x + FirstSymbol), (char)(y + FirstSymbol))).ToArray())];

    private static readonly int H = 'h' - FirstSymbol;

    private static readonly FrozenDictionary<char, string> Accents = new Dictionary<char, string>
    {
        ['ñ'] = "ny", ['ń'] = "ny", ['ň'] = "ny", ['ś'] = "sh", ['š'] = "sh", ['ş'] = "sh", ['ș'] = "sh",
        ['č'] = "ch", ['ć'] = "ch", ['ž'] = "zh", ['ż'] = "zh", ['ź'] = "zh", ['ř'] = "rzh", ['ł'] = "w",
        ['ó'] = "oo", ['ů'] = "oo", ['ü'] = "oo", ['ğ'] = "", ['ț'] = "ts", ['ţ'] = "ts", ['ě'] = "ye",
        ['å'] = "o", ['đ'] = "j", ['ą'] = "on", ['ę'] = "en", ['ø'] = "u", ['ö'] = "u", ['ã'] = "an",
    }.ToFrozenDictionary();

    // Letter groups that languages read in more than one way. Each rule adds a respelling, in this order.
    private static readonly (string Find, string[] Use)[] Branches =
    [
        ("sio", ["sho"]), ("bh", ["v"]), ("mh", ["v"]), ("dh", ["d"]), ("aoi", ["ee"]), ("cz", ["ch"]),
        ("sz", ["sh"]), ("rz", ["zh"]), ("sch", ["sh"]), ("tsch", ["ch"]), ("ch", ["sh", "k"]), ("gn", ["ny"]),
        ("gli", ["li"]), ("x", ["sh", "z", "h"]), ("zh", ["j"]), ("q", ["ch"]), ("j", ["y", "h", "zh"]),
        ("w", ["v"]), ("ll", ["y"]), ("ei", ["ie", "ay"]), ("ie", ["ee"]), ("g", ["j"]), ("th", ["t"]),
        ("ng", ["n"]), ("kn", ["n"]), ("ps", ["s"]), ("ij", ["ay"]), ("oe", ["u"]), ("eu", ["oy"]),
        ("z", ["ts"]), ("kj", ["ch", "ki"]), ("aa", ["o"]), ("ey", ["igh"]), ("ei", ["igh"]), ("ai", ["igh"]),
        ("ay", ["igh"]), ("aye", ["igh"]), ("c", ["ts", "ch"]), ("au", ["ow"]), ("ae", ["ay"]),
    ];

    /// <summary>One way to say a word, with everything that a comparison needs of it.</summary>
    internal sealed class Reading : IEquatable<Reading>
    {
        public Reading(string text)
        {
            Text = text;
            Symbols = [.. text.Select(c => c is >= '@' and <= 'z' ? c - FirstSymbol : 0)];
            Weight = Symbols.Sum(symbol => Gaps[symbol]);
            Consonants = [.. Symbols.Where(symbol => IsConsonant[symbol])];
        }

        public string Text { get; }

        /// <summary>The symbols as numbers from 0 ("@") to 58 ("z"). Another character counts as "@".</summary>
        internal int[] Symbols { get; }

        internal double Weight { get; }

        internal int[] Consonants { get; }

        public static Reading operator +(Reading first, Reading last) => new(first.Text + last.Text);

        public bool Equals(Reading? other) => other is not null && Symbols.AsSpan().SequenceEqual(other.Symbols);

        public override bool Equals(object? obj) => Equals(obj as Reading);

        public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>Lower case ASCII letters only: "Renée" and "Renee" are one spelling here.</summary>
    internal static string Plain(string word) => ScreenText.Plain(word);

    /// <summary>Up to <paramref name="limit"/> ways to read a word. Empty for a word without letters.</summary>
    internal static List<Reading> Readings(string word, int limit = 12)
    {
        var letters = Plain(word);
        if (letters.Length == 0)
        {
            return [];
        }

        var sounds = new List<string>();
        if (Irregular.TryGetValue(letters, out var fixedReading))
        {
            sounds.Add(fixedReading);
        }

        if (ScreenHardNames.Respellings.TryGetValue(letters, out var respellings))
        {
            sounds.AddRange(respellings.Select(spelling => Regular(spelling.Replace("ow", "auw", StringComparison.Ordinal))));
        }

        // Read by its letters, "Eli" would be "Ellie".
        if (letters == "eli")
        {
            return [.. sounds.Select(sound => new Reading(sound))];
        }

        // The accents say how a name sounds: "Muñoz", "Đorđe", "Šárka".
        var spellings = SpellingVariants(letters);
        if (word.Any(c => c >= 128))
        {
            var accented = new StringBuilder();
            foreach (var c in word.Normalize(NormalizationForm.FormC).ToLowerInvariant())
            {
                accented.Append(Accents.TryGetValue(c, out var spelled) ? spelled : c.ToString());
            }

            var respelled = Plain(accented.ToString());
            if (respelled != letters)
            {
                spellings = [.. SpellingVariants(respelled), .. spellings];
            }
        }

        foreach (var variant in spellings)
        {
            var sound = Regular(variant);
            if (sound.Length > 0 && !sounds.Contains(sound, StringComparer.Ordinal))
            {
                sounds.Add(sound);
            }

            if (sounds.Count >= limit)
            {
                break;
            }
        }

        return [.. sounds.Select(sound => new Reading(sound))];
    }

    /// <summary>
    /// A word as somebody says it who does not know the name: a hard "c" and a hard "g" before e, i and y
    /// ("Kipolina" for Cipollina). Null when it has neither. It is no part of <see cref="Readings"/>, because the
    /// name check learned with those.
    /// </summary>
    internal static Reading? Misread(string word)
    {
        var letters = Plain(word);
        bool IsSoft(int i) => letters[i] is 'c' or 'g' && i + 1 < letters.Length && letters[i + 1] is 'e' or 'i' or 'y';
        if (!Enumerable.Range(0, letters.Length).Any(IsSoft))
        {
            return null;
        }

        var hard = new StringBuilder();
        for (var i = 0; i < letters.Length; i++)
        {
            hard.Append(IsSoft(i) ? (letters[i] == 'c' ? "k" : "gh") : letters[i].ToString());
        }

        return new Reading(Regular(hard.ToString()));
    }

    /// <summary>1.0 = the same sound, 0.0 = nothing alike. The best pair of readings counts.</summary>
    internal static double Similarity(string a, string b) => Similarity(Readings(a), Readings(b));

    /// <param name="atLeast">What the caller needs. A pair that cannot reach it counts as 0, which saves nearly all
    /// of the work beside a full window.</param>
    internal static double Similarity(IReadOnlyList<Reading> a, IReadOnlyList<Reading> b, double atLeast = 0)
    {
        var best = 0.0;
        foreach (var x in a)
        {
            foreach (var y in b)
            {
                best = Math.Max(best, Pair(x, y, atLeast));
                if (best >= 1)
                {
                    return 1;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// The nearest pair of readings of what was heard and of a visible name, for the name check. The likeness has
    /// three digits. Of equally near pairs the first counts, so two texts with nothing in common give their first
    /// readings; a text without letters has the reading "".
    /// </summary>
    internal static (double Likeness, string Heard, string Shown, bool SameConsonants) Compare(string heard, string shown)
    {
        var said = Readings(string.Concat(heard.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Plain)));
        var visible = Readings(shown);
        var best = (Likeness: 0.0, Heard: said.Count > 0 ? said[0].Text : "", Shown: visible.Count > 0 ? visible[0].Text : "");
        foreach (var x in said)
        {
            foreach (var y in visible)
            {
                var likeness = Pair(x, y, 0);
                if (likeness > best.Likeness)
                {
                    best = (likeness, x.Text, y.Text);
                }
            }
        }

        return (Math.Round(best.Likeness * 1000, MidpointRounding.AwayFromZero) / 1000, best.Heard, best.Shown,
            SameConsonants(said, visible));
    }

    /// <summary>Do two names share the same consonants in the same order, in any reading?</summary>
    internal static bool SameConsonants(IReadOnlyList<Reading> a, IReadOnlyList<Reading> b) =>
        b.Any(shown => a.Any(said => said.Consonants.AsSpan().SequenceEqual(shown.Consonants)));

    private static FrozenDictionary<string, string> ParseIrregular() => IrregularList
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(entry => entry.Split(':'))
        .ToFrozenDictionary(sides => sides[0], sides => sides[1], StringComparer.Ordinal);

    private static List<string> SpellingVariants(string letters)
    {
        var variants = new List<string> { letters };
        // "Nkosi", "Mbappe": the first letter is a syllable of its own.
        if (letters.Length >= 2 && letters[0] is 'n' or 'm' && !IsVowel(letters[1]) &&
            letters[1] is not ('y' or 'c' or 'h') && letters[1] != letters[0])
        {
            variants.Add("e" + letters);
        }

        foreach (var (find, uses) in Branches)
        {
            if (!letters.Contains(find, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var use in uses)
            {
                foreach (var base_ in variants.Take(4).ToArray())
                {
                    var next = base_.Replace(find, use, StringComparison.Ordinal);
                    if (!variants.Contains(next, StringComparer.Ordinal))
                    {
                        variants.Add(next);
                    }
                }
            }

            if (variants.Count > 24)
            {
                break;
            }
        }

        return variants;
    }

    private static bool IsVowel(char? letter) => letter is 'a' or 'e' or 'i' or 'o' or 'u';

    /// <summary>Plain English reading of a respelled word.</summary>
    private static string Regular(string c)
    {
        var result = new StringBuilder();
        var i = 0;
        char? At(int n) => n >= 0 && n < c.Length ? c[n] : null;
        bool Has(string s) => string.CompareOrdinal(c, i, s, 0, s.Length) == 0 && i + s.Length <= c.Length;
        bool IsEnd(int n) => i + n == c.Length;
        void Put(char letter, int n)
        {
            if (result.Length == 0 || result[^1] != letter)
            {
                result.Append(letter);
            }

            i += n;
        }

        while (i < c.Length)
        {
            // Vowel groups first: longest match wins.
            if (Has("eigh")) { Put('A', 4); continue; }
            if (Has("augh")) { Put('o', 4); continue; }
            if (Has("ough")) { Put('O', 4); continue; }
            if (Has("igh")) { Put('I', 3); continue; }
            if (Has("iew")) { Put('U', 3); continue; }
            if (Has("eau")) { Put('O', 3); continue; }

            // Unstressed "-ey" is "ee" (Tracey, Casey); elsewhere the group is "ay".
            if (Has("ey") || Has("ay") || Has("ai")) { Put(Has("ey") && IsEnd(2) && i > 1 ? 'E' : 'A', 2); continue; }
            if (Has("ei")) { Put(IsEnd(2) ? 'I' : 'E', 2); continue; }
            if (Has("ee") || Has("ea")) { Put('E', 2); continue; }
            if (Has("ie")) { Put(IsEnd(2) && i <= 1 ? 'I' : 'E', 2); continue; }
            if (Has("oa"))
            {
                Put('O', 0);
                if (At(i + 2) == 'n' && At(i + 3) == 'n')
                {
                    Put('a', 0);
                }

                i += 2;
                continue;
            }

            if (Has("oe") && IsEnd(2)) { Put('O', 2); continue; }
            if (Has("oo") || Has("ou") || Has("ew") || Has("ue")) { Put('U', 2); continue; }
            if (Has("au") || Has("aw")) { Put('o', 2); continue; }
            if (Has("oy") || Has("oi")) { Put('O', 0); Put('E', 2); continue; }
            if (Has("ow")) { Put('O', 2); continue; }

            // Consonant groups.
            if (Has("sh")) { Put('S', 2); continue; }
            if (Has("tch")) { Put('C', 3); continue; }
            if (Has("ch")) { Put(At(i + 2) is 'r' or 'l' ? 'k' : 'C', 2); continue; }
            if (Has("ph")) { Put('f', 2); continue; }
            if (Has("th")) { Put('T', 2); continue; }
            if (Has("ck")) { Put('k', 2); continue; }
            if (Has("gh")) { Put('g', 2); continue; }
            if (Has("wh")) { Put('w', 2); continue; }
            if (Has("wr")) { Put('r', 2); continue; }
            if (Has("qu")) { Put('k', 0); Put('w', 2); continue; }
            if (Has("ng") && IsEnd(2)) { Put('N', 2); continue; }

            var ch = c[i];
            var next = At(i + 1);
            switch (ch)
            {
                case 'a' or 'e' or 'i' or 'o' or 'u':
                    // A silent final e, also before a final s ("James"), makes the vowel before it long.
                    if (ch == 'e' && IsEnd(1) && result.Length > 1 && !VowelSymbols.Contains(result[^1]))
                    {
                        i++;
                        break;
                    }

                    var magic = !IsVowel(next) && next is not ('y' or 'h' or 'x') && At(i + 2) == 'e' && i + 3 == c.Length;
                    if (magic)
                    {
                        Put(char.ToUpperInvariant(ch), 1);
                    }
                    else if (ch == 'i' && (IsEnd(1) || IsVowel(next)))
                    {
                        Put('E', 1);
                    }
                    else if (ch == 'o' && (IsEnd(1) || IsVowel(next)))
                    {
                        Put('O', 1);
                    }
                    else
                    {
                        Put(ch, 1);
                    }

                    break;
                case 'y':
                    if (i == 0 || (IsVowel(At(i - 1)) && IsVowel(next)))
                    {
                        Put(IsVowel(next) ? 'y' : 'i', 1);
                    }
                    else if (IsEnd(1) || IsVowel(next))
                    {
                        Put('E', 1);
                    }
                    else if (At(i + 2) == 'e' && i + 3 == c.Length)
                    {
                        // "Thryve", "Northlyne": like a long i.
                        Put('I', 1);
                    }
                    else
                    {
                        Put('i', 1);
                    }

                    break;
                case 'h':
                    // Sounded only before a vowel at the start or after a vowel ("Rahul"); silent in "Sarah", "Dhruv".
                    if ((IsVowel(next) || next == 'y') && (i == 0 || IsVowel(At(i - 1))))
                    {
                        Put('h', 0);
                    }

                    i++;
                    break;
                case 'c':
                    Put(next is 'e' or 'i' or 'y' ? 's' : 'k', 1);
                    break;
                case 'q':
                    Put('k', 1);
                    break;
                case 'x':
                    Put('k', 0);
                    Put('s', 1);
                    break;
                case 'g':
                    Put(next is 'e' or 'i' or 'y' ? 'J' : 'g', 1);
                    break;
                case 'j':
                    Put('J', 1);
                    break;
                default:
                    Put(ch, 1);
                    break;
            }
        }

        return result.ToString();
    }

    /// <summary>A weighted edit distance: vowels cost little, a wrong consonant a lot, a close consonant half.</summary>
    private static double Pair(Reading x, Reading y, double atLeast)
    {
        var (a, b) = (x.Symbols, y.Symbols);
        if (a.AsSpan().SequenceEqual(b))
        {
            return 1;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }

        var weight = Math.Max(x.Weight, y.Weight);
        // The first sound carries a name: a different start is never a respelling of the same name.
        // A lost "h" is a small slip ("Anna" for "Hannah").
        var first = Swaps[a[0]][b[0]];
        var start = first <= 0.55 ? 0 : (a[0] == H) != (b[0] == H) ? 0.1 : 0.25;
        double Likeness(double distance) => 1 - (distance / weight) - start;

        // The first sounds alone already cost this much.
        if (Likeness(Math.Min(first, Math.Min(Gaps[a[0]], Gaps[b[0]]))) < atLeast)
        {
            return 0;
        }

        var row = new double[b.Length + 1];
        for (var j = 1; j <= b.Length; j++)
        {
            row[j] = row[j - 1] + Gaps[b[j - 1]];
        }

        foreach (var symbol in a)
        {
            var lost = Gaps[symbol];
            var swaps = Swaps[symbol];
            var corner = row[0];
            row[0] += lost;
            var nearest = row[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var other = b[j - 1];
                var above = row[j];
                row[j] = Math.Min(above + lost, Math.Min(row[j - 1] + Gaps[other], corner + swaps[other]));
                nearest = Math.Min(nearest, row[j]);
                corner = above;
            }

            // The distance never gets smaller than the best of a row.
            if (Likeness(nearest) < atLeast)
            {
                return 0;
            }
        }

        return Math.Max(0, Likeness(row[b.Length]));
    }

    private static double Gap(char c) => c switch
    {
        '@' => 0.3,
        // Many voices drop it: "Zapia" for "Zapier".
        'r' => 0.6,
        // "Keo" for "Kehoe".
        'h' => 0.3,
        _ => VowelSymbols.Contains(c) ? 0.5 : c is 'w' or 'y' ? 0.6 : 1,
    };

    private static double Swap(char x, char y)
    {
        if (x == y)
        {
            return 0;
        }

        var vx = VowelSymbols.Contains(x);
        var vy = VowelSymbols.Contains(y);
        if (vx && vy)
        {
            // The same letter short against long ("a" and "A"), or two long sounds: a small slip.
            return x == '@' || y == '@' ? 0.1 : 0.25;
        }

        if (vx != vy)
        {
            return 1.2;
        }

        return Close.Any(set => set.Contains(x) && set.Contains(y)) ? 0.4 : 1;
    }
}
