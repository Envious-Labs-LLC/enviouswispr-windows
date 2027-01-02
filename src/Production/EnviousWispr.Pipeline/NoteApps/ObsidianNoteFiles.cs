using System.Security;
using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <param name="Path">Where the note is. Null with no problem: it is proven not to be in the vault.</param>
/// <param name="Problem">Why it could not be told.</param>
internal sealed record NoteSearch(string? Path, NoteSendReason? Problem = null);

/// <summary>
/// The note files in a vault. Every call blocks, so the caller keeps it off the screen and bounded.
/// <c>mayWrite</c> is asked before the first write: false means the caller has stopped waiting.
/// </summary>
internal static class ObsidianNoteFiles
{
    private const int LastNumber = 50;
    private const int LongestFrontMatter = 65_536;

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string? TryHash(string path)
    {
        try
        {
            return Hash(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return null;
        }
    }

    /// <summary>The folder with "/" between levels, or null when it is not a folder inside a vault.</summary>
    public static string? NormalizeFolder(string folder)
    {
        if (Path.IsPathRooted(folder))
        {
            return null;
        }

        var parts = folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        // A leading dot hides a folder from the search; Windows drops a trailing dot or space.
        return parts.Any(part => part.StartsWith('.') || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            ? null
            : string.Join('/', parts);
    }

    /// <summary>
    /// Looks for the note with our id: at the path we know, then in its folder, then in the whole vault.
    /// </summary>
    public static NoteSearch Find(string vaultPath, string folder, Guid id, string? knownPath)
    {
        if (!ObsidianVaults.IsVault(vaultPath))
        {
            return new(null, NoteSendReason.VaultMissing);
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vaultPath));
        var buffer = new byte[LongestFrontMatter];
        NoteSendReason? blocked = null;

        bool IsOurs(string path)
        {
            try
            {
                return ReadId(path, buffer) == id;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                blocked = ReasonFor(exception, NoteSendReason.NoteLocked);
                return false;
            }
        }

        if (knownPath is not null && knownPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            IsOurs(knownPath))
        {
            return new(knownPath);
        }

        var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        void Matches(DirectoryInfo directory, bool deeper, List<string> found)
        {
            try
            {
                foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    if (entry.Name.StartsWith('.'))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo child)
                    {
                        // A linked folder can lead back into the vault: each target is read once.
                        if (deeper && (child.LinkTarget is null ||
                            seenLinks.Add(child.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? root)))
                        {
                            Matches(child, deeper, found);
                        }
                    }
                    else if (entry.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase) && IsOurs(entry.FullName))
                    {
                        found.Add(entry.FullName);
                    }
                }
            }
            catch (Exception exception) when (NoteResults.IsDiskError(exception))
            {
                blocked = ReasonFor(exception, NoteSendReason.NoteLocked);
            }
        }

        var here = new List<string>();
        var planned = new DirectoryInfo(Path.GetFullPath(Path.Combine(root, folder)));
        if (planned.Exists)
        {
            Matches(planned, deeper: false, here);
        }

        if (here.Count == 0)
        {
            blocked = null;
            Matches(new DirectoryInfo(root), deeper: true, here);
        }

        // Two files with our id: we cannot tell which one is ours.
        return here.Count switch
        {
            1 => new(here[0]),
            > 1 => new(null, NoteSendReason.Unsure),
            _ => new(null, blocked),
        };
    }

    /// <summary>Writes a new file and never replaces one.</summary>
    public static NoteSendResult Create(
        string vaultPath, string folder, string fileName, byte[] bytes, bool createFolder, Func<bool> mayWrite)
    {
        string? temporary = null;
        try
        {
            if (!ObsidianVaults.IsVault(vaultPath))
            {
                return NoteResults.Failure(NoteSendReason.VaultMissing);
            }

            var target = Path.GetFullPath(Path.Combine(vaultPath, folder));
            if (!createFolder && !Directory.Exists(target))
            {
                return NoteResults.Failure(NoteSendReason.FolderMissing);
            }

            if (!mayWrite())
            {
                return NoteResults.Failure(NoteSendReason.TimedOut);
            }

            Directory.CreateDirectory(target);
            temporary = WriteTemporary(target, bytes);
            return MoveToFreeName(temporary, target, fileName) is { } path
                ? new(NoteSendOutcome.Done, FilePath: path)
                : NoteResults.Failure(NoteSendReason.WriteFailed);
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return NoteResults.Failure(ReasonFor(exception, NoteSendReason.PlaceReadOnly));
        }
        finally
        {
            Delete(temporary);
        }
    }

    /// <summary>
    /// Puts new text into our note, under the same file name. <paramref name="writtenHash"/> is the file as we
    /// left it: anything else was changed by the person.
    /// </summary>
    public static NoteSendResult Update(
        string vaultPath,
        string folder,
        string knownPath,
        Guid id,
        byte[] bytes,
        string writtenHash,
        bool replaceEdits,
        Func<string, bool> recycle,
        Func<bool> mayWrite)
    {
        string? temporary = null;
        try
        {
            var search = Find(vaultPath, folder, id, knownPath);
            if (search.Path is not { } path)
            {
                return NoteResults.Failure(search.Problem ?? NoteSendReason.NoteMissing);
            }

            var oldHash = Hash(File.ReadAllBytes(path));
            var conflict = new NoteSendResult(NoteSendOutcome.Conflict, FilePath: path);
            if (oldHash != writtenHash && !replaceEdits)
            {
                return conflict;
            }

            if (!mayWrite())
            {
                return NoteResults.Failure(NoteSendReason.TimedOut);
            }

            // The person's text is replaced only once a copy of it is in the Recycle Bin.
            if (replaceEdits && !Recycled(recycle, path))
            {
                return NoteResults.Failure(NoteSendReason.WriteFailed);
            }

            temporary = WriteTemporary(Path.GetDirectoryName(path)!, bytes);
            // Saved there since we read it: that text is in no copy, so it stays.
            if (Hash(File.ReadAllBytes(path)) != oldHash)
            {
                return conflict;
            }

            return Swap(temporary, path, oldHash) ? new(NoteSendOutcome.Done, FilePath: path) : conflict;
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return NoteResults.Failure(ReasonFor(exception, NoteSendReason.NoteLocked));
        }
        finally
        {
            Delete(temporary);
        }
    }

    /// <summary>
    /// Takes our note out of the vault once a copy of it is in the Recycle Bin. <paramref name="writtenHash"/> is the
    /// file as we left it: anything else was changed by the person, and stays.
    /// </summary>
    public static NoteSendResult Remove(
        string vaultPath,
        string folder,
        string knownPath,
        Guid id,
        string writtenHash,
        Func<string, bool> recycle,
        Func<bool> mayWrite)
    {
        try
        {
            var search = Find(vaultPath, folder, id, knownPath);
            if (search.Path is not { } path)
            {
                return NoteResults.Failure(search.Problem ?? NoteSendReason.NoteMissing);
            }

            var conflict = new NoteSendResult(NoteSendOutcome.Conflict, FilePath: path);
            if (Hash(File.ReadAllBytes(path)) != writtenHash)
            {
                return conflict;
            }

            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            {
                return NoteResults.Failure(NoteSendReason.NoteLocked);
            }

            if (!mayWrite())
            {
                return NoteResults.Failure(NoteSendReason.TimedOut);
            }

            if (!Recycled(recycle, path))
            {
                return NoteResults.Failure(NoteSendReason.WriteFailed);
            }

            // It comes aside and is looked at once more, so an edit saved after the last look is put back.
            var directory = Path.GetDirectoryName(path)!;
            var aside = Path.Combine(directory, $".enviousmeet-{Guid.NewGuid():N}.tmp");
            File.Move(path, aside);
            try
            {
                if (Hash(File.ReadAllBytes(aside)) != writtenHash)
                {
                    return conflict;
                }

                File.Delete(aside);
                return new(NoteSendOutcome.Done);
            }
            finally
            {
                if (File.Exists(aside))
                {
                    _ = MoveToFreeName(aside, directory, Path.GetFileNameWithoutExtension(path));
                }
            }
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            return NoteResults.Failure(ReasonFor(exception, NoteSendReason.NoteLocked));
        }
    }

    // Never replaces a file. Null: every name tried is taken.
    private static string? MoveToFreeName(string from, string directory, string fileName)
    {
        for (var number = 1; number <= LastNumber; number++)
        {
            var path = Path.Combine(directory, number == 1 ? $"{fileName}.md" : $"{fileName} {number}.md");
            try
            {
                File.Move(from, path, overwrite: false);
                return path;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && Path.Exists(path))
            {
                // The name is taken: try the next.
            }
        }

        return null;
    }

    // Puts the new note where the old one is. What was there comes aside and is looked at, so an edit saved after the
    // last look is put back instead of lost. False: it was, and the note is as that edit left it.
    internal static bool Swap(string replacement, string path, string expectedHash)
    {
        var aside = replacement + ".before";
        try
        {
            File.Replace(replacement, path, aside);
        }
        catch (IOException) when (File.Exists(path) && Hash(File.ReadAllBytes(path)) == expectedHash)
        {
            // A drive that cannot swap two files. Nothing has changed, so writing over it loses nothing.
            File.Move(replacement, path, overwrite: true);
            return true;
        }
        finally
        {
            // A swap that stopped half way leaves the note aside; it goes back.
            if (!File.Exists(path) && File.Exists(aside))
            {
                File.Move(aside, path);
            }
        }

        if (Hash(File.ReadAllBytes(aside)) != expectedHash)
        {
            File.Move(aside, path, overwrite: true);
            return false;
        }

        Delete(aside);
        return true;
    }

    private static bool Recycled(Func<string, bool> recycle, string path)
    {
        try
        {
            return recycle(path);
        }
        catch (Exception)
        {
            // Whatever went wrong there, there is no safe copy.
            return false;
        }
    }

    private static NoteSendReason ReasonFor(Exception exception, NoteSendReason whenDenied) =>
        exception is UnauthorizedAccessException or SecurityException ? whenDenied : NoteSendReason.WriteFailed;

    // Reads the front matter and nothing after it, at most as much as the buffer holds.
    private static Guid? ReadId(string path, byte[] buffer)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = 0;
        var head = string.Empty;
        while (length < buffer.Length)
        {
            var read = stream.Read(buffer, length, Math.Min(4_096, buffer.Length - length));
            if (read == 0)
            {
                break;
            }

            length += read;
            head = Encoding.UTF8.GetString(buffer, 0, length).TrimStart('\uFEFF');
            if (!head.StartsWith("---", StringComparison.Ordinal) ||
                head.Contains("\n---", StringComparison.Ordinal) || head.Contains("\n...", StringComparison.Ordinal))
            {
                break;
            }
        }

        return ObsidianNoteText.Id(head);
    }

    // The whole text on disk, under a hidden name, before it gets its real one.
    private static string WriteTemporary(string directory, byte[] bytes)
    {
        var path = Path.Combine(directory, $".enviousmeet-{Guid.NewGuid():N}.tmp");
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return path;
        }
        catch
        {
            Delete(path);
            throw;
        }
    }

    private static void Delete(string? path)
    {
        try
        {
            if (path is not null)
            {
                // Nothing to do, and no error, when the file has already got its real name.
                File.Delete(path);
            }
        }
        catch (Exception exception) when (NoteResults.IsDiskError(exception))
        {
            // The write's own answer matters more than a leftover hidden file.
        }
    }
}
