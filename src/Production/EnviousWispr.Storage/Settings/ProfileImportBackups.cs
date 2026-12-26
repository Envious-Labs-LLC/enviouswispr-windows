using System.Globalization;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Settings;

/// <summary>
/// The copy of the words, snippets and settings a profile import is about to replace, kept in the data folder so the
/// person can import it to go back. Ref: #651.
/// </summary>
/// <remarks>
/// It is an ordinary profile file. Only the newest <see cref="Kept"/> stay, and only files named here are ever
/// removed. "Delete all EnviousWispr data" empties the data folder, these included.
/// </remarks>
public static class ProfileImportBackups
{
    public const int Kept = 5;

    public static string DirectoryIn(string dataDirectory) => Path.Combine(dataDirectory, "backups");

    /// <summary>
    /// The change an import makes, for the settings writer: the copy is taken from the very settings the writer is
    /// about to replace, inside the same turn, so a word saved meanwhile cannot fall between the two. A copy that
    /// cannot be written changes nothing. The answer is the copy's path, or null.
    /// </summary>
    public static Func<AppSettings, (AppSettings Settings, string? Value)> ReplaceKeepingACopy(
        IPortableProfileService profiles,
        PortableProfile incoming,
        bool shorterKeepTimeAccepted,
        IReadOnlyDictionary<string, LearnMemoryEntry>? learnMemory,
        string dataDirectory,
        DateTimeOffset now) => current =>
    {
        // The writer runs this off the window's thread and holds its gate; the copy is a small file.
        var replaced = current.ToPortableProfile() with { LearnMemory = learnMemory };
        var copy = WriteAsync(profiles, replaced, dataDirectory, now).GetAwaiter().GetResult();
        return copy is null ? (current, null) : (current.Apply(incoming, shorterKeepTimeAccepted), copy);
    };

    /// <summary>Writes the copy and returns its path, or null when it could not be written.</summary>
    public static async Task<string?> WriteAsync(
        IPortableProfileService profiles,
        PortableProfile current,
        string dataDirectory,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var directory = DirectoryIn(dataDirectory);
        var path = Path.Combine(
            directory,
            string.Create(CultureInfo.InvariantCulture, $"before-import-{now:yyyyMMdd-HHmmss-fff}.json"));
        var written = await profiles.ExportAsync(current, path, cancellationToken).ConfigureAwait(false);
        if (!written.Succeeded)
        {
            return null;
        }

        try
        {
            foreach (var old in Directory.GetFiles(directory, "before-import-*.json")
                         .OrderDescending(StringComparer.OrdinalIgnoreCase)
                         .Skip(Kept))
            {
                File.Delete(old);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An old copy that will not go is not a reason to refuse the import.
        }

        return path;
    }
}
