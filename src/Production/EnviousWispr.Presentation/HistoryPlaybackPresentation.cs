using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Snapshot of the single active inline audio playback across all History cards.</summary>
public sealed record HistoryPlaybackSnapshot(
    Guid? ActiveEntryId,
    bool IsPlaying,
    long PositionMs,
    long DurationMs);

/// <summary>Action produced when toggling Play/Pause for a History dictation card.</summary>
public enum HistoryPlaybackToggleOutcome
{
    None,
    StartNew,
    Resume,
    Pause,
}

/// <summary>Target UI surface for surfacing a saved-dictation paste outcome.</summary>
public enum HistoryPasteNoticeTarget
{
    RecoveryCard,
    CardInline,
    StatusBanner,
}

/// <summary>Visual severity for fallback saved-dictation paste status notices.</summary>
public enum HistoryPasteNoticeTone
{
    Informational,
    Warning,
    Error,
}

/// <summary>Resolved presentation target and copy for a saved-dictation paste outcome.</summary>
public sealed record HistoryPasteNoticePlan(
    HistoryPasteNoticeTarget Target,
    Guid? TargetEntryId,
    string Title,
    string Sentence,
    HistoryPasteNoticeTone Tone);

/// <summary>Result of a seek request against <see cref="SingleActivePlaybackTracker"/>.</summary>
public sealed record HistorySeekPlan(
    bool StartNewLoad,
    long TargetPositionMs,
    bool ShouldPlay);

/// <summary>
/// Tracks single-active playback state across History cards so starting one card stops any previous card,
/// and scrubbing during an async load preserves intended playback and latest target position.
/// </summary>
public sealed class SingleActivePlaybackTracker
{
    public Guid? ActiveEntryId { get; private set; }

    public Guid? LoadingEntryId { get; private set; }

    public bool IsPlaying { get; private set; }

    public long PositionMs { get; private set; }

    public long DurationMs { get; private set; }

    public long? PendingSeekMs { get; private set; }

    public HistoryPlaybackSnapshot Snapshot =>
        new(ActiveEntryId, IsPlaying, PositionMs, DurationMs);

    public HistoryPlaybackToggleOutcome Toggle(Guid entryId, long durationMs)
    {
        if (entryId == Guid.Empty)
        {
            return HistoryPlaybackToggleOutcome.None;
        }

        var safeDuration = Math.Max(0L, durationMs);
        if (ActiveEntryId == entryId)
        {
            if (IsPlaying)
            {
                IsPlaying = false;
                return HistoryPlaybackToggleOutcome.Pause;
            }

            if (safeDuration > 0 && PositionMs >= safeDuration)
            {
                PositionMs = 0;
                if (LoadingEntryId == entryId)
                {
                    PendingSeekMs = 0;
                }
            }

            if (safeDuration > 0 && DurationMs <= 0)
            {
                DurationMs = safeDuration;
            }

            IsPlaying = true;
            return HistoryPlaybackToggleOutcome.Resume;
        }

        ActiveEntryId = entryId;
        LoadingEntryId = entryId;
        DurationMs = safeDuration;
        PositionMs = 0;
        PendingSeekMs = 0;
        IsPlaying = true;
        return HistoryPlaybackToggleOutcome.StartNew;
    }

    public HistorySeekPlan Seek(Guid entryId, double fraction, long fallbackDurationMs, bool hasLoadedSource)
    {
        if (entryId == Guid.Empty)
        {
            return new HistorySeekPlan(false, 0, false);
        }

        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        var isNewEntry = ActiveEntryId != entryId;
        if (isNewEntry)
        {
            ActiveEntryId = entryId;
            IsPlaying = true;
            DurationMs = Math.Max(0L, fallbackDurationMs);
            PositionMs = 0;
        }
        else if (DurationMs <= 0 && fallbackDurationMs > 0)
        {
            DurationMs = fallbackDurationMs;
        }

        var targetMs = (long)Math.Round(DurationMs * clamped);
        PositionMs = Math.Clamp(targetMs, 0L, DurationMs);

        var isCurrentlyLoadingSameEntry = !isNewEntry && LoadingEntryId == entryId;
        if (isCurrentlyLoadingSameEntry)
        {
            PendingSeekMs = PositionMs;
            return new HistorySeekPlan(StartNewLoad: false, PositionMs, IsPlaying);
        }

        if (!isNewEntry && hasLoadedSource)
        {
            PendingSeekMs = null;
            return new HistorySeekPlan(StartNewLoad: false, PositionMs, IsPlaying);
        }

        LoadingEntryId = entryId;
        PendingSeekMs = PositionMs;
        return new HistorySeekPlan(StartNewLoad: true, PositionMs, IsPlaying);
    }

