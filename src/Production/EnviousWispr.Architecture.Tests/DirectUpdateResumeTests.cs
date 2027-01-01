using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using EnviousWispr.Core.Distribution;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>A cut download of Setup goes on where it stopped, over the redirect GitHub answers with. Ref: #42.</summary>
public sealed class DirectUpdateResumeTests : IDisposable
{
    private const string Offered = "https://github.com/owner/repo/releases/download/v1.2.3/EnviousWispr-1.2.3-Setup.exe";
    private const string FileHost = "objects.githubusercontent.com";
    private const int CutAt = 15;

    private static readonly byte[] SetupBytes = Encoding.ASCII.GetBytes("a small stand-in for the bytes of Setup");

    private readonly string _folder = Directory.CreateTempSubdirectory("EnviousWispr.DirectUpdateResume.").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Setup => Path.Combine(_folder, "EnviousWispr-1.2.3-Setup.exe");

    private string Partial => Setup + DirectUpdatePolicy.PartialSuffix;

    private string Note => Setup + DirectUpdatePolicy.ResumeSuffix;

    [Fact]
    public async Task ACutDownloadGoesOnAfterARestart()
    {
        await CutAsync();
        var note = await File.ReadAllTextAsync(Note);
        Assert.Contains(Offered, note, StringComparison.Ordinal);
        Assert.DoesNotContain(FileHost, note, StringComparison.Ordinal);

        var network = new ReleaseNetwork();
        var path = await Downloader(network).DownloadAsync(Offer());

        Assert.Equal(Setup, path);
        Assert.Equal(SetupBytes, await File.ReadAllBytesAsync(Setup));
        Assert.Equal(Setup, Assert.Single(Directory.GetFiles(_folder)));
        Assert.Equal(
            [
                new Asked("github.com", "bytes=15-", "\"v1\"", "EnviousWispr"),
                new Asked(FileHost, "bytes=15-", "\"v1\"", "EnviousWispr"),
            ],
            network.Asked);
    }

    [Fact]
    public async Task AFileThatChangedOnTheServerStartsOver()
    {
        await CutAsync();
        await File.WriteAllBytesAsync(Partial, new byte[CutAt]);
        var network = new ReleaseNetwork { ETag = "\"v2\"" };

        Assert.Equal(Setup, await Downloader(network).DownloadAsync(Offer()));

        Assert.Equal(SetupBytes, await File.ReadAllBytesAsync(Setup));
        Assert.Equal("\"v1\"", network.Asked[^1].IfRange);
    }

    [Fact]
    public async Task ARangeRequestNeverGoesToAHostThatIsNotAllowed()
    {
        await CutAsync();
        var network = new ReleaseNetwork { RedirectHost = "evil.example" };

        Assert.Null(await Downloader(network).DownloadAsync(Offer()));

        Assert.Equal("github.com", Assert.Single(network.Asked).Host);
        Assert.Equal(CutAt, new FileInfo(Partial).Length);
        Assert.True(File.Exists(Note));
    }

