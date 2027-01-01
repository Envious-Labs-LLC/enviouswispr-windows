using System.Globalization;
using System.Security;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;

namespace EnviousWispr.Presentation;

/// <summary>Toolbar Dictate/Stop button labels aligned with macOS (#4258).</summary>
public static class RecordToolbarButtonPresentation
{
    public static string LabelFor(DictationOverlayState overlayState) =>
        overlayState == DictationOverlayState.Recording ? Loc.T("Stop") : Loc.T("Dictate");

    public static string TooltipFor(DictationOverlayState overlayState) =>
        TooltipFor(overlayState, isReadyToDictate: true);

    public static string TooltipFor(DictationOverlayState overlayState, bool isReadyToDictate) =>
        overlayState switch
        {
            DictationOverlayState.Recording => Loc.T("Stop dictation recording"),
            DictationOverlayState.Processing => Loc.T("Finishing previous dictation..."),
            DictationOverlayState.Recovering => Loc.T("Restoring previous dictation..."),
            _ when !isReadyToDictate => Loc.T("Dictation is starting up..."),
            _ => Loc.T("Start dictation recording"),
        };

    public static string AutomationNameFor(DictationOverlayState overlayState) =>
        overlayState == DictationOverlayState.Recording ? Loc.T("Stop dictation") : Loc.T("Dictate");

    public static bool IsInteractive(DictationOverlayState overlayState, bool isReadyToDictate = true) =>
        overlayState == DictationOverlayState.Recording ||
        (isReadyToDictate && overlayState is not (DictationOverlayState.Processing or DictationOverlayState.Recovering));
}

/// <summary>Paired suggested export filenames (&lt;AppName&gt; YYYY-MM-DD HH-mm) for audio and text (#5001).</summary>
public static class HistoryExportNaming
{
    private static string DefaultStem => Loc.T("Dictation");
    private const int MaximumStemLength = 80;
    private static readonly char[] AdditionalWindowsInvalidChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static string SuggestBaseFileName(DictationHistoryEntry entry, TimeZoneInfo? localTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        string? rawStem = null;
        if (!string.IsNullOrWhiteSpace(entry.TargetAppName))
        {
            rawStem = entry.TargetAppName;
        }
        else if (HistoryPresenter.IsFileTranscription(entry) && !string.IsNullOrWhiteSpace(entry.SourceFilePath))
        {
            rawStem = Path.GetFileNameWithoutExtension(entry.SourceFilePath);
        }

        var stem = SanitizeFileStem(rawStem);
        var zone = localTimeZone ?? TimeZoneInfo.Local;
        var timestamp = TimeZoneInfo.ConvertTime(entry.CreatedAt, zone)
            .ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture);
        return $"{stem} {timestamp}";
    }

    public static string SuggestAudioFileName(DictationHistoryEntry entry, TimeZoneInfo? localTimeZone = null) =>
        $"{SuggestBaseFileName(entry, localTimeZone)}.wav";

    public static string SuggestTextFileName(DictationHistoryEntry entry, TimeZoneInfo? localTimeZone = null) =>
        $"{SuggestBaseFileName(entry, localTimeZone)}.txt";

    internal static string SanitizeFileStem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultStem;
        }

        var platformInvalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = raw.Length <= 256 ? stackalloc char[raw.Length] : new char[raw.Length];
        var length = 0;
        var lastWasSpace = true;

        foreach (var ch in raw)
        {
            var isInvalid = ch < ' '
                || Array.IndexOf(platformInvalid, ch) >= 0
                || Array.IndexOf(AdditionalWindowsInvalidChars, ch) >= 0
                || char.IsWhiteSpace(ch);

            if (isInvalid)
            {
                if (!lastWasSpace)
                {
                    buffer[length++] = ' ';
                    lastWasSpace = true;
                }

                continue;
            }

            buffer[length++] = ch;
            lastWasSpace = false;
        }

        var cleaned = new string(buffer[..length]).Trim(' ', '.');
        if (cleaned.Length > MaximumStemLength)
        {
            cleaned = cleaned[..MaximumStemLength].TrimEnd(' ', '.');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? DefaultStem : cleaned;
    }
}

