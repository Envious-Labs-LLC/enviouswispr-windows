using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using EnviousWispr.Core.Networking;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

// Alone, because a proxy that stands in for the system's proxy can only be set for the whole process.
[CollectionDefinition("ProxySignIn", DisableParallelization = true)]
public sealed class ProxySignInAlone;

[Collection("ProxySignIn")]
public sealed class ProxySignInTests : IDisposable
{
    private const string Host = "models.proxy-733.invalid";

    [Theory]
    [InlineData("DESKTOP-1", "DESKTOP-1", false)] // a local or a Microsoft account
    [InlineData("desktop-1", "DESKTOP-1", false)]
    [InlineData("CONTOSO", "DESKTOP-1", true)] // a domain account
    [InlineData("AzureAD", "DESKTOP-1", true)] // an Entra account
    public void OnlyAWorkAccountsSignInIsOffered(string userDomain, string machine, bool offered) =>
        Assert.Equal(offered ? CredentialCache.DefaultCredentials : null, SharedHttpClients.ProxySignIn(userDomain, machine));

    [Fact]
    public void EveryPoolSignsInToAProxyOnlyAndChangesNoDownloadRule() =>
        Assert.All(Enum.GetValues<HttpClientProfile>(), profile =>
        {
            var pool = SharedHttpClients.PoolFor(new Uri($"https://{Host}/"), profile);
            Assert.Same(SharedHttpClients.ProxySignIn(Environment.UserDomainName, Environment.MachineName), pool.DefaultProxyCredentials);
            Assert.Null(pool.Credentials);
            Assert.Equal(DecompressionMethods.None, pool.AutomaticDecompression);
            Assert.Equal(int.MaxValue, pool.MaxConnectionsPerServer);
        });

    [Fact]
    public async Task AWorkSignInReachesTheProxyAndNoWebServerBehindItOrAfterARedirect()
    {
        using var rsa = RSA.Create(2048);
        using var made = new CertificateRequest($"CN={Host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        using var web = new LoopbackServer(
            async (stream, request) =>
            {
                var status = request.Line.Contains("/407", StringComparison.Ordinal) ? "407 Proxy Authentication Required" : "401 Unauthorized";
                await LoopbackServer.SendAsync(stream, status, "WWW-Authenticate: NTLM\r\nProxy-Authenticate: NTLM\r\n");
                return stream;
            },
            certificate);
        var behindTunnel = new ConcurrentQueue<LoopbackServer.Request>();
        using var proxy = new LoopbackServer(async (stream, request) =>
        {
            if (stream is SslStream)
            {
                behindTunnel.Enqueue(request);
                await (request.Line.Contains("/moved", StringComparison.Ordinal)
                    ? LoopbackServer.SendAsync(stream, "302 Found", $"Location: {web.Secure}moved\r\n")
                    : LoopbackServer.SendAsync(stream, "401 Unauthorized", "WWW-Authenticate: NTLM\r\n"));
                return stream;
            }

            if (!request.Has("Proxy-Authorization"))
            {
                await LoopbackServer.SendAsync(stream, "407 Proxy Authentication Required", "Proxy-Authenticate: NTLM\r\n");
                return stream;
            }

            await stream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            var tls = new SslStream(stream);
            await tls.AuthenticateAsServerAsync(certificate);
            return tls;
        });
        using var through = new ProxyFor(proxy.Address);
        using var handler = new SocketsHttpHandler
        {
            DefaultProxyCredentials = SharedHttpClients.ProxySignIn("AzureAD", "DESKTOP-1"),
            SslOptions = { RemoteCertificateValidationCallback = (_, shown, _, _) => shown?.GetCertHashString() == certificate.GetCertHashString() },
        };
        using var client = new HttpClient(handler);

        using var redirected = await client.GetAsync(new Uri($"https://{Host}/moved"));
        using var tunnel = await client.GetAsync(new Uri($"https://{Host}/asks"));
        using var direct = await client.GetAsync(new Uri($"{web.Secure}407"));

        Assert.Contains(proxy.Seen, request => request.Has("Proxy-Authorization"));
        Assert.Equal(HttpStatusCode.Unauthorized, redirected.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, tunnel.StatusCode);
        Assert.Equal(2, web.Seen.Count);
        Assert.Equal(2, behindTunnel.Count);
        Assert.DoesNotContain(web.Seen.Concat(behindTunnel), request => request.Has("Authorization") || request.Has("Proxy-Authorization"));
    }