    public long CompleteLoad(Guid entryId, long naturalDurationMs)
    {
        if (ActiveEntryId != entryId)
        {
            return 0;
        }

        if (LoadingEntryId == entryId)
        {
            LoadingEntryId = null;
        }

        if (naturalDurationMs > 0)
        {
            DurationMs = naturalDurationMs;
        }

        var targetMs = PendingSeekMs ?? PositionMs;
        PendingSeekMs = null;
        PositionMs = Math.Clamp(targetMs, 0L, DurationMs);
        return PositionMs;
    }

    public void UpdateProgress(Guid entryId, long positionMs, long durationMs)
    {
        if (entryId == Guid.Empty || ActiveEntryId != entryId)
        {
            return;
        }

        if (durationMs > 0)
        {
            DurationMs = durationMs;
        }

        if (LoadingEntryId == entryId)
        {
            return;
        }

        PositionMs = Math.Clamp(positionMs, 0L, Math.Max(DurationMs, Math.Max(0L, positionMs)));
    }

    public void MarkCompleted(Guid entryId)
    {
        if (ActiveEntryId != entryId)
        {
            return;
        }

        LoadingEntryId = null;
        PendingSeekMs = null;
        IsPlaying = false;
        PositionMs = 0;
    }

    public void Stop(Guid? onlyEntryId = null)
    {
        if (onlyEntryId is { } target && ActiveEntryId != target)
        {
            return;
        }

        ActiveEntryId = null;
        LoadingEntryId = null;
        PendingSeekMs = null;
        IsPlaying = false;
        PositionMs = 0;
        DurationMs = 0;
    }
}

/// <summary>Why AI Polish cannot run. Telemetry reads this, never the words shown.</summary>
public enum PolishBlockReason
{
    NeedsSetup,
    NoKey,
    KeyRejected,
    SignIn,
    LimitReached,
    PlanUnavailable,
    NeedsModel,
    InvalidEndpoint,
}

/// <summary>Readiness snapshot tying History status badge and card Re-polish button together.</summary>
public sealed record HistoryPolishReadiness(
    PolishProvider Provider,
    string StatusText,
    bool IsEnabled,
    bool IsReady,
    PolishBlockReason Block = PolishBlockReason.NeedsSetup)
{
    public bool CanRepolishEntry(bool isGlobalBusy, bool isTemporary) =>
        IsEnabled && IsReady && !isGlobalBusy && !isTemporary;
}

/// <summary>Pure formatting, waveform bar shaping, and polish readiness helpers for History playback & cards.</summary>
public static class HistoryPlaybackPresentation
{
    public const int DefaultWaveformBarCount = 48;

    private static readonly float[] FallbackWavePattern =
    [
        0.16f, 0.24f, 0.36f, 0.28f, 0.48f, 0.64f, 0.42f, 0.32f, 0.58f, 0.74f, 0.50f, 0.38f,
        0.62f, 0.46f, 0.80f, 0.56f, 0.36f, 0.52f, 0.68f, 0.44f, 0.30f, 0.56f, 0.72f, 0.48f,
        0.34f, 0.50f, 0.66f, 0.40f, 0.28f, 0.46f, 0.60f, 0.38f, 0.26f, 0.44f, 0.58f, 0.34f,
        0.24f, 0.38f, 0.52f, 0.32f, 0.24f, 0.40f, 0.30f, 0.22f, 0.34f, 0.26f, 0.20f, 0.18f,
    ];

