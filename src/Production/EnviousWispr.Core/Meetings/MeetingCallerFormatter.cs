using System.Text;

namespace EnviousWispr.Core.Meetings;

/// <summary>
/// Pure normalization and formatting helpers for Google Voice caller identities,
/// non-custom auto-titles, AI summary prompts, and History search tokens.
/// </summary>
public static class MeetingCallerFormatter
{
    public const string DefaultSource = "google_voice";
    public const string DefaultCallWithPrefix = "Call with ";
    public const string DefaultGoogleVoiceTitle = "Google Voice call";
    public const int MaxAutoTitleLength = 120;
    public const int MaxSummaryNames = 5;
    public const int MaxSummaryNameLength = 80;
    public const int MaxSearchKeywordsLength = 2048;

    private static readonly char[] IgnoredFormattingChars =
    [
        '\u200B', '\u200C', '\u200D', '\uFEFF',
        '\u200E', '\u200F',
        '\u202A', '\u202B', '\u202C', '\u202D', '\u202E',
        '\u2066', '\u2067', '\u2068', '\u2069',
    ];

    public static string? CleanLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var builder = new StringBuilder(raw.Length);
        var pendingSpace = false;

        foreach (var ch in raw)
        {
            if (Array.IndexOf(IgnoredFormattingChars, ch) >= 0)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (char.IsControl(ch))
            {
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    public static string ExtractDigits(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsAsciiDigit(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public static bool LooksLikePhoneNumber(string? value)
    {
        var cleaned = CleanLabel(value);
        if (cleaned is null)
        {
            return false;
        }

        var digitCount = 0;
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (char.IsAsciiDigit(ch))
            {
                digitCount++;
                continue;
            }

            var isAllowedPunctuation = ch is ' ' or '+' or '(' or ')' or '-' or '.';
            if (!isAllowedPunctuation)
            {
                return false;
            }

            if (ch == '+' && i != 0)
            {
                return false;
            }
        }

        return digitCount is >= 7 and <= 15;
    }

    public static MeetingCallParty? NormalizeParty(
        string? primaryLabel,
        string? secondaryLabel = null,
        string source = DefaultSource)
    {
        var primary = CleanLabel(primaryLabel);
        var secondary = CleanLabel(secondaryLabel);
        if (primary is null && secondary is null)
        {
            return null;
        }

        string? name = null;
        string? number = null;

        if (primary is not null)
        {
            if (LooksLikePhoneNumber(primary))
            {
                number = primary;
                if (secondary is not null && !LooksLikePhoneNumber(secondary))
                {
                    name = secondary;
                }
            }
            else
            {
                name = primary;
                if (secondary is not null && LooksLikePhoneNumber(secondary))
                {
                    number = secondary;
                }
            }
        }
        else if (secondary is not null)
        {
            if (LooksLikePhoneNumber(secondary))
            {
                number = secondary;
            }
            else
            {
                name = secondary;
            }
        }

        if (name is not null && number is not null && string.Equals(name, number, StringComparison.OrdinalIgnoreCase))
        {
            number = null;
        }

        if (name is null && number is null)
        {
            return null;
        }

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? DefaultSource : source.Trim();
        return new MeetingCallParty(name, number, normalizedSource);
    }

    public static IReadOnlyList<MeetingCallParty> NormalizeParties(IEnumerable<MeetingCallParty>? parties)
    {
        if (parties is null)
        {
            return Array.Empty<MeetingCallParty>();
        }

        var normalized = new List<MeetingCallParty>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var party in parties)
        {
            if (party is null)
            {
                continue;
            }

            var cleanParty = NormalizeParty(party.Name, party.Number, party.Source);
            if (cleanParty is null)
            {
                continue;
            }

            var key = $"{cleanParty.Source}|{cleanParty.Name ?? string.Empty}|{ExtractDigits(cleanParty.Number)}|{cleanParty.Number ?? string.Empty}";
            if (seen.Add(key))
            {
                normalized.Add(cleanParty);
            }
        }

        return normalized.ToArray();
    }

    public static IReadOnlyList<MeetingCallParty> MergeParties(
        IReadOnlyList<MeetingCallParty>? existing,
        IReadOnlyList<MeetingCallParty>? incoming)
    {
        var cleanIncoming = NormalizeParties(incoming);
        var cleanExisting = NormalizeParties(existing);

        if (cleanIncoming.Count == 0)
        {
            return cleanExisting;
        }

        if (cleanIncoming.Count == 1 && cleanExisting.Count == 1)
        {
            var prev = cleanExisting[0];
            var next = cleanIncoming[0];
            if (AreSamePartyIdentity(prev, next))
            {
                return
                [
                    new MeetingCallParty(
                        next.Name ?? prev.Name,
                        next.Number ?? prev.Number,
                        next.Source),
                ];
            }
        }

        return cleanIncoming;
    }

    public static bool AreEquivalent(
        IReadOnlyList<MeetingCallParty>? left,
        IReadOnlyList<MeetingCallParty>? right)
    {
        var cleanLeft = NormalizeParties(left);
        var cleanRight = NormalizeParties(right);
        if (cleanLeft.Count != cleanRight.Count)
        {
            return false;
        }

        for (var i = 0; i < cleanLeft.Count; i++)
        {
            if (!string.Equals(cleanLeft[i].Name, cleanRight[i].Name, StringComparison.Ordinal) ||
                !string.Equals(cleanLeft[i].Number, cleanRight[i].Number, StringComparison.Ordinal) ||
                !string.Equals(cleanLeft[i].Source, cleanRight[i].Source, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static string? FormatAutoTitle(
        IReadOnlyList<MeetingCallParty>? parties,
        bool isMergedCall = false)
    {
        if (isMergedCall || parties is null)
        {
            return null;
        }

        var cleanParties = NormalizeParties(parties);
        if (cleanParties.Count != 1)
        {
            return null;
        }

        var party = cleanParties[0];
        var label = party.Name ?? party.Number;
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var full = DefaultCallWithPrefix + label;
        return full.Length <= MaxAutoTitleLength
            ? full
            : full[..MaxAutoTitleLength].TrimEnd();
    }

    public static bool IsDefaultCallDetectorTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        return string.Equals(trimmed, "Untitled meeting", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, DefaultGoogleVoiceTitle, StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanApplyAutoCallerTitle(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (record.HasCustomTitle)
        {
            return false;
        }

        return IsDefaultCallDetectorTitle(record.Title) || IsAutoPartyTitle(record);
    }

    public static string? ResolveAutoTitleForCallerUpdate(
        MeetingRecord record,
        IReadOnlyList<MeetingCallParty> mergedParties,
        bool isMergedCall,
        string fallbackMultiPartyTitle = DefaultGoogleVoiceTitle)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(mergedParties);

        if (!CanApplyAutoCallerTitle(record))
        {
            return record.Title;
        }

        if (isMergedCall || mergedParties.Count > 1)
        {
            return IsAutoPartyTitle(record)
                ? fallbackMultiPartyTitle
                : record.Title;
        }

        if (mergedParties.Count == 1)
        {
            return FormatAutoTitle(mergedParties, isMergedCall: false) ?? record.Title;
        }

        return record.Title;
    }

    /// <summary>True when the title is the one the app made from the people on the call.</summary>
    public static bool IsAutoPartyTitle(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.HasCustomTitle || string.IsNullOrWhiteSpace(record.Title))
        {
            return false;
        }

        var previousAutoTitle = FormatAutoTitle(record.CallParties);
        return previousAutoTitle is not null &&
               string.Equals(record.Title.Trim(), previousAutoTitle, StringComparison.Ordinal);
    }

    public static string? FormatSummaryCallWithLine(IReadOnlyList<MeetingCallParty>? parties)
    {
        var cleanParties = NormalizeParties(parties);
        if (cleanParties.Count == 0)
        {
            return null;
        }

        var names = new List<string>(Math.Min(cleanParties.Count, MaxSummaryNames));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var party in cleanParties)
        {
            var cleanName = CleanLabel(party.Name);
            if (cleanName is null || LooksLikePhoneNumber(cleanName))
            {
                continue;
            }

            if (cleanName.Length > MaxSummaryNameLength)
            {
                cleanName = cleanName[..MaxSummaryNameLength].TrimEnd();
            }

            if (cleanName.Length == 0 || !seen.Add(cleanName))
            {
                continue;
            }

            names.Add(cleanName);
            if (names.Count >= MaxSummaryNames)
            {
                break;
            }
        }

        return names.Count == 0
            ? null
            : "Call with: " + string.Join(", ", names);
    }

    public static string? BuildHistorySearchKeywords(IReadOnlyList<MeetingCallParty>? parties)
    {
        var cleanParties = NormalizeParties(parties);
        if (cleanParties.Count == 0)
        {
            return null;
        }

        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void TryAdd(List<string> list, HashSet<string> dedupe, string? token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            var trimmed = token.Trim();
            if (dedupe.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        foreach (var party in cleanParties)
        {
            TryAdd(tokens, seen, party.Name);
            TryAdd(tokens, seen, party.Number);

            var digits = ExtractDigits(party.Number);
            if (!string.IsNullOrEmpty(digits))
            {
                TryAdd(tokens, seen, digits);
                if (digits.Length == 11 && digits[0] == '1')
                {
                    TryAdd(tokens, seen, digits[1..]);
                }
            }
        }

        if (tokens.Count == 0)
        {
            return null;
        }

        var combined = string.Join(" | ", tokens);
        return combined.Length <= MaxSearchKeywordsLength
            ? combined
            : combined[..MaxSearchKeywordsLength].TrimEnd();
    }

    private static bool AreSamePartyIdentity(MeetingCallParty prev, MeetingCallParty next)
    {
        if (prev.Name is not null && next.Name is not null)
        {
            return string.Equals(prev.Name, next.Name, StringComparison.OrdinalIgnoreCase);
        }

        var prevDigits = ExtractDigits(prev.Number);
        var nextDigits = ExtractDigits(next.Number);
        if (!string.IsNullOrEmpty(prevDigits) && !string.IsNullOrEmpty(nextDigits))
        {
            return string.Equals(prevDigits, nextDigits, StringComparison.Ordinal) ||
                   (prevDigits.Length >= 10 && nextDigits.Length >= 10 &&
                    string.Equals(prevDigits[^10..], nextDigits[^10..], StringComparison.Ordinal));
        }

        return false;
    }
}
