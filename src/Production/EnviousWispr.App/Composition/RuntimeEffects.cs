using EnviousWispr.ASR;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Preview;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.App.Composition;

/// <summary>The shell's half of the recording timers: the capture, the command entry, and the timeout.</summary>
internal sealed class RecordingTimerEffects(
    RuntimeShell shell,
    SessionQueue queue,
    Func<Task<SpeechPresenceCheck?>>? loadVoiceModel) : IRecordingTimerEffects
{
    // Loaded only when auto-stop first watches a recording, and kept for the life of the app.
    private readonly VoiceListener _voice = new(loadVoiceModel ?? (() => Task.Run(() => SpeechPresenceCheck.TryLoad(
        Path.Combine(AppContext.BaseDirectory, SpeechPresenceCheck.RelativeModelPath)))));

    public IAudioSnapshotSource? Audio => shell.Audio();

    public bool? HearsVoice(ReadOnlyMemory<float> samples) => _voice.HearsVoice(samples.Span);

    public void Post(PushToTalkSignal signal, DictationSessionId forSession) => _ = queue.HandAsync(signal, forSession);

    public void RecordingApproachingCap(DictationSessionId sessionId)
    {
        if (!shell.Leaving() && shell.RecordingSessionId() == sessionId)
        {
            shell.View.ShowApproachingCapNotice();
        }
    }

    public void RecordingTimedOut(DictationSessionId sessionId) => queue.TimeOut(sessionId);
}

/// <summary>The shell's half of streaming: the final engine, the capture, and resource contention with preview.</summary>
internal sealed class StreamingTranscriptionEffects(RuntimeShell shell) : IStreamingTranscriptionEffects
{
    public bool LivePreviewEnabled => shell.LivePreviewEnabled();

    /// <summary>
    /// Finished pieces wait for the release only when they and Live Preview would both run on the processor.
    /// Beside a preview on the card, which holds no lease, they keep being read (#557). Measured on a busy PC,
    /// release to text after 90 seconds: 0.1 s this way, 0.7 s with the pieces held back.
    /// </summary>
    public bool YieldsToLivePreview =>
        shell.LivePreviewEnabled() &&
        shell.Engine() is IRuntimeResourceScoped { ResourceKind: RuntimeResourceKind.Cpu } &&
        shell.PreviewEngine() is IRuntimeResourceScoped { ResourceKind: RuntimeResourceKind.Cpu };

    public ITranscriptionEngine? Engine => shell.Engine();

    public IAudioSnapshotSource? Audio => shell.Audio();

    public bool IsEngineInitializing => shell.IsColdStartEngineInitializing?.Invoke() ?? false;

    public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) =>
        shell.WaitForColdStartEngineAsync?.Invoke(cancellationToken) ?? Task.CompletedTask;
}

/// <summary>The shell's half of live preview: what it built, what it can sample, and the surface.</summary>
internal sealed class LivePreviewEffects(
    RuntimeShell shell,
    Func<StreamingProgressSnapshot?>? streamingProgress = null) : ILivePreviewEffects
{
    public bool Enabled => shell.LivePreviewEnabled();

    public ILivePreviewEngine? Engine => shell.PreviewEngine();

    public AppErrorCode? EngineUnavailableReason => shell.PreviewUnavailableReason();

    public IAudioSnapshotSource? Audio => shell.Audio();

    public bool IsEngineInitializing => shell.IsColdStartEngineInitializing?.Invoke() ?? false;

    public Task WaitUntilEngineReadyAsync(CancellationToken cancellationToken) =>
        shell.WaitForColdStartEngineAsync?.Invoke(cancellationToken) ?? Task.CompletedTask;

    public DictationSessionId? RecordingSessionId => shell.RecordingSessionId();

    public StreamingProgressSnapshot? StreamingProgress => streamingProgress?.Invoke();

    public bool WordCorrectionEnabled => shell.Dictation?.Invoke().WordCorrectionEnabled ?? false;

    public bool FixLearnedWordsEnabled => shell.Dictation?.Invoke().FixLearnedWordsEnabled ?? true;

    public IReadOnlyList<CustomWordEntry> CustomWords => shell.CustomWords();

    public IReadOnlyList<string> EnabledVocabularyPackIds => shell.EnabledVocabularyPackIds?.Invoke() ?? [];

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>> VocabularyPackOverrides =>
        shell.VocabularyPackOverrides?.Invoke() ?? VocabularyPacks.EmptyOverrides;

    public EnglishSpelling EnglishSpelling => shell.Dictation?.Invoke().EnglishSpelling ?? EnglishSpelling.American;

    public void ShowPreview(LivePreviewFrame frame) => shell.View.ShowPreview(frame);

    public void ClearPreview() => shell.View.ShowPreview(frame: null);
}

