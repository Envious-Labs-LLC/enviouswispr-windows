using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Services.Distribution;

namespace EnviousWispr.Architecture.Tests;

public sealed class EgMDeliveryAndLocatorTests
{
    [Fact]
    public void BundledEgMManifestMatchesCatalogAndUsesEmptySourcesForShardedShard2()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        var loaded = BundledModelManifests.Load(EgMModelCatalog.ModelId, verifier);

        Assert.True(loaded.Succeeded, loaded.Status.ToString());
        var payload = loaded.Manifest!.Payload;
        Assert.Equal(EgMModelCatalog.ModelId, payload.ModelId);
        Assert.Equal(EgMModelCatalog.Version, payload.Version);
        Assert.Equal("0.1.0", payload.MinimumAppVersion);
        Assert.Equal(new Uri("https://models.enviouswispr.com/egm/EG-M-MODEL-LICENSE.txt"), payload.License.Url);
        Assert.Equal(26, payload.Files.Count);
        Assert.Equal(EgMModelCatalog.DownloadSizeBytes, payload.Files.Sum(file => file.SizeBytes));
        Assert.Equal(EgMModelCatalog.AllExpectedRelativePaths(), payload.Files.Select(file => file.RelativePath));

        var shard2 = Assert.Single(payload.Files, file => file.RelativePath == EgMModelCatalog.GetBaseShardFileName(2));
        Assert.Equal(566_231_232L, shard2.SizeBytes);
        Assert.True(shard2.IsSharded);
        Assert.Empty(shard2.Sources);
        Assert.NotNull(shard2.Parts);
        Assert.Equal(2, shard2.Parts!.Count);
        Assert.Equal(
            "https://models.enviouswispr.com/egm/egm-1.0-g4-12b-biz-v2/egm-base-00002-of-00024.gguf.part1",
            shard2.Parts[0].Sources[0].AbsoluteUri);
        Assert.Equal(
            "https://models.enviouswispr.com/egm/egm-1.0-g4-12b-biz-v2/egm-base-00002-of-00024.gguf.part2",
            shard2.Parts[1].Sources[0].AbsoluteUri);
        Assert.All(shard2.Parts, part => Assert.Equal(283_115_616L, part.SizeBytes));
    }

    [Fact]
    public void ManifestVerifierRejectsEmptySourcesUnlessSharded()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        var nonShardedEmpty = BuildBundledManifest(
            "nonsharded-empty",
            [
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "file.bin",
                    ["sizeBytes"] = 4,
                    ["sha256"] = ShaHex([1, 2, 3, 4]),
                    ["sources"] = Array.Empty<string>(),
                },
            ]);
        Assert.Equal(ManifestVerificationStatus.InvalidPayload, verifier.VerifyBundled(nonShardedEmpty).Status);

        var shardedEmptyParts = BuildBundledManifest(
            "sharded-empty-parts",
            [
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "file.bin",
                    ["sizeBytes"] = 4,
                    ["sha256"] = ShaHex([1, 2, 3, 4]),
                    ["sources"] = Array.Empty<string>(),
                    ["parts"] = Array.Empty<object>(),
                },
            ]);
        Assert.Equal(ManifestVerificationStatus.InvalidPayload, verifier.VerifyBundled(shardedEmptyParts).Status);
    }

    [Fact]
    public void CloudModelDisplayNamesFormatsEgMWithoutAlteringOllama()
    {
        Assert.Equal("EG-M", CloudModelDisplayNames.Format("eg-m", PolishProvider.EgM));
        Assert.Equal("EG-M", CloudModelDisplayNames.Format("eg-m"));
        Assert.Equal("EG-M", CloudModelDisplayNames.Format("egm"));
        Assert.Equal("eg-m", CloudModelDisplayNames.Format("eg-m", PolishProvider.Ollama));
    }

    [Fact]
    public async Task ModelStoreDownloadsNonShardedFilesConcurrentlyThenAssemblesEmptySourcesShardWithMonotonicProgress()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        var filesPayload = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var manifestFiles = new List<object>();

        for (var i = 1; i <= 8; i++)
        {
            var rel = $"shard-{i:D2}.gguf";
            var content = Enumerable.Range(0, 2048).Select(v => (byte)((v + i) % 251)).ToArray();
            filesPayload[rel] = content;
            manifestFiles.Add(new Dictionary<string, object?>
            {
                ["relativePath"] = rel,
                ["sizeBytes"] = content.Length,
                ["sha256"] = ShaHex(content),
                ["sources"] = new[] { $"https://mirror.invalid/egm/{rel}" },
            });
        }

        var shardedBytes = Enumerable.Range(0, 3000).Select(v => (byte)((v * 3) % 247)).ToArray();
        var part1 = shardedBytes[..1500];
        var part2 = shardedBytes[1500..];
        filesPayload["big.gguf.part1"] = part1;
        filesPayload["big.gguf.part2"] = part2;
        manifestFiles.Add(new Dictionary<string, object?>
        {
            ["relativePath"] = "big.gguf",
            ["sizeBytes"] = shardedBytes.Length,
            ["sha256"] = ShaHex(shardedBytes),
            ["sources"] = Array.Empty<string>(),
            ["parts"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["sizeBytes"] = part1.Length,
                    ["sha256"] = ShaHex(part1),
                    ["sources"] = new List<string> { "https://mirror.invalid/egm/big.gguf.part1" },
                },
                new Dictionary<string, object?>
                {
                    ["sizeBytes"] = part2.Length,
                    ["sha256"] = ShaHex(part2),
                    ["sources"] = new List<string> { "https://mirror.invalid/egm/big.gguf.part2" },
                },
            },
        });

        var manifest = verifier.VerifyBundled(BuildBundledManifest("egm-concurrent-test", manifestFiles));
        Assert.True(manifest.Succeeded, manifest.Status.ToString());

        var activeConcurrent = 0;
        var maxConcurrent = 0;
        var firstWaveEntered = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestedOrder = new System.Collections.Concurrent.ConcurrentQueue<string>();

        using var handler = new AsyncRoutingHandler(async (request, token) =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            requestedOrder.Enqueue(name);
            var current = Interlocked.Increment(ref activeConcurrent);
            UpdateMax(ref maxConcurrent, current);
            try
            {
                if (name.StartsWith("shard-", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref firstWaveEntered) >= 4)
                    {
                        gate.TrySetResult();
                    }
                    else
                    {
                        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    }
                }

                await Task.Delay(15, token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(filesPayload[name]),
                };
            }
            finally
            {
                Interlocked.Decrement(ref activeConcurrent);
            }
        });

        var observer = new MonotonicProgressObserver();
        var root = Directory.CreateTempSubdirectory("EnviousWispr.EgMConcurrent.").FullName;
        try
        {
            var store = new ModelStore(
                root,
                new HttpClient(handler, disposeHandler: false),
                verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(long.MaxValue),
                observer,
                new ModelDeliveryOptions(DiskReserveBytes: 0, MaximumAttemptsPerSource: 1, RetryDelay: _ => TimeSpan.Zero));

            var result = await store.InstallAsync(manifest.Manifest!);
            Assert.True(result.Succeeded, result.Failure.ToString());
            Assert.InRange(maxConcurrent, 2, ModelStore.DefaultMaxConcurrentDownloads);

            // Sharded file must run after all non-sharded files.
            var requests = requestedOrder.ToArray();
            var lastShardIdx = Array.FindLastIndex(requests, r => r.StartsWith("shard-", StringComparison.Ordinal));
            var firstPartIdx = Array.FindIndex(requests, r => r.StartsWith("big.gguf.part", StringComparison.Ordinal));
            Assert.True(lastShardIdx >= 0 && firstPartIdx > lastShardIdx);

            // Monotonic progress checks.
            Assert.False(observer.Decreased, "Observed CompletedBytes decrease during concurrent install");
            var expectedTotal = manifest.Manifest!.Payload.Files.Sum(f => f.SizeBytes);
            Assert.Equal(expectedTotal, observer.MaxObserved);
            Assert.Equal(shardedBytes, await File.ReadAllBytesAsync(Path.Combine(result.Installed!.DirectoryPath, "big.gguf")));
            Assert.True((await store.OpenActiveOfflineAsync("egm-concurrent-test")).Succeeded);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentInstallCancelsSiblingDownloadsWhenOneFileFailsAndPreservesSharedPatience()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        var fileBytes = Enumerable.Range(0, 512).Select(v => (byte)(v % 239)).ToArray();
        var sha = ShaHex(fileBytes);

        // 1. Sibling failure cancels pending/active siblings promptly without admitting partial state.
        var failManifest = verifier.VerifyBundled(BuildBundledManifest(
            "egm-concurrent-cancel",
            Enumerable.Range(1, 6).Select(i => (object)new Dictionary<string, object?>
            {
                ["relativePath"] = $"f-{i}.bin",
                ["sizeBytes"] = fileBytes.Length,
                ["sha256"] = sha,
                ["sources"] = new[] { $"https://mirror.invalid/egm/f-{i}.bin" },
            }).ToArray()));
        Assert.True(failManifest.Succeeded);

        var siblingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failHandler = new AsyncRoutingHandler(async (req, token) =>
        {
            var name = Path.GetFileName(req.RequestUri!.AbsolutePath);
            if (name == "f-1.bin")
            {
                await siblingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            try
            {
                siblingEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            catch (OperationCanceledException)
            {
                siblingCancelled.TrySetResult();
                throw;
            }
        });
        var root1 = Directory.CreateTempSubdirectory("EnviousWispr.EgMCancel.").FullName;
        try
        {
            var store = new ModelStore(
                root1,
                new HttpClient(failHandler, disposeHandler: false),
                verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(long.MaxValue),
                options: new ModelDeliveryOptions(DiskReserveBytes: 0, MaximumAttemptsPerSource: 1, RetryDelay: _ => TimeSpan.Zero));
            var failed = await store.InstallAsync(failManifest.Manifest!).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(failed.Succeeded);
            Assert.Equal(ModelDeliveryFailure.SourceRejected, failed.Failure);
            await siblingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Directory.Delete(root1, recursive: true);
        }

        // 2. Shared patience lets a concurrent file survive transient network loss after another file delivered bytes.
        var patienceManifest = verifier.VerifyBundled(BuildBundledManifest(
            "egm-concurrent-patience",
            [
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "a.bin",
                    ["sizeBytes"] = fileBytes.Length,
                    ["sha256"] = sha,
                    ["sources"] = new List<string> { "https://mirror.invalid/egm/a.bin" },
                },
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "b.bin",
                    ["sizeBytes"] = fileBytes.Length,
                    ["sha256"] = sha,
                    ["sources"] = new List<string> { "https://mirror.invalid/egm/b.bin" },
                },
            ]));
        Assert.True(patienceManifest.Succeeded);

        var aDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bAttempts = 0;
        using var patienceHandler = new AsyncRoutingHandler(async (req, token) =>
        {
            var name = Path.GetFileName(req.RequestUri!.AbsolutePath);
            if (name == "a.bin")
            {
                aDelivered.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileBytes) };
            }

            await aDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (Interlocked.Increment(ref bAttempts) <= 4)
            {
                throw new HttpRequestException("Transient drop");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileBytes) };
        });
        var root2 = Directory.CreateTempSubdirectory("EnviousWispr.EgMPatience.").FullName;
        try
        {
            var store = new ModelStore(
                root2,
                new HttpClient(patienceHandler, disposeHandler: false),
                verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(long.MaxValue),
                options: new ModelDeliveryOptions(
                    DiskReserveBytes: 0,
                    MaximumAttemptsPerSource: 1,
                    RetryDelay: _ => TimeSpan.Zero,
                    LostLinePatience: TimeSpan.FromSeconds(30)));
            var ok = await store.InstallAsync(patienceManifest.Manifest!).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(ok.Succeeded, ok.Failure.ToString());
            Assert.True(bAttempts >= 5);
        }
        finally
        {
            Directory.Delete(root2, recursive: true);
        }
    }

    [Fact]
    public async Task EmptySourcesShardedArtifactFailsCleanlyWithoutWholeFileFallbackOnMissingOrCorruptParts()
    {
        var verifier = new ModelManifestVerifier(new Dictionary<string, string>());
        var wholeBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var part1 = wholeBytes[..32];
        var part2 = wholeBytes[32..];
        var manifest = verifier.VerifyBundled(BuildBundledManifest(
            "egm-shard-fail",
            [
                new Dictionary<string, object?>
                {
                    ["relativePath"] = "big.gguf",
                    ["sizeBytes"] = wholeBytes.Length,
                    ["sha256"] = ShaHex(wholeBytes),
                    ["sources"] = Array.Empty<string>(),
                    ["parts"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["sizeBytes"] = part1.Length,
                            ["sha256"] = ShaHex(part1),
                            ["sources"] = new List<string> { "https://mirror.invalid/egm/big.gguf.part1" },
                        },
                        new Dictionary<string, object?>
                        {
                            ["sizeBytes"] = part2.Length,
                            ["sha256"] = ShaHex(part2),
                            ["sources"] = new List<string> { "https://mirror.invalid/egm/big.gguf.part2" },
                        },
                    },
                },
            ]));
        Assert.True(manifest.Succeeded);

        // Missing part2 -> SourceRejected and zero whole-file requests.
        var missingRequests = new List<string>();
        using var missingHandler = new AsyncRoutingHandler((req, _) =>
        {
            missingRequests.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(req.RequestUri.AbsolutePath.EndsWith(".part1", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(part1) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var root1 = Directory.CreateTempSubdirectory("EnviousWispr.EgMFail1.").FullName;
        try
        {
            var store = new ModelStore(
                root1,
                new HttpClient(missingHandler, disposeHandler: false),
                verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(long.MaxValue),
                options: new ModelDeliveryOptions(DiskReserveBytes: 0, MaximumAttemptsPerSource: 1, RetryDelay: _ => TimeSpan.Zero));
            var missingResult = await store.InstallAsync(manifest.Manifest!);
            Assert.False(missingResult.Succeeded);
            Assert.Equal(ModelDeliveryFailure.SourceRejected, missingResult.Failure);
            Assert.Equal(["/egm/big.gguf.part1", "/egm/big.gguf.part2"], missingRequests);
        }
        finally
        {
            Directory.Delete(root1, recursive: true);
        }

        // Corrupt part2 -> IntegrityMismatch and zero whole-file requests.
        using var corruptHandler = new AsyncRoutingHandler((req, _) =>
        {
            var payload = req.RequestUri!.AbsolutePath.EndsWith(".part1", StringComparison.Ordinal)
                ? part1
                : part2.Select(b => (byte)(b ^ 0xFF)).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        });
        var root2 = Directory.CreateTempSubdirectory("EnviousWispr.EgMFail2.").FullName;
        try
        {
            var store = new ModelStore(
                root2,
                new HttpClient(corruptHandler, disposeHandler: false),
                verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(long.MaxValue),
                options: new ModelDeliveryOptions(DiskReserveBytes: 0, MaximumAttemptsPerSource: 1, RetryDelay: _ => TimeSpan.Zero));
            var corruptResult = await store.InstallAsync(manifest.Manifest!);
            Assert.False(corruptResult.Succeeded);
            Assert.Equal(ModelDeliveryFailure.IntegrityMismatch, corruptResult.Failure);
        }
        finally
        {
            Directory.Delete(root2, recursive: true);
        }
    }

    [Fact]
    public void EgMRuntimeLocatorRequiresAll26FilesValidGgufHeadersAndNeverUsesAlphabeticalDiscovery()
    {
        var dir = Directory.CreateTempSubdirectory("EnviousWispr.EgMLocator.").FullName;
        try
        {
            WriteCompleteEgMDirectory(dir);

            // Alphabetical *.gguf puts egm-12b-biz-dpo-v2-lora.gguf BEFORE egm-base-00001-of-00024.gguf;
            // EgMRuntimeLocator must ALWAYS resolve exact BaseEntryFileName and LoraAdapterFileName.
            var sorted = Directory.EnumerateFiles(dir, "*.gguf").Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(EgMModelCatalog.LoraAdapterFileName, sorted[0]);

            var resolved = EgMRuntimeLocator.TryResolveInDirectory(dir);
            Assert.NotNull(resolved);
            Assert.Equal(Path.Combine(dir, EgMModelCatalog.BaseEntryFileName), resolved!.BaseEntryPath);
            Assert.Equal(Path.Combine(dir, EgMModelCatalog.LoraAdapterFileName), resolved.LoraAdapterPath);
            Assert.Equal(Path.Combine(dir, EgMModelCatalog.LicenseFileName), resolved.LicensePath);
            Assert.True(EgMRuntimeLocator.IsModelDirectoryReady(dir));

            // Invalid GGUF header in shard 24 fails readiness.
            var shard24 = Path.Combine(dir, EgMModelCatalog.GetBaseShardFileName(24));
            File.WriteAllBytes(shard24, "BAD!"u8.ToArray());
            Assert.Null(EgMRuntimeLocator.TryResolveInDirectory(dir));
            Assert.False(EgMRuntimeLocator.IsModelDirectoryReady(dir));

            // Restore shard 24, zero-length LICENSE.txt fails readiness.
            File.WriteAllBytes(shard24, "GGUF\x03\x00\x00\x00"u8.ToArray());
            Assert.True(EgMRuntimeLocator.IsModelDirectoryReady(dir));
            var licensePath = Path.Combine(dir, EgMModelCatalog.LicenseFileName);
            File.WriteAllBytes(licensePath, []);
            Assert.False(EgMRuntimeLocator.IsModelDirectoryReady(dir));

            // Restore LICENSE.txt, delete shard 2 -> fails readiness.
            File.WriteAllText(licensePath, "Apache-2.0");
            File.Delete(Path.Combine(dir, EgMModelCatalog.GetBaseShardFileName(2)));
            Assert.False(EgMRuntimeLocator.IsModelDirectoryReady(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EgMRuntimeLocatorServerResolutionEnforcesStoreAndDirectSafetyRules()
    {
        var baseDir = @"C:\Program Files\EnviousWispr";
        var dataDir = @"C:\Users\%USERNAME%\AppData\Local\Envious Labs\EnviousWispr";
        var bundled = Path.Combine(baseDir, "runtime", "llama-server.exe");
        var provisioned = Path.Combine(dataDir, "runtime", "llama.cpp", "llama-server.exe");

        Assert.Equal(
            bundled,
            EgMRuntimeLocator.ResolveServerExecutable(
                baseDir, dataDir, isReleasedCopy: true, environmentOverride: @"C:\evil\llama-server.exe", fileExists: _ => true));
        Assert.Equal(
            @"C:\dev\llama-server.exe",
            EgMRuntimeLocator.ResolveServerExecutable(
                baseDir, dataDir, isReleasedCopy: false, environmentOverride: @"C:\dev\llama-server.exe", fileExists: _ => true));
        Assert.Equal(
            provisioned,
            EgMRuntimeLocator.ResolveServerExecutable(
                baseDir, dataDir, isReleasedCopy: false, environmentOverride: null, fileExists: path => path == provisioned));
        Assert.Equal(
            bundled,
            EgMRuntimeLocator.ResolveServerExecutable(
                baseDir, dataDir, isReleasedCopy: false, environmentOverride: null, fileExists: _ => false));
    }

    private static void WriteCompleteEgMDirectory(string dir)
    {
        var ggufHeader = "GGUF\x03\x00\x00\x00"u8.ToArray();
        for (var shard = 1; shard <= EgMModelCatalog.BaseShardCount; shard++)
        {
            File.WriteAllBytes(Path.Combine(dir, EgMModelCatalog.GetBaseShardFileName(shard)), ggufHeader);
        }

        File.WriteAllBytes(Path.Combine(dir, EgMModelCatalog.LoraAdapterFileName), ggufHeader);
        File.WriteAllText(Path.Combine(dir, EgMModelCatalog.LicenseFileName), "Apache-2.0");
    }

    private static string ShaHex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static byte[] BuildBundledManifest(string modelId, IReadOnlyList<object> files)
    {
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = ModelManifestVerifier.CurrentManifestSchemaVersion,
            ["modelId"] = modelId,
            ["version"] = "1.0.0",
            ["minimumAppVersion"] = "0.1.0",
            ["license"] = new Dictionary<string, object?>
            {
                ["name"] = "Apache-2.0",
                ["url"] = "https://models.enviouswispr.com/egm/EG-M-MODEL-LICENSE.txt",
                ["notice"] = "Test fixture.",
            },
            ["files"] = files,
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        payload[ModelManifestCanonicalJson.DigestPropertyName] = ModelManifestCanonicalJson.DigestOf(document.RootElement);
        return JsonSerializer.SerializeToUtf8Bytes(payload, IndentedJson);
    }

    private static void UpdateMax(ref int location, int value)
    {
        int initial;
        do
        {
            initial = Volatile.Read(ref location);
            if (value <= initial)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref location, value, initial) != initial);
    }

    private sealed class MonotonicProgressObserver : IModelDeliveryObserver
    {
        private long _last = -1;
        public bool Decreased { get; private set; }
        public long MaxObserved { get; private set; }

        public void Observe(ModelDeliveryEvent deliveryEvent)
        {
            if (deliveryEvent.CompletedBytes is { } bytes)
            {
                if (bytes < _last)
                {
                    Decreased = true;
                }

                _last = bytes;
                if (bytes > MaxObserved)
                {
                    MaxObserved = bytes;
                }
            }
        }
    }

    private sealed class AsyncRoutingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> route)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            route(request, cancellationToken);
    }

    private sealed class FixedDiskSpaceProbe(long availableBytes) : IDiskSpaceProbe
    {
        public long GetAvailableBytes(string path) => availableBytes;
    }
}
