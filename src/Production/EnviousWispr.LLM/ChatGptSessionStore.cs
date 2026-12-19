using EnviousWispr.Core.Polish;

namespace EnviousWispr.LLM;

public sealed class ChatGptSessionStore : IChatGptSessionTokenSource, IDisposable
{
    internal static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

    private readonly IChatGptSessionStorage _storage;
    private readonly ChatGptOAuthClient _oauthClient;
    private readonly IChatGptIdTokenVerifier _idTokenVerifier;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ChatGptStoredSession? _session;
    private bool _hasPendingSave;
    private bool _storageUnreadable;
    private ChatGptRevocationResult _lastRevocation = ChatGptRevocationResult.NotNeeded;
    private long _sessionGeneration;
    private Task<ChatGptTokenAcquireResult>? _inFlightRefresh;
    private bool _disposed;

    public ChatGptSessionStore(
        IChatGptSessionStorage storage,
        ChatGptOAuthClient oauthClient,
        IChatGptIdTokenVerifier idTokenVerifier,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(oauthClient);
        ArgumentNullException.ThrowIfNull(idTokenVerifier);
        _storage = storage;
        _oauthClient = oauthClient;
        _idTokenVerifier = idTokenVerifier;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action<ChatGptSessionSnapshot>? SnapshotChanged;

    public bool IsStorageUnreadable => Volatile.Read(ref _storageUnreadable);

    public ChatGptSessionSnapshot CurrentSnapshot
    {
        get
        {
            _gate.Wait();
            try
            {
                return BuildSnapshotUnsafe();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public async Task<ChatGptSessionSnapshot> InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ChatGptSessionSnapshot snapshot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                _session = await _storage.LoadAsync(cancellationToken).ConfigureAwait(false);
                _storageUnreadable = false;
                _hasPendingSave = false;
            }
            catch (ChatGptSessionStorageException)
            {
                _session = null;
                _storageUnreadable = true;
                _hasPendingSave = false;
            }

            _sessionGeneration++;
            _inFlightRefresh = null;
            snapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        SnapshotChanged?.Invoke(snapshot);
        return snapshot;
    }

    public async Task<ChatGptSessionSnapshot> CompleteSignInAsync(
        string code,
        string redirectUri,
        string clientId,
        ChatGptPendingSignInRequest pendingRequest,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(pendingRequest);

        var exchange = await _oauthClient.ExchangeCodeAsync(
            code,
            redirectUri,
            clientId,
            pendingRequest.CodeVerifier,
            cancellationToken).ConfigureAwait(false);
        if (!exchange.Succeeded ||
            string.IsNullOrEmpty(exchange.AccessToken) ||
            string.IsNullOrEmpty(exchange.IdToken))
        {
            throw new ChatGptSignInException(
                exchange.ErrorKind == ChatGptTokenRefreshErrorKind.RateLimited
                    ? ChatGptSignInFailureKind.NetworkError
                    : ChatGptSignInFailureKind.TokenExchangeFailed);
        }

        VerifiedChatGptIdentity identity;
        try
        {
            identity = await _idTokenVerifier.VerifyAsync(
                exchange.IdToken,
                pendingRequest.Nonce,
                clientId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (ChatGptIdTokenVerificationException exception)
        {
            throw new ChatGptSignInException(ChatGptSignInFailureKind.VerificationFailed, exception);
        }

        var nextSession = new ChatGptStoredSession(
            ClientId: clientId,
            AccessToken: exchange.AccessToken,
            RefreshToken: exchange.RefreshToken,
            ExpiresAt: exchange.ExpiresAt,
            AccountId: identity.AccountId,
            Email: identity.Email,
            PlanType: identity.PlanType,
            Status: ChatGptSessionStatus.Ready,
            Block: null);

        ChatGptSessionSnapshot snapshot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await _storage.SaveAsync(nextSession, cancellationToken).ConfigureAwait(false);
            }
            catch (ChatGptSessionStorageException exception)
            {
                throw new ChatGptSignInException(ChatGptSignInFailureKind.SessionUnreadable, exception);
            }

            _session = nextSession;
            _storageUnreadable = false;
            _hasPendingSave = false;
            _lastRevocation = ChatGptRevocationResult.NotNeeded;
            _sessionGeneration++;
            _inFlightRefresh = null;
            snapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        SnapshotChanged?.Invoke(snapshot);
        return snapshot;
    }

    public async Task<ChatGptTokenAcquireResult> AcquireAccessTokenAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Task<ChatGptTokenAcquireResult>? sharedRefresh = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_storageUnreadable)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.StorageUnreadable);
            }