    [Fact]
    public async Task AHomeAccountSendsNothingAndTheDownloadSaysTheNetworkWantsASignIn()
    {
        using var proxy = new LoopbackServer(async (stream, _) =>
        {
            await LoopbackServer.SendAsync(stream, "407 Proxy Authentication Required", "Proxy-Authenticate: NTLM\r\n");
            return stream;
        });
        using var through = new ProxyFor(proxy.Address);
        using var handler = new SocketsHttpHandler { DefaultProxyCredentials = SharedHttpClients.ProxySignIn("DESKTOP-1", "DESKTOP-1") };
        using var client = new HttpClient(handler);
        using var models = new ModelDeliveryTests.ModelFixture();
        var store = new ModelStore(models.CreateStoreDirectory(), client, models.Verifier, new Version(1, 0, 0));
        var payload = ModelDeliveryTests.ModelFixture.Payload("speech", "1.0.0", [1]) with
        {
            Files = [ModelDeliveryTests.ModelFixture.Artifact([1], new Uri($"https://{Host}/model.bin"))],
        };

        var result = await store.InstallAsync(models.Envelope(payload));

        Assert.Equal(ModelDeliveryFailure.ProxySignInRefused, result.Failure);
        Assert.Single(proxy.Seen); // one refusal is the answer: no second try
        Assert.DoesNotContain(proxy.Seen, request => request.Has("Proxy-Authorization"));
    }

