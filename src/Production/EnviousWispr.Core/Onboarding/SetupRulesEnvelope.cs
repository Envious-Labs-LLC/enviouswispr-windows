using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Security;

namespace EnviousWispr.Core.Onboarding;

/// <summary>
/// Pinned endpoints, signing keys, and size/cadence bounds for remote and cached setup rules.
/// </summary>
public static class SetupRulesSigningPolicy
{
    public const string PinnedKeyId = "setup-rules-2026-11";

    /// <summary>
    /// Production Ed25519 public key shared with macOS SetupRulesSignature (32 raw bytes, standard Base64).
    /// </summary>
    public const string PinnedPublicKeyBase64 = "jRkec6xbPEc82+HCe/G9wJBvRgW7YQRE7J1FQOTJ5ZA=";

    public const int CurrentEnvelopeFormat = 1;
    public const int MaximumPayloadBytes = 64 * 1024;
    public const int MaximumSignatureBytes = 256;
    public const int MaximumCacheBytes = ((MaximumPayloadBytes * 4) / 3) + (4 * 1024);

    public static Uri DefaultRulesEndpoint { get; } = new("https://enviouswispr.com/setup-rules.json");
    public static Uri DefaultSignatureEndpoint { get; } = new("https://enviouswispr.com/setup-rules.json.sig");
    public static TimeSpan DefaultRefreshCooldown { get; } = TimeSpan.FromHours(24);
    public static TimeSpan DefaultHttpTimeout { get; } = TimeSpan.FromSeconds(5);

    public static IReadOnlyDictionary<string, string> DefaultTrustedPublicKeys { get; } =
        new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [PinnedKeyId] = PinnedPublicKeyBase64,
            });
}

/// <summary>
/// Signed setup-rules envelope storing exact verified UTF-8 payload bytes alongside its Ed25519 signature.
/// </summary>
public sealed record SetupRulesSignedEnvelope(
    int Format,
    string KeyId,
    string PayloadBase64,
    string SignatureBase64);

public enum SetupRulesVerificationStatus
{
    Verified,
    InvalidEnvelope,
    UntrustedKey,
    InvalidSignature,
    InvalidRules,
}

public sealed record SetupRulesVerificationResult(
    SetupRulesVerificationStatus Status,
    WindowsSetupRules? Rules = null,
    string? MatchedKeyId = null,
    ReadOnlyMemory<byte> PayloadBytes = default,
    ReadOnlyMemory<byte> SignatureBytes = default)
{
    public bool Succeeded => Status == SetupRulesVerificationStatus.Verified && Rules is not null;
}