            if (_hasPendingSave && _session is not null)
            {
                try
                {
                    await _storage.SaveAsync(_session, cancellationToken).ConfigureAwait(false);
                    _hasPendingSave = false;
                }
                catch (ChatGptSessionStorageException)
                {
                }
            }

            if (_session is null || _session.Status == ChatGptSessionStatus.SignedOut)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOut);
            }

            if (_session.Status == ChatGptSessionStatus.SignedOutByServer)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOutByServer);
            }

            if (_session.Block is { } block)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.PlanBlocked, Block: block);
            }

            if (!string.IsNullOrEmpty(_session.AccessToken) &&
                !string.IsNullOrEmpty(_session.AccountId) &&
                !IsExpiringSoon(_session.ExpiresAt))
            {
                return new ChatGptTokenAcquireResult(
                    ChatGptTokenAcquireStatus.Ready,
                    new ChatGptPlanToken(_session.AccessToken, _session.AccountId));
            }

            sharedRefresh = StartOrJoinRefreshUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        return await sharedRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatGptTokenAcquireResult> RefreshAccessTokenAsync(
        string failedAccessToken,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(failedAccessToken);

        Task<ChatGptTokenAcquireResult>? sharedRefresh = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_storageUnreadable)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.StorageUnreadable);
            }

            if (_session is null || _session.Status == ChatGptSessionStatus.SignedOut)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOut);
            }

            if (_session.Status == ChatGptSessionStatus.SignedOutByServer)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOutByServer);
            }

            if (_session.Block is { } block)
            {
                return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.PlanBlocked, Block: block);
            }

            // Another caller already rotated the token since failedAccessToken was read.
            if (!string.IsNullOrEmpty(_session.AccessToken) &&
                !string.IsNullOrEmpty(_session.AccountId) &&
                !string.Equals(_session.AccessToken, failedAccessToken, StringComparison.Ordinal) &&
                !IsExpiringSoon(_session.ExpiresAt))
            {
                return new ChatGptTokenAcquireResult(
                    ChatGptTokenAcquireStatus.Ready,
                    new ChatGptPlanToken(_session.AccessToken, _session.AccountId));
            }

            sharedRefresh = StartOrJoinRefreshUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        return await sharedRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPlanBlockAsync(
        ChatGptPlanBlock block,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ChatGptSessionSnapshot? changedSnapshot = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null || _session.Status != ChatGptSessionStatus.Ready || _session.Block == block)
            {
                return;
            }

            var updated = _session with { Block = block };
            _session = updated;
            try
            {
                await _storage.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
                _hasPendingSave = false;
            }
            catch (ChatGptSessionStorageException)
            {
                _hasPendingSave = true;
            }

            changedSnapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(changedSnapshot);
        }
    }

    public async Task ClearPlanBlockAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ChatGptSessionSnapshot? changedSnapshot = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null || _session.Block is null)
            {
                return;
            }

            var updated = _session with { Block = null };
            _session = updated;
            try
            {
                await _storage.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
                _hasPendingSave = false;
            }
            catch (ChatGptSessionStorageException)
            {
                _hasPendingSave = true;
            }

            changedSnapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        if (changedSnapshot is not null)
        {
            SnapshotChanged?.Invoke(changedSnapshot);
        }
    }

    public async Task<ChatGptRevocationResult> SignOutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string? tokenToRevoke;
        string? clientId;
        long clearedGeneration;
        ChatGptSessionSnapshot clearedSnapshot;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            tokenToRevoke = !string.IsNullOrWhiteSpace(_session?.RefreshToken)
                ? _session.RefreshToken
                : _session?.AccessToken;
            clientId = _session?.ClientId;

            await _storage.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            _session = null;
            _storageUnreadable = false;
            _hasPendingSave = false;
            _lastRevocation = ChatGptRevocationResult.NotNeeded;
            _inFlightRefresh = null;
            clearedGeneration = ++_sessionGeneration;
            clearedSnapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        SnapshotChanged?.Invoke(clearedSnapshot);

        ChatGptRevocationResult revocation;
        try
        {
            revocation = await _oauthClient.RevokeAsync(tokenToRevoke, clientId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            revocation = string.IsNullOrWhiteSpace(tokenToRevoke)
                ? ChatGptRevocationResult.NotNeeded
                : ChatGptRevocationResult.Unconfirmed;
        }

        ChatGptSessionSnapshot? revocationSnapshot = null;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_session is null &&
                _sessionGeneration == clearedGeneration &&
                _lastRevocation != revocation)
            {
                _lastRevocation = revocation;
                revocationSnapshot = BuildSnapshotUnsafe();
            }
        }
        finally
        {
            _gate.Release();
        }

        if (revocationSnapshot is not null)
        {
            SnapshotChanged?.Invoke(revocationSnapshot);
        }

        return revocation;
    }

    public async Task DismissRevocationNoticeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ChatGptSessionSnapshot? snapshot = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lastRevocation == ChatGptRevocationResult.NotNeeded)
            {
                return;
            }

            _lastRevocation = ChatGptRevocationResult.NotNeeded;
            snapshot = BuildSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }

        if (snapshot is not null)
        {
            SnapshotChanged?.Invoke(snapshot);
        }
    }

    private Task<ChatGptTokenAcquireResult> StartOrJoinRefreshUnsafe()
    {
        if (_inFlightRefresh is not null)
        {
            return _inFlightRefresh;
        }

        var initiatingGeneration = _sessionGeneration;
        var task = ExecuteRefreshCoreAsync(initiatingGeneration);
        _inFlightRefresh = task;
        return task;
    }

    private async Task<ChatGptTokenAcquireResult> ExecuteRefreshCoreAsync(long initiatingGeneration)
    {
        ChatGptSessionSnapshot? updatedSnapshot = null;
        try
        {
            string? refreshToken;
            string? clientId;
            string? initiatingAccountId;
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_sessionGeneration != initiatingGeneration || _session is null)
                {
                    return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOut);
                }

                if (_session.Status == ChatGptSessionStatus.SignedOutByServer)
                {
                    return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOutByServer);
                }

                refreshToken = _session.RefreshToken;
                clientId = _session.ClientId;
                initiatingAccountId = _session.AccountId;
            }
            finally
            {
                _gate.Release();
            }

            if (string.IsNullOrWhiteSpace(refreshToken) || string.IsNullOrWhiteSpace(clientId))
            {
                var transitioned = await TransitionToSignedOutByServerAsync(initiatingGeneration)
                    .ConfigureAwait(false);
                return new ChatGptTokenAcquireResult(transitioned
                    ? ChatGptTokenAcquireStatus.SignedOutByServer
                    : ChatGptTokenAcquireStatus.SignedOut);
            }

            var exchange = await _oauthClient.RefreshTokenAsync(
                refreshToken,
                clientId,
                CancellationToken.None).ConfigureAwait(false);

            if (!exchange.Succeeded)
            {
                if (exchange.ErrorKind == ChatGptTokenRefreshErrorKind.Terminal)
                {
                    var transitioned = await TransitionToSignedOutByServerAsync(initiatingGeneration)
                        .ConfigureAwait(false);
                    return new ChatGptTokenAcquireResult(transitioned
                        ? ChatGptTokenAcquireStatus.SignedOutByServer
                        : ChatGptTokenAcquireStatus.SignedOut);
                }

                return new ChatGptTokenAcquireResult(
                    exchange.ErrorKind == ChatGptTokenRefreshErrorKind.RateLimited
                        ? ChatGptTokenAcquireStatus.RateLimited
                        : ChatGptTokenAcquireStatus.TransientFailure);
            }

            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_sessionGeneration != initiatingGeneration ||
                    _session is null ||
                    _session.Status != ChatGptSessionStatus.Ready ||
                    string.IsNullOrEmpty(_session.AccountId) ||
                    !string.Equals(_session.AccountId, initiatingAccountId, StringComparison.Ordinal))
                {
                    return new ChatGptTokenAcquireResult(ChatGptTokenAcquireStatus.SignedOut);
                }

                var updated = _session with
                {
                    AccessToken = exchange.AccessToken,
                    RefreshToken = !string.IsNullOrWhiteSpace(exchange.RefreshToken)
                        ? exchange.RefreshToken
                        : _session.RefreshToken,
                    ExpiresAt = exchange.ExpiresAt ?? _session.ExpiresAt,
                };

                // Always keep rotated single-use refresh tokens in memory even if persisting fails,
                // so subsequent calls retry SaveAsync rather than re-sending an invalidated token.
                _session = updated;
                try
                {
                    await _storage.SaveAsync(updated, CancellationToken.None).ConfigureAwait(false);
                    _hasPendingSave = false;
                }
                catch (ChatGptSessionStorageException)
                {
                    _hasPendingSave = true;
                }

                updatedSnapshot = BuildSnapshotUnsafe();
                return new ChatGptTokenAcquireResult(
                    ChatGptTokenAcquireStatus.Ready,
                    new ChatGptPlanToken(updated.AccessToken!, updated.AccountId!));
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_sessionGeneration == initiatingGeneration)
                {
                    _inFlightRefresh = null;
                }
            }
            finally
            {
                _gate.Release();
            }

            if (updatedSnapshot is not null)
            {
                SnapshotChanged?.Invoke(updatedSnapshot);
            }
        }
    }

    private async Task<bool> TransitionToSignedOutByServerAsync(long expectedGeneration)
    {
        ChatGptSessionSnapshot? snapshot = null;
        var transitioned = false;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_sessionGeneration != expectedGeneration || _session is null)
            {
                return false;
            }

            var updated = _session with
            {
                AccessToken = null,
                RefreshToken = null,
                ExpiresAt = null,
                Status = ChatGptSessionStatus.SignedOutByServer,
            };
            _session = updated;
            try
            {
                await _storage.SaveAsync(updated, CancellationToken.None).ConfigureAwait(false);
                _hasPendingSave = false;
            }
            catch (ChatGptSessionStorageException)
            {
                _hasPendingSave = true;
            }

            snapshot = BuildSnapshotUnsafe();
            transitioned = true;
        }
        finally
        {
            _gate.Release();
        }

        if (snapshot is not null)
        {
            SnapshotChanged?.Invoke(snapshot);
        }

        return transitioned;
    }

    private bool IsExpiringSoon(DateTimeOffset? expiresAt) =>
        expiresAt.HasValue && _timeProvider.GetUtcNow().Add(ExpiryMargin) >= expiresAt.Value;

    private ChatGptSessionSnapshot BuildSnapshotUnsafe()
    {
        if (_session is null || _session.Status == ChatGptSessionStatus.SignedOut)
        {
            return new ChatGptSessionSnapshot(
                ChatGptSessionStatus.SignedOut,
                LastRevocation: _lastRevocation);
        }

        var returning = !string.IsNullOrWhiteSpace(_session.ClientId)
            ? new ChatGptReturningAccount(_session.ClientId, _session.Email)
            : null;
        return new ChatGptSessionSnapshot(
            Status: _session.Status,
            AccountId: _session.AccountId,
            Email: _session.Email,
            PlanType: _session.PlanType,
            Block: _session.Block,
            ReturningAccount: returning,
            LastRevocation: _lastRevocation);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }
}

public sealed class ChatGptSignInException(
    ChatGptSignInFailureKind kind,
    Exception? innerException = null)
    : Exception(kind.ToString(), innerException)
{
    public ChatGptSignInFailureKind Kind { get; } = kind;
}