    [Fact]
    public async Task TheSharedClientFollowsARedirectAndResumesACutDownload()
    {
        var bytes = Enumerable.Range(0, 4096).Select(value => (byte)value).ToArray();
        using var server = new LoopbackServer(async (stream, request) =>
        {
            if (request.Line.Contains("/model.bin", StringComparison.Ordinal))
            {
                await LoopbackServer.SendAsync(stream, "302 Found", "Location: /files/model\r\n");
                return stream;
            }

            var from = request.Has("Range") ? 1024 : 0;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {(from == 0 ? "200 OK" : "206 Partial Content")}\r\nETag: \"one\"\r\nContent-Length: {bytes.Length - from}\r\n" +
                (from == 0 ? "\r\n" : $"Content-Range: bytes {from}-{bytes.Length - 1}/{bytes.Length}\r\n\r\n")));
            await stream.WriteAsync(bytes.AsMemory(from, from == 0 ? 1024 : bytes.Length - from));
            return from == 0 ? null : stream; // the first answer is cut short
        });
        // The pool a model download leaves on, pointed at a server here.
        using var client = new HttpClient(SharedHttpClients.PoolFor(new Uri($"https://{Host}/")), disposeHandler: false);

        await DownloadsWholeAsync(client, new Uri($"{server.Address}model.bin"), bytes);

        Assert.Contains(server.Seen, request => request.Has("Range") && request.Has("If-Range"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8123/health")]
    [InlineData("http://127.1.2.3:8123/")]
    [InlineData("http://localhost:11434/api/tags")]
    [InlineData("https://LOCALHOST/")]
    [InlineData("http://[::1]:8123/")]
    [InlineData("http://[::ffff:127.0.0.1]:8123/")]
    public void AnAddressOnThisPcHasNoProxyRedirectCookieOrSignIn(string address) =>
        Assert.All(Enum.GetValues<HttpClientProfile>(), profile =>
        {
            var pool = SharedHttpClients.PoolFor(new Uri(address), profile);
            Assert.False(pool.UseProxy);
            Assert.False(pool.AllowAutoRedirect);
            Assert.False(pool.UseCookies);
            Assert.Null(pool.DefaultProxyCredentials);
            Assert.Null(pool.Credentials);
        });

    [Theory]
    [InlineData("http://localhost.example.com/", false)]
    [InlineData("http://192.168.1.20:11434/", false)]
    [InlineData("https://localhost.example.com/", true)]
    public void AnyOtherAddressKeepsTheNetworksProxyAndPlainHttpFollowsNoRedirect(string address, bool follows)
    {
        var pool = SharedHttpClients.PoolFor(new Uri(address));

        Assert.True(pool.UseProxy);
        Assert.Equal(follows, pool.AllowAutoRedirect);
    }

    // A second process, because .NET reads the proxy variables once. It costs that process's start.
    [Theory]
    [InlineData("127.0.0.1", 0, 1)]
    [InlineData(Host, 1, 0)]
    public async Task AProcessWithAProxyAsksItForNothingOnThisPc(string host, int atProxy, int atServer)
    {
        using var server = Answering();
        using var proxy = Answering();
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "EnviousWispr.ExitProbe.exe"))
        {
            ArgumentList = { "--get", $"http://{host}:{server.Address.Port}/" },
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["HTTP_PROXY"] = proxy.Address.ToString();
        start.Environment["NO_PROXY"] = string.Empty;

        using var child = Process.Start(start)!;
        var said = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();

        Assert.Equal("200", said.Trim());
        Assert.Equal((atProxy, atServer), (proxy.Seen.Count, server.Seen.Count));
    }

    [Fact]
    public async Task ARequestToThisPcReusesItsConnectionFollowsNoRedirectAndEndsWhenCancelled()
    {
        var connections = new ConcurrentDictionary<Stream, bool>();
        var asked = new TaskCompletionSource();
        using var server = new LoopbackServer(async (stream, request) =>
        {
            connections[stream] = true;
            if (request.Line.Contains("/never", StringComparison.Ordinal))
            {
                asked.SetResult(); // no answer is ever written
                return stream;
            }

            await LoopbackServer.SendAsync(stream, "302 Found", "Location: /elsewhere\r\n");
            return stream;
        });
        using var client = SharedHttpClients.CreateClient();
        client.BaseAddress = server.Address; // the address is read when a request is sent

        using var first = await client.GetAsync(new Uri("moved", UriKind.Relative));
        using var second = await client.GetAsync(new Uri("moved", UriKind.Relative));
        using var cancel = new CancellationTokenSource();
        var waiting = client.GetAsync(new Uri("never", UriKind.Relative), cancel.Token);
        await asked.Task;
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(HttpStatusCode.Found, second.StatusCode);
        Assert.Equal(3, server.Seen.Count);
        Assert.Single(connections);
    }

    [Fact]
    public async Task ASplitDownloadStillSaysTheNetworkWantsASignInWhenTheWholeFileFailsToo()
    {
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        using var proxy = new LoopbackServer(async (stream, request) =>
        {
            var status = request.Line.Contains("shards", StringComparison.Ordinal) ? "407 Proxy Authentication Required" : "404 Not Found";
            await LoopbackServer.SendAsync(stream, status, "Proxy-Authenticate: NTLM\r\n");
            return stream;
        });
        using var handler = new SocketsHttpHandler { Proxy = new WebProxy(proxy.Address) };
        using var client = new HttpClient(handler);
        using var models = new ModelDeliveryTests.ModelFixture();
        var store = new ModelStore(models.CreateStoreDirectory(), client, models.Verifier, new Version(1, 0, 0));
        var whole = ModelDeliveryTests.ModelFixture.Artifact(bytes, new Uri("https://whole.invalid/model.bin")) with
        {
            Parts = [ModelDeliveryTests.ModelFixture.Part(bytes, new Uri("https://shards.invalid/part0"))],
        };
        var payload = ModelDeliveryTests.ModelFixture.Payload("speech", "1.0.0", bytes) with { Files = [whole] };

        var result = await store.InstallAsync(models.Envelope(payload));

        Assert.Equal(ModelDeliveryFailure.ProxySignInRefused, result.Failure);
    }

    private static LoopbackServer Answering() => new(async (stream, _) =>
    {
        await LoopbackServer.SendAsync(stream, "200 OK", string.Empty);
        return stream;
    });

    /// <summary>A person whose proxy is slow to answer once still gets the model: the download is tried again.</summary>
    [Fact]
    public async Task AConnectLimitThatRunsOutIsATryThatIsRepeated()
    {
        byte[] bytes = [1, 2, 3];
        using var server = new LoopbackServer(async (stream, _) =>
        {
            await LoopbackServer.SendAsync(stream, "200 OK", string.Empty, bytes);
            return stream;
        });
        var connects = 0;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ConnectCallback = async (context, cancellationToken) =>
            {
                if (++connects == 1)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                // Made at once, so the limit, which only the first try is meant to reach, cannot cut this one.
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                socket.Connect(context.DnsEndPoint);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var client = new HttpClient(handler);

        await DownloadsWholeAsync(client, new Uri($"{server.Address}model.bin"), bytes);

        Assert.Equal(2, connects);
    }

    public void Dispose()
    {
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    private readonly string _staging = Directory.CreateTempSubdirectory("EnviousWispr.ProxySignIn.").FullName;

    private async Task DownloadsWholeAsync(HttpClient client, Uri source, byte[] bytes)
    {
        var downloader = new ArtifactDownloader(
            new ArtifactDownloadTransport(client, TimeSpan.FromSeconds(30)),
            new ModelDeliveryOptions(MaximumAttemptsPerSource: 2, RetryDelay: _ => TimeSpan.Zero));
        var artifact = ModelDeliveryTests.ModelFixture.Artifact(bytes, source);

        var result = await downloader.DownloadArtifactAsync(_staging, artifact, 0, bytes.Length, CancellationToken.None);

        Assert.True(result.Succeeded, result.Failure.ToString());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(_staging, "model.bin")));
    }

    /// <summary>Stands in as the system's proxy for the one made-up host, until disposed.</summary>
    private sealed class ProxyFor : IWebProxy, IDisposable
    {
        private readonly IWebProxy _before = HttpClient.DefaultProxy;
        private readonly Uri _proxy;

        public ProxyFor(Uri proxy)
        {
            _proxy = proxy;
            HttpClient.DefaultProxy = this;
        }

        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => _proxy;
        public bool IsBypassed(Uri host) => !string.Equals(host.Host, Host, StringComparison.OrdinalIgnoreCase);
        public void Dispose() => HttpClient.DefaultProxy = _before;
    }

    /// <summary>A server on 127.0.0.1 that answers each request head as the test says; null closes the line.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Stream, Request, Task<Stream?>> _answer;
        private readonly X509Certificate2? _certificate;

        public LoopbackServer(Func<Stream, Request, Task<Stream?>> answer, X509Certificate2? certificate = null)
        {
            _answer = answer;
            _certificate = certificate;
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _ = AcceptAsync();
        }

        public Uri Address { get; }
        public Uri Secure => new UriBuilder(Address) { Scheme = "https" }.Uri;
        public ConcurrentQueue<Request> Seen { get; } = [];

        public static async Task SendAsync(Stream stream, string status, string headers, byte[]? body = null)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}Content-Length: {body?.Length ?? 0}\r\n\r\n"));
            await stream.WriteAsync(body ?? []);
        }

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync());
                }
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        }

        private async Task ServeAsync(TcpClient connection)
        {
            using var owned = connection;
            Stream? stream = connection.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            try
            {
                if (_certificate is not null)
                {
                    var tls = new SslStream(stream);
                    await tls.AuthenticateAsServerAsync(_certificate);
                    stream = tls;
                }

                while (stream is not null && await stream.ReadAsync(one) == 1)
                {
                    head.Append((char)one[0]);
                    if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n")
                    {
                        var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        var request = new Request(lines[0], lines[1..]);
                        head.Clear();
                        Seen.Enqueue(request);
                        stream = await _answer(stream, request);
                    }
                }
            }
            catch (IOException)
            {
                // The client hung up.
            }
        }

        public sealed record Request(string Line, string[] Headers)
        {
            public bool Has(string name) =>
                Headers.Any(header => header.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
        }
    }
}
