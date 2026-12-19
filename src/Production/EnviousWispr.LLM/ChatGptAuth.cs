using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Polish;

namespace EnviousWispr.LLM;

public enum ChatGptCallbackEvaluationKind
{
    Ignore,
    Authorized,
    DeniedByUser,
    InvalidCallback,
    ClientIdMismatch,
}

public sealed record ChatGptPendingSignInRequest(
    string CodeVerifier,
    string CodeChallenge,
    string State,
    string Nonce,
    string? ExpectedClientId);

public sealed record ChatGptCallbackEvaluation(
    ChatGptCallbackEvaluationKind Kind,
    string? AuthorizationCode = null,
    string? ClientId = null);

public sealed record ChatGptTokenExchangeResult(
    bool Succeeded,
    string? AccessToken = null,
    string? RefreshToken = null,
    string? IdToken = null,
    DateTimeOffset? ExpiresAt = null,
    ChatGptTokenRefreshErrorKind ErrorKind = ChatGptTokenRefreshErrorKind.None,
    string? ErrorCode = null);

public enum ChatGptTokenRefreshErrorKind
{
    None,
    Terminal,
    RateLimited,
    Transient,
}

public sealed class ChatGptOAuthClient : IDisposable
{
    internal static readonly Uri AuthorizeEndpoint = new("https://auth.openai.com/api/accounts/authorize");
    internal static readonly Uri TokenEndpoint = new("https://auth.openai.com/oauth/token");
    internal static readonly Uri RevokeEndpoint = new("https://auth.openai.com/oauth/revoke");
    internal const string ExpectedIssuer = "https://auth.openai.com";
    internal const string ApiResource = "https://api.openai.com/v1";
    internal const string RequestedScope =
        "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    internal const string DynamicClientId = "dynamic_agent_client";
    internal const string AgentNameHint = "EnviousWispr";

