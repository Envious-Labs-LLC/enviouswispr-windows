using System.Text;
using EnviousWispr.Core.Polish;

namespace EnviousWispr.Services.Distribution;

/// <summary>Resolved EG-M model files inside a verified model directory.</summary>
public sealed record EgMModelFiles(
    string ModelDirectory,
    string BaseEntryPath,
    string LoraAdapterPath,
    string LicensePath);

/// <summary>
/// Resolves the bundled/provisioned <c>llama-server.exe</c> and exact EG-M 26-file package layout.
/// </summary>
/// <remarks>
/// NEVER uses alphabetical <c>*.gguf</c> discovery because <c>egm-12b-biz-dpo-v2-lora.gguf</c>
/// sorts before <c>egm-base-00001-of-00024.gguf</c>.
/// </remarks>
public static class EgMRuntimeLocator
{
    private static readonly byte[] GgufMagic = "GGUF"u8.ToArray();

    public static string ResolveServerExecutable(
        string baseDirectory,
        string dataDirectory,
        bool isReleasedCopy,
        string? environmentOverride = null,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var bundledServer = Path.Combine(baseDirectory, "runtime", "llama-server.exe");
        if (isReleasedCopy)
        {
            return bundledServer;
        }

        if (!string.IsNullOrWhiteSpace(environmentOverride))
        {
            return environmentOverride.Trim();
        }

        var exists = fileExists ?? File.Exists;
        var provisionedServer = Path.Combine(
            dataDirectory,
            "runtime",
            "llama.cpp",
            "llama-server.exe");
        return exists(provisionedServer) ? provisionedServer : bundledServer;
    }

    public static string DefaultModelDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "models", EgMModelCatalog.ModelId);
    }

    /// <summary>
    /// Verifies that all 24 EG-M base shards, the LoRA adapter, and LICENSE.txt exist and pass readiness checks,
    /// returning exact entry paths without alphabetical wildcard discovery.
    /// </summary>
    public static EgMModelFiles? TryResolveInDirectory(
        string? modelDirectory,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isFileValid = null)
    {
        if (string.IsNullOrWhiteSpace(modelDirectory))
        {
            return null;
        }

        var fullDirectory = Path.GetFullPath(modelDirectory.Trim());
        var usesRealFilesystem = fileExists is null;
        if (usesRealFilesystem && !Directory.Exists(fullDirectory))
        {
            return null;
        }

        var exists = fileExists ?? File.Exists;
        var validator = isFileValid ?? (usesRealFilesystem ? IsRealFileReady : static _ => true);

        foreach (var relativePath in EgMModelCatalog.AllExpectedRelativePaths())
        {
            var candidatePath = Path.Combine(fullDirectory, relativePath);
            if (!exists(candidatePath) || !validator(candidatePath))
            {
                return null;
            }
        }

        return new EgMModelFiles(
            fullDirectory,
            Path.Combine(fullDirectory, EgMModelCatalog.BaseEntryFileName),
            Path.Combine(fullDirectory, EgMModelCatalog.LoraAdapterFileName),
            Path.Combine(fullDirectory, EgMModelCatalog.LicenseFileName));
    }

    public static bool IsModelDirectoryReady(
        string? modelDirectory,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? isFileValid = null) =>
        TryResolveInDirectory(modelDirectory, fileExists, isFileValid) is not null;

    public static bool HasValidGgufHeader(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < GgufMagic.Length)
            {
                return false;
            }

            Span<byte> header = stackalloc byte[4];
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var totalRead = 0;
            while (totalRead < header.Length)
            {
                var read = stream.Read(header[totalRead..]);
                if (read == 0)
                {
                    return false;
                }

                totalRead += read;
            }

            return header.SequenceEqual(GgufMagic);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsRealFileReady(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0)
            {
                return false;
            }

            return !filePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
                HasValidGgufHeader(filePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
