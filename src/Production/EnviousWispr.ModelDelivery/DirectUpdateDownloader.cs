using System.Net;
using System.Runtime.CompilerServices;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.Networking;

[assembly: InternalsVisibleTo("EnviousWispr.Architecture.Tests")]

namespace EnviousWispr.ModelDelivery;

/// <summary>Reads update.json and downloads the Setup it points to, for a copy installed from our website. Ref: #42.</summary>
/// <remarks>
/// NOTHING HERE DECIDES WHETHER A FILE IS OURS; the signature check does, on the file itself. This keeps requests on
/// the known hosts and inside the limits, and sends nothing about the person or this copy.
///
/// THE FILE IS FETCHED BY <see cref="ArtifactDownloader"/>, as a model is: it goes on where it stopped, also after a
/// restart, and the SHA-256 of update.json says that it is whole.
/// </remarks>
public sealed class DirectUpdateDownloader
{
    // Setup, the package taken out of it, and what the updater unpacks from that stand on the disk together.
    private const int RoomPerSetup = 3;

    private readonly string _folder;
    private readonly Uri? _manifestAddress;
    private readonly string? _testHost;
    private readonly HttpClient _client;
    private readonly TimeSpan _checkLimit;
    private readonly ModelDeliveryOptions _options;
    private readonly IDiskSpaceProbe _disk;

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
        : this(
            folder,
            new ModelDeliveryOptions(RequestTimeout: stallLimit ?? DirectUpdatePolicy.StallLimit),
            testAddress,
            messageHandler,
            checkLimit)
    {
    }

    /// <summary>The same, with the waits between tries and the room on the disk chosen by a test.</summary>
    internal DirectUpdateDownloader(
        string folder,
        ModelDeliveryOptions options,
        string? testAddress,
        HttpMessageHandler? messageHandler,
        TimeSpan? checkLimit,
        IDiskSpaceProbe? disk = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(options);
        _folder = folder;
        _options = options;
        _disk = disk ?? new WindowsDiskSpaceProbe();
        _manifestAddress = DirectUpdatePolicy.ResolveManifestAddress(testAddress);
        _testHost = string.IsNullOrWhiteSpace(testAddress) ? null : _manifestAddress?.IdnHost;
        _client = SharedHttpClients.CreateClient(
            new WebsiteRedirectHandler(
                _testHost,
                messageHandler ?? SharedHttpClients.GetHandler(HttpClientProfile.NoRedirectNoCookies)),
            timeout: Timeout.InfiniteTimeSpan);
        _checkLimit = checkLimit ?? DirectUpdatePolicy.CheckLimit;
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
            using var response = await _client
                .GetAsync(_manifestAddress, HttpCompletionOption.ResponseHeadersRead, limit.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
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

    /// <summary>Whether the disk has room to download this offer and to install it; false when that cannot be read.</summary>
    /// <remarks>What is already here of it counts, or a download that filled the last free room would never be finished.</remarks>
    public bool HasRoomFor(DirectUpdateOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        try
        {
            return _disk.GetAvailableBytes(_folder) + BytesHere(offer) >= RoomPerSetup * offer.Size;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return false;
        }
    }

    private long BytesHere(DirectUpdateOffer offer)
    {
        var setup = new FileInfo(Path.Combine(_folder, DirectUpdatePolicy.SetupFileName(offer.Version)));
        var partial = new FileInfo(setup.FullName + DirectUpdatePolicy.PartialSuffix);
        return Math.Min(offer.Size, setup.Exists ? setup.Length : partial.Exists ? partial.Length : 0);
    }

    /// <summary>The path of the complete Setup for an offer, downloaded now or kept from earlier; null when it did not finish.</summary>
    /// <remarks>
    /// A COMPLETE FILE IS NOT A TRUSTED FILE. It has the right length and hash, and whoever unpacks it verifies it
    /// first, every time. The download is written under a temporary name, so a cut one never carries the final name;
    /// what arrived stays, and the next call goes on from it.
    /// </remarks>
    public async Task<string?> DownloadAsync(DirectUpdateOffer offer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var name = DirectUpdatePolicy.SetupFileName(offer.Version);
        try
        {
            Directory.CreateDirectory(_folder);
            DeleteWhere(file => DirectUpdatePolicy.IsOfAnotherVersion(file, offer.Version));
            var downloader = new ArtifactDownloader(
                new ArtifactDownloadTransport(_client, _options.SilenceLimit),
                _options);
            var result = await downloader
                .DownloadArtifactAsync(
                    _folder,
                    new ModelArtifact(name, offer.Size, offer.Sha256, [offer.Address]),
                    completedBeforeArtifact: 0,
                    totalBytes: offer.Size,
                    cancellationToken)
                .ConfigureAwait(false);
            return result.Succeeded ? Path.Combine(_folder, name) : null;
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            return null;
        }
    }

    /// <summary>Deletes the Setup files this copy no longer needs, and temporary files nothing can go on from.</summary>
    /// <remarks>Only names this feature writes, only in its own folder. A file that will not go is tried again at the next start.</remarks>
    public void RemoveLeftovers(UpdateVersion running)
    {
        try
        {
            DeleteWhere(file => DirectUpdatePolicy.IsLeftover(file, running));
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Housekeeping: a folder that cannot be read now is read at the next start.
        }
    }

    private void DeleteWhere(Func<string, bool> unwanted)
    {
        if (!Directory.Exists(_folder))
        {
            return;
        }

        foreach (var path in Directory.GetFiles(_folder))
        {
            if (!unwanted(Path.GetFileName(path)))
            {
                continue;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // A file that will not go stays for the next download or start.
            }
        }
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

    // THE CALLER'S OWN CANCEL IS NOT A FAILURE and goes on up; a limit that ran out here is one.
    private static bool IsFailure(Exception exception, CancellationToken callersToken) =>
        !callersToken.IsCancellationRequested && exception is not (OutOfMemoryException or StackOverflowException);
}
