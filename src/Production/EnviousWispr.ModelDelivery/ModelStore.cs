using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace EnviousWispr.ModelDelivery;

public sealed class ModelStore
{
    public const int DefaultMaxConcurrentDownloads = 4;
    internal const string ManifestFileName = ".model-manifest.json";
    internal const string LicenseFileName = ".license-notice.txt";
    internal const string ActiveFileName = "active.json";
    internal const string LockFileName = ".delivery.lock";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> StoreLocks =
        new(StringComparer.OrdinalIgnoreCase);
    // One hash of a folder at a time, so callers that arrive together share the first one's marker.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CheckLocks =
        new(StringComparer.OrdinalIgnoreCase);
    // What each folder looked like the last time a load failure had it hashed again (#530).
    private static readonly ConcurrentDictionary<string, string> Rechecked =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _rootDirectory;
    private readonly HttpClient _httpClient;
    private readonly ArtifactDownloader _downloader;
    private readonly ModelManifestVerifier _verifier;
    private readonly IDiskSpaceProbe _diskSpaceProbe;
    private readonly IModelDeliveryObserver _observer;
    private readonly ModelDeliveryOptions _options;
    private readonly Version _appVersion;
    private readonly int _maxConcurrentDownloads;

    public ModelStore(
        string rootDirectory,
        HttpClient httpClient,
        ModelManifestVerifier verifier,
        Version appVersion,
        IDiskSpaceProbe? diskSpaceProbe = null,
        IModelDeliveryObserver? observer = null,
        ModelDeliveryOptions? options = null)
        : this(
            rootDirectory,
            httpClient,
            verifier,
            appVersion,
            diskSpaceProbe,
            observer,
            options,
            DefaultMaxConcurrentDownloads)
    {
    }

    internal ModelStore(
        string rootDirectory,
        HttpClient httpClient,
        ModelManifestVerifier verifier,
        Version appVersion,
        IDiskSpaceProbe? diskSpaceProbe,
        IModelDeliveryObserver? observer,
        ModelDeliveryOptions? options,
        int maxConcurrentDownloads)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(appVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentDownloads, 1);

        _rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        _httpClient = httpClient;
        _verifier = verifier;
        _appVersion = appVersion;
        _diskSpaceProbe = diskSpaceProbe ?? new WindowsDiskSpaceProbe();
        _observer = observer ?? NullModelDeliveryObserver.Instance;
        _options = options ?? new ModelDeliveryOptions();
        _maxConcurrentDownloads = maxConcurrentDownloads;
        if (_options.DiskReserveBytes < 0 || _options.MaximumAttemptsPerSource is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        // THE TRANSFER LIVES BESIDE THE STORE, NOT IN IT. The transport makes one attempt against one
        // source; the downloader decides sources, attempts, delays and what a failure means for the
        // artifact; the store keeps the lock, the staging admission, activation, migration and cleanup.
        _downloader = new ArtifactDownloader(
            new ArtifactDownloadTransport(httpClient, _options.SilenceLimit, _observer),
            _options,
            _observer);
    }

