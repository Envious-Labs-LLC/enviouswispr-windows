using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace EnviousWispr.ModelDelivery;

/// <summary>How one transfer attempt ended.</summary>
public enum DownloadAttemptResult
{
    /// <summary>Every byte the manifest promised is in the partial file.</summary>
    Complete,

    /// <summary>The source may answer differently next time: a transient status, a short read, an inactivity timeout.</summary>
    TransientFailure,

    /// <summary>The source answered in a way that will not improve: a refusal, a range it cannot honour, more bytes than promised.</summary>
    PermanentFailure,
}

/// <param name="RetryAfter">The source's own idea of when to try again, bounded; null when it gave none.</param>
/// <param name="LineLost">The reply broke off: the connection failed, not the source's answer.</param>
public readonly record struct DownloadAttemptOutcome(
    DownloadAttemptResult Result,
    TimeSpan? RetryAfter = null,
    bool LineLost = false);

/// <summary>What one attempt tells its caller while it runs. It is filled in even when the attempt throws.</summary>
public sealed class DownloadAttemptWatch
{
    /// <summary>Runs when the first new bytes are in hand and before any is written: what they replace may go now.</summary>
    public Action? BeforeFirstWrite { get; init; }

    /// <summary>The length the partial file was resumed from; 0 for a fetch from the start.</summary>
    public long ResumedFrom { get; set; }

    /// <summary>The furthest byte of the file this attempt wrote.</summary>
    public long Reached { get; set; }

    /// <summary>Runs after each piece is written, with <see cref="Reached"/> up to date.</summary>
    public Action<DownloadAttemptWatch>? Wrote { get; init; }

    /// <summary>Whether a later run can start from those bytes: the reply named a version of the file.</summary>
    public bool Resumable { get; set; }
}

/// <summary>One transfer attempt of one artifact from one source, into a partial file, resumable.</summary>
/// <remarks>
/// THE HTTP MECHANICS AND NOTHING ELSE. Which sources to try, how many times, what a failure means for
/// the installation, and what happens to a complete file are the store's decisions; this knows how
/// to ask a source for the bytes it does not yet have and put them at the end of the partial file.
///
/// A RESUME IS ONLY OFFERED WHEN THE SERVER CAN SAY THE FILE HAS NOT CHANGED. The partial file's
/// length is the offset; the resume record beside it names the source and the validator - an ETag
/// or a last-modified date - that the range request is made conditional on. A partial file with no
/// record, a record from another source, or a record with no validator is never appended to,
/// because bytes from a file that may have changed are worse than none: the whole file is asked
/// for, and the old bytes go when the first new ones arrive.
///
/// BOUNDED READS, ALWAYS. Every read waits at most the request timeout, and a response that keeps
/// going past the promised size is a permanent failure at the first byte over: a source that lies
/// about size is not a source to keep reading from.
/// </remarks>
public sealed class ArtifactDownloadTransport
{
    private const int BufferSize = 128 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    private readonly IModelDeliveryObserver _observer;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeProvider _clock;

