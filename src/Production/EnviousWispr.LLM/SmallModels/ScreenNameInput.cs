using System.Text;
using EnviousWispr.Core.Learning;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>How alike two words sound, and their sounds in signs, as the name step compares them.</summary>
public readonly record struct ScreenNameSignal(double Likeness, string Heard, string Shown, bool SameConsonants);

/// <summary>
/// One question as a small model reads it:
/// <c>[start] left &lt;&lt; heard &gt;&gt; right [sep] shown [sep] tail</c>. The models learned on questions written
/// exactly this way, so a change here changes their answers. A port of the macOS <c>SmallModelInput</c>.
/// </summary>
/// <param name="Ids">The pieces, without padding. Never more than the model's length.</param>
/// <param name="Place">Where the heard words are in <paramref name="Ids"/>.</param>
/// <param name="Name">Where the shown words are in <paramref name="Ids"/>.</param>
/// <param name="Numbers">The model's facts about the question.</param>
internal sealed record SmallModelInput(int[] Ids, Range Place, Range Name, double[] Numbers)
{
    /// <returns><c>null</c> when the question does not fit, also without the rest of its sentence.</returns>
    public static SmallModelInput? Create(
        IReadOnlyList<int> left,
        IReadOnlyList<int> heard,
        IReadOnlyList<int> right,
        IReadOnlyList<int> shown,
        IReadOnlyList<int> tail,
        double[] numbers,
        int length,
        int start,
        int separator,
        IReadOnlyList<int> opening,
        IReadOnlyList<int> closing)
    {
        // A long sentence loses its outer ends. Both sides get half of the room, and a short side leaves its rest
        // to the other one.
        var room = length - (3 + opening.Count + heard.Count + closing.Count + shown.Count + tail.Count);
        if (room < 0)
        {
            return null;
        }

        var (leftStart, leftCount, rightCount) = (0, left.Count, right.Count);
        if (left.Count + right.Count > room)
        {
            leftCount = Math.Min(left.Count, Math.Max(room / 2, room - right.Count));
            leftStart = left.Count - leftCount;
            rightCount = Math.Min(right.Count, room - leftCount);
        }

        var ids = new List<int>(length) { start };
        ids.AddRange(left.Skip(leftStart).Take(leftCount));
        ids.AddRange(opening);
        var place = ids.Count..(ids.Count + heard.Count);
        ids.AddRange(heard);
        ids.AddRange(closing);
        ids.AddRange(right.Take(rightCount));
        ids.Add(separator);
        var name = ids.Count..(ids.Count + shown.Count);
        ids.AddRange(shown);
        ids.Add(separator);
        ids.AddRange(tail);
        return new SmallModelInput([.. ids], place, name, numbers);
    }
}

/// <summary>
/// One question as the small name model reads it. The tail is <c>heard sounds [sep] name sounds [sep]</c>. A port of
/// the macOS <c>ScreenNameCheckInput</c>.
/// </summary>
internal static class ScreenNameInput
{
    public const int Length = 96;

    public const int NumberCount = 8;

    public static SmallModelInput? Create(
        LearnedWordCheckQuestion question, ScreenNameSignal sound, Func<string, List<int>> encode, int start, int separator)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(encode);
        var heard = question.OriginalSpan;
        List<int> tail = [.. encode(Spaced(sound.Heard)), separator, .. encode(Spaced(sound.Shown)), separator];
        return SmallModelInput.Create(
            encode(question.Sentence[question.ContextStart..question.RangeStart]),
            encode(heard),
            encode(question.Sentence[(question.RangeStart + question.RangeLength)..(question.ContextStart + question.ContextLength)]),
            encode(question.Word),
            tail,
            Numbers(heard, question.Word, sound.Likeness, sound.SameConsonants),
            Length,
            start,
            separator,
            encode(" <<"),
            encode(">> "));
    }

    /// <summary>
    /// Sound likeness, same consonants, letter likeness, same first letter, both lengths (at most 20, divided by 20),
    /// the heard words hold a space, they start with a capital.
    /// </summary>
    public static double[] Numbers(string heard, string shown, double likeness, bool sameConsonants)
    {
        ArgumentNullException.ThrowIfNull(heard);
        ArgumentNullException.ThrowIfNull(shown);
        var a = Letters(heard);
        var b = Letters(shown);
        var first = heard.EnumerateRunes().FirstOrDefault();
        return
        [
            likeness,
            sameConsonants ? 1 : 0,
            Math.Round(PythonText.Ratio(a, b) * 1000, MidpointRounding.ToEven) / 1000,
            a.Length == 0 || b.Length == 0 ? (a.Length == b.Length ? 1 : 0) : (a[0] == b[0] ? 1 : 0),
            Math.Min(a.Length, 20) / 20.0,
            Math.Min(b.Length, 20) / 20.0,
            heard.Contains(' ', StringComparison.Ordinal) ? 1 : 0,
            heard.Length > 0 && PythonText.IsUppercase(first) ? 1 : 0,
        ];
    }

    // One sign after another, with spaces between.
    private static string Spaced(string signs) => string.Join(' ', signs.EnumerateRunes().Select(rune => rune.ToString()));

    // The lower case letters and digits, as Python's isalnum sees them.
    private static Rune[] Letters(string text) =>
        [.. PythonText.Lower(PythonText.Scalars(text)).Where(PythonText.IsAlphanumeric)];
}
