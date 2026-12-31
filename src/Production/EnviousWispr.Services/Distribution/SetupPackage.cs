using System.Buffers.Binary;
using System.IO.Compression;

namespace EnviousWispr.Services.Distribution;

/// <summary>Takes the update package and its updater out of a verified Setup. Ref: #42.</summary>
/// <remarks>
/// WHY AN UPDATE DOES NOT RUN SETUP ITSELF. Over an installed copy Setup asks the person again, with Cancel as the first
/// button. When it fails after it moved the old version aside, it cannot put it back: it still holds its own lock file in
/// that folder, and the person is left without the app (Velopack 1.2.161, seen on Windows 11). The updater unpacks first,
/// swaps the folders last, and opens the app again in both cases.
///
/// THE BYTES COME FROM THE VERIFIED FILE while it is held open. What is written is then as safe as the app's own folder:
/// both belong to the signed-in person.
/// </remarks>
public static class SetupPackage
{
    /// <summary>Setup's own program, which holds the marker, is much smaller; the package follows it.</summary>
    private const int SearchLength = 32 * 1024 * 1024;

    /// <summary>What stands behind the place and the length of the package (Velopack, setup.rs, BUNDLE_PLACEHOLDER).</summary>
    private static ReadOnlySpan<byte> Marker =>
    [
        0x94, 0xf0, 0xb1, 0x7b, 0x68, 0x93, 0xe0, 0x29, 0x37, 0xeb, 0x34, 0xef, 0x53, 0xaa, 0xe7, 0xd4,
        0x2b, 0x54, 0xf5, 0x70, 0x7e, 0xf5, 0xd6, 0xf5, 0x78, 0x54, 0x98, 0x3e, 0x5e, 0x94, 0xed, 0x7d,
    ];

    /// <summary>Writes the package and the updater; when it cannot, for example on a full disk, neither file stays.</summary>
    public static bool TryUnpack(Stream setup, string packagePath, string updaterPath)
    {
        ArgumentNullException.ThrowIfNull(setup);
        if (Unpack(setup, packagePath, updaterPath))
        {
            return true;
        }

        TryDelete(packagePath);
        TryDelete(updaterPath);
        return false;
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // The clean-up at the next start removes what is left.
        }
    }

    private static bool Unpack(Stream setup, string packagePath, string updaterPath)
    {
        try
        {
            if (!TryFindPackage(setup, out var start, out var length))
            {
                return false;
            }

            setup.Position = start;
            using (var package = File.Create(packagePath))
            {
                var buffer = new byte[1024 * 1024];
                for (var left = length; left > 0;)
                {
                    var read = setup.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                    package.Write(buffer, 0, read);
                    left = read == 0 ? 0 : left - read;
                }
            }

            using var archive = ZipFile.OpenRead(packagePath);
            if (archive.Entries.FirstOrDefault(entry => entry.Name == "Squirrel.exe") is not { } updater)
            {
                return false;
            }

            updater.ExtractToFile(updaterPath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    private static bool TryFindPackage(Stream setup, out long start, out long length)
    {
        (start, length) = (0, 0);
        var head = new byte[(int)Math.Min(setup.Length, SearchLength)];
        setup.Position = 0;
        setup.ReadExactly(head);
        var numbers = head.AsSpan().IndexOf(Marker) - (2 * sizeof(long));
        if (numbers < 0)
        {
            return false;
        }

        start = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(numbers));
        length = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(numbers + sizeof(long)));
        return start > numbers && length > 0 && start <= setup.Length - length;
    }
}