    /// <param name="requestTimeout">
    /// The longest any single wait on the source may take: the headers, then each read. Any value the
    /// cancellation timer accepts is accepted here, as it was when the store armed the timer itself.
    /// </param>
    /// <param name="clock">What those waits are measured on. The app passes none, which is the computer's own.</param>
    public ArtifactDownloadTransport(
        HttpClient httpClient,
        TimeSpan requestTimeout,
        IModelDeliveryObserver? observer = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _requestTimeout = requestTimeout;
        _observer = observer ?? NullModelDeliveryObserver.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Fetches what the partial file does not yet hold, from one source, once.</summary>
    /// <param name="partialPath">Where the bytes accumulate; its length is the resume offset.</param>
    /// <param name="resumePath">The record of which source and validator the partial file belongs to.</param>
    /// <param name="completedBeforeArtifact">Bytes of earlier artifacts, for the progress events.</param>
    /// <param name="totalBytes">The whole installation's size, for the progress events.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled, or a wait on the source exceeded the request timeout.</exception>
    /// <exception cref="HttpRequestException">The transport failed before a status could be read.</exception>
    public Task<DownloadAttemptOutcome> DownloadAttemptAsync(
        Uri source,
        ModelArtifact artifact,
        string partialPath,
        string resumePath,
        long completedBeforeArtifact,
        long totalBytes,
        CancellationToken cancellationToken) =>
        DownloadAttemptAsync(
            source,
            artifact,
            partialPath,
            resumePath,
            completedBeforeArtifact,
            totalBytes,
            new DownloadAttemptWatch(),
            cancellationToken);

    /// <summary>The same attempt, telling <paramref name="watch"/> how far it got.</summary>
    public async Task<DownloadAttemptOutcome> DownloadAttemptAsync(
        Uri source,
        ModelArtifact artifact,
        string partialPath,
        string resumePath,
        long completedBeforeArtifact,
        long totalBytes,
        DownloadAttemptWatch watch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentException.ThrowIfNullOrWhiteSpace(partialPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(resumePath);
        ArgumentNullException.ThrowIfNull(watch);

        var offset = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        if (offset > artifact.SizeBytes)
        {
            File.Delete(partialPath);
            DeliveryFiles.DeleteIfExists(resumePath);
            offset = 0;
        }

        ResumeMetadata? resume = null;
        if (offset > 0 && File.Exists(resumePath))
        {
            try
            {
                resume = JsonSerializer.Deserialize<ResumeMetadata>(
                    await File.ReadAllBytesAsync(resumePath, cancellationToken).ConfigureAwait(false),
                    JsonOptions);
            }
            catch (JsonException)
            {
                resume = null;
            }
        }

        // WHAT IS ON DISK STAYS UNTIL ITS REPLACEMENT ARRIVES. A partial this source cannot resume is asked
        // for from the start, but not deleted yet: the request may fail, and the source that wrote it may
        // answer the next one. Ref: #36.
        if (offset > 0 &&
            (resume is null ||
                !string.Equals(resume.Source, source.AbsoluteUri, StringComparison.Ordinal) ||
                (string.IsNullOrWhiteSpace(resume.ETag) && resume.LastModified is null)))
        {
            offset = 0;
            resume = null;
        }

        watch.ResumedFrom = offset;
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (!string.IsNullOrWhiteSpace(resume?.ETag))
            {
                request.Headers.TryAddWithoutValidation("If-Range", resume.ETag);
            }
            else if (resume?.LastModified is not null)
            {
                request.Headers.IfRange = new RangeConditionHeaderValue(resume.LastModified.Value);
            }

            _observer.Observe(new(
                DateTimeOffset.UtcNow,
                ModelDeliveryEventCode.DownloadResumed,
                CompletedBytes: completedBeforeArtifact + offset,
                TotalBytes: totalBytes));
        }
        else if (watch.BeforeFirstWrite is null && !File.Exists(partialPath))
        {
            // ONLY WHEN NOTHING IS ON DISK FOR THIS FILE, neither a partial nor finished parts. Nothing has started
            // over until a byte arrives, and a start reported here would empty the progress bar over bytes that are
            // still held. Ref: #36.
            _observer.Observe(new(
                DateTimeOffset.UtcNow,
                ModelDeliveryEventCode.DownloadStarted,
                CompletedBytes: completedBeforeArtifact,
                TotalBytes: totalBytes));
        }

        using var headerSilence = new CancellationTokenSource(_requestTimeout, _clock);
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, headerSilence.Token);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            requestTimeout.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return new(offset == artifact.SizeBytes
                ? DownloadAttemptResult.Complete
                : DownloadAttemptResult.PermanentFailure);
        }

        if (IsTransientStatus(response.StatusCode))
        {
            return new(DownloadAttemptResult.TransientFailure, RetryAfter(response));
        }

        if (!response.IsSuccessStatusCode)
        {
            return new(DownloadAttemptResult.PermanentFailure);
        }

        var append = response.StatusCode == HttpStatusCode.PartialContent && offset > 0;
        if (append && response.Content.Headers.ContentRange?.From != offset)
        {
            return new(DownloadAttemptResult.PermanentFailure);
        }

        if (!append)
        {
            offset = 0;
        }

        // A REPLY THAT SAYS IT IS ANOTHER SIZE IS NOT THE REPLACEMENT. A network that answers with its sign-in
        // page must not take the place of bytes already loaded. Ref: #36.
        if (!append &&
            response.Content.Headers.ContentLength is { } declared &&
            declared != artifact.SizeBytes &&
            File.Exists(partialPath))
        {
            return new(DownloadAttemptResult.TransientFailure);
        }

        var metadata = new ResumeMetadata(
            source.AbsoluteUri,
            response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified);

