using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.IO;

namespace EnviousWispr.Storage.Audio;

/// <summary>
/// Persists crash-recovery audio hold journals atomically inside local app data so an
/// unexpected termination never leaves user apps muted or quieted across restarts.
/// </summary>
public sealed class JsonOtherAudioHoldJournalStore : IOtherAudioHoldJournalStore
{
    public const string DefaultDirectoryName = "other-audio-holds";

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter(),
        },
    };

    private readonly string _directoryPath;

    public JsonOtherAudioHoldJournalStore(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        _directoryPath = Path.GetFullPath(directoryPath);
    }

    public async Task WriteAsync(OtherAudioHoldJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();

        var path = BuildEntryPath(entry.HoldId);
        var committed = await AtomicFileWriter
            .WriteJsonAsync(
                path,
                entry,
                SerializerOptions,
                flushToDisk: true,
                createParentDirectory: true,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!committed)
        {
            throw new IOException("Failed to atomically persist the audio hold journal.");
        }
    }

    public async Task<IReadOnlyList<OtherAudioHoldJournalEntry>> ListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(_directoryPath))
        {
            return [];
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(_directoryPath, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }

        var entries = new List<OtherAudioHoldJournalEntry>(files.Length);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = await TryReadValidEntryAsync(file, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        entries.Sort(static (left, right) => left.StartedAtUtc.CompareTo(right.StartedAtUtc));
        return entries;
    }

    public Task DeleteAsync(string holdId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var path = BuildEntryPath(holdId);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (SecurityException)
        {
        }

        return Task.CompletedTask;
    }

    private string BuildEntryPath(string holdId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holdId);
        var trimmed = holdId.Trim();
        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')
            {
                throw new ArgumentException("Hold identifier must contain only safe ASCII identifier characters.", nameof(holdId));
            }
        }

        return Path.Combine(_directoryPath, $"{trimmed}.json");
    }

    private static async Task<OtherAudioHoldJournalEntry?> TryReadValidEntryAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            var entry = JsonSerializer.Deserialize<OtherAudioHoldJournalEntry>(json, SerializerOptions);
            if (entry is null ||
                entry.SchemaVersion != OtherAudioHoldJournalEntry.CurrentSchemaVersion ||
                string.IsNullOrWhiteSpace(entry.HoldId) ||
                !Enum.IsDefined(entry.Behavior) ||
                entry.AudioSessions is null ||
                entry.MediaSessions is null)
            {
                return null;
            }

            return entry;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