    public async Task<ModelDeliveryResult> InstallAsync(
        ReadOnlyMemory<byte> signedManifestEnvelope,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        var verification = _verifier.Verify(signedManifestEnvelope.Span);
        if (!verification.Succeeded)
        {
            return Fail(MapVerificationFailure(verification.Status));
        }

        return await InstallAsync(verification.Manifest!, activate, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ModelDeliveryResult> InstallAsync(
        VerifiedModelManifest manifest,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var currentVerification = _verifier.Reverify(manifest);
        if (!currentVerification.Succeeded)
        {
            return Fail(MapVerificationFailure(currentVerification.Status));
        }

        manifest = currentVerification.Manifest!;
        if (!Version.TryParse(manifest.Payload.MinimumAppVersion, out var minimumVersion) ||
            _appVersion < minimumVersion)
        {
            return Fail(ModelDeliveryFailure.AppVersionTooOld);
        }

        _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ManifestAccepted));
        var gate = StoreLocks.GetOrAdd(LockKey(manifest.Payload.ModelId), _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }

        try
        {
            await using var processLock = await AcquireProcessLockAsync(
                manifest.Payload.ModelId,
                cancellationToken).ConfigureAwait(false);
            return await InstallUnderLockAsync(manifest, activate, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException failure)
        {
            return WriteFailed(failure, manifest);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ModelDeliveryResult> MigrateLegacyAsync(
        ReadOnlyMemory<byte> signedManifestEnvelope,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        var verification = _verifier.Verify(signedManifestEnvelope.Span);
        if (!verification.Succeeded)
        {
            return Fail(MapVerificationFailure(verification.Status));
        }

        var manifest = verification.Manifest!;
        if (!Version.TryParse(manifest.Payload.MinimumAppVersion, out var minimumVersion) ||
            _appVersion < minimumVersion)
        {
            return Fail(ModelDeliveryFailure.AppVersionTooOld);
        }

        var gate = StoreLocks.GetOrAdd(LockKey(manifest.Payload.ModelId), _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }

        try
        {
            await using var processLock = await AcquireProcessLockAsync(
                manifest.Payload.ModelId,
                cancellationToken).ConfigureAwait(false);
            var modelRoot = ModelRoot(manifest.Payload.ModelId);
            foreach (var artifact in manifest.Payload.Files)
            {
                var legacyPath = DeliveryFiles.SafeCombine(modelRoot, artifact.RelativePath);
                if (!await DeliveryFiles.MatchesAsync(legacyPath, artifact, cancellationToken).ConfigureAwait(false))
                {
                    return Fail(ModelDeliveryFailure.IntegrityMismatch);
                }
            }

            var required = manifest.Payload.Files.Sum(file => file.SizeBytes);
            var available = _diskSpaceProbe.GetAvailableBytes(_rootDirectory);
            if (!HasSufficientDisk(required, available))
            {
                return Fail(ModelDeliveryFailure.InsufficientDisk, RoomNeeded(required), available);
            }

            var staging = StagingDirectory(manifest);
            RecreateDirectory(staging);
            foreach (var artifact in manifest.Payload.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = DeliveryFiles.SafeCombine(modelRoot, artifact.RelativePath);
                var destination = DeliveryFiles.SafeCombine(staging, artifact.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await CopyFileAsync(source, destination, cancellationToken).ConfigureAwait(false);
            }

            var admitted = await AdmitAsync(manifest, staging, activate, cancellationToken)
                .ConfigureAwait(false);
            if (!admitted.Succeeded)
            {
                return admitted;
            }

            foreach (var artifact in manifest.Payload.Files)
            {
                File.Delete(DeliveryFiles.SafeCombine(modelRoot, artifact.RelativePath));
            }

            RemoveEmptyLegacyDirectories(modelRoot, manifest.Payload.Files);
            return admitted;
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException failure)
        {
            return WriteFailed(failure, manifest);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ModelDeliveryResult> ActivateAsync(
        string modelId,
        string version,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(modelId, version);
        var gate = StoreLocks.GetOrAdd(LockKey(modelId), _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            await using var processLock = await AcquireProcessLockAsync(modelId, cancellationToken)
                .ConfigureAwait(false);
            var candidates = VersionDirectories(modelId, version);
            foreach (var candidate in candidates.OrderByDescending(path => path, StringComparer.Ordinal))
            {
                var installed = await VerifyInstalledDirectoryAsync(candidate, hashEveryFile: true, cancellationToken)
                    .ConfigureAwait(false);
                if (installed is not null)
                {
                    await WriteActivePointerAsync(installed, cancellationToken).ConfigureAwait(false);
                    _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ModelActivated));
                    return new(true, Installed: installed);
                }
            }

            return Fail(ModelDeliveryFailure.VersionNotInstalled);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
            }
        }
    }

    public Task<ModelDeliveryResult> OpenActiveOfflineAsync(
        string modelId,
        CancellationToken cancellationToken = default) =>
        OpenActiveAsync(modelId, hashEveryFile: false, cancellationToken);

    /// <summary>The active version with every byte hashed, for a step that cannot be undone.</summary>
    internal Task<ModelDeliveryResult> OpenActiveHashedAsync(
        string modelId,
        CancellationToken cancellationToken = default) =>
        OpenActiveAsync(modelId, hashEveryFile: true, cancellationToken);

    /// <summary>
    /// Hashes an installed version in full after it failed to load, whatever its marker says.
    /// </summary>
    /// <returns>
    /// True only when this call hashed it and found it damaged. False when it is sound, when the folder
    /// is not one the store installed, or when it has already been hashed for these same files.
    /// </returns>
    /// <remarks>
    /// ONCE PER FOLDER UNTIL A FILE CHANGES. A load also fails for reasons that have nothing to do with
    /// the files, and an engine that keeps failing must not read gigabytes on every press.
    /// </remarks>
    public async Task<bool> RecheckAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullPath = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        if (!fullPath.StartsWith(_rootDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(fullPath, ManifestFileName)))
        {
            return false;
        }

        try
        {
            var state = string.Join(
                '|',
                Directory.GetFiles(fullPath, "*", SearchOption.AllDirectories)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Select(path => new FileInfo(path))
                    .Select(file => $"{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}"));
            if (Rechecked.TryGetValue(fullPath, out var seen) && seen == state)
            {
                return false;
            }

            var sound = await VerifyInstalledDirectoryAsync(fullPath, hashEveryFile: true, cancellationToken)
                .ConfigureAwait(false) is not null;
            Rechecked[fullPath] = state;
            return !sound;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file a worker still holds says nothing about its bytes; a later failure asks again.
            return false;
        }
    }

    private async Task<ModelDeliveryResult> OpenActiveAsync(
        string modelId,
        bool hashEveryFile,
        CancellationToken cancellationToken)
    {
        ValidateIdentity(modelId, "0.0.0");
        try
        {
            var pointerPath = Path.Combine(ModelRoot(modelId), ActiveFileName);
            if (!File.Exists(pointerPath))
            {
                return Fail(ModelDeliveryFailure.VersionNotInstalled);
            }

            var pointer = JsonSerializer.Deserialize<ActiveModelPointer>(
                await File.ReadAllBytesAsync(pointerPath, cancellationToken).ConfigureAwait(false),
                JsonOptions);
            if (pointer is null ||
                pointer.SchemaVersion != 1 ||
                !string.Equals(pointer.ModelId, modelId, StringComparison.Ordinal) ||
                !ModelManifestVerifier.IsSemanticVersion(pointer.Version) ||
                !ModelManifestVerifier.IsManifestDigest(pointer.ManifestDigest))
            {
                return Fail(ModelDeliveryFailure.IntegrityMismatch);
            }

            var directory = FinalDirectory(pointer.ModelId, pointer.Version, pointer.ManifestDigest);
            var installed = await VerifyInstalledDirectoryAsync(directory, hashEveryFile, cancellationToken)
                .ConfigureAwait(false);
            return installed is null ||
                !string.Equals(installed.ManifestDigest, pointer.ManifestDigest, StringComparison.Ordinal)
                    ? Fail(ModelDeliveryFailure.IntegrityMismatch)
                    : new ModelDeliveryResult(true, Installed: installed);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (JsonException)
        {
            return Fail(ModelDeliveryFailure.IntegrityMismatch);
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
    }

    public async Task<IReadOnlyList<InstalledModelVersion>> ListInstalledAsync(
        string? modelId = null,
        CancellationToken cancellationToken = default)
    {
        if (modelId is not null)
        {
            ValidateIdentity(modelId, "0.0.0");
        }

        var installed = new List<InstalledModelVersion>();
        try
        {
            if (!Directory.Exists(_rootDirectory))
            {
                return installed;
            }

            var modelRoots = modelId is null
                ? Directory.GetDirectories(_rootDirectory)
                    .Where(path => ModelManifestVerifier.IsSafeModelId(Path.GetFileName(path)))
                    .ToArray()
                : [ModelRoot(modelId)];
            foreach (var modelRoot in modelRoots)
            {
                var versionsRoot = Path.Combine(modelRoot, "versions");
                if (!Directory.Exists(versionsRoot))
                {
                    continue;
                }

                foreach (var versionDirectory in Directory.GetDirectories(versionsRoot))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var digestDirectory in Directory.GetDirectories(versionDirectory))
                    {
                        var candidate = await VerifyInstalledDirectoryAsync(
                            digestDirectory,
                            hashEveryFile: false,
                            cancellationToken).ConfigureAwait(false);
                        if (candidate is not null)
                        {
                            installed.Add(candidate);
                        }
                    }
                }
            }

            return installed
                .OrderBy(item => item.ModelId, StringComparer.Ordinal)
                .ThenBy(item => item.Version, StringComparer.Ordinal)
                .ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    public async Task<ModelDeliveryResult> RemoveVersionAsync(
        string modelId,
        string version,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(modelId, version);
        var gate = StoreLocks.GetOrAdd(LockKey(modelId), _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            await using var processLock = await AcquireProcessLockAsync(modelId, cancellationToken)
                .ConfigureAwait(false);
            var modelRoot = ModelRoot(modelId);
            var versionRoot = Path.Combine(modelRoot, "versions", version);
            if (!Directory.Exists(versionRoot))
            {
                return Fail(ModelDeliveryFailure.VersionNotInstalled);
            }

            EnsureDirectoryUnlocked(versionRoot, cancellationToken);

            Directory.Delete(versionRoot, recursive: true);
            DeleteMarkers(modelId, $"{version}-*.json");

            var activePath = Path.Combine(modelRoot, ActiveFileName);
            if (File.Exists(activePath))
            {
                var pointer = JsonSerializer.Deserialize<ActiveModelPointer>(
                    await File.ReadAllBytesAsync(activePath, cancellationToken).ConfigureAwait(false),
                    JsonOptions);
                if (string.Equals(pointer?.Version, version, StringComparison.Ordinal))
                {
                    File.Delete(activePath);
                }
            }

            _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ModelRemoved));
            return new(true);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
            }
        }
    }

    public async Task<ModelDeliveryResult> CleanupAsync(
        string modelId,
        int inactiveVersionsToKeep = 1,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(modelId, "0.0.0");
        ArgumentOutOfRangeException.ThrowIfNegative(inactiveVersionsToKeep);

        var gate = StoreLocks.GetOrAdd(LockKey(modelId), _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            await using var processLock = await AcquireProcessLockAsync(modelId, cancellationToken)
                .ConfigureAwait(false);
            var modelRoot = ModelRoot(modelId);
            var stagingRoot = Path.Combine(modelRoot, ".staging");
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }

            string? activeVersion = null;
            var activePath = Path.Combine(modelRoot, ActiveFileName);
            if (File.Exists(activePath))
            {
                var pointer = JsonSerializer.Deserialize<ActiveModelPointer>(
                    await File.ReadAllBytesAsync(activePath, cancellationToken).ConfigureAwait(false),
                    JsonOptions);
                activeVersion = pointer?.Version;
            }

            var versionsRoot = Path.Combine(modelRoot, "versions");
            if (Directory.Exists(versionsRoot))
            {
                string? activeDigest = null;
                if (File.Exists(activePath))
                {
                    var pointer = JsonSerializer.Deserialize<ActiveModelPointer>(
                        await File.ReadAllBytesAsync(activePath, cancellationToken).ConfigureAwait(false),
                        JsonOptions);
                    activeDigest = pointer?.ManifestDigest;
                }

                var inactive = Directory.GetDirectories(versionsRoot)
                    .SelectMany(Directory.GetDirectories)
                    .Where(path =>
                        !string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), activeVersion, StringComparison.Ordinal) ||
                        !string.Equals(Path.GetFileName(path), activeDigest, StringComparison.Ordinal))
                    .OrderByDescending(path => Directory.GetLastWriteTimeUtc(path))
                    .Skip(inactiveVersionsToKeep)
                    .ToArray();
                foreach (var path in inactive)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureDirectoryUnlocked(path, cancellationToken);
                    Directory.Delete(path, recursive: true);
                    DeleteMarkers(modelId, $"{Path.GetFileName(Path.GetDirectoryName(path))}-{Path.GetFileName(path)}.json");
                }