public sealed record HistorySourceRevealCheck(
    bool Succeeded,
    string? ResolvedPath = null,
    string? ErrorTitle = null,
    string? ErrorMessage = null);

/// <summary>Verifies an imported Transcribed File source still exists before revealing it in Explorer.</summary>
public static class HistorySourceRevealHelper
{
    public static HistorySourceRevealCheck VerifyOriginalFile(string? sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return new HistorySourceRevealCheck(
                Succeeded: false,
                ErrorTitle: Loc.T("Original file unavailable"),
                ErrorMessage: Loc.T("The original audio file path is missing for this transcription."));
        }

        string fullPath;
        try
        {
            var trimmed = sourceFilePath.Trim();
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return Unavailable(Path.GetFileName(trimmed));
            }

            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return Unavailable(null);
        }

        return File.Exists(fullPath)
            ? new HistorySourceRevealCheck(Succeeded: true, ResolvedPath: fullPath)
            : Unavailable(Path.GetFileName(fullPath));
    }

    private static HistorySourceRevealCheck Unavailable(string? fileName)
    {
        var message = string.IsNullOrWhiteSpace(fileName)
            ? Loc.T("The original audio file could not be found on disk. It may have been moved, renamed, or deleted.")
            : Loc.Format("“{0}” could not be found at its original location. It may have been moved, renamed, or deleted.", fileName);
        return new HistorySourceRevealCheck(
            Succeeded: false,
            ErrorTitle: Loc.T("Original file unavailable"),
            ErrorMessage: message);
    }
}

public readonly record struct ExportFileStamp(
    bool Exists,
    long LengthBytes,
    DateTime CreationTimeUtc,
    DateTime LastWriteTimeUtc)
{
    public static ExportFileStamp Capture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return default;
        }

        try
        {
            var info = new FileInfo(path);
            info.Refresh();
            return info.Exists
                ? new ExportFileStamp(true, info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc)
                : default;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return default;
        }
    }
}

public enum HistoryAudioExportOutcome
{
    Succeeded,
    Cancelled,
    AlreadyInProgress,
    RecordingUnavailable,
    SourceChangedDuringExport,
    DestinationMatchesSource,
    DestinationChangedDuringExport,
    WriteFailed,
}

public sealed record HistoryAudioExportResult(
    HistoryAudioExportOutcome Outcome,
    string? DestinationPath = null,
    string? PreservedOriginalBackupPath = null,
    string? ErrorTitle = null,
    string? ErrorMessage = null,
    bool SourceMissingFromArchive = false);

public sealed record HistoryAudioExportHooks(
    Func<Task>? BeforeStageCopyAsync = null,
    Func<Task>? BeforePublishAsync = null,
    Func<string, string, string?, Task>? PublishOverrideAsync = null);

/// <summary>
/// Safe staged audio export workflow for History cards: prevents duplicate concurrent exports per entry,
/// pins local WAV retention while exporting, stages beside the destination, re-checks source and
/// destination stamps before commit, and preserves any displaced original if replacement fails.
/// </summary>
public sealed class HistoryAudioExportWorkflow
{
    private const int CopyBufferBytes = 64 * 1024;
    private readonly object _claimsLock = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _activeClaims = new();

    public bool IsExporting(Guid entryId)
    {
        lock (_claimsLock)
        {
            return _activeClaims.ContainsKey(entryId);
        }
    }

    public bool TryBeginExport(Guid entryId, out ExportClaim? claim)
    {
        if (entryId == Guid.Empty)
        {
            claim = null;
            return false;
        }

        lock (_claimsLock)
        {
            if (_activeClaims.ContainsKey(entryId))
            {
                claim = null;
                return false;
            }

            var cts = new CancellationTokenSource();
            _activeClaims[entryId] = cts;
            claim = new ExportClaim(this, entryId, cts);
            return true;
        }
    }

