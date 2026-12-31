using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>
/// Why a request to Notion gave no result. It holds our own words only, so nothing that Notion wrote, and no token,
/// id or address, leaves with it.
/// </summary>
internal sealed class NotionFailure(NotionFailureKind kind, NoteSendReason reason)
    : Exception($"Notion request failed: {kind}, {reason}.")
{
    public NotionFailureKind Kind { get; } = kind;

    public NoteSendReason Reason { get; } = reason;

    /// <summary>Nothing was changed.</summary>
    public static NotionFailure Refused(NoteSendReason reason) => new(NotionFailureKind.Refused, reason);

    /// <summary>The page is in the trash or gone. Nothing was changed.</summary>
    public static NotionFailure Missing() => new(NotionFailureKind.Missing, NoteSendReason.NoteMissing);

    /// <summary>The request may have worked. The reason says what was in the way.</summary>
    public static NotionFailure NoAnswer(NoteSendReason reason) => new(NotionFailureKind.NoAnswer, reason);

    /// <summary>For a request that got no reply. Only some errors prove that it never reached Notion.</summary>
    public static NotionFailure NoReply(Exception exception) =>
        exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
        }
            ? Refused(NoteSendReason.TimedOut)
            : NoAnswer(NoteSendReason.TimedOut);
}

internal enum NotionFailureKind
{
    Refused,
    Missing,
    NoAnswer,
}

/// <summary>An access token and the sign-in it belongs to, so work begun in one workspace is never finished in another.</summary>
internal sealed class NotionToken(string access, Guid grant, string workspaceId)
{
    public string Access { get; } = access;

    public Guid Grant { get; } = grant;

    public string WorkspaceId { get; } = workspaceId;
}

/// <summary>What may be shown about the sign-in. Never a token.</summary>
/// <param name="Readable">False: the saved sign-in cannot be read now. This never means signed out.</param>
internal sealed record NotionStatus(
    bool Readable, bool SignedIn, string WorkspaceId = "", string WorkspaceName = "", DateTimeOffset SignedInAt = default);

/// <summary>
/// The one holder of the Notion sign-in: the browser sign-in, the tokens and sign-out. Notion gives a new refresh
/// token each time, so one refresh runs at a time and the new token is saved before anyone uses the sign-in.
/// </summary>
/// <remarks>
/// Kept between runs: our registration, the refresh token, when the person signed in and to which workspace. The
/// access token is held in memory only. Sign-out and erasure move <c>_epoch</c> first, so a sign-in waiting for the
/// browser or a refresh under way saves nothing afterwards.
/// </remarks>
internal sealed class NotionSession(INoteSecretStore secrets, HttpClient http, TimeProvider time, Uri? uatOrigin = null)
{
    /// <summary>Notion ends a sign-in at most this long after the person allowed it.</summary>
    public static readonly TimeSpan SignInLength = TimeSpan.FromDays(180);

    private const string CallbackPath = "/callback";
    private static readonly Uri RealOrigin = new("https://mcp.notion.com");
    private static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BrowserLimit = TimeSpan.FromMinutes(10);

    // A request never starts with a token that ends on the way.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Saved
    {
        public string? ClientId { get; init; }
        public string? RefreshToken { get; init; }
        public DateTimeOffset SignedInAt { get; init; }
        public string WorkspaceId { get; init; } = string.Empty;
        public string WorkspaceName { get; init; } = string.Empty;
    }

    private sealed record Reply(HttpStatusCode Status, JsonObject? Body);

    // Where Notion is: the real address, or a Debug build's fake one (NotionUatOrigin).
    private readonly string _issuer = (uatOrigin ?? RealOrigin).GetLeftPart(UriPartial.Authority);

    public Uri Resource => new(_issuer + "/mcp");

    private Uri TokenAddress => new(_issuer + "/token");

    // All of these are guarded by _sync.
    private readonly object _sync = new();
    private Saved? _saved;
    // What the store refused to take. It is saved before anything else happens.
    private bool _unsaved;
    private int _epoch;
    private Guid _grant = Guid.NewGuid();
    private string? _access;
    private DateTimeOffset _expires;
    private Task<NotionToken>? _refreshing;
    private CancellationTokenSource? _signingIn;
    private string? _newClientId;
    private string? _unknownClientId;

    public NotionStatus Status()
    {
        lock (_sync)
        {
            return Load() is not { } saved ? new(Readable: false, SignedIn: false)
                : saved.RefreshToken is null ? new(Readable: true, SignedIn: false)
                : new(true, true, saved.WorkspaceId, saved.WorkspaceName, saved.SignedInAt);
        }
    }

