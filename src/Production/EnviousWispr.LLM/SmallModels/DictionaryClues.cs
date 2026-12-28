using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// The 29 numbers the dictionary model reads beside the words: how alike the heard words and the
/// dictionary word are spelled and sound, how common the words are, and how their pieces score. A port
/// of the macOS <c>DictionaryClues</c>, which copies the training scripts; a change needs a new model.
/// </summary>
internal static class DictionaryClues
{
    private static readonly Dictionary<int, Rune[]> Cyrillic = Merge(
        Table("абвгдеёзийклмнопрстуфхыэ", "abvgdeoziiklmnoprstufhie"),
        Table("жцчшщъьюяіїєґ", ["Z", "ts", "C", "S", "S", "", "", "iu", "ia", "i", "i", "e", "g"]));

    private static readonly Dictionary<int, Rune[]> Greek = Table("αβγδεζηθικλμνξοπρσςτυφχω", "avgdeziTiklmnxoprsstifho");

    private static readonly Dictionary<int, Rune[]> Folded = Table("ßłøæœđðþı", ["ss", "l", "o", "e", "e", "d", "d", "t", "i"]);

    private static readonly (Rune[] From, Rune[] To)[] Starts = Pairs(("kn", "n"), ("wr", "r"), ("ps", "s"), ("pt", "t"));

    private static readonly (Rune[] From, Rune[] To)[] Groups = Pairs(
        ("tsch", "C"), ("sch", "S"), ("tch", "C"), ("eau", "o"), ("ough", "o"), ("igh", "ai"),
        ("sh", "S"), ("ch", "C"), ("cz", "C"), ("sz", "S"), ("rz", "Z"), ("ph", "f"), ("th", "t"),
        ("gh", "g"), ("ck", "k"), ("cq", "k"), ("qu", "kv"), ("wh", "v"), ("dg", "j"), ("gn", "n"),
        ("nj", "n"), ("lj", "l"), ("oo", "u"), ("ou", "u"), ("ee", "i"), ("ea", "i"), ("ie", "i"),
        ("ei", "ai"), ("ey", "ai"), ("ay", "ai"), ("eu", "oi"), ("aw", "o"), ("au", "o"),
        ("ow", "o"));

    private static readonly (Rune[] From, Rune[] To)[] Singles = Pairs(("c", "k"), ("q", "k"), ("x", "ks"), ("w", "v"), ("y", "i"), ("h", ""));

    private static readonly Dictionary<int, Rune[]> Coarse = Table("bdgvzSZCjx", "ptkfssssss");

    private static readonly Rune Space = new(' ');

    /// <summary>Lower case letters and digits without accents. Cyrillic and Greek become Latin letters.</summary>
    public static Rune[] Plain(Rune[] text)
    {
        var composed = PythonText.Join(text).Normalize(NormalizationForm.FormC);
        var lower = PythonText.Lower(PythonText.Scalars(composed));
        for (var index = 0; index < lower.Length; index++)
        {
            if (lower[index].Value == 'й')
            {
                lower[index] = new Rune('и');
            }
        }

        var decomposed = PythonText.Join(lower).Normalize(NormalizationForm.FormKD);
        var output = new List<Rune>(decomposed.Length);
        foreach (var scalar in decomposed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(scalar);
            if (category is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.Format)
            {
                continue;
            }

            if (!PythonText.IsAlphanumeric(scalar))
            {
                output.Add(Space);
                continue;
            }

            if (Cyrillic.TryGetValue(scalar.Value, out var mapped) || Greek.TryGetValue(scalar.Value, out mapped)
                || Folded.TryGetValue(scalar.Value, out mapped))
            {
                output.AddRange(mapped);
            }
            else
            {
                output.Add(scalar);
            }
        }

        return [.. output];
    }

