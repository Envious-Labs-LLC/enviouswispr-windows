using System.Net;

namespace EnviousWispr.ModelDelivery;

/// <summary>Gets one artifact into the staging directory: which sources, how many times, what a failure means.</summary>
/// <remarks>
/// THE POLICY ABOVE THE TRANSPORT AND BELOW THE STORE. The transport makes one attempt against one
/// source; this decides the order of sources, the attempts each is allowed, the delay between them
/// (the source's own Retry-After when it gave one), what an integrity mismatch, a refusal and a
/// transport failure each mean for the artifact, and that a sharded artifact is tried part by part
/// first and the whole-file way second. The store above decides admission, activation and cleanup,
/// and rechecks admission after every artifact has landed; nothing here touches the active version.
///
/// A FAILED INTEGRITY CHECK LEAVES NOTHING BEHIND THAT COULD BE MISTAKEN FOR PROGRESS. A complete
/// partial that does not hash is deleted with its resume record; a shard assembly that does not
/// hash is deleted with every part, so a stale concatenation can never be resumed as a whole file.
///
/// A FAILED CONNECTION DELETES NOTHING. What is on disk goes only when its replacement has begun to
/// arrive or its hash is wrong. An attempt that brought new bytes puts the count of tries back to one.
/// A source that delivered bytes a later run can start from, and then failed, is not left for another
/// one: the download stops there, and the next run goes on from the same bytes. Ref: #36.
///
/// A LINE THAT DROPS IS ASKED FOR AGAIN BEYOND THOSE TRIES, once bytes have arrived in the run, until it has
/// been asked for as long as <see cref="DownloadPatience"/> allows. A source that answers with a refusal or a
/// status gets its ordinary tries and no more. Ref: #36.
/// </remarks>
public sealed class ArtifactDownloader
{
    // How far a try or a wait may overrun its own limit before it is read as a computer that slept.
    private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(5);

    private readonly ArtifactDownloadTransport _transport;
    private readonly IModelDeliveryObserver _observer;
    private readonly ModelDeliveryOptions _options;

    public ArtifactDownloader(ArtifactDownloadTransport transport, ModelDeliveryOptions options, IModelDeliveryObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        _transport = transport;
        _options = options;
        _observer = observer ?? NullModelDeliveryObserver.Instance;
    }

    /// <summary>Where part <paramref name="index"/> of a sharded artifact is kept, relative to the staging directory.</summary>
    internal static string PartName(ModelArtifact artifact, int index) => $"{artifact.RelativePath}.part{index}";

    /// <summary>Gets the artifact into <paramref name="staging"/>, or says why not.</summary>
    /// <param name="completedBeforeArtifact">Bytes of earlier artifacts, for the progress events.</param>
    /// <param name="totalBytes">The whole installation's size, for the progress events.</param>
    public Task<ModelDeliveryResult> DownloadArtifactAsync(
        string staging,
        ModelArtifact artifact,
        long completedBeforeArtifact,
        long totalBytes,
        CancellationToken cancellationToken) =>
        DownloadArtifactAsync(staging, artifact, completedBeforeArtifact, totalBytes, NewPatience(), cancellationToken);

    internal Task<ModelDeliveryResult> DownloadArtifactAsync(
        string staging,
        ModelArtifact artifact,
        long completedBeforeArtifact,
        long totalBytes,
        DownloadPatience patience,
        CancellationToken cancellationToken) =>
        DownloadArtifactAsync(
            staging,
            artifact,
            completedBeforeArtifact,
            totalBytes,
            new PatienceCoordinator(patience),
            cancellationToken);

    internal async Task<ModelDeliveryResult> DownloadArtifactAsync(
        string staging,
        ModelArtifact artifact,
        long completedBeforeArtifact,
        long totalBytes,
        PatienceCoordinator patience,
        CancellationToken cancellationToken) =>
        (await FetchAsync(staging, artifact, completedBeforeArtifact, totalBytes, patience, cancellationToken)
            .ConfigureAwait(false)).Result;

    internal DownloadPatience NewPatience() => new(_options.Clock, _options.LostLineLimit, _observer);

    internal PatienceCoordinator NewPatienceCoordinator() => new(NewPatience());

