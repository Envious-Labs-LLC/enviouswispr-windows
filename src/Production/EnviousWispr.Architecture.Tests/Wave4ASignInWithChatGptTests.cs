using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;
using EnviousWispr.Storage.Credentials;

namespace EnviousWispr.Architecture.Tests;

public sealed class Wave4ASignInWithChatGptTests
{
    private static readonly string[] TestAudiences = ["client_1", "other_aud"];

    [Fact]
    public void FreshDefaultsStartOnChatGptPlanAndKeepFasterPolishInactive()
    {
        Assert.Equal(OpenAiAuthMode.ChatGptPlan, AppSettings.FreshInstall.Preferences.Polish.OpenAiAuthMode);
        Assert.Equal(OpenAiAuthMode.ChatGptPlan, PolishPreferences.Default.OpenAiAuthMode);
        Assert.True(AppSettings.CurrentSchemaVersion >= 35);
        Assert.True(PortableProfile.CurrentSchemaVersion >= 28);

        var prefs = PolishPreferences.Default with
        {
            Provider = PolishProvider.OpenAI,
            OpenAiFasterPolish = true,
            OpenAiAuthMode = OpenAiAuthMode.ChatGptPlan,
        };
        Assert.True(prefs.FasterPolishFor(PolishProvider.OpenAI));
        Assert.False(prefs.EffectiveFasterPolishFor(PolishProvider.OpenAI));
        Assert.True((prefs with { OpenAiAuthMode = OpenAiAuthMode.ApiKey }).EffectiveFasterPolishFor(PolishProvider.OpenAI));

        var invalid = AppSettings.Default with
        {
            Preferences = UserPreferences.Default with
            {
                Polish = PolishPreferences.Default with { OpenAiAuthMode = (OpenAiAuthMode)999 },
            },
        };
        Assert.NotNull(AppSettingsValidator.Validate(invalid, AppErrorStage.SettingsLoad));
    }

    [Fact]
    public async Task SchemaMigrationDefaultsLegacySettingsAndPortableProfilesToApiKeyAndPreservesExplicitMode()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var settingsV34Path = Path.Combine(directory, "settings-v34.json");
            var v34Settings = AppSettings.Default with
            {
                SchemaVersion = 34,
                LaunchCount = 4,
                HasCompletedOnboarding = true,
                Preferences = UserPreferences.Default with
                {
                    Polish = PolishPreferences.Default with
                    {
                        Provider = PolishProvider.OpenAI,
                        ModelId = "gpt-4o-mini",
                    },
                },
            };
            var v34Node = JsonNode.Parse(JsonSerializer.Serialize(v34Settings, JsonSettingsStore.SerializerOptions))!;
            v34Node["preferences"]!["polish"]!.AsObject().Remove("openAiAuthMode");
            await File.WriteAllTextAsync(settingsV34Path, v34Node.ToJsonString());

