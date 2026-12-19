namespace EnviousWispr.Core.Polish;

public enum ChatGptSessionStatus
{
    SignedOut,
    Ready,
    SignedOutByServer,
}

public enum ChatGptPlanBlock
{
    LimitReached,
    NotEligible,
    PlanUseDisabled,
}

public enum ChatGptRevocationResult
{
    NotNeeded,
    Confirmed,
    Unconfirmed,
}

public enum ChatGptSignInPhaseKind
{
    Idle,
    Waiting,
    Finishing,
    DidNotFinish,
}

public enum ChatGptSignInFailureKind
{
    UserCancelled,
    TimedOut,
    DeniedByUser,
    ListenerFailed,
    BrowserFailedToOpen,
    InvalidCallback,
    ClientIdMismatch,
    SavedRegistrationFailed,
    TokenExchangeFailed,
    SessionUnreadable,
    VerificationFailed,
    NetworkError,
    Cancelled,
}

public enum ChatGptTokenAcquireStatus
{
    Ready,
    SignedOut,
    SignedOutByServer,
    PlanBlocked,
    StorageUnreadable,
    TransientFailure,
    RateLimited,
}

public sealed record ChatGptPlanToken(
    string AccessToken,
    string AccountId);

public sealed record ChatGptReturningAccount(
    string ClientId,
    string? Email);

public sealed record ChatGptStoredSession(
    string ClientId,
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiresAt,
    string? AccountId,
    string? Email,
    string? PlanType,
    ChatGptSessionStatus Status,
    ChatGptPlanBlock? Block = null);

public sealed record ChatGptSessionSnapshot(
    ChatGptSessionStatus Status,
    string? AccountId = null,
    string? Email = null,
    string? PlanType = null,
    ChatGptPlanBlock? Block = null,
    ChatGptReturningAccount? ReturningAccount = null,
    ChatGptRevocationResult LastRevocation = ChatGptRevocationResult.NotNeeded)
{
    public static ChatGptSessionSnapshot Empty { get; } = new(ChatGptSessionStatus.SignedOut);
}

public sealed record ChatGptTokenAcquireResult(
    ChatGptTokenAcquireStatus Status,
    ChatGptPlanToken? Token = null,
    ChatGptPlanBlock? Block = null);

public sealed class ChatGptSessionStorageException : Exception
{
    public ChatGptSessionStorageException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public interface IChatGptSessionStorage
{
    Task<ChatGptStoredSession?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(ChatGptStoredSession session, CancellationToken cancellationToken = default);

    Task DeleteAsync(CancellationToken cancellationToken = default);
}

public interface IChatGptSessionTokenSource
{
    ChatGptSessionSnapshot CurrentSnapshot { get; }

    Task<ChatGptTokenAcquireResult> AcquireAccessTokenAsync(CancellationToken cancellationToken = default);

    Task<ChatGptTokenAcquireResult> RefreshAccessTokenAsync(
        string failedAccessToken,
        CancellationToken cancellationToken = default);

    Task RecordPlanBlockAsync(ChatGptPlanBlock block, CancellationToken cancellationToken = default);
}