    /// <summary>The download, and whether this run put bytes on disk that were not there before.</summary>
    private async Task<(ModelDeliveryResult Result, bool BroughtNewBytes)> FetchAsync(
        string staging,
        ModelArtifact artifact,
        long completedBeforeArtifact,
        long totalBytes,
        PatienceCoordinator patience,
        CancellationToken cancellationToken)
    {
        var finalPath = DeliveryFiles.SafeCombine(staging, artifact.RelativePath);
        if (await DeliveryFiles.MatchesAsync(finalPath, artifact, cancellationToken).ConfigureAwait(false))
        {
            return (new(true), false);
        }

        if (File.Exists(finalPath))
        {
            File.Delete(finalPath);
        }

        var partialPath = finalPath + ".partial";
        var resumePath = finalPath + ".resume.json";
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var broughtNewBytes = false;
        var proxyRefused = false;
        Action? dropParts = null;
        if (artifact.IsSharded)
        {
            var parts = await TryDownloadPartsAsync(
                staging, artifact, completedBeforeArtifact, totalBytes, patience, cancellationToken)
                .ConfigureAwait(false);
            if (parts.Result.Succeeded ||
                (parts.Result.Failure == ModelDeliveryFailure.NetworkUnavailable && parts.BroughtNewBytes))
            {
                return (parts.Result, parts.BroughtNewBytes);
            }

            if (artifact.Sources.Count == 0)
            {
                // A sharded file with no whole-file fallback has no second chance; if the assembled
                // parts themselves failed hash verification, emit OperationFailed once here.
                return (parts.AssemblyIntegrityMismatch ? Fail(parts.Result.Failure) : parts.Result, parts.BroughtNewBytes);
            }

            broughtNewBytes = parts.BroughtNewBytes;
            // Kept past the whole-file fallback, so a second failure still says what the network asked for.
            proxyRefused = parts.Result.Failure == ModelDeliveryFailure.ProxySignInRefused;
            dropParts = () => DeleteParts(staging, artifact);
        }

        var integrityFailureObserved = false;
        var permanentSourceFailureObserved = false;

        foreach (var source in artifact.Sources)
        {
            // Only bytes past the furthest point so far are new, so a source that starts over and is cut at
            // the same place each time still runs out of tries.
            long furthest = 0;
            long resumableFurthest = 0;
            var delivered = false;
            var refused = false;
            var attempt = 1;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan? retryAfter = null;
                var lineLost = false;
                var watch = new DownloadAttemptWatch
                {
                    BeforeFirstWrite = dropParts,
                    Wrote = current =>
                    {
                        if (current.Reached > Math.Max(furthest, current.ResumedFrom))
                        {
                            patience.NewBytes();
                        }
                        else
                        {
                            // Bytes it had before are time spent all the same. Counted piece by piece, so
                            // a long retransfer adds up and only a computer that slept is over the limit.
                            patience.Restored();
                            patience.Spend((2 * _options.SilenceLimit) + ClockSlack);
                        }
                    },
                };
                var spendOnExit = false;
                patience.EnterStretch();
                try
                {
                    var outcome = await _transport.DownloadAttemptAsync(
                        source,
                        artifact,
                        partialPath,
                        resumePath,
                        completedBeforeArtifact,
                        totalBytes,
                        watch,
                        cancellationToken).ConfigureAwait(false);
                    retryAfter = outcome.RetryAfter;
                    lineLost = outcome.LineLost;
                    if (outcome.Result == DownloadAttemptResult.Complete)
                    {
                        if (!await DeliveryFiles.MatchesAsync(partialPath, artifact, cancellationToken).ConfigureAwait(false))
                        {
                            File.Delete(partialPath);
                            DeliveryFiles.DeleteIfExists(resumePath);
                            _observer.Observe(new(
                                DateTimeOffset.UtcNow,
                                ModelDeliveryEventCode.SourceFailed,
                                ModelDeliveryFailure.IntegrityMismatch));
                            integrityFailureObserved = true;
                            refused = true;
                            break;
                        }

                        await DeliveryFiles.MoveAsync(partialPath, finalPath, _options.Clock, cancellationToken)
                            .ConfigureAwait(false);
                        DeliveryFiles.DeleteIfExists(resumePath);
                        patience.Restored();
                        _observer.Observe(new(
                            DateTimeOffset.UtcNow,
                            ModelDeliveryEventCode.ArtifactVerified,
                            CompletedBytes: completedBeforeArtifact + artifact.SizeBytes,
                            TotalBytes: totalBytes));
                        return (new(true), true);
                    }

                    if (outcome.Result == DownloadAttemptResult.PermanentFailure)
                    {
                        permanentSourceFailureObserved = true;
                        refused = true;
                        break;
                    }

                    spendOnExit = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // The source stayed silent past its limit.
                    lineLost = true;
                    spendOnExit = true;
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                {
                    // The proxy wants a sign-in it did not get. Asking again gets the same answer.
                    _observer.Observe(new(
                        DateTimeOffset.UtcNow,
                        ModelDeliveryEventCode.SourceFailed,
                        ModelDeliveryFailure.ProxySignInRefused));
                    proxyRefused = true;
                    refused = true;
                    break;
                }
                catch (HttpRequestException)
                {
                    // The request did not reach the source, or the connection failed under it.
                    lineLost = true;
                    spendOnExit = true;
                }
                finally
                {
                    if (spendOnExit)
                    {
                        patience.ExitStretch((2 * _options.SilenceLimit) + ClockSlack);
                    }
                    else
                    {
                        patience.LeaveStretchWithoutSpending();
                    }
                }

                _observer.Observe(new(
                    DateTimeOffset.UtcNow,
                    ModelDeliveryEventCode.SourceFailed,
                    ModelDeliveryFailure.NetworkUnavailable));
                furthest = Math.Max(furthest, watch.ResumedFrom);
                var newBytes = watch.Reached > furthest;
                if (newBytes)
                {
                    furthest = watch.Reached;
                }

                // Bytes the next run would have to fetch again do not hold the download on this source.
                resumableFurthest = Math.Max(resumableFurthest, watch.ResumedFrom);
                if (watch.Resumable && watch.Reached > resumableFurthest)
                {
                    resumableFurthest = watch.Reached;
                    delivered = true;
                    broughtNewBytes = true;
                }

                var failed = newBytes ? 1 : attempt;
                attempt = newBytes ? 1 : attempt + 1;
                if (attempt > _options.MaximumAttemptsPerSource && !(lineLost && patience.StillTrying))
                {
                    break;
                }

                if (lineLost)
                {
                    patience.Lost();
                }

                var delay = retryAfter ?? _options.DelayForAttempt(failed);
                patience.EnterStretch();
                try
                {
                    await Task.Delay(delay, patience.Clock, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    patience.ExitStretch(delay + ClockSlack);
                }
            }

            if (delivered && !refused)
            {
                return (Fail(ModelDeliveryFailure.NetworkUnavailable), true);
            }
        }

        return (Fail(integrityFailureObserved
            ? ModelDeliveryFailure.IntegrityMismatch
            : proxyRefused
                ? ModelDeliveryFailure.ProxySignInRefused
                : permanentSourceFailureObserved
                    ? ModelDeliveryFailure.SourceRejected
                    : ModelDeliveryFailure.NetworkUnavailable), broughtNewBytes);
    }

    /// <summary>
    /// Fetches every part of a sharded artefact, reassembles them in order, and verifies the whole.
    /// </summary>
    /// <remarks>
    /// Each part rides the ordinary artefact path - the same Range and If-Range resume, the same
    /// per-source budget - under a synthetic name, so a part behaves like a small file. A failure here
    /// does not end the download by itself: the shard layer exists to make delivery faster, and it must
    /// never make it fail where the whole-file sources would have succeeded. The parts already on disk
    /// stay until the whole file's first bytes arrive; only a concatenation that does not hash removes
    /// them at once.
    /// </remarks>
    private async Task<(ModelDeliveryResult Result, bool BroughtNewBytes, bool AssemblyIntegrityMismatch)> TryDownloadPartsAsync(
        string staging,
        ModelArtifact artifact,
        long completedBeforeArtifact,
        long totalBytes,
        PatienceCoordinator patience,
        CancellationToken cancellationToken)
    {
        var finalPath = DeliveryFiles.SafeCombine(staging, artifact.RelativePath);
        var partialPath = finalPath + ".partial";
        var partPaths = new List<string>();
        long offset = 0;
        var broughtNewBytes = false;
        foreach (var (part, index) in artifact.Parts!.Select((part, index) => (part, index)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var synthetic = new ModelArtifact(
                PartName(artifact, index),
                part.SizeBytes,
                part.Sha256,
                part.Sources);
            partPaths.Add(DeliveryFiles.SafeCombine(staging, synthetic.RelativePath));
            var downloaded = await FetchAsync(
                staging,
                synthetic,
                completedBeforeArtifact + offset,
                totalBytes,
                patience,
                cancellationToken).ConfigureAwait(false);
            broughtNewBytes |= downloaded.BroughtNewBytes;
            if (!downloaded.Result.Succeeded)
            {
                return (downloaded.Result, broughtNewBytes, false);
            }

            offset += part.SizeBytes;
        }

        DeliveryFiles.DeleteIfExists(partialPath);
        DeliveryFiles.DeleteIfExists(finalPath + ".resume.json");
        await using (var output = new FileStream(
            partialPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true))
        {
            foreach (var partPath in partPaths)
            {
                await using var input = new FileStream(
                    partPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 128 * 1024,
                    useAsync: true);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
        }

        if (await DeliveryFiles.MatchesAsync(partialPath, artifact, cancellationToken).ConfigureAwait(false))
        {
            await DeliveryFiles.MoveAsync(partialPath, finalPath, _options.Clock, cancellationToken)
                .ConfigureAwait(false);
            foreach (var partPath in partPaths)
            {
                DeliveryFiles.DeleteIfExists(partPath);
            }

            _observer.Observe(new(
                DateTimeOffset.UtcNow,
                ModelDeliveryEventCode.ArtifactVerified,
                CompletedBytes: completedBeforeArtifact + artifact.SizeBytes,
                TotalBytes: totalBytes));
            return (new(true), true, false);
        }

        // THE PARTS EACH MATCHED AND THE WHOLE DID NOT, which means the manifest describes
        // slices of a different file. Nothing here can be trusted; the whole-file path decides.
        _observer.Observe(new(
            DateTimeOffset.UtcNow,
            ModelDeliveryEventCode.SourceFailed,
            ModelDeliveryFailure.IntegrityMismatch));
        DeliveryFiles.DeleteIfExists(partialPath);
        DeleteParts(staging, artifact);
        return (new(false, ModelDeliveryFailure.IntegrityMismatch), broughtNewBytes, true);
    }

    internal sealed class PatienceCoordinator(DownloadPatience inner)
    {
        private readonly Lock _lock = new();
        private int _activeStretches;
        private bool _bytesSeen;
        private bool _exhaustedPatience;

        public TimeProvider Clock => inner.Clock;

        public bool HasSeenBytes
        {
            get
            {
                lock (_lock)
                {
                    return _bytesSeen;
                }
            }
        }

        public bool ExhaustedPatience
        {
            get
            {
                lock (_lock)
                {
                    return _exhaustedPatience;
                }
            }
        }

        public bool StillTrying
        {
            get
            {
                lock (_lock)
                {
                    if (inner.StillTrying)
                    {
                        return true;
                    }

                    if (_bytesSeen)
                    {
                        _exhaustedPatience = true;
                    }

                    return false;
                }
            }
        }

        public void EnterStretch()
        {
            lock (_lock)
            {
                if (_activeStretches++ == 0)
                {
                    inner.Begin();
                }
            }
        }

        public void ExitStretch(TimeSpan longestItCanBe)
        {
            lock (_lock)
            {
                inner.Spend(longestItCanBe);
                if (_activeStretches > 0)
                {
                    _activeStretches--;
                }
            }
        }

        public void LeaveStretchWithoutSpending()
        {
            lock (_lock)
            {
                if (_activeStretches > 0)
                {
                    _activeStretches--;
                }
            }
        }

        public void NewBytes()
        {
            lock (_lock)
            {
                _bytesSeen = true;
                _exhaustedPatience = false;
                inner.Restored();
                inner.NewBytes();
            }
        }

        public void Spend(TimeSpan longestItCanBe)
        {
            lock (_lock)
            {
                inner.Spend(longestItCanBe);
            }
        }

        public void Lost()
        {
            lock (_lock)
            {
                inner.Lost();
            }
        }

        public void Restored()
        {
            lock (_lock)
            {
                inner.Restored();
            }
        }
    }

    private static void DeleteParts(string staging, ModelArtifact artifact)
    {
        for (var index = 0; index < artifact.Parts!.Count; index++)
        {
            var partPath = DeliveryFiles.SafeCombine(staging, PartName(artifact, index));
            DeliveryFiles.DeleteIfExists(partPath);
            DeliveryFiles.DeleteIfExists(partPath + ".partial");
            DeliveryFiles.DeleteIfExists(partPath + ".resume.json");
        }
    }

    private ModelDeliveryResult Fail(ModelDeliveryFailure failure)
    {
        _observer.Observe(new(
            DateTimeOffset.UtcNow,
            ModelDeliveryEventCode.OperationFailed,
            failure));
        return new(false, failure);
    }
}
