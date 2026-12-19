using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.History;
using EnviousWispr.Core.IO;

namespace EnviousWispr.Services.History;

/// <summary>
/// Durable atomic companion storage for <see cref="TranscriptTimingSidecar"/> files under
/// <c>transcripts/.timings/&lt;entryId&gt;.json</c> (#5044).
/// </summary>
public sealed class TranscriptTimingStore : ITranscriptTimingStore
{
    public const int MaximumSidecarBytes = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public TranscriptTimingStore(string timingsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timingsDirectory);
        TimingsDirectory = Path.GetFullPath(timingsDirectory);
    }

    public string TimingsDirectory { get; }

    public bool HasSidecar(Guid entryId)
    {
        if (entryId == Guid.Empty)
        {
            return false;
        }

        try
        {
            var path = PathForEntry(entryId);
            return File.Exists(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<TranscriptTimingSidecar?> LoadAsync(
        Guid entryId,
        string expectedText,
        CancellationToken cancellationToken = default)
    {
        if (entryId == Guid.Empty || string.IsNullOrWhiteSpace(expectedText))
        {
            return null;
        }

        var path = PathForEntry(entryId);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaximumSidecarBytes)
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var sidecar = JsonSerializer.Deserialize<TranscriptTimingSidecar>(json, SerializerOptions);
            return sidecar?.ValidatedForText(expectedText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return null;
        }
    }

    public Task SaveAsync(
        Guid entryId,
        TranscriptTimingSidecar sidecar,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        cancellationToken.ThrowIfCancellationRequested();
        if (entryId == Guid.Empty || sidecar.Spans is null || sidecar.Spans.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SaveSynchronously(entryId, sidecar);
            },
            cancellationToken);
    }

    internal void SaveSynchronously(Guid entryId, TranscriptTimingSidecar sidecar)
    {
        if (entryId == Guid.Empty || sidecar.Spans is null || sidecar.Spans.Count == 0)
        {
            return;
        }

        try
        {
            var path = PathForEntry(entryId);
            var json = JsonSerializer.Serialize(sidecar, SerializerOptions);
            _ = AtomicFileWriter.WriteText(path, json);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            // Optional timing companion persistence is non-fatal once History row commit succeeded.
        }
    }

    public void Delete(Guid entryId)
    {
        if (entryId == Guid.Empty)
        {
            return;
        }

        TryDeleteFile(PathForEntry(entryId));
    }

    public void DeleteBatch(IEnumerable<Guid> entryIds)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        foreach (var id in entryIds)
        {
            Delete(id);
        }
    }

    public void DeleteAll()
    {
        try
        {
            if (!Directory.Exists(TimingsDirectory))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(TimingsDirectory, "*.json"))
            {
                TryDeleteFile(path);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    private string PathForEntry(Guid entryId) =>
        Path.Combine(TimingsDirectory, $"{entryId:D}.json");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}