/// <summary>What the shell shows when persistence changes what the person should see.</summary>
internal sealed class SessionPersistenceEffects(IRuntimeView view) : ISessionPersistenceEffects
{
    // HELD WORDS NEVER BRING THE WINDOW FORWARD (#635, #646): the person is working in another program,
    // and the pill says what happened and offers the words.
    public void ShowPendingRecovery(RecoveryTextRecord record, bool undoOffered) =>
        view.ShowRecoveredText(new RecoveryTextLoadResult(RecoveryTextLoadStatus.Found, record), undoOffered);

    public void ClearRecoveredText() => view.ClearRecoveredText();

    public void NotifyHistoryChanged() => view.NotifyHistoryChanged();
}

/// <summary>The shell's half of a finalisation: the log lines and the recovery writes, nothing that decides.</summary>
internal sealed class TranscriptFinalizationEffects(IAppLogger logger, SessionPersistence persistence) : ITranscriptFinalizationEffects
{
    public void RecordDeterministicProcessingStarted() =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.DeterministicProcessingStarted));

    /// <summary>Writes one line per deterministic stage, so a skipped step is visible.</summary>
    /// <remarks>
    /// SPLIT IN TWO CALLS AROUND THE OPTIONAL POLISH. The summary line says only that the pass
    /// finished and what it cost, so a pass that skipped all five stages and one that did five jobs
    /// look the same there; the per-stage lines are what tell them apart.
    /// </remarks>
    public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly)
    {
        foreach (var receipt in receipts)
        {
            // THE POLISH HALF IS THREE STAGES since Casual mode: the spelling over the polish,
            // the emoji restorer, and the final casual ending over the polished text.
            if (emojiRestorationOnly)
            {
                if (receipt.Stage is not (DeterministicTextStage.EnglishSpellingAfterPolish
                        or DeterministicTextStage.EmojiRestoration
                        or DeterministicTextStage.CasualEnding))
                {
                    continue;
                }
            }
            else
            {
                if (receipt.Stage is DeterministicTextStage.EnglishSpellingAfterPolish
                        or DeterministicTextStage.EmojiRestoration)
                {
                    continue;
                }
            }

            logger.Write(new AppLogEntry(
                DateTimeOffset.UtcNow,
                AppEventCode.DeterministicStageObserved,
                receipt.Status is DeterministicStageStatus.Failed
                    or DeterministicStageStatus.TimedOut
                    or DeterministicStageStatus.Busy
                    ? AppFailureCategory.PostProcessing
                    : AppFailureCategory.None,
                receipt.ElapsedMilliseconds,
                Stage: receipt.Stage,
                StageStatus: receipt.Status,
                Changed: receipt.Changed));
        }
    }

    public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken) =>
        persistence.SaveRecoveryTextAsync(output, cancellationToken);

    public void RecordPolishStarted(string providerId) =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.PolishStarted,
            Provider: DiagnosticProviderIds.FromProviderId(providerId)));

    public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            result.UsedFallback ? AppEventCode.PolishDegraded : AppEventCode.PolishCompleted,
            result.UsedFallback
                ? usedLocalRuntime
                    ? AppFailureCategory.LocalPolish
                    : AppFailureCategory.CloudPolish
                : AppFailureCategory.None,
            elapsedMilliseconds,
            DiagnosticProviderIds.FromProviderId(providerId),
            result.Error?.Code));

    public void RecordPolishRefused() =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.PolishOutputRefused,
            // InvalidData rather than LocalPolish or CloudPolish: the refusal is about what came
            // BACK, and either provider can produce it. Attributing it to one would make the log
            // claim a cause it does not know.
            AppFailureCategory.InvalidData));

    public void RecordLearnedWordCheck(long elapsedMilliseconds, DiagnosticProvider? provider, bool changed) =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.LearnedWordChecked,
            ElapsedMilliseconds: elapsedMilliseconds,
            Provider: provider,
            Changed: changed));

    public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false) =>
        logger.Write(new AppLogEntry(
            DateTimeOffset.UtcNow,
            empty
                ? AppEventCode.DeterministicProcessingEmpty
                : degraded
                    ? AppEventCode.DeterministicProcessingDegraded
                    : AppEventCode.DeterministicProcessingCompleted,
            degraded
                ? AppFailureCategory.PostProcessing
                : AppFailureCategory.None,
            elapsedMilliseconds));
}
