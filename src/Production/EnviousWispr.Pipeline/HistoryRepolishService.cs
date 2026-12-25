using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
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
/// </summary>
public sealed class HistoryRepolishService : IHistoryRepolishService
{
    private readonly IHistoryStore _historyStore;
    private readonly PolishExecutor _polishExecutor;
    private readonly DeterministicTextPipeline _pipeline;
    private readonly Func<PolishSetup?> _polishSetup;
    private readonly Func<DeterministicTextOptions> _textOptions;
    private readonly Func<IReadOnlyList<CustomWordEntry>> _customWords;
    private readonly Func<IReadOnlyList<string>> _enabledVocabularyPackIds;
    private readonly Func<IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>> _vocabularyPackOverrides;
    private readonly ITextTargetAdapter? _targetAdapter;
    private readonly Func<ITextTargetAdapter?>? _targetAdapterProvider;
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
        ITextTargetAdapter? targetAdapter = null,
        IAppLogger? logger = null,
        TimeProvider? clock = null,
        Func<IReadOnlyList<string>>? enabledVocabularyPackIds = null,
        Func<ITextTargetAdapter?>? targetAdapterProvider = null,
        Func<CancellationToken, RepolishExecutionLease?>? beginExecution = null,
        Func<IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>>? vocabularyPackOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(historyStore);
        ArgumentNullException.ThrowIfNull(polishExecutor);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(polishSetup);
        _historyStore = historyStore;
        _polishExecutor = polishExecutor;
        _pipeline = pipeline;
        _polishSetup = polishSetup;
        _textOptions = textOptions ?? (() => new DeterministicTextOptions(true, true, true, true));
        _customWords = customWords ?? (() => Array.Empty<CustomWordEntry>());
        _enabledVocabularyPackIds = enabledVocabularyPackIds ?? (() => Array.Empty<string>());
        _vocabularyPackOverrides = vocabularyPackOverrides ?? (() => VocabularyPacks.EmptyOverrides);
        _targetAdapter = targetAdapter;
        _targetAdapterProvider = targetAdapterProvider;
        _beginExecution = beginExecution;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<HistoryRepolishResult> RepolishAsync(
        Guid entryId,
        bool copyToClipboard = false,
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

        var entry = await _historyStore.GetAsync(entryId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            RecordRefusal();
            return HistoryRepolishResult.NotFound();
        }

        return await RepolishCoreAsync(entry, setup, copyToClipboard, cancellationToken, effectiveToken).ConfigureAwait(false);
    }

    public async Task<HistoryRepolishResult> RepolishAsync(
        DictationHistoryEntry entry,
        bool copyToClipboard = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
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

        return await RepolishCoreAsync(entry, setup, copyToClipboard, cancellationToken, effectiveToken).ConfigureAwait(false);
    }

    private async Task<HistoryRepolishResult> RepolishCoreAsync(
        DictationHistoryEntry entry,
        PolishSetup setup,
        bool copyToClipboard,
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

        var sessionId = DictationSessionId.Create();
        var input = new ProcessedText(sessionId, sendText);

        PolishGuardedResult polishExecution;
        try
        {
            polishExecution = await _polishExecutor
                .TryPolishGuardedAsync(setup, input, entry.LanguageCode, effectiveCancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerCancellationToken.IsCancellationRequested)
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }
        catch (ObjectDisposedException)
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }

        var polishResult = polishExecution.Attempt;
        var polishReview = polishExecution.Review;
        if (polishResult is null || polishResult.UsedFallback ||
            polishResult.Status != PolishAttemptStatus.Polished ||
            !polishReview.Accepted ||
            string.IsNullOrWhiteSpace(polishReview.Text))
        {
            RecordRefusal();
            return HistoryRepolishResult.Refused();
        }

        var transcript = new Transcript(sessionId, sendText, entry.EngineId, DetectedLanguage: entry.LanguageCode);
        var deterministicOptions = _textOptions() with { CasualModeEnabled = false };
        var customWords = _customWords();
        var enabledPackIds = _enabledVocabularyPackIds();
        var packOverrides = _vocabularyPackOverrides();
        var request = new DeterministicTextRequest(
            transcript,
            customWords,
            deterministicOptions,
            EnabledVocabularyPackIds: enabledPackIds,
            VocabularyPackOverrides: packOverrides);
        var deterministicResult = new DeterministicTextResult(
            input,
            [],
            IsDegraded: false)
        {
            DeterministicText = sendText,
        };

        var applied = await _pipeline
            .ApplyPolishedTextAsync(request, deterministicResult, polishReview.Text, callerCancellationToken)
            .ConfigureAwait(false);

        // Restored after the last writer, by the rule live dictation uses: a polish that lost, copied or
        // swapped a placeholder is refused whole.
        var resolution = SnippetFinalizer.Resolve(applied.DeterministicText, applied.Output.Text, slots);
        if (resolution.RejectedPolish)
        {
            RecordRefusal();
            return HistoryRepolishResult.SnippetPolishRejected();
        }

        var newText = resolution.PolishedText!;

        var updateResult = await _historyStore.UpdateRepolishedAsync(
            entry.Id,
            expectedCurrentText: entry.Text,
            newText: newText,
            wasPolished: true,
            providerId: setup.Provider.ProviderId,
            modelId: setup.ModelId,
            callerCancellationToken).ConfigureAwait(false);

        if (updateResult.Status == HistoryRepolishUpdateStatus.Stale)
        {
            RecordRefusal();
            return HistoryRepolishResult.Stale();
        }

        if (!updateResult.Succeeded || updateResult.UpdatedEntry is null)
        {
            RecordRefusal();
            return updateResult.Status switch
            {
                HistoryRepolishUpdateStatus.NotFound => HistoryRepolishResult.NotFound(),
                HistoryRepolishUpdateStatus.Expired => HistoryRepolishResult.Expired(),
                _ => HistoryRepolishResult.FailedResult(),
            };
        }

        var copied = false;
        var targetAdapter = _targetAdapterProvider?.Invoke() ?? _targetAdapter;
        if (copyToClipboard && targetAdapter is not null)
        {
            try
            {
                var commit = await targetAdapter.CopyOnlyAsync(
                    new ProcessedText(sessionId, newText),
                    callerCancellationToken).ConfigureAwait(false);
                copied = commit.Delivered || commit.ClipboardFallback;
            }
            catch (Exception)
            {
                // Clipboard copy error does not invalidate the committed repolish
            }
        }

        _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.HistoryEntryRepolished));
        return HistoryRepolishResult.Success(updateResult.UpdatedEntry, copied);
    }

    private void RecordRefusal() =>
        _logger?.Write(new AppLogEntry(_clock.GetUtcNow(), AppEventCode.HistoryEntryRepolishRefused));
}
