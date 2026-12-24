using System.Text.Json;

namespace EnviousWispr.ModelDelivery;

/// <summary>
/// The note left after every file of a model hashed to its manifest: each file's size and write time,
/// so a later check can tell an unchanged file from one that must be hashed again (#530).
/// </summary>
/// <remarks>
/// A MARKER ONLY EVER SAVES A HASH. The signed manifest still says which files must exist and how big
/// each is; the marker adds the write time each had when its bytes were last proved. A marker that is
/// missing, unreadable or about other bytes costs one full check and nothing else.
///
/// THE LIMIT, shared with macOS: a change that keeps both a file's size and its write time is not seen
/// here. A model that then fails to load is hashed in full (<see cref="ModelStore.RecheckAsync"/>).
///
/// The stamps are taken BEFORE the files are hashed, so a file that changes during the hash no longer
/// matches its stamp the next time.
/// </remarks>
internal static class CheckedMarker
{
    internal const string DirectoryName = "checked";
    private const int SchemaVersion = 1;

    internal sealed record FileStamp(string Path, long SizeBytes, long WriteTimeUtcTicks);

    private sealed record Marker(int SchemaVersion, string ManifestDigest, FileStamp[] Files);

    /// <summary>Each artifact's size and write time now, or null when one is absent or has the wrong size.</summary>
    internal static FileStamp[]? Stamp(string directory, IReadOnlyList<ModelArtifact> artifacts)
    {
        var stamps = new FileStamp[artifacts.Count];
        for (var index = 0; index < artifacts.Count; index++)
        {
            var artifact = artifacts[index];
            var file = new FileInfo(DeliveryFiles.SafeCombine(directory, artifact.RelativePath));
            if (!file.Exists || file.Length != artifact.SizeBytes)
            {
                return null;
            }

            stamps[index] = new(artifact.RelativePath, file.Length, file.LastWriteTimeUtc.Ticks);
        }

        return stamps;
    }

    internal static bool Matches(string markerPath, string manifestDigest, IReadOnlyList<FileStamp> current)
    {
        try
        {
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(markerPath));
            return marker is { SchemaVersion: SchemaVersion, Files: not null } &&
                string.Equals(marker.ManifestDigest, manifestDigest, StringComparison.Ordinal) &&
                marker.Files.SequenceEqual(current);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Best effort: a marker that cannot be written costs the next check a hash, never the model.</summary>
    internal static async Task WriteAsync(
        string markerPath,
        string manifestDigest,
        FileStamp[] stamps,
        CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(markerPath)!);
            await DeliveryFiles.WriteAtomicAsync(
                markerPath,
                JsonSerializer.SerializeToUtf8Bytes(new Marker(SchemaVersion, manifestDigest, stamps)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Best effort: a marker left behind still has to match the files before it saves anything.</summary>
    internal static void Delete(string markerPath)
    {
        try
        {
            File.Delete(markerPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
