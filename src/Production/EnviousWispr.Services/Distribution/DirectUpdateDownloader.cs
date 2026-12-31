using System.Net;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Networking;

namespace EnviousWispr.Services.Distribution;

/// <summary>Reads update.json and downloads the Setup it points to, for a copy installed from our website. Ref: #42.</summary>
/// <remarks>
/// NOTHING HERE DECIDES WHETHER A FILE IS OURS; <see cref="SignedSetupVerifier"/> does, on the file itself. This keeps
/// requests on the known hosts and inside the limits, and sends nothing about the person or this copy.
///
/// REDIRECTS ARE FOLLOWED BY HAND, because each new address is checked before it is asked.
/// </remarks>
public sealed class DirectUpdateDownloader
{
    private const int BufferBytes = 128 * 1024;

    private readonly string _folder;
    private readonly Uri? _manifestAddress;
    private readonly string? _testHost;
    private readonly HttpClient _client;
    private readonly TimeSpan _checkLimit;
    private readonly TimeSpan _stallLimit;

    /// <param name="folder">Where downloaded Setup files are kept.</param>
    /// <param name="testAddress">The value of <see cref="DirectUpdatePolicy.ManifestAddressVariable"/>, or null.</param>
    /// <param name="messageHandler">Answers instead of the network, in a test.</param>
    /// <param name="checkLimit">The longest a whole check may take.</param>
    /// <param name="stallLimit">The longest a download may bring no data.</param>
    public DirectUpdateDownloader(
        string folder,
        string? testAddress = null,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? checkLimit = null,
        TimeSpan? stallLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
        _manifestAddress = DirectUpdatePolicy.ResolveManifestAddress(testAddress);
        _testHost = string.IsNullOrWhiteSpace(testAddress) ? null : _manifestAddress?.IdnHost;
        _client = SharedHttpClients.CreateClient(
            messageHandler,
            HttpClientProfile.NoRedirectNoCookies,
            Timeout.InfiniteTimeSpan);
        _checkLimit = checkLimit ?? DirectUpdatePolicy.CheckLimit;
        _stallLimit = stallLimit ?? DirectUpdatePolicy.StallLimit;
    }

    /// <summary>What update.json offers, or null when it could not be read in time or cannot be trusted to say anything.</summary>
    public async Task<DirectUpdateOffer?> ReadOfferAsync(CancellationToken cancellationToken = default)
    {
        if (_manifestAddress is null)
        {
            return null;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_checkLimit);
        try
        {
            using var response = await GetAsync(_manifestAddress, limit.Token).ConfigureAwait(false);
            if (response is null)
            {
                return null;
            }

            var body = await ReadManifestAsync(response.Content, limit.Token).ConfigureAwait(false);
            return body is null ? null : DirectUpdatePolicy.ParseManifest(body, _testHost);
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            return null;
        }
    }

    /// <summary>The path of the complete Setup for an offer, downloaded now or kept from an earlier press; null when it did not finish.</summary>
    /// <remarks>
    /// A COMPLETE FILE IS NOT A TRUSTED FILE. It has the right name and length, and whoever unpacks it verifies it first,
    /// every time. The download is written under a temporary name, so a cut one never carries the final name.
    /// </remarks>
    public async Task<string?> DownloadAsync(DirectUpdateOffer offer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var setup = Path.Combine(_folder, DirectUpdatePolicy.SetupFileName(offer.Version));
        var partial = setup + DirectUpdatePolicy.PartialSuffix;
        try
        {
            var kept = new FileInfo(setup);
            if (kept.Exists && kept.Length == offer.Size)
            {
                return setup;
            }

            Directory.CreateDirectory(_folder);
            if (!await FetchAsync(offer, partial, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            File.Move(partial, setup, overwrite: true);
            return setup;
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            return null;
        }
        finally
        {
            TryDelete(partial);
        }
    }

    /// <summary>Deletes the Setup files this copy no longer needs, and temporary files a cut download left.</summary>
    /// <remarks>Only names this feature writes, only in its own folder. A file that will not go is tried again at the next start.</remarks>
    public void RemoveLeftovers(UpdateVersion running)
    {
        try
        {
            if (!Directory.Exists(_folder))
            {
                return;
            }

            foreach (var path in Directory.GetFiles(_folder))
            {
                if (DirectUpdatePolicy.IsLeftover(Path.GetFileName(path), running))
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Housekeeping: a folder that cannot be read now is read at the next start.
        }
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

    private async Task<bool> FetchAsync(DirectUpdateOffer offer, string partial, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(_stallLimit);
        using var response = await GetAsync(offer.Address, stall.Token).ConfigureAwait(false);
        if (response is null ||
            (response.Content.Headers.ContentLength is { } announced && announced != offer.Size))
        {
            return false;
        }

        long written = 0;
        var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            var destination = new FileStream(
                partial,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferBytes,
                FileOptions.Asynchronous);
            await using (destination.ConfigureAwait(false))
            {
                var buffer = new byte[BufferBytes];
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), stall.Token).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > offer.Size)
                    {
                        return false;
                    }

                    stall.CancelAfter(_stallLimit);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return written == offer.Size;
    }

    /// <summary>The answer at the end of the redirects, or null when a step left the known hosts or was not a success.</summary>
    private async Task<HttpResponseMessage?> GetAsync(Uri address, CancellationToken cancellationToken)
    {
        for (var redirects = 0; DirectUpdatePolicy.IsAllowedAddress(address, _testHost); redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("User-Agent", DirectUpdatePolicy.UserAgent);
            var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return response;
            }

            var location = IsRedirect(response.StatusCode) ? response.Headers.Location : null;
            response.Dispose();
            if (redirects == DirectUpdatePolicy.MaximumRedirects ||
                location is null ||
                !Uri.TryCreate(address, location, out var next))
            {
                return null;
            }

            address = next;
        }

        return null;
    }

    private static async Task<byte[]?> ReadManifestAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > DirectUpdatePolicy.MaximumManifestBytes)
        {
            return null;
        }

        var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            // One byte more than allowed, so a body that is too long is seen and not cut.
            var buffer = new byte[DirectUpdatePolicy.MaximumManifestBytes + 1];
            var length = await source
                .ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            return length > DirectUpdatePolicy.MaximumManifestBytes ? null : buffer[..length];
        }
    }

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    // THE CALLER'S OWN CANCEL IS NOT A FAILURE and goes on up; a limit that ran out here is one.
    private static bool IsFailure(Exception exception, CancellationToken callersToken) =>
        !callersToken.IsCancellationRequested && exception is not (OutOfMemoryException or StackOverflowException);
}
