namespace EnviousWispr.Core.Learning;

public enum LearnUserNoResult
{
    Watching,
    Blocked,
}

public readonly record struct LearnMemoryMutation<T>(bool Committed, T? Value);

public static class LearnMemoryMutation
{
    public static LearnMemoryMutation<T> Commit<T>(T value) => new(true, value);

    public static LearnMemoryMutation<T> NotRemembered<T>() => new(false, default);
}

public sealed record LearnMemoryEntry(
    int JudgeRefusals,
    int UserNos,
    bool Blocked,
    DateTimeOffset LastSeen,
    IReadOnlyList<string>? Display = null);

public sealed record LearnBlockedPair(
    string Key,
    string Heard,
    string Fixed);

public sealed record LearnUnblockToken(
    string Key,
    LearnMemoryEntry Entry,
    string? StoreFileId);

public readonly record struct LookAlikeWitnessBaseline(
    DateTimeOffset BookedAt,
    DateTimeOffset BookedCutoff,
    string? StoreFileId,
    long ForgetEpoch,
    bool StoreVerified,
    long BookedRevision = 0);

public interface ILearnMemoryStore
{
    event Action? Changed;

    long ForgetEpoch { get; }

    bool IsVerified { get; }

    bool IsRepeat(string pairKey);

    bool IsBlocked(string pairKey);

    IReadOnlySet<string> BlockedKeys { get; }

    IReadOnlyList<LearnBlockedPair> BlockedPairs { get; }

    int BlockedCount { get; }

    bool HasStoredMemory { get; }

    LearnMemoryMutation<bool> RecordJudgeRefusal(string pairKey);

    LearnMemoryMutation<LearnUserNoResult> RecordUndo(
        string pairKey,
        string? heardDisplay = null,
        string? fixedDisplay = null);

    LearnMemoryMutation<LearnUnblockToken?> RemoveBlocked(string pairKey);

    LearnMemoryMutation<bool> RestoreBlocked(LearnUnblockToken token);

    bool IsRestorable(LearnUnblockToken token);

    LookAlikeWitnessBaseline CaptureWitnessBaseline();

    string? FindLookAlikeWitness(
        string original,
        string corrected,
        LookAlikeWitnessBaseline baseline);

    bool ForgetAll();

    IReadOnlyDictionary<string, LearnMemoryEntry> ExportEntries();

    bool ImportEntries(IReadOnlyDictionary<string, LearnMemoryEntry> entries);
}
