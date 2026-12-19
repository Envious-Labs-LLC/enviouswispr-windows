using EnviousWispr.Core.History;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Selected transcript tab in the Transcribe a File Done card.</summary>
public enum FileTranscriptionResultViewMode
{
    Cleaned,
    Original,
}

/// <summary>Readiness and copy for the in-session "Clean up with AI Polish" toggle in Transcribe a File.</summary>
public sealed record FileTranscriptionPolishToggleState(
    bool IsEnabled,
    bool IsChecked,
    PolishProvider Provider,
    string LabelText,
    string HelperText,
    string ProviderStatusLabel);

/// <summary>Inline polish status chip and optional fallback banner shown in the Transcribe a File Done card.</summary>
public sealed record FileTranscriptionPolishResultBanner(
    bool ShowViewTabs,
    string StatusChipText,
    bool IsSuccessChip,
    bool ShowFallbackBanner,
    string? FallbackMessage);

/// <summary>Mock transcript and sidecar sample used when <c>ENVIOUSWISPR_UAT_FILE_POLISH_MOCK</c> is set.</summary>
public sealed record FileTranscriptionPolishMockData(
    string FileName,
    TimeSpan Duration,
    string CleanedText,
    string OriginalText,
    bool WasPolished,
    string? FallbackReason,
    TranscriptTimingSidecar TimingSidecar,
    bool ShowStagedViewOnly);

/// <summary>
/// Pure presentation rules for Transcribe a File AI Polish readiness, Cleaned/Original view switching,
/// and deterministic Session 1 UI mock state.
/// </summary>
public static class FileTranscriptionPolishPresentation
{
    public const string CleanWithPolishLabel = "Clean up with AI Polish";
    public const string PolishingStatusText = "Polishing transcript...";
    public const string CleanedTabLabel = "Cleaned";
    public const string OriginalTabLabel = "Original";

    public static FileTranscriptionPolishToggleState DescribeToggleState(
        HistoryPolishReadiness readiness,
        bool? userPreference,
        bool isMockMode = false)
    {
        ArgumentNullException.ThrowIfNull(readiness);

        if (isMockMode)
        {
            return new FileTranscriptionPolishToggleState(
                IsEnabled: true,
                IsChecked: userPreference ?? true,
                readiness.Provider == PolishProvider.None ? PolishProvider.EgOne : readiness.Provider,
                CleanWithPolishLabel,
                "Polishes punctuation, casing, and paragraphing after transcription finishes.",
                "AI Polish ready");
        }

        if (readiness.IsReady)
        {
            return new FileTranscriptionPolishToggleState(
                IsEnabled: true,
                IsChecked: userPreference ?? true,
                readiness.Provider,
                CleanWithPolishLabel,
                $"Polishes punctuation and paragraphing with {readiness.StatusText} after transcription.",
                readiness.StatusText);
        }

        if (!readiness.IsEnabled || readiness.Provider == PolishProvider.None)
        {
            return new FileTranscriptionPolishToggleState(
                IsEnabled: false,
                IsChecked: false,
                PolishProvider.None,
                CleanWithPolishLabel,
                "AI Polish is Off. Enable and configure a provider in AI Polish settings to polish files.",
                "Off");
        }

        var helperText = readiness.Provider switch
        {
            PolishProvider.EgOne =>
                "Finish local AI Polish setup in AI Polish settings before cleaning file transcripts.",
            PolishProvider.Ollama =>
                "Choose a working Ollama endpoint and model in AI Polish settings before cleaning file transcripts.",
            _ =>
                $"Finish AI Polish setup ({readiness.StatusText}) in AI Polish settings before cleaning file transcripts.",
        };

        return new FileTranscriptionPolishToggleState(
            IsEnabled: false,
            IsChecked: false,
            readiness.Provider,
            CleanWithPolishLabel,
            helperText,
            readiness.StatusText);
    }