    [Fact]
    public async Task AFileThatDoesNotHashLeavesNothing()
    {
        var offer = Offer() with { Sha256 = new string('0', 64) };

        Assert.Null(await Downloader(new ReleaseNetwork()).DownloadAsync(offer));

        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task FilesOfAnotherVersionGoBeforeADownload()
    {
        var older = Path.Combine(_folder, "EnviousWispr-1.2.2-Setup.exe");
        var notes = Path.Combine(_folder, "notes.txt");
        foreach (var path in new[]
        {
            older,
            older + DirectUpdatePolicy.PartialSuffix,
            older + DirectUpdatePolicy.ResumeSuffix,
            notes,
        })
        {
            await File.WriteAllBytesAsync(path, SetupBytes);
        }

        Assert.Equal(Setup, await Downloader(new ReleaseNetwork()).DownloadAsync(Offer()));

        Assert.Equal(
            new[] { Setup, notes }.Order(StringComparer.Ordinal),
            Directory.GetFiles(_folder).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RoomIsThreeTimesSetupAndAnUnreadableDiskHasNone()
    {
        var downloader = new DirectUpdateDownloader(_folder);

        // Halves and quarters of what is free now, so another program that writes meanwhile changes nothing.
        var free = new WindowsDiskSpaceProbe().GetAvailableBytes(_folder);

        Assert.True(downloader.HasRoomFor(Offer() with { Size = free / 4 }));
        Assert.False(downloader.HasRoomFor(Offer() with { Size = free / 2 }));
        Assert.True(new DirectUpdateDownloader(Path.Combine(_folder, "not", "there yet")).HasRoomFor(Offer()));
        Assert.False(new DirectUpdateDownloader(@"\\server.invalid\share\updates").HasRoomFor(Offer()));
    }

    // When this fails, an automatic update on a nearly full disk stops for good after a restart in the middle of its download.
    [Fact]
    public async Task WhatIsAlreadyDownloadedCountsAsRoom()
    {
        var needed = 3L * SetupBytes.Length;
        Assert.False(OnDisk(needed - 1).HasRoomFor(Offer()));

        await File.WriteAllBytesAsync(Partial, new byte[CutAt]);
        Assert.True(OnDisk(needed - CutAt).HasRoomFor(Offer()));
        Assert.False(OnDisk(needed - CutAt - 1).HasRoomFor(Offer()));

        File.Delete(Partial);
        await File.WriteAllBytesAsync(Setup, SetupBytes);
        Assert.True(OnDisk(needed - SetupBytes.Length).HasRoomFor(Offer()));
        Assert.False(OnDisk(needed - SetupBytes.Length - 1).HasRoomFor(Offer()));
    }

    private DirectUpdateDownloader OnDisk(long free) =>
        new(_folder, new ModelDeliveryOptions(), testAddress: null, new ReleaseNetwork(), checkLimit: null, new Disk(free));

    private sealed class Disk(long free) : IDiskSpaceProbe
    {
        public long GetAvailableBytes(string path) => free;
    }

    private static DirectUpdateOffer Offer()
    {
        Assert.True(UpdateUrgencyPolicy.TryParseVersion("1.2.3", out var version));
        return new(version, new Uri(Offered), SetupBytes.Length, Convert.ToHexString(SHA256.HashData(SetupBytes)));
    }

    /// <summary>A first download whose line drops after <see cref="CutAt"/> bytes and does not come back.</summary>
    private async Task CutAsync()
    {
        Assert.Null(await Downloader(new ReleaseNetwork { Cuts = true }).DownloadAsync(Offer()));
        Assert.False(File.Exists(Setup));
        Assert.Equal(SetupBytes[..CutAt], await File.ReadAllBytesAsync(Partial));
    }

    private DirectUpdateDownloader Downloader(HttpMessageHandler network) =>
        new(
            _folder,
            new ModelDeliveryOptions(RetryDelay: _ => TimeSpan.Zero, LostLinePatience: TimeSpan.Zero),
            testAddress: null,
            network,
            checkLimit: null);

    private sealed record Asked(string Host, string? Range, string? IfRange, string UserAgent);

    /// <summary>Answers as GitHub does: a redirect to a signed address, then the file or the asked part of it.</summary>
    private sealed class ReleaseNetwork : HttpMessageHandler
    {
        private bool _dropped;

        public List<Asked> Asked { get; } = [];

        public string ETag { get; init; } = "\"v1\"";

        public string RedirectHost { get; init; } = FileHost;

        /// <summary>The first answer with the file drops part way, and nothing answers after it.</summary>
        public bool Cuts { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_dropped)
            {
                throw new HttpRequestException("no network");
            }

            var ifRange = request.Headers.IfRange?.EntityTag?.Tag;
            Asked.Add(new(
                request.RequestUri!.Host,
                request.Headers.Range?.ToString(),
                ifRange,
                request.Headers.UserAgent.ToString()));
            if (request.RequestUri.Host == "github.com")
            {
                var signed = new Uri($"https://{RedirectHost}/file?signature={Asked.Count}");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = signed } });
            }

            var from = ifRange == ETag ? (int?)request.Headers.Range?.Ranges.Single().From : null;
            HttpContent content = Cuts
                ? new StreamContent(new DroppingStream(SetupBytes[..CutAt]))
                : new ByteArrayContent(SetupBytes[(from ?? 0)..]);
            _dropped = Cuts;
            content.Headers.ContentLength = SetupBytes.Length - (from ?? 0);
            if (from is { } start)
            {
                content.Headers.ContentRange = new ContentRangeHeaderValue(start, SetupBytes.Length - 1, SetupBytes.Length);
            }

            return Task.FromResult(new HttpResponseMessage(from is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = content,
                Headers = { ETag = new EntityTagHeaderValue(ETag) },
            });
        }
    }

    /// <summary>Brings these bytes and then fails, as a connection that was reset does.</summary>
    private sealed class DroppingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            return read > 0 ? read : throw new IOException("the connection was reset");
        }
    }
}