    public void CancelAll()
    {
        List<CancellationTokenSource> active;
        lock (_claimsLock)
        {
            if (_activeClaims.Count == 0)
            {
                return;
            }

            active = new List<CancellationTokenSource>(_activeClaims.Values);
        }

        foreach (var cts in active)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public static async Task<HistoryAudioExportResult> ExportAdmittedAudioAsync(
        Guid entryId,
        string destinationPath,
        ExportFileStamp approvedDestinationStamp,
        IDictationAudioArchive audioArchive,
        Func<Guid, CancellationToken, Task<DictationHistoryEntry?>> getEntryAsync,
        bool cleanupEmptyPlaceholderOnFailure = false,
        HistoryAudioExportHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioArchive);
        ArgumentNullException.ThrowIfNull(getEntryAsync);

        if (entryId == Guid.Empty || string.IsNullOrWhiteSpace(destinationPath))
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("Audio could not be saved"),
                ErrorMessage: Loc.T("Choose a valid file path before saving the audio recording."));
        }

        string fullDestinationPath;
        string? destinationDirectory;
        try
        {
            fullDestinationPath = Path.GetFullPath(destinationPath);
            destinationDirectory = Path.GetDirectoryName(fullDestinationPath);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("Audio could not be saved"),
                ErrorMessage: Loc.T("That destination path is not valid."));
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("Audio could not be saved"),
                ErrorMessage: Loc.T("Choose a folder inside a valid drive or directory."));
        }

        DictationHistoryEntry? initialEntry;
        try
        {
            initialEntry = await getEntryAsync(entryId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(HistoryAudioExportOutcome.Cancelled);
        }

        if (initialEntry is null || string.IsNullOrWhiteSpace(initialEntry.AudioFileName))
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.RecordingUnavailable,
                ErrorTitle: Loc.T("Recording unavailable"),
                ErrorMessage: Loc.T("This dictation’s audio recording was removed or expired before it could be saved."),
                SourceMissingFromArchive: true);
        }

        using var retentionProtection = audioArchive.BeginExportProtection(initialEntry.AudioFileName);

        var initialSourcePath = audioArchive.ResolveExistingPath(initialEntry.AudioFileName);
        if (string.IsNullOrWhiteSpace(initialSourcePath) || !File.Exists(initialSourcePath))
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.RecordingUnavailable,
                ErrorTitle: Loc.T("Recording unavailable"),
                ErrorMessage: Loc.T("This dictation’s local audio recording is no longer available on this PC."),
                SourceMissingFromArchive: true);
        }

        var fullSourcePath = Path.GetFullPath(initialSourcePath);
        var sourceDirectory = Path.GetDirectoryName(fullSourcePath);
        if (string.Equals(fullSourcePath, fullDestinationPath, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(sourceDirectory) && IsSameOrSubDirectory(sourceDirectory, destinationDirectory)))
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.DestinationMatchesSource,
                ErrorTitle: Loc.T("Choose another save location"),
                ErrorMessage: Loc.T("Cannot save exported audio inside EnviousWispr’s internal recording archive folder."));
        }

        var admittedSourceStamp = ExportFileStamp.Capture(fullSourcePath);
        if (!admittedSourceStamp.Exists)
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.RecordingUnavailable,
                ErrorTitle: Loc.T("Recording unavailable"),
                ErrorMessage: Loc.T("This dictation’s local audio recording is no longer available on this PC."),
                SourceMissingFromArchive: true);
        }

        var stagedPath = Path.Combine(destinationDirectory, $".enviouswispr-audio-{Guid.NewGuid():N}.tmp");
        var backupPath = Path.Combine(destinationDirectory, $".enviouswispr-audio-backup-{Guid.NewGuid():N}.tmp");
        string? preservedFallbackPath = null;

        try
        {
            if (hooks?.BeforeStageCopyAsync is { } beforeStageCopy)
            {
                await beforeStageCopy().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(destinationDirectory);

            await CopyFileToStageAsync(fullSourcePath, stagedPath, cancellationToken).ConfigureAwait(false);

            if (hooks?.BeforePublishAsync is { } beforePublish)
            {
                await beforePublish().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var latestEntry = await getEntryAsync(entryId, cancellationToken).ConfigureAwait(false);
            if (latestEntry is null
                || !string.Equals(latestEntry.AudioFileName, initialEntry.AudioFileName, StringComparison.Ordinal))
            {
                CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.SourceChangedDuringExport,
                    ErrorTitle: Loc.T("Recording no longer available"),
                    ErrorMessage: Loc.T("The dictation or its recording was removed while saving, so nothing was written to your chosen file."),
                    SourceMissingFromArchive: true);
            }

            var currentSourcePath = audioArchive.ResolveExistingPath(latestEntry.AudioFileName);
            var currentSourceStamp = currentSourcePath is null ? default : ExportFileStamp.Capture(currentSourcePath);
            if (!currentSourceStamp.Exists)
            {
                CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.SourceChangedDuringExport,
                    ErrorTitle: Loc.T("Recording no longer available"),
                    ErrorMessage: Loc.T("The local audio recording disappeared while saving, so nothing was written to your chosen file."),
                    SourceMissingFromArchive: true);
            }

            if (currentSourceStamp != admittedSourceStamp)
            {
                CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.SourceChangedDuringExport,
                    ErrorTitle: Loc.T("Recording changed while saving"),
                    ErrorMessage: Loc.T("The local audio recording changed while preparing the file, so the export was stopped without changing your destination."));
            }

            var currentDestStamp = ExportFileStamp.Capture(fullDestinationPath);
            if (currentDestStamp != approvedDestinationStamp)
            {
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.DestinationChangedDuringExport,
                    ErrorTitle: Loc.T("Destination file changed"),
                    ErrorMessage: Loc.T("Another change happened at that location while preparing the audio file, so EnviousWispr left the existing file untouched."));
            }

            var preservedBackupPath = await CommitStagedAudioAsync(
                stagedPath,
                fullDestinationPath,
                backupPath,
                approvedDestinationStamp,
                hooks).ConfigureAwait(false);
            if (preservedBackupPath.Failed)
            {
                preservedFallbackPath = preservedBackupPath.PreservedFallbackPath;
                CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.WriteFailed,
                    PreservedOriginalBackupPath: preservedFallbackPath,
                    ErrorTitle: Loc.T("Audio could not be saved"),
                    ErrorMessage: preservedFallbackPath is { } preserved
                        ? Loc.Format("Windows could not replace the chosen file. The previous file could not be restored automatically and was kept beside it as “{0}”.", Path.GetFileName(preserved))
                        : Loc.T("Windows could not write the audio file to that location. Any existing file there was left intact."));
            }

            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.Succeeded,
                DestinationPath: fullDestinationPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(HistoryAudioExportOutcome.Cancelled);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("Audio could not be saved"),
                ErrorMessage: Loc.T("Windows could not read or write the audio file at that location. Choose another folder and try again."));
        }
        finally
        {
            TryDeleteSilent(stagedPath);
            if (!string.Equals(preservedFallbackPath, backupPath, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteSilent(backupPath);
            }
        }
    }

    private void ReleaseClaim(Guid entryId, CancellationTokenSource cts)
    {
        lock (_claimsLock)
        {
            if (_activeClaims.TryGetValue(entryId, out var current) && ReferenceEquals(current, cts))
            {
                _activeClaims.Remove(entryId);
            }
        }

        cts.Dispose();
    }

    private static async Task CopyFileToStageAsync(
        string sourcePath,
        string stagedPath,
        CancellationToken cancellationToken)
    {
        await using var sourceStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            CopyBufferBytes,
            useAsync: true);
        await using var destStream = new FileStream(
            stagedPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            CopyBufferBytes,
            useAsync: true);

        await sourceStream.CopyToAsync(destStream, CopyBufferBytes, cancellationToken).ConfigureAwait(false);
        await destStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(bool Failed, string? PreservedFallbackPath)> CommitStagedAudioAsync(
        string stagedPath,
        string fullDestinationPath,
        string backupPath,
        ExportFileStamp approvedDestinationStamp,
        HistoryAudioExportHooks? hooks)
    {
        try
        {
            if (hooks?.PublishOverrideAsync is { } publishOverride)
            {
                await publishOverride(
                    stagedPath,
                    fullDestinationPath,
                    approvedDestinationStamp.Exists ? backupPath : null).ConfigureAwait(false);
            }
            else if (!approvedDestinationStamp.Exists)
            {
                File.Move(stagedPath, fullDestinationPath, overwrite: false);
            }
            else if (approvedDestinationStamp.LengthBytes == 0)
            {
                File.Move(stagedPath, fullDestinationPath, overwrite: true);
            }
            else
            {
                File.Replace(stagedPath, fullDestinationPath, backupPath, ignoreMetadataErrors: true);
                TryDeleteSilent(backupPath);
            }

            return (Failed: false, PreservedFallbackPath: null);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            string? preservedFallback = null;
            if (File.Exists(backupPath))
            {
                if (approvedDestinationStamp.LengthBytes == 0)
                {
                    TryDeleteSilent(backupPath);
                }
                else
                {
                    preservedFallback = RestoreOrPreserveDisplacedOriginal(backupPath, fullDestinationPath);
                }
            }

            return (Failed: true, PreservedFallbackPath: preservedFallback);
        }
    }

    private static bool IsSameOrSubDirectory(string parentDirectory, string candidateDirectory)
    {
        var normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDirectory));
        if (string.Equals(normalizedParent, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedParent + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? RestoreOrPreserveDisplacedOriginal(string backupPath, string fullDestinationPath)
    {
        if (!File.Exists(fullDestinationPath))
        {
            try
            {
                File.Move(backupPath, fullDestinationPath, overwrite: false);
                return null;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        var directory = Path.GetDirectoryName(fullDestinationPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return File.Exists(backupPath) ? backupPath : null;
        }

        var stem = Path.GetFileNameWithoutExtension(fullDestinationPath);
        var ext = Path.GetExtension(fullDestinationPath);
        for (var index = 1; index <= 99; index++)
        {
            var suffix = index == 1 ? "original" : $"original {index}";
            var candidate = Path.Combine(directory, $"{stem} ({suffix}){ext}");
            if (File.Exists(candidate))
            {
                continue;
            }

            try
            {
                File.Move(backupPath, candidate, overwrite: false);
                return candidate;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        return File.Exists(backupPath) ? backupPath : null;
    }

    private static void CleanupPlaceholderIfApprovedEmpty(
        string fullDestinationPath,
        ExportFileStamp approvedDestinationStamp,
        bool cleanupEmptyPlaceholderOnFailure)
    {
        if (!cleanupEmptyPlaceholderOnFailure
            || !approvedDestinationStamp.Exists
            || approvedDestinationStamp.LengthBytes != 0)
        {
            return;
        }

        if (ExportFileStamp.Capture(fullDestinationPath) == approvedDestinationStamp)
        {
            TryDeleteSilent(fullDestinationPath);
        }
    }

    private static void TryDeleteSilent(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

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

    internal static Task<(bool Failed, string? PreservedFallbackPath)> CommitStagedReplacementAsync(
        string stagedPath,
        string fullDestinationPath,
        string backupPath,
        ExportFileStamp approvedDestinationStamp,
        HistoryAudioExportHooks? hooks = null) =>
        CommitStagedAudioAsync(stagedPath, fullDestinationPath, backupPath, approvedDestinationStamp, hooks);

    internal static void CleanupEmptyPlaceholder(
        string fullDestinationPath,
        ExportFileStamp approvedDestinationStamp,
        bool cleanupEmptyPlaceholderOnFailure) =>
        CleanupPlaceholderIfApprovedEmpty(fullDestinationPath, approvedDestinationStamp, cleanupEmptyPlaceholderOnFailure);

    internal static void DeleteTempQuietly(string path) => TryDeleteSilent(path);

    public sealed class ExportClaim : IDisposable
    {
        private readonly HistoryAudioExportWorkflow _owner;
        private readonly Guid _entryId;
        private readonly CancellationTokenSource _cts;
        private int _disposed;

        internal ExportClaim(HistoryAudioExportWorkflow owner, Guid entryId, CancellationTokenSource cts)
        {
            _owner = owner;
            _entryId = entryId;
            _cts = cts;
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.ReleaseClaim(_entryId, _cts);
            }
        }
    }
}

/// <summary>
/// Safe staged file export helper shared by subtitle/text exports: stages beside destination, checks
/// destination stamps before commit, preserves displaced originals, and cleans empty placeholders.
/// </summary>
public static class StagedTextExportWorkflow
{
    public static async Task<HistoryAudioExportResult> WriteStagedBytesAsync(
        string destinationPath,
        ExportFileStamp approvedDestinationStamp,
        byte[] payloadBytes,
        bool cleanupEmptyPlaceholderOnFailure = true,
        HistoryAudioExportHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payloadBytes);

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("File could not be saved"),
                ErrorMessage: Loc.T("Choose a valid file path before saving."));
        }

        string fullDestinationPath;
        string? destinationDirectory;
        try
        {
            fullDestinationPath = Path.GetFullPath(destinationPath);
            destinationDirectory = Path.GetDirectoryName(fullDestinationPath);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("File could not be saved"),
                ErrorMessage: Loc.T("That destination path is not valid."));
        }

        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("File could not be saved"),
                ErrorMessage: Loc.T("Choose a folder inside a valid drive or directory."));
        }

        var stagedPath = Path.Combine(destinationDirectory, $".enviouswispr-export-{Guid.NewGuid():N}.tmp");
        var backupPath = Path.Combine(destinationDirectory, $".enviouswispr-export-backup-{Guid.NewGuid():N}.tmp");
        string? preservedFallbackPath = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(destinationDirectory);

            await File.WriteAllBytesAsync(stagedPath, payloadBytes, cancellationToken).ConfigureAwait(false);

            if (hooks?.BeforePublishAsync is { } beforePublish)
            {
                await beforePublish().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var currentDestStamp = ExportFileStamp.Capture(fullDestinationPath);
            if (currentDestStamp != approvedDestinationStamp)
            {
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.DestinationChangedDuringExport,
                    ErrorTitle: Loc.T("Destination file changed"),
                    ErrorMessage: Loc.T("Another change happened at that location while preparing the file, so EnviousWispr left the existing file untouched."));
            }

            var (failed, fallback) = await HistoryAudioExportWorkflow.CommitStagedReplacementAsync(
                stagedPath,
                fullDestinationPath,
                backupPath,
                approvedDestinationStamp,
                hooks).ConfigureAwait(false);
            if (failed)
            {
                preservedFallbackPath = fallback;
                HistoryAudioExportWorkflow.CleanupEmptyPlaceholder(
                    fullDestinationPath,
                    approvedDestinationStamp,
                    cleanupEmptyPlaceholderOnFailure);
                return new HistoryAudioExportResult(
                    HistoryAudioExportOutcome.WriteFailed,
                    PreservedOriginalBackupPath: preservedFallbackPath,
                    ErrorTitle: Loc.T("File could not be saved"),
                    ErrorMessage: preservedFallbackPath is { } preserved
                        ? Loc.Format("Windows could not replace the chosen file. The previous file could not be restored automatically and was kept beside it as “{0}”.", Path.GetFileName(preserved))
                        : Loc.T("Windows could not write the file to that location. Any existing file there was left intact."));
            }

            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.Succeeded,
                DestinationPath: fullDestinationPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            HistoryAudioExportWorkflow.CleanupEmptyPlaceholder(
                fullDestinationPath,
                approvedDestinationStamp,
                cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(HistoryAudioExportOutcome.Cancelled);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            HistoryAudioExportWorkflow.CleanupEmptyPlaceholder(
                fullDestinationPath,
                approvedDestinationStamp,
                cleanupEmptyPlaceholderOnFailure);
            return new HistoryAudioExportResult(
                HistoryAudioExportOutcome.WriteFailed,
                ErrorTitle: Loc.T("File could not be saved"),
                ErrorMessage: Loc.T("Windows could not write the file at that location. Choose another folder and try again."));
        }
        finally
        {
            HistoryAudioExportWorkflow.DeleteTempQuietly(stagedPath);
            if (!string.Equals(preservedFallbackPath, backupPath, StringComparison.OrdinalIgnoreCase))
            {
                HistoryAudioExportWorkflow.DeleteTempQuietly(backupPath);
            }
        }
    }
}
