using System.Net;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using EnviousWispr.ModelDelivery;

namespace EnviousWispr.Architecture.Tests;

public sealed class ModelDeliveryTests
{
    [Fact]
    public void ManifestRequiresTrustedSignatureAndSafePinnedFiles()
    {
        using var fixture = new ModelFixture();
        var envelope = fixture.Envelope("speech", "1.0.0", [1, 2, 3]);

        var verified = fixture.Verifier.Verify(envelope);
        Assert.True(verified.Succeeded);

        envelope[^1] ^= 1;
        Assert.NotEqual(ManifestVerificationStatus.Verified, fixture.Verifier.Verify(envelope).Status);

        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var untrusted = new ModelManifestVerifier(new Dictionary<string, string>
        {
            ["other"] = ModelManifestSigning.ExportPublicKeyPem(otherKey),
        });
        Assert.Equal(ManifestVerificationStatus.UntrustedKey, untrusted.Verify(
            fixture.Envelope("speech", "1.0.0", [1])).Status);

        var unsafePayload = ModelFixture.Payload("speech", "1.0.0", [1]) with
        {
            Files =
            [
                ModelFixture.Artifact([1]) with { RelativePath = "../outside.bin" },
            ],
        };
        Assert.Equal(
            ManifestVerificationStatus.InvalidPayload,
            fixture.Verifier.Verify(fixture.Envelope(unsafePayload)).Status);
    }

