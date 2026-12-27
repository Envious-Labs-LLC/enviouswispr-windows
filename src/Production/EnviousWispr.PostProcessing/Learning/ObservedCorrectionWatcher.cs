using System.Diagnostics;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.PostProcessing.Learning;

/// <summary>
/// Orchestrates one post-paste edit observation session at a time:
/// guards generation/toggle-off/next-dictation, aligns edits, filters candidates,
/// fast-paths repeat fixes via <see cref="RepeatShapeGuard"/>, invokes the active <see cref="ICorrectionJudge"/>,
/// and forwards accepted fixes to <see cref="ILearnedCorrectionCoordinator"/>.
/// </summary>
public sealed class ObservedCorrectionWatcher
{
    public const int MaxJudgeCallsPerPaste = 2;
    public const int MaxLookAlikeLookupsPerPaste = 2;
    public const double WeakEvidenceThreshold = 0.95;

    private sealed record LookAlikeEvidence(
        LookAlikeWitnessBaseline Baseline,
        long SettleForgetEpoch);

    private sealed record HeldCorrection(
        string PairKey,
        LearnTargetState ExpectedTarget,
        LearnVia Via,
        LookAlikeEvidence? LookAlike = null);

    private sealed class Watch
    {
        public required ulong Generation { get; init; }
        public required PasteCompletedEvent Paste { get; init; }
        public required LookAlikeWitnessBaseline WitnessBaseline { get; init; }
        public required long BookedForgetEpoch { get; init; }
        public CancellationTokenSource JudgeCts { get; } = new();
        public ulong Revision { get; set; }
        public HashSet<string> SettledSnapshots { get; } = new(StringComparer.Ordinal);
        public int SettledBursts { get; set; }
        public int JudgeCalls { get; set; }
        public int LookAlikeLookups { get; set; }
        public HashSet<string> SentPairKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> BlockedSeenKeys { get; } = new(StringComparer.Ordinal);
        public List<HeldCorrection> WeakHeld { get; } = [];
        public HashSet<string> WeakRefusedKeys { get; } = new(StringComparer.Ordinal);
        public string? StrongRegion { get; set; }
        public ulong StrongRevision { get; set; }
        public bool Ended { get; set; }
        public bool Cancelled { get; set; }
        public bool IsLive => !Ended && !Cancelled;