    public static string FormatClock(long milliseconds)
    {
        var safeMs = Math.Max(0L, milliseconds);
        var span = TimeSpan.FromMilliseconds(safeMs);
        if (span.TotalHours >= 1.0)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)span.TotalMinutes}:{span.Seconds:00}");
    }

    public static string FormatClockDisplay(long positionMs, long durationMs, bool isActive)
    {
        var total = FormatClock(durationMs);
        if (!isActive && positionMs <= 0)
        {
            return total;
        }

        var current = FormatClock(Math.Clamp(positionMs, 0L, Math.Max(0L, durationMs)));
        return $"{current} / {total}";
    }

    public static bool CanTogglePlayback(bool hasAudioRecording, bool isGlobalBusy, bool isPlaying) =>
        hasAudioRecording && (!isGlobalBusy || isPlaying);

    public static bool ShouldAcceptMediaCallback(
        bool disposed,
        long callbackGeneration,
        long currentGeneration,
        bool hasLoadedSource,
        Guid? activeEntryId) =>
        !disposed
        && callbackGeneration > 0
        && callbackGeneration == currentGeneration
        && hasLoadedSource
        && activeEntryId is { } entryId
        && entryId != Guid.Empty;

    public static string? ResolveOllamaNoticeDisplay(string? localPolishNotice, string? ollamaCatalogNotice)
    {
        if (!string.IsNullOrWhiteSpace(localPolishNotice))
        {
            return localPolishNotice.Trim();
        }

        return !string.IsNullOrWhiteSpace(ollamaCatalogNotice)
            ? ollamaCatalogNotice.Trim()
            : null;
    }

    public static HistoryPasteNoticePlan PlanSavedDictationPasteNotice(
        bool isUndoAction,
        bool isRecoveryCardVisible,
        Guid? lastPasteRequestedEntryId,
        bool isTargetCardRendered,
        string title,
        string sentence,
        HistoryPasteNoticeTone tone)
    {
        if (isUndoAction && isRecoveryCardVisible)
        {
            return new HistoryPasteNoticePlan(HistoryPasteNoticeTarget.RecoveryCard, null, title, sentence, tone);
        }

        if (!isUndoAction && lastPasteRequestedEntryId is { } targetId && isTargetCardRendered)
        {
            return new HistoryPasteNoticePlan(HistoryPasteNoticeTarget.CardInline, targetId, title, sentence, tone);
        }

        return new HistoryPasteNoticePlan(HistoryPasteNoticeTarget.StatusBanner, null, title, sentence, tone);
    }

    public static int ComputePlayedBarCount(long positionMs, long durationMs, int barCount)
    {
        if (barCount <= 0 || durationMs <= 0 || positionMs <= 0)
        {
            return 0;
        }

        if (positionMs >= durationMs)
        {
            return barCount;
        }

        var fraction = Math.Clamp((double)positionMs / durationMs, 0.0, 1.0);
        return (int)Math.Floor(fraction * barCount);
    }

    public static IReadOnlyList<float> NormalizeOrFallbackPeaks(
        IReadOnlyList<float>? rawPeaks,
        int barCount = DefaultWaveformBarCount)
    {
        if (barCount <= 0)
        {
            return [];
        }

        if (rawPeaks is null || rawPeaks.Count == 0)
        {
            return BuildDefaultBars(barCount);
        }

        var maxPeak = 0f;
        for (var i = 0; i < rawPeaks.Count; i++)
        {
            var clamped = Math.Clamp(rawPeaks[i], 0f, 1f);
            if (clamped > maxPeak)
            {
                maxPeak = clamped;
            }
        }

        if (maxPeak <= 0.001f)
        {
            var silent = new float[barCount];
            Array.Fill(silent, 0.14f);
            return silent;
        }

        var shaped = new float[barCount];
        for (var i = 0; i < barCount; i++)
        {
            var sourceIdx = rawPeaks.Count == barCount
                ? i
                : Math.Min(rawPeaks.Count - 1, (int)((long)i * rawPeaks.Count / barCount));
            var normalized = Math.Clamp(rawPeaks[sourceIdx] / maxPeak, 0f, 1f);
            // Square-root compression keeps conversational amplitude legible beside louder syllables.
            shaped[i] = Math.Max(0.14f, MathF.Sqrt(normalized));
        }

        return shaped;
    }

    public static double[] ShapeBarHeights(
        IReadOnlyList<float>? peaks,
        int barCount = DefaultWaveformBarCount,
        double minHeight = 4.0,
        double maxHeight = 20.0)
    {
        var normalized = NormalizeOrFallbackPeaks(peaks, barCount);
        var range = Math.Max(0.0, maxHeight - minHeight);
        var heights = new double[normalized.Count];
        for (var i = 0; i < normalized.Count; i++)
        {
            heights[i] = minHeight + (Math.Clamp(normalized[i], 0f, 1f) * range);
        }

        return heights;
    }

    public static HistoryPolishReadiness DescribePolishReadiness(
        PolishProvider provider,
        string? modelId,
        bool isEgOneReady,
        bool isOllamaEndpointValid,
        bool hasCloudCredential,
        bool isCloudKeyRejected,
        bool isCloudModelUnavailable = false) =>
        DescribePolishReadiness(
            provider,
            modelId,
            isEgOneReady,
            isOllamaEndpointValid,
            hasCloudCredential,
            isCloudKeyRejected,
            isCloudModelUnavailable,
            OpenAiAuthMode.ApiKey,
            chatGptSession: null,
            chatGptStorageUnreadable: false);

    public static HistoryPolishReadiness DescribePolishReadiness(
        PolishProvider provider,
        string? modelId,
        bool isEgOneReady,
        bool isOllamaEndpointValid,
        bool hasCloudCredential,
        bool isCloudKeyRejected,
        bool isCloudModelUnavailable,
        OpenAiAuthMode openAiAuthMode,
        ChatGptSessionSnapshot? chatGptSession = null,
        bool chatGptStorageUnreadable = false)
    {
        var hasModel = !string.IsNullOrWhiteSpace(modelId);
        return provider switch
        {
            PolishProvider.None => new(
                PolishProvider.None,
                Loc.T("Off"),
                IsEnabled: false,
                IsReady: false),
            PolishProvider.EgOne => new(
                PolishProvider.EgOne,
                isEgOneReady ? "EG-1" : Loc.Format("{0} · Setup needed", "EG-1"),
                IsEnabled: true,
                IsReady: isEgOneReady),
            // The same readiness, asked of the model the app runs for this choice.
            PolishProvider.S1Mini => new(
                PolishProvider.S1Mini,
                isEgOneReady ? "S1-mini" : Loc.Format("{0} · Setup needed", "S1-mini"),
                IsEnabled: true,
                IsReady: isEgOneReady),
            PolishProvider.Ollama => new(
                PolishProvider.Ollama,
                !isOllamaEndpointValid ? Loc.Format("{0} · Check endpoint", "Ollama")
                    : !hasModel ? Loc.Format("{0} · Pick a model", "Ollama")
                    : "Ollama",
                IsEnabled: true,
                IsReady: isOllamaEndpointValid && hasModel,
                !isOllamaEndpointValid ? PolishBlockReason.InvalidEndpoint : PolishBlockReason.NeedsModel),
            PolishProvider.OpenAI when openAiAuthMode == OpenAiAuthMode.ChatGptPlan => DescribeChatGptPlanReadiness(
                chatGptSession, chatGptStorageUnreadable, hasModel, isCloudModelUnavailable),
            PolishProvider.OpenAI => DescribeCloudReadiness(
                provider, "OpenAI", hasCloudCredential, isCloudKeyRejected, hasModel, isCloudModelUnavailable),
            PolishProvider.Anthropic => DescribeCloudReadiness(
                provider, "Anthropic", hasCloudCredential, isCloudKeyRejected, hasModel, isCloudModelUnavailable),
            PolishProvider.Gemini => DescribeCloudReadiness(
                provider, "Gemini", hasCloudCredential, isCloudKeyRejected, hasModel, isCloudModelUnavailable),
            _ => new(provider, Loc.T("Off"), IsEnabled: false, IsReady: false),
        };
    }

    public static ActivePolishProviderBadgePresentation ApplyPolishNoticeToBadge(
        ActivePolishProviderBadgePresentation badge,
        PolishProvider provider,
        bool isOllamaHosted,
        string? cloudPolishNotice)
    {
        ArgumentNullException.ThrowIfNull(badge);
        var normalized = string.IsNullOrWhiteSpace(cloudPolishNotice) ? null : cloudPolishNotice.Trim();
        if (normalized is null)
        {
            return badge;
        }

        var isCloudOrHosted = provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
            || (provider == PolishProvider.Ollama && isOllamaHosted);
        return isCloudOrHosted ? badge with { StatusText = normalized } : badge;
    }

    public static ActivePolishProviderBadgePresentation ApplyCloudKeyHealthToBadge(
        ActivePolishProviderBadgePresentation badge,
        PolishProvider provider,
        bool isKeyRejected,
        string? unavailableModelId)
    {
        ArgumentNullException.ThrowIfNull(badge);
        if (provider is not (PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini))
        {
            return badge;
        }

        var providerName = PolishProviderCopy.DisplayName(provider);
        if (isKeyRejected)
        {
            return new ActivePolishProviderBadgePresentation(
                BadgeText: Loc.T("Key rejected"),
                StatusText: Loc.Format("{0} did not accept your API key.", providerName),
                ChipStyleKey: "BrandErrorChipStyle",
                ChipTextStyleKey: "BrandErrorChipTextStyle");
        }

        if (!string.IsNullOrWhiteSpace(unavailableModelId))
        {
            var displayName = EnviousWispr.Core.Polish.CloudModelDisplayNames.Format(unavailableModelId, provider);
            return new ActivePolishProviderBadgePresentation(
                BadgeText: Loc.T("Model unavailable"),
                StatusText: Loc.Format("{0} no longer lists {1} on your account. Choose another model.", providerName, displayName),
                ChipStyleKey: "BrandWarningChipStyle",
                ChipTextStyleKey: "BrandWarningChipTextStyle");
        }

        return badge;
    }

    private static HistoryPolishReadiness DescribeChatGptPlanReadiness(
        ChatGptSessionSnapshot? session,
        bool storageUnreadable,
        bool hasModel,
        bool isModelUnavailable)
    {
        if (storageUnreadable)
        {
            return new(PolishProvider.OpenAI, Loc.Format("{0} · Sign in", "OpenAI"), IsEnabled: true, IsReady: false, PolishBlockReason.SignIn);
        }

        var current = session ?? ChatGptSessionSnapshot.Empty;
        if (current.Status == ChatGptSessionStatus.SignedOutByServer)
        {
            return new(PolishProvider.OpenAI, Loc.Format("{0} · Signed out", "OpenAI"), IsEnabled: true, IsReady: false, PolishBlockReason.SignIn);
        }

        if (current.Status != ChatGptSessionStatus.Ready)
        {
            return new(PolishProvider.OpenAI, Loc.Format("{0} · Sign in", "OpenAI"), IsEnabled: true, IsReady: false, PolishBlockReason.SignIn);
        }

        if (current.Block is not null)
        {
            var (status, reason) = current.Block switch
            {
                ChatGptPlanBlock.LimitReached => (Loc.Format("{0} · Limit reached", "OpenAI"), PolishBlockReason.LimitReached),
                ChatGptPlanBlock.NotEligible => (Loc.Format("{0} · Plan unavailable", "OpenAI"), PolishBlockReason.PlanUnavailable),
                _ => (Loc.Format("{0} · Plan use off", "OpenAI"), PolishBlockReason.PlanUnavailable),
            };
            return new(PolishProvider.OpenAI, status, IsEnabled: true, IsReady: false, reason);
        }

        if (!hasModel)
        {
            return new(PolishProvider.OpenAI, Loc.Format("{0} · Pick a model", "OpenAI"), IsEnabled: true, IsReady: false, PolishBlockReason.NeedsModel);
        }

        if (isModelUnavailable)
        {
            return new(PolishProvider.OpenAI, Loc.Format("{0} · Model unavailable", "OpenAI"), IsEnabled: true, IsReady: false, PolishBlockReason.NeedsModel);
        }

        return new(PolishProvider.OpenAI, "OpenAI", IsEnabled: true, IsReady: true);
    }

    private static HistoryPolishReadiness DescribeCloudReadiness(
        PolishProvider provider,
        string displayName,
        bool hasCloudCredential,
        bool isCloudKeyRejected,
        bool hasModel,
        bool isCloudModelUnavailable)
    {
        if (!hasCloudCredential)
        {
            return new(provider, Loc.Format("{0} · No key", displayName), IsEnabled: true, IsReady: false, PolishBlockReason.NoKey);
        }

        if (isCloudKeyRejected)
        {
            return new(provider, Loc.Format("{0} · Key rejected", displayName), IsEnabled: true, IsReady: false, PolishBlockReason.KeyRejected);
        }

        if (!hasModel)
        {
            return new(provider, Loc.Format("{0} · Pick a model", displayName), IsEnabled: true, IsReady: false, PolishBlockReason.NeedsModel);
        }

        if (isCloudModelUnavailable)
        {
            return new(provider, Loc.Format("{0} · Model unavailable", displayName), IsEnabled: true, IsReady: false, PolishBlockReason.NeedsModel);
        }

        return new(provider, displayName, IsEnabled: true, IsReady: true);
    }

    private static float[] BuildDefaultBars(int barCount)
    {
        var bars = new float[barCount];
        for (var i = 0; i < barCount; i++)
        {
            bars[i] = FallbackWavePattern[i % FallbackWavePattern.Length];
        }

        return bars;
    }
}
