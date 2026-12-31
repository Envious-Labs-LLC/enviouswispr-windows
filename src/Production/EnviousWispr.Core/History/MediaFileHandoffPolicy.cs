using System.Security;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.History;

public enum MediaHandoffValidationStatus
{
    Valid,
    Empty,
    InvalidPath,
    IsDirectory,
    Missing,
    UnsupportedExtension,
}

public sealed record MediaHandoffValidationResult(
    MediaHandoffValidationStatus Status,
    string? ResolvedPath = null,
    string? ErrorTitle = null,
    string? ErrorMessage = null)
{
    public bool IsValid => Status == MediaHandoffValidationStatus.Valid;
}

/// <summary>
/// Canonical audio/video file support and CLI/single-instance handoff path validation (#4706 Windows parity).
/// </summary>
public static class MediaFileHandoffPolicy
{
    private const string TranscribeFileFlag = "--transcribe-file";

    public static IReadOnlyList<string> SupportedAudioExtensions { get; } =
    [
        ".wav", ".mp3", ".m4a", ".aac", ".wma", ".flac", ".ogg", ".opus", ".aif", ".aiff",
    ];

    public static IReadOnlyList<string> SupportedVideoExtensions { get; } =
    [
        ".mp4", ".mov", ".m4v", ".wmv", ".avi", ".mkv", ".webm", ".mpeg", ".mpg", ".ts", ".m2ts", ".mts", ".3gp", ".asf",
    ];

    public static IReadOnlyList<string> SupportedExtensions { get; } =
        [.. SupportedAudioExtensions, .. SupportedVideoExtensions];

    private static readonly HashSet<string> SupportedExtensionSet =
        new(SupportedExtensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && SupportedExtensionSet.Contains(extension.Trim());

    /// <summary>
    /// Extracts the first file argument from launch parameters, resolving <c>file://</c> URIs and relative paths
    /// against the calling process working directory before single-instance IPC forwarding.
    /// </summary>
    public static string? ExtractLaunchTarget(
        IReadOnlyList<string>? args,
        Func<string, string>? resolveFullPath = null)
    {
        if (args is null || args.Count == 0)
        {
            return null;
        }

        string? candidate = null;
        var afterDoubleDash = false;
        for (var i = 0; i < args.Count; i++)
        {
            var raw = args[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = StripMatchingQuotes(raw.Trim());
            if (!afterDoubleDash)
            {
                if (string.Equals(trimmed, "--", StringComparison.Ordinal))
                {
                    afterDoubleDash = true;
                    continue;
                }

                if (string.Equals(trimmed, TranscribeFileFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Count && !string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        candidate = StripMatchingQuotes(args[i + 1].Trim());
                    }

                    break;
                }

                if (trimmed.StartsWith(TranscribeFileFlag + "=", StringComparison.OrdinalIgnoreCase))
                {
                    var value = StripMatchingQuotes(trimmed[(TranscribeFileFlag.Length + 1)..].Trim());
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        candidate = value;
                    }

                    break;
                }

                if (IsOptionSwitch(trimmed))
                {
                    continue;
                }
            }

            candidate = trimmed;
            break;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        return NormalizeIncomingCandidate(candidate, resolveFullPath);
    }

    /// <summary>
    /// Validates an incoming launch/handoff file path before staging in Transcribe a File.
    /// </summary>
    public static MediaHandoffValidationResult ValidateIncomingFilePath(
        string? rawPath,
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new MediaHandoffValidationResult(
                MediaHandoffValidationStatus.Empty,
                ErrorTitle: Loc.T("No file selected"),
                ErrorMessage: Loc.T("Choose an audio or video file to transcribe."));
        }

        var normalized = NormalizeIncomingCandidate(rawPath, resolveFullPath: null);
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains('\0', StringComparison.Ordinal))
        {
            return InvalidPathResult();
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(normalized);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return InvalidPathResult();
        }

        var checkDirectory = directoryExists ?? Directory.Exists;
        if (checkDirectory(fullPath))
        {
            return new MediaHandoffValidationResult(
                MediaHandoffValidationStatus.IsDirectory,
                ErrorTitle: Loc.T("Folders cannot be transcribed"),
                ErrorMessage: Loc.T("Choose a single audio or video file instead of a folder."));
        }

        var checkFile = fileExists ?? File.Exists;
        if (!checkFile(fullPath))
        {
            return new MediaHandoffValidationResult(
                MediaHandoffValidationStatus.Missing,
                ErrorTitle: Loc.T("File not found"),
                ErrorMessage: Loc.T("That file could not be found. Check that it still exists and try again."));
        }

        var extension = Path.GetExtension(fullPath);
        if (!IsSupportedExtension(extension))
        {
            var extDisplay = string.IsNullOrWhiteSpace(extension)
                ? Loc.T("This file type")
                : $"'{extension}'";
            return new MediaHandoffValidationResult(
                MediaHandoffValidationStatus.UnsupportedExtension,
                ErrorTitle: Loc.T("Unsupported file type"),
                ErrorMessage: Loc.Format("{0} is not a supported audio or video format.", extDisplay));
        }

        return new MediaHandoffValidationResult(
            MediaHandoffValidationStatus.Valid,
            ResolvedPath: fullPath);
    }

    private static MediaHandoffValidationResult InvalidPathResult() =>
        new(
            MediaHandoffValidationStatus.InvalidPath,
            ErrorTitle: Loc.T("Could not open file"),
            ErrorMessage: Loc.T("That file path is invalid or cannot be accessed."));

    private static string NormalizeIncomingCandidate(string rawCandidate, Func<string, string>? resolveFullPath)
    {
        var unquoted = StripMatchingQuotes(rawCandidate.Trim());
        if (unquoted.Contains('\0', StringComparison.Ordinal))
        {
            return unquoted;
        }

        if (Uri.TryCreate(unquoted, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            unquoted = uri.LocalPath;
        }

        try
        {
            return (resolveFullPath ?? Path.GetFullPath)(unquoted);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return unquoted;
        }
    }

    private static bool IsOptionSwitch(string token)
    {
        if (token.StartsWith('-'))
        {
            return true;
        }

        // Ignore classic Windows slash switches (e.g. /Embedding) that have no path separators or extension.
        return token.StartsWith('/')
            && !token.Contains('\\', StringComparison.Ordinal)
            && !Path.HasExtension(token);
    }

    private static string StripMatchingQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }
}
