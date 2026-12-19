using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Networking;

namespace EnviousWispr.LLM;

public sealed record VerifiedChatGptIdentity(
    string AccountId,
    string? Email,
    string? PlanType = null);

public interface IChatGptIdTokenVerifier
{
    Task<VerifiedChatGptIdentity> VerifyAsync(
        string idToken,
        string expectedNonce,
        string expectedClientId,
        CancellationToken cancellationToken = default);
}

public sealed class ChatGptIdTokenVerificationException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class ChatGptIdTokenVerifier : IChatGptIdTokenVerifier, IDisposable
{
    internal static readonly Uri JwksUri = new("https://auth.openai.com/.well-known/jwks.json");
    internal const string RequiredAlgorithm = "RS256";
    internal const int MinimumModulusBytes = 256;
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60);

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _requestTimeout;
    private readonly SemaphoreSlim _jwksGate = new(1, 1);
    private IReadOnlyDictionary<string, RSAParameters>? _cachedKeys;
    private bool _disposed;

    public ChatGptIdTokenVerifier(
        HttpMessageHandler? messageHandler = null,
        TimeProvider? timeProvider = null,
        TimeSpan? requestTimeout = null)
    {
        _httpClient = SharedHttpClients.CreateClient(
            messageHandler,
            HttpClientProfile.Default,
            Timeout.InfiniteTimeSpan);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_requestTimeout, TimeSpan.Zero);
    }

    public async Task<VerifiedChatGptIdentity> VerifyAsync(
        string idToken,
        string expectedNonce,
        string expectedClientId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(idToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedNonce);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedClientId);

        var segments = idToken.Split('.');
        if (segments.Length != 3 ||
            string.IsNullOrEmpty(segments[0]) ||
            string.IsNullOrEmpty(segments[1]) ||
            string.IsNullOrEmpty(segments[2]))
        {
            throw new ChatGptIdTokenVerificationException("ID token must have three JWT segments.");
        }

        byte[] headerBytes;
        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            headerBytes = ChatGptOAuthClient.Base64UrlDecode(segments[0]);
            payloadBytes = ChatGptOAuthClient.Base64UrlDecode(segments[1]);
            signatureBytes = ChatGptOAuthClient.Base64UrlDecode(segments[2]);
        }
        catch (FormatException exception)
        {
            throw new ChatGptIdTokenVerificationException("ID token contains invalid Base64Url encoding.", exception);
        }

        string kid;
        try
        {
            using var headerDoc = JsonDocument.Parse(headerBytes);
            var header = headerDoc.RootElement;
            if (header.ValueKind != JsonValueKind.Object)
            {
                throw new ChatGptIdTokenVerificationException("ID token header is not an object.");
            }

            var alg = header.TryGetProperty("alg", out var algEl) && algEl.ValueKind == JsonValueKind.String
                ? algEl.GetString()
                : null;
            if (!string.Equals(alg, RequiredAlgorithm, StringComparison.Ordinal))
            {
                throw new ChatGptIdTokenVerificationException($"Unsupported ID token algorithm '{alg}'.");
            }

            var parsedKid = header.TryGetProperty("kid", out var kidEl) && kidEl.ValueKind == JsonValueKind.String
                ? kidEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(parsedKid))
            {
                throw new ChatGptIdTokenVerificationException("ID token header is missing 'kid'.");
            }

            kid = parsedKid.Trim();
        }
        catch (JsonException exception)
        {
            throw new ChatGptIdTokenVerificationException("ID token header is invalid JSON.", exception);
        }

        var rsaParams = await ResolveSigningKeyAsync(kid, cancellationToken).ConfigureAwait(false);

        // Verify signature BEFORE trusting or reading any claims from the payload.
        var signingInput = Encoding.ASCII.GetBytes($"{segments[0]}.{segments[1]}");
        using (var rsa = RSA.Create())
        {
            rsa.ImportParameters(rsaParams);
            if (!rsa.VerifyData(signingInput, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                throw new ChatGptIdTokenVerificationException("ID token signature verification failed.");
            }
        }

        return ValidateAndExtractClaims(payloadBytes, expectedNonce, expectedClientId, _timeProvider.GetUtcNow());
    }

    private static VerifiedChatGptIdentity ValidateAndExtractClaims(
        byte[] payloadBytes,
        string expectedNonce,
        string expectedClientId,
        DateTimeOffset now)
    {
        try
        {
            using var payloadDoc = JsonDocument.Parse(payloadBytes);
            var root = payloadDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ChatGptIdTokenVerificationException("ID token claims must be a JSON object.");
            }

            var iss = root.TryGetProperty("iss", out var issEl) && issEl.ValueKind == JsonValueKind.String
                ? issEl.GetString()
                : null;
            if (!string.Equals(iss, ChatGptOAuthClient.ExpectedIssuer, StringComparison.Ordinal))
            {
                throw new ChatGptIdTokenVerificationException("ID token issuer mismatch.");
            }

            if (!AudienceMatches(root, expectedClientId))
            {
                throw new ChatGptIdTokenVerificationException("ID token audience mismatch.");
            }

            if (!root.TryGetProperty("exp", out var expEl) ||
                expEl.ValueKind != JsonValueKind.Number ||
                !expEl.TryGetInt64(out var expUnixSeconds))
            {
                throw new ChatGptIdTokenVerificationException("ID token is missing expiration claim.");
            }

            var nowUnix = now.ToUnixTimeSeconds();
            if (expUnixSeconds + (long)ClockSkew.TotalSeconds <= nowUnix)
            {
                throw new ChatGptIdTokenVerificationException("ID token has expired.");
            }

            if (root.TryGetProperty("nbf", out var nbfEl) &&
                nbfEl.ValueKind == JsonValueKind.Number &&
                nbfEl.TryGetInt64(out var nbfUnixSeconds) &&
                nbfUnixSeconds - (long)ClockSkew.TotalSeconds > nowUnix)
            {
                throw new ChatGptIdTokenVerificationException("ID token is not yet valid.");
            }

            var nonce = root.TryGetProperty("nonce", out var nonceEl) && nonceEl.ValueKind == JsonValueKind.String
                ? nonceEl.GetString()
                : null;
            if (!string.Equals(nonce, expectedNonce, StringComparison.Ordinal))
            {
                throw new ChatGptIdTokenVerificationException("ID token nonce mismatch.");
            }

            var sub = root.TryGetProperty("sub", out var subEl) && subEl.ValueKind == JsonValueKind.String
                ? subEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(sub))
            {
                throw new ChatGptIdTokenVerificationException("ID token subject ('sub') is missing.");
            }

            string? email = null;
            if (root.TryGetProperty("email", out var emailEl) && emailEl.ValueKind == JsonValueKind.String)
            {
                var candidate = emailEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(candidate))
                {
                    email = candidate;
                }
            }

            string? planType = null;
            if (root.TryGetProperty("https://api.openai.com/auth", out var authClaim) &&
                authClaim.ValueKind == JsonValueKind.Object &&
                authClaim.TryGetProperty("chatgpt_plan_type", out var planEl) &&
                planEl.ValueKind == JsonValueKind.String)
            {
                var candidate = planEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(candidate))
                {
                    planType = candidate;
                }
            }

            return new VerifiedChatGptIdentity(sub, email, planType);
        }
        catch (JsonException exception)
        {
            throw new ChatGptIdTokenVerificationException("ID token payload is invalid JSON.", exception);
        }
    }

    private static bool AudienceMatches(JsonElement root, string expectedClientId)
    {
        if (!root.TryGetProperty("aud", out var audEl))
        {
            return false;
        }

        if (audEl.ValueKind == JsonValueKind.String)
        {
            return string.Equals(audEl.GetString(), expectedClientId, StringComparison.Ordinal);
        }

        if (audEl.ValueKind == JsonValueKind.Array)
        {
            var containsClient = false;
            var audienceCount = 0;
            foreach (var item in audEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                audienceCount++;
                if (string.Equals(item.GetString(), expectedClientId, StringComparison.Ordinal))
                {
                    containsClient = true;
                }
            }

            if (!containsClient)
            {
                return false;
            }

            if (audienceCount > 1 &&
                root.TryGetProperty("azp", out var azpEl) &&
                azpEl.ValueKind == JsonValueKind.String)
            {
                return string.Equals(azpEl.GetString(), expectedClientId, StringComparison.Ordinal);
            }

            return true;
        }

        return false;
    }

    private async Task<RSAParameters> ResolveSigningKeyAsync(string kid, CancellationToken cancellationToken)
    {
        await _jwksGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedKeys is not null && _cachedKeys.TryGetValue(kid, out var cached))
            {
                return cached;
            }

            var refreshed = await FetchJwksAsync(cancellationToken).ConfigureAwait(false);
            _cachedKeys = refreshed;
            if (refreshed.TryGetValue(kid, out var found))
            {
                return found;
            }

            throw new ChatGptIdTokenVerificationException($"Signing key '{kid}' not found in OpenAI JWKS.");
        }
        finally
        {
            _jwksGate.Release();
        }
    }

    private async Task<IReadOnlyDictionary<string, RSAParameters>> FetchJwksAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, JwksUri);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ChatGptIdTokenVerificationException(
                    $"OpenAI JWKS endpoint returned HTTP {(int)response.StatusCode}.");
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("keys", out var keysElement) ||
                keysElement.ValueKind != JsonValueKind.Array)
            {
                throw new ChatGptIdTokenVerificationException("OpenAI JWKS response is missing 'keys'.");
            }

            var keys = new Dictionary<string, RSAParameters>(StringComparer.Ordinal);
            foreach (var keyElement in keysElement.EnumerateArray())
            {
                if (keyElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var kty = keyElement.TryGetProperty("kty", out var ktyEl) ? ktyEl.GetString() : null;
                var alg = keyElement.TryGetProperty("alg", out var algEl) ? algEl.GetString() : null;
                var use = keyElement.TryGetProperty("use", out var useEl) ? useEl.GetString() : null;
                var keyId = keyElement.TryGetProperty("kid", out var kidEl) ? kidEl.GetString()?.Trim() : null;
                var n = keyElement.TryGetProperty("n", out var nEl) ? nEl.GetString() : null;
                var e = keyElement.TryGetProperty("e", out var eEl) ? eEl.GetString() : null;

                if (!string.Equals(kty, "RSA", StringComparison.Ordinal) ||
                    (alg is not null && !string.Equals(alg, RequiredAlgorithm, StringComparison.Ordinal)) ||
                    (use is not null && !string.Equals(use, "sig", StringComparison.Ordinal)) ||
                    string.IsNullOrWhiteSpace(keyId) ||
                    string.IsNullOrWhiteSpace(n) ||
                    string.IsNullOrWhiteSpace(e))
                {
                    continue;
                }

                try
                {
                    var modulus = ChatGptOAuthClient.Base64UrlDecode(n);
                    var exponent = ChatGptOAuthClient.Base64UrlDecode(e);
                    if (modulus.Length < MinimumModulusBytes || exponent.Length == 0)
                    {
                        continue;
                    }

                    keys[keyId] = new RSAParameters
                    {
                        Modulus = modulus,
                        Exponent = exponent,
                    };
                }
                catch (FormatException)
                {
                }
            }

            return keys;
        }
        catch (ChatGptIdTokenVerificationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            OperationCanceledException or
            HttpRequestException or
            IOException or
            JsonException)
        {
            throw new ChatGptIdTokenVerificationException("Failed to fetch or parse OpenAI JWKS.", exception);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
        _jwksGate.Dispose();
    }
}
