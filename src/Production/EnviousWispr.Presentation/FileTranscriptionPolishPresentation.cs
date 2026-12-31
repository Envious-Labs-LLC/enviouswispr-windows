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
    string ProviderStatusLabel,
    bool IsCloudProvider = false,
    string? DestinationLabel = null);

/// <summary>Truthful privacy disclosure banner beneath the Transcribe a File workflow.</summary>
public sealed record FileTranscriptionPrivacyNotice(
    string Title,
    string Body,
    bool IsLocalOnly);

/// <summary>Caller consent bound to a specific approved polish provider/model and cloud opt-in state.</summary>
public sealed record FileTranscriptionPolishConsent(
    bool Enabled,
    bool AllowCloud,
    PolishProvider ApprovedProvider,
    string? ApprovedModelId = null)
{
    public static FileTranscriptionPolishConsent Disabled { get; } =
        new(Enabled: false, AllowCloud: false, PolishProvider.None, null);
}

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

    public static bool IsCloudOrHostedProvider(PolishProvider provider, bool isOllamaHosted) =>
        provider is PolishProvider.OpenAI or PolishProvider.Anthropic or PolishProvider.Gemini
        || (provider == PolishProvider.Ollama && isOllamaHosted);

    public static string CloudDestinationLabel(PolishProvider provider, bool isOllamaHosted) => provider switch
    {
        PolishProvider.OpenAI => "OpenAI",
        PolishProvider.Anthropic => "Anthropic",
        PolishProvider.Gemini => "Gemini",
        PolishProvider.Ollama when isOllamaHosted => "Ollama's servers",
        _ => "your AI Polish provider",
    };

    public static string CloudDestinationLabelForProviderId(string? providerId, bool isOllamaHosted = false)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return "your cloud AI Polish provider";
        }

        if (providerId.Contains("openai", StringComparison.OrdinalIgnoreCase) ||
            providerId.Contains("chatgpt", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenAI";
        }

        if (providerId.Contains("anthropic", StringComparison.OrdinalIgnoreCase))
        {
            return "Anthropic";
        }

        if (providerId.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            return "Gemini";
        }

        if (providerId.Contains("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return isOllamaHosted ? "Ollama's servers" : "Ollama";
        }

        return "your cloud AI Polish provider";
    }

    public static FileTranscriptionPolishToggleState DescribeToggleState(
        HistoryPolishReadiness readiness,
        bool? userPreference,
        bool isMockMode = false,
        bool isOllamaHosted = false)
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
                "AI Polish ready",
                IsCloudProvider: false,
                DestinationLabel: null);
        }

        var isCloud = IsCloudOrHostedProvider(readiness.Provider, isOllamaHosted);
        var destination = isCloud ? CloudDestinationLabel(readiness.Provider, isOllamaHosted) : null;

        if (readiness.IsReady)
        {
            if (isCloud)
            {
                return new FileTranscriptionPolishToggleState(
                    IsEnabled: true,
                    IsChecked: userPreference ?? false,
                    readiness.Provider,
                    CleanWithPolishLabel,
                    $"Off by default. Turn on to send the finished transcript to {destination} for AI Polish.",
                    readiness.StatusText,
                    IsCloudProvider: true,
                    DestinationLabel: destination);
            }

            return new FileTranscriptionPolishToggleState(
                IsEnabled: true,
                IsChecked: userPreference ?? true,
                readiness.Provider,
                CleanWithPolishLabel,
                $"Polishes punctuation and paragraphing locally with {readiness.StatusText} after transcription.",
                readiness.StatusText,
                IsCloudProvider: false,
                DestinationLabel: null);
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
            PolishProvider.EgOne or PolishProvider.S1Mini =>
                "Finish local AI Polish setup in AI Polish settings before cleaning file transcripts.",
            PolishProvider.Ollama when !isOllamaHosted =>
                "Choose a working Ollama endpoint and model in AI Polish settings before cleaning file transcripts.",
            _ when isCloud =>
                $"Finish {destination} setup in AI Polish settings, then turn this on if you want to send files for cloud AI Polish.",
            _ =>
                $"Finish AI Polish setup ({readiness.StatusText}) in AI Polish settings before cleaning file transcripts.",
        };

        return new FileTranscriptionPolishToggleState(
            IsEnabled: false,
            IsChecked: false,
            readiness.Provider,
            CleanWithPolishLabel,
            helperText,
            readiness.StatusText,
            IsCloudProvider: isCloud,
            DestinationLabel: destination);
    }

    public static FileTranscriptionPrivacyNotice DescribePrivacyNotice(
        FileTranscriptionPolishToggleState toggleState,
        bool resultUsedCloud,
        string? resultCloudProviderId = null,
        bool isOllamaHosted = false)
    {
        ArgumentNullException.ThrowIfNull(toggleState);

        if (resultUsedCloud)
        {
            var destination = string.IsNullOrWhiteSpace(resultCloudProviderId)
                ? toggleState.DestinationLabel ?? "your cloud AI Polish provider"
                : CloudDestinationLabelForProviderId(resultCloudProviderId, isOllamaHosted);
            return new FileTranscriptionPrivacyNotice(
                "Audio stayed on this PC",
                $"Transcription ran locally; Clean up with AI Polish sent this transcript to {destination}.",
                IsLocalOnly: false);
        }

        if (toggleState.IsCloudProvider && toggleState.IsEnabled && toggleState.IsChecked)
        {
            var destination = toggleState.DestinationLabel ?? "your cloud AI Polish provider";
            return new FileTranscriptionPrivacyNotice(
                "Audio stays on this PC",
                $"Transcription stays local. Turning on Clean up with AI Polish sends the finished transcript to {destination}.",
                IsLocalOnly: false);
        }

        return new FileTranscriptionPrivacyNotice(
            "Secure. Private. Local.",
            "Your audio and text both stay on this PC.",
            IsLocalOnly: true);
    }

    public static bool IsConsentAuthorizedForSetup(
        FileTranscriptionPolishConsent? consent,
        PolishProvider activeProvider,
        string? activeModelId,
        bool setupUsesLocalRuntime)
    {
        if (consent is null || !consent.Enabled)
        {
            return false;
        }

        if (activeProvider == PolishProvider.None || consent.ApprovedProvider != activeProvider)
        {
            return false;
        }

        if (!setupUsesLocalRuntime && !consent.AllowCloud)
        {
            return false;
        }

        if (activeProvider == PolishProvider.Ollama &&
            !string.IsNullOrWhiteSpace(activeModelId) &&
            !string.Equals(
                consent.ApprovedModelId?.Trim(),
                activeModelId.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static string? ClassifyPolishBlockCategory(HistoryPolishReadiness readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        if (readiness.IsReady)
        {
            return null;
        }

        if (!readiness.IsEnabled || readiness.Provider == PolishProvider.None)
        {
            return "off";
        }

        var status = readiness.StatusText;
        if (status.Contains("No key", StringComparison.OrdinalIgnoreCase))
        {
            return "no_key";
        }

        if (status.Contains("Key rejected", StringComparison.OrdinalIgnoreCase))
        {
            return "key_rejected";
        }

        if (status.Contains("Sign in", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("Signed out", StringComparison.OrdinalIgnoreCase))
        {
            return "sign_in";
        }

        if (status.Contains("Limit reached", StringComparison.OrdinalIgnoreCase))
        {
            return "limit_reached";
        }

        if (status.Contains("Plan", StringComparison.OrdinalIgnoreCase))
        {
            return "plan_unavailable";
        }

        if (status.Contains("model", StringComparison.OrdinalIgnoreCase))
        {
            return "needs_model";
        }

        if (status.Contains("endpoint", StringComparison.OrdinalIgnoreCase))
        {
            return "invalid_endpoint";
        }

        return "needs_setup";
    }

    public static bool DoesFollowDictationPolishPolicy(
        HistoryPolishReadiness readiness,
        bool isOllamaHosted,
        bool currentChoiceEnabled)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        var defaultEnabled = DescribeToggleState(
            readiness,
            userPreference: null,
            isMockMode: false,
            isOllamaHosted: isOllamaHosted).IsChecked;
        return currentChoiceEnabled == defaultEnabled;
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