            var migratedSettings = await new JsonSettingsStore(settingsV34Path).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, migratedSettings.Status);
            Assert.Equal(AppSettings.CurrentSchemaVersion, migratedSettings.Settings.SchemaVersion);
            Assert.Equal(OpenAiAuthMode.ApiKey, migratedSettings.Settings.Preferences.Polish.OpenAiAuthMode);

            var explicitV34Path = Path.Combine(directory, "settings-v34-explicit.json");
            await File.WriteAllTextAsync(
                explicitV34Path,
                JsonSerializer.Serialize(v34Settings, JsonSettingsStore.SerializerOptions));
            var explicitMigrated = await new JsonSettingsStore(explicitV34Path).LoadAsync();
            Assert.Equal(SettingsLoadStatus.Migrated, explicitMigrated.Status);
            Assert.Equal(OpenAiAuthMode.ChatGptPlan, explicitMigrated.Settings.Preferences.Polish.OpenAiAuthMode);

            var missingStore = new JsonSettingsStore(Path.Combine(directory, "missing-settings.json"));
            var freshLoad = await missingStore.LoadAsync();
            Assert.Equal(SettingsLoadStatus.Missing, freshLoad.Status);
            Assert.Equal(OpenAiAuthMode.ChatGptPlan, freshLoad.Settings.Preferences.Polish.OpenAiAuthMode);

            var profileV27Path = Path.Combine(directory, "profile-v27.enviouswispr.json");
            var v27Profile = (AppSettings.Default with
            {
                Preferences = UserPreferences.Default with
                {
                    Polish = PolishPreferences.Default with
                    {
                        Provider = PolishProvider.OpenAI,
                        ModelId = "gpt-4o-mini",
                    },
                },
            }).ToPortableProfile() with { SchemaVersion = 27 };
            var v27Node = JsonNode.Parse(JsonSerializer.Serialize(v27Profile, JsonSettingsStore.SerializerOptions))!;
            v27Node["preferences"]!["polish"]!.AsObject().Remove("openAiAuthMode");
            await File.WriteAllTextAsync(profileV27Path, v27Node.ToJsonString());

            var importedProfile = await new JsonPortableProfileService().ImportAsync(profileV27Path);
            Assert.Equal(PortableProfileImportStatus.Imported, importedProfile.Status);
            Assert.Equal(PortableProfile.CurrentSchemaVersion, importedProfile.Profile?.SchemaVersion);
            Assert.Equal(OpenAiAuthMode.ApiKey, importedProfile.Profile?.Preferences.Polish.OpenAiAuthMode);
        });
    }

    [Fact]
    public void PkceAuthorizeUriAndCallbackEvaluationMatchOpenAiContract()
    {
        // RFC 7636 Appendix B test vector.
        const string rfcVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string rfcChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        Assert.Equal(rfcChallenge, ChatGptOAuthClient.CreateCodeChallenge(rfcVerifier));

        var request = new ChatGptPendingSignInRequest(
            CodeVerifier: rfcVerifier,
            CodeChallenge: rfcChallenge,
            State: "state_123",
            Nonce: "nonce_456",
            ExpectedClientId: null);
        var redirect = new Uri("http://127.0.0.1:43123/auth/callback");

        var freshUri = ChatGptOAuthClient.BuildAuthorizeUri(
            request,
            redirect,
            returningAccount: null,
            hostId: "urn:uuid:11111111-2222-3333-4444-555555555555");
        Assert.StartsWith("https://auth.openai.com/api/accounts/authorize?", freshUri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Contains("client_id=dynamic_agent_client", freshUri.Query, StringComparison.Ordinal);
        Assert.Contains("agent_name_hint=EnviousWispr", freshUri.Query, StringComparison.Ordinal);
        Assert.Contains("host_id=urn%3Auuid%3A11111111-2222-3333-4444-555555555555", freshUri.Query, StringComparison.Ordinal);
        Assert.Contains("resource=https%3A%2F%2Fapi.openai.com%2Fv1", freshUri.Query, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", freshUri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("prompt=consent", freshUri.Query, StringComparison.Ordinal);

        var returning = new ChatGptReturningAccount("client_saved", "user@example.com");
        var reauthRequest = request with { ExpectedClientId = returning.ClientId };
        var reauthUri = ChatGptOAuthClient.BuildAuthorizeUri(
            reauthRequest,
            redirect,
            returningAccount: returning,
            forceConsent: true);
        Assert.Contains("client_id=client_saved", reauthUri.Query, StringComparison.Ordinal);
        Assert.Contains("login_hint=user%40example.com", reauthUri.Query, StringComparison.Ordinal);
        Assert.Contains("prompt=consent", reauthUri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("dynamic_agent_client", reauthUri.Query, StringComparison.Ordinal);

        Assert.Equal(
            ChatGptCallbackEvaluationKind.Ignore,
            ChatGptOAuthClient.EvaluateCallback(new Uri("http://127.0.0.1:43123/favicon.ico"), request).Kind);
        Assert.Equal(
            ChatGptCallbackEvaluationKind.Ignore,
            ChatGptOAuthClient.EvaluateCallback(new Uri("http://127.0.0.1:43123/auth/callback?state=other&code=abc&client_id=c1"), request).Kind);
        Assert.Equal(
            ChatGptCallbackEvaluationKind.DeniedByUser,
            ChatGptOAuthClient.EvaluateCallback(new Uri("http://127.0.0.1:43123/auth/callback?state=state_123&error=access_denied"), request).Kind);
        Assert.Equal(
            ChatGptCallbackEvaluationKind.ClientIdMismatch,
            ChatGptOAuthClient.EvaluateCallback(new Uri("http://127.0.0.1:43123/auth/callback?state=state_123&code=abc&client_id=different"), reauthRequest).Kind);

        var authorized = ChatGptOAuthClient.EvaluateCallback(
            new Uri("http://127.0.0.1:43123/auth/callback?state=state_123&code=auth_code&client_id=client_new"),
            request);
        Assert.Equal(ChatGptCallbackEvaluationKind.Authorized, authorized.Kind);
        Assert.Equal("auth_code", authorized.AuthorizationCode);
        Assert.Equal("client_new", authorized.ClientId);
    }

    [Fact]
    public async Task IdTokenVerifierValidatesRs256JwksAndRejectsWeakOrTamperedTokens()
    {
        using var rsa = RSA.Create(2048);
        var rsaParams = rsa.ExportParameters(includePrivateParameters: false);
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);

        using var weakRsa = RSA.Create(1024);
        var weakParams = weakRsa.ExportParameters(includePrivateParameters: false);

        var jwksJson = JsonSerializer.Serialize(new
        {
            keys = new object[]
            {
                new
                {
                    kty = "RSA",
                    alg = "RS256",
                    use = "sig",
                    kid = "key-1",
                    n = ChatGptOAuthClient.Base64UrlEncode(rsaParams.Modulus!),
                    e = ChatGptOAuthClient.Base64UrlEncode(rsaParams.Exponent!),
                },
                new
                {
                    kty = "RSA",
                    alg = "RS256",
                    use = "sig",
                    kid = "key-weak",
                    n = ChatGptOAuthClient.Base64UrlEncode(weakParams.Modulus!),
                    e = ChatGptOAuthClient.Base64UrlEncode(weakParams.Exponent!),
                },
            },
        });

        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jwksJson, Encoding.UTF8, "application/json"),
            }));
        using var verifier = new ChatGptIdTokenVerifier(handler, clock);

        var validJwt = SignJwt(
            rsa,
            new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = "key-1", ["typ"] = "JWT" },
            new Dictionary<string, object>
            {
                ["iss"] = ChatGptOAuthClient.ExpectedIssuer,
                ["aud"] = TestAudiences,
                ["azp"] = "client_1",
                ["sub"] = "user_sub_1",
                ["email"] = "alice@example.com",
                ["nonce"] = "nonce_ok",
                ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
                ["https://api.openai.com/auth"] = new Dictionary<string, object>
                {
                    ["chatgpt_plan_type"] = "plus",
                },
            });

        var identity = await verifier.VerifyAsync(validJwt, "nonce_ok", "client_1");
        Assert.Equal("user_sub_1", identity.AccountId);
        Assert.Equal("alice@example.com", identity.Email);
        Assert.Equal("plus", identity.PlanType);

        // Reject HS256 / weak alg.
        var hsJwt = $"{ChatGptOAuthClient.Base64UrlEncode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"kid\":\"key-1\"}"))}.{validJwt.Split('.')[1]}.{validJwt.Split('.')[2]}";
        await Assert.ThrowsAsync<ChatGptIdTokenVerificationException>(() =>
            verifier.VerifyAsync(hsJwt, "nonce_ok", "client_1"));

        // Reject undersized modulus key.
        var weakJwt = SignJwt(
            weakRsa,
            new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = "key-weak" },
            new Dictionary<string, object>
            {
                ["iss"] = ChatGptOAuthClient.ExpectedIssuer,
                ["aud"] = "client_1",
                ["sub"] = "sub1",
                ["nonce"] = "nonce_ok",
                ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
            });
        await Assert.ThrowsAsync<ChatGptIdTokenVerificationException>(() =>
            verifier.VerifyAsync(weakJwt, "nonce_ok", "client_1"));

        // Reject wrong nonce, expired past 60s skew, and tampered payload.
        await Assert.ThrowsAsync<ChatGptIdTokenVerificationException>(() =>
            verifier.VerifyAsync(validJwt, "wrong_nonce", "client_1"));

        var expiredJwt = SignJwt(
            rsa,
            new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = "key-1" },
            new Dictionary<string, object>
            {
                ["iss"] = ChatGptOAuthClient.ExpectedIssuer,
                ["aud"] = "client_1",
                ["sub"] = "sub1",
                ["nonce"] = "nonce_ok",
                ["exp"] = now.AddSeconds(-61).ToUnixTimeSeconds(),
            });
        await Assert.ThrowsAsync<ChatGptIdTokenVerificationException>(() =>
            verifier.VerifyAsync(expiredJwt, "nonce_ok", "client_1"));

        var parts = validJwt.Split('.');
        var tamperedPayload = ChatGptOAuthClient.Base64UrlEncode(Encoding.UTF8.GetBytes(
            $"{{\"iss\":\"https://auth.openai.com\",\"aud\":\"client_1\",\"sub\":\"attacker\",\"nonce\":\"nonce_ok\",\"exp\":{now.AddMinutes(10).ToUnixTimeSeconds()}}}"));
        await Assert.ThrowsAsync<ChatGptIdTokenVerificationException>(() =>
            verifier.VerifyAsync($"{parts[0]}.{tamperedPayload}.{parts[2]}", "nonce_ok", "client_1"));
    }

    [Fact]
    public async Task LoopbackListenerIgnoresForeignRequestsAndAnswersValidCallbackBeforeCompleting()
    {
        using var listener = new ChatGptLoopbackListener(uri =>
            uri.AbsolutePath == "/auth/callback" && uri.Query.Contains("state=expected", StringComparison.Ordinal));
        using var http = new HttpClient();

        using var faviconResponse = await http.GetAsync(new Uri($"http://127.0.0.1:{listener.Port}/favicon.ico"));
        Assert.Equal(HttpStatusCode.NotFound, faviconResponse.StatusCode);

        using var wrongStateResponse = await http.GetAsync(new Uri($"http://127.0.0.1:{listener.Port}/auth/callback?state=wrong&code=1"));
        Assert.Equal(HttpStatusCode.NotFound, wrongStateResponse.StatusCode);

        var waitTask = listener.WaitForCallbackAsync();
        using var validResponse = await http.GetAsync(new Uri($"http://127.0.0.1:{listener.Port}/auth/callback?state=expected&code=good&client_id=c1"));
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        Assert.Contains("no-store", validResponse.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.True(validResponse.Headers.TryGetValues("Referrer-Policy", out var refValues));
        Assert.Contains("no-referrer", refValues);
        var html = await validResponse.Content.ReadAsStringAsync();
        Assert.Contains("Return to EnviousWispr", html, StringComparison.Ordinal);

        var received = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("code=good", received.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DpapiSessionStorageRoundTripsLargeJwtPayloadsAndRejectsTamperedData()
    {
        await JsonSettingsStoreTests.WithTestDirectoryAsync(async directory =>
        {
            var path = Path.Combine(directory, "chatgpt-session.dat");
            using var storage = OperatingSystem.IsWindows()
                ? new DpapiChatGptSessionStorage(path)
                : new DpapiChatGptSessionStorage(
                    path,
                    protect: (bytes, _) => bytes.Select(b => (byte)(b ^ 0xA5)).ToArray(),
                    unprotect: (bytes, _) => bytes.Select(b => (byte)(b ^ 0xA5)).ToArray());

            Assert.Null(await storage.LoadAsync());

            // Exceed CredWrite's 2,560-byte cap cleanly (> 10 KB combined payload).
            var largeAccessToken = "eyJ." + new string('a', 5200) + ".sig";
            var largeRefreshToken = "rt_" + new string('r', 5200);
            var saved = new ChatGptStoredSession(
                ClientId: "client_large",
                AccessToken: largeAccessToken,
                RefreshToken: largeRefreshToken,
                ExpiresAt: new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero),
                AccountId: "sub_large",
                Email: "large@example.com",
                PlanType: "pro",
                Status: ChatGptSessionStatus.Ready);

            await storage.SaveAsync(saved);
            var rawOnDisk = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain(largeAccessToken, rawOnDisk, StringComparison.Ordinal);
            Assert.DoesNotContain(largeRefreshToken, rawOnDisk, StringComparison.Ordinal);

            var reloaded = await storage.LoadAsync();
            Assert.NotNull(reloaded);
            Assert.Equal(largeAccessToken, reloaded.AccessToken);
            Assert.Equal(largeRefreshToken, reloaded.RefreshToken);
            Assert.Equal("large@example.com", reloaded.Email);

            // Corrupt envelope payload must fail loudly instead of looking signed out.
            await File.WriteAllTextAsync(path, "{\"schemaVersion\":1,\"protectedPayload\":\"bm90LXZhbGlkLWRwYXBp\"}");
            await Assert.ThrowsAsync<ChatGptSessionStorageException>(() => storage.LoadAsync());

            await storage.DeleteAsync();
            Assert.False(File.Exists(path));
        });
    }

    [Fact]
    public async Task SessionStoreSingleFlightsConcurrentRefreshKeepsUnsavedRotatedTokenAndHandlesRevokeSignOut()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var storage = new InMemoryChatGptStorage
        {
            Stored = new ChatGptStoredSession(
                ClientId: "client_1",
                AccessToken: "old_access",
                RefreshToken: "old_refresh",
                ExpiresAt: now.AddSeconds(30),
                AccountId: "sub_1",
                Email: "user@example.com",
                PlanType: "plus",
                Status: ChatGptSessionStatus.Ready),
        };

        var refreshCount = 0;
        var revokeCount = 0;
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpHandler = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri == ChatGptOAuthClient.TokenEndpoint)
            {
                var attempt = Interlocked.Increment(ref refreshCount);
                await refreshGate.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            access_token = $"new_access_{attempt}",
                            refresh_token = $"new_refresh_{attempt}",
                            expires_in = 3600,
                        }),
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri == ChatGptOAuthClient.RevokeEndpoint)
            {
                var attempt = Interlocked.Increment(ref revokeCount);
                return new HttpResponseMessage(attempt < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var oauth = new ChatGptOAuthClient(
            httpHandler,
            timeProvider: clock,
            delay: (_, _) => Task.CompletedTask);
        var verifier = new StubIdTokenVerifier(new VerifiedChatGptIdentity("sub_1", "user@example.com", "plus"));
        using var store = new ChatGptSessionStore(storage, oauth, verifier, clock);
        await store.InitializeAsync();

        // Fail the first SaveAsync so we also verify rotated refresh tokens stay in memory and retry persistence!
        storage.FailNextSave = true;
        var concurrentTasks = Enumerable.Range(0, 5)
            .Select(_ => store.AcquireAccessTokenAsync())
            .ToArray();
        refreshGate.SetResult();
        var results = await Task.WhenAll(concurrentTasks);

        Assert.Equal(1, refreshCount);
        Assert.All(results, res =>
        {
            Assert.Equal(ChatGptTokenAcquireStatus.Ready, res.Status);
            Assert.Equal("new_access_1", res.Token?.AccessToken);
        });

        // Subsequent acquire retries persisting the unsaved rotated token cleanly.
        var afterSaveRetry = await store.AcquireAccessTokenAsync();
        Assert.Equal(ChatGptTokenAcquireStatus.Ready, afterSaveRetry.Status);
        Assert.Equal("new_refresh_1", storage.Stored?.RefreshToken);

        // SignOut retries revoke up to 3 attempts and deletes local storage.
        var revocation = await store.SignOutAsync();
        Assert.Equal(ChatGptRevocationResult.Confirmed, revocation);
        Assert.Equal(3, revokeCount);
        Assert.Null(storage.Stored);
        Assert.Equal(ChatGptSessionStatus.SignedOut, store.CurrentSnapshot.Status);
    }

    [Theory]
    [InlineData("invalid_grant")]
    [InlineData("invalid_refresh_token")]
    [InlineData("token_expired")]
    [InlineData("refresh_token_expired")]
    [InlineData("refresh_token_invalidated")]
    [InlineData("refresh_token_reused")]
    public async Task SessionStoreTerminalRefreshErrorsMoveToSignedOutByServerPreservingReturningAccount(string terminalError)
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var storage = new InMemoryChatGptStorage
        {
            Stored = new ChatGptStoredSession(
                ClientId: "client_ret",
                AccessToken: "old_access",
                RefreshToken: "spent_refresh",
                ExpiresAt: now.AddSeconds(-10),
                AccountId: "sub_ret",
                Email: "returning@example.com",
                PlanType: "plus",
                Status: ChatGptSessionStatus.Ready),
        };

        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { error = terminalError }),
                    Encoding.UTF8,
                    "application/json"),
            }));
        using var oauth = new ChatGptOAuthClient(handler, timeProvider: clock);
        var verifier = new StubIdTokenVerifier(new VerifiedChatGptIdentity("sub_ret", "returning@example.com"));
        using var store = new ChatGptSessionStore(storage, oauth, verifier, clock);
        await store.InitializeAsync();

        var result = await store.AcquireAccessTokenAsync();
        Assert.Equal(ChatGptTokenAcquireStatus.SignedOutByServer, result.Status);
        Assert.Equal(ChatGptSessionStatus.SignedOutByServer, store.CurrentSnapshot.Status);
        Assert.Equal("client_ret", store.CurrentSnapshot.ReturningAccount?.ClientId);
        Assert.Equal("returning@example.com", store.CurrentSnapshot.ReturningAccount?.Email);
    }

    [Fact]
    public async Task OpenAiPlanProviderStreamsResponsesSseNeverReadsApiKeyAndHandles401AndPlanBlocks()
    {
        var apiKeyStore = new ThrowingApiKeyStore();
        var tokenSource = new FakeChatGptTokenSource(
            initialToken: "plan_token_1",
            refreshedToken: "plan_token_2");

        string? capturedBody = null;
        string? capturedAuthHeader = null;
        var postCalls = 0;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri == OpenAiPolishProvider.ResponsesEndpoint)
            {
                var call = Interlocked.Increment(ref postCalls);
                capturedAuthHeader = request.Headers.Authorization?.ToString();
                capturedBody = await request.Content!.ReadAsStringAsync(ct);

                if (call == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                if (call == 2)
                {
                    const string sse =
                        "event: response.output_text.delta\n" +
                        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Cleaned \"}\n\n" +
                        "event: response.output_text.delta\n" +
                        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"sentence.\"}\n\n" +
                        "event: response.completed\n" +
                        "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}\n\n" +
                        "data: [DONE]\n\n";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        "{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\"}}",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri == CloudPolishModelCatalog.OpenAiModelsEndpoint)
            {
                const string catalogJson =
                    """
                    {
                      "models": [
                        { "slug": "gpt-6-luna", "visibility": "list" },
                        { "slug": "gpt-5.4-codex", "visibility": "list" },
                        { "slug": "hidden-internal", "visibility": "hide" },
                        { "slug": "gpt-5-mini", "visibility": "list" }
                      ]
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(catalogJson, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var provider = new OpenAiPolishProvider(
            apiKeyStore,
            new CloudPolishOptions(
                PolishProvider.OpenAI,
                ChatGptPlanModels.PreferredModelId,
                FasterPolish: true,
                OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan),
            tokenSource,
            handler,
            delay: (_, _) => Task.CompletedTask);

        var polishResult = await provider.TryPolishAsync(
            new PolishRequest(new ProcessedText(new DictationSessionId(Guid.NewGuid()), "cleaned sentence")));

        Assert.Equal(2, postCalls);
        Assert.Equal(1, tokenSource.RefreshCount);
        Assert.Equal("Bearer plan_token_2", capturedAuthHeader);
        Assert.False(polishResult.UsedFallback);
        Assert.Equal("Cleaned sentence.", polishResult.Output.Text);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"store\":false", capturedBody, StringComparison.Ordinal);
        Assert.Contains("\"stream\":true", capturedBody, StringComparison.Ordinal);
        Assert.Contains("\"instructions\":", capturedBody, StringComparison.Ordinal);
        Assert.Contains("\"effort\":\"low\"", capturedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\"temperature\"", capturedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\"service_tier\"", capturedBody, StringComparison.Ordinal);

        var blockedResult = await provider.TryPolishAsync(
            new PolishRequest(new ProcessedText(new DictationSessionId(Guid.NewGuid()), "second take")));
        Assert.True(blockedResult.UsedFallback);
        Assert.Equal(AppErrorCode.PolishChatGptPlanLimitReached, blockedResult.Error?.Code);
        Assert.Equal(ChatGptPlanBlock.LimitReached, tokenSource.CurrentSnapshot.Block);

        using var catalog = new CloudPolishModelCatalog(apiKeyStore, tokenSource, handler);
        tokenSource.ClearBlock();
        var discovered = await catalog.DiscoverAsync(PolishProvider.OpenAI, OpenAiAuthMode.ChatGptPlan);
        Assert.Equal(CloudModelCatalogStatus.Ready, discovered.Status);
        Assert.Equal(["gpt-6-luna", "gpt-5-mini"], discovered.ModelIds);

        var health = await catalog.CheckSavedKeyHealthAsync(
            PolishProvider.OpenAI,
            ChatGptPlanModels.PreferredModelId,
            OpenAiAuthMode.ChatGptPlan);
        Assert.Equal(CloudKeyHealthStatus.NotApplicable, health.Status);
    }

    [Fact]
    public async Task OpenAiPlanProviderRejectsTruncatedSseStreamWithoutCompletionEvent()
    {
        var apiKeyStore = new ThrowingApiKeyStore();
        var tokenSource = new FakeChatGptTokenSource(
            initialToken: "plan_token",
            refreshedToken: "plan_token");
        var postCalls = 0;

        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref postCalls);
            const string truncatedSse =
                "event: response.output_text.delta\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Half\"}\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(truncatedSse, Encoding.UTF8, "text/event-stream"),
            });
        });

        await using var provider = new OpenAiPolishProvider(
            apiKeyStore,
            new CloudPolishOptions(
                PolishProvider.OpenAI,
                ChatGptPlanModels.PreferredModelId,
                OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan),
            tokenSource,
            handler,
            delay: (_, _) => Task.CompletedTask);

        var truncatedResult = await provider.TryPolishAsync(
            new PolishRequest(new ProcessedText(new DictationSessionId(Guid.NewGuid()), "full sentence here")));

        Assert.Equal(3, postCalls);
        Assert.True(truncatedResult.UsedFallback);
        Assert.Equal(AppErrorCode.PolishFailed, truncatedResult.Error?.Code);
        Assert.Equal("full sentence here", truncatedResult.Output.Text);
    }

    [Fact]
    public void PresentationAndLeaveGuardRespectChatGptPlanWithoutApiKeyCopyOrDashedText()
    {
        var hiddenFaster = FasterPolishPresentation.Describe(
            PolishProvider.OpenAI,
            "gpt-5.4",
            openAiFasterPolish: true,
            anthropicFasterPolish: false,
            OpenAiAuthMode.ChatGptPlan);
        Assert.False(hiddenFaster.RowVisible);

        var visibleFaster = FasterPolishPresentation.Describe(
            PolishProvider.OpenAI,
            "gpt-5.4",
            openAiFasterPolish: true,
            anthropicFasterPolish: false,
            OpenAiAuthMode.ApiKey);
        Assert.True(visibleFaster.RowVisible);

        var signedOutFacts = new PolishSetupFacts(
            PolishProvider.OpenAI,
            CloudHasStoredKey: false,
            CloudKeyRejected: false,
            CloudHasUnsavedKeyDraft: false,
            SelectedModelId: "gpt-6-luna",
            OllamaSnapshotKnown: false,
            OllamaServer: null,
            OllamaFound: false,
            OllamaDownloading: false,
            OllamaSelectedModelInstalled: false,
            SelectedEgOneState: null,
            EgOneServerExecutableExists: false,
            CloudModelUnavailable: false,
            OpenAiAuthMode: OpenAiAuthMode.ChatGptPlan,
            ChatGptSession: ChatGptSessionSnapshot.Empty,
            ChatGptStorageUnreadable: false,
            ChatGptSignInInProgress: false);
        Assert.Equal(PolishSetupProblemKind.ChatGptPlanSignInRequired, PolishSetupLeaveGuard.DiagnoseProblem(signedOutFacts));

        var leaveContent = PolishSetupLeaveGuard.BuildContent(new PolishSetupLeaveRequest(
            new SettingsRoute("settings-dictation", null),
            PolishProvider.OpenAI,
            PolishSetupProblemKind.ChatGptPlanSignInRequired,
            KeyNotSaved: false,
            EgOneModelId: null,
            GoBackProvider: null));
        Assert.DoesNotContain("API key", leaveContent.Message, StringComparison.OrdinalIgnoreCase);

        var panel = ChatGptSignInPresentation.DescribePanel(
            new ChatGptSessionSnapshot(ChatGptSessionStatus.Ready, Email: "me@example.com"),
            new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle),
            storageUnreadable: false,
            firstUseNoticeAcknowledged: false);
        Assert.True(panel.ShowFirstUseBanner);
        Assert.True(panel.ShowSignOutButton);
        Assert.Equal("Signed in as me@example.com", panel.PrimaryTitle);

        var discoveryCopy = PolishProviderCopy.ModelDiscoveryNotice(
            PolishProvider.OpenAI,
            OpenAiAuthMode.ChatGptPlan,
            new PolishModelDiscovery(PolishModelDiscoveryStatus.MissingCredential, []));
        Assert.DoesNotContain("API key", discoveryCopy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\u2014', panel.SubtitleText);
        Assert.DoesNotContain('\u2013', panel.SubtitleText);

        var readiness = HistoryPlaybackPresentation.DescribePolishReadiness(
            PolishProvider.OpenAI,
            "gpt-6-luna",
            isEgOneReady: false,
            isOllamaEndpointValid: false,
            hasCloudCredential: false,
            isCloudKeyRejected: false,
            isCloudModelUnavailable: false,
            OpenAiAuthMode.ChatGptPlan,
            ChatGptSessionSnapshot.Empty,
            chatGptStorageUnreadable: false);
        Assert.Equal("OpenAI · Sign in", readiness.StatusText);
        Assert.False(readiness.IsReady);

        var activeBadge = EnginePolishPresentation.DescribeActivePolishProvider(
            PolishProvider.OpenAI,
            selectedEgOneState: null,
            egOneServerExists: false,
            isOllamaHosted: false,
            OpenAiAuthMode.ChatGptPlan,
            new ChatGptSessionSnapshot(ChatGptSessionStatus.Ready, Email: "me@example.com"));
        Assert.Equal("Ready", activeBadge.BadgeText);

        var planConsent = CloudPolishConsent.For(PolishProvider.OpenAI, OpenAiAuthMode.ChatGptPlan);
        Assert.Contains("ChatGPT plan", planConsent.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("API key", planConsent.Notice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LaunchCheckerSkipsSavedApiKeyProbeWhenOpenAiUsesChatGptPlan()
    {
        var probed = false;
        var checker = new CloudKeyLaunchChecker(
            (_, _, _) =>
            {
                probed = true;
                return Task.FromResult(new CloudKeyHealthResult(CloudKeyHealthStatus.Accepted, []));
            },
            _ => { });

        await checker.TryStartAsync(
            hasCompletedOnboarding: true,
            activeProvider: PolishProvider.OpenAI,
            openAiAuthMode: OpenAiAuthMode.ChatGptPlan,
            configuredModelId: ChatGptPlanModels.PreferredModelId);

        Assert.False(probed);

        var planUseOffPanel = ChatGptSignInPresentation.DescribePanel(
            new ChatGptSessionSnapshot(
                ChatGptSessionStatus.Ready,
                Email: "plan@example.com",
                Block: ChatGptPlanBlock.PlanUseDisabled),
            new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle),
            storageUnreadable: false,
            firstUseNoticeAcknowledged: true);
        Assert.True(planUseOffPanel.ShowTurnOnPlanUseButton);
        Assert.True(planUseOffPanel.ShowRetryButton);
        Assert.True(planUseOffPanel.ShowSignOutButton);
    }

    [Fact]
    public async Task SessionStoreDeletesLocalSessionBeforeRemoteRevokeAndIgnoresStaleAccountRefresh()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var storage = new InMemoryChatGptStorage
        {
            Stored = new ChatGptStoredSession(
                ClientId: "client_a",
                AccessToken: "access_a",
                RefreshToken: "refresh_a",
                ExpiresAt: now.AddSeconds(-5),
                AccountId: "sub_a",
                Email: "a@example.com",
                PlanType: "plus",
                Status: ChatGptSessionStatus.Ready),
        };

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRefreshResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawLocalDeletedBeforeRevoke = false;
        using var signOutCts = new CancellationTokenSource();

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri == ChatGptOAuthClient.TokenEndpoint)
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    refreshStarted.TrySetResult();
                    await allowRefreshResponse.Task.WaitAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            access_token = "access_b",
                            refresh_token = "refresh_b",
                            id_token = "id_b",
                            expires_in = 3600,
                        }),
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri == ChatGptOAuthClient.RevokeEndpoint)
            {
                sawLocalDeletedBeforeRevoke = storage.Stored is null;
                signOutCts.Cancel();
                ct.ThrowIfCancellationRequested();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var oauth = new ChatGptOAuthClient(handler, timeProvider: clock, delay: (_, _) => Task.CompletedTask);
        var verifier = new StubIdTokenVerifier(new VerifiedChatGptIdentity("sub_b", "b@example.com", "pro"));
        using var store = new ChatGptSessionStore(storage, oauth, verifier, clock);
        await store.InitializeAsync();

        // Start refresh on account A, then sign out & sign in as account B before A's terminal refresh returns.
        var staleRefreshTask = store.AcquireAccessTokenAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var signOutResult = await store.SignOutAsync(signOutCts.Token);
        Assert.True(sawLocalDeletedBeforeRevoke);
        Assert.Null(storage.Stored);
        Assert.Equal(ChatGptRevocationResult.Unconfirmed, signOutResult);

        var reqB = ChatGptOAuthClient.CreateSignInRequest();
        await store.CompleteSignInAsync("code_b", "http://127.0.0.1:43123/auth/callback", "client_b", reqB);
        allowRefreshResponse.TrySetResult();

        var staleResult = await staleRefreshTask;
        Assert.Equal(ChatGptTokenAcquireStatus.SignedOut, staleResult.Status);
        Assert.Equal(ChatGptSessionStatus.Ready, store.CurrentSnapshot.Status);
        Assert.Equal("sub_b", store.CurrentSnapshot.AccountId);
        Assert.Equal("b@example.com", store.CurrentSnapshot.Email);
        Assert.Equal("refresh_b", storage.Stored?.RefreshToken);
    }

    private static string SignJwt(
        RSA rsa,
        IReadOnlyDictionary<string, object> header,
        IReadOnlyDictionary<string, object> payload)
    {
        var h = ChatGptOAuthClient.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(header));
        var p = ChatGptOAuthClient.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = Encoding.ASCII.GetBytes($"{h}.{p}");
        var sig = ChatGptOAuthClient.Base64UrlEncode(rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"{h}.{p}.{sig}";
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class InMemoryChatGptStorage : IChatGptSessionStorage
    {
        public ChatGptStoredSession? Stored { get; set; }

        public bool FailNextSave { get; set; }

        public Task<ChatGptStoredSession?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Stored);

        public Task SaveAsync(ChatGptStoredSession session, CancellationToken cancellationToken = default)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new ChatGptSessionStorageException("Simulated write failure.");
            }

            Stored = session;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(CancellationToken cancellationToken = default)
        {
            Stored = null;
            return Task.CompletedTask;
        }
    }

    private sealed class StubIdTokenVerifier(VerifiedChatGptIdentity identity) : IChatGptIdTokenVerifier
    {
        public Task<VerifiedChatGptIdentity> VerifyAsync(
            string idToken,
            string expectedNonce,
            string expectedClientId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(identity);
    }

    private sealed class ThrowingApiKeyStore : IApiKeyStore
    {
        public ApiKeyReadStatus GetStatus(PolishProvider provider) =>
            throw new InvalidOperationException("ChatGPT plan mode must not inspect API key store.");

        public ApiKeyReadResult Read(PolishProvider provider) =>
            throw new InvalidOperationException("ChatGPT plan mode must not read API key store.");

        public void Store(PolishProvider provider, string secret) =>
            throw new InvalidOperationException("Not expected.");

        public void Delete(PolishProvider provider) =>
            throw new InvalidOperationException("Not expected.");
    }

    private sealed class FakeChatGptTokenSource(string initialToken, string refreshedToken)
        : IChatGptSessionTokenSource
    {
        private string _token = initialToken;
        private ChatGptPlanBlock? _block;

        public int RefreshCount { get; private set; }

        public ChatGptSessionSnapshot CurrentSnapshot => new(
            ChatGptSessionStatus.Ready,
            AccountId: "sub_1",
            Email: "plan@example.com",
            Block: _block);

        public void ClearBlock() => _block = null;

        public Task<ChatGptTokenAcquireResult> AcquireAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_block is { } block
                ? new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.PlanBlocked, Block: block)
                : new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.Ready, new ChatGptPlanToken(_token, "sub_1")));

        public Task<ChatGptTokenAcquireResult> RefreshAccessTokenAsync(
            string failedAccessToken,
            CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            _token = refreshedToken;
            return Task.FromResult(new ChatGptTokenAcquireResult(
                ChatGptTokenAcquireStatus.Ready,
                new ChatGptPlanToken(_token, "sub_1")));
        }

        public Task RecordPlanBlockAsync(ChatGptPlanBlock block, CancellationToken cancellationToken = default)
        {
            _block = block;
            return Task.CompletedTask;
        }
    }
}
