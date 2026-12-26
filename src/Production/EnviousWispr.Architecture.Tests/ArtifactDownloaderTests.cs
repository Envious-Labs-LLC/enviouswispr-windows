using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The downloader on its own, with the staging directory inspected before the store's admission
/// would have tidied it: the shard path is tried first and its parts stay until the whole file
/// begins to arrive, an assembly that does not hash is reported before the fallback succeeds, and
/// a lost connection deletes nothing (#36).
/// </summary>
public sealed class ArtifactDownloaderTests : IDisposable
{
    private readonly string _staging = Directory.CreateTempSubdirectory("EnviousWispr.Downloader.").FullName;
    private readonly List<string> _requests = [];
    private readonly List<ModelDeliveryEvent> _events = [];

    [Fact]
    public async Task ThePartsOfAFailedShardRouteGoOnlyWhenTheWholeFileBeginsToArrive()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var partKeptWhenTheWholeFileWasAskedFor = false;
        var downloader = Downloader(path =>
        {
            if (path.EndsWith("/part0", StringComparison.Ordinal))
            {
                return Ok(bytes[..8]);
            }

            if (path.EndsWith("/part1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            partKeptWhenTheWholeFileWasAskedFor = File.Exists(Path.Combine(_staging, "model.bin.part0"));
            return Ok(bytes);
        });

        var result = await downloader.DownloadArtifactAsync(_staging, Sharded(bytes, bytes[..8], bytes[8..]), 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["/part0", "/part1", "/model.bin"], _requests);
        Assert.True(partKeptWhenTheWholeFileWasAskedFor);
        Assert.Equal(["model.bin"], Directory.GetFiles(_staging, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_staging, "model.bin")));
    }

    [Fact]
    public async Task ShardsThatMatchButDoNotMakeTheWholeAreReportedAndDiscardedBeforeTheWholeFileDecides()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var wrongHalf = Enumerable.Repeat((byte)0xFF, 8).ToArray();
        var downloader = Downloader(path =>
            path.EndsWith("/part0", StringComparison.Ordinal) ? Ok(bytes[..8])
            : path.EndsWith("/part1", StringComparison.Ordinal) ? Ok(wrongHalf)
            : Ok(bytes));

