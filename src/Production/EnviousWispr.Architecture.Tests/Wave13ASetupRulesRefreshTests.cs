using System.Globalization;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Security;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Onboarding;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave13ASetupRulesRefreshTests : IDisposable
{
    private const string TestKeyId = "test-key-2026";
    private const string AlternateKeyId = "alt-key-2026";

    // For the requests and waits of a case that does not ask about time: no pause of a busy build machine reaches it.
    private static readonly TimeSpan NoLimit = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions RulesJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
        },
    };

    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "ew-wave13a-tests-" + Guid.NewGuid().ToString("N"));

    public Wave13ASetupRulesRefreshTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData(
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData(
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    [InlineData(
        "ec172b93ad5e563bf4932c70e1245034c35467ef2efd4d64ebf819683467e2bf",
        "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f",
        "dc2a4459e7369633a52b1bf277839a00201009a3efbf3ecb69bea2186c26b58909351fc9ac90b3ecfdfbc7c66431e0303dca179c138ac17ad9bef1177331a704")]
    public void Ed25519VerifierPassesOfficialRfc8032Section71TestVectors(
        string publicKeyHex,
        string messageHex,
        string signatureHex)
    {
        var publicKey = Convert.FromHexString(publicKeyHex);
        var message = Convert.FromHexString(messageHex);
        var signature = Convert.FromHexString(signatureHex);

        Assert.True(Ed25519Verifier.Verify(publicKey, message, signature));
        Assert.True(Ed25519Verifier.TryVerifyBase64(
            Convert.ToBase64String(publicKey),
            message,
            Convert.ToBase64String(signature) + "\n"));
    }

    [Theory]
    [InlineData(
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData(
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData(
        "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    public void SyntheticTestSignerMatchesRfc8032Section71VectorsByteForByte(
        string secretSeedHex,
        string expectedPublicKeyHex,
        string messageHex,
        string expectedSignatureHex)
    {
        var signer = TestEd25519KeyPair.FromSeed(Convert.FromHexString(secretSeedHex));
        var message = Convert.FromHexString(messageHex);

        Assert.Equal(expectedPublicKeyHex, Convert.ToHexString(signer.PublicKey).ToLowerInvariant());
        Assert.Equal(expectedSignatureHex, Convert.ToHexString(signer.Sign(message)).ToLowerInvariant());
    }

    [Fact]
    public void Ed25519VerifierRejectsCorruptedBytesWrongKeysNonCanonicalScalarsAndBadLengths()
    {
        var publicKey = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var otherPublicKey = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
        var message = Convert.FromHexString("72");
        var signature = Convert.FromHexString("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");

        Assert.False(Ed25519Verifier.Verify(otherPublicKey, message, signature));
        Assert.False(Ed25519Verifier.Verify(publicKey, [0x73], signature));
        Assert.False(Ed25519Verifier.Verify(publicKey, [], signature));

        var flippedR = (byte[])signature.Clone();
        flippedR[0] ^= 0x01;
        Assert.False(Ed25519Verifier.Verify(publicKey, message, flippedR));

        var flippedS = (byte[])signature.Clone();
        flippedS[63] ^= 0x01;
        Assert.False(Ed25519Verifier.Verify(publicKey, message, flippedS));

        // Non-canonical S >= L (set top bit of S so S >= 2^255 > L).
        var nonCanonicalS = (byte[])signature.Clone();
        nonCanonicalS[63] |= 0x80;
        Assert.False(Ed25519Verifier.Verify(publicKey, message, nonCanonicalS));

        // Non-canonical y >= P (all 0xFF gives y = 2^255 - 1 >= 2^255 - 19).
        var nonCanonicalKey = Enumerable.Repeat((byte)0xFF, 32).ToArray();
        Assert.False(Ed25519Verifier.Verify(nonCanonicalKey, message, signature));

        // Small-order identity public key (y = 1, x = 0) with S = 0, R = (0, 1) must be rejected.
        var identityPoint = new byte[32];
        identityPoint[0] = 0x01;
        var identitySig = new byte[64];
        identitySig[0] = 0x01;
        Assert.False(Ed25519Verifier.Verify(identityPoint, message, identitySig));

        // Wrong lengths.
        Assert.False(Ed25519Verifier.Verify(publicKey.AsSpan(0, 31), message, signature));
        Assert.False(Ed25519Verifier.Verify([.. publicKey, 0x00], message, signature));
        Assert.False(Ed25519Verifier.Verify(publicKey, message, signature.AsSpan(0, 63)));
        Assert.False(Ed25519Verifier.Verify(publicKey, message, [.. signature, 0x00]));

        // Malformed Base64.
        Assert.False(Ed25519Verifier.TryVerifyBase64("not-base64!", message, Convert.ToBase64String(signature)));
        Assert.False(Ed25519Verifier.TryVerifyBase64(Convert.ToBase64String(publicKey), message, "not-base64!"));
        Assert.False(Ed25519Verifier.TryVerifyBase64(Convert.ToBase64String(publicKey), message, string.Empty));
    }

    [Fact]
    public void Ed25519VerifierVerifiesMacOsSignPyInteropVector()
    {
        const string interopPublicKeyBase64 = "OM+n9I+hKgPRJ62ZqYe6iKSS6+haqRC2YHmHZ55nrLg=";
        const string interopSignatureBase64 = "Zdj5RQCf4vfVToa6uvkFOFz60aUZJpBK6Fmmove4srWi+CVPIqhzaI7j+BByEkqMYrk2mrLhGBhXE27BlgvlCQ==\n";
        var interopPayload = Encoding.UTF8.GetBytes("""
            {
              "schema": 1,
              "revision": 7,
              "rulesVersion": "2026.11.12",
              "speech": {
                "choice": [
                  {"when": {"languageIn": "parakeet"}, "pick": "parakeet"},
                  {"when": {}, "pick": "whisper"}
                ]
              },
              "polish": {
                "primary": [
                  {"when": {"memoryAtLeastGiB": 32}, "pick": "eg1.full"},
                  {"when": {"memoryAtLeastGiB": 16}, "pick": "eg1.mini"},
                  {"when": {"lockedNonEnglish": true}, "pick": "eg1.mini"},
                  {"when": {}, "pick": "eg1.micro"}
                ],
                "neighbour": [
                  {"when": {"primary": "eg1.full"}, "pick": "eg1.mini"},
                  {"when": {"primary": "eg1.micro"}, "pick": "eg1.mini"},
                  {"when": {"primary": "eg1.mini", "memoryBelowGiB": 16}, "pick": "eg1.micro"},
                  {"when": {}, "pick": "eg1.full"}
                ]
              },
              "parallelDownloadsMinMemoryGiB": 16
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");

        Assert.True(Ed25519Verifier.TryVerifyBase64(interopPublicKeyBase64, interopPayload, interopSignatureBase64));
        Assert.False(Ed25519Verifier.TryVerifyBase64(
            interopPublicKeyBase64,
            [.. interopPayload, (byte)'\n'],
            interopSignatureBase64));
    }

    [Fact]
    public async Task SignedDetachedRulesRefreshPersistsAtomicallyAndSurvivesRelaunch()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-detached-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var payloadBytes = CreateSignedRulesPayloadBytes(
            revision: 3,
            version: "2026.12.19",
            tier1PrimaryModelId: EgOneModelCatalog.MiniId);
        var signatureBytes = Encoding.UTF8.GetBytes(keyPair.SignBase64(payloadBytes) + "\n");

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        var handler = new FakeRulesHttpHandler(payloadBytes, signatureBytes);
        var dataDir = Path.Combine(_tempRoot, "detached-roundtrip");

        var service = CreateService(dataDir, trustedKeys, handler, clock);
        var localBefore = service.LoadTrustedLocalSnapshot();
        Assert.Equal(SetupRulesOrigin.Bundled, localBefore.Origin);
        Assert.Equal(1, localBefore.Rules.Revision);
        Assert.Equal(0, handler.RequestCount);

        var refreshed = await service.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, refreshed.Outcome);
        Assert.Equal(SetupRulesOrigin.Downloaded, refreshed.Snapshot.Origin);
        Assert.Equal(3, refreshed.Snapshot.Rules.Revision);
        Assert.Equal("2026.12.19", refreshed.Snapshot.Rules.Version);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(SetupRulesSigningPolicy.DefaultRulesEndpoint, handler.RequestedUris[0]);
        Assert.Equal(SetupRulesSigningPolicy.DefaultSignatureEndpoint, handler.RequestedUris[1]);
        Assert.True(File.Exists(service.CacheFilePath));
        Assert.True(File.Exists(service.AttemptFilePath));
        Assert.Empty(Directory.GetFiles(dataDir, "*.tmp"));

        // Verify updated rules change recommendation output cleanly.
        var tier1Snapshot = CreateHardwareSnapshot(ramGb: 32, gpu: GpuAccelerationKind.NvidiaCuda, vramGb: 8, cores: 8);
        var recommendation = WindowsSetupRecommender.Recommend(tier1Snapshot, refreshed.Snapshot.Rules);
        Assert.Equal(EgOneModelCatalog.MiniId, recommendation.Polish.PrimaryModelId);
        Assert.Equal(3, recommendation.RulesRevision);

        // Relaunch offline: must load verified signed cache synchronously without hitting network.
        var offlineHandler = new FakeRulesHttpHandler(
            onRequest: _ => throw new HttpRequestException("Offline"));
        var relaunched = CreateService(dataDir, trustedKeys, offlineHandler, clock);
        var cachedSnapshot = relaunched.LoadTrustedLocalSnapshot();
        Assert.Equal(SetupRulesOrigin.Cached, cachedSnapshot.Origin);
        Assert.Equal(3, cachedSnapshot.Rules.Revision);
        Assert.Equal(0, offlineHandler.RequestCount);
    }

    [Fact]
    public async Task SignedEnvelopeResponseVerifiesAndAdoptsWithoutDetachedSignatureFetch()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-envelope-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var payloadBytes = CreateSignedRulesPayloadBytes(revision: 4, version: "2026.12.20");
        var envelopeJson = SetupRulesVerifier.SerializeSignedEnvelope(
            payloadBytes,
            keyPair.Sign(payloadBytes),
            TestKeyId);
        var envelopeBytes = Encoding.UTF8.GetBytes(envelopeJson);

        var handler = new FakeRulesHttpHandler(envelopeBytes, signatureBytes: null);
        var service = CreateService(Path.Combine(_tempRoot, "envelope-roundtrip"), trustedKeys, handler);

        var result = await service.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, result.Outcome);
        Assert.Equal(SetupRulesOrigin.Downloaded, result.Snapshot.Origin);
        Assert.Equal(4, result.Snapshot.Rules.Revision);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void WindowsSetupRulesCurrentPromotesOnlyHigherRevisionsAndResetsCleanly()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-global-current")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        WindowsSetupRules.ResetToEmbeddedForTesting();
        try
        {
            var embedded = WindowsSetupRules.LoadEmbeddedStrict();
            Assert.Equal(embedded.Revision, WindowsSetupRules.Current.Revision);

            // Clone embedded rules identically at Revision = 2 so concurrent tests using WindowsSetupRules.Current
            // observe identical recommendation picks while proving atomic promotion & anti-downgrade.
            var rev2 = embedded with { Revision = embedded.Revision + 1, Version = "1.0.1" };
            var rev2Bytes = JsonSerializer.SerializeToUtf8Bytes(rev2, RulesJsonOptions);
            var envelope = SetupRulesVerifier.SerializeSignedEnvelope(rev2Bytes, keyPair.Sign(rev2Bytes), TestKeyId);

            var dataDir = Path.Combine(_tempRoot, "global-current");
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dataDir, SetupRulesRefreshService.CacheFileName), envelope);

            var service = CreateService(
                dataDir,
                trustedKeys,
                new FakeRulesHttpHandler(onRequest: _ => throw new HttpRequestException("Offline")),
                adoptIntoGlobalCurrent: true);

            var loaded = service.LoadTrustedLocalSnapshot();
            Assert.Equal(SetupRulesOrigin.Cached, loaded.Origin);
            Assert.Equal(rev2.Revision, WindowsSetupRules.Current.Revision);
            Assert.Equal("1.0.1", WindowsSetupRules.Current.Version);

            // Downgrade or equal revision must be refused.
            Assert.False(WindowsSetupRules.TryAdoptSnapshot(embedded));
            Assert.False(WindowsSetupRules.TryAdoptSnapshot(rev2));
            Assert.Equal(rev2.Revision, WindowsSetupRules.Current.Revision);
        }
        finally
        {
            WindowsSetupRules.ResetToEmbeddedForTesting();
        }
    }

    [Fact]
    public async Task UnshippedModelIdsAndInvalidSchemasAreRejectedEvenWhenValidlySigned()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-allowlist-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var embedded = WindowsSetupRules.LoadEmbeddedStrict();

        // 1. Unknown speech model in SpeechCatalog & SpeechRules.
        var badSpeechCatalog = new Dictionary<string, SpeechCatalogRuleEntry>(embedded.SpeechCatalog, StringComparer.Ordinal)
        {
            ["unshipped-asr-v9"] = new("Future ASR", FinalAsrEngine.Whisper, "900 MB", 900_000_000L, "All"),
        };
        var badSpeechRules = embedded.SpeechRules
            .Select((rule, i) => i == 0 ? rule with { PrimaryModelId = "unshipped-asr-v9" } : rule)
            .ToArray();
        var unshippedSpeech = embedded with
        {
            Revision = 5,
            SpeechCatalog = badSpeechCatalog,
            SpeechRules = badSpeechRules,
        };

        // 2. Unknown polish model in PolishCatalog & PolishRules.
        var badPolishCatalog = new Dictionary<string, PolishCatalogRuleEntry>(embedded.PolishCatalog, StringComparer.Ordinal)
        {
            ["eg-1-ultra"] = new("EG-1 Ultra", "7.0 GB", 7_000_000_000L),
        };
        var badPolishRules = embedded.PolishRules
            .Select((rule, i) => i == 1 ? rule with { PrimaryModelId = "eg-1-ultra" } : rule)
            .ToArray();
        var unshippedPolish = embedded with
        {
            Revision = 5,
            PolishCatalog = badPolishCatalog,
            PolishRules = badPolishRules,
        };

        // 3. Mismatched engine on shipped speech model ID.
        var mismatchedEngineCatalog = new Dictionary<string, SpeechCatalogRuleEntry>(embedded.SpeechCatalog, StringComparer.Ordinal)
        {
            [ParakeetModelIds.Final] = embedded.SpeechCatalog[ParakeetModelIds.Final] with { Engine = FinalAsrEngine.Whisper },
        };
        var mismatchedEngine = embedded with { Revision = 5, SpeechCatalog = mismatchedEngineCatalog };

        // 4. Whisper-only rule (!EffectiveLanguageInParakeet) recommending Parakeet in primary or secondary.
        var whisperOnlyPrimaryParakeet = embedded with
        {
            Revision = 5,
            SpeechRules = embedded.SpeechRules
                .Select(rule => !rule.EffectiveLanguageInParakeet
                    ? rule with { PrimaryModelId = ParakeetModelIds.Final }
                    : rule)
                .ToArray(),
        };
        var whisperOnlySecondaryParakeet = embedded with
        {
            Revision = 5,
            SpeechRules = embedded.SpeechRules
                .Select(rule => !rule.EffectiveLanguageInParakeet
                    ? rule with { SecondaryModelId = ParakeetModelIds.Final }
                    : rule)
                .ToArray(),
        };

        // 5. Schema bump (schemaVersion 2) and unknown JSON key.
        var wrongSchema = embedded with { Revision = 5, SchemaVersion = 2 };
        var serializedRev5 = JsonSerializer.Serialize(embedded with { Revision = 5 }, RulesJsonOptions);
        var modifiedRev5 = serializedRev5.Replace(
            "\"revision\": 5,",
            "\"revision\": 5,\n  \"unknownProperty\": true,",
            StringComparison.Ordinal);
        Assert.NotEqual(serializedRev5, modifiedRev5);
        var unknownKeyJson = Encoding.UTF8.GetBytes(modifiedRev5);

        var invalidPayloads = new[]
        {
            JsonSerializer.SerializeToUtf8Bytes(unshippedSpeech, RulesJsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(unshippedPolish, RulesJsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(mismatchedEngine, RulesJsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(whisperOnlyPrimaryParakeet, RulesJsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(whisperOnlySecondaryParakeet, RulesJsonOptions),
            JsonSerializer.SerializeToUtf8Bytes(wrongSchema, RulesJsonOptions),
            unknownKeyJson,
        };

        for (var i = 0; i < invalidPayloads.Length; i++)
        {
            var payload = invalidPayloads[i];
            var sig = Encoding.UTF8.GetBytes(keyPair.SignBase64(payload));
            var service = CreateService(
                Path.Combine(_tempRoot, $"allowlist-{i}"),
                trustedKeys,
                new FakeRulesHttpHandler(payload, sig));

            var result = await service.RefreshIfDueAsync();
            Assert.Equal(SetupRulesRefreshOutcome.InvalidRules, result.Outcome);
            Assert.Equal(1, result.Snapshot.Rules.Revision);
            Assert.Equal(SetupRulesOrigin.Bundled, result.Snapshot.Origin);
            Assert.False(File.Exists(service.CacheFilePath));
        }
    }

    [Fact]
    public async Task DowngradeAndReplayRevisionsNeverReplaceEmbeddedOrCachedRules()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-downgrade-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        var dataDir = Path.Combine(_tempRoot, "downgrade");

        var rev4Bytes = CreateSignedRulesPayloadBytes(revision: 4, version: "2026.12.20");
        var rev4Handler = new FakeRulesHttpHandler(rev4Bytes, Encoding.UTF8.GetBytes(keyPair.SignBase64(rev4Bytes)));
        var first = CreateService(dataDir, trustedKeys, rev4Handler, clock);
        var accepted = await first.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, accepted.Outcome);
        Assert.Equal(4, accepted.Snapshot.Rules.Revision);

        var cachedBytesBefore = await File.ReadAllBytesAsync(first.CacheFilePath);

        foreach (var staleRevision in new[] { 4, 3, 1 })
        {
            clock.Advance(TimeSpan.FromHours(25));
            var staleBytes = CreateSignedRulesPayloadBytes(
                revision: staleRevision,
                version: $"2026.12.{staleRevision}",
                tier1PrimaryModelId: EgOneModelCatalog.MicroId);
            var staleHandler = new FakeRulesHttpHandler(staleBytes, Encoding.UTF8.GetBytes(keyPair.SignBase64(staleBytes)));
            var next = CreateService(dataDir, trustedKeys, staleHandler, clock);

            var result = await next.RefreshIfDueAsync();
            Assert.Equal(SetupRulesRefreshOutcome.NotNewer, result.Outcome);
            Assert.Equal(4, result.Snapshot.Rules.Revision);
            Assert.Equal(SetupRulesOrigin.Cached, result.Snapshot.Origin);
            Assert.Equal(cachedBytesBefore, await File.ReadAllBytesAsync(first.CacheFilePath));
        }

        // Cache at revision == embedded (1) loses tie to bundled copy.
        var tieDir = Path.Combine(_tempRoot, "tie");
        Directory.CreateDirectory(tieDir);
        var rev1Bytes = CreateSignedRulesPayloadBytes(revision: 1, version: "1.0.0");
        var tieEnvelope = SetupRulesVerifier.SerializeSignedEnvelope(rev1Bytes, keyPair.Sign(rev1Bytes), TestKeyId);
        await File.WriteAllTextAsync(Path.Combine(tieDir, SetupRulesRefreshService.CacheFileName), tieEnvelope);
        var tieService = CreateService(
            tieDir,
            trustedKeys,
            new FakeRulesHttpHandler(onRequest: _ => throw new HttpRequestException("Offline")),
            clock);
        var tieSnapshot = tieService.LoadTrustedLocalSnapshot();
        Assert.Equal(SetupRulesOrigin.Bundled, tieSnapshot.Origin);
        Assert.Equal(1, tieSnapshot.Rules.Revision);
    }

    [Fact]
    public async Task CorruptedSignaturesUntrustedKeysAndTamperedCacheFailOpenToTrustedRules()
    {
        var trustedPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-trusted")));
        var wrongPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-wrong")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = trustedPair.PublicKeyBase64,
        };

        var rev5Bytes = CreateSignedRulesPayloadBytes(revision: 5, version: "2026.12.21");
        var rev6Bytes = CreateSignedRulesPayloadBytes(revision: 6, version: "2026.12.22");

        var failureCases = new (Func<HttpRequestMessage, HttpResponseMessage> Handler, SetupRulesRefreshOutcome ExpectedOutcome)[]
        {
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    rev5Bytes,
                    Encoding.UTF8.GetBytes(wrongPair.SignBase64(rev5Bytes))),
                SetupRulesRefreshOutcome.InvalidSignature
            ),
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    rev6Bytes,
                    Encoding.UTF8.GetBytes(trustedPair.SignBase64(rev5Bytes))),
                SetupRulesRefreshOutcome.InvalidSignature
            ),
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    rev5Bytes,
                    Encoding.UTF8.GetBytes("not-valid-base64!")),
                SetupRulesRefreshOutcome.InvalidSignature
            ),
            (
                req => req.RequestUri == SetupRulesSigningPolicy.DefaultSignatureEndpoint
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req }
                    : new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent(rev5Bytes) },
                SetupRulesRefreshOutcome.SignatureUnavailable
            ),
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    Encoding.UTF8.GetBytes(SetupRulesVerifier.SerializeSignedEnvelope(rev5Bytes, trustedPair.Sign(rev5Bytes), AlternateKeyId)),
                    null),
                SetupRulesRefreshOutcome.InvalidSignature
            ),
            (
                req => new HttpResponseMessage(HttpStatusCode.InternalServerError) { RequestMessage = req },
                SetupRulesRefreshOutcome.BadReply
            ),
            (
                req => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri("https://evil.example.com/setup-rules.json")),
                    Content = new ByteArrayContent(rev5Bytes),
                },
                SetupRulesRefreshOutcome.BadReply
            ),
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    Enumerable.Repeat((byte)' ', SetupRulesSigningPolicy.MaximumCacheBytes + 1).ToArray(),
                    Encoding.UTF8.GetBytes(trustedPair.SignBase64(rev5Bytes))),
                SetupRulesRefreshOutcome.BadReply
            ),
            (
                req => FakeRulesHttpHandler.BytesResponse(
                    req,
                    rev5Bytes,
                    Enumerable.Repeat((byte)'A', SetupRulesSigningPolicy.MaximumSignatureBytes + 1).ToArray()),
                SetupRulesRefreshOutcome.SignatureUnavailable
            ),
        };

        for (var i = 0; i < failureCases.Length; i++)
        {
            var (handlerFunc, expectedOutcome) = failureCases[i];
            var service = CreateService(
                Path.Combine(_tempRoot, $"corrupt-{i}"),
                trustedKeys,
                new FakeRulesHttpHandler(onRequest: handlerFunc));

            var result = await service.RefreshIfDueAsync();
            Assert.Equal(expectedOutcome, result.Outcome);
            Assert.Equal(SetupRulesOrigin.Bundled, result.Snapshot.Origin);
            Assert.Equal(1, result.Snapshot.Rules.Revision);
            Assert.False(File.Exists(service.CacheFilePath));
        }

        // Tampered cache file on disk (unsigned raw rules JSON, modified signed payload, oversized cache).
        var tamperedDir = Path.Combine(_tempRoot, "tampered-cache");
        Directory.CreateDirectory(tamperedDir);
        var cachePath = Path.Combine(tamperedDir, SetupRulesRefreshService.CacheFileName);
        var cacheService = CreateService(
            tamperedDir,
            trustedKeys,
            new FakeRulesHttpHandler(onRequest: _ => throw new HttpRequestException("Offline")));

        await File.WriteAllBytesAsync(cachePath, rev5Bytes);
        Assert.Equal(SetupRulesOrigin.Bundled, cacheService.LoadTrustedLocalSnapshot().Origin);

        var mixedEnvelope = SetupRulesVerifier.SerializeSignedEnvelope(rev6Bytes, trustedPair.Sign(rev5Bytes), TestKeyId);
        await File.WriteAllTextAsync(cachePath, mixedEnvelope);
        Assert.Equal(SetupRulesOrigin.Bundled, cacheService.LoadTrustedLocalSnapshot().Origin);

        await File.WriteAllBytesAsync(cachePath, new byte[SetupRulesSigningPolicy.MaximumCacheBytes + 1]);
        Assert.Equal(SetupRulesOrigin.Bundled, cacheService.LoadTrustedLocalSnapshot().Origin);
    }

    [Fact]
    public async Task DailyCooldownThrottlesAcrossRelaunchesAndHandlesClockRollback()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-cooldown-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero));
        var rev2 = CreateSignedRulesPayloadBytes(revision: 2, version: "2026.12.20");
        var rev3 = CreateSignedRulesPayloadBytes(revision: 3, version: "2026.12.21");
        var currentPayload = rev2;

        var handler = new FakeRulesHttpHandler(req =>
            FakeRulesHttpHandler.BytesResponse(
                req,
                currentPayload,
                Encoding.UTF8.GetBytes(keyPair.SignBase64(currentPayload))));
        var dataDir = Path.Combine(_tempRoot, "cooldown");

        var first = CreateService(dataDir, trustedKeys, handler, clock);
        var r1 = await first.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, r1.Outcome);
        Assert.Equal(2, handler.RequestCount);

        // Immediately and 23h59m later (even on a brand-new service instance): still throttled.
        Assert.Equal(SetupRulesRefreshOutcome.NotDue, (await first.RefreshIfDueAsync()).Outcome);
        clock.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        var relaunchedBeforeDue = CreateService(dataDir, trustedKeys, handler, clock);
        var r2 = await relaunchedBeforeDue.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.NotDue, r2.Outcome);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(2, r2.Snapshot.Rules.Revision);

        // At 24h00m: refresh executes and picks up revision 3.
        currentPayload = rev3;
        clock.Advance(TimeSpan.FromMinutes(1));
        var relaunchedAtDue = CreateService(dataDir, trustedKeys, handler, clock);
        var r3 = await relaunchedAtDue.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, r3.Outcome);
        Assert.Equal(3, r3.Snapshot.Rules.Revision);
        Assert.Equal(4, handler.RequestCount);

        // Clock moved backwards: treated as due immediately so wrong future clock never locks out updates.
        clock.Advance(TimeSpan.FromMinutes(-5));
        var r4 = await relaunchedAtDue.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.NotNewer, r4.Outcome);
        Assert.Equal(6, handler.RequestCount);

        // Failed offline refresh still consumes cooldown for 24h.
        var offlineDir = Path.Combine(_tempRoot, "offline-cooldown");
        var offlineHandler = new FakeRulesHttpHandler(_ => throw new HttpRequestException("Offline"));
        var offlineService = CreateService(offlineDir, trustedKeys, offlineHandler, clock);
        Assert.Equal(SetupRulesRefreshOutcome.TransportFailed, (await offlineService.RefreshIfDueAsync()).Outcome);
        Assert.Equal(1, offlineHandler.RequestCount);
        Assert.Equal(SetupRulesRefreshOutcome.NotDue, (await offlineService.RefreshIfDueAsync()).Outcome);
        Assert.Equal(1, offlineHandler.RequestCount);
    }

    [Fact]
    public async Task TimeoutOfflineAndCallerCancellationFailSafelyWithoutHanging()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-timeout-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        // Bounded 50ms HTTP timeout triggers TaskCanceledException internally -> fails open as TransportFailed.
        var slowHandler = new FakeRulesHttpHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var timeoutService = CreateService(
            Path.Combine(_tempRoot, "timeout"),
            trustedKeys,
            slowHandler,
            httpTimeout: TimeSpan.FromMilliseconds(50));

        var timeoutResult = await timeoutService.RefreshIfDueAsync();
        Assert.Equal(SetupRulesRefreshOutcome.TransportFailed, timeoutResult.Outcome);
        Assert.Equal(SetupRulesOrigin.Bundled, timeoutResult.Snapshot.Origin);
        Assert.Equal(1, timeoutResult.Snapshot.Rules.Revision);

        // Explicit caller cancellation aborts immediately. It is sent once the request is under way, and the
        // service's own limit cannot come first.
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingHandler = new FakeRulesHttpHandler(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var cancelService = CreateService(Path.Combine(_tempRoot, "cancel"), trustedKeys, waitingHandler);
        var cancelled = cancelService.RefreshIfDueAsync(cancellationToken: cts.Token);
        await entered.Task.WaitAsync(NoLimit);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        // Immediate 200 OK headers with stalled rules body must bound total transfer and not wedge future refreshes.
        var stalledRulesClock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
        var rev2 = CreateSignedRulesPayloadBytes(revision: 2, version: "2026.12.20");
        var rev2Sig = Encoding.UTF8.GetBytes(keyPair.SignBase64(rev2));
        var stallRulesBody = true;
        var stalledRulesHandler = new FakeRulesHttpHandler((req, _) =>
        {
            if (stallRulesBody)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StalledBodyHttpContent(),
                });
            }

            return Task.FromResult(FakeRulesHttpHandler.BytesResponse(req, rev2, rev2Sig));
        });
        var stalledRulesService = CreateService(
            Path.Combine(_tempRoot, "stalled-rules-body"),
            trustedKeys,
            stalledRulesHandler,
            timeProvider: stalledRulesClock,
            httpTimeout: TimeSpan.FromMilliseconds(50));

        var stalledRulesResult = await stalledRulesService.RefreshIfDueAsync().WaitAsync(NoLimit);
        Assert.Equal(SetupRulesRefreshOutcome.TransportFailed, stalledRulesResult.Outcome);

        stallRulesBody = false;
        SetDownloadLimit(stalledRulesService, NoLimit);
        stalledRulesClock.Advance(TimeSpan.FromHours(25));
        var recoveredResult = await stalledRulesService.RefreshIfDueAsync().WaitAsync(NoLimit);
        Assert.Equal(SetupRulesRefreshOutcome.Accepted, recoveredResult.Outcome);
        Assert.Equal(2, recoveredResult.Snapshot.Rules.Revision);

        // Stalled signature body after valid rules headers returns SignatureUnavailable within timeout.
        SetupRulesRefreshService? stalledSigService = null;
        var stalledSigHandler = new FakeRulesHttpHandler((req, _) =>
        {
            if (req.RequestUri == SetupRulesSigningPolicy.DefaultSignatureEndpoint)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StalledBodyHttpContent(),
                });
            }

            // The rules file has had all the time it needs; only the signature request gets the short limit.
            SetDownloadLimit(stalledSigService!, TimeSpan.FromMilliseconds(50));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(rev2),
            });
        });
        stalledSigService = CreateService(
            Path.Combine(_tempRoot, "stalled-sig-body"),
            trustedKeys,
            stalledSigHandler);

        var stalledSigResult = await stalledSigService.RefreshIfDueAsync().WaitAsync(NoLimit);
        Assert.Equal(SetupRulesRefreshOutcome.SignatureUnavailable, stalledSigResult.Outcome);
    }

    [Fact]
    public async Task ConcurrentRefreshCallsCoalesceIntoSingleNetworkFetch()
    {
        var keyPair = TestEd25519KeyPair.FromSeed(SHA256.HashData(Encoding.UTF8.GetBytes("wave13a-coalesce-key")));
        var trustedKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TestKeyId] = keyPair.PublicKeyBase64,
        };

        var payloadBytes = CreateSignedRulesPayloadBytes(revision: 2, version: "2026.12.20");
        var sigBytes = Encoding.UTF8.GetBytes(keyPair.SignBase64(payloadBytes));
        var firstRequestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeRulesHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri == SetupRulesSigningPolicy.DefaultRulesEndpoint)
            {
                firstRequestEntered.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return FakeRulesHttpHandler.BytesResponse(req, payloadBytes, sigBytes);
        });

        var service = CreateService(Path.Combine(_tempRoot, "coalesce"), trustedKeys, handler);
        var task1 = service.RefreshIfDueAsync();
        await firstRequestEntered.Task.WaitAsync(NoLimit);

        var task2 = service.RefreshIfDueAsync();
        var task3 = service.RefreshIfDueAsync();
        releaseFirstRequest.TrySetResult();

        var results = await Task.WhenAll(task1, task2, task3);
        Assert.All(results, r =>
        {
            Assert.Equal(SetupRulesRefreshOutcome.Accepted, r.Outcome);
            Assert.Equal(2, r.Snapshot.Rules.Revision);
        });
        Assert.Equal(2, handler.RequestCount);
    }

    private static SetupRulesRefreshService CreateService(
        string dataDirectory,
        Dictionary<string, string> trustedKeys,
        HttpMessageHandler handler,
        TimeProvider? timeProvider = null,
        TimeSpan? httpTimeout = null,
        bool adoptIntoGlobalCurrent = false) =>
        new(
            dataDirectory: dataDirectory,
            trustedPublicKeys: trustedKeys,
            messageHandler: handler,
            timeProvider: timeProvider,
            // The app's own limit is 5 seconds; a slow build machine must not reach it in a case that is not about it.
            httpTimeout: httpTimeout ?? NoLimit,
            adoptIntoGlobalCurrent: adoptIntoGlobalCurrent);

    // The service has one download limit for all its requests. A case that wants the short one on the stalled
    // request only changes it between requests.
    private static void SetDownloadLimit(SetupRulesRefreshService service, TimeSpan limit) =>
        typeof(SetupRulesRefreshService)
            .GetField("_httpTimeout", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, limit);

    private static byte[] CreateSignedRulesPayloadBytes(
        int revision,
        string version,
        string? tier1PrimaryModelId = null)
    {
        var embedded = WindowsSetupRules.LoadEmbeddedStrict();
        var updatedPolishRules = tier1PrimaryModelId is null
            ? embedded.PolishRules
            : embedded.PolishRules
                .Select((rule, index) => index == 1
                    ? rule with { PrimaryModelId = tier1PrimaryModelId }
                    : rule)
                .ToArray();

        var updated = embedded with
        {
            Revision = revision,
            Version = version,
            PolishRules = updatedPolishRules,
        };
        return JsonSerializer.SerializeToUtf8Bytes(updated, RulesJsonOptions);
    }

    private static SetupHardwareSnapshot CreateHardwareSnapshot(
        double ramGb,
        GpuAccelerationKind gpu,
        double? vramGb,
        int cores) => new(
            InstalledRamGb: ramGb,
            GpuKind: gpu,
            DedicatedVramGb: vramGb,
            PhysicalCoreCount: cores,
            PerformanceCoreCount: cores,
            Architecture: ProcessorArchitectureKind.X64,
            AvailableDiskGb: 200d,
            SelectedLanguageCode: "en",
            SystemLanguageCode: "en-US");

    private sealed class StalledBodyHttpContent : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StalledReadStream());

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StalledReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class FakeRulesHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        private readonly object _lock = new();
        private readonly List<Uri> _requestedUris = [];

        public FakeRulesHttpHandler(byte[] payloadBytes, byte[]? signatureBytes)
            : this(req => BytesResponse(req, payloadBytes, signatureBytes))
        {
        }

        public FakeRulesHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> onRequest)
            : this((req, _) => Task.FromResult(onRequest(req)))
        {
        }

        public FakeRulesHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> onRequest)
        {
            _responder = onRequest;
        }

        public int RequestCount
        {
            get
            {
                lock (_lock)
                {
                    return _requestedUris.Count;
                }
            }
        }

        public Uri[] RequestedUris
        {
            get
            {
                lock (_lock)
                {
                    return [.. _requestedUris];
                }
            }
        }

        public static HttpResponseMessage BytesResponse(
            HttpRequestMessage request,
            byte[] payloadBytes,
            byte[]? signatureBytes)
        {
            if (request.RequestUri == SetupRulesSigningPolicy.DefaultSignatureEndpoint)
            {
                if (signatureBytes is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(signatureBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(payloadBytes),
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
            {
                lock (_lock)
                {
                    _requestedUris.Add(request.RequestUri);
                }
            }

            return _responder(request, cancellationToken);
        }
    }

    private sealed class TestEd25519KeyPair
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger L =
            (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
        private static readonly BigInteger D = Mod((-121665) * ModInverse(121666));
        private static readonly BigInteger TwoD = Mod(2 * D);
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) >> 2, P);
        private static readonly Point BasePoint = CreateBasePoint();

        private readonly BigInteger _scalar;
        private readonly byte[] _prefix;
        private readonly byte[] _publicKey;

        private TestEd25519KeyPair(BigInteger scalar, byte[] prefix, byte[] publicKey)
        {
            _scalar = scalar;
            _prefix = prefix;
            _publicKey = publicKey;
        }

        public byte[] PublicKey => _publicKey;
        public string PublicKeyBase64 => Convert.ToBase64String(_publicKey);

        public static TestEd25519KeyPair FromSeed(ReadOnlySpan<byte> seed)
        {
            if (seed.Length != 32)
            {
                throw new ArgumentException("Seed must be 32 bytes.", nameof(seed));
            }

            var digest = SHA512.HashData(seed);
            var clamped = digest[..32];
            clamped[0] &= 248;
            clamped[31] &= 127;
            clamped[31] |= 64;

            var scalar = new BigInteger(clamped, isUnsigned: true, isBigEndian: false);
            var publicPoint = ScalarMultiply(BasePoint, scalar);
            return new TestEd25519KeyPair(scalar, digest[32..64], EncodePoint(publicPoint));
        }

        public byte[] Sign(ReadOnlySpan<byte> message)
        {
            var rHash = HashTwo(_prefix, message);
            var r = new BigInteger(rHash, isUnsigned: true, isBigEndian: false) % L;
            var rEncoded = EncodePoint(ScalarMultiply(BasePoint, r));

            var kHash = HashThree(rEncoded, _publicKey, message);
            var k = new BigInteger(kHash, isUnsigned: true, isBigEndian: false) % L;
            var s = (r + (k * _scalar)) % L;

            var signature = new byte[64];
            Buffer.BlockCopy(rEncoded, 0, signature, 0, 32);
            s.TryWriteBytes(signature.AsSpan(32), out _, isUnsigned: true, isBigEndian: false);
            return signature;
        }

        public string SignBase64(ReadOnlySpan<byte> message) => Convert.ToBase64String(Sign(message));

        private static byte[] HashTwo(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            sha.AppendData(a);
            sha.AppendData(b);
            return sha.GetHashAndReset();
        }

        private static byte[] HashThree(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            sha.AppendData(a);
            sha.AppendData(b);
            sha.AppendData(c);
            return sha.GetHashAndReset();
        }

        private static Point CreateBasePoint()
        {
            var y = Mod(4 * ModInverse(5));
            var y2 = Mod(y * y);
            var u = Mod(y2 - BigInteger.One);
            var v = Mod((D * y2) + BigInteger.One);
            var v3 = Mod(Mod(v * v) * v);
            var v7 = Mod(Mod(v3 * v3) * v);
            var x = Mod(Mod(u * v3) * BigInteger.ModPow(Mod(u * v7), (P - 5) >> 3, P));
            if (Mod(v * Mod(x * x)) != u)
            {
                x = Mod(x * SqrtM1);
            }

            if ((x & BigInteger.One) != 0)
            {
                x = P - x;
            }

            return new Point(x, y, BigInteger.One, Mod(x * y));
        }

        private static byte[] EncodePoint(Point point)
        {
            var zInv = ModInverse(point.Z);
            var x = Mod(point.X * zInv);
            var y = Mod(point.Y * zInv);

            var encoded = new byte[32];
            y.TryWriteBytes(encoded, out _, isUnsigned: true, isBigEndian: false);
            if ((x & BigInteger.One) != 0)
            {
                encoded[31] |= 0x80;
            }

            return encoded;
        }

        private static Point ScalarMultiply(Point point, BigInteger scalar)
        {
            var result = Point.Identity;
            var addend = point;
            while (scalar.Sign > 0)
            {
                if ((scalar & BigInteger.One) != 0)
                {
                    result = Add(result, addend);
                }

                scalar >>= 1;
                if (scalar.Sign > 0)
                {
                    addend = Double(addend);
                }
            }

            return result;
        }

        private static Point Add(Point p1, Point p2)
        {
            var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
            var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
            var c = Mod(Mod(p1.T * TwoD) * p2.T);
            var d = Mod(2 * Mod(p1.Z * p2.Z));
            var e = Mod(b - a);
            var f = Mod(d - c);
            var g = Mod(d + c);
            var h = Mod(b + a);
            return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        private static Point Double(Point p)
        {
            var a = Mod(p.X * p.X);
            var b = Mod(p.Y * p.Y);
            var c = Mod(2 * Mod(p.Z * p.Z));
            var h = Mod(-(a + b));
            var sum = p.X + p.Y;
            var e = Mod(Mod(sum * sum) - a - b);
            var g = Mod(b - a);
            var f = Mod(g - c);
            return new Point(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
        }

        private static BigInteger Mod(BigInteger value)
        {
            var r = value % P;
            return r.Sign < 0 ? r + P : r;
        }

        private static BigInteger ModInverse(BigInteger value) =>
            BigInteger.ModPow(Mod(value), P - 2, P);

        private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T)
        {
            public static Point Identity { get; } = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
        }
    }
}
