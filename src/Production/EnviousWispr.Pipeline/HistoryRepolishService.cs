using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline;

/// <summary>
/// Per-call execution scope and cancellation lease for <see cref="HistoryRepolishService"/> so
/// foreground dictation or provider teardown can preempt in-flight re-polish cleanly.
/// </summary>
public sealed class RepolishExecutionLease(Action onDispose, CancellationToken token) : IDisposable
{
    private int _disposed;

    public CancellationToken Token { get; } = token;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            onDispose();
        }
    }
}

/// <summary>
/// Re-polishes an existing dictation history entry using the current polish provider,
/// preserving pre-AI original text and avoiding compound LLM edits. Snippet text stays hidden from the
/// provider, as in the live take, when the entry carries its <see cref="HistorySnippetMask"/>.
/// The new version is written first and saved only when the person keeps it, as on the Mac.
/// </summary>
public sealed class HistoryRepolishService : IHistoryRepolishService
{
    /// <summary>A run that leaves this PC in more requests than this asks first: about ten minutes of talk.</summary>
    public const int RequestsWithoutAsking = 3;

    // ONE PART IS ONE REQUEST (#703). The services cut a request again by words and by UTF-8 bytes (2,969 on this
    // PC, 7,424 off it), so a part stays under both, at three bytes a character for text written without spaces.
    private const int LocalPartWords = 200;
    private const int LocalPartCharacters = 980;
    private const int RemotePartCharacters = 2_400;

    // Each service limits its own request; this only ends a part that never comes back.
    private static readonly TimeSpan PartLimit = TimeSpan.FromMinutes(3);

    private readonly IHistoryStore _historyStore;
    private readonly FileTranscriptionPolishPostProcessor _parts;
    private readonly Func<PolishSetup?> _polishSetup;
    private readonly Func<DeterministicTextOptions> _textOptions;
    private readonly Func<IReadOnlyList<CustomWordEntry>> _customWords;
    private readonly Func<IReadOnlyList<string>> _enabledVocabularyPackIds;
    private readonly Func<IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>> _vocabularyPackOverrides;
    private readonly Func<CancellationToken, RepolishExecutionLease?>? _beginExecution;
    private readonly IAppLogger? _logger;
    private readonly TimeProvider _clock;

    public HistoryRepolishService(
        IHistoryStore historyStore,
        PolishExecutor polishExecutor,
        DeterministicTextPipeline pipeline,
        Func<PolishSetup?> polishSetup,
        Func<DeterministicTextOptions>? textOptions = null,
        Func<IReadOnlyList<CustomWordEntry>>? customWords = null,
        IAppLogger? logger = null,
        TimeProvider? clock = null,
        Func<IReadOnlyList<string>>? enabledVocabularyPackIds = null,
        Func<CancellationToken, RepolishExecutionLease?>? beginExecution = null,
        Func<IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>>? vocabularyPackOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(historyStore);
        ArgumentNullException.ThrowIfNull(polishExecutor);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(polishSetup);
        _historyStore = historyStore;
        _parts = new FileTranscriptionPolishPostProcessor(polishExecutor, pipeline);
        _polishSetup = polishSetup;
        _textOptions = textOptions ?? (() => new DeterministicTextOptions(true, true, true, true));
        _customWords = customWords ?? (() => Array.Empty<CustomWordEntry>());
        _enabledVocabularyPackIds = enabledVocabularyPackIds ?? (() => Array.Empty<string>());
        _vocabularyPackOverrides = vocabularyPackOverrides ?? (() => VocabularyPacks.EmptyOverrides);
        _beginExecution = beginExecution;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Writes a new version of an entry's text. Nothing is saved.</summary>
    public async Task<HistoryRepolishResult> PrepareAsync(
        Guid entryId,
        HistoryRepolishRun? run = null,
        CancellationToken cancellationToken = default)
    {
        using var executionLease = _beginExecution?.Invoke(cancellationToken);
        if (_beginExecution is not null && executionLease is null)
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }

        var effectiveToken = executionLease?.Token ?? cancellationToken;
        var setup = _polishSetup();
        if (setup is null || setup.Provider is null ||
            string.Equals(setup.Provider.ProviderId, "none", StringComparison.OrdinalIgnoreCase))
        {
            RecordRefusal();
            return HistoryRepolishResult.NoProvider();
        }

        if (run?.IsSameAi is { } isSameAi && !isSameAi(setup.ModelId, setup.UsesLocalRuntime))
        {
            RecordRefusal();
            return HistoryRepolishResult.AiChanged();
        }

        var entry = await _historyStore.GetAsync(entryId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            RecordRefusal();
            return HistoryRepolishResult.NotFound();
        }

        return await WriteCoreAsync(entry, setup, run ?? new(), cancellationToken, effectiveToken).ConfigureAwait(false);
    }

