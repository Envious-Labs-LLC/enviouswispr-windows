using System.Text;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;

namespace EnviousWispr.ASR;

/// <summary>
/// When a Whisper read is read again, and when the second reading replaces the first. Asked for time marks,
/// this model can stop before the audio does, or write nothing over clear speech, and report success; the
/// same audio read with no time marks sometimes holds the words. Ref: #640.
/// </summary>
internal static class WhisperSecondRead
{
    /// <summary>A second read neither follows a first read slower than this nor runs longer than it.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    /// <summary>This much clear sound (ms) under no time mark means speech may have been passed by.</summary>
    private const int UnheardSoundMs = 4_000;

    private const int SamplesPerMillisecond = WhisperTranscribeEngine.RequiredSampleRate / 1000;

    public static bool PassedSpeechBy(float[] samples, IReadOnlyList<WhisperSegmentRow> segments)
    {
        var covered = 0;
        foreach (var segment in segments.OrderBy(segment => segment.Start))
        {
            // A time mark with no word on it (a sound note, a lone mark) accounts for no speech.
            if (!WhisperNonSpeechFilter.ContainsLetterOrDigit(WhisperNonSpeechFilter.Clean(segment.Text)))
            {
                continue;
            }

            if (IsUnheard(samples, covered, SampleAt(segment.Start, samples.Length)))
            {
                return true;
            }

            covered = Math.Max(covered, SampleAt(segment.End, samples.Length));
        }

        return IsUnheard(samples, covered, samples.Length);
    }

    /// <summary>
    /// Whether the second reading is kept: at least a tenth more letters and digits, and nothing said over
    /// again that the first reading did not also say, because a model stuck in a loop writes more too.
    /// </summary>
    public static bool IsFuller(string second, string first)
    {
        var more = second.Count(char.IsLetterOrDigit);
        var had = first.Count(char.IsLetterOrDigit);
        if (more <= had || more * 10L < had * 11L)
        {
            return false;
        }

        var before = SaidOverAgain(first);
        var now = SaidOverAgain(second);
        return now.Places <= before.Places && now.Words <= before.Words;
    }

    private static bool IsUnheard(float[] samples, int from, int to) =>
        to - from >= UnheardSoundMs * SamplesPerMillisecond &&
        AudioQuietCut.ClearSoundMs(samples.AsSpan(from, to - from), samples) >= UnheardSoundMs;

    private static int SampleAt(TimeSpan time, int length) =>
        (int)Math.Clamp(time.TotalMilliseconds * SamplesPerMillisecond, 0, length);

    // What comes again at once past ordinary speech (three or more words said twice, two words three times
    // over, one word four times): in how many places, and by how many words, so that neither a loop grown
    // longer nor a further loop passes.
    private static (int Places, int Words) SaidOverAgain(string text)
    {
        var words = Words(text);
        var places = 0;
        var again = 0;
        for (var length = 1; length <= words.Count / 2; length++)
        {
            var needed = length switch { 1 => 3, 2 => 4, _ => length };
            var same = 0;
            for (var index = length; index < words.Count; index++)
            {
                same = string.Equals(words[index], words[index - length], StringComparison.OrdinalIgnoreCase)
                    ? same + 1
                    : 0;
                if (same == needed)
                {
                    places++;
                }

                if (same >= needed)
                {
                    again++;
                }
            }
        }

        return (places, again);
    }

    // An apostrophe stays inside its word, or "I'm like, I'm like" would pass for three words said twice.
    // In a script written without spaces each character stands as a word.
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var character in text)
        {
            if (character is '\'' or '\u2019')
            {
                continue;
            }

            var alone = WhisperSegmentCleanup.IsUnsegmentedOrCjkCharacter(character);
            if (word.Length > 0 && (alone || !char.IsLetterOrDigit(character)))
            {
                words.Add(word.ToString());
                word.Clear();
            }

            if (!char.IsLetterOrDigit(character))
            {
                continue;
            }

            if (alone)
            {
                words.Add(character.ToString());
            }
            else
            {
                word.Append(character);
            }
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        return words;
    }
}
