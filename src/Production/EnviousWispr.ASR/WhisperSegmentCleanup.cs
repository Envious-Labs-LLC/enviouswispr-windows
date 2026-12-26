using System.Text;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;

namespace EnviousWispr.ASR;

/// <summary>Whisper's segments made into one text: markers and made-up sounds out, spacing by script.</summary>
internal static class WhisperSegmentCleanup
{
    internal const float HighNoSpeechProbabilityThreshold = 0.85f;

    internal readonly record struct WhisperSegmentPiece(string Text, float NoSpeechProbability);

    internal static string CleanAndJoinSegments(IEnumerable<WhisperSegmentPiece> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var text = new StringBuilder();
        var pendingTrailingWhitespace = false;
        foreach (var segment in segments)
        {
            var rawSegment = segment.Text ?? string.Empty;
            var hadLeadingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[0]);
            var cleaned = CleanSegment(rawSegment, segment.NoSpeechProbability);
            if (cleaned.Length == 0)
            {
                if (rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]))
                {
                    pendingTrailingWhitespace = true;
                }

                continue;
            }

            AppendCleanedSegment(text, cleaned, hadLeadingWhitespace || pendingTrailingWhitespace);
            pendingTrailingWhitespace = rawSegment.Length > 0 && char.IsWhiteSpace(rawSegment[^1]);
        }

        return WhisperNonSpeechFilter.Clean(text.ToString());
    }

    internal static string CleanSegment(string? segmentText, float noSpeechProbability)
    {
        var cleaned = WhisperNonSpeechFilter.Clean(segmentText);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        if (noSpeechProbability >= HighNoSpeechProbabilityThreshold &&
            !WhisperNonSpeechFilter.ContainsLetterOrDigit(cleaned))
        {
            return string.Empty;
        }

        return cleaned;
    }

    private static void AppendCleanedSegment(
        StringBuilder text,
        string cleanedSegment,
        bool preserveRawBoundarySpace = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(cleanedSegment))
        {
            return;
        }

        if (text.Length > 0 &&
            !char.IsWhiteSpace(text[^1]) &&
            !char.IsWhiteSpace(cleanedSegment[0]) &&
            !IsAttachedTrailingPunctuation(cleanedSegment[0]))
        {
            var previousUsesUnsegmented = IsUnsegmentedOrCjkCharacter(text[^1]);
            var nextUsesUnsegmented = IsUnsegmentedOrCjkCharacter(cleanedSegment[0]);
            if (preserveRawBoundarySpace || (!previousUsesUnsegmented && !nextUsesUnsegmented))
            {
                text.Append(' ');
            }
        }

        text.Append(cleanedSegment);
    }

    private static bool IsAttachedTrailingPunctuation(char ch) =>
        ch is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}' or '\u2019' or '\u201D' or
            '\u3001' or '\u3002' or '\uFF01' or '\uFF1F' or '\uFF0C' or '\uFF1B' or '\uFF1A' or
            '\uFF09' or '\u300D' or '\u300F' or '\u3011' or '\u300B';

    internal static bool IsUnsegmentedOrCjkCharacter(char ch) =>
        ch is (>= '\u3000' and <= '\u30FF') or
            (>= '\u3400' and <= '\u9FFF') or
            (>= '\uAC00' and <= '\uD7AF') or
            (>= '\u0E00' and <= '\u0E7F') or
            (>= '\u0E80' and <= '\u0EFF') or
            (>= '\u1000' and <= '\u109F') or
            (>= '\u1780' and <= '\u17FF') or
            (>= '\uFF00' and <= '\uFFEF');
}

internal static class CapturedAudioDurationExtensions
{
    public static TimeSpan Duration(this CapturedAudio audio) =>
        TimeSpan.FromSeconds(audio.Samples.Length / (double)audio.SampleRate);
}