    public static Rune[] Sound(Rune[] text)
    {
        var output = new List<Rune>(text.Length);
        foreach (var part in PythonText.Words(Plain(text)))
        {
            var word = part;
            foreach (var (from, to) in Starts)
            {
                if (word.AsSpan().StartsWith(from))
                {
                    word = [.. to, .. word[2..]];
                }
            }

            foreach (var (from, to) in Groups)
            {
                word = Replacing(word, from, to);
            }

            // A soft c and a soft g, before e, i and y.
            for (var index = 0; index < word.Length - 1; index++)
            {
                if (word[index + 1].Value is not ('e' or 'i' or 'y'))
                {
                    continue;
                }

                if (word[index].Value == 'c')
                {
                    word[index] = new Rune('s');
                }
                else if (word[index].Value == 'g')
                {
                    word[index] = new Rune('j');
                }
            }

            foreach (var (from, to) in Singles)
            {
                word = Replacing(word, from, to);
            }

            if (word.Length > 3 && word[^1].Value == 'e')
            {
                word = word[..^1];
            }

            output.AddRange(WithoutDoubles(word));
        }

        return [.. output];
    }

    /// <summary>The consonants of the sound, with near ones made equal.</summary>
    public static Rune[] Bones(Rune[] text)
    {
        var near = new List<Rune>();
        foreach (var scalar in Sound(text))
        {
            var mapped = Coarse.TryGetValue(scalar.Value, out var found) ? found : [scalar];
            foreach (var candidate in mapped)
            {
                if (candidate.Value is not ('a' or 'e' or 'i' or 'o' or 'u'))
                {
                    near.Add(candidate);
                }
            }
        }

        return WithoutDoubles(near);
    }

    /// <summary>18 numbers from the letters and the sound. <paramref name="before"/> is the text in front of the heard words.</summary>
    public static double[] LetterClues(Rune[] before, Rune[] heard, Rune[] word)
    {
        var a = Plain(heard).Where(scalar => scalar != Space).ToArray();
        var b = Plain(word).Where(scalar => scalar != Space).ToArray();
        var soundA = Sound(heard);
        var soundB = Sound(word);
        var bonesA = Bones(heard);
        var bonesB = Bones(word);
        var pairsA = Bigrams(soundA);
        var pairsB = Bigrams(soundB);
        var shared = pairsA.Count(pairsB.Contains);
        var either = pairsA.Count + pairsB.Count - shared;
        var lastBefore = Array.FindLastIndex(before, scalar => !PythonText.IsSpace(scalar));
        static double Flag(bool value) => value ? 1 : 0;
        double[] clues =
        [
            PythonText.Ratio(soundA, soundB), Flag(bonesA.AsSpan().SequenceEqual(bonesB)), PythonText.Ratio(bonesA, bonesB),
            PythonText.Ratio(a, b),
            (double)shared / Math.Max(1, either),
            Flag(Head(a).SequenceEqual(Head(b))), Flag(Head(bonesA).SequenceEqual(Head(bonesB))),
            Math.Min(a.Length, 20) / 20.0, Math.Min(b.Length, 20) / 20.0,
            Math.Min(PythonText.Words(heard).Count, 4) / 4.0,
            Math.Min(PythonText.Words(word).Count, 4) / 4.0,
            Flag(a.AsSpan().SequenceEqual(b)), Flag(heard.Length > 0 && PythonText.IsUppercase(heard[0])),
            Flag(word.Length > 0 && PythonText.IsUppercase(word[0])),
            Flag(word.Skip(1).Any(PythonText.IsUppercase) || word.Any(PythonText.IsDigit)),
            Flag(lastBefore < 0 || before[lastBefore].Value is '.' or '!' or '?'),
            Flag(a.Length > 0 && b.Length > 0 && (a.AsSpan().StartsWith(b) || b.AsSpan().StartsWith(a))),
            Flag(Tail(a).SequenceEqual(Tail(b))),
        ];
        for (var index = 0; index < clues.Length; index++)
        {
            clues[index] = PythonText.Round(clues[index], 3);
        }

        return clues;
    }