    public static bool HasAlternateOriginalView(
        bool wasPolished,
        string? cleanedText,
        string? originalText) =>
        wasPolished &&
        !string.IsNullOrWhiteSpace(cleanedText) &&
        !string.IsNullOrWhiteSpace(originalText) &&
        !string.Equals(cleanedText.Trim(), originalText.Trim(), StringComparison.Ordinal);

    public static FileTranscriptionPolishResultBanner DescribeResultBanner(
        bool wasPolished,
        string? cleanedText,
        string? originalText,
        FileTranscriptionResultViewMode activeView,
        string? fallbackReason)
    {
        var showTabs = HasAlternateOriginalView(wasPolished, cleanedText, originalText);
        var hasFallback = !string.IsNullOrWhiteSpace(fallbackReason);

        if (showTabs)
        {
            var chipText = activeView == FileTranscriptionResultViewMode.Original
                ? "Viewing original transcript"
                : "Cleaned with AI Polish";
            return new FileTranscriptionPolishResultBanner(
                ShowViewTabs: true,
                StatusChipText: chipText,
                IsSuccessChip: activeView == FileTranscriptionResultViewMode.Cleaned,
                ShowFallbackBanner: hasFallback,
                FallbackMessage: hasFallback ? fallbackReason : null);
        }

        return new FileTranscriptionPolishResultBanner(
            ShowViewTabs: false,
            StatusChipText: string.Empty,
            IsSuccessChip: false,
            ShowFallbackBanner: hasFallback,
            FallbackMessage: hasFallback ? fallbackReason : null);
    }

    public static FileTranscriptionPolishMockData? TryCreateUatMock(string? rawEnvironmentValue)
    {
        if (string.IsNullOrWhiteSpace(rawEnvironmentValue))
        {
            return null;
        }

        var normalized = rawEnvironmentValue.Trim().ToLowerInvariant();
        if (normalized is not ("1" or "result" or "staged" or "fallback"))
        {
            return null;
        }

        const string originalText =
            "um okay so let us review the windows roadmap for friday morning first we will ship file polish with cleaned and original tabs next week we will run another accuracy pass on noisy laptop mics";
        const string cleanedText =
            "Let's review the Windows roadmap for Friday morning.\n\nFirst, we will ship Transcribe a File AI Polish with Cleaned and Original tabs. Next week, we will run another accuracy pass on noisy laptop microphones.";

        var sidecar = BuildSyntheticTimingSidecar(originalText, totalDurationMs: 135_000);
        var isFallback = normalized == "fallback";
        var isStagedOnly = normalized == "staged";

        return new FileTranscriptionPolishMockData(
            FileName: "product-roadmap-call.wav",
            Duration: TimeSpan.FromSeconds(135),
            CleanedText: isFallback ? originalText : cleanedText,
            OriginalText: originalText,
            WasPolished: !isFallback,
            FallbackReason: isFallback
                ? "AI Polish could not run cleanly, so your original transcript was kept."
                : null,
            TimingSidecar: sidecar,
            ShowStagedViewOnly: isStagedOnly);
    }

    private static TranscriptTimingSidecar BuildSyntheticTimingSidecar(string originalText, int totalDurationMs)
    {
        var spans = new List<TranscriptTimingSpan>();
        var index = 0;
        while (index < originalText.Length)
        {
            while (index < originalText.Length && char.IsWhiteSpace(originalText[index]))
            {
                index++;
            }

            if (index >= originalText.Length)
            {
                break;
            }

            var start = index;
            while (index < originalText.Length && !char.IsWhiteSpace(originalText[index]))
            {
                index++;
            }

            var wordDuration = Math.Max(300, totalDurationMs / 40);
            var startMs = Math.Min(totalDurationMs - 200, spans.Count * wordDuration);
            var endMs = Math.Min(totalDurationMs, startMs + wordDuration - 20);
            spans.Add(new TranscriptTimingSpan(start, index, startMs, Math.Max(startMs + 1, endMs), TranscriptTimingProvenance.Word));
        }

        return new TranscriptTimingSidecar(
            TranscriptTimingSidecar.CurrentVersion,
            TranscriptTimingSidecar.ComputeTextSha256(originalText),
            totalDurationMs,
            spans);
    }
}
