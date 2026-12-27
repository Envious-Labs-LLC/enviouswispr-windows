using System.Globalization;
using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// The spoken codes and addresses that only the English route reads, ported from the macOS app
/// (`InverseTextNormalizer+SpokenCodes`). Every rule writes a whole form or nothing: a form with a part it cannot
/// read stays as said. The dotted numbers, dashed codes and dates it shares with the other languages sit with the
/// language-neutral rules. Ref: #772.
/// </summary>
public static partial class InverseTextNormalizer
{
    private const string HostLabel = "[a-z0-9](?:[a-z0-9-]*[a-z0-9])?";

    // The endings a lone site may carry. A country ending needs two parts before it ("acme dot co dot uk").
    private const string CommonTlds = "com|org|io|co|dev|me|net";

    private const string TimeUnits = "year|month|week|day|hour|minute|second";

    // After a spoken number these make it an amount or a pronoun, so the "dash" before it was a mark.
    private const string SpokenQuantityAfter =
        $@"^[^\S\r\n]+(?:of|or|more|times|percent|way|people|person|thing|others|dollars|(?:{TimeUnits})s?)\b";

    // A sentence starts with these, so no version follows them ("At one point twelve people left").
    private static readonly string[] NoVersionLeads =
    [
        "at", "to", "in", "on", "by", "for", "of", "and", "or", "but", "the", "a", "an", "from", "with", "about",
        "after", "before", "around", "until", "since", "so", "then", "when", "if", "we", "i", "it", "he", "she",
        "they", "you", "there", "that", "this", "my", "your", "his", "her", "its", "our", "their",
    ];

    // "Python three point twelve" is version 3.12; the decimal rule reads single digits after "point" only. Two
    // parts are a version only after a name or a version word, never in ordinary prose.
    private static string TwoPartVersions(string input)
    {
        var teens = Alternation(Units.Where(pair => pair.Value is >= 10 and <= 19).Select(pair => pair.Key));
        var ones = Alternation(Units.Where(pair => pair.Value is >= 1 and <= 9).Select(pair => pair.Key));
        var minor = $@"(?:\d{{1,2}}|(?:{Alternation(Tens.Keys)})(?:[^\S\r\n]+(?:{ones}))?|{teens})";
        var pattern =
            $@"(?<lead>\b(?:version|v|release|build|update|[A-Z][A-Za-z]*|[a-z]+[A-Z][A-Za-z]*))[^\S\r\n]+" +
            $@"(?<major>(?i:{DottedPart}))[^\S\r\n]+(?i:point)[^\S\r\n]+(?<minor>(?>(?i:{minor})))(?=[\s.,;:!?)\]”""']|$)" +
            // "one point twenty years ago" counts time.
            $@"(?![^\S\r\n]+(?i:{TimeUnits})(?i:s)?\b)";

        return Replace(input, pattern, match =>
        {
            var lead = match.Groups["lead"].Value;
            if (NoVersionLeads.Contains(lead, StringComparer.OrdinalIgnoreCase) ||
                NeutralIdentifierContinues(input, match, NeutralNumberDotWordAlt))
            {
                return match.Value;
            }

            var major = DottedPartDigits(match.Groups["major"].Value, allowWords: true);
            var spoken = match.Groups["minor"].Value;
            var written = spoken.All(char.IsAsciiDigit)
                ? spoken
                : WordsToInteger(SplitWords(spoken))?.ToString(CultureInfo.InvariantCulture);
            return major is null || written is null ? match.Value : $"{lead} {major}.{written}";
        }, ignoreCase: false);
    }

    // "twenty twenty six dash nine dash twenty six" is 2026-09-26.
    private static string SpokenDashedDates(string input)
    {
        var word = $"(?:{NumberWordNoAndAlternation})";
        const string dash = @"[^\S\r\n]+(?:dash|hyphen)[^\S\r\n]+";
        var pattern =
            $@"(?<![\w-])(?<y>\d{{4}}|{word}(?:[^\S\r\n]+{word}){{1,3}}){dash}(?<m>{DottedPart}){dash}(?<d>{DottedPart})(?![\w-])";

        return Replace(input, pattern, match =>
        {
            var spokenYear = match.Groups["y"].Value;
            var year = spokenYear.All(char.IsAsciiDigit)
                ? long.Parse(spokenYear, CultureInfo.InvariantCulture)
                : ParseYear(SplitWords(spokenYear));
            if (NeutralIdentifierContinues(input, match, NeutralDashWordAlt) ||
                year is not (>= 1000 and <= 2999) ||
                !int.TryParse(DottedPartDigits(match.Groups["m"].Value, allowWords: true), out var month) ||
                !int.TryParse(DottedPartDigits(match.Groups["d"].Value, allowWords: true), out var day) ||
                !IsCalendarDate((int)year.Value, month, day))
            {
                return match.Value;
            }

            return $"{year}-{month:00}-{day:00}";
        });
    }