                foreach (var versionDirectory in Directory.GetDirectories(versionsRoot))
                {
                    if (!Directory.EnumerateFileSystemEntries(versionDirectory).Any())
                    {
                        Directory.Delete(versionDirectory);
                    }
                }
            }

            _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.CleanupCompleted));
            return new(true);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        catch (IOException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
            }
        }
    }

    private async Task<ModelDeliveryResult> InstallUnderLockAsync(
        VerifiedModelManifest manifest,
        bool activate,
        CancellationToken cancellationToken)
    {
        var finalDirectory = FinalDirectory(
            manifest.Payload.ModelId,
            manifest.Payload.Version,
            manifest.ManifestDigest);
        if (Directory.Exists(finalDirectory))
        {
            var existing = await VerifyInstalledDirectoryAsync(finalDirectory, hashEveryFile: true, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                if (activate)
                {
                    await WriteActivePointerAsync(existing, cancellationToken).ConfigureAwait(false);
                }

                return new(true, Installed: existing);
            }

            Directory.Delete(finalDirectory, recursive: true);
            CheckedMarker.Delete(MarkerPath(
                manifest.Payload.ModelId, manifest.Payload.Version, manifest.ManifestDigest));
        }

        var staging = StagingDirectory(manifest);
        Directory.CreateDirectory(staging);
        var requiredBytes = RemainingBytes(manifest, staging);
        var availableBytes = _diskSpaceProbe.GetAvailableBytes(_rootDirectory);
        if (!HasSufficientDisk(requiredBytes, availableBytes))
        {
            return Fail(ModelDeliveryFailure.InsufficientDisk, RoomNeeded(requiredBytes), availableBytes);
        }

        long completedBytes = 0;
        var totalBytes = manifest.Payload.Files.Sum(file => file.SizeBytes);
        // The file that comes in parts goes last: its join then falls after the last byte, where the progress says
        // it is being checked, and not as a silent pause partway (#755).
        var nonSharded = manifest.Payload.Files.Where(file => !file.IsSharded).ToArray();
        var sharded = manifest.Payload.Files.Where(file => file.IsSharded).ToArray();

        ArtifactDownloader.PatienceCoordinator patience;
        ArtifactDownloader shardedDownloader;
        if (nonSharded.Length <= 1 || _maxConcurrentDownloads <= 1)
        {
            patience = _downloader.NewPatienceCoordinator();
            shardedDownloader = _downloader;
            foreach (var artifact in nonSharded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var downloaded = await _downloader.DownloadArtifactAsync(
                    staging,
                    artifact,
                    completedBytes,
                    totalBytes,
                    patience,
                    cancellationToken).ConfigureAwait(false);
                if (!downloaded.Succeeded)
                {
                    return downloaded;
                }

                completedBytes += artifact.SizeBytes;
            }
        }
        else
        {
            var serializedObserver = new SerializedModelDeliveryObserver(_observer);
            // One for the whole install: a line that drops between two files is the same dropped line.
            patience = new ArtifactDownloader.PatienceCoordinator(
                new DownloadPatience(_options.Clock, _options.LostLineLimit, serializedObserver));
            shardedDownloader = new ArtifactDownloader(
                new ArtifactDownloadTransport(_httpClient, _options.SilenceLimit, serializedObserver),
                _options,
                serializedObserver);
            var concurrentFailure = await DownloadNonShardedConcurrentlyAsync(
                staging,
                nonSharded,
                totalBytes,
                patience,
                serializedObserver,
                cancellationToken).ConfigureAwait(false);
            if (concurrentFailure is not null)
            {
                return concurrentFailure;
            }

            completedBytes = nonSharded.Sum(file => file.SizeBytes);
        }

        foreach (var artifact in sharded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var downloaded = await shardedDownloader.DownloadArtifactAsync(
                staging,
                artifact,
                completedBytes,
                totalBytes,
                patience,
                cancellationToken).ConfigureAwait(false);
            if (!downloaded.Succeeded)
            {
                return downloaded;
            }

            completedBytes += artifact.SizeBytes;
        }

        return await AdmitAsync(manifest, staging, activate, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ModelDeliveryResult?> DownloadNonShardedConcurrentlyAsync(
        string staging,
        ModelArtifact[] nonSharded,
        long totalBytes,
        ArtifactDownloader.PatienceCoordinator patience,
        IModelDeliveryObserver observer,
        CancellationToken cancellationToken)
    {
        var aggregator = new BatchProgressAggregator(nonSharded.Length, totalBytes, observer);
        var pending = new List<int>(nonSharded.Length);
        for (var i = 0; i < nonSharded.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifact = nonSharded[i];
            var finalPath = DeliveryFiles.SafeCombine(staging, artifact.RelativePath);
            if (File.Exists(finalPath) &&
                await DeliveryFiles.MatchesAsync(finalPath, artifact, cancellationToken).ConfigureAwait(false))
            {
                aggregator.MarkCompleted(i, artifact.SizeBytes);
            }
            else
            {
                pending.Add(i);
            }
        }

        if (pending.Count == 0)
        {
            return null;
        }

        var (failure, exception, deferredNetworkFailures) = await RunConcurrentWaveAsync(
            staging,
            nonSharded,
            pending,
            totalBytes,
            patience,
            aggregator,
            allowDeferNetworkFailureBeforeBytesSeen: true,
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        if (failure is not null)
        {
            return failure;
        }

        if (deferredNetworkFailures.Count > 0)
        {
            if (!patience.HasSeenBytes)
            {
                return deferredNetworkFailures[0].Result;
            }

            // A sibling file delivered bytes while these slots had not yet observed any, so re-run them
            // now that shared lost-line patience is armed.
            var retryIndices = deferredNetworkFailures.Select(item => item.SlotIndex).ToList();
            var retryWave = await RunConcurrentWaveAsync(
                staging,
                nonSharded,
                retryIndices,
                totalBytes,
                patience,
                aggregator,
                allowDeferNetworkFailureBeforeBytesSeen: false,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (retryWave.Exception is not null)
            {
                ExceptionDispatchInfo.Capture(retryWave.Exception).Throw();
            }

            if (retryWave.Failure is not null)
            {
                return retryWave.Failure;
            }
        }

        return null;
    }

    private async Task<(
        ModelDeliveryResult? Failure,
        Exception? Exception,
        List<(int SlotIndex, ModelDeliveryResult Result)> DeferredNetworkFailures)> RunConcurrentWaveAsync(
        string staging,
        ModelArtifact[] nonSharded,
        List<int> pending,
        long totalBytes,
        ArtifactDownloader.PatienceCoordinator patience,
        BatchProgressAggregator aggregator,
        bool allowDeferNetworkFailureBeforeBytesSeen,
        CancellationToken cancellationToken)
    {
        var workerCount = Math.Min(_maxConcurrentDownloads, pending.Count);
        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cursor = -1;
        ModelDeliveryResult? firstFailure = null;
        Exception? firstException = null;
        var deferredNetworkFailures = new List<(int SlotIndex, ModelDeliveryResult Result)>();
        var failureLock = new Lock();

        var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            while (!batchCts.Token.IsCancellationRequested)
            {
                var next = Interlocked.Increment(ref cursor);
                if (next >= pending.Count)
                {
                    break;
                }

                var slotIndex = pending[next];
                var artifact = nonSharded[slotIndex];
                var slotObserver = aggregator.ForSlot(slotIndex, artifact.SizeBytes);
                var slotDownloader = new ArtifactDownloader(
                    new ArtifactDownloadTransport(_httpClient, _options.SilenceLimit, slotObserver),
                    _options,
                    slotObserver);
                try
                {
                    var result = await slotDownloader.DownloadArtifactAsync(
                        staging,
                        artifact,
                        completedBeforeArtifact: 0,
                        totalBytes,
                        patience,
                        batchCts.Token).ConfigureAwait(false);
                    if (!result.Succeeded)
                    {
                        if (allowDeferNetworkFailureBeforeBytesSeen &&
                            result.Failure == ModelDeliveryFailure.NetworkUnavailable &&
                            !patience.ExhaustedPatience)
                        {
                            lock (failureLock)
                            {
                                deferredNetworkFailures.Add((slotIndex, result));
                            }

                            continue;
                        }

                        lock (failureLock)
                        {
                            firstFailure ??= result;
                        }

                        await batchCts.CancelAsync().ConfigureAwait(false);
                        break;
                    }

                    aggregator.MarkCompleted(slotIndex, artifact.SizeBytes);
                }
                catch (OperationCanceledException) when (batchCts.Token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
                {
                    lock (failureLock)
                    {
                        firstException ??= exception;
                    }

                    await batchCts.CancelAsync().ConfigureAwait(false);
                    break;
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        return (firstFailure, firstException, deferredNetworkFailures);
    }

    private sealed class BatchProgressAggregator(int slotCount, long totalBytes, IModelDeliveryObserver observer)
    {
        private readonly Lock _lock = new();
        private readonly long[] _slotBytes = new long[slotCount];
        private long _highWaterBytes;

        public IModelDeliveryObserver ForSlot(int slotIndex, long artifactSizeBytes) =>
            new SlotObserver(this, slotIndex, artifactSizeBytes);

        public void MarkCompleted(int slotIndex, long artifactSizeBytes)
        {
            lock (_lock)
            {
                _slotBytes[slotIndex] = artifactSizeBytes;
                RecomputeHighWaterLocked();
            }
        }

        private void Report(int slotIndex, long artifactSizeBytes, ModelDeliveryEvent deliveryEvent)
        {
            lock (_lock)
            {
                if (deliveryEvent.CompletedBytes is { } slotCompleted)
                {
                    _slotBytes[slotIndex] = Math.Clamp(slotCompleted, 0L, artifactSizeBytes);
                    var monotonicTotal = RecomputeHighWaterLocked();
                    observer.Observe(deliveryEvent with
                    {
                        CompletedBytes = monotonicTotal,
                        TotalBytes = totalBytes,
                    });
                    return;
                }

                observer.Observe(deliveryEvent);
            }
        }

        private long RecomputeHighWaterLocked()
        {
            long sum = 0;
            for (var i = 0; i < _slotBytes.Length; i++)
            {
                sum += _slotBytes[i];
            }

            if (sum > _highWaterBytes)
            {
                _highWaterBytes = sum;
            }

            return _highWaterBytes;
        }

        private sealed class SlotObserver(BatchProgressAggregator owner, int slotIndex, long artifactSizeBytes)
            : IModelDeliveryObserver
        {
            public void Observe(ModelDeliveryEvent deliveryEvent) =>
                owner.Report(slotIndex, artifactSizeBytes, deliveryEvent);
        }
    }

    private sealed class SerializedModelDeliveryObserver(IModelDeliveryObserver inner) : IModelDeliveryObserver
    {
        private readonly Lock _lock = new();

        public void Observe(ModelDeliveryEvent deliveryEvent)
        {
            lock (_lock)
            {
                inner.Observe(deliveryEvent);
            }
        }
    }

    private async Task<ModelDeliveryResult> AdmitAsync(
        VerifiedModelManifest manifest,
        string staging,
        bool activate,
        CancellationToken cancellationToken)
    {
        foreach (var artifact in manifest.Payload.Files)
        {
            if (!await DeliveryFiles.MatchesAsync(DeliveryFiles.SafeCombine(staging, artifact.RelativePath), artifact, cancellationToken)
                .ConfigureAwait(false))
            {
                return Fail(ModelDeliveryFailure.IntegrityMismatch);
            }
        }

        var expectedFiles = manifest.Payload.Files
            .Select(file => NormalizeRelativePath(file.RelativePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unexpected = Directory.GetFiles(staging, "*", SearchOption.AllDirectories)
            .Select(path => NormalizeRelativePath(Path.GetRelativePath(staging, path)))
            .Where(path => !expectedFiles.Contains(path))
            .ToArray();
        foreach (var path in unexpected)
        {
            File.Delete(DeliveryFiles.SafeCombine(staging, path));
        }

        await DeliveryFiles.WriteAtomicAsync(
            Path.Combine(staging, ManifestFileName),
            manifest.EnvelopeBytes,
            cancellationToken).ConfigureAwait(false);
        var licenseText = $"{manifest.Payload.License.Name}{Environment.NewLine}" +
            $"{manifest.Payload.License.Url}{Environment.NewLine}{Environment.NewLine}" +
            manifest.Payload.License.Notice.Trim() + Environment.NewLine;
        await DeliveryFiles.WriteAtomicAsync(
            Path.Combine(staging, LicenseFileName),
            Encoding.UTF8.GetBytes(licenseText),
            cancellationToken).ConfigureAwait(false);

        var finalDirectory = FinalDirectory(
            manifest.Payload.ModelId,
            manifest.Payload.Version,
            manifest.ManifestDigest);
        Directory.CreateDirectory(Path.GetDirectoryName(finalDirectory)!);
        if (!Directory.Exists(finalDirectory))
        {
            await DeliveryFiles.MoveAsync(staging, finalDirectory, _options.Clock, cancellationToken)
                .ConfigureAwait(false);
            if (CheckedMarker.Stamp(finalDirectory, manifest.Payload.Files) is { } stamps)
            {
                await CheckedMarker.WriteAsync(
                    MarkerPath(manifest.Payload.ModelId, manifest.Payload.Version, manifest.ManifestDigest),
                    manifest.ManifestDigest,
                    stamps,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            Directory.Delete(staging, recursive: true);
        }

        var installed = new InstalledModelVersion(
            manifest.Payload.ModelId,
            manifest.Payload.Version,
            manifest.ManifestDigest,
            finalDirectory,
            manifest.Payload.License);
        if (activate)
        {
            await WriteActivePointerAsync(installed, cancellationToken).ConfigureAwait(false);
        }

        _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ModelAdmitted));
        return new(true, Installed: installed);
    }

    private async Task<InstalledModelVersion?> VerifyInstalledDirectoryAsync(
        string directory,
        bool hashEveryFile,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        var envelope = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var verification = _verifier.VerifyStored(envelope);
        if (!verification.Succeeded)
        {
            return null;
        }

        var manifest = verification.Manifest!;
        var expectedDirectory = FinalDirectory(
            manifest.Payload.ModelId,
            manifest.Payload.Version,
            manifest.ManifestDigest);
        if (!string.Equals(
                Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(expectedDirectory).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var expectedFiles = manifest.Payload.Files
            .Select(file => NormalizeRelativePath(file.RelativePath))
            .Append(ManifestFileName)
            .Append(LicenseFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualFiles = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => NormalizeRelativePath(Path.GetRelativePath(directory, path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualFiles.SetEquals(expectedFiles))
        {
            return null;
        }

        var expectedLicenseText = $"{manifest.Payload.License.Name}{Environment.NewLine}" +
            $"{manifest.Payload.License.Url}{Environment.NewLine}{Environment.NewLine}" +
            manifest.Payload.License.Notice.Trim() + Environment.NewLine;
        if (!string.Equals(
                await File.ReadAllTextAsync(Path.Combine(directory, LicenseFileName), cancellationToken)
                    .ConfigureAwait(false),
                expectedLicenseText,
                StringComparison.Ordinal))
        {
            return null;
        }

        if (!await FilesMatchAsync(directory, manifest, hashEveryFile, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new InstalledModelVersion(
            manifest.Payload.ModelId,
            manifest.Payload.Version,
            manifest.ManifestDigest,
            directory,
            manifest.Payload.License);
    }

    private async Task<bool> FilesMatchAsync(
        string directory,
        VerifiedModelManifest manifest,
        bool hashEveryFile,
        CancellationToken cancellationToken)
    {
        var markerPath = MarkerPath(manifest.Payload.ModelId, manifest.Payload.Version, manifest.ManifestDigest);
        var gate = CheckLocks.GetOrAdd(markerPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stamps = CheckedMarker.Stamp(directory, manifest.Payload.Files);
            if (stamps is null)
            {
                return false;
            }

            if (!hashEveryFile && CheckedMarker.Matches(markerPath, manifest.ManifestDigest, stamps))
            {
                return true;
            }

            foreach (var artifact in manifest.Payload.Files)
            {
                if (!await DeliveryFiles.MatchesAsync(DeliveryFiles.SafeCombine(directory, artifact.RelativePath), artifact, cancellationToken)
                    .ConfigureAwait(false))
                {
                    CheckedMarker.Delete(markerPath);
                    return false;
                }
            }

            await CheckedMarker.WriteAsync(markerPath, manifest.ManifestDigest, stamps, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private string MarkerPath(string modelId, string version, string digest) =>
        DeliveryFiles.SafeCombine(ModelRoot(modelId), $"{CheckedMarker.DirectoryName}/{version}-{digest}.json");

    private void DeleteMarkers(string modelId, string pattern)
    {
        var markers = Path.Combine(ModelRoot(modelId), CheckedMarker.DirectoryName);
        if (!Directory.Exists(markers))
        {
            return;
        }

        foreach (var marker in Directory.GetFiles(markers, pattern))
        {
            CheckedMarker.Delete(marker);
        }
    }

    private async Task WriteActivePointerAsync(
        InstalledModelVersion installed,
        CancellationToken cancellationToken)
    {
        var pointer = new ActiveModelPointer(
            1,
            installed.ModelId,
            installed.Version,
            installed.ManifestDigest);
        await DeliveryFiles.WriteAtomicAsync(
            Path.Combine(ModelRoot(installed.ModelId), ActiveFileName),
            JsonSerializer.SerializeToUtf8Bytes(pointer, JsonOptions),
            cancellationToken).ConfigureAwait(false);
        _observer.Observe(new(DateTimeOffset.UtcNow, ModelDeliveryEventCode.ModelActivated));
    }

    private static async Task CopyFileAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        await using var output = new FileStream(
            destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<FileStream> AcquireProcessLockAsync(
        string modelId,
        CancellationToken cancellationToken)
    {
        var modelRoot = ModelRoot(modelId);
        Directory.CreateDirectory(modelRoot);
        var lockPath = Path.Combine(modelRoot, LockFileName);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    useAsync: true);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The free space an install of this manifest still needs: what is not on disk yet, plus the room
    /// joining a sharded file takes. A caller that checks space before <see cref="InstallAsync"/> asks here,
    /// so that bytes a stopped download left behind are not demanded a second time.
    /// </summary>
    public long RemainingDiskBytes(VerifiedModelManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return RemainingBytes(manifest, StagingDirectory(manifest));
    }

    private string ModelRoot(string modelId) => DeliveryFiles.SafeCombine(_rootDirectory, modelId);

    private string StagingDirectory(VerifiedModelManifest manifest) => DeliveryFiles.SafeCombine(
        ModelRoot(manifest.Payload.ModelId),
        $".staging/{manifest.Payload.Version}-{manifest.ManifestDigest}");

    private string FinalDirectory(string modelId, string version, string digest) =>
        DeliveryFiles.SafeCombine(ModelRoot(modelId), $"versions/{version}/{digest}");

    private string[] VersionDirectories(string modelId, string version)
    {
        var root = Path.Combine(ModelRoot(modelId), "versions", version);
        return Directory.Exists(root) ? Directory.GetDirectories(root) : [];
    }

    // A SHARDED FILE NEEDS ROOM FOR ITS PARTS AND ITS WHOLE AT ONCE, for the moment between the
    // last part arriving and the reassembled file being verified. Counted here so the disk check
    // refuses up front rather than the concatenation failing at the end of a long download.
    private static long RemainingBytes(VerifiedModelManifest manifest, string staging) =>
        manifest.Payload.Files.Sum(file =>
        {
            var joinPending = file.IsSharded && !File.Exists(DeliveryFiles.SafeCombine(staging, file.RelativePath));
            // Parts already on disk are not fetched again (#36); the joined file still needs its own room.
            var onDisk = joinPending
                ? Math.Max(PartialOrCompleteLength(staging, file), PartsLength(staging, file))
                : PartialOrCompleteLength(staging, file);
            return Math.Max(0, file.SizeBytes - Math.Min(file.SizeBytes, onDisk)) + (joinPending ? file.SizeBytes : 0);
        });

    private static long PartsLength(string staging, ModelArtifact artifact) =>
        artifact.Parts!.Select((part, index) => Math.Min(
            part.SizeBytes,
            PartialOrCompleteLength(
                staging,
                new ModelArtifact(ArtifactDownloader.PartName(artifact, index), part.SizeBytes, part.Sha256, part.Sources)))).Sum();

    private static long PartialOrCompleteLength(string staging, ModelArtifact artifact)
    {
        // One look at each file: a download running beside this may move it away between two.
        var path = DeliveryFiles.SafeCombine(staging, artifact.RelativePath);
        var final = new FileInfo(path);
        if (final.Exists)
        {
            return final.Length;
        }

        var partial = new FileInfo(path + ".partial");
        return partial.Exists ? partial.Length : 0;
    }

    internal static void EnsureDirectoryUnlocked(
        string directory,
        CancellationToken cancellationToken)
    {
        // Probe every file for an exclusive lock BEFORE deleting anything or clearing pointers
        // so a locked file leaves the installed model completely intact and discoverable.
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    private string LockKey(string modelId) =>
        Path.GetFullPath(Path.Combine(_rootDirectory, modelId));

    private static void ValidateIdentity(string modelId, string version)
    {
        if (!ModelManifestVerifier.IsSafeModelId(modelId) ||
            !ModelManifestVerifier.IsSemanticVersion(version))
        {
            throw new ArgumentException("Model identity is invalid.");
        }
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/');

    private static void RecreateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        Directory.CreateDirectory(path);
    }

    private static void RemoveEmptyLegacyDirectories(
        string modelRoot,
        IReadOnlyList<ModelArtifact> artifacts)
    {
        foreach (var directory in artifacts
            .Select(file => Path.GetDirectoryName(DeliveryFiles.SafeCombine(modelRoot, file.RelativePath)))
            .Where(path => path is not null && !string.Equals(path, modelRoot, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(path => path!.Length))
        {
            if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
    }

    // THE DRIVE FILLING UP UNDER A RUN IS NOT A FOLDER THAT CANNOT BE WRITTEN, and the person can do
    // something about it: it is reported as the check before the download would report it (#36).
    private ModelDeliveryResult WriteFailed(IOException failure, VerifiedModelManifest manifest)
    {
        const int DiskFull = unchecked((int)0x80070070);
        const int HandleDiskFull = unchecked((int)0x80070027);
        if (failure.HResult == DeliveryFiles.SharingViolation)
        {
            return Fail(ModelDeliveryFailure.FilesInUse);
        }

        if (failure.HResult is not (DiskFull or HandleDiskFull))
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }

        try
        {
            return Fail(
                ModelDeliveryFailure.InsufficientDisk,
                RoomNeeded(RemainingBytes(manifest, StagingDirectory(manifest))),
                _diskSpaceProbe.GetAvailableBytes(_rootDirectory));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Fail(ModelDeliveryFailure.StorageUnavailable);
        }
    }

    private bool HasSufficientDisk(long requiredBytes, long availableBytes) =>
        availableBytes >= RoomNeeded(requiredBytes);

    /// <summary>What has to be free, and so what a full drive is told: the bytes to write and the spare room kept.</summary>
    private long RoomNeeded(long requiredBytes) =>
        requiredBytes <= long.MaxValue - _options.DiskReserveBytes
            ? requiredBytes + _options.DiskReserveBytes
            : long.MaxValue;

    private ModelDeliveryResult Fail(
        ModelDeliveryFailure failure,
        long requiredBytes = 0,
        long availableBytes = 0)
    {
        _observer.Observe(new(
            DateTimeOffset.UtcNow,
            ModelDeliveryEventCode.OperationFailed,
            failure));
        return new(false, failure, RequiredBytes: requiredBytes, AvailableBytes: availableBytes);
    }

    private ModelDeliveryResult Cancelled()
    {
        _observer.Observe(new(
            DateTimeOffset.UtcNow,
            ModelDeliveryEventCode.OperationCancelled,
            ModelDeliveryFailure.Cancelled));
        return new(false, ModelDeliveryFailure.Cancelled);
    }

    private static ModelDeliveryFailure MapVerificationFailure(ManifestVerificationStatus status) => status switch
    {
        ManifestVerificationStatus.UntrustedKey or ManifestVerificationStatus.InvalidSignature =>
            ModelDeliveryFailure.UntrustedManifest,
        ManifestVerificationStatus.UnsupportedSchema => ModelDeliveryFailure.UnsupportedManifest,
        _ => ModelDeliveryFailure.InvalidManifest,
    };

    private sealed record ActiveModelPointer(
        int SchemaVersion,
        string ModelId,
        string Version,
        string ManifestDigest);

}
