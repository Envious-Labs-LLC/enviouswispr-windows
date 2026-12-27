using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A line that drops in the middle of a download is asked for again for a minute of trying, said once, and
/// paused at once. The clock moves only when the downloader waits, so a minute of tries takes no time (#36).
/// </summary>
public sealed class DownloadPatienceTests : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(8);

    private readonly string _staging = Directory.CreateTempSubdirectory("EnviousWispr.Patience.").FullName;
    private readonly List<ModelDeliveryEvent> _events = [];
    private readonly SteppingClock _clock = new();
    private readonly byte[] _bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
    private int _asked;

    [Fact]
    public void ASilentLineIsDroppedAfterFifteenSecondsAndALostOneIsAskedForAMinute()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), new ModelDeliveryOptions().SilenceLimit);
        Assert.Equal(TimeSpan.FromSeconds(60), new ModelDeliveryOptions().LostLineLimit);
    }

    [Fact]
    public async Task ADroppedLineIsAskedForBeyondTheOrdinaryTriesAndTheDownloadFinishes()
    {
        var downloader = Downloader(from => _asked switch
        {
            1 => Cut(from, arrives: 8),
            <= 7 => throw new HttpRequestException("No connection."),
            _ => Rest(from),
        });

        var result = await Download(downloader);

        Assert.True(result.Succeeded);
        Assert.Equal(8, _asked);
        Assert.Equal(1, Count(ModelDeliveryEventCode.ConnectionLost));
        Assert.Equal(1, Count(ModelDeliveryEventCode.ConnectionRestored));
    }

    [Fact]
    public async Task ALineThatStaysGoneEndsTheRunAfterAMinuteOfTryingAndKeepsWhatArrived()
    {
        var downloader = Downloader(from =>
            _asked == 1 ? Cut(from, arrives: 8) : throw new HttpRequestException("No connection."));

        var result = await Download(downloader);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.InRange(_clock.Elapsed, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(68));
        Assert.Equal(8, new FileInfo(Path.Combine(_staging, "model.bin.partial")).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AComputerThatSleptGetsTheWholeMinuteAgainFromWaking(bool sleptDuringATry)
    {
        var hour = TimeSpan.FromHours(1);
        _clock.Overrun = wait => !sleptDuringATry && wait == 3 ? hour : TimeSpan.Zero;
        var downloader = Downloader(from =>
        {
            if (_asked == 1)
            {
                return Cut(from, arrives: 8);
            }

            if (sleptDuringATry && _asked == 4)
            {
                _clock.Advance(hour);
            }

            throw new HttpRequestException("No connection.");
        });

        await Download(downloader);

        // Three waits before the sleep, then the eight that make a minute.
        Assert.Equal(11, _clock.Waits);
    }

    [Fact]
    public async Task ASourceThatStartsOverAndIsCutStillRunsOutOfItsMinute()
    {
        // A source that ignores where it was asked to start: each try fetches the same eight bytes of the
        // whole file, slowly, so it lasts longer than a silent try ever could.
        var downloader = Downloader(_ => Answer(0, new StreamContent(
            new SlowCutStream(_bytes, cutAt: 8, _clock, TimeSpan.FromSeconds(9)))));

        var result = await Download(downloader).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.InRange(_asked, 2, 6);
    }

    [Fact]
    public async Task ARunThatNeverReceivedAByteEndsAfterItsOrdinaryTries()
    {
        var downloader = Downloader(_ => throw new HttpRequestException("No connection."));

        var result = await Download(downloader);

        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.Equal(4, _asked);
        Assert.Equal(0, Count(ModelDeliveryEventCode.ConnectionLost));
    }

    [Fact]
    public async Task AServerThatAnswersWithAnErrorGetsItsOrdinaryTriesOnly()
    {
        var downloader = Downloader(from =>
            _asked == 1 ? Cut(from, arrives: 8) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await Download(downloader);

        // The cut brought bytes, so the count of tries started over after it.
        Assert.Equal(5, _asked);
    }

    [Fact]
    public async Task PauseDuringAWaitStopsAtOnceAndAsksForNothingMore()
    {
        _clock.Held = true;
        var downloader = Downloader(from => Cut(from, arrives: 8));
        using var pause = new CancellationTokenSource();
        var run = downloader.DownloadArtifactAsync(_staging, Artifact(), 0, _bytes.Length, pause.Token);
        await _clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await pause.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _asked);
    }

    [Fact]
    public async Task AConnectionThatGoesSilentIsDroppedAndAskedForAnew()
    {
        // A person whose connection stops sending would otherwise watch a download that never moves again.
        // THE SILENCE IS ON A CLOCK ONLY THE SILENT STREAM MOVES. On the computer's own clock a slow machine let the
        // limit pass before the first bytes came, and then nothing had been lost. The hour is never waited for.
        var limit = TimeSpan.FromHours(1);
        var silence = new Deterministic.ManualClock();
        var downloader = Downloader(
            from => _asked == 1
                ? Answer(from, new StreamContent(new SilentStream(_bytes[..8], () => silence.Advance(limit))))
                : Rest(from),
            limit,
            silence);

        var result = await Download(downloader).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.Succeeded);
        Assert.Equal(2, _asked);
        Assert.Equal(1, Count(ModelDeliveryEventCode.ConnectionLost));
        Assert.Equal(1, Count(ModelDeliveryEventCode.ConnectionRestored));
    }

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    private Task<ModelDeliveryResult> Download(ArtifactDownloader downloader) =>
        downloader.DownloadArtifactAsync(_staging, Artifact(), 0, _bytes.Length, CancellationToken.None);

    private int Count(ModelDeliveryEventCode code) => _events.Count(e => e.Code == code);

    private ModelArtifact Artifact() => new(
        "model.bin",
        _bytes.Length,
        Convert.ToHexString(SHA256.HashData(_bytes)),
        [new Uri("https://example.invalid/model.bin")]);

    private HttpResponseMessage Rest(long from) => Answer(from, new ByteArrayContent(_bytes[(int)from..]));

    private HttpResponseMessage Cut(long from, int arrives) =>
        Answer(from, new StreamContent(new CutStream(_bytes.AsSpan((int)from, arrives).ToArray())));

    private HttpResponseMessage Answer(long from, HttpContent content)
    {
        var response = new HttpResponseMessage(from == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = content };
        response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
        if (from > 0)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, _bytes.Length - 1, _bytes.Length);
        }

        return response;
    }

    /// <summary>A downloader whose source is told the byte each request asks to start from.</summary>
    private ArtifactDownloader Downloader(
        Func<long, HttpResponseMessage> route,
        TimeSpan? silence = null,
        TimeProvider? silenceClock = null)
    {
        var handler = new Source(request =>
        {
            _asked++;
            return route(request.Headers.Range?.Ranges.Single().From ?? 0);
        });
        var observer = new Events(_events);
        var options = new ModelDeliveryOptions(RetryDelay: _ => Pause, Time: _clock);
        return new ArtifactDownloader(
            new ArtifactDownloadTransport(
                new HttpClient(handler, disposeHandler: false), silence ?? options.SilenceLimit, observer, silenceClock),
            options,
            observer);
    }

    private sealed class Source(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(route(request));
    }

    private sealed class Events(List<ModelDeliveryEvent> events) : IModelDeliveryObserver
    {
        public void Observe(ModelDeliveryEvent deliveryEvent) => events.Add(deliveryEvent);
    }

    private sealed class CutStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length
                ? base.ReadAsync(buffer, cancellationToken)
                : throw new IOException("Unable to read data from the transport connection.");
    }

    /// <summary>Delivers two bytes at a time, each taking a while, and then is cut.</summary>
    private sealed class SlowCutStream(byte[] bytes, int cutAt, SteppingClock clock, TimeSpan perRead)
        : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= cutAt)
            {
                throw new IOException("Unable to read data from the transport connection.");
            }

            clock.Advance(perRead);
            return base.ReadAsync(buffer.Length > 2 ? buffer[..2] : buffer, cancellationToken);
        }
    }

    /// <summary>Delivers its bytes and then says nothing until it is given up on.</summary>
    private sealed class SilentStream(byte[] bytes, Action goSilent) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }

            goSilent();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}

/// <summary>A clock that moves only when the code under test waits on it, or when a test says so.</summary>
internal sealed class SteppingClock : TimeProvider
{
    private long _now;

    /// <summary>How much longer than asked the given wait lasts, counted from one: a computer that slept.</summary>
    public Func<int, TimeSpan>? Overrun { get; set; }

    /// <summary>Waits never end, so a test can act while one is running.</summary>
    public bool Held { get; set; }

    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Waits { get; private set; }

    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _now));

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _now);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Waits++;
        Waiting.TrySetResult();
        if (!Held)
        {
            Advance(dueTime + (Overrun?.Invoke(Waits) ?? TimeSpan.Zero));
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new NoTimer();
    }

    private sealed class NoTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
