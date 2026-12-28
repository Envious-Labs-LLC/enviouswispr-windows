using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The words of a text, the file names in it, and the places where a file ending was said.</summary>
public sealed partial class ScreenFileNames
{
    private static readonly FrozenSet<string> Determiners = new[]
    {
        "a", "an", "the", "this", "that", "my", "your", "our", "his", "her", "their", "every", "each",
        "any", "some", "which", "what", "whose", "no", "all", "both",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Connectors = new[]
    {
        "in", "into", "inside", "on", "to", "from", "of", "for", "with", "without", "at", "by", "via",
        "about", "like", "than", "then", "because", "if", "when", "while", "where", "is", "are", "not",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> SaidMarks = new[] { "dash", "hyphen", "underscore", "dot" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, int> Units =
        ("zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen " +
         "seventeen eighteen nineteen")
        .Split(' ').Select((word, i) => (word, i)).ToFrozenDictionary(pair => pair.word, pair => pair.i, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, int> Tens =
        "twenty thirty forty fifty sixty seventy eighty ninety"
            .Split(' ').Select((word, i) => (word, value: (i + 2) * 10))
            .ToFrozenDictionary(pair => pair.word, pair => pair.value, StringComparer.Ordinal);

    /// <param name="Text">Without the marks around it. A dot in front stays: ".go".</param>
    /// <param name="Start">Where the word starts in the text.</param>
    /// <param name="End">Where it ends.</param>
    /// <param name="Parts">Its lower case parts.</param>
    private sealed record Word(string Text, int Start, int End, string[] Parts)
    {
        /// <summary>A mark follows: a spoken name does not run across it.</summary>
        public bool EndsPhrase { get; set; }

        public bool IsDeterminer => Determiners.Contains(Text.ToLowerInvariant());

        /// <summary>"In", "because": what the words before it describe is over.</summary>
        public bool StartsPlace => Connectors.Contains(Text.ToLowerInvariant());
    }

    private static bool IsWordCharacter(char c) => ScreenText.IsLetter(c) || char.IsNumber(c) || c == '_';

    private static List<Word> Words(string text)
    {
        var words = new List<Word>();
        var end = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var pieceStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var pieceEnd = i;
            if (words.Count > 0 && text.AsSpan(end, pieceStart - end).IndexOfAny('\n', '\r') >= 0)
            {
                words[^1].EndsPhrase = true;
            }

            end = pieceEnd;
            var start = pieceStart;
            while (start < pieceEnd && !IsWordCharacter(text[start]))
            {
                start++;
            }

            if (start == pieceEnd)
            {
                // A dash between two words.
                if (words.Count > 0)
                {
                    words[^1].EndsPhrase = true;
                }

                continue;
            }

            var last = pieceEnd - 1;
            while (!IsWordCharacter(text[last]))
            {
                last--;
            }

            if (start > pieceStart && text[start - 1] == '.')
            {
                start--;
            }

            var word = text[start..(last + 1)];
            words.Add(new Word(word, start, last + 1, Parts(word)) { EndsPhrase = last + 1 < pieceEnd });
        }

        return words;
    }

    /// <summary>Each file name of one line of the window.</summary>
    private static List<string> Names(string line)
    {
        var words = Words(line);
        var names = new List<string>();
        var phrase = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var isLast = i == words.Count - 1;
            if (word.Text.Contains('.'))
            {
                foreach (var run in RunsOfName(word.Text))
                {
                    var name = run.TrimStart([.. run.TakeWhile(c => !IsWordCharacter(c))]);
                    // An ending nobody knows counts only when the name stands alone, as in a list of files.
                    if (IsFile(name, orRare: words.Count == 1 && name == word.Text))
                    {
                        names.Add(name);
                    }
                }

                // A name with spaces is known only when nothing else stands around it.
                if ((isLast || word.EndsPhrase) && IsFile(word.Text))
                {
                    foreach (var first in new[] { isLast ? 0 : phrase, phrase }.Distinct())
                    {
                        if (first >= i || i - first >= 8)
                        {
                            continue;
                        }

                        var name = line[words[first].Start..word.End];
                        if (name.Count(c => c == '(') == name.Count(c => c == ')'))
                        {
                            names.Add(name);
                        }
                    }
                }
            }

            if (word.EndsPhrase)
            {
                phrase = i + 1;
            }
        }

        return names;
    }

    private static IEnumerable<string> RunsOfName(string text)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && (IsWordCharacter(text[i]) || "-.+@~#".Contains(text[i])))
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                yield return text[start..i];
                start = -1;
            }
        }
    }

    private static bool IsFile(string name, bool orRare = false)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            return false;
        }

        var ending = name[(dot + 1)..].ToLowerInvariant();
        return ScreenFileEndings.Known.Contains(ending) ||
            (orRare && ending.Length is >= 2 and <= 6 && ending.All(char.IsAsciiLetter) &&
             !ScreenFileEndings.Web.Contains(ending) && name.Any(c => c is '_' or '-' || char.IsNumber(c)));
    }

    private readonly record struct Reading(string Said, int Last);

    /// <param name="IsMarked">"dot swift" or ".swift". Else only the ending was said: "package json".</param>
    /// <param name="StemEnd">The first word that is not wholly part of the name before the ending.</param>
    /// <param name="StemTail">What the word at <paramref name="StemEnd"/> holds of the name: "Run" of "Run.png".</param>
    /// <param name="Readings">Each number of words that may be the ending.</param>
    private sealed record Ending(bool IsMarked, int StemEnd, string[] StemTail, List<Reading> Readings)
    {
        /// <summary>What was said before the ending, up to the nearest mark or <paramref name="free"/>, with the word of each part.</summary>
        public List<(string Text, int Word)> Stem(List<Word> words, int free)
        {
            var first = StemEnd;
            while (first > free && StemEnd - first < 9 && !words[first - 1].EndsPhrase)
            {
                first--;
            }

            var parts = new List<(string, int)>();
            for (var i = first; i < StemEnd; i++)
            {
                parts.AddRange(words[i].Parts.Select(part => (part, i)));
            }

            parts.AddRange(StemTail.Select(part => (part, StemEnd)));
            return Spoken(parts);
        }
    }

    private static List<Ending> Endings(List<Word> words)
    {
        // `begin` and up to `most` words from `i` on, each number of words as one reading.
        List<Reading> Readings(string begin, int i, int most)
        {
            var said = Parts(begin).ToList();
            var found = new List<Reading>();
            if (begin.Length > 0)
            {
                found.Add(new Reading(Joined(said), i - 1));
            }

            for (var next = i; next < Math.Max(i, Math.Min(words.Count, i + most)); next++)
            {
                if (words[next - 1].EndsPhrase)
                {
                    break;
                }

                said.AddRange(words[next].Parts);
                found.Add(new Reading(Joined(said), next));
            }

            return found;
        }

        var endings = new List<Ending>();
        for (var i = 0; i < words.Count; i++)
        {
            var text = words[i].Text;
            for (var dot = 0; dot < text.Length; dot++)
            {
                if (text[dot] != '.' || (i == 0 && dot == 0))
                {
                    continue;
                }

                var tail = text[(dot + 1)..];
                if (tail.Length > 0 && (ScreenText.IsLetter(tail[0]) || char.IsNumber(tail[0])))
                {
                    endings.Add(new Ending(true, i, Parts(text[..dot]), Readings(tail, i + 1, 2)));
                }
            }

            if (i == 0)
            {
                continue;
            }

            if (string.Equals(text, "dot", StringComparison.OrdinalIgnoreCase))
            {
                endings.Add(new Ending(true, i, [], Readings(string.Empty, i + 1, 5)));
            }
            else if (!words[i - 1].EndsPhrase)
            {
                endings.Add(new Ending(false, i, [], Readings(string.Empty, i, 4)));
            }
        }

        return endings;
    }

    /// <summary>Lower case parts: split at case changes, numbers and marks.</summary>
    private static string[] Parts(string text)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        void Close()
        {
            if (current.Length > 0)
            {
                parts.Add(current.ToString().ToLowerInvariant());
                current.Clear();
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var letter = text[i];
            if (!ScreenText.IsLetter(letter) && !char.IsNumber(letter))
            {
                Close();
                // "P&L" is said as `PnL`.
                if (letter == '&')
                {
                    parts.Add("n");
                }

                continue;
            }

            if (current.Length > 0)
            {
                var last = current[^1];
                var isLowerNext = i + 1 < text.Length && char.IsLower(text[i + 1]);
                if (char.IsNumber(last) != char.IsNumber(letter) ||
                    (char.IsUpper(letter) && (char.IsLower(last) || (char.IsUpper(last) && isLowerNext))))
                {
                    Close();
                }
            }

            current.Append(letter);
        }

        Close();
        return [.. parts];
    }

    private static string Joined(IEnumerable<string> parts) =>
        string.Concat(Spoken([.. parts.Select(part => (part, 0))]).Select(part => part.Text));

    /// <summary>
    /// The parts as somebody says them: numbers as digits, without the words that only name a mark.
    /// "episode oh four" and <c>episode-004</c> are the same, and so are "twenty twenty six" and <c>2026</c>.
    /// </summary>
    private static List<(string Text, int Word)> Spoken(List<(string Text, int Word)> parts)
    {
        var found = new List<(string, int)>();
        var digits = new System.Text.StringBuilder();
        var start = 0;
        void Close()
        {
            if (digits.Length == 0)
            {
                return;
            }

            var trimmed = digits.ToString().TrimStart('0');
            found.Add((trimmed.Length == 0 ? "0" : trimmed, start));
            digits.Clear();
        }

        var i = 0;
        while (i < parts.Count)
        {
            var (part, word) = parts[i];
            var next = i + 1 < parts.Count ? parts[i + 1].Text : string.Empty;
            i++;
            if (digits.Length == 0)
            {
                start = word;
            }

            if (part.Length > 0 && char.IsNumber(part[0]))
            {
                digits.Append(part);
            }
            else if (part == "oh" && (Units.ContainsKey(next) || (next.Length > 0 && char.IsNumber(next[0]))))
            {
                digits.Append('0');
            }
            else if (Tens.TryGetValue(part, out var ten))
            {
                var unit = Units.TryGetValue(next, out var value) && value is >= 1 and <= 9 ? value : (int?)null;
                digits.Append((ten + (unit ?? 0)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (unit is not null)
                {
                    i++;
                }
            }
            else if (Units.TryGetValue(part, out var single))
            {
                digits.Append(single.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (!SaidMarks.Contains(part))
            {
                Close();
                found.Add((part == "version" ? "v" : part, word));
            }
        }

        Close();
        return found;
    }
}
