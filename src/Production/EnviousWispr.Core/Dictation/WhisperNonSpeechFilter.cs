using System.Text;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Dictation;

/// <summary>
/// Removes non-speech Whisper decoder markers (such as <c>[BLANK_AUDIO]</c>, <c>[MUSIC]</c>,
/// <c>(silence)</c>, angle-bracket special tokens, and music-note spans) while preserving normal
/// bracketed user text such as <c>[1]</c>, <c>[TODO]</c>, or <c>(see note)</c>. A result that is nothing
/// but <c>*notes*</c> such as <c>*sniff*</c> is empty; an asterisk inside a sentence stays (#552).
/// </summary>
public static partial class WhisperNonSpeechFilter
{
    // Above the length of any freeze of a busy PC seen so far; a short limit fails a take, not a pattern.
    private const int RegexTimeoutMilliseconds = 5_000;

    [GeneratedRegex(
        @"(?:\[\s*(?:BLANK[\s_-]*AUDIO|MUSIC(?:\s+PLAYING)?|SILENCE|NO[\s_-]*SPEECH|INAUDIBLE|APPLAUSE|LAUGHTER|LAUGHING|SOUND|(?:BACKGROUND[\s_-]*)?NOISE|COUGH(?:ING|S)?|BREATHING|SIGH(?:ING|S)?|TYPING|CLICKING|STATIC|BEEP(?:ING|S)?|BELL(?:S)?|FOOTSTEPS)\s*\]|\(\s*(?:BLANK[\s_-]*AUDIO|MUSIC(?:\s+PLAYING)?|SILENCE|NO[\s_-]*SPEECH|INAUDIBLE|APPLAUSE|LAUGHTER|LAUGHING|SOUND|(?:BACKGROUND[\s_-]*)?NOISE|COUGH(?:ING|S)?|BREATHING|SIGH(?:ING|S)?|TYPING|CLICKING|STATIC|BEEP(?:ING|S)?|BELL(?:S)?|FOOTSTEPS)\s*\)|<\|[^<>\r\n]{1,64}\|>|[\u266A\u266B\u266C][^\u266A\u266B\u266C\r\n]{0,120}[\u266A\u266B\u266C]|[\u266A\u266B\u266C]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex NonSpeechMarkerPattern();

    // A SOUND WRITTEN AS AN ACTION: *sniff*, *click click*. The words between the stars vary without end.
    [GeneratedRegex(@"\*[^*\r\n]{1,80}\*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex StarredNotePattern();

    [GeneratedRegex(@"[ \t\u00A0]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex HorizontalWhitespacePattern();

    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        try
        {
            return RemoveMarkers(text);
        }
        catch (RegexMatchTimeoutException)
        {
            // THE TAKE COMES FIRST. A marker left in the text is better than a speech process that
            // crashes over it. Ref: #568.
            return text.Trim();
        }
    }

    private static string RemoveMarkers(string text)
    {
        var matches = NonSpeechMarkerPattern().Matches(text);
        if (matches.Count == 0)
        {
            return EmptyIfOnlyNotes(text.Trim());
        }

        var removedAtLeadingEdge = IsOnlyWhitespaceBefore(text, matches[0].Index);
        var builder = new StringBuilder(text.Length);
        var cursor = 0;

        foreach (Match match in matches)
        {
            if (match.Index > cursor)
            {
                builder.Append(text, cursor, match.Index - cursor);
            }

            if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1]))
            {
                builder.Append(' ');
            }

            cursor = match.Index + match.Length;

            // Consume isolated separator punctuation directly attached to a removed marker
            // (for example, "[BLANK_AUDIO], Hello"). Never eat meaningful tokens like ".NET" or "- item".
            while (cursor < text.Length &&
                   (text[cursor] == ',' || text[cursor] == ';' || text[cursor] == ':') &&
                   IsFollowedByWhitespaceOrEnd(text, cursor + 1))
            {
                cursor++;
            }
        }

        if (cursor < text.Length)
        {
            builder.Append(text, cursor, text.Length - cursor);
        }

        var collapsed = HorizontalWhitespacePattern().Replace(builder.ToString(), " ").Trim();
        if (collapsed.Length == 0)
        {
            return string.Empty;
        }

        if (removedAtLeadingEdge)
        {
            collapsed = TrimLeadingStrayPunctuation(collapsed);
        }

        return ContainsLetterOrDigit(collapsed) ? EmptyIfOnlyNotes(collapsed) : string.Empty;
    }

    // Only when the notes are ALL there is: beside any other word, the text is left as it is.
    private static string EmptyIfOnlyNotes(string text) =>
        text.Contains('*', StringComparison.Ordinal) &&
        StarredNotePattern().IsMatch(text) &&
        !ContainsLetterOrDigit(StarredNotePattern().Replace(text, " "))
            ? string.Empty
            : text;

    public static bool ContainsLetterOrDigit(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOnlyWhitespaceBefore(string text, int index)
    {
        for (var i = 0; i < index; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsFollowedByWhitespaceOrEnd(string text, int index) =>
        index >= text.Length || char.IsWhiteSpace(text[index]);

    private static string TrimLeadingStrayPunctuation(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            if (char.IsWhiteSpace(text[start]))
            {
                start++;
                continue;
            }

            if (text[start] is ',' or ';' or ':' && IsFollowedByWhitespaceOrEnd(text, start + 1))
            {
                start++;
                continue;
            }

            break;
        }

        return start >= text.Length ? string.Empty : text[start..];
    }
}