        public void CancelJudge()
        {
            try
            {
                JudgeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private readonly Func<bool> _isLearnFromEditsOn;
    private readonly Func<ICorrectionJudge?> _selectJudge;
    private readonly IPastedRegionObserver _observer;
    private readonly Func<IReadOnlyList<CustomWordEntry>> _userWords;
    private readonly Func<IReadOnlyList<CustomWordEntry>> _packTerms;
    private readonly ILearnedCorrectionCoordinator _coordinator;
    private readonly ILearnMemoryStore _memory;
    private readonly IAppLogger? _logger;
    private readonly object _sync = new();

    private Watch? _watch;
    private ulong _generation;

    public ObservedCorrectionWatcher(
        Func<bool> isLearnFromEditsOn,
        Func<ICorrectionJudge?> selectJudge,
        IPastedRegionObserver observer,
        Func<IReadOnlyList<CustomWordEntry>> userWords,
        Func<IReadOnlyList<CustomWordEntry>> packTerms,
        ILearnedCorrectionCoordinator coordinator,
        ILearnMemoryStore memory,
        IAppLogger? logger = null)
    {
        _isLearnFromEditsOn = isLearnFromEditsOn ?? throw new ArgumentNullException(nameof(isLearnFromEditsOn));
        _selectJudge = selectJudge ?? throw new ArgumentNullException(nameof(selectJudge));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _userWords = userWords ?? throw new ArgumentNullException(nameof(userWords));
        _packTerms = packTerms ?? throw new ArgumentNullException(nameof(packTerms));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _logger = logger;
    }

    public bool IsWatching
    {
        get
        {
            lock (_sync)
            {
                return _watch?.IsLive ?? false;
            }
        }
    }

    internal int WeakHeldCount
    {
        get
        {
            lock (_sync)
            {
                return _watch?.WeakHeld.Count ?? 0;
            }
        }
    }

    public void OnPasteCompleted(PasteCompletedEvent paste)
    {
        ArgumentNullException.ThrowIfNull(paste);

        if (!_isLearnFromEditsOn())
        {
            Log(AppEventCode.LearnSkipped);
            return;
        }

        ulong gen;
        lock (_sync)
        {
            if (_watch?.IsLive == true)
            {
                Log(AppEventCode.LearnSkipped);
                return;
            }

            _generation++;
            gen = _generation;
            _watch = new Watch
            {
                Generation = gen,
                Paste = paste,
                WitnessBaseline = _memory.CaptureWitnessBaseline(),
                BookedForgetEpoch = _memory.ForgetEpoch,
            };
        }

        _ = Task.Run(() => BeginAsync(gen));
    }

    public void OnRecordingStarted()
    {
        Watch? liveWatch;
        lock (_sync)
        {
            liveWatch = _watch;
            if (liveWatch is null || liveWatch.Cancelled || liveWatch.Ended)
            {
                return;
            }
        }

        if (_observer.IsObserving)
        {
            _observer.Finish(PastedRegionEndReason.NextDictationStarted);
            return;
        }

        lock (_sync)
        {
            if (_watch is { } w && w.Generation == liveWatch.Generation && !w.Ended)
            {
                w.Cancelled = true;
                w.CancelJudge();
            }
        }

        _observer.CancelObservation();
        Log(AppEventCode.LearnObservationEnded);
    }

    public void OnLearnFromEditsChanged(bool isOn)
    {
        if (isOn)
        {
            return;
        }

        ulong? gen = null;
        lock (_sync)
        {
            if (_watch is not null)
            {
                gen = _watch.Generation;
            }
        }

        if (gen is { } g)
        {
            CancelForToggleOff(g);
        }
    }

    private async Task BeginAsync(ulong gen)
    {
        try
        {
            Watch? w;
            lock (_sync)
            {
                w = _watch;
                if (w is null || w.Generation != gen || !w.IsLive)
                {
                    return;
                }
            }

            if (!_isLearnFromEditsOn())
            {
                Skip(gen);
                return;
            }

            var judge = _selectJudge();
            if (judge is null)
            {
                Skip(gen);
                return;
            }

            var caps = await judge.GetCapabilitiesAsync().ConfigureAwait(false);
            if (!caps.CanRunOnThisDevice)
            {
                Skip(gen);
                return;
            }

            lock (_sync)
            {
                if (_watch is null || _watch.Generation != gen || !_watch.IsLive)
                {
                    return;
                }
            }

            if (!_isLearnFromEditsOn())
            {
                Skip(gen);
                return;
            }

            await _observer.StartObservationAsync(
                w.Paste,
                ev => HandleObserverEvent(ev, gen, judge),
                _ => Skip(gen)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            Skip(gen);
        }
    }

    private void Skip(ulong gen)
    {
        lock (_sync)
        {
            if (_watch?.Generation != gen)
            {
                return;
            }

            _watch.Cancelled = true;
            _watch.CancelJudge();
            _watch = null;
        }

        Log(AppEventCode.LearnSkipped);
    }

    private void CancelForToggleOff(ulong gen)
    {
        var shouldLog = false;
        lock (_sync)
        {
            if (_watch is null || _watch.Generation != gen || _watch.Cancelled)
            {
                return;
            }

            _watch.Cancelled = true;
            _watch.CancelJudge();
            if (!_watch.Ended)
            {
                shouldLog = true;
            }
        }

        if (shouldLog)
        {
            _observer.CancelObservation();
            Log(AppEventCode.LearnSkipped);
        }
    }

    private void HandleObserverEvent(PastedRegionEvent ev, ulong gen, ICorrectionJudge judge)
    {
        if (!_isLearnFromEditsOn())
        {
            CancelForToggleOff(gen);
            return;
        }

        switch (ev)
        {
            case PastedRegionEvent.Changed:
                lock (_sync)
                {
                    if (_watch is not null && _watch.Generation == gen && _watch.IsLive)
                    {
                        _watch.Revision++;
                        _watch.StrongRegion = null;
                    }
                }

                break;

            case PastedRegionEvent.Settled settled:
                HandleSettled(settled.Region, settled.Evidence, gen, judge);
                break;

            case PastedRegionEvent.Ended:
                var emitEnd = false;
                lock (_sync)
                {
                    if (_watch is not null && _watch.Generation == gen && !_watch.Ended)
                    {
                        _watch.Ended = true;
                        emitEnd = true;
                    }
                }

                if (emitEnd)
                {
                    Log(AppEventCode.LearnObservationEnded);
                }

                break;
        }
    }

    private void HandleSettled(string region, SettleEvidence evidence, ulong gen, ICorrectionJudge judge)
    {
        PasteCompletedEvent paste = null!;
        ulong revision = 0;
        bool judgeable = false;
        bool alreadySettledSnapshot = false;
        List<(string Original, string Replacement, LearnTargetState Target, LearnVia Via, LookAlikeEvidence? LookAlike)>? weakSaves = null;
        ulong weakGen = 0;
        ulong weakRevision = 0;

        lock (_sync)
        {
            if (_watch is null || _watch.Generation != gen || !_watch.IsLive)
            {
                return;
            }

            if (evidence == SettleEvidence.Strong)
            {
                if (_watch.WeakHeld.Count > 0 || _watch.WeakRefusedKeys.Count > 0)
                {
                    weakSaves = ReleaseWeakHeldLocked(_watch, region);
                    weakGen = _watch.Generation;
                    weakRevision = _watch.Revision;
                }

                if (_watch.SettledSnapshots.Contains(region))
                {
                    _watch.StrongRegion = region;
                    _watch.StrongRevision = _watch.Revision;
                    alreadySettledSnapshot = true;
                }
            }

            if (!alreadySettledSnapshot)
            {
                if (!_watch.SettledSnapshots.Add(region))
                {
                    alreadySettledSnapshot = true;
                }
                else
                {
                    judgeable = _watch.SettledBursts < MaxJudgeCallsPerPaste;
                    if (judgeable)
                    {
                        _watch.SettledBursts++;
                    }

                    paste = _watch.Paste;
                    revision = _watch.Revision;
                }
            }
        }

        if (weakSaves is { Count: > 0 })
        {
            foreach (var save in weakSaves)
            {
                TriggerSave(save.Original, save.Replacement, save.Target, save.Via, weakGen, weakRevision, save.LookAlike);
            }
        }

        if (alreadySettledSnapshot)
        {
            return;
        }

        var alignment = EditAlignment.Align(paste.PastedText, region);
        if (alignment.LimitExceeded || alignment.Runs.Count == 0)
        {
            return;
        }

        var inputs = new CorrectionCandidateFilter.Inputs(
            _userWords(),
            _packTerms(),
            _memory.BlockedKeys,
            paste.LanguageCode);
        var filtered = CorrectionCandidateFilter.Filter(alignment.Runs, inputs);

        var judgedPool = new List<CorrectionCandidateFilter.Filtered>();
        var immediateSaves = new List<(CorrectionCandidateFilter.Filtered Filter, LearnTargetState Target, LearnVia Via, LookAlikeEvidence? LookAlike)>();
        var lookAlikeCache = new Dictionary<string, LookAlikeEvidence?>(StringComparer.Ordinal);

        lock (_sync)
        {
            if (_watch is null || _watch.Generation != gen || !_watch.IsLive || _watch.Revision != revision)
            {
                return;
            }

            var currentForgetEpoch = _memory.ForgetEpoch;
            var baseline = _watch.BookedForgetEpoch == currentForgetEpoch && _memory.IsVerified
                ? _watch.WitnessBaseline
                : (LookAlikeWitnessBaseline?)null;

            foreach (var item in filtered)
            {
                if (_watch.SentPairKeys.Contains(item.PairKey))
                {
                    continue;
                }

                if (item.Disposition is CorrectionCandidateFilter.Disposition.Ineligible(CorrectionCandidateFilter.IneligibleReason.BlockedByUser))
                {
                    if (_watch.BlockedSeenKeys.Add(item.PairKey))
                    {
                        Log(AppEventCode.LearnBlockedSeen);
                    }

                    continue;
                }

                if (item.Disposition is CorrectionCandidateFilter.Disposition.Candidate(var target))
                {
                    // Which marks an address has is not a matter of opinion, so no judge is asked. Ref: #748.
                    if (SavedEmailAddresses.IsMarkRepair(item.Run.CoreOriginal, item.Run.CoreReplacement))
                    {
                        _watch.SentPairKeys.Add(item.PairKey);
                        if (target is LearnTargetState.ExistingWord &&
                            SavedEmailAddresses.IsReadByAddressPass(item.Run.CoreOriginal, item.Run.CoreReplacement))
                        {
                            // Saved already, and the address pass writes this form from the saved address itself.
                        }
                        else if (evidence == SettleEvidence.Strong)
                        {
                            immediateSaves.Add((item, target, LearnVia.Judge, null));
                        }
                        else
                        {
                            _watch.WeakHeld.Add(new HeldCorrection(item.PairKey, target, LearnVia.Judge));
                        }

                        continue;
                    }

                    var isExactRepeat = _memory.IsRepeat(item.PairKey);
                    var canCheckLookAlike = !isExactRepeat &&
                        baseline.HasValue &&
                        (_watch.LookAlikeLookups < MaxLookAlikeLookupsPerPaste || lookAlikeCache.ContainsKey(item.PairKey));

                    if ((isExactRepeat || canCheckLookAlike) &&
                        RepeatShapeGuard.Passes(item.Run.CoreReplacement, item.Run.OriginalStart, paste.PastedText))
                    {
                        if (isExactRepeat)
                        {
                            _watch.SentPairKeys.Add(item.PairKey);
                            if (evidence == SettleEvidence.Strong)
                            {
                                immediateSaves.Add((item, target, LearnVia.Repeat, null));
                            }
                            else
                            {
                                _watch.WeakHeld.Add(new HeldCorrection(item.PairKey, target, LearnVia.Repeat));
                            }

                            continue;
                        }

                        if (!lookAlikeCache.TryGetValue(item.PairKey, out var cachedEvidence))
                        {
                            _watch.LookAlikeLookups++;
                            var candidateEvidence = new LookAlikeEvidence(baseline!.Value, currentForgetEpoch);
                            cachedEvidence = _memory.FindLookAlikeWitness(
                                item.Run.CoreOriginal,
                                item.Run.CoreReplacement,
                                candidateEvidence.Baseline) is not null
                                ? candidateEvidence
                                : null;
                            lookAlikeCache[item.PairKey] = cachedEvidence;
                        }

                        if (cachedEvidence is not null)
                        {
                            _watch.SentPairKeys.Add(item.PairKey);
                            if (evidence == SettleEvidence.Strong)
                            {
                                immediateSaves.Add((item, target, LearnVia.RepeatLookAlike, cachedEvidence));
                            }
                            else
                            {
                                _watch.WeakHeld.Add(new HeldCorrection(
                                    item.PairKey,
                                    target,
                                    LearnVia.RepeatLookAlike,
                                    cachedEvidence));
                            }

                            continue;
                        }
                    }

                    judgedPool.Add(item);
                }
            }
        }

        foreach (var (item, target, via, lookAlike) in immediateSaves)
        {
            TriggerSave(item.Run.CoreOriginal, item.Run.CoreReplacement, target, via, gen, revision, lookAlike);
        }

        if (!judgeable || judgedPool.Count == 0)
        {
            return;
        }

        var prepared = CorrectionCandidateFilter.Prepare(judgedPool);
        if (prepared.Candidates.Count == 0)
        {
            return;
        }

        CancellationToken judgeToken;
        lock (_sync)
        {
            if (_watch is null || _watch.Generation != gen || !_watch.IsLive ||
                _watch.Revision != revision || _watch.JudgeCalls >= MaxJudgeCallsPerPaste)
            {
                return;
            }

            _watch.JudgeCalls++;
            judgeToken = _watch.JudgeCts.Token;
            foreach (var entry in prepared.ById.Values)
            {
                _watch.SentPairKeys.Add(entry.PairKey);
            }
        }

        var focusRun = prepared.ById[prepared.Candidates[0].Id].Run;
        var context = BuildContextExcerpt(region, focusRun.EditedStart, focusRun.EditedEnd);
        var request = new CorrectionJudgeRequest(prepared.Candidates, context, paste.LanguageCode);
        _ = Task.Run(() => AskJudgeAsync(judge, request, prepared, region, evidence, gen, revision, judgeToken));
    }

    private async Task AskJudgeAsync(
        ICorrectionJudge judge,
        CorrectionJudgeRequest request,
        CorrectionCandidateFilter.Prepared prepared,
        string region,
        SettleEvidence initialEvidence,
        ulong gen,
        ulong revision,
        CancellationToken judgeToken)
    {
        try
        {
            if (!StillWanted(gen, revision) || judgeToken.IsCancellationRequested)
            {
                return;
            }

            var timer = Stopwatch.StartNew();
            var outcome = await judge.JudgeAsync(request, judgeToken).ConfigureAwait(false);
            timer.Stop();
            if (!StillWanted(gen, revision) || judgeToken.IsCancellationRequested)
            {
                return;
            }

            var evidence = initialEvidence;
            lock (_sync)
            {
                if (initialEvidence == SettleEvidence.Weak &&
                    _watch is { } w &&
                    string.Equals(w.StrongRegion, region, StringComparison.Ordinal) &&
                    w.StrongRevision == revision)
                {
                    evidence = SettleEvidence.Strong;
                }
            }

            var diagnosticProvider = outcome is CorrectionJudgeOutcome.Verdict v
                ? DiagnosticProviderIds.FromProviderId(v.ProviderId)
                : null;
            _logger?.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.LearnJudged,
                ElapsedMilliseconds: timer.ElapsedMilliseconds,
                Provider: diagnosticProvider));
            if (outcome is not CorrectionJudgeOutcome.Verdict(var decisions, _))
            {
                return;
            }

            var saves = new List<(string Original, string Replacement, LearnTargetState Target)>();
            lock (_sync)
            {
                if (_watch is null || _watch.Generation != gen || _watch.Cancelled || _watch.Revision != revision)
                {
                    return;
                }

                foreach (var decision in decisions)
                {
                    if (!prepared.ById.TryGetValue(decision.Id, out var filtered) ||
                        filtered.Disposition is not CorrectionCandidateFilter.Disposition.Candidate(var target))
                    {
                        continue;
                    }

                    if (!decision.Verdict.IsVocabularyCorrection())
                    {
                        if (evidence == SettleEvidence.Strong)
                        {
                            _memory.RecordJudgeRefusal(filtered.PairKey);
                        }
                        else
                        {
                            _watch.WeakRefusedKeys.Add(filtered.PairKey);
                        }

                        continue;
                    }

                    if (Accepts(decision, evidence))
                    {
                        saves.Add((filtered.Run.CoreOriginal, filtered.Run.CoreReplacement, target));
                    }
                    else if (evidence == SettleEvidence.Weak)
                    {
                        _watch.WeakHeld.Add(new HeldCorrection(filtered.PairKey, target, LearnVia.Judge));
                    }
                }
            }

            foreach (var (original, replacement, target) in saves)
            {
                if (!StillWanted(gen, revision))
                {
                    return;
                }

                TriggerSave(original, replacement, target, LearnVia.Judge, gen, revision);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private List<(string Original, string Replacement, LearnTargetState Target, LearnVia Via, LookAlikeEvidence? LookAlike)> ReleaseWeakHeldLocked(Watch w, string region)
    {
        var alignment = EditAlignment.Align(w.Paste.PastedText, region);
        var blockedKeys = _memory.BlockedKeys;
        var filtered = CorrectionCandidateFilter.Filter(
            alignment.Runs,
            new CorrectionCandidateFilter.Inputs(_userWords(), _packTerms(), blockedKeys, w.Paste.LanguageCode));

        // Whole changed runs first, then contiguous run subranges / single-word steps bounded
        // by MaxWordsPerSide so a neighbour edit merging into the same run does not hide a held
        // or weak-refused fix (#3101/#5401).
        var current = new Dictionary<string, List<(string Original, string Replacement, int OriginalStart)>>(StringComparer.Ordinal);
        void RecordOccurrence(string key, string original, string corrected, int start)
        {
            if (blockedKeys.Contains(key))
            {
                return;
            }

            if (!current.TryGetValue(key, out var list))
            {
                list = [];
                current[key] = list;
            }

            list.Add((original, corrected, start));
        }

        foreach (var item in filtered)
        {
            RecordOccurrence(item.PairKey, item.Run.CoreOriginal, item.Run.CoreReplacement, item.Run.OriginalStart);
        }

        if (w.WeakHeld.Count > 0 || w.WeakRefusedKeys.Count > 0)
        {
            var trackedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var held in w.WeakHeld)
            {
                trackedKeys.Add(held.PairKey);
            }

            foreach (var refusedKey in w.WeakRefusedKeys)
            {
                trackedKeys.Add(refusedKey);
            }

            var origTokens = new List<string>(EditAlignment.MaxWordsPerSide + 1);
            var editTokens = new List<string>(EditAlignment.MaxWordsPerSide + 1);

            static string JoinPrefix(List<string> tokens, int count) =>
                count == 1
                    ? tokens[0]
                    : string.Join(' ', count == tokens.Count ? tokens : tokens.GetRange(0, count));

            void TryRecordWindow(int origCount, int editCount, int startToken)
            {
                if (origCount == 0 ||
                    editCount == 0 ||
                    origCount > EditAlignment.MaxWordsPerSide ||
                    editCount > EditAlignment.MaxWordsPerSide)
                {
                    return;
                }

                var origSub = JoinPrefix(origTokens, origCount);
                var editSub = JoinPrefix(editTokens, editCount);
                if (EditAlignment.IsCasingOrPunctuationOnly(origSub, editSub))
                {
                    return;
                }

                var (original, corrected) = EditAlignment.LearnCores(origSub, editSub);
                if (original.Length == 0 || corrected.Length == 0)
                {
                    return;
                }

                var key = CorrectionPairKey.Make(original, corrected);
                if (trackedKeys.Contains(key))
                {
                    RecordOccurrence(key, original, corrected, startToken);
                }
            }

            // Scan contiguous non-Match windows over alignment.Steps (bounded by MaxWordsPerSide)
            // so aligned adjacent edits still recover multi-word fixes without cross-pairing
            // abandoned matches against distant insertions.
            var pastedToken = 0;
            for (var i = 0; i < alignment.Steps.Count; i++)
            {
                var startToken = pastedToken;
                var startStep = alignment.Steps[i];
                if (startStep.Original is not null)
                {
                    pastedToken++;
                }

                if (startStep.Kind == EditAlignment.Label.Match)
                {
                    continue;
                }

                origTokens.Clear();
                editTokens.Clear();
                var hasEditKind = false;
                var hasDelete = false;
                var hasInsert = false;

                for (var j = i; j < alignment.Steps.Count; j++)
                {
                    var step = alignment.Steps[j];
                    if (step.Kind == EditAlignment.Label.Match)
                    {
                        break;
                    }

                    var prevOrigCount = origTokens.Count;
                    var prevEditCount = editTokens.Count;
                    if (step.Original is not null)
                    {
                        origTokens.Add(step.Original);
                    }

                    if (step.Edited is not null)
                    {
                        editTokens.Add(step.Edited);
                    }

                    if (origTokens.Count > EditAlignment.MaxWordsPerSide &&
                        editTokens.Count > EditAlignment.MaxWordsPerSide)
                    {
                        break;
                    }

                    switch (step.Kind)
                    {
                        case EditAlignment.Label.Substitute or EditAlignment.Label.Casing:
                            hasEditKind = true;
                            break;
                        case EditAlignment.Label.Delete:
                            hasDelete = true;
                            break;
                        case EditAlignment.Label.Insert:
                            hasInsert = true;
                            break;
                    }

                    if (!hasEditKind && !(hasDelete && hasInsert))
                    {
                        continue;
                    }

                    TryRecordWindow(origTokens.Count, editTokens.Count, startToken);
                    if (j > i &&
                        step.Kind is EditAlignment.Label.Substitute or EditAlignment.Label.Casing &&
                        step.Original is not null &&
                        step.Edited is not null &&
                        !EditAlignment.IsCasingOrPunctuationOnly(step.Original, step.Edited))
                    {
                        TryRecordWindow(origTokens.Count, prevEditCount, startToken);
                        TryRecordWindow(prevOrigCount, editTokens.Count, startToken);
                    }
                }
            }
        }

        foreach (var refusedKey in w.WeakRefusedKeys)
        {
            if (current.ContainsKey(refusedKey))
            {
                _memory.RecordJudgeRefusal(refusedKey);
            }
        }

        w.WeakRefusedKeys.Clear();

        var currentForgetEpoch = _memory.ForgetEpoch;
        var toSave = new List<(string Original, string Replacement, LearnTargetState Target, LearnVia Via, LookAlikeEvidence? LookAlike)>();
        foreach (var held in w.WeakHeld)
        {
            if (!current.TryGetValue(held.PairKey, out var occurrences) || occurrences.Count == 0)
            {
                continue;
            }

            if (held.Via == LearnVia.RepeatLookAlike)
            {
                if (held.LookAlike is not { } lookAlike ||
                    w.BookedForgetEpoch != currentForgetEpoch ||
                    lookAlike.SettleForgetEpoch != currentForgetEpoch)
                {
                    continue;
                }

                foreach (var occ in occurrences)
                {
                    if (RepeatShapeGuard.Passes(occ.Replacement, occ.OriginalStart, w.Paste.PastedText) &&
                        _memory.FindLookAlikeWitness(occ.Original, occ.Replacement, lookAlike.Baseline) is not null)
                    {
                        toSave.Add((occ.Original, occ.Replacement, held.ExpectedTarget, held.Via, lookAlike));
                        break;
                    }
                }

                continue;
            }

            if (held.Via == LearnVia.Judge)
            {
                var first = occurrences[0];
                toSave.Add((first.Original, first.Replacement, held.ExpectedTarget, held.Via, null));
                continue;
            }

            foreach (var occ in occurrences)
            {
                if (RepeatShapeGuard.Passes(occ.Replacement, occ.OriginalStart, w.Paste.PastedText))
                {
                    toSave.Add((occ.Original, occ.Replacement, held.ExpectedTarget, held.Via, null));
                    break;
                }
            }
        }

        w.WeakHeld.Clear();
        return toSave;
    }

    private void TriggerSave(
        string original,
        string corrected,
        LearnTargetState expectedTarget,
        LearnVia via,
        ulong gen,
        ulong revision,
        LookAlikeEvidence? lookAlike = null)
    {
        _ = Task.Run(async () =>
        {
            var outcome = await _coordinator.LearnAsync(
                original,
                corrected,
                expectedTarget,
                via,
                stillWanted: () => StillWantedForSave(gen, revision, lookAlike, original, corrected)).ConfigureAwait(false);
            if (outcome is LearnedCorrectionOutcome.Blocked)
            {
                var pairKey = CorrectionPairKey.Make(original, corrected);
                var emit = false;
                lock (_sync)
                {
                    if (_watch?.Generation == gen && _watch.BlockedSeenKeys.Add(pairKey))
                    {
                        emit = true;
                    }
                }

                if (emit)
                {
                    Log(AppEventCode.LearnBlockedSeen);
                }
            }
        });
    }

    private bool StillWantedForSave(
        ulong gen,
        ulong revision,
        LookAlikeEvidence? lookAlike,
        string original,
        string corrected)
    {
        if (!StillWanted(gen, revision))
        {
            return false;
        }

        if (lookAlike is null)
        {
            return true;
        }

        return _memory.ForgetEpoch == lookAlike.SettleForgetEpoch &&
               _memory.FindLookAlikeWitness(original, corrected, lookAlike.Baseline) is not null;
    }

    private bool StillWanted(ulong gen, ulong revision)
    {
        if (!_isLearnFromEditsOn())
        {
            return false;
        }

        lock (_sync)
        {
            return _watch is not null &&
                   _watch.Generation == gen &&
                   !_watch.Cancelled &&
                   _watch.Revision == revision;
        }
    }

    public static bool Accepts(CorrectionJudgeDecision decision, SettleEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (!decision.Verdict.IsVocabularyCorrection())
        {
            return false;
        }

        if (evidence == SettleEvidence.Strong || decision.Probability is not { } p)
        {
            return true;
        }

        return double.IsFinite(p) && p >= WeakEvidenceThreshold && p <= 1.0;
    }

    internal static string BuildContextExcerpt(
        string region,
        int focusEditedTokenStart = 0,
        int focusEditedTokenEnd = 0,
        int maxContextUtf16 = CorrectionJudgeRequest.MaxContextUtf16)
    {
        if (string.IsNullOrEmpty(region) || region.Length <= maxContextUtf16)
        {
            return region;
        }

        var start = 0;
        if (focusEditedTokenEnd > focusEditedTokenStart &&
            TryFindTokenSpan(region, focusEditedTokenStart, focusEditedTokenEnd, out var hitStart, out var hitEnd))
        {
            var hitLength = hitEnd - hitStart;
            start = Math.Max(0, hitStart - (maxContextUtf16 - Math.Min(hitLength, maxContextUtf16)) / 2);
            start = Math.Min(start, Math.Max(0, region.Length - maxContextUtf16));
            if (start > 0 && char.IsLowSurrogate(region[start]))
            {
                start++;
            }

            var alignedStart = start;
            while (alignedStart > 0 && alignedStart < region.Length && !char.IsWhiteSpace(region[alignedStart - 1]))
            {
                alignedStart++;
            }

            if (alignedStart <= hitStart && region.Length - alignedStart >= Math.Min(hitLength, maxContextUtf16))
            {
                start = alignedStart;
            }
        }

        var end = Math.Min(region.Length, start + maxContextUtf16);
        if (end < region.Length && end > start && char.IsLowSurrogate(region[end]))
        {
            end--;
        }

        return region[start..end];
    }

    private static bool TryFindTokenSpan(
        string text,
        int tokenStart,
        int tokenEnd,
        out int charStart,
        out int charEnd)
    {
        charStart = 0;
        charEnd = 0;
        if (tokenStart < 0 || tokenEnd <= tokenStart)
        {
            return false;
        }

        var index = 0;
        var tokenIndex = -1;
        var foundStart = false;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            if (index >= text.Length)
            {
                break;
            }

            var wordStart = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]))
            {
                index++;
            }

            tokenIndex++;
            if (tokenIndex == tokenStart)
            {
                charStart = wordStart;
                foundStart = true;
            }

            if (tokenIndex + 1 == tokenEnd && foundStart)
            {
                charEnd = index;
                return true;
            }
        }

        return false;
    }

    private void Log(AppEventCode code) =>
        _logger?.Write(new AppLogEntry(DateTimeOffset.UtcNow, code));
}
