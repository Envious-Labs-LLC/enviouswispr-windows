using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Meetings;

/// <summary>
/// A summary model can name a meeting after its own user ("Call with" the user), because the user's name is the one
/// it was told. This holds for every model, so it does not rest on the prompt.
/// </summary>
public static class MeetingSelfTitle
{
    // The word before the name in each language's "Call with {0}". A model writing in a language the app has no
    // table for is left to the prompt.
    private static readonly Lazy<string[]> Connectors = new(() =>
        [.. LocCatalog.Translated.Select(LocCatalog.Load).Prepend(LocCatalog.English)
            .Select(catalog => Words(catalog.T("Call with {0}").Split("{0}")[0])[^1])]);

    /// <summary>
    /// The suggested title with the user taken off its end. Null when too little is left to name the meeting, so the
    /// meeting keeps the name it has.
    /// </summary>
    public static string? TitleToUse(string? title, string? userName, MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (title is null)
        {
            return null;
        }

        string?[] users = [userName, record.SpeakerNames?.GetValueOrDefault(MeetingSpeakerLabel.You)];
        string[][] others =
        [
            .. (record.SpeakerNames?.Where(pair => pair.Key != MeetingSpeakerLabel.You).Select(pair => pair.Value) ?? [])
                .Concat(record.CallParties?.Select(party => party.Name) ?? [])
                .Select(Words),
        ];

        bool IsUser(string text)
        {
            var said = Words(text);
            if (said.Length == 0 || others.Any(other => Same(said, other)))
            {
                return false;
            }

            // One word may be somebody else's first name.
            if (said.Length == 1 && others.Any(other => other.Length > 0 && Same(said, other[..1])))
            {
                return false;
            }

            return users.Select(Words).Any(user =>
                user.Length > 0 && (Same(said, user) || (said.Length == 1 && Same(said, user[..1]))));
        }

        if (IsUser(title))
        {
            return null;
        }

        var cut = Connectors.Value
            .Select(word => (At: title.LastIndexOf($" {word} ", StringComparison.OrdinalIgnoreCase), word.Length))
            .MaxBy(found => found.At);
        if (cut.At < 0 || !IsUser(title[(cut.At + cut.Length + 2)..]))
        {
            return title;
        }

        var rest = title[..cut.At].TrimEnd(' ', '-', ':', ',', '(');
        return Words(rest).Length >= 2 ? rest : null;
    }

    private static string[] Words(string? text) =>
        [.. (text ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim('.', ',', '!', '?', ':', ';', '"', '\'', '(', ')'))
            .Where(word => word.Length > 0)];

    private static bool Same(string[] left, string[] right) =>
        left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase);
}