    private static readonly TimeSpan[] RevokeRetryDelays =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)];

    private static readonly HashSet<string> TerminalRefreshErrors = new(StringComparer.OrdinalIgnoreCase)
    {
        "invalid_grant",
        "invalid_refresh_token",
        "token_expired",
        "refresh_token_expired",
        "refresh_token_invalidated",
        "refresh_token_reused",
        "invalid_client",
    };

    private readonly HttpClient _httpClient;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private bool _disposed;

    public ChatGptOAuthClient(
        HttpMessageHandler? messageHandler = null,
        TimeSpan? requestTimeout = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _httpClient = SharedHttpClients.CreateClient(
            messageHandler,
            HttpClientProfile.Default,
            Timeout.InfiniteTimeSpan);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_requestTimeout, TimeSpan.Zero);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    public static string CreateCodeVerifier() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string CreateCodeChallenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    public static string CreateRandomToken() =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static ChatGptPendingSignInRequest CreateSignInRequest(
        ChatGptReturningAccount? returningAccount = null)
    {
        var verifier = CreateCodeVerifier();
        return new ChatGptPendingSignInRequest(
            CodeVerifier: verifier,
            CodeChallenge: CreateCodeChallenge(verifier),
            State: CreateRandomToken(),
            Nonce: CreateRandomToken(),
            ExpectedClientId: returningAccount?.ClientId);
    }

    public static Uri BuildAuthorizeUri(
        ChatGptPendingSignInRequest pendingRequest,
        Uri redirectUri,
        ChatGptReturningAccount? returningAccount = null,
        string? hostId = null,
        bool forceConsent = false)
    {
        ArgumentNullException.ThrowIfNull(pendingRequest);
        ArgumentNullException.ThrowIfNull(redirectUri);

        var queryItems = new List<(string Key, string Value)>
        {
            ("response_type", "code"),
            ("redirect_uri", redirectUri.AbsoluteUri),
            ("scope", RequestedScope),
            ("resource", ApiResource),
            ("code_challenge", pendingRequest.CodeChallenge),
            ("code_challenge_method", "S256"),
            ("state", pendingRequest.State),
            ("nonce", pendingRequest.Nonce),
        };

        if (returningAccount is not null)
        {
            queryItems.Add(("client_id", returningAccount.ClientId));
            if (!string.IsNullOrWhiteSpace(returningAccount.Email))
            {
                queryItems.Add(("login_hint", returningAccount.Email.Trim()));
            }
        }
        else
        {
            queryItems.Add(("client_id", DynamicClientId));
            queryItems.Add(("agent_name_hint", AgentNameHint));
            if (!string.IsNullOrWhiteSpace(hostId))
            {
                queryItems.Add(("host_id", hostId.Trim()));
            }
        }

        if (forceConsent)
        {
            queryItems.Add(("prompt", "consent"));
        }

        var builder = new UriBuilder(AuthorizeEndpoint)
        {
            Query = BuildEncodedForm(queryItems),
        };
        return builder.Uri;
    }

    public static ChatGptCallbackEvaluation EvaluateCallback(
        Uri callbackUri,
        ChatGptPendingSignInRequest pendingRequest)
    {
        ArgumentNullException.ThrowIfNull(callbackUri);
        ArgumentNullException.ThrowIfNull(pendingRequest);

        if (!string.Equals(callbackUri.AbsolutePath, "/auth/callback", StringComparison.Ordinal))
        {
            return new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.Ignore);
        }

        var query = ParseQueryString(callbackUri.Query);
        if (!query.TryGetValue("state", out var state) ||
            !string.Equals(state, pendingRequest.State, StringComparison.Ordinal))
        {
            return new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.Ignore);
        }

        if (query.TryGetValue("error", out var error) && !string.IsNullOrWhiteSpace(error))
        {
            return string.Equals(error, "access_denied", StringComparison.OrdinalIgnoreCase)
                ? new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.DeniedByUser)
                : new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.InvalidCallback);
        }

        if (!query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
        {
            return new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.InvalidCallback);
        }

        string? trimmedClientId = null;
        if (query.TryGetValue("client_id", out var clientId) && !string.IsNullOrWhiteSpace(clientId))
        {
            trimmedClientId = clientId.Trim();
            if (!string.IsNullOrWhiteSpace(pendingRequest.ExpectedClientId) &&
                !string.Equals(trimmedClientId, pendingRequest.ExpectedClientId, StringComparison.Ordinal))
            {
                return new ChatGptCallbackEvaluation(
                    ChatGptCallbackEvaluationKind.ClientIdMismatch,
                    ClientId: trimmedClientId);
            }
        }
        else if (!string.IsNullOrWhiteSpace(pendingRequest.ExpectedClientId))
        {
            trimmedClientId = pendingRequest.ExpectedClientId;
        }
        else
        {
            return new ChatGptCallbackEvaluation(ChatGptCallbackEvaluationKind.InvalidCallback);
        }

        return new ChatGptCallbackEvaluation(
            ChatGptCallbackEvaluationKind.Authorized,
            AuthorizationCode: code,
            ClientId: trimmedClientId);
    }

    public Task<ChatGptTokenExchangeResult> ExchangeCodeAsync(
        string code,
        string redirectUri,
        string clientId,
        string codeVerifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);

        return SendTokenRequestAsync(
            [
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", redirectUri),
                ("client_id", clientId),
                ("code_verifier", codeVerifier),
            ],
            requireIdToken: true,
            cancellationToken);
    }

    public Task<ChatGptTokenExchangeResult> RefreshTokenAsync(
        string refreshToken,
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        return SendTokenRequestAsync(
            [
                ("grant_type", "refresh_token"),
                ("refresh_token", refreshToken),
                ("client_id", clientId),
                ("resource", ApiResource),
            ],
            requireIdToken: false,
            cancellationToken);
    }

    public async Task<ChatGptRevocationResult> RevokeAsync(
        string? token,
        string? clientId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(clientId))
        {
            return ChatGptRevocationResult.NotNeeded;
        }

        for (var attempt = 0; attempt <= RevokeRetryDelays.Length; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_requestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint)
                {
                    Content = CreateFormContent(
                    [
                        ("token", token),
                        ("client_id", clientId),
                    ]),
                };
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return ChatGptRevocationResult.Confirmed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is
                OperationCanceledException or
                HttpRequestException or
                IOException)
            {
            }

            if (attempt < RevokeRetryDelays.Length)
            {
                await _delay(RevokeRetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
        }

        return ChatGptRevocationResult.Unconfirmed;
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        var base64 = Convert.ToBase64String(data);
        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static byte[] Base64UrlDecode(string input)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        var normalized = input.Replace('-', '+').Replace('_', '/');
        var remainder = normalized.Length % 4;
        if (remainder == 1)
        {
            throw new FormatException("Invalid Base64Url string length.");
        }

        if (remainder > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - remainder), '=');
        }

        return Convert.FromBase64String(normalized);
    }

    public static string PercentEncode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (IsUnreserved(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%');
                builder.Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static bool IsUnreserved(byte value) =>
        (value >= 'A' && value <= 'Z') ||
        (value >= 'a' && value <= 'z') ||
        (value >= '0' && value <= '9') ||
        value is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~';

    private async Task<ChatGptTokenExchangeResult> SendTokenRequestAsync(
        IReadOnlyList<(string Key, string Value)> formPairs,
        bool requireIdToken,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = CreateFormContent(formPairs),
            };
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorCode = ExtractErrorCode(body);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return new ChatGptTokenExchangeResult(
                        Succeeded: false,
                        ErrorKind: ChatGptTokenRefreshErrorKind.RateLimited,
                        ErrorCode: errorCode);
                }

                if ((int)response.StatusCode >= 400 && (int)response.StatusCode < 500 &&
                    (errorCode is not null && TerminalRefreshErrors.Contains(errorCode)))
                {
                    return new ChatGptTokenExchangeResult(
                        Succeeded: false,
                        ErrorKind: ChatGptTokenRefreshErrorKind.Terminal,
                        ErrorCode: errorCode);
                }

                return new ChatGptTokenExchangeResult(
                    Succeeded: false,
                    ErrorKind: ChatGptTokenRefreshErrorKind.Transient,
                    ErrorCode: errorCode);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ChatGptTokenExchangeResult(
                    Succeeded: false,
                    ErrorKind: ChatGptTokenRefreshErrorKind.Transient);
            }

            var accessToken = TryGetTrimmedString(root, "access_token");
            var refreshToken = TryGetTrimmedString(root, "refresh_token");
            var idToken = TryGetTrimmedString(root, "id_token");
            if (string.IsNullOrEmpty(accessToken) || (requireIdToken && string.IsNullOrEmpty(idToken)))
            {
                return new ChatGptTokenExchangeResult(
                    Succeeded: false,
                    ErrorKind: ChatGptTokenRefreshErrorKind.Transient);
            }

            DateTimeOffset? expiresAt = null;
            if (root.TryGetProperty("expires_in", out var expiresInElement) &&
                expiresInElement.ValueKind == JsonValueKind.Number &&
                expiresInElement.TryGetDouble(out var expiresInSeconds) &&
                double.IsFinite(expiresInSeconds) &&
                expiresInSeconds > 0)
            {
                expiresAt = _timeProvider.GetUtcNow().AddSeconds(expiresInSeconds);
            }

            return new ChatGptTokenExchangeResult(
                Succeeded: true,
                AccessToken: accessToken,
                RefreshToken: refreshToken,
                IdToken: idToken,
                ExpiresAt: expiresAt);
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
            return new ChatGptTokenExchangeResult(
                Succeeded: false,
                ErrorKind: ChatGptTokenRefreshErrorKind.Transient);
        }
    }

    internal static string? ExtractErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("error", out var errorElement))
            {
                if (errorElement.ValueKind == JsonValueKind.String)
                {
                    return TryTrim(errorElement.GetString());
                }

                if (errorElement.ValueKind == JsonValueKind.Object)
                {
                    var nestedCode = TryGetTrimmedString(errorElement, "code") ??
                        TryGetTrimmedString(errorElement, "type");
                    if (nestedCode is not null)
                    {
                        return nestedCode;
                    }
                }
            }

            if (root.TryGetProperty("detail", out var detailElement))
            {
                if (detailElement.ValueKind == JsonValueKind.Object)
                {
                    return TryGetTrimmedString(detailElement, "code");
                }
            }

            return TryGetTrimmedString(root, "code");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static StringContent CreateFormContent(IReadOnlyList<(string Key, string Value)> pairs) =>
        new(BuildEncodedForm(pairs), Encoding.ASCII, "application/x-www-form-urlencoded");

    private static string BuildEncodedForm(IReadOnlyList<(string Key, string Value)> pairs) =>
        string.Join(
            '&',
            pairs.Select(pair => $"{PercentEncode(pair.Key)}={PercentEncode(pair.Value)}"));

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equalsIndex = part.IndexOf('=');
            if (equalsIndex < 0)
            {
                result[DecodeQueryComponent(part)] = string.Empty;
                continue;
            }

            var key = DecodeQueryComponent(part[..equalsIndex]);
            var value = DecodeQueryComponent(part[(equalsIndex + 1)..]);
            result[key] = value;
        }

        return result;
    }

    private static string DecodeQueryComponent(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string? TryGetTrimmedString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? TryTrim(prop.GetString())
            : null;

    private static string? TryTrim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }
}
