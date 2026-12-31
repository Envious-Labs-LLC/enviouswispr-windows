using EnviousWispr.Services.Shell;
using System.Net.Sockets;
using System.Security;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.Networking;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.LLM;
using EnviousWispr.Presentation;
using EnviousWispr.Storage.Credentials;

namespace EnviousWispr.App;

public partial class App
{
    private const string ChatGptSessionFileName = "chatgpt-session.dat";
    private const string ChatGptHostIdFileName = "chatgpt-host-id";
    private static readonly TimeSpan ChatGptSignInTimeout = TimeSpan.FromMinutes(10);

    private DpapiChatGptSessionStorage? _chatGptSessionStorage;
    private ChatGptOAuthClient? _chatGptOAuthClient;
    private ChatGptIdTokenVerifier? _chatGptIdTokenVerifier;
    private ChatGptSessionStore? _chatGptSessionStore;

    private readonly SemaphoreSlim _chatGptSignInGate = new(1, 1);
    private CancellationTokenSource? _chatGptSignInCancellation;
    private LoopbackSignInListener? _chatGptActiveListener;
    private Uri? _chatGptLastAuthorizeUri;
    private ChatGptSignInUiPhase _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);

    private bool _chatGptUatActive;
    private ChatGptSessionSnapshot? _chatGptUatSnapshot;
    private bool _chatGptUatStorageUnreadable;

    private string ChatGptSessionFilePath => Path.Combine(_dataDirectory, ChatGptSessionFileName);

    private string ChatGptHostIdFilePath => Path.Combine(_dataDirectory, ChatGptHostIdFileName);

    private ChatGptSessionStore EnsureChatGptSessionStore()
    {
        if (_chatGptSessionStore is not null)
        {
            return _chatGptSessionStore;
        }

        _chatGptSessionStorage = new DpapiChatGptSessionStorage(ChatGptSessionFilePath);
        _chatGptOAuthClient = new ChatGptOAuthClient();
        _chatGptIdTokenVerifier = new ChatGptIdTokenVerifier();
        _chatGptSessionStore = new ChatGptSessionStore(
            _chatGptSessionStorage,
            _chatGptOAuthClient,
            _chatGptIdTokenVerifier);
        _chatGptSessionStore.SnapshotChanged += OnChatGptSessionSnapshotChanged;
        return _chatGptSessionStore;
    }

    private async Task InitializeChatGptAuthAsync()
    {
        var store = EnsureChatGptSessionStore();
        await store.InitializeAsync().ConfigureAwait(true);
        ApplyChatGptUatState();
    }

    private AppSettings ResolveInitialOpenAiAuthMode(
        AppSettings settings,
        SettingsLoadStatus loadStatus)
    {
        if (loadStatus == SettingsLoadStatus.Missing &&
            _credentialStore.GetStatus(PolishProvider.OpenAI) == ApiKeyReadStatus.Found &&
            settings.Preferences.Polish.OpenAiAuthMode != OpenAiAuthMode.ApiKey)
        {
            return settings with
            {
                Preferences = settings.Preferences with
                {
                    Polish = settings.Preferences.Polish with
                    {
                        OpenAiAuthMode = OpenAiAuthMode.ApiKey,
                    },
                },
            };
        }

        return settings;
    }

    private void ApplyChatGptUatState()
    {
        var requested = Environment.GetEnvironmentVariable("ENVIOUSWISPR_UAT_CHATGPT_STATE");
        if (string.IsNullOrWhiteSpace(requested))
        {
            return;
        }

        _chatGptUatActive = true;
        _chatGptUatStorageUnreadable = false;
        var returning = new ChatGptReturningAccount("client_uat", "uat@example.com");
        switch (requested.Trim().ToLowerInvariant())
        {
            case "ready":
            case "connected":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    AccountId: "sub_uat",
                    Email: "uat@example.com",
                    PlanType: "plus");
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "waiting":
                _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Waiting);
                break;

            case "finishing":
                _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Finishing);
                break;

            case "did-not-finish":
            case "cancelled":
                _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.DidNotFinish, ChatGptSignInFailureKind.UserCancelled);
                break;

            case "limit-reached":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    AccountId: "sub_uat",
                    Email: "uat@example.com",
                    Block: ChatGptPlanBlock.LimitReached);
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "not-eligible":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    AccountId: "sub_uat",
                    Email: "uat@example.com",
                    Block: ChatGptPlanBlock.NotEligible);
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "plan-use-off":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.Ready,
                    AccountId: "sub_uat",
                    Email: "uat@example.com",
                    Block: ChatGptPlanBlock.PlanUseDisabled);
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "signed-out-by-server":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.SignedOutByServer,
                    AccountId: "sub_uat",
                    Email: "uat@example.com",
                    ReturningAccount: returning);
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "revocation-unconfirmed":
                _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                    ChatGptSessionStatus.SignedOut,
                    LastRevocation: ChatGptRevocationResult.Unconfirmed);
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            case "unreadable":
                _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
                _chatGptUatStorageUnreadable = true;
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;

            default:
                _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
                _chatGptSignInPhase = new(ChatGptSignInPhaseKind.Idle);
                break;
        }
    }

    private (ChatGptSessionSnapshot Snapshot, ChatGptSignInUiPhase Phase, bool StorageUnreadable) QueryCurrentChatGptAuthState()
    {
        if (_chatGptUatActive)
        {
            return (_chatGptUatSnapshot ?? ChatGptSessionSnapshot.Empty, _chatGptSignInPhase, _chatGptUatStorageUnreadable);
        }

        var store = EnsureChatGptSessionStore();
        return (store.CurrentSnapshot, _chatGptSignInPhase, store.IsStorageUnreadable);
    }

    private void OnChatGptSessionSnapshotChanged(ChatGptSessionSnapshot snapshot)
    {
        PostToLiveWindow(window => window.NotifyChatGptAuthStateChanged());
    }

    private void SetChatGptSignInPhase(ChatGptSignInUiPhase phase)
    {
        _chatGptSignInPhase = phase;
        PostToLiveWindow(window => window.NotifyChatGptAuthStateChanged());
    }

    private async Task SignInWithChatGptAsync(bool useAnotherAccount)
    {
        if (Leaving)
        {
            return;
        }

        if (_chatGptUatActive)
        {
            _chatGptUatStorageUnreadable = false;
            _chatGptUatSnapshot = new ChatGptSessionSnapshot(
                ChatGptSessionStatus.Ready,
                AccountId: "sub_uat",
                Email: "uat@example.com");
            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
            return;
        }

        if (!await _chatGptSignInGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        LoopbackSignInListener? listener = null;
        CancellationTokenSource? signInCts = null;
        try
        {
            var store = EnsureChatGptSessionStore();
            if (useAnotherAccount)
            {
                try
                {
                    await store.SignOutAsync(_startupCancellation.Token).ConfigureAwait(true);
                }
                catch (ChatGptSessionStorageException)
                {
                    PostToLiveWindow(window => window.ShowChatGptSignOutStorageError());
                    return;
                }
            }

            var currentSnapshot = store.CurrentSnapshot;
            var returningAccount = useAnotherAccount ? null : currentSnapshot.ReturningAccount;
            var pendingRequest = ChatGptOAuthClient.CreateSignInRequest(returningAccount);

            try
            {
                listener = new LoopbackSignInListener(uri =>
                    ChatGptOAuthClient.EvaluateCallback(uri, pendingRequest).Kind != ChatGptCallbackEvaluationKind.Ignore);
            }
            catch (SocketException)
            {
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(
                    ChatGptSignInPhaseKind.DidNotFinish,
                    ChatGptSignInFailureKind.ListenerFailed));
                return;
            }

            _chatGptActiveListener = listener;
            signInCts = CancellationTokenSource.CreateLinkedTokenSource(_startupCancellation.Token);
            _chatGptSignInCancellation = signInCts;

            var hostId = returningAccount is null ? GetOrCreateChatGptHostId() : null;
            var authorizeUri = ChatGptOAuthClient.BuildAuthorizeUri(
                pendingRequest,
                listener.RedirectUri,
                returningAccount,
                hostId,
                forceConsent: useAnotherAccount);
            _chatGptLastAuthorizeUri = authorizeUri;

            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Waiting));

            // Only a refusal ends the sign-in: with no answer yet the page may still appear, and the card
            // that waits for it offers to open it again. Cancel does not wait for the answer.
            var opening = DesktopWebLink.OpenAsync(authorizeUri).WaitAsync(signInCts.Token);
            await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (opening.IsCompletedSuccessfully && opening.Result == WebLinkResult.NotOpened)
            {
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(
                    ChatGptSignInPhaseKind.DidNotFinish,
                    ChatGptSignInFailureKind.BrowserFailedToOpen));
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(signInCts.Token);
            timeoutCts.CancelAfter(ChatGptSignInTimeout);

            Uri callbackUri;
            try
            {
                callbackUri = await listener.WaitForCallbackAsync(timeoutCts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (signInCts.IsCancellationRequested)
            {
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(
                    ChatGptSignInPhaseKind.DidNotFinish,
                    ChatGptSignInFailureKind.UserCancelled));
                return;
            }
            catch (OperationCanceledException)
            {
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(
                    ChatGptSignInPhaseKind.DidNotFinish,
                    ChatGptSignInFailureKind.TimedOut));
                return;
            }

            var evaluation = ChatGptOAuthClient.EvaluateCallback(callbackUri, pendingRequest);
            if (evaluation.Kind != ChatGptCallbackEvaluationKind.Authorized ||
                string.IsNullOrEmpty(evaluation.AuthorizationCode) ||
                string.IsNullOrEmpty(evaluation.ClientId))
            {
                var failure = evaluation.Kind switch
                {
                    ChatGptCallbackEvaluationKind.DeniedByUser => ChatGptSignInFailureKind.DeniedByUser,
                    ChatGptCallbackEvaluationKind.ClientIdMismatch => ChatGptSignInFailureKind.ClientIdMismatch,
                    _ when returningAccount is not null => ChatGptSignInFailureKind.SavedRegistrationFailed,
                    _ => ChatGptSignInFailureKind.InvalidCallback,
                };
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.DidNotFinish, failure));
                return;
            }

            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Finishing));

            try
            {
                await store.CompleteSignInAsync(
                    evaluation.AuthorizationCode,
                    listener.RedirectUri.AbsoluteUri,
                    evaluation.ClientId,
                    pendingRequest,
                    _startupCancellation.Token).ConfigureAwait(true);
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
                await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
            }
            catch (ChatGptSignInException exception)
            {
                var kind = returningAccount is not null && exception.Kind == ChatGptSignInFailureKind.TokenExchangeFailed
                    ? ChatGptSignInFailureKind.SavedRegistrationFailed
                    : exception.Kind;
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.DidNotFinish, kind));
            }
            catch (OperationCanceledException)
            {
                SetChatGptSignInPhase(new ChatGptSignInUiPhase(
                    ChatGptSignInPhaseKind.DidNotFinish,
                    ChatGptSignInFailureKind.UserCancelled));
            }
        }
        finally
        {
            _chatGptLastAuthorizeUri = null;
            _chatGptSignInCancellation = null;
            _chatGptActiveListener = null;
            if (listener is not null)
            {
                await listener.DisposeAsync().ConfigureAwait(true);
            }

            signInCts?.Dispose();
            _chatGptSignInGate.Release();
        }
    }

    private void OpenLastChatGptSignInInBrowser()
    {
        if (_chatGptSignInPhase.Kind == ChatGptSignInPhaseKind.Waiting &&
            _chatGptLastAuthorizeUri is { } uri)
        {
            _ = DesktopWebLink.OpenAsync(uri);
        }
    }

    private void CancelChatGptSignIn()
    {
        if (_chatGptSignInPhase.Kind != ChatGptSignInPhaseKind.Waiting)
        {
            return;
        }

        _chatGptSignInCancellation?.Cancel();
    }

    private async Task SignOutChatGptAsync()
    {
        if (_chatGptSignInPhase.Kind == ChatGptSignInPhaseKind.Finishing)
        {
            return;
        }

        if (_chatGptUatActive)
        {
            _chatGptUatStorageUnreadable = false;
            _chatGptUatSnapshot = ChatGptSessionSnapshot.Empty;
            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
            return;
        }

        if (_chatGptSignInPhase.Kind == ChatGptSignInPhaseKind.Waiting)
        {
            _chatGptSignInCancellation?.Cancel();
        }

        var store = EnsureChatGptSessionStore();
        try
        {
            await store.SignOutAsync(_startupCancellation.Token).ConfigureAwait(true);
        }
        catch (ChatGptSessionStorageException)
        {
            PostToLiveWindow(window => window.ShowChatGptSignOutStorageError());
            return;
        }

        SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
        await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
    }

    private async Task RetryChatGptPlanAsync()
    {
        if (_chatGptUatActive)
        {
            if (_chatGptUatSnapshot is not null)
            {
                _chatGptUatSnapshot = _chatGptUatSnapshot with { Block = null };
            }

            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
            return;
        }

        var store = EnsureChatGptSessionStore();
        await store.ClearPlanBlockAsync(_startupCancellation.Token).ConfigureAwait(true);
        await TryReconfigurePolishUnderHoldAsync().ConfigureAwait(true);
    }

    private async Task DismissChatGptRevocationNoticeAsync()
    {
        if (_chatGptUatActive)
        {
            if (_chatGptUatSnapshot is not null)
            {
                _chatGptUatSnapshot = _chatGptUatSnapshot with { LastRevocation = ChatGptRevocationResult.NotNeeded };
            }

            SetChatGptSignInPhase(new ChatGptSignInUiPhase(ChatGptSignInPhaseKind.Idle));
            return;
        }

        var store = EnsureChatGptSessionStore();
        await store.DismissRevocationNoticeAsync(_startupCancellation.Token).ConfigureAwait(true);
    }

    private string? GetOrCreateChatGptHostId()
    {
        try
        {
            var path = ChatGptHostIdFilePath;
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
                {
                    return existing;
                }
            }

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var created = $"urn:uuid:{Guid.NewGuid():D}";
            File.WriteAllText(path, created);
            return created;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private bool DeleteChatGptStoredSessionFiles()
    {
        var deleted = true;
        foreach (var path in new[] { ChatGptSessionFilePath, ChatGptHostIdFilePath })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                deleted = false;
            }
        }

        return deleted;
    }

    private void CancelChatGptAuthProcessing()
    {
        _chatGptSignInCancellation?.Cancel();
    }

    private async Task DisposeChatGptAuthAsync()
    {
        if (_chatGptActiveListener is { } listener)
        {
            _chatGptActiveListener = null;
            await listener.DisposeAsync().ConfigureAwait(true);
        }

        if (_chatGptSessionStore is { } store)
        {
            store.SnapshotChanged -= OnChatGptSessionSnapshotChanged;
            _chatGptSessionStore = null;
            store.Dispose();
        }

        _chatGptOAuthClient?.Dispose();
        _chatGptOAuthClient = null;
        _chatGptIdTokenVerifier?.Dispose();
        _chatGptIdTokenVerifier = null;
        _chatGptSessionStorage?.Dispose();
        _chatGptSessionStorage = null;
        _chatGptSignInGate.Dispose();
    }
}
