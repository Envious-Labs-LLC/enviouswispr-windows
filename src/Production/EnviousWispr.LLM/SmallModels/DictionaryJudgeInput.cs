using System.Text;

namespace EnviousWispr.LLM.SmallModels;

/// <summary>
/// One question as the dictionary model reads it: <c>&lt;s&gt; left &lt;&lt; heard &gt;&gt; right
/// &lt;/s&gt; word &lt;/s&gt; h_e_a_r_d &lt;/s&gt; w_o_r_d &lt;/s&gt;</c>, and 29 numbers beside it. A port
/// of the macOS <c>DictionaryJudgeInput</c>, written in Unicode scalars; the model learned on questions
/// written exactly this way, so a change here needs a new model.
/// </summary>
internal sealed class DictionaryJudgeInput
{
    public const int Length = 96;

    /// <summary>Letter and sound clues, word table clues, word piece clues.</summary>
    public const int NumberCount = 18 + 5 + 6;

    public const int Padding = 1;

    /// <summary>Scalars of context read on each side, and pieces kept of each of the two words.</summary>
    private const int Context = 600;

    private const int WordPieces = 24;

    // The marks around the heard words, " <<" and ">> ", as the reference tokenizer gives them.
    private static readonly int[] Opening = [4194, 13081];
    private static readonly int[] Closing = [969, 2656, 6];

    private DictionaryJudgeInput(int[] ids, Range place, Range name, double[] numbers)
    {
        Ids = ids;
        Place = place;
        Name = name;
        Numbers = numbers;
    }

    /// <summary>The pieces, without padding. Never more than <see cref="Length"/>.</summary>
    public int[] Ids { get; }

    /// <summary>Where the heard words are in <see cref="Ids"/>.</summary>
    public Range Place { get; }

    /// <summary>Where the dictionary word is in <see cref="Ids"/>.</summary>
    public Range Name { get; }

    public double[] Numbers { get; }

    /// <summary>
    /// Builds the question from the text before the heard words, the heard words and the text after them
    /// (only the context that may be read), and the dictionary word.
    /// </summary>
    public static DictionaryJudgeInput Create(
        string before,
        string heard,
        string after,
        string word,
        UnigramTokenizer tokenizer,
        WordTable words)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
        ArgumentNullException.ThrowIfNull(words);
        var beforeScalars = PythonText.Scalars(before);
        var afterScalars = PythonText.Scalars(after);
        var heardScalars = PythonText.Scalars(heard);
        var wordScalars = PythonText.Scalars(word);
        var end = tokenizer.EndId;

        List<int> Pieces(IReadOnlyList<Rune> text) => tokenizer.EncodePieces(PythonText.Join(text));

        // "h e a r d", with "_" for a space.
        List<int> Spelled(Rune[] text)
        {
            var spelled = new List<Rune>(WordPieces * 2);
            foreach (var scalar in text.Take(WordPieces))
            {
                if (spelled.Count > 0)
                {
                    spelled.Add(new Rune(' '));
                }

                spelled.Add(scalar.Value == ' ' ? new Rune('_') : scalar);
            }

            return Pieces(spelled);
        }

        var leftEnd = Array.FindLastIndex(beforeScalars, scalar => !PythonText.IsSpace(scalar)) + 1;
        var rightStart = Array.FindIndex(afterScalars, scalar => !PythonText.IsSpace(scalar));
        var leftText = beforeScalars.AsSpan(0, leftEnd);
        var rightText = afterScalars.AsSpan(rightStart < 0 ? afterScalars.Length : rightStart);

        var left = Pieces(leftText[Math.Max(0, leftText.Length - Context)..].ToArray());
        var right = Pieces(rightText[..Math.Min(Context, rightText.Length)].ToArray());
        var heardPieces = Pieces(heardScalars).Take(WordPieces).ToList();
        var shown = Pieces(wordScalars).Take(WordPieces).ToList();
        List<int> letters = [.. Spelled(heardScalars), end, .. Spelled(wordScalars), end];

        var room = Length - 3 - Opening.Length - Closing.Length - heardPieces.Count - shown.Count - letters.Count;
        if (room < 0)
        {
            letters = letters.Take(Math.Max(0, letters.Count + room)).ToList();
            room = 0;
        }

        // A long sentence loses its outer ends. Both sides get half of the room, and a short side
        // leaves its rest to the other one.
        if (left.Count + right.Count > room)
        {
            var kept = Math.Min(left.Count, Math.Max(room / 2, room - right.Count));
            left = left.GetRange(left.Count - kept, kept);
            right = right.GetRange(0, Math.Min(right.Count, room - kept));
        }

        List<int> ids = [tokenizer.BeginId, .. left, .. Opening];
        var place = ids.Count..(ids.Count + heardPieces.Count);
        ids.AddRange(heardPieces);
        ids.AddRange(Closing);
        ids.AddRange(right);
        ids.Add(end);
        var name = ids.Count..(ids.Count + shown.Count);
        ids.AddRange(shown);
        ids.Add(end);
        ids.AddRange(letters);

        double[] numbers =
        [
            .. DictionaryClues.LetterClues(beforeScalars, heardScalars, wordScalars),
            .. DictionaryClues.WordClues(heardScalars, wordScalars, words),
            .. DictionaryClues.PieceClues(
                Pieces(PythonText.Lower(heardScalars)), Pieces(PythonText.Lower(wordScalars)), tokenizer.Score),
        ];
        return new DictionaryJudgeInput([.. ids.Take(Length)], place, name, numbers);
    }
}
