using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>A write that was begun outside and has no known answer. Saved before the write.</summary>
/// <param name="Absent">The vault was read and the note is not in it, so this id can be used again.</param>
/// <param name="Title">The title the note was sent under, where an app has to find or compare it.</param>
/// <param name="ShownFolder">The name to show for <paramref name="Folder"/>, where that is not a name.</param>
/// <param name="ShownHome">The name to show for <paramref name="VaultPath"/>, such as a workspace's.</param>
internal sealed record PendingNote(
    Guid NoteId,
    string VaultPath,
    string Folder,
    string FileHash,
    string SourceHash,
    NoteParts Parts,
    bool Absent = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShownFolder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShownHome = null);

internal sealed record NoteProblem(NoteSendReason Reason, string Folder, bool SecondCopy = false);

/// <summary>What one meeting's record says about its note in one app.</summary>
/// <remarks>The names are Obsidian's. Another app keeps its own place, note address and text hash in them.</remarks>
/// <param name="Removed">The person took the note out again, so this meeting is never sent by itself.</param>
internal sealed record SentNote(
    Guid NoteId = default,
    string? VaultPath = null,
    string? FilePath = null,
    string? FileHash = null,
    string? SourceHash = null,
    NoteParts? Parts = null,
    DateTimeOffset? SentAtUtc = null,
    PendingNote? Pending = null,
    NoteProblem? Problem = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShownFolder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShownHome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Removed = false)
{
    [JsonIgnore]
    public bool HasNote => NoteId != Guid.Empty && VaultPath is not null && FilePath is not null && FileHash is not null;

    public static SentNote Arrived(PendingNote write, string path, DateTimeOffset now) =>
        new(write.NoteId, write.VaultPath, path, write.FileHash, write.SourceHash, write.Parts, now,
            Title: write.Title, ShownFolder: write.ShownFolder, ShownHome: write.ShownHome);
}

/// <summary>The summary a meeting had when it was first looked at, and what that was written from.</summary>
/// <param name="Summary">A hash of it, without the ticks of its action items, and of the changes it was written from.</param>
/// <param name="Basis">A hash of the transcript and the notes at that time.</param>
internal sealed record NoteSeenSummary(string Summary, string Basis);

/// <summary>What a meeting's record says about sending it by itself.</summary>
/// <param name="Route">Where it goes: saved before the first write, and no later try goes anywhere else.</param>
/// <param name="StoppedFor">Why it is never tried again by itself. Null: nothing stopped it.</param>
/// <param name="Reason">What was in the way at the app when it was stopped.</param>
internal sealed record NoteAutoRecord(
    NoteAutoRoute? Route = null,
    NoteAutoWait? StoppedFor = null,
    NoteSendReason? Reason = null,
    NoteSeenSummary? Seen = null)
{
    // A file can leave any of them out.
    [JsonIgnore]
    public bool IsWhole => Route is null or { Place.IsWhole: true, Parts: not null };
}

internal static class NoteAppJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The file's <c>formatVersion</c>, read without trusting the rest of its shape. Null: damaged.</summary>
    public static int? VersionOf(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("formatVersion", out var version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number >= 1
                    ? number
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps a damaged file aside under a new name.</summary>
    public static void SetAside(string path)
    {
        try
        {
            File.Move(path, Path.ChangeExtension(path, $".damaged-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json"));
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            // It stays where it is, and is read as damaged again.
        }
    }

    public static T? TryParse<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// <c>notion.json</c> in the data folder: what the person set up for Notion. Its own file, so a version that knows
/// only Obsidian never writes over it.
/// </summary>
internal sealed class NotionSetupStore(string dataDirectory)
{
    private const string FileName = "notion.json";
    private const int FormatVersion = 1;
    private readonly string _path = Path.Combine(dataDirectory, FileName);
    private readonly object _sync = new();
    private bool _damaged;

    private sealed record SetupFile(int FormatVersion, NotionSetup? Notion);

    public NotionSetupRead Read()
    {
        lock (_sync)
        {
            string json;
            try
            {
                json = File.ReadAllText(_path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(null, _damaged ? NoteAppsStoreState.Unreadable : NoteAppsStoreState.Ready);
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return new(null, NoteAppsStoreState.Unreadable);
            }

            var version = NoteAppJson.VersionOf(json);
            var file = version is null ? null : NoteAppJson.TryParse<SetupFile>(json);
            var usable = file?.Notion is null or
                { WorkspaceId: not null, WorkspaceName: not null, PageId.Length: > 0, PageName: not null, Parts: not null };
            if (version > FormatVersion)
            {
                return new(usable ? file?.Notion : null, NoteAppsStoreState.NewerVersion);
            }

            if (file is not null && usable)
            {
                return new(file.Notion, NoteAppsStoreState.Ready);
            }

            _damaged = true;
            NoteAppJson.SetAside(_path);
            return new(null, NoteAppsStoreState.Unreadable);
        }
    }

    public bool Save(NotionSetup setup)
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_path) && NoteAppJson.VersionOf(File.ReadAllText(_path)) > FormatVersion)
                {
                    return false;
                }

                var json = JsonSerializer.Serialize(new SetupFile(FormatVersion, setup), NoteAppJson.Options);
                var saved = AtomicFileWriter.WriteText(_path, json, flushToDisk: true);
                _damaged &= !saved;
                return saved;
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return false;
            }
        }
    }
}

/// <summary><c>onenote.json</c> in the data folder: what the person set up for OneNote, in a file of its own.</summary>
internal sealed class OneNoteSetupStore(string dataDirectory)
{
    private const string FileName = "onenote.json";
    private const int FormatVersion = 1;
    private readonly string _path = Path.Combine(dataDirectory, FileName);
    private readonly object _sync = new();
    private bool _damaged;

