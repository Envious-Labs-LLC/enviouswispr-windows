using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The word lists and word shapes the name rules read.</summary>
internal sealed partial class ScreenNames
{
    private static readonly string[] Digits =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];

    private static readonly FrozenDictionary<char, string> Letters =
        "ay bee see dee ee ef jee aych eye jay kay el em en oh pee kew ar es tee you vee dubbleyou ex wye zee"
            .Split(' ').Select((name, i) => (Letter: (char)('a' + i), name))
            .ToFrozenDictionary(pair => pair.Letter, pair => pair.name);

    private static readonly FrozenDictionary<string, int> Units =
        ("zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen " +
         "seventeen eighteen nineteen")
            .Split(' ').Select((word, i) => (word, i)).ToFrozenDictionary(pair => pair.word, pair => pair.i, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, int> Tens =
        "twenty thirty forty fifty sixty seventy eighty ninety"
            .Split(' ').Select((word, i) => (word, value: (i + 2) * 10))
            .ToFrozenDictionary(pair => pair.word, pair => pair.value, StringComparer.Ordinal);

    private static readonly FrozenSet<string> Determiners = Set(
        "a an another any every each some no my your our their his her its this that these those which what whose " +
        "one two three four five six seven eight nine ten many few several more most both all only such");

    private static readonly FrozenSet<string> Contractions = Set(
        "it's that's he's she's there's what's let's it’s that’s he’s she’s there’s what’s let’s");

    private static readonly FrozenSet<string> Connectors = Set(
        "in into inside from of to on at by for with and or but because if when while so than then as about via " +
        "through after before until not that why how where");

    // Verbs that follow a subject, and small words that stand between the two.
    private static readonly FrozenSet<string> Verbs = Set(
        "is was are were isn't wasn't has had hasn't can can't cannot could should shouldn't will won't would does " +
        "doesn't did didn't must might may never always already still also just now sometimes gets got drops returns " +
        "return runs run running takes take fires fails fail crashes crash throws throw calls called breaks makes " +
        "keeps leaks blocks needs uses sets reads writes loads sends shows goes comes holds ignores skips handles " +
        "expects owns waits starts stops hides updates renders resets accept accepts contains stores saves creates " +
        "misses works lives belongs depends knows checks looks sits counts adds removes deletes rounds swallows " +
        "forgets triggers receives emits stays ends grows wraps parses opens closes duplicates times retries assumes " +
        "treats converts sorts filters flickers");

    private static readonly FrozenSet<string> ActionWords = Set(
        "get set load fetch make build create add remove delete update save send submit open close show hide start " +
        "stop run apply parse format normalize validate check find render handle reset refresh sync write read move " +
        "copy export import cancel compute calculate convert sort filter merge split clear play pause print track " +
        "schedule upload download generate retry resolve register select toggle enable disable resize draw count " +
        "join leave notify charge refund book assign archive restore encode decode hash sign verify give teach cut " +
        "bump center shrink drop raise lower increase rename call pass put keep skip wire expose swap extract inline " +
        "document test fix log mock request return wrap flush drain acquire release invalidate estimate publish");

    private static readonly FrozenSet<string> Adverbs = Set("now here there today again soon then too well");

    private static readonly FrozenSet<string> Particles = Set("up in out on off down over away back");

    private static readonly FrozenSet<string> Planets = Set("jupiter mercury venus mars saturn");

    // Words with a capital that are no names of people or products.
    private static readonly FrozenSet<string> Calendar = Set(
        "january february march april may june july august september october november december monday tuesday " +
        "wednesday thursday friday saturday sunday christmas easter english french german spanish god");

    // After these a well known name is a place or a thing.
    private static readonly FrozenSet<string> BeforePlaces = Set("in near at the a an this last next");

    private static readonly FrozenSet<string> Titles = Set(
        "mr mister mrs missus misses ms miss madam dr doctor prof professor sir");

    private static readonly FrozenSet<string> Greetings = Set("hi hey hello dear hiya thanks");

    private static FrozenSet<string> Set(string words) =>
        words.Split(' ').ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Any title, "sir" included, so that a receiver's first name is not one. Letters only, lower case.</summary>
    internal static bool IsAnyTitle(string word) => Titles.Contains(word);

    internal static bool IsDeterminer(string word) => Determiners.Contains(word);

    internal static bool IsActionWord(string word) => ActionWords.Contains(word);

    /// <summary>A title that stays as it was said. "Sir" is none: "Sir Dar" may be Serdar.</summary>
    internal static bool IsTitle(string word)
    {
        var lower = word.ToLowerInvariant();
        return lower != "sir" && Titles.Contains(lower);
    }

    // "drops", "gets", "returned": a form that follows a subject. Rough on purpose; only a hint.
    private static bool IsVerb(string word) =>
        Verbs.Contains(word) || (word.EndsWith('s') && ActionWords.Contains(word[..^1]));

    private static bool IsPossessive(ScreenText.Piece piece) => piece.Bare.Length != piece.Text.Length;

    // The words inside one word, in small letters: "QuickBooks" is "quick" and "books".
    private static List<string> Parts(string word)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < word.Length; i++)
        {
            var character = word[i];
            var isPart = ScreenText.IsLetter(character) || char.IsNumber(character);
            if (current.Length > 0)
            {
                var last = current[^1];
                var next = i + 1 < word.Length ? word[i + 1] : ' ';
                if (!isPart || char.IsNumber(last) != char.IsNumber(character) ||
                    (char.IsUpper(character) && (char.IsLower(last) || (char.IsUpper(last) && char.IsLower(next)))))
                {
                    parts.Add(current.ToString().ToLowerInvariant());
                    current.Clear();
                }
            }

            if (isPart)
            {
                current.Append(character);
            }
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString().ToLowerInvariant());
        }

        return parts;
    }

    // These parts as one word, with numbers as digits and without the words that only name a mark: "episode forty one"
    // and "episode-041" are the same.
    private static string SpokenKey(List<string> parts)
    {
        var key = new StringBuilder();
        var next = 0;

        bool IsNumber(int i) =>
            i >= 0 && i < parts.Count && (Units.ContainsKey(parts[i]) || Tens.ContainsKey(parts[i]) || char.IsNumber(parts[i][0]));

        // The "one" of "forty one", when the next part stands behind the ten.
        int UnitAfterTen()
        {
            if (next >= parts.Count || !Tens.ContainsKey(parts[next - 1]) ||
                !Units.TryGetValue(parts[next], out var unit) || unit is < 1 or > 9)
            {
                return 0;
            }

            next++;
            return unit;
        }

        while (next < parts.Count)
        {
            var part = parts[next];
            next++;
            if (part is "dash" or "hyphen" or "underscore" or "dot" ||
                (part == "point" && IsNumber(next - 2) && IsNumber(next)))
            {
                continue;
            }

            // "oh five".
            if (part == "oh" && IsNumber(next) && !Tens.ContainsKey(parts[next]))
            {
                continue;
            }

            int number;
            if (Units.TryGetValue(part, out var unit))
            {
                number = unit;
            }
            else if (Tens.TryGetValue(part, out var ten))
            {
                number = ten;
            }
            else if (part.Length < 10 && part.All(char.IsAsciiDigit))
            {
                number = int.Parse(part, CultureInfo.InvariantCulture);
            }
            else
            {
                key.Append(part);
                continue;
            }

            number += UnitAfterTen();
            if (next < parts.Count && parts[next] == "hundred" && number < 100)
            {
                number *= 100;
                next++;
            }

            // "twenty twenty six" is a year.
            if (number is 19 or 20 && next < parts.Count &&
                (Tens.TryGetValue(parts[next], out var rest) || Units.TryGetValue(parts[next], out rest)) && rest >= 10)
            {
                next++;
                number = (number * 100) + rest + UnitAfterTen();
            }

            key.Append(number.ToString(CultureInfo.InvariantCulture));
        }

        return key.ToString();
    }
}