    public async Task<NotionSignInOutcome> SignInAsync(
        Func<Uri, Task> openBrowser, Action? answered, CancellationToken cancellationToken)
    {
        using var given = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int epoch;
        string? clientId;
        lock (_sync)
        {
            // One sign-in at a time: an older one still waiting is given up.
            _signingIn?.Cancel();
            _signingIn = given;
            epoch = _epoch;
            var held = Load()?.ClientId;
            clientId = _newClientId ?? (held != _unknownClientId ? held : null);
        }

        try
        {
            var state = Pkce.CreateRandomToken();
            var verifier = Pkce.CreateCodeVerifier();
            await using var listener = new LoopbackSignInListener(uri => IsAnswer(uri, state), CallbackPath);
            var redirect = listener.RedirectUri.AbsoluteUri;
            if (clientId is null)
            {
                if (await RegisterAsync(redirect, given.Token).ConfigureAwait(false) is not { } made)
                {
                    return NotionSignInOutcome.NotFinished;
                }

                clientId = made;
                lock (_sync)
                {
                    _newClientId = made;
                }
            }

            var page = new Uri(_issuer + "/authorize?" + Form(
                ("response_type", "code"),
                ("client_id", clientId),
                ("redirect_uri", redirect),
                ("code_challenge", Pkce.CreateCodeChallenge(verifier)),
                ("code_challenge_method", "S256"),
                ("state", state),
                ("resource", Resource.AbsoluteUri)));
            using var limit = new CancellationTokenSource(BrowserLimit, time);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(given.Token, limit.Token);
#if DEBUG
            if (uatOrigin is not null)
            {
                // No browser window for a fake Notion: this request is the visit, and the fake calls us back.
                openBrowser = async address =>
                {
                    using var _ = await http.GetAsync(address, waiting.Token).ConfigureAwait(false);
                };
            }
#endif
            await NoteResults.Observed(openBrowser(page)).WaitAsync(waiting.Token).ConfigureAwait(false);
            var answer = Query(await listener.WaitForCallbackAsync(waiting.Token).ConfigureAwait(false));
            if (answer.Any(item => item.Name == "error"))
            {
                return NotionSignInOutcome.Denied;
            }

            var codes = answer.Where(item => item.Name == "code").ToList();
            if (codes is not [{ Value.Length: > 0 } code])
            {
                return NotionSignInOutcome.NotFinished;
            }

            answered?.Invoke();
            return await ExchangeAsync(epoch, clientId, code.Value, redirect, verifier, given.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            // Given up, too long, no network, no local port or no browser. Its words are not passed on: an address
            // in them carries one-time sign-in values.
            return NotionSignInOutcome.NotFinished;
        }
        finally
        {
            lock (_sync)
            {
                if (_signingIn == given)
                {
                    _signingIn = null;
                }
            }
        }
    }

    /// <summary>
    /// Signs out on this PC, then asks Notion to end the sign-in too. False: it is not confirmed, so the person can
    /// remove the connection in Notion.
    /// </summary>
    public async Task<bool> SignOutAsync()
    {
        string? token;
        string? clientId;
        bool removed;
        bool wasRead;
        lock (_sync)
        {
            var held = Load();
            wasRead = held is not null;
            token = held?.RefreshToken;
            clientId = held?.ClientId;
            End();
            // Our registration stays for the next sign-in.
            _saved = new Saved { ClientId = clientId };
            removed = Save();
        }

        if (token is null || clientId is null)
        {
            // A sign-in that could not be read may still be open at Notion.
            return removed && wasRead;
        }

        // Not given up with the caller: the token is gone here, so nobody can ask Notion again.
        var reply = await TryPostAsync(
            TokenAddress,
            Fields(("token", token), ("token_type_hint", "refresh_token"), ("client_id", clientId)),
            CancellationToken.None).ConfigureAwait(false);
        return removed && reply?.Status == HttpStatusCode.OK;
    }

    /// <summary>"Delete all data": everything goes, with or without a network, and nothing running can save again.</summary>
    public void Erase()
    {
        lock (_sync)
        {
            End();
            _saved = new Saved();
            _unsaved = false;
            _newClientId = null;
            _unknownClientId = null;
            _ = secrets.Delete();
        }
    }

    /// <summary>A token with time left. <paramref name="rejected"/>: Notion said no to this one, so give another.</summary>
    public async Task<NotionToken> TokenAsync(NotionToken? rejected, CancellationToken cancellationToken)
    {
        Task<NotionToken> refreshing;
        lock (_sync)
        {
            var saved = Load() ?? throw NotionFailure.Refused(NoteSendReason.SignInUnreadable);
            if (saved.RefreshToken is null || saved.ClientId is null)
            {
                throw NotionFailure.Refused(NoteSendReason.SignedOut);
            }

            // The person signed in again meanwhile, perhaps to another workspace.
            if (rejected is not null && rejected.Grant != _grant)
            {
                throw NotionFailure.Refused(NoteSendReason.TimedOut);
            }

            if (_access is { } access && access != rejected?.Access && _expires - time.GetUtcNow() > ExpiryMargin)
            {
                return new(access, _grant, saved.WorkspaceId);
            }

            var epoch = _epoch;
            // Not a child of the caller: one that gives up must not stop a refresh that Notion may have answered.
            refreshing = _refreshing ??= NoteResults.Observed(Task.Run(() => RefreshAsync(epoch, saved)));
        }

        try
        {
            return await refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw NotionFailure.Refused(NoteSendReason.TimedOut);
        }
    }

    private async Task<NotionToken> RefreshAsync(int epoch, Saved grant)
    {
        try
        {
            // A request disposes its content, so each send gets its own.
            Task<Reply?> Ask() => TryPostAsync(
                TokenAddress,
                Fields(
                    ("grant_type", "refresh_token"),
                    ("refresh_token", grant.RefreshToken!),
                    ("client_id", grant.ClientId!)),
                CancellationToken.None);
            // Notion takes the same token one more time, so a lost reply does not end the sign-in.
            var reply = await Ask().ConfigureAwait(false);
            if (reply is null or { Status: HttpStatusCode.OK, Body: null })
            {
                reply = await Ask().ConfigureAwait(false);
            }

            lock (_sync)
            {
                // The person may have signed out, or in again, while Notion answered.
                if (epoch != _epoch)
                {
                    throw NotionFailure.Refused(NoteSendReason.SignedOut);
                }

                if (reply is { Status: HttpStatusCode.OK, Body: { } body } && Text(body, "access_token") is { } access)
                {
                    _saved = new Saved
                    {
                        ClientId = grant.ClientId,
                        RefreshToken = Text(body, "refresh_token") ?? grant.RefreshToken,
                        SignedInAt = grant.SignedInAt,
                        WorkspaceId = grant.WorkspaceId,
                        WorkspaceName = grant.WorkspaceName,
                    };
                    var saved = Save();
                    _access = access;
                    _expires = time.GetUtcNow() + Lifetime(body);
                    return saved ? new NotionToken(access, _grant, grant.WorkspaceId) : throw NotionFailure.Refused(NoteSendReason.SignInUnreadable);
                }

                if (reply is { Status: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized })
                {
                    // Only this ends the sign-in. Any other refusal keeps the token: it may be our fault.
                    if (reply.Body is { } refusal && Text(refusal, "error") == "invalid_grant")
                    {
                        _saved = new Saved { ClientId = grant.ClientId };
                        _access = null;
                        _ = Save();
                    }

                    throw NotionFailure.Refused(NoteSendReason.SignedOut);
                }

                throw NotionFailure.Refused(NoteSendReason.TimedOut);
            }
        }
        finally
        {
            lock (_sync)
            {
                if (epoch == _epoch)
                {
                    _refreshing = null;
                }
            }
        }
    }

    private async Task<string?> RegisterAsync(string redirect, CancellationToken cancellationToken)
    {
        var registration = new JsonObject
        {
            ["client_name"] = "EnviousWispr",
            ["redirect_uris"] = new JsonArray(redirect),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none",
        };
        var reply = await TryPostAsync(
            new Uri(_issuer + "/register"),
            new StringContent(registration.ToJsonString(), Encoding.UTF8, "application/json"),
            cancellationToken).ConfigureAwait(false);
        return reply is { Body: { } body } && (int)reply.Status is >= 200 and < 300 ? Text(body, "client_id") : null;
    }

    // A code works one time, so a lost reply is not asked for again.
    private async Task<NotionSignInOutcome> ExchangeAsync(
        int epoch, string clientId, string code, string redirect, string verifier, CancellationToken cancellationToken)
    {
        var reply = await TryPostAsync(
            TokenAddress,
            Fields(
                ("grant_type", "authorization_code"),
                ("code", code),
                ("redirect_uri", redirect),
                ("client_id", clientId),
                ("code_verifier", verifier),
                ("resource", Resource.AbsoluteUri)),
            cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            // Signed out, erased or given up meanwhile: nothing is saved.
            if (epoch != _epoch || cancellationToken.IsCancellationRequested)
            {
                return NotionSignInOutcome.NotFinished;
            }

            if (reply is { Body: { } refusal } && Text(refusal, "error") == "invalid_client" && _unknownClientId is null)
            {
                // Notion no longer has our registration: the next sign-in makes one, this once.
                _unknownClientId = clientId;
                _newClientId = null;
            }

            // Notion answers so when the workspace's admin does not allow the app.
            if (reply is { Status: HttpStatusCode.Forbidden })
            {
                return NotionSignInOutcome.NotAllowed;
            }

            if (reply is not { Status: HttpStatusCode.OK, Body: { } body } ||
                Text(body, "access_token") is not { } access || Text(body, "refresh_token") is not { } refresh)
            {
                return NotionSignInOutcome.NotFinished;
            }

            var before = _saved;
            _saved = new Saved
            {
                ClientId = clientId,
                RefreshToken = refresh,
                SignedInAt = time.GetUtcNow(),
                WorkspaceId = Text(body, "workspace_id") ?? string.Empty,
                WorkspaceName = Text(body, "workspace_name") ?? string.Empty,
            };
            if (!Save())
            {
                // A sign-in that cannot be kept changes nothing.
                _saved = before;
                _unsaved = false;
                return NotionSignInOutcome.StoreFailed;
            }

            _epoch++;
            _refreshing = null;
            _grant = Guid.NewGuid();
            _access = access;
            _expires = time.GetUtcNow() + Lifetime(body);
            _newClientId = null;
            _unknownClientId = null;
            return NotionSignInOutcome.Done;
        }
    }

    // Held by the caller: the sign-in of this moment is over, whatever is still on its way for it.
    private void End()
    {
        _epoch++;
        _signingIn?.Cancel();
        _signingIn = null;
        _refreshing = null;
        _grant = Guid.NewGuid();
        _access = null;
    }

    // Held by the caller. Null: it cannot be read now.
    private Saved? Load()
    {
        // A new token that is not saved yet is not used: after a restart it would be gone.
        if (_unsaved && !Save() && _saved!.RefreshToken is not null)
        {
            return null;
        }

        if (_saved is not null)
        {
            return _saved;
        }

        var read = secrets.Read();
        if (read.Status == ApiKeyReadStatus.Missing)
        {
            return _saved = new Saved();
        }

        if (read.Status != ApiKeyReadStatus.Found)
        {
            return null;
        }

        try
        {
            return _saved = JsonSerializer.Deserialize<Saved>(read.Value!, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Held by the caller. What the store refuses to take waits in memory and is tried again.
    private bool Save()
    {
        var saved = _saved!.ClientId is null && _saved.RefreshToken is null
            ? secrets.Delete()
            : secrets.Write(JsonSerializer.Serialize(_saved, Json));
        _unsaved = !saved;
        return saved;
    }

    private async Task<Reply?> TryPostAsync(Uri address, HttpContent content, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(RequestLimit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = content };
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, both.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(both.Token).ConfigureAwait(false);
            JsonObject? body = null;
            try
            {
                body = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
            }

            return new(response.StatusCode, body);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private static FormUrlEncodedContent Fields(params (string Name, string Value)[] fields) =>
        new(fields.Select(field => KeyValuePair.Create(field.Name, field.Value)));

    private static string Form(params (string Name, string Value)[] fields) =>
        string.Join('&', fields.Select(field => $"{field.Name}={Uri.EscapeDataString(field.Value)}"));

    private static string? Text(JsonObject body, string name) =>
        body[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    // An hour when Notion does not say.
    private static TimeSpan Lifetime(JsonObject body) =>
        body["expires_in"] is JsonValue value && value.TryGetValue<double>(out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromHours(1);

    private static List<(string Name, string Value)> Query(Uri address) =>
        address.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Select(part => (Uri.UnescapeDataString(part[0]), part.Length > 1 ? Uri.UnescapeDataString(part[1]) : string.Empty))
            .ToList();

    // Notion's answer to this sign-in. Any program on this PC can call the local address.
    private bool IsAnswer(Uri address, string state)
    {
        var query = Query(address);
        return address.AbsolutePath == CallbackPath &&
            query.Where(item => item.Name == "state").Select(item => item.Value).SequenceEqual([state]) &&
            query.Where(item => item.Name == "iss").All(item => item.Value == _issuer);
    }
}