        watch.Resumable = !string.IsNullOrWhiteSpace(metadata.ETag) || metadata.LastModified is not null;

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        FileStream? output = null;
        try
        {
            var buffer = new byte[BufferSize];
            long written = offset;
            while (true)
            {
                using var readSilence = new CancellationTokenSource(_requestTimeout, _clock);
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readSilence.Token);
                int read;
                try
                {
                    read = await input.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // THE CONNECTION, NOT THE DISK. A reset or an early end surfaces here as an IOException.
                    // Only the read is inside this catch, so a full or locked drive still reads as storage.
                    cancellationToken.ThrowIfCancellationRequested();
                    return new(DownloadAttemptResult.TransientFailure, LineLost: true);
                }

                if (read == 0)
                {
                    break;
                }

                written = checked(written + read);
                if (written > artifact.SizeBytes)
                {
                    return new(DownloadAttemptResult.PermanentFailure);
                }

                if (output is null)
                {
                    watch.BeforeFirstWrite?.Invoke();
                    output = await OpenPartialAsync(partialPath, resumePath, append, metadata, cancellationToken)
                        .ConfigureAwait(false);
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                watch.Reached = written;
                watch.Wrote?.Invoke(watch);
                _observer.Observe(new(
                    DateTimeOffset.UtcNow,
                    ModelDeliveryEventCode.DownloadStarted,
                    CompletedBytes: completedBeforeArtifact + written,
                    TotalBytes: totalBytes));
            }

            if (output is not null)
            {
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // A reply that ended short of the file is a connection that closed early.
            return written == artifact.SizeBytes
                ? new(DownloadAttemptResult.Complete)
                : new(DownloadAttemptResult.TransientFailure, LineLost: true);
        }
        finally
        {
            if (output is not null)
            {
                await output.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens the partial file at the moment its first new bytes are in hand.</summary>
    private static async Task<FileStream> OpenPartialAsync(
        string partialPath,
        string resumePath,
        bool append,
        ResumeMetadata metadata,
        CancellationToken cancellationToken)
    {
        if (!append)
        {
            // The old record goes before the old bytes, so a process that ends between the two leaves nothing
            // that claims to be resumable.
            DeliveryFiles.DeleteIfExists(resumePath);
            DeliveryFiles.DeleteIfExists(partialPath);
        }

        await DeliveryFiles.WriteAtomicAsync(
            resumePath,
            JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions),
            cancellationToken).ConfigureAwait(false);
        return new FileStream(
            partialPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            BufferSize,
            useAsync: true);
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
        (int)statusCode is 425 or 500 or 502 or 503 or 504 or 522 or 524;

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var delay = header?.Delta ??
            (header?.Date is null ? null : header.Date.Value - DateTimeOffset.UtcNow);
        if (delay is null)
        {
            return null;
        }

        return TimeSpan.FromMilliseconds(Math.Clamp(
            delay.Value.TotalMilliseconds,
            0,
            TimeSpan.FromSeconds(10).TotalMilliseconds));
    }

    private sealed record ResumeMetadata(string Source, string? ETag, DateTimeOffset? LastModified);
}

/// <summary>The file operations the store, the downloader and the transport share.</summary>
internal static class DeliveryFiles
{
    /// <summary>Windows' answer when another handle holds what is being opened or renamed.</summary>
    public const int SharingViolation = unchecked((int)0x80070020);

    private const int AccessDenied = unchecked((int)0x80070005);
    private const int MoveTries = 20;
    private static readonly TimeSpan MovePause = TimeSpan.FromMilliseconds(500);

    /// <summary>Whether the file at the path is exactly the artifact: its size, then its hash.</summary>
    public static async Task<bool> MatchesAsync(
        string path,
        ModelArtifact artifact,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != artifact.SizeBytes)
        {
            return false;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 128 * 1024,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return string.Equals(
            Convert.ToHexString(hash),
            artifact.Sha256,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Joins a relative path under a root and refuses one that would escape it.</summary>
    public static string SafeCombine(string root, string relativePath)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("A model path escaped its store root.");
        }

        return combined;
    }

    /// <summary>Writes to a sibling temporary file and moves it into place, so a reader never sees half a file.</summary>
    public static async Task WriteAtomicAsync(
        string destination,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes.ToArray(), cancellationToken)
                .ConfigureAwait(false);
            await MoveAsync(temporary, destination, TimeProvider.System, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            DeleteIfExists(temporary);
        }
    }

    /// <summary>
    /// Renames a file or folder just written, waiting while another program still holds it: a virus scanner
    /// opens a new file for a moment. Ref: #733.
    /// </summary>
    /// <exception cref="IOException">The rename failed; <see cref="SharingViolation"/> when it stayed held.</exception>
    public static async Task MoveAsync(
        string source,
        string destination,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var folder = Directory.Exists(source);
        var deniedWithNothingHeld = false;
        var tries = 1;
        while (true)
        {
            try
            {
                if (folder)
                {
                    Directory.Move(source, destination);
                }
                else
                {
                    File.Move(source, destination, overwrite: true);
                }

                return;
            }
            catch (IOException failure)
            {
                // A FOLDER WITH AN OPEN FILE AND A FOLDER WITHOUT THE RIGHT BOTH ANSWER "ACCESS DENIED". Only the
                // first has a file that cannot be opened alone. A holder can let go between the two looks, so a
                // refusal with nothing held is asked once more before it is believed.
                if (failure.HResult != SharingViolation)
                {
                    if (!folder || failure.HResult != AccessDenied)
                    {
                        throw;
                    }

                    if (!HoldsAnOpenFile(source))
                    {
                        if (deniedWithNothingHeld)
                        {
                            throw;
                        }

                        deniedWithNothingHeld = true;
                        continue;
                    }
                }

                if (tries++ >= MoveTries)
                {
                    throw new IOException("Another program is still using the files.", SharingViolation);
                }

                await Task.Delay(MovePause, clock, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool HoldsAnOpenFile(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var alone = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (IOException failure) when (failure.HResult == SharingViolation)
            {
                return true;
            }
        }

        return false;
    }

    public static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
