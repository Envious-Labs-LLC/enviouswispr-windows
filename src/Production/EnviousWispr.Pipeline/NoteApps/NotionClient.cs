using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Pipeline.NoteApps;

/// <summary>Talks to Notion's hosted MCP server: JSON-RPC over HTTP, one reply per request. Ref: #842.</summary>
/// <remarks>
/// Every failure is a <see cref="NotionFailure"/>. The caller's token carries the one time limit of a whole
/// operation, so several requests cannot add up.
/// </remarks>
internal sealed class NotionClient(HttpClient http, NotionSession session, string appVersion, TimeProvider time)
{
    private const string ProtocolVersion = "2025-06-18";
    private const int MostToolPages = 20;
    private static readonly Uri Endpoint = new(NotionSession.Resource);
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    // What Notion's validation errors say of a note that is too long for it.
    private static readonly string[] TooLongWords = ["too large", "too long", "maximum size", "size limit"];

    private sealed record Connection(string? SessionId, Guid Grant, HashSet<string> Tools);

    private sealed class TokenRejected : Exception;

    private sealed class SessionEnded : Exception;

    // Both are guarded by _sync.
    private readonly object _sync = new();
    private Connection? _connection;
    // Notion told us to wait until then. Nothing is sent before it.
    private DateTimeOffset _retryAfter;
    private int _lastId;

    /// <summary>Connects without calling a tool, so that a write is begun only once one can be sent.</summary>
    /// <param name="workspaceId">The workspace the work is bound to; null for whichever is signed in.</param>
    public Task ConnectAsync(string? workspaceId, CancellationToken limit) =>
        WithTokenAsync(workspaceId, async token => await ConnectionAsync(token, limit).ConfigureAwait(false), limit);

    /// <summary>
    /// Calls one tool and gives its result. A rejected token and an ended session are renewed once: in both cases
    /// Notion did not run the tool.
    /// </summary>
    public Task<JsonElement> CallAsync(string tool, JsonObject arguments, string? workspaceId, CancellationToken limit) =>
        WithTokenAsync(
            workspaceId,
            async token =>
            {
                var connection = await ConnectionAsync(token, limit).ConfigureAwait(false);
                if (!connection.Tools.Contains(tool))
                {
                    // The next try reads the list again: the tool may be back.
                    Forget();
                    throw NotionFailure.Refused(NoteSendReason.WriteFailed);
                }

                var (result, _) = await AskAsync(
                    "tools/call",
                    new JsonObject { ["name"] = tool, ["arguments"] = arguments.DeepClone() },
                    token,
                    connection.SessionId,
                    limit).ConfigureAwait(false);
                return ValueOf(result);
            },
            limit);

    private async Task<T> WithTokenAsync<T>(string? workspaceId, Func<NotionToken, Task<T>> work, CancellationToken limit)
    {
        lock (_sync)
        {
            if (_retryAfter > time.GetUtcNow())
            {
                throw NotionFailure.Refused(NoteSendReason.TimedOut);
            }
        }

        var token = await TokenAsync(null, workspaceId, limit).ConfigureAwait(false);
        var hasNewToken = false;
        var hasNewSession = false;
        while (true)
        {
            try
            {
                return await work(token).ConfigureAwait(false);
            }
            catch (TokenRejected)
            {
                if (hasNewToken)
                {
                    throw NotionFailure.Refused(NoteSendReason.SignedOut);
                }

                hasNewToken = true;
                token = await TokenAsync(token, workspaceId, limit).ConfigureAwait(false);
            }
            catch (SessionEnded)
            {
                Forget();
                if (hasNewSession)
                {
                    throw NotionFailure.Refused(NoteSendReason.TimedOut);
                }

                hasNewSession = true;
            }
        }
    }

    // Every token that a request leaves with is for the workspace the work is bound to.
    private async Task<NotionToken> TokenAsync(NotionToken? rejected, string? workspaceId, CancellationToken limit)
    {
        var token = await session.TokenAsync(rejected, limit).ConfigureAwait(false);
        return workspaceId is null || string.Equals(token.WorkspaceId, workspaceId, StringComparison.Ordinal)
            ? token
            : throw NotionFailure.Refused(NoteSendReason.OtherWorkspace);
    }

    private void Forget()
    {
        lock (_sync)
        {
            _connection = null;
        }
    }

