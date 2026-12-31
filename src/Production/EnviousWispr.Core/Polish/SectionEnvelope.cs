using System.Globalization;
using System.Text.RegularExpressions;

namespace EnviousWispr.Core.Polish;

/// <summary>
/// Several stretches of a transcript sent to a cloud service in one request, each between its own tags. Ref: #836,
/// macOS SectionEnvelope.swift.
/// </summary>
/// <remarks>A REPLY THAT DOES NOT MAP ONE TO ONE IS REFUSED WHOLE: a part of one speaker's words under another's
/// name is worse than no clean-up.</remarks>
public static partial class SectionEnvelope
{
    public static string Wrap(IReadOnlyList<string> sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentOutOfRangeException.ThrowIfZero(sections.Count);
        return string.Join('\n', sections.Select((text, index) =>
        {
            // Something said that reads like one of the tags is marked, and unmarked on the way back.
            var safe = LiteralTag().Replace(text, "<$1\\$2s$3>");
            return string.Create(CultureInfo.InvariantCulture, $"<s{index + 1}>{safe}</s{index + 1}>");
        }));
    }

    /// <summary>What the clean-up instruction gains when its text holds sections.</summary>
    public static string Instruction(int count) => string.Create(
        CultureInfo.InvariantCulture,
        $"\n\nThe text contains {count} sections, each between <sK> and </sK> for K from 1 to {count}. Clean each section on its own. Return all sections, in the same order, with the same tags, and nothing outside the tags. Never merge, drop, reorder or add a section.");

    /// <summary>The sections of a reply, or null when it does not hold exactly the sections sent, in order.</summary>
    public static IReadOnlyList<string>? Unwrap(string reply, int expected)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var matches = Section().Matches(reply);
        if (expected < 1 || matches.Count != expected)
        {
            return null;
        }

        var bodies = new string[expected];
        var cursor = 0;
        for (var index = 0; index < expected; index++)
        {
            var match = matches[index];
            var body = match.Groups[2].Value;
            if (match.Groups[1].Value != (index + 1).ToString(CultureInfo.InvariantCulture) ||
                !string.IsNullOrWhiteSpace(reply[cursor..match.Index]) ||
                AnyTag().IsMatch(body))
            {
                return null;
            }

            bodies[index] = MarkedTag().Replace(body, match => $"<{match.Groups[1].Value}{match.Groups[2].Value[1..]}s{match.Groups[3].Value}>").Trim();
            cursor = match.Index + match.Length;
        }

        return string.IsNullOrWhiteSpace(reply[cursor..]) ? bodies : null;
    }

    [GeneratedRegex(@"<(/?)(\\*)s(\d+)>", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex LiteralTag();

    [GeneratedRegex(@"<(/?)(\\+)s(\d+)>", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex MarkedTag();

    [GeneratedRegex(@"</?s(\d+)>", RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"<s(\d+)>(.*?)</s\1>", RegexOptions.CultureInvariant | RegexOptions.Singleline, 1_000)]
    private static partial Regex Section();
}
