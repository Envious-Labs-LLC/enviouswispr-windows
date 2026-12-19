using System.Globalization;
using System.Net;
using System.Security;
using EnviousWispr.Core.Distribution;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Onboarding;

namespace EnviousWispr.Services.Onboarding;

public enum SetupRulesRefreshOutcome
{
    NotDue,
    TransportFailed,
    BadReply,
    SignatureUnavailable,
    InvalidSignature,
    InvalidRules,
    NotNewer,
    Accepted,
}

public enum SetupRulesOrigin
{
    Bundled,
    BuiltInFallback,
    Cached,
    Downloaded,
}

public sealed record SetupRulesSnapshot(
    WindowsSetupRules Rules,
    SetupRulesOrigin Origin);

public sealed record SetupRulesRefreshResult(
    SetupRulesRefreshOutcome Outcome,
    SetupRulesSnapshot Snapshot);

/// <summary>
/// Manages daily signature-verified remote refreshes of setup-rules.json with atomic caching,
/// strict shipped-model allowlisting, anti-downgrade protection, and fail-open fallback.
/// </summary>
public sealed class SetupRulesRefreshService
{
    public const string CacheFileName = "setup-rules.json";
    public const string AttemptFileName = "setup-rules-attempt.txt";

    private readonly string _cacheFilePath;
    private readonly string _attemptFilePath;
    private readonly Uri _rulesEndpoint;
    private readonly Uri _signatureEndpoint;
    private readonly IReadOnlyDictionary<string, string> _trustedPublicKeys;
    private readonly HttpMessageHandler? _messageHandler;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cooldown;
    private readonly TimeSpan _httpTimeout;
    private readonly bool _adoptIntoGlobalCurrent;
    private readonly object _sync = new();

    private DateTimeOffset? _inMemoryLastAttemptUtc;
    private SetupRulesSnapshot? _inMemorySnapshot;
    private Task<SetupRulesRefreshResult>? _inFlightRefresh;

    public SetupRulesRefreshService(
        string? dataDirectory = null,
        Uri? rulesEndpoint = null,
        Uri? signatureEndpoint = null,
        IReadOnlyDictionary<string, string>? trustedPublicKeys = null,
        HttpMessageHandler? messageHandler = null,
        TimeProvider? timeProvider = null,
        TimeSpan? refreshCooldown = null,
        TimeSpan? httpTimeout = null,
        bool adoptIntoGlobalCurrent = true)
    {
        var resolvedDirectory = string.IsNullOrWhiteSpace(dataDirectory)
            ? DefaultDataDirectory()
            : Path.GetFullPath(dataDirectory);

        _cacheFilePath = Path.Combine(resolvedDirectory, CacheFileName);
        _attemptFilePath = Path.Combine(resolvedDirectory, AttemptFileName);
        _rulesEndpoint = rulesEndpoint ?? SetupRulesSigningPolicy.DefaultRulesEndpoint;
        _signatureEndpoint = signatureEndpoint ?? SetupRulesSigningPolicy.DefaultSignatureEndpoint;
        _trustedPublicKeys = trustedPublicKeys ?? SetupRulesSigningPolicy.DefaultTrustedPublicKeys;
        _messageHandler = messageHandler;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cooldown = refreshCooldown ?? SetupRulesSigningPolicy.DefaultRefreshCooldown;
        _httpTimeout = httpTimeout ?? SetupRulesSigningPolicy.DefaultHttpTimeout;
        _adoptIntoGlobalCurrent = adoptIntoGlobalCurrent;
    }

    public string CacheFilePath => _cacheFilePath;
    public string AttemptFilePath => _attemptFilePath;