    /// <summary>5 numbers from how common the words are.</summary>
    public static double[] WordClues(Rune[] heard, Rune[] word, WordTable table)
    {
        int[] Steps(Rune[] text)
        {
            // Python's \w+.
            var found = PythonText.Split(PythonText.Lower(text), scalar => !PythonText.IsAlphanumeric(scalar) && scalar.Value != '_')
                .Select(part => table.Steps(PythonText.Join(part)))
                .ToArray();
            return found.Length == 0 ? [0] : found;
        }

        var heardSteps = Steps(heard);
        var wordSteps = Steps(word);
        var lowest = heardSteps.Min();
        return
        [
            lowest / 16.0, heardSteps.Max() / 16.0, wordSteps.Min() / 16.0, wordSteps.Max() / 16.0,
            lowest >= 7 ? 1 : 0,
        ];
    }

    /// <summary>6 numbers from the word pieces of the two lower case texts.</summary>
    public static double[] PieceClues(IReadOnlyList<int> heard, IReadOnlyList<int> word, Func<int, double> score)
    {
        var clues = new List<double>(6);
        foreach (var ids in new[] { heard, word })
        {
            double[] found = ids.Count == 0 ? [-20] : [.. ids.Select(score)];
            clues.Add(Math.Max(found.Sum(), -60) / -60);
            clues.Add(Math.Max(found.Min(), -20) / -20);
            clues.Add(Math.Min(found.Length, 8) / 8.0);
        }

        return [.. clues.Select(value => PythonText.Round(value, 4))];
    }

    private static ReadOnlySpan<Rune> Head(Rune[] text) => text.AsSpan(0, Math.Min(1, text.Length));

    private static ReadOnlySpan<Rune> Tail(Rune[] text) => text.AsSpan(Math.Max(0, text.Length - 1));

    private static Rune[] WithoutDoubles(IReadOnlyList<Rune> text)
    {
        var output = new List<Rune>(text.Count);
        foreach (var scalar in text)
        {
            if (output.Count == 0 || output[^1] != scalar)
            {
                output.Add(scalar);
            }
        }

        return [.. output];
    }

    private static Rune[] Replacing(Rune[] text, Rune[] from, Rune[] to)
    {
        if (text.AsSpan().IndexOf(from) < 0)
        {
            return text;
        }

        var output = new List<Rune>(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            if (text.AsSpan(index).StartsWith(from))
            {
                output.AddRange(to);
                index += from.Length;
            }
            else
            {
                output.Add(text[index]);
                index++;
            }
        }

        return [.. output];
    }

    private static HashSet<(int, int)> Bigrams(Rune[] text)
    {
        var pairs = new HashSet<(int, int)>(text.Length + 1);
        var previous = (int)'#';
        foreach (var scalar in text)
        {
            pairs.Add((previous, scalar.Value));
            previous = scalar.Value;
        }

        pairs.Add((previous, '#'));
        return pairs;
    }

    private static Dictionary<int, Rune[]> Table(string from, IReadOnlyList<string> to)
    {
        var keys = PythonText.Scalars(from);
        if (keys.Length != to.Count)
        {
            throw new InvalidOperationException("A letter table must give one result for each letter.");
        }

        return keys.Zip(to).ToDictionary(pair => pair.First.Value, pair => PythonText.Scalars(pair.Second));
    }

    private static Dictionary<int, Rune[]> Table(string from, string to) =>
        Table(from, [.. to.EnumerateRunes().Select(rune => rune.ToString())]);

    private static Dictionary<int, Rune[]> Merge(Dictionary<int, Rune[]> first, Dictionary<int, Rune[]> second)
    {
        foreach (var (key, value) in second)
        {
            first[key] = value;
        }

        return first;
    }

    private static (Rune[] From, Rune[] To)[] Pairs(params (string From, string To)[] list) =>
        [.. list.Select(pair => (PythonText.Scalars(pair.From), PythonText.Scalars(pair.To)))];
}
