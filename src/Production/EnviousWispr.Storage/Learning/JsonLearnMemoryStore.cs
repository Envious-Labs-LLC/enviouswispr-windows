using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.Learning;

namespace EnviousWispr.Services.Learning;

/// <summary>
/// Companion file store (<c>learn-memory.json</c>) tracking judge refusals and user rejections
/// for the Self-Learning Dictionary. Outlives deleted dictionary entries and isolates failures
/// cleanly from <c>settings.json</c>.
/// </summary>
public sealed class JsonLearnMemoryStore : ILearnMemoryStore
{
    public const int CurrentVersion = 1;
    public const int UnblockedCap = 2_000;
    public const int BlockedCap = 10_000;
    public static readonly TimeSpan UnblockedLifetime = TimeSpan.FromDays(90);
    public const string FileName = "learn-memory.json";
    private const string CorruptedMarker = ".corrupted-";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed record StoreFile(
        int Version,
        Dictionary<string, LearnMemoryEntry> Pairs,
        string? FileId = null);

    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

    private sealed record WitnessCandidate(
        string Key,
        LookAlikeMisheard.Prepared Prepared,
        LearnMemoryEntry Entry);

    private readonly string _filePath;
    private readonly string _lockPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _inProcessLock = new();
    private Dictionary<string, LearnMemoryEntry> _pairs = new(StringComparer.Ordinal);
    private Dictionary<string, List<WitnessCandidate>> _witnessBuckets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _mutationRevisionByKey = new(StringComparer.Ordinal);
    private string? _fileId;
    private long _revision;
    private long _forgetEpoch;
    private bool _isVerified = true;
    private FileStamp? _stamp;

    public JsonLearnMemoryStore(string filePath, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _lockPath = _filePath + ".lock";
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        PrepareDirectory();
    }

    public event Action? Changed;

    public string FilePath => _filePath;

    public long ForgetEpoch
    {
        get
        {
            lock (_inProcessLock)
            {
                return _forgetEpoch;
            }
        }
    }

    public bool IsVerified
    {
        get
        {
            lock (_inProcessLock)
            {
                return _isVerified;
            }
        }
    }