    [Fact]
    public async Task InterruptedDownloadResumesWithRangeAndValidator()
    {
        using var fixture = new ModelFixture();
        var bytes = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        var envelope = fixture.Envelope("speech", "1.0.0", bytes);
        var requestCount = 0;
        RangeHeaderValue? observedRange = null;
        string? observedIfRange = null;
        using var handler = new RoutingHandler(request =>
        {
            requestCount++;
            if (requestCount == 1)
            {
                var interrupted = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new InterruptingStream(bytes, 8)),
                };
                interrupted.Headers.ETag = new EntityTagHeaderValue("\"fixture-v1\"");
                return interrupted;
            }

            observedRange = request.Headers.Range;
            observedIfRange = request.Headers.TryGetValues("If-Range", out var values)
                ? values.Single()
                : null;
            var offset = checked((int)(request.Headers.Range?.Ranges.Single().From ?? 0));
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes[offset..]),
            };
            resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                offset,
                bytes.Length - 1,
                bytes.Length);
            resumed.Headers.ETag = new EntityTagHeaderValue("\"fixture-v1\"");
            return resumed;
        });
        var root = fixture.CreateStoreDirectory();
        var store = fixture.Store(root, handler, maximumAttempts: 1);

        var resumed = await store.InstallAsync(envelope);
        Assert.True(resumed.Succeeded);
        Assert.Equal(2, requestCount);
        Assert.Equal(8, observedRange?.Ranges.Single().From);
        Assert.Equal("\"fixture-v1\"", observedIfRange);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(
            resumed.Installed!.DirectoryPath,
            "model.bin")));
    }

    [Fact]
    public async Task CorruptArtifactIsNeverAdmitted()
    {
        using var fixture = new ModelFixture();
        var expected = new byte[] { 1, 2, 3, 4 };
        using var handler = new RoutingHandler(_ => Ok([4, 3, 2, 1]));
        var root = fixture.CreateStoreDirectory();

        var result = await fixture.Store(root, handler, maximumAttempts: 1)
            .InstallAsync(fixture.Envelope("speech", "1.0.0", expected));

        Assert.False(result.Succeeded);
        Assert.Equal(ModelDeliveryFailure.IntegrityMismatch, result.Failure);
        Assert.False(File.Exists(Path.Combine(root, "speech", "active.json")));
        Assert.Empty(Directory.Exists(Path.Combine(root, "speech", "versions"))
            ? Directory.GetFiles(Path.Combine(root, "speech", "versions"), "model.bin", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task PermanentPrimaryFailureFallsBackToPinnedSecondarySource()
    {
        using var fixture = new ModelFixture();
        var bytes = new byte[] { 5, 6, 7, 8 };
        var primaryRequests = 0;
        var secondaryRequests = 0;
        using var handler = new RoutingHandler(request =>
        {
            if (request.RequestUri!.Host == "primary.invalid")
            {
                primaryRequests++;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            secondaryRequests++;
            return Ok(bytes);
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Sources =
                    [
                        new Uri("https://primary.invalid/model.bin"),
                        new Uri("https://secondary.invalid/model.bin"),
                    ],
                },
            ],
        };

        var result = await fixture.Store(fixture.CreateStoreDirectory(), handler)
            .InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded);
        Assert.Equal(1, primaryRequests);
        Assert.Equal(1, secondaryRequests);
    }

    [Fact]
    public async Task ATransientSourceIsRetriedWithinItsBudgetAndThenTheMirrorIsTried()
    {
        // THE BUDGET IS PER SOURCE. Two attempts each: the primary answers 503 twice and is left; the
        // mirror answers 503 once and then the bytes. Four requests, one artifact.
        using var fixture = new ModelFixture();
        var bytes = new byte[] { 9, 8, 7 };
        var hits = new Dictionary<string, int>(StringComparer.Ordinal);
        using var handler = new RoutingHandler(request =>
        {
            var host = request.RequestUri!.Host;
            hits[host] = hits.GetValueOrDefault(host) + 1;
            return host == "primary.invalid" || hits[host] == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Ok(bytes);
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Sources = [new Uri("https://primary.invalid/model.bin"), new Uri("https://mirror.invalid/model.bin")],
                },
            ],
        };

        var result = await fixture.Store(fixture.CreateStoreDirectory(), handler, maximumAttempts: 2)
            .InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded);
        Assert.Equal(2, hits["primary.invalid"]);
        Assert.Equal(2, hits["mirror.invalid"]);
    }

    [Fact]
    public async Task EverySourceExhaustedIsNetworkUnavailableAndNothingIsAdmitted()
    {
        using var fixture = new ModelFixture();
        var bytes = new byte[] { 1, 2, 3 };
        var requests = 0;
        using var handler = new RoutingHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Sources = [new Uri("https://a.invalid/model.bin"), new Uri("https://b.invalid/model.bin")],
                },
            ],
        };
        var root = fixture.CreateStoreDirectory();

        var result = await fixture.Store(root, handler, maximumAttempts: 2).InstallAsync(fixture.Envelope(payload));

        Assert.False(result.Succeeded);
        Assert.Equal(ModelDeliveryFailure.NetworkUnavailable, result.Failure);
        Assert.Equal(4, requests);
        Assert.False(File.Exists(Path.Combine(root, "speech", "active.json")));
    }

    [Fact]
    public async Task AShardThatFailsFallsBackToTheWholeFileAndLeavesNoPartBehind()
    {
        // THE SHARD LAYER MUST NEVER MAKE DELIVERY FAIL WHERE THE WHOLE FILE WOULD SUCCEED. The second
        // part's source refuses; the whole-file source answers; the artifact is installed and no
        // part, partial or resume record is left in the version directory.
        using var fixture = new ModelFixture();
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var wholeRequests = 0;
        using var handler = new RoutingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/part0", StringComparison.Ordinal))
            {
                return Ok(bytes[..8]);
            }

            if (path.EndsWith("/part1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            wholeRequests++;
            return Ok(bytes);
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Parts =
                    [
                        new ModelArtifactPart(8, Convert.ToHexString(SHA256.HashData(bytes[..8])), [new Uri("https://shards.invalid/part0")]),
                        new ModelArtifactPart(8, Convert.ToHexString(SHA256.HashData(bytes[8..])), [new Uri("https://shards.invalid/part1")]),
                    ],
                },
            ],
        };
        var root = fixture.CreateStoreDirectory();

        var result = await fixture.Store(root, handler, maximumAttempts: 1).InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded);
        Assert.Equal(1, wholeRequests);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(result.Installed!.DirectoryPath, "model.bin")));
        Assert.Empty(Directory.GetFiles(result.Installed.DirectoryPath, "*.part*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(result.Installed.DirectoryPath, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(result.Installed.DirectoryPath, "*.resume.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ShardsThatEachMatchButDoNotMakeTheWholeAreDiscardedAndTheWholeFileDecides()
    {
        // THE MANIFEST DESCRIBES SLICES OF A DIFFERENT FILE: every part hashes, the assembly does not.
        // Nothing from the parts can be trusted; the whole-file path decides, here successfully.
        using var fixture = new ModelFixture();
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var wrongHalf = Enumerable.Repeat((byte)0xFF, 8).ToArray();
        using var handler = new RoutingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path.EndsWith("/part0", StringComparison.Ordinal) ? Ok(bytes[..8])
                : path.EndsWith("/part1", StringComparison.Ordinal) ? Ok(wrongHalf)
                : Ok(bytes);
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Parts =
                    [
                        new ModelArtifactPart(8, Convert.ToHexString(SHA256.HashData(bytes[..8])), [new Uri("https://shards.invalid/part0")]),
                        new ModelArtifactPart(8, Convert.ToHexString(SHA256.HashData(wrongHalf)), [new Uri("https://shards.invalid/part1")]),
                    ],
                },
            ],
        };

        var result = await fixture.Store(fixture.CreateStoreDirectory(), handler, maximumAttempts: 1).InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(result.Installed!.DirectoryPath, "model.bin")));
    }

    [Fact]
    public async Task TheFileInPartsIsFetchedLastSoItsJoinComesAfterTheLastByte()
    {
        using var fixture = new ModelFixture();
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var small = new byte[] { 9, 9 };
        var asked = new List<string>();
        using var handler = new RoutingHandler(request =>
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            asked.Add(name);
            return name switch { "part0" => Ok(bytes[..8]), "part1" => Ok(bytes[8..]), _ => Ok(small) };
        });
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Parts =
                    [
                        ModelFixture.Part(bytes[..8], new Uri("https://shards.invalid/part0")),
                        ModelFixture.Part(bytes[8..], new Uri("https://shards.invalid/part1")),
                    ],
                },
                ModelFixture.Artifact(small, new Uri("https://example.invalid/small")) with { RelativePath = "small.bin" },
            ],
        };

        var result = await fixture.Store(fixture.CreateStoreDirectory(), handler, maximumAttempts: 1).InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded);
        Assert.Equal(["small", "part0", "part1"], asked);
    }

    [Fact]
    public async Task AFailedIntegrityCheckOnAnUpgradeNeverChangesTheActiveVersion()
    {
        // THE ACTIVE VERSION IS THE STORE'S TO CHANGE, AND ONLY AFTER ADMISSION. A corrupt 2.0.0 fails
        // its hash on every source; 1.0.0 stays active and opens offline exactly as before.
        using var fixture = new ModelFixture();
        var v1 = new byte[] { 1, 1, 1 };
        var v2 = new byte[] { 2, 2, 2, 2 };
        using var handler = new RoutingHandler(request =>
            Ok(request.RequestUri!.AbsolutePath.Contains("2.0.0", StringComparison.Ordinal) ? [0, 0, 0, 0] : v1));
        var root = fixture.CreateStoreDirectory();
        var store = fixture.Store(root, handler, maximumAttempts: 1);
        Assert.True((await store.InstallAsync(fixture.Envelope("speech", "1.0.0", v1))).Succeeded);

        var upgrade = await store.InstallAsync(fixture.Envelope("speech", "2.0.0", v2));

        Assert.False(upgrade.Succeeded);
        Assert.Equal(ModelDeliveryFailure.IntegrityMismatch, upgrade.Failure);
        var active = await store.OpenActiveOfflineAsync("speech");
        Assert.True(active.Succeeded);
        Assert.Equal("1.0.0", active.Installed!.Version);
        Assert.Equal(v1, await File.ReadAllBytesAsync(Path.Combine(active.Installed.DirectoryPath, "model.bin")));
        Assert.Single(await store.ListInstalledAsync("speech"));
    }

    [Fact]
    public async Task InsufficientDiskFailsBeforeNetworkOrMutation()
    {
        using var fixture = new ModelFixture();
        var requests = 0;
        using var handler = new RoutingHandler(_ =>
        {
            requests++;
            return Ok([1, 2, 3]);
        });
        var root = fixture.CreateStoreDirectory();
        var store = fixture.Store(root, handler, availableBytes: 2, reserveBytes: 1000);

        var result = await store.InstallAsync(fixture.Envelope("speech", "1.0.0", [1, 2, 3]));

        Assert.False(result.Succeeded);
        Assert.Equal(ModelDeliveryFailure.InsufficientDisk, result.Failure);
        Assert.Equal(1003, result.RequiredBytes);
        Assert.Equal(0, requests);
        Assert.False(File.Exists(Path.Combine(root, "speech", "active.json")));
    }

    [Fact]
    public async Task PartsAlreadyOnDiskAreNotCountedAgainAgainstFreeSpace()
    {
        using var fixture = new ModelFixture();
        var bytes = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        var payload = ModelFixture.Payload("speech", "1.0.0", bytes) with
        {
            Files =
            [
                ModelFixture.Artifact(bytes) with
                {
                    Parts =
                    [
                        ModelFixture.Part(bytes[..8], new Uri("https://shards.invalid/part0")),
                        ModelFixture.Part(bytes[8..], new Uri("https://shards.invalid/part1")),
                    ],
                },
            ],
        };
        var online = false;
        using var handler = new RoutingHandler(request =>
            request.RequestUri!.AbsolutePath == "/part0" ? Ok(bytes[..8])
            : !online ? throw new HttpRequestException("No connection.")
            : Ok(bytes[8..]));
        var root = fixture.CreateStoreDirectory();
        var envelope = fixture.Envelope(payload);
        Assert.False((await fixture.Store(root, handler).InstallAsync(envelope)).Succeeded);

        // Room for the joined file and the one part still to fetch, not for the finished part a second time,
        // whether the store asks or the setup screen asks before it.
        Assert.Equal(
            bytes.Length + 8,
            fixture.Store(root, handler).RemainingDiskBytes(fixture.Verifier.Verify(envelope).Manifest!));
        online = true;
        var result = await fixture.Store(root, handler, availableBytes: bytes.Length + 8).InstallAsync(envelope);

        Assert.True(result.Succeeded, result.Failure.ToString());
    }

    [Fact]
    public async Task ALineThatDropsBetweenTwoFilesOfOneInstallIsStillWaitedFor()
    {
        using var fixture = new ModelFixture();
        var first = new byte[] { 1, 2, 3 };
        var second = new byte[] { 4, 5, 6 };
        var payload = ModelFixture.Payload("speech", "1.0.0", first) with
        {
            Files =
            [
                ModelFixture.Artifact(first, new Uri("https://example.invalid/first")),
                ModelFixture.Artifact(second, new Uri("https://example.invalid/second")) with { RelativePath = "second.bin" },
            ],
        };
        var asked = 0;
        using var handler = new RoutingHandler(request =>
            request.RequestUri!.AbsolutePath == "/first" ? Ok(first)
            : ++asked <= 6 ? throw new HttpRequestException("No connection.")
            : Ok(second));
        var store = fixture.Store(
            fixture.CreateStoreDirectory(), handler, maximumAttempts: 2,
            lostLinePatience: TimeSpan.FromSeconds(60), clock: new SteppingClock());

        var result = await store.InstallAsync(fixture.Envelope(payload));

        Assert.True(result.Succeeded, result.Failure.ToString());
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), ModelDeliveryFailure.InsufficientDisk)]
    [InlineData(unchecked((int)0x80070027), ModelDeliveryFailure.InsufficientDisk)]
    [InlineData(unchecked((int)0x80070020), ModelDeliveryFailure.FilesInUse)]
    public async Task ADriveThatFillsUnderTheDownloadIsNotReportedAsAFolderThatCannotBeWritten(
        int fault,
        ModelDeliveryFailure reported)
    {
        using var fixture = new ModelFixture();
        var bytes = new byte[] { 1, 2, 3 };
        using var handler = new RoutingHandler(_ => Ok(bytes));
        var store = fixture.Store(
            fixture.CreateStoreDirectory(), handler, availableBytes: 3, observer: new FailingWrite(fault));

        var result = await store.InstallAsync(fixture.Envelope("speech", "1.0.0", bytes));

        Assert.Equal(reported, result.Failure);
        Assert.Equal(reported == ModelDeliveryFailure.InsufficientDisk ? 3 : 0, result.AvailableBytes);
    }

    // A virus scanner opens a finished file and keeps it while the folder is renamed into place. #733.
    [Theory]
    [InlineData(true, ModelDeliveryFailure.None, 1)]
    [InlineData(false, ModelDeliveryFailure.FilesInUse, 19)]
    public async Task AHeldFileIsWaitedForAndSaidToBeInUseIfItStaysHeld(
        bool letsGo,
        ModelDeliveryFailure reported,
        int waits)
    {
        using var fixture = new ModelFixture();
        var root = fixture.CreateStoreDirectory();
        var bytes = new byte[] { 1, 2, 3 };
        using var handler = new RoutingHandler(_ => Ok(bytes));
        using var scanner = new OnVerified(root, path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var clock = new SteppingClock
        {
            Overrun = _ =>
            {
                if (letsGo)
                {
                    scanner.Dispose();
                }

                return TimeSpan.Zero;
            },
        };
        var store = fixture.Store(root, handler, clock: clock, observer: scanner);

        var result = await store.InstallAsync(fixture.Envelope("speech", "1.0.0", bytes));

        Assert.Equal(reported, result.Failure);
        Assert.Equal(waits, clock.Waits);
    }

    [Fact]
    public async Task CancelWorksWhileAHeldFileIsWaitedFor()
    {
        using var fixture = new ModelFixture();
        var root = fixture.CreateStoreDirectory();
        var bytes = new byte[] { 1, 2, 3 };
        using var handler = new RoutingHandler(_ => Ok(bytes));
        using var scanner = new OnVerified(root, path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        var clock = new SteppingClock { Held = true };
        using var cancel = new CancellationTokenSource();
        var store = fixture.Store(root, handler, clock: clock, observer: scanner);

        var install = store.InstallAsync(fixture.Envelope("speech", "1.0.0", bytes), cancellationToken: cancel.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();

        Assert.Equal(ModelDeliveryFailure.Cancelled, (await install.WaitAsync(TimeSpan.FromSeconds(10))).Failure);
    }

    // The same "access denied" from Windows, with no file held: a right that is missing is said at once.
    [Fact]
    public async Task AMissingRightIsSaidAtOnce()
    {
        using var fixture = new ModelFixture();
        var root = fixture.CreateStoreDirectory();
        var bytes = new byte[] { 1, 2, 3 };
        using var handler = new RoutingHandler(_ => Ok(bytes));
        using var rights = new OnVerified(root, path => new DeniedRename(Path.GetDirectoryName(path)!));
        var clock = new SteppingClock();
        var store = fixture.Store(root, handler, clock: clock, observer: rights);

        var envelope = fixture.Envelope("speech", "1.0.0", bytes);

        // A build shell can hold the privilege that ignores folder rights; a person's app does not.
        var result = await AppImportCopyTests.WithoutFilePrivileges(() => store.InstallAsync(envelope));

        Assert.Equal(ModelDeliveryFailure.StorageUnavailable, result.Failure);
        Assert.Equal(0, clock.Waits);
    }

    /// <summary>Does something to the downloaded file the moment it is verified, and undoes it when disposed.</summary>
    private sealed class OnVerified(string root, Func<string, IDisposable> act) : IModelDeliveryObserver, IDisposable
    {
        private IDisposable? _done;

        public void Observe(ModelDeliveryEvent deliveryEvent)
        {
            if (deliveryEvent.Code == ModelDeliveryEventCode.ArtifactVerified)
            {
                _done ??= act(Directory.GetFiles(root, "model.bin", SearchOption.AllDirectories)[0]);
            }
        }

        public void Dispose() => _done?.Dispose();
    }

    /// <summary>Takes away the current user's right to rename the folder.</summary>
    private sealed class DeniedRename : IDisposable
    {
        private readonly (DirectoryInfo Folder, FileSystemAccessRule Rule)[] _denied;

        public DeniedRename(string folder)
        {
            var user = WindowsIdentity.GetCurrent().User!;
            _denied =
            [
                (new DirectoryInfo(folder), new(user, FileSystemRights.Delete, AccessControlType.Deny)),
                (new DirectoryInfo(folder).Parent!, new(user, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny)),
            ];
            Change((security, rule) => security.AddAccessRule(rule));
        }

        public void Dispose() => Change((security, rule) => security.RemoveAccessRule(rule));

        private void Change(Action<DirectorySecurity, FileSystemAccessRule> change)
        {
            foreach (var (folder, rule) in _denied.Where(pair => Directory.Exists(pair.Folder.FullName)))
            {
                var security = folder.GetAccessControl();
                change(security, rule);
                folder.SetAccessControl(security);
            }
        }
    }

    /// <summary>Fails the way a write does, on the report the transport makes after its first one.</summary>
    private sealed class FailingWrite(int fault) : IModelDeliveryObserver
    {
        public void Observe(ModelDeliveryEvent deliveryEvent)
        {
            if (deliveryEvent is { Code: ModelDeliveryEventCode.DownloadStarted, CompletedBytes: > 0 })
            {
                throw new IOException("The write failed.", fault);
            }
        }
    }

    [Fact]
    public async Task UpgradeDowngradeCleanupAndOfflineReuseRemainPinned()
    {
        using var fixture = new ModelFixture();
        var v1 = new byte[] { 1, 1, 1 };
        var v2 = new byte[] { 2, 2, 2, 2 };
        using var handler = new RoutingHandler(request =>
            Ok(request.RequestUri!.AbsolutePath.Contains("2.0.0", StringComparison.Ordinal) ? v2 : v1));
        var root = fixture.CreateStoreDirectory();
        var store = fixture.Store(root, handler);

        Assert.True((await store.InstallAsync(fixture.Envelope("speech", "1.0.0", v1))).Succeeded);
        Assert.True((await store.InstallAsync(fixture.Envelope("speech", "2.0.0", v2))).Succeeded);
        Assert.Equal("2.0.0", (await store.OpenActiveOfflineAsync("speech")).Installed!.Version);

        Assert.True((await store.ActivateAsync("speech", "1.0.0")).Succeeded);
        var offline = await store.OpenActiveOfflineAsync("speech");
        Assert.True(offline.Succeeded);
        Assert.Equal("1.0.0", offline.Installed!.Version);
        Assert.Equal(v1, await File.ReadAllBytesAsync(Path.Combine(offline.Installed.DirectoryPath, "model.bin")));
        var inventory = await store.ListInstalledAsync("speech");
        Assert.Equal(2, inventory.Count);
        Assert.All(inventory, item => Assert.Equal("Fixture license", item.License.Name));

        Assert.True((await store.ActivateAsync("speech", "2.0.0")).Succeeded);
        Assert.True((await store.CleanupAsync("speech", inactiveVersionsToKeep: 0)).Succeeded);
        Assert.False(Directory.Exists(Path.Combine(root, "speech", "versions", "1.0.0")));
        Assert.True((await store.OpenActiveOfflineAsync("speech")).Succeeded);
    }

    [Fact]
    public async Task LegacyMigrationAndCleanRemovalTouchOnlySelectedModel()
    {
        using var fixture = new ModelFixture();
        var speechBytes = new byte[] { 9, 8, 7 };
        var polishBytes = new byte[] { 6, 5, 4 };
        using var handler = new RoutingHandler(request =>
            Ok(request.RequestUri!.AbsolutePath.Contains("polish", StringComparison.Ordinal)
                ? polishBytes
                : speechBytes));
        var root = fixture.CreateStoreDirectory();
        var legacyRoot = Path.Combine(root, "speech");
        Directory.CreateDirectory(legacyRoot);
        await File.WriteAllBytesAsync(Path.Combine(legacyRoot, "model.bin"), speechBytes);
        var store = fixture.Store(root, handler);

        var migrated = await store.MigrateLegacyAsync(
            fixture.Envelope("speech", "1.0.0", speechBytes));
        Assert.True(migrated.Succeeded);
        Assert.False(File.Exists(Path.Combine(legacyRoot, "model.bin")));
        Assert.True((await store.OpenActiveOfflineAsync("speech")).Succeeded);

        Assert.True((await store.InstallAsync(fixture.Envelope("polish", "1.0.0", polishBytes))).Succeeded);
        Assert.True((await store.RemoveVersionAsync("speech", "1.0.0")).Succeeded);
        Assert.Equal(
            ModelDeliveryFailure.VersionNotInstalled,
            (await store.OpenActiveOfflineAsync("speech")).Failure);
        Assert.True((await store.OpenActiveOfflineAsync("polish")).Succeeded);
        await Assert.ThrowsAsync<ArgumentException>(() => store.RemoveVersionAsync("polish", ".."));
    }

    /// <summary>
    /// #530. A file held with no sharing cannot be hashed, so a check that passes while it is held has
    /// not read it.
    /// </summary>
    [Fact]
    public async Task AnUnchangedModelIsNotReadAgain()
    {
        using var installed = await CheckedModel.InstallAsync();

        using (new FileStream(installed.ModelFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);
            Assert.Single(await installed.Store.ListInstalledAsync("speech"));
        }
    }

    /// <summary>An install from before the marker existed: one full check writes it, and nothing downloads.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    public async Task AMissingOrDamagedMarkerCostsOneFullCheck(string? damage)
    {
        using var installed = await CheckedModel.InstallAsync();
        if (damage is null)
        {
            File.Delete(installed.Marker);
        }
        else
        {
            await File.WriteAllTextAsync(installed.Marker, damage);
        }

        Assert.True((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);

        using (new FileStream(installed.ModelFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);
        }
    }

    [Theory]
    [InlineData("written-later")]
    [InlineData("shorter")]
    [InlineData("missing")]
    [InlineData("extra")]
    public async Task AChangedMissingHalfWrittenOrExtraFileIsStillFound(string change)
    {
        using var installed = await CheckedModel.InstallAsync();
        switch (change)
        {
            case "written-later":
                // The same size, other bytes, and a write time the marker does not know.
                var stamp = File.GetLastWriteTimeUtc(installed.ModelFile);
                await File.WriteAllBytesAsync(installed.ModelFile, [7, 7, 7]);
                File.SetLastWriteTimeUtc(installed.ModelFile, stamp.AddSeconds(2));
                break;
            case "shorter":
                await File.WriteAllBytesAsync(installed.ModelFile, [1, 2]);
                break;
            case "missing":
                File.Delete(installed.ModelFile);
                break;
            default:
                await File.WriteAllBytesAsync(Path.Combine(installed.Directory, "extra.bin"), [1]);
                break;
        }

        Assert.False((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);
        Assert.Empty(await installed.Store.ListInstalledAsync("speech"));
    }

    /// <summary>
    /// The known limit, and its net: same size and same write time passes an ordinary check, and the
    /// full check after a failed load finds it, once.
    /// </summary>
    [Fact]
    public async Task ALoadFailureHashesTheModelInFullOnceUntilItChanges()
    {
        using var installed = await CheckedModel.InstallAsync();
        await installed.CorruptKeepingItsStampAsync();
        Assert.True((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);

        Assert.True(await installed.Store.RecheckAsync(installed.Directory));

        Assert.False(File.Exists(installed.Marker));
        Assert.False((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);
        Assert.False(await installed.Store.RecheckAsync(installed.Directory));
    }

    [Fact]
    public async Task AnEngineThatKeepsFailingDoesNotKeepReadingASoundModel()
    {
        using var installed = await CheckedModel.InstallAsync();
        Assert.False(await installed.Store.RecheckAsync(installed.Directory));

        // A second hash would find these bytes; none happens while the file looks the same.
        await installed.CorruptKeepingItsStampAsync();

        Assert.False(await installed.Store.RecheckAsync(installed.Directory));
        Assert.True((await installed.Store.OpenActiveOfflineAsync("speech")).Succeeded);
    }

    [Fact]
    public async Task ActivationHashesEveryByteWhateverTheMarkerSays()
    {
        using var installed = await CheckedModel.InstallAsync();
        await installed.CorruptKeepingItsStampAsync();

        Assert.False((await installed.Store.ActivateAsync("speech", "1.0.0")).Succeeded);
    }

    [Fact]
    public async Task RemovingAModelRemovesItsMarkerAndInstallingItAgainWritesANewOne()
    {
        using var installed = await CheckedModel.InstallAsync();

        Assert.True((await installed.Store.RemoveVersionAsync("speech", "1.0.0")).Succeeded);
        Assert.False(File.Exists(installed.Marker));

        Assert.True((await installed.InstallAgainAsync()).Succeeded);
        Assert.True(File.Exists(installed.Marker));
        Assert.Equal(ModelDeliveryFailure.None, (await installed.Store.OpenActiveOfflineAsync("speech")).Failure);
    }

    private sealed class CheckedModel : IDisposable
    {
        private static readonly byte[] Bytes = [1, 2, 3];
        private readonly ModelFixture _fixture = new();
        private readonly RoutingHandler _handler = new(_ => Ok(Bytes));
        private string _root = string.Empty;

        // Signed once: a second signature would be a second manifest, so another directory.
        private byte[] _envelope = [];

        public ModelStore Store { get; private set; } = null!;

        public string Directory { get; private set; } = string.Empty;

        public string ModelFile => Path.Combine(Directory, "model.bin");

        public string Marker => Path.Combine(
            _root, "speech", "checked", $"1.0.0-{Path.GetFileName(Directory)}.json");

        public static async Task<CheckedModel> InstallAsync()
        {
            var model = new CheckedModel();
            model._root = model._fixture.CreateStoreDirectory();
            model.Store = model._fixture.Store(model._root, model._handler);
            model._envelope = model._fixture.Envelope("speech", "1.0.0", Bytes);
            var result = await model.InstallAgainAsync();
            Assert.True(result.Succeeded);
            model.Directory = result.Installed!.DirectoryPath;
            Assert.True(File.Exists(model.Marker));
            return model;
        }

        public Task<ModelDeliveryResult> InstallAgainAsync() =>
            Store.InstallAsync(_envelope);

        public async Task CorruptKeepingItsStampAsync()
        {
            var stamp = File.GetLastWriteTimeUtc(ModelFile);
            await File.WriteAllBytesAsync(ModelFile, [7, 7, 7]);
            File.SetLastWriteTimeUtc(ModelFile, stamp);
        }

        public void Dispose()
        {
            _handler.Dispose();
            _fixture.Dispose();
        }
    }

    private static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    internal sealed class ModelFixture : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly List<string> _directories = [];

        public ModelFixture()
        {
            Verifier = new ModelManifestVerifier(new Dictionary<string, string>
            {
                ["test-2026"] = ModelManifestSigning.ExportPublicKeyPem(_key),
            });
        }

        public ModelManifestVerifier Verifier { get; }

        public static ModelManifestPayload Payload(string modelId, string version, byte[] bytes) => new(
            ModelManifestVerifier.CurrentManifestSchemaVersion,
            modelId,
            version,
            "1.0.0",
            new ModelLicenseNotice(
                "Fixture license",
                new Uri("https://example.invalid/license"),
                "Fixture weights are used only by model-delivery tests."),
            [Artifact(bytes, new Uri($"https://example.invalid/{modelId}/{version}/model.bin"))]);

        public static ModelArtifact Artifact(byte[] bytes, Uri? source = null) => new(
            "model.bin",
            bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            [source ?? new Uri("https://example.invalid/model.bin")]);

        public static ModelArtifactPart Part(byte[] bytes, Uri source) => new(
            bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            [source]);

        public byte[] Envelope(string modelId, string version, byte[] bytes) =>
            Envelope(Payload(modelId, version, bytes));

        public byte[] Envelope(ModelManifestPayload payload) =>
            ModelManifestSigning.CreateEnvelope(payload, "test-2026", _key);

        public string CreateStoreDirectory()
        {
            var directory = Directory.CreateTempSubdirectory("EnviousWispr.ModelDelivery.").FullName;
            _directories.Add(directory);
            return directory;
        }

        public ModelStore Store(
            string root,
            HttpMessageHandler handler,
            long availableBytes = long.MaxValue,
            int maximumAttempts = 2,
            TimeSpan? lostLinePatience = null,
            TimeProvider? clock = null,
            IModelDeliveryObserver? observer = null,
            long reserveBytes = 0) => new(
                root,
                new HttpClient(handler, disposeHandler: false),
                Verifier,
                new Version(1, 0, 0),
                new FixedDiskSpaceProbe(availableBytes),
                observer,
                new ModelDeliveryOptions(
                    DiskReserveBytes: reserveBytes,
                    MaximumAttemptsPerSource: maximumAttempts,
                    RetryDelay: _ => clock is null ? TimeSpan.Zero : TimeSpan.FromSeconds(8),
                    LostLinePatience: lostLinePatience ?? TimeSpan.Zero,
                    Time: clock));

        public void Dispose()
        {
            _key.Dispose();
            foreach (var directory in _directories)
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
    }

    private sealed class FixedDiskSpaceProbe(long availableBytes) : IDiskSpaceProbe
    {
        public long GetAvailableBytes(string path) => availableBytes;
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(route(request));
    }

    private sealed class InterruptingStream(byte[] bytes, int bytesBeforeFailure) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_offset >= bytesBeforeFailure)
            {
                // What a reset or an early end throws on a real response stream (#36).
                throw new IOException("Unable to read data from the transport connection.");
            }

            var count = Math.Min(buffer.Length, bytesBeforeFailure - _offset);
            bytes.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