    /// <summary>Saves a new version over the entry, unless its text changed since it was written.</summary>
    public async Task<HistoryRepolishResult> KeepAsync(
        HistoryRepolishProposal proposal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var updateResult = proposal.TurnTexts is { } turns
            ? await ReplaceTurnsAsync(proposal, turns, cancellationToken).ConfigureAwait(false)
            : await _historyStore.UpdateRepolishedAsync(
                proposal.Entry.Id,
                expectedCurrentText: proposal.Entry.Text,
                newText: proposal.NewText,
                wasPolished: true,
                providerId: proposal.ProviderId,
                modelId: proposal.ModelId,
                cancellationToken).ConfigureAwait(false);

        if (updateResult.Succeeded && updateResult.UpdatedEntry is { } updated)
        {
            _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.HistoryEntryRepolished));
            return HistoryRepolishResult.Success(updated);
        }

        RecordRefusal();
        return updateResult.Status switch
        {
            HistoryRepolishUpdateStatus.Stale => HistoryRepolishResult.Stale(),
            HistoryRepolishUpdateStatus.NotFound => HistoryRepolishResult.NotFound(),
            HistoryRepolishUpdateStatus.Expired => HistoryRepolishResult.Expired(),
            _ => HistoryRepolishResult.FailedResult(),
        };
    }

    // The names are the entry's as it is now: one typed since the new version was written stays.
    private async Task<HistoryRepolishUpdateResult> ReplaceTurnsAsync(
        HistoryRepolishProposal proposal,
        IReadOnlyList<string> turns,
        CancellationToken cancellationToken)
    {
        var current = await _historyStore.GetAsync(proposal.Entry.Id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return HistoryRepolishUpdateResult.NotFound();
        }

        if (current.Text != proposal.Entry.Text || current.Speakers is not { } labels || labels.Turns.Count != turns.Count)
        {
            return HistoryRepolishUpdateResult.Stale();
        }

        return await _historyStore.ReplaceAsync(
            current,
            current with
            {
                Text = proposal.NewText,
                WasPolished = true,
                OriginalText = current.OriginalText ?? current.Text,
                PolishProviderId = proposal.ProviderId,
                PolishModelId = proposal.ModelId,
                Speakers = labels with { Turns = [.. labels.Turns.Select((turn, index) => turn with { Text = turns[index] })] },
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<HistoryRepolishResult> WriteCoreAsync(
        DictationHistoryEntry entry,
        PolishSetup setup,
        HistoryRepolishRun run,
        CancellationToken callerCancellationToken,
        CancellationToken effectiveCancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (entry.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            RecordRefusal();
            return HistoryRepolishResult.Expired();
        }

        if (entry.ExpiresAt is not null)
        {
            RecordRefusal();
            return HistoryRepolishResult.MustBeKept();
        }

        var startingText = entry.OriginalText ?? entry.Text;
        if (string.IsNullOrWhiteSpace(startingText))
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }

        // An entry with no mask was saved before one was kept, and is sent as it reads.
        var slots = entry.SnippetMask?.Slots ?? [];
        var sendText = startingText;
        if (entry.SnippetMask is { } mask && mask != HistorySnippetMask.None)
        {
            sendText = mask.Text;

            // NOTHING IS SENT ON A MASK THAT DOES NOT HOLD EACH OF ITS PLACES ONCE, IN ORDER, AND REBUILD
            // THE SAVED TEXT. A fault in the mask must never turn into the full text going out quietly.
            var rebuilt = SnippetFinalizer.Resolve(sendText, sendText, slots);
            if (slots.Count == 0 || rebuilt.RejectedPolish ||
                !string.Equals(rebuilt.Text, startingText, StringComparison.Ordinal))
            {
                RecordRefusal();
                return HistoryRepolishResult.Refused();
            }

            if (!TranscriptFinalizer.HasWordsOutsideSentinels(sendText, slots))
            {
                RecordRefusal();
                return HistoryRepolishResult.SnippetOnly();
            }
        }

        // A transcript with speakers is polished turn by turn, each from its own words; names are never sent.
        var spoken = entry.Speakers?.Turns
            .Select(turn => startingText[turn.Start..turn.End])
            .ToArray();
        var turnPlan = spoken is null
            ? null
            : FileTranscriptionPolishPostProcessor.PlanTurns(
                spoken,
                setup,
                entry.SpokenWordsLanguageCode,
                setup.UsesLocalRuntime ? LocalPartWords : FileTranscriptionPolishPostProcessor.DefaultCloudChunkWordLimit,
                setup.UsesLocalRuntime ? LocalPartCharacters : RemotePartCharacters);
        var parts = turnPlan is null
            ? FileTranscriptionPolishPostProcessor.SplitIntoChunks(
                sendText,
                setup.UsesLocalRuntime ? LocalPartWords : FileTranscriptionPolishPostProcessor.DefaultCloudChunkWordLimit,
                setup.UsesLocalRuntime ? LocalPartCharacters : RemotePartCharacters,
                acrossParagraphs: true)
            : null;
        var requests = turnPlan?.Requests.Count ?? parts!.Count;
        var provider = setup.Provider.ProviderId;
        if (!setup.UsesLocalRuntime && requests > RequestsWithoutAsking &&
            (run.Approved is not { } approved || approved.ProviderId != provider || approved.Requests < requests))
        {
            return HistoryRepolishResult.AsksFirst(new HistoryRepolishQuestion(provider, requests));
        }

        // The words go out as they were spoken, so a translated entry is polished in the spoken language.
        var language = entry.SpokenWordsLanguageCode;
        var sessionId = DictationSessionId.Create();
        var request = new DeterministicTextRequest(
            new Transcript(sessionId, sendText, entry.EngineId, DetectedLanguage: language),
            _customWords(),
            _textOptions() with { CasualModeEnabled = false },
            EnabledVocabularyPackIds: _enabledVocabularyPackIds(),
            VocabularyPackOverrides: _vocabularyPackOverrides());

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(effectiveCancellationToken);
        HistoryRepolishResult? changed = null;

        // NOTHING MORE IS SENT FOR AN ENTRY THAT IS GONE OR NO LONGER SAYS WHAT IS BEING POLISHED (#703).
        async Task<bool> StillThereAsync()
        {
            var now = await _historyStore.GetAsync(entry.Id, callerCancellationToken).ConfigureAwait(false);
            changed = now is null ? HistoryRepolishResult.NotFound()
                : now.Text != entry.Text || now.OriginalText != entry.OriginalText ? HistoryRepolishResult.Stale()
                : null;
            return changed is null;
        }

        FileTranscriptionPolishOutcome outcome;
        try
        {
            async Task BeforeRequest(int index)
            {
                if (!await StillThereAsync().ConfigureAwait(false))
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    return;
                }

                run.OnPart?.Invoke(new HistoryRepolishProgress(index + 1, requests, provider, setup.ModelId));
            }

            outcome = turnPlan is null
                ? await _parts.PolishAsync(
                    sendText,
                    language,
                    setup,
                    request,
                    PartLimit,
                    cancellationToken: stop.Token,
                    parts: parts,
                    beforePart: BeforeRequest).ConfigureAwait(false)
                : await _parts.PolishTurnsAsync(
                    turnPlan,
                    language,
                    setup,
                    request,
                    PartLimit,
                    beforeRequest: BeforeRequest,
                    cancellationToken: stop.Token).ConfigureAwait(false);

            // Neither a service that answers a stopped request with a failure, nor a Cancel pressed while the entry
            // is read for the last time, may leave a version to compare.
            await StillThereAsync().ConfigureAwait(false);
            effectiveCancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            RecordRefusal();
            return changed ?? HistoryRepolishResult.Refused();
        }

        if (changed is not null)
        {
            RecordRefusal();
            return changed;
        }

        // A rewrite of every part that reads as before is still a version to compare.
        if (!outcome.WasPolished && !(outcome.Rewritten && outcome.FallbackReason is null))
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }

        // Restored after the last writer, by the rule live dictation uses: a polish that lost, copied or
        // swapped a placeholder is refused whole.
        var resolution = SnippetFinalizer.Resolve(sendText, outcome.DisplayText, slots);
        if (resolution.RejectedPolish)
        {
            RecordRefusal();
            return HistoryRepolishResult.SnippetPolishRejected();
        }

        return HistoryRepolishResult.Written(new HistoryRepolishProposal(
            entry,
            resolution.PolishedText!,
            provider,
            setup.ModelId)
        {
            TurnTexts = outcome.Turns,
            // The file run's own sentence, with why it stopped asking when the service said so.
            Note = outcome.StoppedBy is { } code && provider is not ("eg-one" or "s1-mini")
                ? $"{outcome.FallbackReason} {PolishShortfall.Cause(provider, code).Reason}"
                : outcome.FallbackReason,
        });
    }

    private void RecordRefusal() =>
        _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.HistoryEntryRepolishRefused));
}