    public bool IsRepeat(string pairKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            return _pairs.TryGetValue(pairKey, out var entry) &&
                   entry.JudgeRefusals >= 1 &&
                   !entry.Blocked;
        }
    }

    public bool IsBlocked(string pairKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            return _pairs.TryGetValue(pairKey, out var entry) && entry.Blocked;
        }
    }

    public IReadOnlySet<string> BlockedKeys
    {
        get
        {
            lock (_inProcessLock)
            {
                RefreshIfChanged();
                return _pairs
                    .Where(kv => kv.Value.Blocked)
                    .Select(kv => kv.Key)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
    }

    public IReadOnlyList<LearnBlockedPair> BlockedPairs
    {
        get
        {
            lock (_inProcessLock)
            {
                RefreshIfChanged();
                var pairs = new List<LearnBlockedPair>();
                foreach (var (key, entry) in _pairs
                    .Where(kv => kv.Value.Blocked)
                    .OrderByDescending(kv => kv.Value.LastSeen)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (entry.Display is { Count: 2 } shown &&
                        !string.IsNullOrWhiteSpace(shown[0]) &&
                        !string.IsNullOrWhiteSpace(shown[1]))
                    {
                        pairs.Add(new LearnBlockedPair(key, shown[0], shown[1]));
                    }
                    else if (CorrectionPairKey.TryParse(key, out var original, out var corrected))
                    {
                        pairs.Add(new LearnBlockedPair(key, original, corrected));
                    }
                }

                return pairs;
            }
        }
    }

    public int BlockedCount
    {
        get
        {
            lock (_inProcessLock)
            {
                RefreshIfChanged();
                return _pairs.Values.Count(entry => entry.Blocked);
            }
        }
    }

    public bool HasStoredMemory
    {
        get
        {
            lock (_inProcessLock)
            {
                RefreshIfChanged();
                if (_pairs.Count > 0)
                {
                    return true;
                }

                try
                {
                    return GetCorruptedCopies().Length > 0;
                }
                catch (Exception exception) when (IsStorageException(exception))
                {
                    return true;
                }
            }
        }
    }

    public LearnMemoryEntry? GetEntry(string pairKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            return _pairs.TryGetValue(pairKey, out var entry) ? entry : null;
        }
    }

    public LearnMemoryMutation<bool> RecordJudgeRefusal(string pairKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        var at = _clock();
        return Transact(pairs =>
        {
            var entry = pairs.TryGetValue(pairKey, out var existing)
                ? existing with { JudgeRefusals = Math.Max(1, existing.JudgeRefusals), LastSeen = at }
                : new LearnMemoryEntry(JudgeRefusals: 1, UserNos: 0, Blocked: false, LastSeen: at);
            pairs[pairKey] = entry;
            return (true, true);
        });
    }

    public LearnMemoryMutation<LearnUserNoResult> RecordUndo(
        string pairKey,
        string? heardDisplay = null,
        string? fixedDisplay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        var at = _clock();
        IReadOnlyList<string>? display =
            !string.IsNullOrWhiteSpace(heardDisplay) && !string.IsNullOrWhiteSpace(fixedDisplay)
                ? [heardDisplay.Trim(), fixedDisplay.Trim()]
                : null;
        return Transact(pairs =>
        {
            var existing = pairs.TryGetValue(pairKey, out var found)
                ? found
                : new LearnMemoryEntry(JudgeRefusals: 0, UserNos: 0, Blocked: false, LastSeen: at);
            var effectiveDisplay = display ?? existing.Display;
            if (existing.Blocked)
            {
                if (effectiveDisplay is not null && !DisplayEquals(existing.Display, effectiveDisplay))
                {
                    pairs[pairKey] = existing with { Display = effectiveDisplay };
                }

                return (true, LearnUserNoResult.Blocked);
            }

            var nextNos = existing.UserNos + 1;
            var blockNow = nextNos >= 2;
            if (blockNow && pairs.Values.Count(e => e.Blocked) >= BlockedCap)
            {
                return (false, default);
            }

            pairs[pairKey] = new LearnMemoryEntry(
                existing.JudgeRefusals,
                nextNos,
                blockNow,
                at,
                effectiveDisplay);
            return (true, blockNow ? LearnUserNoResult.Blocked : LearnUserNoResult.Watching);
        });
    }

    public LearnMemoryMutation<LearnUnblockToken?> RemoveBlocked(string pairKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairKey);
        LearnMemoryMutation<LearnUnblockToken?> outcome;
        var changed = false;
        lock (_inProcessLock)
        {
            try
            {
                PrepareDirectory();
                using var fileLock = AcquireExclusiveLock();
                if (fileLock is null)
                {
                    outcome = LearnMemoryMutation.NotRemembered<LearnUnblockToken?>();
                }
                else
                {
                    var (fresh, existingFileId) = LoadWhileLocked(repairUnreadable: true);
                    if (!fresh.TryGetValue(pairKey, out var existing) || !existing.Blocked)
                    {
                        AdoptInMemoryLocked(fresh, existingFileId, ReadStamp(), verified: true);
                        outcome = LearnMemoryMutation.Commit<LearnUnblockToken?>(null);
                    }
                    else
                    {
                        var removed = fresh.Remove(pairKey);
                        if (!removed)
                        {
                            outcome = LearnMemoryMutation.Commit<LearnUnblockToken?>(null);
                        }
                        else
                        {
                            Prune(fresh, _clock());
                            var nextFileId = existingFileId ?? Guid.NewGuid().ToString("D");
                            WriteAtomically(new StoreFile(CurrentVersion, fresh, nextFileId));
                            AdoptInMemoryLocked(fresh, nextFileId, ReadStamp(), verified: true);
                            changed = true;
                            outcome = LearnMemoryMutation.Commit<LearnUnblockToken?>(
                                new LearnUnblockToken(pairKey, existing, nextFileId));
                        }
                    }
                }
            }
            catch (Exception exception) when (IsStorageException(exception) || exception is JsonException)
            {
                _stamp = null;
                _isVerified = false;
                outcome = LearnMemoryMutation.NotRemembered<LearnUnblockToken?>();
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return outcome;
    }

    public LearnMemoryMutation<bool> RestoreBlocked(LearnUnblockToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(token.Key) ||
            !token.Entry.Blocked ||
            string.IsNullOrWhiteSpace(token.StoreFileId))
        {
            return LearnMemoryMutation.Commit(false);
        }

        LearnMemoryMutation<bool> outcome;
        var changed = false;
        lock (_inProcessLock)
        {
            try
            {
                PrepareDirectory();
                using var fileLock = AcquireExclusiveLock();
                if (fileLock is null)
                {
                    outcome = LearnMemoryMutation.NotRemembered<bool>();
                }
                else
                {
                    var (status, loaded, loadedFileId) = TryRead();
                    if (status != ReadStatus.Loaded ||
                        loaded is null ||
                        !string.Equals(loadedFileId, token.StoreFileId, StringComparison.Ordinal) ||
                        loaded.ContainsKey(token.Key) ||
                        loaded.Values.Count(e => e.Blocked) >= BlockedCap)
                    {
                        if (status == ReadStatus.Absent)
                        {
                            AdoptInMemoryLocked(
                                new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal),
                                fileId: null,
                                ReadStamp(),
                                verified: true);
                        }
                        else if (status == ReadStatus.Unreadable)
                        {
                            _isVerified = false;
                            _stamp = null;
                        }

                        outcome = LearnMemoryMutation.Commit(false);
                    }
                        else
                        {
                            Prune(loaded, _clock());
                            loaded[token.Key] = token.Entry;
                            WriteAtomically(new StoreFile(CurrentVersion, loaded, loadedFileId));
                            RecordInMemoryRevisionsLocked(loaded);
                            AdoptInMemoryLocked(loaded, loadedFileId, ReadStamp(), verified: true);
                            changed = true;
                            outcome = LearnMemoryMutation.Commit(true);
                        }
                }
            }
            catch (Exception exception) when (IsStorageException(exception) || exception is JsonException)
            {
                _stamp = null;
                _isVerified = false;
                outcome = LearnMemoryMutation.NotRemembered<bool>();
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return outcome;
    }

    public bool IsRestorable(LearnUnblockToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(token.Key) || string.IsNullOrWhiteSpace(token.StoreFileId))
        {
            return false;
        }

        lock (_inProcessLock)
        {
            RefreshIfChanged();
            return _isVerified &&
                   string.Equals(_fileId, token.StoreFileId, StringComparison.Ordinal) &&
                   !_pairs.ContainsKey(token.Key);
        }
    }

    public LookAlikeWitnessBaseline CaptureWitnessBaseline()
    {
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            var at = _clock();
            return new LookAlikeWitnessBaseline(
                at,
                at.Subtract(UnblockedLifetime),
                _fileId,
                _forgetEpoch,
                _isVerified,
                _revision);
        }
    }

    public string? FindLookAlikeWitness(
        string original,
        string corrected,
        LookAlikeWitnessBaseline baseline)
    {
        if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(corrected))
        {
            return null;
        }

        var origPrepared = LookAlikeMisheard.TryPrepare(original);
        var normCorrected = CorrectionPairKey.Normalise(corrected);
        if (origPrepared is null || string.IsNullOrEmpty(normCorrected))
        {
            return null;
        }

        var exactPairKey = CorrectionPairKey.Make(original, corrected);
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            if (!_isVerified ||
                !baseline.StoreVerified ||
                baseline.ForgetEpoch != _forgetEpoch ||
                (baseline.StoreFileId is not null &&
                 !string.Equals(_fileId, baseline.StoreFileId, StringComparison.Ordinal)))
            {
                return null;
            }

            if (!_witnessBuckets.TryGetValue(normCorrected, out var candidates) || candidates.Count == 0)
            {
                return null;
            }

            var liveCutoff = _clock().Subtract(UnblockedLifetime);
            var effectiveCutoff = baseline.BookedCutoff > liveCutoff ? baseline.BookedCutoff : liveCutoff;
            var checkedCount = 0;
            foreach (var candidate in candidates)
            {
                if (string.Equals(candidate.Key, exactPairKey, StringComparison.Ordinal))
                {
                    continue;
                }

                var entry = candidate.Entry;
                if (entry.LastSeen > baseline.BookedAt ||
                    (_mutationRevisionByKey.TryGetValue(candidate.Key, out var mutRev) &&
                     mutRev > baseline.BookedRevision))
                {
                    continue;
                }

                var eligible = entry.Blocked ||
                    ((entry.JudgeRefusals >= 1 || entry.UserNos >= 1) && entry.LastSeen >= effectiveCutoff);
                if (!eligible)
                {
                    continue;
                }

                if (checkedCount >= LookAlikeMisheard.ComparisonBudget)
                {
                    break;
                }

                checkedCount++;
                if (LookAlikeMisheard.IsLookAlike(origPrepared.Value, candidate.Prepared))
                {
                    return candidate.Key;
                }
            }

            return null;
        }
    }

    public IReadOnlyDictionary<string, LearnMemoryEntry> ExportEntries()
    {
        lock (_inProcessLock)
        {
            RefreshIfChanged();
            return new Dictionary<string, LearnMemoryEntry>(_pairs, StringComparer.Ordinal);
        }
    }

    public bool ImportEntries(IReadOnlyDictionary<string, LearnMemoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return false;
        }

        var mutation = Transact(pairs =>
        {
            var changed = false;
            foreach (var (rawKey, incoming) in entries)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawKey.Length > 512 || incoming is null)
                {
                    continue;
                }

                var existing = pairs.GetValueOrDefault(rawKey);
                var refusals = Math.Max(existing?.JudgeRefusals ?? 0, Math.Max(0, incoming.JudgeRefusals));
                var userNos = Math.Max(existing?.UserNos ?? 0, Math.Max(0, incoming.UserNos));
                var blocked = (existing?.Blocked ?? false) || incoming.Blocked || userNos >= 2;
                if (blocked && !(existing?.Blocked ?? false) && pairs.Values.Count(e => e.Blocked) >= BlockedCap)
                {
                    continue;
                }

                var lastSeen = existing is not null && existing.LastSeen > incoming.LastSeen
                    ? existing.LastSeen
                    : incoming.LastSeen;
                var display = incoming.Display ?? existing?.Display;
                var merged = new LearnMemoryEntry(refusals, userNos, blocked, lastSeen, display);
                if (existing != merged)
                {
                    pairs[rawKey] = merged;
                    changed = true;
                }
            }

            return (changed, changed);
        });

        return mutation.Committed && mutation.Value;
    }

    public bool ForgetAll()
    {
        var erased = false;
        lock (_inProcessLock)
        {
            _forgetEpoch++;
            try
            {
                using var fileLock = AcquireExclusiveLock();
                if (fileLock is null)
                {
                    _stamp = null;
                    _isVerified = false;
                    return false;
                }

                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }

                foreach (var copy in GetCorruptedCopies())
                {
                    File.Delete(copy);
                }

                erased = !File.Exists(_filePath) && GetCorruptedCopies().Length == 0;
                if (erased)
                {
                    _mutationRevisionByKey.Clear();
                    _revision++;
                    AdoptInMemoryLocked(
                        new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal),
                        fileId: null,
                        new FileStamp(false, 0, 0),
                        verified: true);
                }
                else
                {
                    _stamp = null;
                    _isVerified = false;
                }
            }
            catch (Exception exception) when (IsStorageException(exception))
            {
                _stamp = null;
                _isVerified = false;
                erased = false;
            }
        }

        Changed?.Invoke();
        return erased;
    }

    private LearnMemoryMutation<T> Transact<T>(Func<Dictionary<string, LearnMemoryEntry>, (bool Accepted, T Value)> apply)
    {
        LearnMemoryMutation<T> outcome;
        lock (_inProcessLock)
        {
            outcome = LockedTransact(apply);
        }

        if (outcome.Committed)
        {
            Changed?.Invoke();
        }

        return outcome;
    }

    private LearnMemoryMutation<T> LockedTransact<T>(Func<Dictionary<string, LearnMemoryEntry>, (bool Accepted, T Value)> apply)
    {
        try
        {
            PrepareDirectory();
            using var fileLock = AcquireExclusiveLock();
            if (fileLock is null)
            {
                return LearnMemoryMutation.NotRemembered<T>();
            }

            var (fresh, existingFileId) = LoadWhileLocked(repairUnreadable: true);
            var (accepted, value) = apply(fresh);
            if (!accepted)
            {
                return LearnMemoryMutation.NotRemembered<T>();
            }

            Prune(fresh, _clock());
            var nextFileId = existingFileId ?? Guid.NewGuid().ToString("D");
            WriteAtomically(new StoreFile(CurrentVersion, fresh, nextFileId));
            RecordInMemoryRevisionsLocked(fresh);
            AdoptInMemoryLocked(fresh, nextFileId, ReadStamp(), verified: true);
            return LearnMemoryMutation.Commit(value);
        }
        catch (Exception exception) when (IsStorageException(exception) || exception is JsonException)
        {
            _stamp = null;
            _isVerified = false;
            return LearnMemoryMutation.NotRemembered<T>();
        }
    }

    private void RefreshIfChanged()
    {
        var cutoff = _clock().Subtract(UnblockedLifetime);
        if (_pairs.Values.Any(e => !e.Blocked && e.LastSeen < cutoff))
        {
            foreach (var key in _pairs.Where(kv => !kv.Value.Blocked && kv.Value.LastSeen < cutoff).Select(kv => kv.Key).ToArray())
            {
                _pairs.Remove(key);
            }

            RebuildWitnessBucketsLocked();
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = ReadStamp();
            if (_stamp == before)
            {
                return;
            }

            var (status, loaded, loadedFileId) = TryRead();
            if (ReadStamp() != before)
            {
                continue;
            }

            switch (status)
            {
                case ReadStatus.Absent:
                    AdoptInMemoryLocked(
                        new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal),
                        fileId: null,
                        before,
                        verified: true);
                    return;
                case ReadStatus.Loaded:
                    Prune(loaded!, _clock());
                    AdoptInMemoryLocked(loaded!, loadedFileId, before, verified: true);
                    return;
                case ReadStatus.Unreadable:
                    RefreshUnreadableUnderLock();
                    return;
            }
        }

        _stamp = null;
        _isVerified = false;
    }

    private void RefreshUnreadableUnderLock()
    {
        try
        {
            using var fileLock = AcquireExclusiveLock();
            if (fileLock is null)
            {
                AdoptInMemoryLocked(
                    new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal),
                    fileId: null,
                    stamp: null,
                    verified: false);
                return;
            }

            var (pairs, fileId) = LoadWhileLocked(repairUnreadable: true);
            AdoptInMemoryLocked(pairs, fileId, ReadStamp(), verified: true);
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
            AdoptInMemoryLocked(
                new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal),
                fileId: null,
                stamp: null,
                verified: false);
        }
    }

    private (Dictionary<string, LearnMemoryEntry> Pairs, string? FileId) LoadWhileLocked(bool repairUnreadable)
    {
        var (status, loaded, loadedFileId) = TryRead();
        switch (status)
        {
            case ReadStatus.Absent:
                return (new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal), null);
            case ReadStatus.Loaded:
                Prune(loaded!, _clock());
                return (loaded!, loadedFileId);
            default:
                if (repairUnreadable)
                {
                    MoveAsideCorrupted();
                }

                return (new Dictionary<string, LearnMemoryEntry>(StringComparer.Ordinal), null);
        }
    }

    private enum ReadStatus
    {
        Absent,
        Loaded,
        Unreadable,
    }

    private (ReadStatus Status, Dictionary<string, LearnMemoryEntry>? Pairs, string? FileId) TryRead()
    {
        if (!File.Exists(_filePath))
        {
            return (ReadStatus.Absent, null, null);
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<StoreFile>(json, SerializerOptions);
            if (parsed is null || parsed.Version != CurrentVersion || parsed.Pairs is null)
            {
                return (ReadStatus.Unreadable, null, null);
            }

            return (
                ReadStatus.Loaded,
                new Dictionary<string, LearnMemoryEntry>(parsed.Pairs, StringComparer.Ordinal),
                parsed.FileId);
        }
        catch (Exception exception) when (IsStorageException(exception) || exception is JsonException)
        {
            return (ReadStatus.Unreadable, null, null);
        }
    }

    private void RecordInMemoryRevisionsLocked(Dictionary<string, LearnMemoryEntry> nextPairs)
    {
        var nextRev = ++_revision;
        foreach (var (key, entry) in nextPairs)
        {
            if (!_pairs.TryGetValue(key, out var prev) || !EntriesEqual(prev, entry))
            {
                _mutationRevisionByKey[key] = nextRev;
            }
        }
    }

    private static bool EntriesEqual(LearnMemoryEntry left, LearnMemoryEntry right) =>
        left.JudgeRefusals == right.JudgeRefusals &&
        left.UserNos == right.UserNos &&
        left.Blocked == right.Blocked &&
        left.LastSeen == right.LastSeen &&
        NullableDisplayEquals(left.Display, right.Display);

    private static bool NullableDisplayEquals(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        (left is null && right is null) || DisplayEquals(left, right);

    private void AdoptInMemoryLocked(
        Dictionary<string, LearnMemoryEntry> pairs,
        string? fileId,
        FileStamp? stamp,
        bool verified)
    {
        _pairs = pairs;
        _fileId = fileId;
        _stamp = stamp;
        _isVerified = verified;
        RebuildWitnessBucketsLocked();
    }

    private void RebuildWitnessBucketsLocked()
    {
        var buckets = new Dictionary<string, List<WitnessCandidate>>(StringComparer.Ordinal);
        foreach (var (key, entry) in _pairs)
        {
            if (!entry.Blocked && entry.JudgeRefusals < 1 && entry.UserNos < 1)
            {
                continue;
            }

            if (!CorrectionPairKey.TryParse(key, out var original, out var corrected))
            {
                continue;
            }

            var prepared = LookAlikeMisheard.TryPrepare(original);
            if (prepared is null)
            {
                continue;
            }

            if (!buckets.TryGetValue(corrected, out var list))
            {
                list = [];
                buckets[corrected] = list;
            }

            list.Add(new WitnessCandidate(key, prepared.Value, entry));
        }

        foreach (var list in buckets.Values)
        {
            list.Sort(static (left, right) =>
            {
                var dateCmp = right.Entry.LastSeen.CompareTo(left.Entry.LastSeen);
                return dateCmp != 0 ? dateCmp : StringComparer.Ordinal.Compare(left.Key, right.Key);
            });
        }

        _witnessBuckets = buckets;
    }

    private static bool DisplayEquals(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        left is { Count: 2 } &&
        right is { Count: 2 } &&
        string.Equals(left[0], right[0], StringComparison.Ordinal) &&
        string.Equals(left[1], right[1], StringComparison.Ordinal);

    private void MoveAsideCorrupted()
    {
        try
        {
            foreach (var copy in GetCorruptedCopies())
            {
                try
                {
                    File.Delete(copy);
                }
                catch (Exception exception) when (IsStorageException(exception))
                {
                }
            }

            if (File.Exists(_filePath))
            {
                var dir = Path.GetDirectoryName(_filePath)!;
                var aside = Path.Combine(dir, Path.GetFileName(_filePath) + CorruptedMarker + Guid.NewGuid().ToString("D"));
                File.Move(_filePath, aside);
            }
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
        }
    }

    private string[] GetCorruptedCopies()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        var prefix = Path.GetFileName(_filePath) + CorruptedMarker;
        return Directory.EnumerateFiles(dir, prefix + "*").ToArray();
    }

    private void WriteAtomically(StoreFile file) =>
        AtomicFileWriter.WriteJson(_filePath, file, SerializerOptions, createParentDirectory: false);

    private FileStream? AcquireExclusiveLock()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(5);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
            {
                return null;
            }
        }

        return null;
    }

    private void PrepareDirectory()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
        }
    }

    private FileStamp ReadStamp()
    {
        try
        {
            var info = new FileInfo(_filePath);
            if (!info.Exists)
            {
                return new FileStamp(false, 0, 0);
            }

            return new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception exception) when (IsStorageException(exception))
        {
            return new FileStamp(false, -1, -1);
        }
    }

    public static void Prune(Dictionary<string, LearnMemoryEntry> pairs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        var cutoff = now.Subtract(UnblockedLifetime);
        foreach (var key in pairs.Where(kv => !kv.Value.Blocked && kv.Value.LastSeen < cutoff).Select(kv => kv.Key).ToArray())
        {
            pairs.Remove(key);
        }

        var unblocked = pairs.Where(kv => !kv.Value.Blocked).ToArray();
        if (unblocked.Length <= UnblockedCap)
        {
            return;
        }

        foreach (var victim in unblocked.OrderBy(kv => kv.Value.LastSeen).Take(unblocked.Length - UnblockedCap))
        {
            pairs.Remove(victim.Key);
        }
    }

    private static bool IsStorageException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException;
}