    public static string DefaultDataDirectory()
    {
        var envDataDir = Environment.GetEnvironmentVariable("ENVIOUSWISPR_DATA_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(envDataDir))
        {
            return Path.GetFullPath(envDataDir);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Envious Labs",
            ReleaseIdentity.Stable.DataDirectoryName);
    }

    public SetupRulesSnapshot LoadTrustedLocalSnapshot(WindowsSetupRules? floor = null)
    {
        var baseline = LoadBundledOrFallback();
        var cached = TryReadVerifiedCacheSnapshot();
        var chosen = cached is not null && cached.Rules.Revision > baseline.Rules.Revision
            ? cached
            : baseline;

        SetupRulesSnapshot? remembered;
        lock (_sync)
        {
            remembered = _inMemorySnapshot;
        }

        if (remembered is not null && remembered.Rules.Revision > chosen.Rules.Revision)
        {
            chosen = remembered;
        }

        if (floor is not null && floor.Revision > chosen.Rules.Revision)
        {
            chosen = new SetupRulesSnapshot(floor, chosen.Origin);
        }

        lock (_sync)
        {
            if (_inMemorySnapshot is null || chosen.Rules.Revision > _inMemorySnapshot.Rules.Revision)
            {
                _inMemorySnapshot = chosen;
            }
        }

        if (_adoptIntoGlobalCurrent)
        {
            WindowsSetupRules.TryAdoptSnapshot(chosen.Rules);
        }

        return chosen;
    }

    public bool IsRefreshDue(DateTimeOffset? nowUtc = null)
    {
        var currentUtc = (nowUtc ?? _timeProvider.GetUtcNow()).ToUniversalTime();
        DateTimeOffset? lastAttempt;
        lock (_sync)
        {
            lastAttempt = _inMemoryLastAttemptUtc;
        }

        lastAttempt ??= TryReadPersistedAttemptUtc();
        if (lastAttempt is null)
        {
            return true;
        }

        // If the clock moved backwards before the recorded attempt, allow refreshing again.
        if (currentUtc < lastAttempt.Value)
        {
            return true;
        }

        return currentUtc - lastAttempt.Value >= _cooldown;
    }

    public async Task<SetupRulesRefreshResult> RefreshIfDueAsync(
        WindowsSetupRules? floor = null,
        CancellationToken cancellationToken = default)
    {
        Task<SetupRulesRefreshResult> activeTask;
        TaskCompletionSource<SetupRulesRefreshResult>? ownerTcs = null;

        lock (_sync)
        {
            if (_inFlightRefresh is { IsCompleted: false } existing)
            {
                activeTask = existing;
            }
            else
            {
                ownerTcs = new TaskCompletionSource<SetupRulesRefreshResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                activeTask = ownerTcs.Task;
                _inFlightRefresh = activeTask;
            }
        }

        if (ownerTcs is null)
        {
            return cancellationToken.CanBeCanceled
                ? await activeTask.WaitAsync(cancellationToken).ConfigureAwait(false)
                : await activeTask.ConfigureAwait(false);
        }

        try
        {
            var result = await ExecuteRefreshIfDueCoreAsync(floor, cancellationToken).ConfigureAwait(false);
            ownerTcs.TrySetResult(result);
            return result;
        }
        catch (OperationCanceledException oce)
        {
            ownerTcs.TrySetCanceled(oce.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            ownerTcs.TrySetException(ex);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_inFlightRefresh, activeTask))
                {
                    _inFlightRefresh = null;
                }
            }
        }
    }

    private async Task<SetupRulesRefreshResult> ExecuteRefreshIfDueCoreAsync(
        WindowsSetupRules? floor,
        CancellationToken cancellationToken)
    {
        var baseline = LoadTrustedLocalSnapshot(floor);
        if (_adoptIntoGlobalCurrent)
        {
            var activeGlobal = WindowsSetupRules.Current;
            if (activeGlobal.Revision > baseline.Rules.Revision)
            {
                baseline = new SetupRulesSnapshot(activeGlobal, baseline.Origin);
            }
        }

        var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        if (!IsRefreshDue(nowUtc))
        {
            return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.NotDue, baseline);
        }

        await RecordAttemptAsync(nowUtc, cancellationToken).ConfigureAwait(false);

        byte[]? payloadOrEnvelopeBytes;
        try
        {
            using var client = SharedHttpClients.CreateClient(
                customHandler: _messageHandler,
                profile: HttpClientProfile.NoRedirectNoCookies,
                timeout: _httpTimeout);

            using var rulesResponse = await client
                .GetAsync(_rulesEndpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (rulesResponse.StatusCode != HttpStatusCode.OK ||
                !IsExpectedEndpoint(rulesResponse.RequestMessage?.RequestUri, _rulesEndpoint))
            {
                return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.BadReply, baseline);
            }

            payloadOrEnvelopeBytes = await ReadBoundedBytesAsync(
                    rulesResponse.Content,
                    SetupRulesSigningPolicy.MaximumCacheBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            if (payloadOrEnvelopeBytes is null || payloadOrEnvelopeBytes.Length == 0)
            {
                return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.BadReply, baseline);
            }

            SetupRulesVerificationResult verification;
            if (SetupRulesVerifier.LooksLikeSignedEnvelope(payloadOrEnvelopeBytes))
            {
                verification = SetupRulesVerifier.VerifyEnvelope(payloadOrEnvelopeBytes, _trustedPublicKeys);
            }
            else
            {
                if (payloadOrEnvelopeBytes.Length > SetupRulesSigningPolicy.MaximumPayloadBytes)
                {
                    return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.BadReply, baseline);
                }

                byte[]? signatureBytes;
                try
                {
                    using var sigResponse = await client
                        .GetAsync(_signatureEndpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    if (sigResponse.StatusCode != HttpStatusCode.OK ||
                        !IsExpectedEndpoint(sigResponse.RequestMessage?.RequestUri, _signatureEndpoint))
                    {
                        return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.SignatureUnavailable, baseline);
                    }

                    signatureBytes = await ReadBoundedBytesAsync(
                            sigResponse.Content,
                            SetupRulesSigningPolicy.MaximumSignatureBytes,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (signatureBytes is null || signatureBytes.Length == 0)
                    {
                        return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.SignatureUnavailable, baseline);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or TimeoutException)
                {
                    return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.SignatureUnavailable, baseline);
                }

                verification = SetupRulesVerifier.VerifyDetached(
                    payloadOrEnvelopeBytes,
                    signatureBytes,
                    _trustedPublicKeys);
            }

            if (!verification.Succeeded || verification.Rules is null || string.IsNullOrWhiteSpace(verification.MatchedKeyId))
            {
                var outcome = verification.Status == SetupRulesVerificationStatus.InvalidRules
                    ? SetupRulesRefreshOutcome.InvalidRules
                    : SetupRulesRefreshOutcome.InvalidSignature;
                return new SetupRulesRefreshResult(outcome, baseline);
            }

            if (verification.Rules.Revision <= baseline.Rules.Revision)
            {
                return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.NotNewer, baseline);
            }

            var serializedCacheEnvelope = SetupRulesVerifier.SerializeSignedEnvelope(
                verification.PayloadBytes.Span,
                verification.SignatureBytes.Span,
                verification.MatchedKeyId);
            await TryPersistCacheTextAsync(serializedCacheEnvelope, cancellationToken).ConfigureAwait(false);

            if (_adoptIntoGlobalCurrent)
            {
                WindowsSetupRules.TryAdoptSnapshot(verification.Rules);
            }

            var downloaded = new SetupRulesSnapshot(verification.Rules, SetupRulesOrigin.Downloaded);
            lock (_sync)
            {
                _inMemorySnapshot = downloaded;
            }

            return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.Accepted, downloaded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or TimeoutException)
        {
            return new SetupRulesRefreshResult(SetupRulesRefreshOutcome.TransportFailed, baseline);
        }
    }

    private SetupRulesSnapshot? TryReadVerifiedCacheSnapshot()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return null;
            }

            var bytes = ReadBoundedFileBytes(_cacheFilePath, SetupRulesSigningPolicy.MaximumCacheBytes);
            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            var verified = SetupRulesVerifier.VerifyEnvelope(bytes, _trustedPublicKeys);
            return verified.Succeeded && verified.Rules is not null
                ? new SetupRulesSnapshot(verified.Rules, SetupRulesOrigin.Cached)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task RecordAttemptAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _inMemoryLastAttemptUtc = nowUtc;
        }

        try
        {
            _ = await AtomicFileWriter.WriteTextAsync(
                _attemptFilePath,
                nowUtc.ToString("O", CultureInfo.InvariantCulture),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            // In-memory cooldown still prevents duplicate retries within this launch.
        }
    }

    private async Task TryPersistCacheTextAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            _ = await AtomicFileWriter.WriteTextAsync(
                _cacheFilePath,
                json,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            // Failed cache write still keeps the verified in-memory rules for this run.
        }
    }

    private DateTimeOffset? TryReadPersistedAttemptUtc()
    {
        try
        {
            if (!File.Exists(_attemptFilePath))
            {
                return null;
            }

            var bytes = ReadBoundedFileBytes(_attemptFilePath, 128);
            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            var text = System.Text.Encoding.UTF8.GetString(bytes).Trim();
            return DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed.ToUniversalTime()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException)
        {
            return null;
        }
    }

    private static SetupRulesSnapshot LoadBundledOrFallback()
    {
        try
        {
            return new SetupRulesSnapshot(WindowsSetupRules.LoadEmbeddedStrict(), SetupRulesOrigin.Bundled);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException or IOException)
        {
            return new SetupRulesSnapshot(WindowsSetupRules.CreateBuiltInFallback(), SetupRulesOrigin.BuiltInFallback);
        }
    }

    private static byte[]? ReadBoundedFileBytes(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > maxBytes)
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static bool IsExpectedEndpoint(Uri? actual, Uri expected) =>
        actual is not null &&
        actual.IsAbsoluteUri &&
        string.Equals(actual.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(actual.Host, expected.Host, StringComparison.OrdinalIgnoreCase) &&
        actual.Port == expected.Port &&
        string.Equals(actual.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal);
}