        var result = await downloader.DownloadArtifactAsync(_staging, Sharded(bytes, bytes[..8], wrongHalf), 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["/part0", "/part1", "/model.bin"], _requests);
        var mismatch = _events.FindIndex(e => e.Code == ModelDeliveryEventCode.SourceFailed && e.Failure == ModelDeliveryFailure.IntegrityMismatch);
        var verified = _events.FindLastIndex(e => e.Code == ModelDeliveryEventCode.ArtifactVerified);
        Assert.True(mismatch >= 0, "the assembly that did not hash was not reported");
        Assert.True(verified > mismatch, "the whole file was verified after the mismatch was reported");
        Assert.Equal(["model.bin"], Directory.GetFiles(_staging, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AnArtifactAlreadyInStagingIsNotAskedForAgain()
    {
        var bytes = new byte[] { 1, 2, 3 };
        await File.WriteAllBytesAsync(Path.Combine(_staging, "model.bin"), bytes);
        var downloader = Downloader(_ => throw new InvalidOperationException("nothing should be requested"));

        var result = await downloader.DownloadArtifactAsync(_staging, Whole(bytes), 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task ACutThenNoConnectionKeepsWhatArrivedThroughEveryRetry()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var online = true;
        var resumedFrom = new List<long>();
        var downloader = Downloader((path, from) =>
        {
            if (!online)
            {
                throw new HttpRequestException("No connection.");
            }

            if (resumedFrom.Count == 0)
            {
                resumedFrom.Add(from);
                online = false;
                return Cut(bytes, from, arrives: 8);
            }

            resumedFrom.Add(from);
            return Rest(bytes, from);
        });
        var artifact = TwoServers(bytes);

        var cut = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, cut.Failure);
        Assert.DoesNotContain("/two/model.bin", _requests);
        Assert.Equal(8, Length("model.bin.partial"));

        // Retry with the line still down: the second server is tried too, and nothing is thrown away for it.
        var offline = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, offline.Failure);
        Assert.Contains("/two/model.bin", _requests);
        Assert.Equal(8, Length("model.bin.partial"));

        online = true;
        var back = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.True(back.Succeeded);
        Assert.Equal([0L, 8L], resumedFrom);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_staging, "model.bin")));
    }

    [Fact]
    public async Task ASourceThatDiesForGoodPartWayStillEndsAtTheSecondOnTheNextRun()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var alive = true;
        var downloader = Downloader((path, from) =>
        {
            if (path == "/two/model.bin")
            {
                return Ok(bytes);
            }

            if (!alive)
            {
                throw new HttpRequestException("No such host.");
            }

            alive = false;
            return Cut(bytes, from, arrives: 8);
        });
        var artifact = TwoServers(bytes);

        Assert.False((await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None)).Succeeded);
        var next = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.True(next.Succeeded);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_staging, "model.bin")));
    }

    [Fact]
    public async Task ASourceWhoseBytesCannotBeResumedIsLeftForTheNextOne()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var downloader = Downloader((path, _) =>
        {
            if (path == "/two/model.bin")
            {
                return Ok(bytes);
            }

            // No version named, so every try starts over: holding on to this source would never end.
            var response = Cut(bytes, 0, arrives: 8);
            response.Headers.ETag = null;
            return response;
        });

        var result = await downloader.DownloadArtifactAsync(_staging, TwoServers(bytes), 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["/one/model.bin", "/one/model.bin", "/two/model.bin"], _requests);
    }

    [Fact]
    public async Task ResumableBytesCountEvenWhenAnUnresumableTryGotFurtherFirst()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var replies = 0;
        var downloader = Downloader((_, _) =>
        {
            if (replies++ > 0)
            {
                return Cut(bytes, 0, arrives: 4);
            }

            var unnamed = Cut(bytes, 0, arrives: 8);
            unnamed.Headers.ETag = null;
            return unnamed;
        });

        var result = await downloader.DownloadArtifactAsync(_staging, TwoServers(bytes), 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.Equal(["/one/model.bin", "/one/model.bin"], _requests);
        Assert.Equal(4, Length("model.bin.partial"));
    }

    [Fact]
    public async Task FiveCutsThatEachBroughtNewBytesStillEndComplete()
    {
        var bytes = Enumerable.Range(0, 30).Select(value => (byte)value).ToArray();
        var cuts = 0;
        var downloader = Downloader((_, from) => cuts++ < 5 ? Cut(bytes, from, arrives: 5) : Rest(bytes, from));

        var result = await downloader.DownloadArtifactAsync(_staging, Whole(bytes), 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(6, _requests.Count);
    }

    [Fact]
    public async Task ASourceThatStartsOverAndIsCutAtTheSamePlaceRunsOutOfTries()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var downloader = Downloader((_, _) => Cut(bytes, 0, arrives: 8));

        var result = await downloader.DownloadArtifactAsync(_staging, Whole(bytes), 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task ARetryWithNoConnectionAndTwoServersReportsOnlyWhatIsOnDisk()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var online = true;
        var downloader = Downloader((_, _) =>
        {
            if (!online)
            {
                throw new HttpRequestException("No connection.");
            }

            online = false;
            return Cut(bytes, 0, arrives: 8);
        });
        var artifact = TwoServers(bytes);

        await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);
        _events.Clear();
        _requests.Clear();
        var offline = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, offline.Failure);
        Assert.Contains("/two/model.bin", _requests);
        // The second server cannot resume the first one's bytes, and it may not report a start over them either.
        Assert.Equal([8L], _events.Select(report => report.CompletedBytes).OfType<long>());
    }

    [Fact]
    public async Task PartsThatArrivedSurviveARetryWithNoConnection()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var online = true;
        var downloader = Downloader((path, from) =>
        {
            if (!online)
            {
                throw new HttpRequestException("No connection.");
            }

            if (path == "/part0")
            {
                return Ok(bytes[..8]);
            }

            if (from > 0)
            {
                return Rest(bytes[8..], from);
            }

            online = false;
            return Cut(bytes[8..], 0, arrives: 4);
        });
        var artifact = Sharded(bytes, bytes[..8], bytes[8..]);

        var cut = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);
        _events.Clear();
        var offline = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, cut.Failure);
        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, offline.Failure);
        // The only progress an offline Retry may report is what is on disk, so the bar does not empty.
        Assert.Equal([12L], _events.Select(report => report.CompletedBytes).OfType<long>());
        Assert.Equal(8, Length("model.bin.part0"));
        Assert.Equal(4, Length("model.bin.part1.partial"));

        online = true;
        _requests.Clear();
        var back = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.True(back.Succeeded);
        Assert.Equal(["/part1"], _requests);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_staging, "model.bin")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    private static ModelArtifact Whole(byte[] bytes) =>
        new("model.bin", bytes.Length, Sha(bytes), [new Uri("https://whole.invalid/model.bin")]);

    private static ModelArtifact Sharded(byte[] bytes, byte[] part0, byte[] part1) => Whole(bytes) with
    {
        Parts =
        [
            new ModelArtifactPart(part0.Length, Sha(part0), [new Uri("https://shards.invalid/part0")]),
            new ModelArtifactPart(part1.Length, Sha(part1), [new Uri("https://shards.invalid/part1")]),
        ],
    };

    private long Length(string name) => new FileInfo(Path.Combine(_staging, name)).Length;

    private static ModelArtifact TwoServers(byte[] bytes) => Whole(bytes) with
    {
        Sources = [new Uri("https://one.invalid/one/model.bin"), new Uri("https://two.invalid/two/model.bin")],
    };

    /// <summary>Answers from <paramref name="from"/> and fails after <paramref name="arrives"/> bytes, as a reset does.</summary>
    private static HttpResponseMessage Cut(byte[] bytes, long from, int arrives)
    {
        var response = Answer(bytes, from, new StreamContent(new CutStream(bytes.AsSpan((int)from, arrives).ToArray())));
        // A real reply promises the whole rest of the file before the line drops.
        response.Content.Headers.ContentLength = bytes.Length - from;
        return response;
    }

    private static HttpResponseMessage Rest(byte[] bytes, long from) =>
        Answer(bytes, from, new ByteArrayContent(bytes[(int)from..]));

    private static HttpResponseMessage Answer(byte[] bytes, long from, HttpContent content)
    {
        var response = new HttpResponseMessage(from == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = content };
        response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
        if (from > 0)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, bytes.Length - 1, bytes.Length);
        }

        return response;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private ArtifactDownloader Downloader(Func<string, HttpResponseMessage> route) =>
        Downloader((path, _) => route(path));

    /// <summary>A downloader whose source is told the path and the byte the request asks to start from.</summary>
    private ArtifactDownloader Downloader(Func<string, long, HttpResponseMessage> route)
    {
        var handler = new RoutingHandler(request =>
        {
            _requests.Add(request.RequestUri!.AbsolutePath);
            return route(request.RequestUri.AbsolutePath, request.Headers.Range?.Ranges.Single().From ?? 0);
        });
        var observer = new RecordingObserver(_events);
        var options = new ModelDeliveryOptions(MaximumAttemptsPerSource: 1, RetryDelay: _ => TimeSpan.Zero, LostLinePatience: TimeSpan.Zero);
        return new ArtifactDownloader(
            new ArtifactDownloadTransport(new HttpClient(handler, disposeHandler: false), TimeSpan.FromSeconds(30), observer),
            options,
            observer);
    }

    private sealed class CutStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length
                ? base.ReadAsync(buffer, cancellationToken)
                : throw new IOException("Unable to read data from the transport connection.");
    }

    private sealed class RecordingObserver(List<ModelDeliveryEvent> events) : IModelDeliveryObserver
    {
        public void Observe(ModelDeliveryEvent modelDeliveryEvent) => events.Add(modelDeliveryEvent);
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(route(request));
    }
}
