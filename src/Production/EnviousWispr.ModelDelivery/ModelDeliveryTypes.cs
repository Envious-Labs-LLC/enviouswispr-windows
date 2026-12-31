using EnviousWispr.Core.Localization;

namespace EnviousWispr.ModelDelivery;

public enum ModelDeliveryFailure
{
    None,
    InvalidManifest,
    UntrustedManifest,
    UnsupportedManifest,
    AppVersionTooOld,
    InsufficientDisk,
    NetworkUnavailable,
    SourceRejected,
    IntegrityMismatch,
    StorageUnavailable,
    VersionNotInstalled,
    Cancelled,
    ProxySignInRefused,
    FilesInUse,
}

public enum ModelDeliveryEventCode
{
    ManifestAccepted,
    DownloadStarted,
    DownloadResumed,
    SourceFailed,
    ArtifactVerified,
    ModelAdmitted,
    ModelActivated,
    ModelRemoved,
    CleanupCompleted,
    OperationFailed,
    OperationCancelled,

    /// <summary>Bytes were arriving and stopped; the download is asking again.</summary>
    ConnectionLost,

    /// <summary>Bytes arrive again after <see cref="ConnectionLost"/>.</summary>
    ConnectionRestored,
}

/// <summary>Words a download shows wherever it is drawn: first-run setup and Settings.</summary>
public static class ModelDownloadWords
{
    /// <summary>Bytes stopped arriving and are being asked for again.</summary>
    public static string ConnectionLost => Loc.T("Connection lost. Trying again\u2026");

    /// <summary>Stopped by the person; what arrived is kept. The macOS sentence.</summary>
    public static string Paused => Loc.T("Download paused. It will pick up where it stopped.");

    /// <summary>Every byte is here and the files are being put together and checked. The macOS words.</summary>
    public static string Checking => Loc.T("Checking the download");

    /// <summary>
    /// The step is named from this size up: the smallest model that is, Cohere Small, is 368 MB. Measured: 2.3 s
    /// for Cohere Large (1.4 GB) on a fast disk. By size, not by a timer: the words change once, and never back.
    /// </summary>
    public const long CheckNamedFromBytes = 300L * 1024 * 1024;

    public static bool IsChecking(long completedBytes, long totalBytes) =>
        totalBytes >= CheckNamedFromBytes && completedBytes >= totalBytes;
}

public sealed record ModelDeliveryEvent(
    DateTimeOffset Timestamp,
    ModelDeliveryEventCode Code,
    ModelDeliveryFailure Failure = ModelDeliveryFailure.None,
    long? CompletedBytes = null,
    long? TotalBytes = null);

public interface IModelDeliveryObserver
{
    void Observe(ModelDeliveryEvent deliveryEvent);
}

public sealed class NullModelDeliveryObserver : IModelDeliveryObserver
{
    public static NullModelDeliveryObserver Instance { get; } = new();

    private NullModelDeliveryObserver()
    {
    }

    public void Observe(ModelDeliveryEvent deliveryEvent)
    {
    }
}

public sealed record ModelDeliveryResult(
    bool Succeeded,
    ModelDeliveryFailure Failure = ModelDeliveryFailure.None,
    InstalledModelVersion? Installed = null,
    long RequiredBytes = 0,
    long AvailableBytes = 0);

public sealed record InstalledModelVersion(
    string ModelId,
    string Version,
    string ManifestDigest,
    string DirectoryPath,
    ModelLicenseNotice License);

public interface IDiskSpaceProbe
{
    long GetAvailableBytes(string path);
}

public sealed class WindowsDiskSpaceProbe : IDiskSpaceProbe
{
    public long GetAvailableBytes(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new IOException("The model store does not have a filesystem root.");
        }

        return new DriveInfo(root).AvailableFreeSpace;
    }
}

/// <param name="RequestTimeout">
/// How long a source may stay silent, before its reply or between two pieces of it, before the connection is
/// dropped and asked for again. A dead connection often never comes back by itself (#36).
/// </param>
/// <param name="LostLinePatience">
/// How long a run keeps asking after bytes stopped arriving, beyond its ordinary tries, counted while it is
/// trying. Ref: <see cref="DownloadPatience"/>.
/// </param>
public sealed record ModelDeliveryOptions(
    long DiskReserveBytes = 256L * 1024 * 1024,
    int MaximumAttemptsPerSource = 4,
    TimeSpan? RequestTimeout = null,
    Func<int, TimeSpan>? RetryDelay = null,
    TimeSpan? LostLinePatience = null,
    TimeProvider? Time = null)
{
    /// <summary><see cref="RequestTimeout"/>, or what it is when not given.</summary>
    public TimeSpan SilenceLimit => RequestTimeout ?? TimeSpan.FromSeconds(15);

    /// <summary><see cref="LostLinePatience"/>, or what it is when not given.</summary>
    public TimeSpan LostLineLimit => LostLinePatience ?? TimeSpan.FromSeconds(60);

    internal TimeProvider Clock => Time ?? TimeProvider.System;

    internal TimeSpan DelayForAttempt(int retryNumber) => RetryDelay?.Invoke(retryNumber) ??
        TimeSpan.FromMilliseconds(Random.Shared.NextDouble() *
            Math.Min(8000, 1000 * Math.Pow(2, Math.Max(0, retryNumber - 1))));
}
