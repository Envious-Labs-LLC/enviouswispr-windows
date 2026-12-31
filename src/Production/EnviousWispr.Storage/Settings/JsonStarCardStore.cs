using System.Globalization;
using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Storage.Settings;

/// <summary>
/// The star card's saved state, in its own file in the app's data folder. Its own file so that importing a
/// profile, a damaged settings file or an older version cannot make the card come again. Ref: #845.
/// </summary>
public sealed class JsonStarCardStore : IStarCardStore
{
    public const string FileName = "star-card.json";

    private const long MaximumBytes = 4096;
    private const string OutcomeName = "outcome";

    private readonly string _path;

    public JsonStarCardStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public StarCardRecord? Read()
    {
        // Anything that is there and cannot be understood counts as shown.
        var spent = new StarCardRecord(new StarCardProgress(IsCurrentUser: true), StarCardOutcome.Shown);
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists)
            {
                return Directory.Exists(_path) ? spent : null;
            }

            if (file.Length is <= 0 or > MaximumBytes ||
                JsonNode.Parse(File.ReadAllText(_path)) is not JsonObject saved)
            {
                return spent;
            }

            StarCardOutcome? outcome = saved[OutcomeName] is { } value ? OutcomeFrom(value) : null;
            var progress = new StarCardProgress(
                saved["isCurrentUser"]!.GetValue<bool>(),
                saved["dictations"]!.GetValue<int>(),
                saved["words"]!.GetValue<long>(),
                saved["days"]!.GetValue<int>(),
                saved["lastCompletedAt"] is { } last
                    ? DateTimeOffset.Parse(
                        last.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    : null);
            return new StarCardRecord(progress, outcome);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          SecurityException or JsonException or FormatException or
                                          InvalidOperationException or NullReferenceException or
                                          OverflowException or ArgumentException)
        {
            return spent;
        }
    }

    public bool Write(StarCardRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var progress = record.Progress;
        var saved = new JsonObject
        {
            [OutcomeName] = record.Outcome is { } outcome ? NameOf(outcome) : null,
            ["isCurrentUser"] = progress.IsCurrentUser,
            ["dictations"] = progress.Dictations,
            ["words"] = progress.Words,
            ["days"] = progress.Days,
            ["lastCompletedAt"] = progress.LastCompletedAt?.ToString("O", CultureInfo.InvariantCulture),
        };

        try
        {
            // A lost count costs nothing, so only the showing and its answer are forced to the disk.
            return AtomicFileWriter.WriteText(_path, saved.ToJsonString(), flushToDisk: record.Outcome is not null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          SecurityException)
        {
            return false;
        }
    }

    private static StarCardOutcome OutcomeFrom(JsonNode value) =>
        value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() switch
            {
                "star" => StarCardOutcome.Star,
                "no_thanks" => StarCardOutcome.NoThanks,
                _ => StarCardOutcome.Shown,
            }
            : StarCardOutcome.Shown;

    private static string NameOf(StarCardOutcome outcome) => outcome switch
    {
        StarCardOutcome.Star => "star",
        StarCardOutcome.NoThanks => "no_thanks",
        _ => "shown",
    };
}