    private async Task<Connection> ConnectionAsync(NotionToken token, CancellationToken limit)
    {
        lock (_sync)
        {
            if (_connection is { } open && open.Grant == token.Grant)
            {
                return open;
            }
        }

        try
        {
            var (_, sessionId) = await AskAsync(
                "initialize",
                new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "EnviousWispr", ["version"] = appVersion },
                },
                token,
                sessionId: null,
                limit).ConfigureAwait(false);
            _ = await SendAsync(
                new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" },
                token,
                sessionId,
                limit).ConfigureAwait(false);

            var tools = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (var page = 0; page < MostToolPages; page++)
            {
                var (result, _) = await AskAsync(
                    "tools/list",
                    cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor },
                    token,
                    sessionId,
                    limit).ConfigureAwait(false);
                if (Member(result, "tools") is { ValueKind: JsonValueKind.Array } listed)
                {
                    tools.UnionWith(listed.EnumerateArray().Select(tool => Word(tool, "name")).OfType<string>());
                }

                cursor = Word(result, "nextCursor");
                if (cursor is null)
                {
                    break;
                }
            }

            var made = new Connection(sessionId, token.Grant, tools);
            lock (_sync)
            {
                _connection = made;
            }

            return made;
        }
        catch (NotionFailure failure) when (failure.Kind == NotionFailureKind.NoAnswer)
        {
            // No tool was called yet, so nothing can have changed.
            throw NotionFailure.Refused(failure.Reason);
        }
    }

    private async Task<(JsonElement Result, string? SessionId)> AskAsync(
        string method, JsonObject parameters, NotionToken token, string? sessionId, CancellationToken limit)
    {
        var id = Interlocked.Increment(ref _lastId);
        var (body, isEventStream, newSession) = await SendAsync(
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters },
            token,
            sessionId,
            limit).ConfigureAwait(false);
        foreach (var message in Messages(body, isEventStream))
        {
            if (Member(message, "id") is not { ValueKind: JsonValueKind.Number } theirs ||
                !theirs.TryGetInt32(out var number) || number != id)
            {
                continue;
            }

            if (Member(message, "error") is { ValueKind: JsonValueKind.Object } error)
            {
                // The first three mean that Notion did not know what we asked for.
                throw Member(error, "code") is { ValueKind: JsonValueKind.Number } code &&
                    code.TryGetInt32(out var value) && value is -32600 or -32601 or -32602
                        ? NotionFailure.Refused(NoteSendReason.WriteFailed)
                        : NotionFailure.NoAnswer(NoteSendReason.TimedOut);
            }

            return Member(message, "result") is { } result
                ? (result, newSession)
                : throw NotionFailure.NoAnswer(NoteSendReason.WriteFailed);
        }

        throw NotionFailure.NoAnswer(NoteSendReason.TimedOut);
    }

    private async Task<(string Body, bool IsEventStream, string? SessionId)> SendAsync(
        JsonObject message, NotionToken token, string? sessionId, CancellationToken limit)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Access);
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        if (sessionId is not null)
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
        }

        // Nothing has left yet, so nothing can have changed.
        if (limit.IsCancellationRequested)
        {
            throw NotionFailure.Refused(NoteSendReason.TimedOut);
        }

        try
        {
            using var response = await http.SendAsync(request, limit).ConfigureAwait(false);
            Check(response, sessionId);
            var body = await response.Content.ReadAsStringAsync(limit).ConfigureAwait(false);
            var isEventStream = string.Equals(
                response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            var id = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : null;
            return (body, isEventStream, id);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            throw NotionFailure.NoReply(exception);
        }
    }

    private void Check(HttpResponseMessage response, string? sessionId)
    {
        var status = (int)response.StatusCode;
        if (status is >= 200 and < 300)
        {
            return;
        }

        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw new TokenRejected();
            case HttpStatusCode.Forbidden:
                throw NotionFailure.Refused(NoteSendReason.NotAllowed);
            case HttpStatusCode.NotFound when sessionId is not null:
                throw new SessionEnded();
            case HttpStatusCode.RequestEntityTooLarge:
                throw NotionFailure.Refused(NoteSendReason.TooLong);
            case HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests:
                Wait(response.Headers.RetryAfter?.Delta);
                throw NotionFailure.Refused(NoteSendReason.TimedOut);
            default:
                if (status < 500)
                {
                    throw NotionFailure.Refused(NoteSendReason.WriteFailed);
                }

                Wait(response.Headers.RetryAfter?.Delta);
                throw NotionFailure.NoAnswer(NoteSendReason.TimedOut);
        }
    }

    private void Wait(TimeSpan? asked)
    {
        if (asked is { } wait && wait > TimeSpan.Zero)
        {
            lock (_sync)
            {
                _retryAfter = time.GetUtcNow() + (wait < LongestWait ? wait : LongestWait);
            }
        }
    }

    // The JSON messages of a reply: the whole body, or the "data:" lines of each event.
    private static IEnumerable<JsonElement> Messages(string body, bool isEventStream)
    {
        var texts = !isEventStream
            ? [body]
            : body.ReplaceLineEndings("\n").Split("\n\n").Select(part => string.Join(
                '\n', part.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                    .Select(line => line[5..])));
        return texts.Select(Json).Where(message => message is not null).Select(message => message!.Value);
    }

    // A tool's own result: the same JSON is there two times, and a server may leave the structured one out.
    private JsonElement ValueOf(JsonElement result)
    {
        var text = Member(result, "content") is { ValueKind: JsonValueKind.Array } contents
            ? contents.EnumerateArray().Select(content => Word(content, "text")).OfType<string>().FirstOrDefault()
            : null;
        var structured = Member(result, "structuredContent") is { ValueKind: JsonValueKind.Object } held
            ? held
            : (JsonElement?)null;
        if (Member(result, "isError") is not { ValueKind: JsonValueKind.True })
        {
            return structured ?? Json(text ?? string.Empty) ?? throw NotionFailure.NoAnswer(NoteSendReason.WriteFailed);
        }

        var limited = new[] { structured, Json(text ?? string.Empty) }
            .Select(value => value is { } some ? Member(some, "error") : null)
            .FirstOrDefault(error => error is { } some && Word(some, "code") == "rate_limited");
        if (limited is { } rate)
        {
            Wait(Member(rate, "retry_after_seconds") is { ValueKind: JsonValueKind.Number } seconds
                ? TimeSpan.FromSeconds(Math.Min(seconds.GetDouble(), LongestWait.TotalSeconds))
                : null);
            throw NotionFailure.Refused(NoteSendReason.TimedOut);
        }

        throw ToolFailure(text ?? string.Empty);
    }

    // A tool's error: JSON with a code, and sometimes a second and more exact code.
    private static NotionFailure ToolFailure(string text)
    {
        string? code = null, exact = null, words = null;
        if (Json(text) is { } body)
        {
            code = Word(body, "code");
            words = Word(body, "message");
            exact = Member(body, "additional_data") is { } details ? Word(details, "tool_error_code") : null;
        }

        foreach (var each in new[] { exact, code }.OfType<string>())
        {
            switch (each)
            {
                case "object_in_trash" or "object_not_found":
                    return NotionFailure.Missing();
                case "unauthorized":
                    return NotionFailure.Refused(NoteSendReason.SignedOut);
                case "restricted_resource":
                    return NotionFailure.Refused(NoteSendReason.PlaceReadOnly);
                case "rate_limited" or "conflict_error":
                    return NotionFailure.Refused(NoteSendReason.TimedOut);
                case "internal_server_error" or "service_unavailable" or "gateway_timeout":
                    return NotionFailure.NoAnswer(NoteSendReason.TimedOut);
                case "validation_error":
                    return NotionFailure.Refused(
                        SaysTooLong(words ?? string.Empty) ? NoteSendReason.TooLong : NoteSendReason.WriteFailed);
                default:
                    if (SaysTooLong(each))
                    {
                        return NotionFailure.Refused(NoteSendReason.TooLong);
                    }

                    break;
            }
        }

        // A server that checks the arguments itself puts JSON-RPC's code into the text.
        return text.Contains("MCP error -32602", StringComparison.Ordinal)
            ? NotionFailure.Refused(NoteSendReason.WriteFailed)
            : NotionFailure.NoAnswer(NoteSendReason.Unsure);
    }

    private static bool SaysTooLong(string text)
    {
        var words = text.ToLower(CultureInfo.InvariantCulture).Replace('_', ' ');
        return TooLongWords
            .Any(phrase => words.Contains(phrase, StringComparison.Ordinal));
    }

    private static JsonElement? Json(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? Member(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var member) ? member : null;

    private static string? Word(JsonElement value, string name) =>
        Member(value, name) is { ValueKind: JsonValueKind.String } member ? member.GetString() : null;
}