    private sealed record SetupFile(int FormatVersion, OneNoteSetup? Onenote);

    public OneNoteSetupRead Read()
    {
        lock (_sync)
        {
            string json;
            try
            {
                json = File.ReadAllText(_path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(null, _damaged ? NoteAppsStoreState.Unreadable : NoteAppsStoreState.Ready);
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return new(null, NoteAppsStoreState.Unreadable);
            }

            var version = NoteAppJson.VersionOf(json);
            var file = version is null ? null : NoteAppJson.TryParse<SetupFile>(json);
            var usable = file?.Onenote is null or
            {
                NotebookPath.Length: > 0, NotebookName: not null, SectionPath.Length: > 0, SectionName: not null,
                Parts: not null,
            };
            if (version > FormatVersion)
            {
                return new(usable ? file?.Onenote : null, NoteAppsStoreState.NewerVersion);
            }

            if (file is not null && usable)
            {
                return new(file.Onenote, NoteAppsStoreState.Ready);
            }

            _damaged = true;
            NoteAppJson.SetAside(_path);
            return new(null, NoteAppsStoreState.Unreadable);
        }
    }

    public bool Save(OneNoteSetup setup)
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_path) && NoteAppJson.VersionOf(File.ReadAllText(_path)) > FormatVersion)
                {
                    return false;
                }

                var json = JsonSerializer.Serialize(new SetupFile(FormatVersion, setup), NoteAppJson.Options);
                var saved = AtomicFileWriter.WriteText(_path, json, flushToDisk: true);
                _damaged &= !saved;
                return saved;
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return false;
            }
        }
    }
}

/// <summary><c>note-apps.json</c> in the data folder: what the person set up.</summary>
internal sealed class NoteAppsSetupStore(string dataDirectory)
{
    private const string FileName = "note-apps.json";
    private const int FormatVersion = 1;
    private readonly string _path = Path.Combine(dataDirectory, FileName);
    private readonly object _sync = new();
    private bool _damaged;

    private sealed record SetupFile(int FormatVersion, ObsidianSetup? Obsidian);

    public NoteAppsSetupRead Read()
    {
        lock (_sync)
        {
            string json;
            try
            {
                json = File.ReadAllText(_path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A damaged file that was set aside stays reported until the apps are set up again.
                return new(NoteAppsSetup.Empty, _damaged ? NoteAppsStoreState.Unreadable : NoteAppsStoreState.Ready);
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return new(NoteAppsSetup.Empty, NoteAppsStoreState.Unreadable);
            }

            var version = NoteAppJson.VersionOf(json);
            var file = version is null ? null : NoteAppJson.TryParse<SetupFile>(json);
            var usable = file?.Obsidian is null or { VaultPath.Length: > 0, Folder: not null, Parts: not null };
            if (version > FormatVersion)
            {
                return new(new(usable ? file?.Obsidian : null), NoteAppsStoreState.NewerVersion);
            }

            if (file is not null && usable)
            {
                return new(new(file.Obsidian), NoteAppsStoreState.Ready);
            }

            _damaged = true;
            NoteAppJson.SetAside(_path);
            return new(NoteAppsSetup.Empty, NoteAppsStoreState.Unreadable);
        }
    }

    public bool Save(NoteAppsSetup setup)
    {
        lock (_sync)
        {
            try
            {
                if (File.Exists(_path) && NoteAppJson.VersionOf(File.ReadAllText(_path)) > FormatVersion)
                {
                    return false;
                }

                var json = JsonSerializer.Serialize(new SetupFile(FormatVersion, setup.Obsidian), NoteAppJson.Options);
                var saved = AtomicFileWriter.WriteText(_path, json, flushToDisk: true);
                _damaged &= !saved;
                return saved;
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                return false;
            }
        }
    }
}

/// <summary>One app's record file in a meeting's folder.</summary>
internal sealed class SentNoteStore(NoteRecordFile file) : MeetingNoteStore<SentNote>(file, new());

/// <summary><c>auto-send.json</c> in a meeting's folder.</summary>
internal sealed class NoteAutoStore() : MeetingNoteStore<NoteAutoRecord>(new("auto-send.json", "automatic"), new());

/// <summary>One record in a file of its own in a meeting's folder. It never makes that folder.</summary>
internal abstract class MeetingNoteStore<T>(NoteRecordFile file, T empty)
    where T : class
{
    private const int FormatVersion = 1;

    /// <summary>False when a newer version wrote it or it cannot be read: then nothing is sent or written.</summary>
    public bool TryRead(string meetingDirectory, out T note)
    {
        note = empty;
        try
        {
            var json = File.ReadAllText(Path.Combine(meetingDirectory, file.FileName));
            if (NoteAppJson.VersionOf(json) != FormatVersion || NoteAppJson.TryParse<JsonObject>(json) is not { } record)
            {
                return false;
            }

            if (record[file.Key] is not { } held)
            {
                return true;
            }

            if (NoteAppJson.TryParse<T>(held.ToJsonString()) is not { } read)
            {
                return false;
            }

            note = read;
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return false;
        }
    }

    public bool TryWrite(string meetingDirectory, T note)
    {
        try
        {
            var record = new Dictionary<string, object> { ["formatVersion"] = FormatVersion, [file.Key] = note };
            var json = JsonSerializer.Serialize(record, NoteAppJson.Options);
            return AtomicFileWriter.WriteText(
                Path.Combine(meetingDirectory, file.FileName), json, flushToDisk: true, createParentDirectory: false);
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return false;
        }
    }
}
