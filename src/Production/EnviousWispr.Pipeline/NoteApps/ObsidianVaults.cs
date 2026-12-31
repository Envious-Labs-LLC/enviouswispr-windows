using System.Text.Json;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>Looks for vaults and their folders. Read only; the caller keeps each look off the screen and bounded.</summary>
internal static class ObsidianVaults
{
    private const int FolderDepth = 3;
    private const int MaximumFolders = 500;

    /// <summary>A vault is a folder that holds a <c>.obsidian</c> folder.</summary>
    public static bool IsVault(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) &&
        Directory.Exists(Path.Combine(folder, ".obsidian"));

    /// <summary>The folders in Obsidian's own list, an open one first, then the one used last.</summary>
    public static IReadOnlyList<string> Listed(string roamingDirectory)
    {
        if (string.IsNullOrWhiteSpace(roamingDirectory))
        {
            return [];
        }

        try
        {
            using var list = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(roamingDirectory, "obsidian", "obsidian.json")));
            if (list.RootElement.ValueKind != JsonValueKind.Object ||
                !list.RootElement.TryGetProperty("vaults", out var vaults) || vaults.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var found = new List<(string Path, bool Open, double Used)>();
            foreach (var entry in vaults.EnumerateObject().Select(vault => vault.Value))
            {
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
                    path.GetString() is { Length: > 0 } folder)
                {
                    found.Add((
                        Path.TrimEndingDirectorySeparator(folder),
                        entry.TryGetProperty("open", out var open) && open.ValueKind == JsonValueKind.True,
                        entry.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.Number ? ts.GetDouble() : 0));
                }
            }

            return [.. found.OrderByDescending(vault => vault.Open).ThenByDescending(vault => vault.Used)
                .ThenBy(vault => vault.Path, StringComparer.Ordinal)
                .Select(vault => vault.Path).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception exception) when (exception is JsonException || ObsidianNoteFiles.IsDiskError(exception))
        {
            return [];
        }
    }

    /// <summary>"" for the vault itself, then its folders with "/" between levels. Null when it cannot be read.</summary>
    public static IReadOnlyList<string>? Folders(string vaultPath)
    {
        if (!IsVault(vaultPath))
        {
            return null;
        }

        var folders = new List<string> { string.Empty };
        void Walk(string directory, string relative, int depth)
        {
            foreach (var child in Directory.EnumerateDirectories(directory)
                .Select(path => Path.GetFileName(path))
                .Where(name => !name.StartsWith('.'))
                .Order(StringComparer.CurrentCultureIgnoreCase))
            {
                if (folders.Count >= MaximumFolders)
                {
                    return;
                }

                var name = relative.Length == 0 ? child : $"{relative}/{child}";
                folders.Add(name);
                if (depth < FolderDepth)
                {
                    try
                    {
                        Walk(Path.Combine(directory, child), name, depth + 1);
                    }
                    catch (Exception exception) when (ObsidianNoteFiles.IsDiskError(exception))
                    {
                        // A folder that cannot be listed is still a folder; what is in it is left out.
                    }
                }
            }
        }

        try
        {
            Walk(vaultPath, string.Empty, 1);
            return folders;
        }
        catch (Exception exception) when (ObsidianNoteFiles.IsDiskError(exception))
        {
            return null;
        }
    }
}
