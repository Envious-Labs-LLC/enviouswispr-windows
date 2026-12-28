using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>
/// How alike two written words sound in English, roughly, for spellings that a speech engine guessed:
/// "kwibble ton" and <c>quibbleton</c>, "frozedates" and <c>frost-dates</c>. Port of macOS <c>ScreenFileSound</c>.
/// </summary>
internal static class ScreenFileSound
{
    private static readonly FrozenDictionary<string, string> Groups = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["tch"] = "S", ["sch"] = "S", ["sh"] = "S", ["ch"] = "S", ["ph"] = "f", ["ck"] = "k", ["wh"] = "w", ["wr"] = "r",
        ["kn"] = "n", ["gh"] = "", ["th"] = "t", ["dg"] = "j", ["qu"] = "kw", ["ee"] = "i", ["ea"] = "i", ["oo"] = "u",
        ["ou"] = "u", ["ow"] = "o",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly string[] Near = ["bp", "dt", "gk", "fv", "mn", "sS", "jS", "gj", "vw"];

    /// <summary>
    /// 1 for the same sounds, 0 for nothing in common. A number has no other spelling: it is equal or it is not.
    /// </summary>
    /// <param name="a">One written word.</param>
    /// <param name="b">The other.</param>
    /// <param name="anyStart">True for the letters of a file ending, which are said without a pause.</param>
    internal static double Likeness(string a, string b, bool anyStart = false)
    {
        var (first, second) = (Sounds(a), Sounds(b));
        if (first.Length == 0 || second.Length == 0 || (!anyStart && Change(Consonant(first), Consonant(second)) > 0.5))
        {
            return 0;
        }

        var row = new double[second.Length + 1];
        for (var j = 0; j < second.Length; j++)
        {
            row[j + 1] = row[j] + Missing(second[j]);
        }

        foreach (var x in first)
        {
            var next = new double[second.Length + 1];
            next[0] = row[0] + Missing(x);
            for (var j = 0; j < second.Length; j++)
            {
                next[j + 1] = Math.Min(row[j] + Change(x, second[j]), Math.Min(row[j + 1] + Missing(x), next[j] + Missing(second[j])));
            }

            row = next;
        }

        return Math.Max(0, 1 - (row[second.Length] / Math.Max(first.Length, second.Length)));
    }

    /// <summary>One sign for one sound: <c>S</c> is sh or ch, <c>k</c> is also a hard c and q.</summary>
    internal static string Sounds(string word)
    {
        var letters = ScreenText.Fold(word);
        var found = new System.Text.StringBuilder();
        var i = 0;
        while (i < letters.Length)
        {
            string? signs = null;
            var length = 0;
            for (var size = 3; size >= 2 && length == 0; size--)
            {
                if (i + size <= letters.Length && Groups.TryGetValue(letters.Substring(i, size), out var group))
                {
                    (signs, length) = (group, size);
                }
            }

            if (length == 0)
            {
                length = 1;
                signs = letters[i] switch
                {
                    'c' => i + 1 < letters.Length && "eiy".Contains(letters[i + 1]) ? "s" : "k",
                    'q' => "k",
                    'z' => "s",
                    'y' => "i",
                    'x' => i == 0 ? "s" : "ks",
                    var other => other.ToString(),
                };
            }

            // A letter that is written twice is one sound. A number is not.
            foreach (var sign in signs!)
            {
                if (found.Length == 0 || found[^1] != sign || char.IsNumber(sign))
                {
                    found.Append(sign);
                }
            }

            i += length;
        }

        if (found.Length > 2 && found[^1] == 'e')
        {
            found.Length--;
        }

        return found.ToString();
    }

    /// <summary>
    /// The first consonant when it is one of the first two sounds. A speech engine misses the end or the middle
    /// of a word, almost never this one.
    /// </summary>
    private static char Consonant(string sounds)
    {
        for (var i = 0; i < Math.Min(2, sounds.Length); i++)
        {
            if (!IsVowel(sounds[i]) && sounds[i] != 'h')
            {
                return sounds[i];
            }
        }

        return sounds[0];
    }

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static double Missing(char sound)
    {
        if (char.IsNumber(sound))
        {
            return 100;
        }

        // Many people do not say an r at the end of a syllable.
        return IsVowel(sound) || sound is 'h' or 'r' ? 0.5 : 1;
    }

    private static double Change(char a, char b)
    {
        if (a == b)
        {
            return 0;
        }

        if (char.IsNumber(a) || char.IsNumber(b))
        {
            return 100;
        }

        if (IsVowel(a) && IsVowel(b))
        {
            return 0.3;
        }

        return Near.Any(pair => pair.Contains(a) && pair.Contains(b)) ? 0.5 : 1;
    }
}