    // "localhost colon three thousand" is localhost:3000. A port is never written with a comma.
    private static string LocalhostPorts(string input)
    {
        var word = $"(?:{NumberWordNoAndAlternation})";
        var pattern =
            $@"\b(?<host>localhost)[^\S\r\n]+colon[^\S\r\n]+(?<port>{word}(?:[^\S\r\n]+{word}|(?<=hundred|thousand)[^\S\r\n]+and[^\S\r\n]+{word})*|{DigitNumber}(?!,+\d))(?!\w)";

        return Replace(input, pattern, match =>
        {
            var raw = match.Groups["port"].Value.Replace(",", string.Empty, StringComparison.Ordinal);
            if (!raw.All(char.IsAsciiDigit))
            {
                var words = SplitWords(raw);
                raw = DigitString(words) ?? WordsToInteger(words)?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            }

            return int.TryParse(raw, out var port) && port is >= 1 and <= 65535
                ? $"{match.Groups["host"].Value}:{port}"
                : match.Value;
        });
    }

    // "https colon slash slash docs dot example dot com" is one address. The protocol is written only when the
    // whole host after it reads, so the address rules then see one link.
    private static string SpokenProtocolPrefix(string input)
    {
        const string slash = @"(?:forward\s+)?slash";
        var pattern = $@"\b(?<p>https?)\s+(?:colon\s+|:\s*){slash}\s+{slash}\s+(?={HostLabel})";

        return Replace(input, pattern, match =>
        {
            var end = match.Index + match.Length;
            var tail = input.Substring(end, Math.Min(256, input.Length - end));
            var host = Compiled($@"^{HostLabel}(?:(?:\.|[^\S\r\n]+dot[^\S\r\n]+){HostLabel})+", ignoreCase: true).Match(tail);
            if (!host.Success)
            {
                return match.Value;
            }

            // A path may follow; anything else the address rules cannot read means the address goes on.
            var rest = tail[host.Length..];
            rest = rest[Compiled(@"^(?:\s+slash\s+[a-z0-9-]+)*", ignoreCase: true).Match(rest).Length..];
            if (Compiled(
                @"^\s+(?:question\s+mark|equals|ampersand|hash|pound|percent|tilde|underscore|colon|dot|dash|hyphen|slash)\b",
                ignoreCase: true).IsMatch(rest))
            {
                return match.Value;
            }

            var labels = HostLabels(host.Value);
            var spoken = host.Value.Any(char.IsWhiteSpace);
            var endings = spoken ? EmailTldAlt : $"{CommonTlds}|ai|app|xyz";
            // "docs dot example.com": the host pass cannot finish a spoken host whose last dot is written.
            if ((spoken && !Compiled(@"\s+dot\s+[a-z0-9-]+$", ignoreCase: true).IsMatch(host.Value)) ||
                !Compiled($"^(?:{endings})$", ignoreCase: true).IsMatch(labels[^1]) ||
                (spoken && labels.Length == 2 &&
                    (!IsCommonTld(labels[^1]) || (labels[0].Length > 1 && IsProseSite(labels[0])))))
            {
                return match.Value;
            }

            return $"{match.Groups["p"].Value.ToLowerInvariant()}://";
        });
    }

    private static string[] HostLabels(string host) =>
        Compiled(@"\.|\s+dot\s+", ignoreCase: true).Split(host);

    private static bool IsCommonTld(string tld) => Compiled($"^(?:{CommonTlds})$", ignoreCase: true).IsMatch(tld);

    // "docs dot example dot com dot xyz": the address went on past an ending this file reads.
    private static bool SpokenAddressGoesOn(string input, Match match, int labels)
    {
        var end = match.Index + match.Length;
        var after = input.AsSpan(end, Math.Min(48, input.Length - end));
        if (!Compiled($@"^\s+(?:{NeutralAddressDotAltRaw})\s+[\p{{L}}\p{{N}}]", ignoreCase: true).IsMatch(after))
        {
            return false;
        }

        var lead = Math.Min(match.Index, 24);
        return labels > 1 || Compiled($@"(?:^|\s)(?:{NeutralAddressAtAlt})\s+$", ignoreCase: true)
            .IsMatch(input.AsSpan(match.Index - lead, lead));
    }

    // The engine's full stop is dropped only when the take is nothing but the address, so a sentence keeps it.
    private static string AddressStop(string input, Match match) =>
        !match.Groups["stop"].Success || Compiled(@"^\s*(?:https?://)?$", ignoreCase: true).IsMatch(input[..match.Index])
            ? string.Empty
            : ".";
}