/// <summary>
/// Verifies detached or enveloped Ed25519 signatures over setup-rules payloads before rules validation.
/// </summary>
public static class SetupRulesVerifier
{
    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static SetupRulesVerificationResult VerifyDetached(
        ReadOnlySpan<byte> payloadBytes,
        ReadOnlySpan<byte> signatureTextBytes,
        IReadOnlyDictionary<string, string>? trustedPublicKeys = null)
    {
        if (payloadBytes.IsEmpty || payloadBytes.Length > SetupRulesSigningPolicy.MaximumPayloadBytes)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidRules);
        }

        if (signatureTextBytes.IsEmpty || signatureTextBytes.Length > SetupRulesSigningPolicy.MaximumSignatureBytes)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
        }

        var signatureText = Encoding.UTF8.GetString(signatureTextBytes).Trim();
        if (string.IsNullOrWhiteSpace(signatureText))
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
        }

        Span<byte> signatureBytes = stackalloc byte[Ed25519Verifier.SignatureByteLength];
        if (!Convert.TryFromBase64String(signatureText, signatureBytes, out var signatureLength) ||
            signatureLength != Ed25519Verifier.SignatureByteLength)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
        }

        var keys = trustedPublicKeys ?? SetupRulesSigningPolicy.DefaultTrustedPublicKeys;
        string? matchedKeyId = null;
        var hasValidTrustedKey = false;
        Span<byte> keyBytes = stackalloc byte[Ed25519Verifier.PublicKeyByteLength];

        foreach (var (keyId, publicKeyBase64) in keys)
        {
            if (string.IsNullOrWhiteSpace(keyId) ||
                string.IsNullOrWhiteSpace(publicKeyBase64) ||
                !Convert.TryFromBase64String(publicKeyBase64.Trim(), keyBytes, out var keyLength) ||
                keyLength != Ed25519Verifier.PublicKeyByteLength)
            {
                continue;
            }

            hasValidTrustedKey = true;
            if (Ed25519Verifier.Verify(keyBytes, payloadBytes, signatureBytes))
            {
                matchedKeyId = keyId;
                break;
            }
        }

        if (!hasValidTrustedKey)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.UntrustedKey);
        }

        if (matchedKeyId is null)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
        }

        return ValidateParsedPayload(
            payloadBytes,
            signatureBytes.ToArray(),
            matchedKeyId);
    }

    public static SetupRulesVerificationResult VerifyEnvelope(
        ReadOnlySpan<byte> envelopeBytes,
        IReadOnlyDictionary<string, string>? trustedPublicKeys = null)
    {
        if (envelopeBytes.IsEmpty || envelopeBytes.Length > SetupRulesSigningPolicy.MaximumCacheBytes)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidEnvelope);
        }

        SetupRulesSignedEnvelope? envelope;
        byte[] payloadBytes;
        Span<byte> signatureBytes = stackalloc byte[Ed25519Verifier.SignatureByteLength];
        try
        {
            envelope = JsonSerializer.Deserialize<SetupRulesSignedEnvelope>(envelopeBytes, EnvelopeJsonOptions);
            if (envelope is null ||
                envelope.Format != SetupRulesSigningPolicy.CurrentEnvelopeFormat ||
                string.IsNullOrWhiteSpace(envelope.KeyId) ||
                string.IsNullOrWhiteSpace(envelope.PayloadBase64) ||
                string.IsNullOrWhiteSpace(envelope.SignatureBase64))
            {
                return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidEnvelope);
            }

            payloadBytes = Convert.FromBase64String(envelope.PayloadBase64);
            if (!Convert.TryFromBase64String(envelope.SignatureBase64.Trim(), signatureBytes, out var sigLength) ||
                sigLength != Ed25519Verifier.SignatureByteLength)
            {
                return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidEnvelope);
        }

        if (payloadBytes.Length == 0 || payloadBytes.Length > SetupRulesSigningPolicy.MaximumPayloadBytes)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidRules);
        }

        var keys = trustedPublicKeys ?? SetupRulesSigningPolicy.DefaultTrustedPublicKeys;
        if (!keys.TryGetValue(envelope.KeyId, out var publicKeyBase64) ||
            string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.UntrustedKey);
        }

        Span<byte> keyBytes = stackalloc byte[Ed25519Verifier.PublicKeyByteLength];
        if (!Convert.TryFromBase64String(publicKeyBase64.Trim(), keyBytes, out var keyLength) ||
            keyLength != Ed25519Verifier.PublicKeyByteLength)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.UntrustedKey);
        }

        if (!Ed25519Verifier.Verify(keyBytes, payloadBytes, signatureBytes))
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidSignature);
        }

        return ValidateParsedPayload(
            payloadBytes,
            signatureBytes.ToArray(),
            envelope.KeyId);
    }

    public static bool LooksLikeSignedEnvelope(ReadOnlySpan<byte> jsonBytes)
    {
        if (jsonBytes.IsEmpty)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes.ToArray());
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                (doc.RootElement.TryGetProperty("format", out _) ||
                 doc.RootElement.TryGetProperty("payloadBase64", out _) ||
                 doc.RootElement.TryGetProperty("signatureBase64", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string SerializeSignedEnvelope(
        ReadOnlySpan<byte> payloadBytes,
        ReadOnlySpan<byte> signatureBytes,
        string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (payloadBytes.IsEmpty || payloadBytes.Length > SetupRulesSigningPolicy.MaximumPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadBytes));
        }

        if (signatureBytes.Length != Ed25519Verifier.SignatureByteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(signatureBytes));
        }

        var envelope = new SetupRulesSignedEnvelope(
            Format: SetupRulesSigningPolicy.CurrentEnvelopeFormat,
            KeyId: keyId,
            PayloadBase64: Convert.ToBase64String(payloadBytes),
            SignatureBase64: Convert.ToBase64String(signatureBytes));
        return JsonSerializer.Serialize(envelope, EnvelopeJsonOptions);
    }

    private static SetupRulesVerificationResult ValidateParsedPayload(
        ReadOnlySpan<byte> payloadBytes,
        byte[] signatureBytes,
        string keyId)
    {
        try
        {
            var json = Encoding.UTF8.GetString(payloadBytes);
            var rules = WindowsSetupRules.Parse(json);
            return new SetupRulesVerificationResult(
                SetupRulesVerificationStatus.Verified,
                Rules: rules,
                MatchedKeyId: keyId,
                PayloadBytes: payloadBytes.ToArray(),
                SignatureBytes: signatureBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return new SetupRulesVerificationResult(SetupRulesVerificationStatus.InvalidRules);
        }
    }
}
