using System.Globalization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>Customer-facing summary details for the selected final transcription engine.</summary>
public sealed record EngineSummaryPresentation(
    string Name,
    string BadgeText,
    string Description,
    string IconGlyph,
    bool ShowWhisperLanguage,
    bool IsRecommended = false);

/// <summary>Runtime installation and download state for one final transcription engine model pack.</summary>
public sealed record SpeechEngineModelState(
    bool IsInstalled,
    bool CanRemove,
    bool CanDownload,
    SpeechModelDelivery DeliveryStage = SpeechModelDelivery.Unknown,
    double? DownloadPercent = null,
    string? StatusDetail = null,
    string? BundleSizeText = null,
    bool RunsOnGraphics = false)
{
    public static SpeechEngineModelState Unknown(string bundleSizeText) => new(
        IsInstalled: false,
        CanRemove: false,
        CanDownload: false,
        DeliveryStage: SpeechModelDelivery.Unknown,
        BundleSizeText: bundleSizeText);
}

/// <summary>Side-by-side presentation model for a final transcription engine card (Parakeet or Whisper).</summary>
public sealed record SpeechEngineCardPresentation(
    FinalAsrEngine Engine,
    string Name,
    string BadgeText,
    string Tagline,
    string ModelName,
    string LanguagesText,
    string BundleSizeText,
    string HardwareNote,
    string Description,
    bool IsSelected,
    bool IsInstalled,
    string StatusText,
    string? StatusDetail,
    bool ShowDownloadButton,
    string DownloadButtonText,
    bool DownloadButtonEnabled,
    bool ShowProgress,
    double DownloadPercent,
    bool ShowCancelButton,
    bool ShowRemoveButton,
    bool RemoveButtonEnabled,
    bool IsRecommended = false)
{
    /// <summary>The row's second line. A detail that already opens with the status says it once.</summary>
    public string RowStatus
    {
        get
        {
            if (StatusDetail is not { Length: > 0 } detail)
            {
                return StatusText;
            }

            // The status's own dots go, or "Downloading..." and its full stop print four.
            var status = StatusText.TrimEnd('.', '…');
            return detail.StartsWith(status, StringComparison.OrdinalIgnoreCase) ? detail : $"{status}. {detail}";
        }
    }
}

/// <summary>Confirmation copy shown before uninstalling a currently active speech engine model.</summary>
public sealed record SpeechEngineRemovalConfirmation(
    string Title,
    string Message,
    string ConfirmButtonText,
    string CancelButtonText);

/// <summary>Result of testing the active local EG-1 helper runtime from the card's More menu.</summary>
public enum EgOneTestLiveStatus
{
    Ready,
    Slow,
    Unreachable,
}

/// <summary>Live probe verdict and optional diagnostic reason for an active EG-1 helper.</summary>
public sealed record EgOneTestLiveOutcome(EgOneTestLiveStatus Status, string? Reason = null);

/// <summary>Static quality, speed, and footprint metadata for one EG-1 tier.</summary>
public sealed record EgOneTierFacts(
    string ModelId,
    string Title,
    string Tagline,
    string Description,
    string QualityText,
    string SpeedText,
    string MemoryText,
    string DefaultDiskSizeText,
    string EnglishScoreText = "",
    string InternationalScoreText = "",
    string CompactMemoryText = "");

/// <summary>Runtime installation and download state for one EG-1 model size.</summary>
public sealed record EgOneModelState(
    string ModelId,
    bool IsInstalled,
    bool CanRemove,
    bool HasBundledManifest,
    SpeechModelDelivery DeliveryStage = SpeechModelDelivery.Missing,
    double? DownloadPercent = null,
    string? StatusDetail = null,
    string? BundleSizeText = null,
    string? InstalledVersion = null)
{
    public static EgOneModelState Unknown(string modelId) => new(
        ModelId: EgOneModelCatalog.NormalizeOrDefault(modelId),
        IsInstalled: false,
        CanRemove: false,
        HasBundledManifest: false,
        DeliveryStage: SpeechModelDelivery.Missing);
}

/// <summary>Presentation model for one selectable EG-1 size card with inline download/remove actions.</summary>
public sealed record EgOneCardPresentation(
    string ModelId,
    string Title,
    string Tagline,
    string Description,
    string QualityText,
    string SpeedText,
    string MemoryText,
    string DiskSizeText,
    string SpecsSummary,
    bool IsRecommended,
    bool IsSelected,
    bool IsInstalled,
    string StatusText,
    string StatusDetail,
    bool ShowDownloadButton,
    string DownloadButtonText,
    bool DownloadButtonEnabled,
    bool ShowProgress,
    double DownloadPercent,
    bool ShowCancelButton,
    bool ShowRemoveButton,
    bool RemoveButtonEnabled,
    string AutomationName,
    bool CanSelect = true,
    bool ShowChooseProviderButton = false,
    EgOneMemoryPresentation? Memory = null,
    string EnglishScoreText = "",
    string InternationalScoreText = "",
    string CompactMemoryText = "",
    bool ShowInUsePill = false,
    bool ShowRecommendedPill = false,
    string CompactFooterText = "",
    bool ShowMoreMenu = false,
    bool CanRefreshLive = false,
    bool CanRemoveMenu = false);

/// <summary>Summary badge and status text for the active AI Polish provider header card.</summary>
public sealed record ActivePolishProviderBadgePresentation(
    string BadgeText,
    string StatusText,
    string ChipStyleKey,
    string ChipTextStyleKey);

/// <summary>Confirmation copy shown before removing an installed EG-1 model size.</summary>
public sealed record EgOneRemovalConfirmation(
    string Title,
    string Message,
    string ConfirmButtonText,
    string CancelButtonText);

/// <summary>A user-facing choice for how soon an idle local EG-1 model releases memory.</summary>
public sealed record PolishUnloadPolicyChoice(PolishUnloadPolicy Policy, string DisplayName);

/// <summary>Visibility and customer-facing copy for the Dictation output language card.</summary>
public sealed record DictationOutputLanguagePresentation(
    bool IsVisible,
    string StatusText);

/// <summary>Pure presentation helpers for the transcription engine, EG-1 sizing, and output language cards.</summary>
public static class EnginePolishPresentation
{
    public static string UnloadPolishModelTitle => Loc.T("Unload polish model after");
    public static string UnloadPolishModelHelp => Loc.T("Frees the polish model's memory after the time you choose. Your next dictation wakes it while you speak; the first one after sleeping may take a moment longer.");
    public static string UnloadPolishModelImmediatelyWarning => Loc.T("The polish model is freed after about 10 seconds without a request. Expect a short wait if you finish speaking before it wakes.");

    public static IReadOnlyList<PolishUnloadPolicyChoice> PolishUnloadPolicyChoices { get; } =
    [
        new(PolishUnloadPolicy.Never, Loc.T("Never")),
        new(PolishUnloadPolicy.Immediately, Loc.T("Immediately")),
        new(PolishUnloadPolicy.TwoMinutes, Loc.T("After 2 minutes")),
        new(PolishUnloadPolicy.FiveMinutes, Loc.T("After 5 minutes")),
        new(PolishUnloadPolicy.TenMinutes, Loc.T("After 10 minutes")),
        new(PolishUnloadPolicy.FifteenMinutes, Loc.T("After 15 minutes")),
        new(PolishUnloadPolicy.SixtyMinutes, Loc.T("After 1 hour")),
    ];
    public const string ParakeetBundleSizeLabel = "638 MB";
    public const string WhisperBundleSizeLabel = "548 MB";
    public const string CohereLargeBundleSizeLabel = "1.4 GB";
    public const string CohereSmallBundleSizeLabel = "368 MB";
    public static string RemovalBlockedBusyNotice => Loc.T("Finish the current dictation or file transcription before removing a speech model.");
    public static string SpeechRetryBlockedBusyNotice => Loc.T("Finish the current dictation or file transcription, then try again.");
    public static string SpeechDownloadBlockedBusyNotice => Loc.T("Finish the current dictation or file transcription, then download.");
    public static string EgOneRemovalBlockedBusyNotice => Loc.T("Finish the current dictation or file transcription before removing this model.");
    public static string EgOneDownloadBlockedBusyNotice => Loc.T("Finish the current dictation or file transcription, then download.");
    public static string ModelDeliveryBusyNotice => Loc.T("Finish the active model download or removal, then try again.");

    /// <summary>
    /// The one sentence about a card that is short on memory, or null when there is nothing to say
    /// (#549). It names the chosen model only where that model was moved off the card.
    /// </summary>
    public static string? GraphicsMemoryNotice(
        GraphicsMemoryPlacement placement,
        string modelName,
        bool cardTooSmall = false) => placement switch
    {
        GraphicsMemoryPlacement.Card => null,
        GraphicsMemoryPlacement.CardButShort => cardTooSmall
            ? Loc.Format("Your graphics card has too little memory for {0}, so dictation may be slower.", modelName)
            : Loc.T("Your graphics card is full, so dictation may be slower until you close games or video apps."),
        GraphicsMemoryPlacement.Processor => cardTooSmall
            ? Loc.Format("Your graphics card has too little memory for {0}, so it is running on your processor.", modelName)
            : Loc.Format("Your graphics card is full, so {0} is running on your processor until you close games or video apps.", modelName),
    };

    /// <summary>
    /// The sentence for what a policy shows now. When only the AI polish model is short, it is about AI
    /// polish and not about the speech model (#562).
    /// </summary>
    public static string? GraphicsMemoryNotice(GraphicsMemoryPolicy policy, string speechModelName)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return GraphicsMemoryNotice(
            policy.Shown,
            policy.OnlyPolishShort ? Loc.T("AI polish", "the model short of memory") : speechModelName,
            policy.ShownCardTooSmall);
    }

    public const string EgOneFullModelId = EgOneModelCatalog.FullId;
    public const string EgOneMiniModelId = EgOneModelCatalog.MiniId;
    public const string EgOneMicroModelId = EgOneModelCatalog.MicroId;

    public static EngineSummaryPresentation DescribeEngine(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Whisper => new EngineSummaryPresentation(
            Name: "Whisper",
            BadgeText: Loc.T("99+ languages"),
            Description: Loc.T("Multilingual speech recognition for 99+ languages (548 MB). Best with a graphics card; slower on processor-only PCs."),
            IconGlyph: "\uE774",
            ShowWhisperLanguage: true,
            IsRecommended: false),
        FinalAsrEngine.Parakeet => new EngineSummaryPresentation(
            Name: "Parakeet",
            BadgeText: Loc.T("Recommended"),
            Description: Loc.T("Fast local speech recognition for 25 languages (638 MB) that runs smoothly on most PCs."),
            IconGlyph: "\uE945",
            ShowWhisperLanguage: true,
            IsRecommended: true),
        FinalAsrEngine.CohereLarge => new EngineSummaryPresentation(
            Name: "Cohere Large",
            BadgeText: Loc.T("14 languages"),
            Description: Loc.T("Very accurate local speech recognition for 14 languages (1.4 GB)."),
            IconGlyph: "\uF272",
            ShowWhisperLanguage: true,
            IsRecommended: false),
        FinalAsrEngine.CohereSmall => new EngineSummaryPresentation(
            Name: "Cohere Small",
            BadgeText: Loc.T("14 languages"),
            Description: Loc.T("Small local speech recognition for 14 languages (368 MB) that is quick even without a graphics card."),
            IconGlyph: "\uEC0A",
            ShowWhisperLanguage: true,
            IsRecommended: false),
    };

    public static EngineSummaryPresentation DescribeEngine(
        FinalAsrEngine engine,
        FinalAsrEngine? recommendedEngine,
        string? recommendedBadgeText = null)
    {
        var baseSummary = DescribeEngine(engine);
        if (recommendedEngine is not { } recommended)
        {
            return baseSummary;
        }

        var isRecommended = engine == recommended;
        var badgeText = isRecommended
            ? (string.IsNullOrWhiteSpace(recommendedBadgeText) ? Loc.T("Recommended") : recommendedBadgeText.Trim())
            : LanguagesLabel(engine);
        return baseSummary with
        {
            BadgeText = badgeText,
            IsRecommended = isRecommended,
        };
    }

    public static string DefaultBundleSizeLabel(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Whisper => WhisperBundleSizeLabel,
        FinalAsrEngine.Parakeet => ParakeetBundleSizeLabel,
        FinalAsrEngine.CohereLarge => CohereLargeBundleSizeLabel,
        FinalAsrEngine.CohereSmall => CohereSmallBundleSizeLabel,
    };

    private static string LanguagesLabel(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Whisper => Loc.T("99+ languages"),
        FinalAsrEngine.Parakeet => Loc.T("25 languages"),
        FinalAsrEngine.CohereLarge or FinalAsrEngine.CohereSmall => Loc.T("14 languages"),
    };

    /// <summary>The two words the chooser says about a model, and how many languages it knows.</summary>
    public static (string Tagline, string Languages) DescribeModelChoice(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Parakeet => (Loc.T("Good all-rounder"), "25"),
        FinalAsrEngine.CohereLarge => (Loc.T("Most accurate"), "14"),
        FinalAsrEngine.CohereSmall => (Loc.T("Smallest"), "14"),
        FinalAsrEngine.Whisper => (Loc.T("Most languages"), "99+"),
    };

    /// <summary>The size shown beside each model, as bytes, for the space the installed ones take.</summary>
    public static long ModelBytes(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Parakeet => 638L * 1024 * 1024,
        FinalAsrEngine.Whisper => 548L * 1024 * 1024,
        FinalAsrEngine.CohereLarge => 1_434L * 1024 * 1024,
        FinalAsrEngine.CohereSmall => 368L * 1024 * 1024,
    };

    /// <summary>
    /// Seconds from the end of 30 seconds of speech to the words, measured in this app's own speech
    /// process on a fast desktop PC: on its graphics card, or on its processor.
    /// </summary>
    /// <remarks>
    /// MEASURE A CARD FIGURE AFTER A PAUSE. A card drops to its idle clocks between dictations, and the take
    /// that follows is the one a person waits for. Straight after another take: Whisper 0.11 s, Cohere Large
    /// 0.23 s, Cohere Small 0.16 s. After a pause: 0.39, 0.61 and 0.60 s (#547).
    /// </remarks>
    public static string WaitTimeText(FinalAsrEngine engine, bool onGraphics) => (engine, onGraphics) switch
    {
        (FinalAsrEngine.Whisper, true) => Loc.T("0.4 s"),
        (FinalAsrEngine.Whisper, false) => Loc.T("4.5 s"),
        // Parakeet stays on the processor, whatever the card. Measured in the app itself, where parts are read while
        // the person speaks: release to words for three 30 second dictations at normal priority, the middle one of
        // 0.22, 0.29 and 0.37 s (#633).
        (FinalAsrEngine.Parakeet, _) => Loc.T("0.3 s"),
        (FinalAsrEngine.CohereLarge, true) => Loc.T("0.6 s"),
        // Cohere Large on the processor, measured the same way as Parakeet: 0.58, 0.64 and 1.10 s (#633).
        (FinalAsrEngine.CohereLarge, false) => Loc.T("0.6 s"),
        (FinalAsrEngine.CohereSmall, true) => Loc.T("0.6 s"),
        (FinalAsrEngine.CohereSmall, false) => Loc.T("0.6 s"),
    };

    public static string SpeechModelFootnote(long installedBytes)
    {
        var wait = Loc.T("Wait time: after 30 seconds of speech on a fast desktop PC. Yours may take longer.");
        return installedBytes <= 0
            ? wait
            : wait + " " + Loc.Format("{0} used on this PC.", GigabytesUsed(installedBytes));
    }

    // English keeps the number as Windows writes it; another language writes a size its own way.
    private static string GigabytesUsed(long bytes)
    {
        return SizeText.Measured(bytes / (1024d * 1024 * 1024), "0.0", "GB", Loc.Language);
    }

    public static SpeechEngineCardPresentation DescribeEngineCard(
        FinalAsrEngine engine,
        FinalAsrEngine selectedEngine,
        SpeechEngineModelState state,
        bool otherDownloadInFlight) =>
        DescribeEngineCard(
            engine,
            selectedEngine,
            state,
            otherDownloadInFlight,
            recommendedEngine: null,
            recommendedBadgeText: null);

    public static SpeechEngineCardPresentation DescribeEngineCard(
        FinalAsrEngine engine,
        FinalAsrEngine selectedEngine,
        SpeechEngineModelState state,
        bool otherDownloadInFlight,
        FinalAsrEngine? recommendedEngine,
        string? recommendedBadgeText = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var summary = DescribeEngine(engine, recommendedEngine, recommendedBadgeText);
        var bundleSize = SizeText.Shown(
            string.IsNullOrWhiteSpace(state.BundleSizeText) ? DefaultBundleSizeLabel(engine) : state.BundleSizeText,
            Loc.Language);
        var hardwareNote = engine switch
        {
            FinalAsrEngine.Whisper => Loc.T("Best with a graphics card"),
            FinalAsrEngine.Parakeet => Loc.T("Runs fast on CPU"),
            FinalAsrEngine.CohereLarge => Loc.T("Uses your graphics card"),
            FinalAsrEngine.CohereSmall => Loc.T("Runs fast on CPU"),
        };
        // The row's words and its spoken name come from one place.
        var tagline = DescribeModelChoice(engine).Tagline;
        var isDownloading = state.DeliveryStage == SpeechModelDelivery.Downloading;
        var isActivating = state.DeliveryStage == SpeechModelDelivery.Activating;
        var showDownload = !state.IsInstalled &&
            state.CanDownload &&
            state.DeliveryStage is not (SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating or SpeechModelDelivery.CannotDownload);
        var downloadLabel = state.DeliveryStage is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled
            ? Loc.Format("Retry ({0})", bundleSize)
            : Loc.Format("Download ({0})", bundleSize);
        var statusText = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading => Loc.T("Downloading..."),
            SpeechModelDelivery.Activating => Loc.T("Starting..."),
            SpeechModelDelivery.Failed => Loc.T("Download failed"),
            SpeechModelDelivery.Cancelled => Loc.T("Download cancelled"),
            SpeechModelDelivery.CannotDownload => Loc.T("Unavailable"),
            _ => state.IsInstalled ? Loc.T("Installed") : Loc.T("Not installed"),
        };
        var detail = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating or SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled or SpeechModelDelivery.CannotDownload
                => state.StatusDetail,
            _ => state.IsInstalled ? Loc.T("Verified on this PC for offline dictation.") : Loc.Format("Ready to download ({0}).", bundleSize),
        };

        return new SpeechEngineCardPresentation(
            Engine: engine,
            Name: summary.Name,
            BadgeText: summary.BadgeText,
            Tagline: tagline,
            ModelName: SpeechModels.For(engine).ModelId,
            LanguagesText: LanguagesLabel(engine),
            BundleSizeText: bundleSize,
            HardwareNote: hardwareNote,
            Description: summary.Description,
            IsSelected: engine == selectedEngine,
            IsInstalled: state.IsInstalled,
            StatusText: statusText,
            StatusDetail: detail,
            ShowDownloadButton: showDownload,
            DownloadButtonText: downloadLabel,
            DownloadButtonEnabled: !otherDownloadInFlight,
            ShowProgress: isDownloading && state.DownloadPercent is not null,
            DownloadPercent: state.DownloadPercent ?? 0,
            ShowCancelButton: isDownloading,
            ShowRemoveButton: state.IsInstalled && state.CanRemove && !isDownloading && !isActivating,
            RemoveButtonEnabled: !otherDownloadInFlight,
            IsRecommended: summary.IsRecommended);
    }

    /// <summary>Whether removing an engine must ask first.</summary>
    /// <remarks>
    /// THE SELECTED ENGINE ALWAYS ASKS, because removing it pauses transcription that is in use.
    /// An unselected Parakeet asks only when Live Preview runs on Parakeet; an unselected Whisper
    /// drives no confirmation because removing it stops nothing that is running. This is the SAME
    /// rule the removal dialog text below describes, so the question and the words can never
    /// drift apart. The caller reads settings and live-preview state; this only decides.
    /// </remarks>
    public static bool RequiresRemovalConfirmation(
        FinalAsrEngine engine,
        bool livePreviewUsesParakeet,
        bool isSelectedFinalEngine) =>
        isSelectedFinalEngine ||
        (engine == FinalAsrEngine.Parakeet && livePreviewUsesParakeet);

    public static SpeechEngineRemovalConfirmation DescribeActiveEngineRemovalDialog(
        FinalAsrEngine engine,
        bool livePreviewUsesParakeet,
        bool isSelectedFinalEngine = true)
    {
        return engine switch
        {
            FinalAsrEngine.Whisper => new SpeechEngineRemovalConfirmation(
                Title: Loc.T("Remove Whisper model?"),
                Message: Loc.T("Whisper is currently selected for dictation. Removing it pauses final Whisper transcription until you download it again or switch to Parakeet."),
                ConfirmButtonText: Loc.T("Remove model"),
                CancelButtonText: Loc.T("Keep model")),
            FinalAsrEngine.Parakeet => DescribeParakeetRemovalDialog(livePreviewUsesParakeet, isSelectedFinalEngine),
            FinalAsrEngine.CohereLarge => DescribeCohereRemovalDialog(SpeechModels.CohereLarge.Name),
            FinalAsrEngine.CohereSmall => DescribeCohereRemovalDialog(SpeechModels.CohereSmall.Name),
        };
    }

    /// <summary>For a model dictation does not use and EnviousMeet does: <paramref name="meetingNote"/> is the whole reason to ask.</summary>
    public static SpeechEngineRemovalConfirmation DescribeMeetingModelRemovalDialog(FinalAsrEngine engine, string meetingNote) => new(
        Title: Loc.Format("Remove {0} model?", SpeechModels.For(engine).Name),
        Message: meetingNote,
        ConfirmButtonText: Loc.T("Remove model"),
        CancelButtonText: Loc.T("Keep model"));

    /// <summary>For a model taking dictation although another one is chosen.</summary>
    public static SpeechEngineRemovalConfirmation DescribeRunningModelRemovalDialog(FinalAsrEngine engine)
    {
        var name = SpeechModels.For(engine).Name;
        return new(
            Title: Loc.Format("Remove {0} model?", name),
            Message: Loc.Format("{0} is taking dictation right now. After you remove it, EnviousWispr uses another model on this PC if there is one.", name),
            ConfirmButtonText: Loc.T("Remove model"),
            CancelButtonText: Loc.T("Keep model"));
    }

    private static SpeechEngineRemovalConfirmation DescribeCohereRemovalDialog(string name) => new(
        Title: Loc.Format("Remove {0} model?", name),
        Message: Loc.Format("{0} is currently selected for dictation. Removing it pauses dictation until you download it again or switch to another speech model.", name),
        ConfirmButtonText: Loc.T("Remove model"),
        CancelButtonText: Loc.T("Keep model"));

    private static SpeechEngineRemovalConfirmation DescribeParakeetRemovalDialog(
        bool livePreviewUsesParakeet,
        bool isSelectedFinalEngine)
    {
        if (!isSelectedFinalEngine)
        {
            return new SpeechEngineRemovalConfirmation(
                Title: Loc.T("Remove Parakeet model?"),
                Message: Loc.T("Parakeet is currently powering Live Preview. Removing it keeps Whisper active for dictation, while Parakeet Live Preview will be unavailable until you download Parakeet again."),
                ConfirmButtonText: Loc.T("Remove model"),
                CancelButtonText: Loc.T("Keep model"));
        }

        var previewSentence = livePreviewUsesParakeet
            ? Loc.T("Parakeet Live Preview will also become unavailable until Parakeet is downloaded again.")
            : Loc.T("Parakeet Live Preview will remain unavailable while Parakeet is removed.");
        return new SpeechEngineRemovalConfirmation(
            Title: Loc.T("Remove Parakeet model?"),
            Message: Loc.T("Parakeet is currently selected for dictation. Removing it pauses final Parakeet transcription until you download it again or switch to Whisper.") +
                " " + previewSentence,
            ConfirmButtonText: Loc.T("Remove model"),
            CancelButtonText: Loc.T("Keep model"));
    }

    // EG-1 SIZES ONLY. S1-mini is its own choice and is never a size, so here it reads as not one (#841).
    public static string NormalizeEgOneModelId(string? modelId) =>
        EgOneModelCatalog.IsSize(modelId) ? EgOneModelCatalog.NormalizeOrDefault(modelId) : EgOneModelCatalog.FullId;

    public static string? NormalizeOptionalEgOneModelId(string? modelId) =>
        EgOneModelCatalog.IsSize(modelId) ? EgOneModelCatalog.NormalizeOrDefault(modelId) : null;

    public static bool IsKnownEgOneModelId(string? modelId) =>
        EgOneModelCatalog.IsSize(modelId);

    public static string EgOneMeasuredOnFootnote => Loc.T("Scores measured on the Mac versions of these models.");

    public static EgOneTierFacts DescribeEgOneTier(string? modelId) =>
        NormalizeEgOneModelId(modelId) switch
        {
            EgOneMiniModelId => new EgOneTierFacts(
                ModelId: EgOneMiniModelId,
                Title: "EG-1 Mini",
                Tagline: Loc.T("Balanced speed and quality"),
                Description: Loc.T("High accuracy at roughly half the size of EG-1. Ideal for everyday laptops and fast GPU-accelerated polish."),
                QualityText: Loc.T("High accuracy"),
                SpeedText: Loc.T("Fast"),
                MemoryText: Loc.T("~1.6 GB memory"),
                DefaultDiskSizeText: "~1.4 GB disk",
                EnglishScoreText: Loc.Format("{0}%", 96),
                InternationalScoreText: Loc.Format("{0}%", 82),
                CompactMemoryText: "~1.6 GB"),
            EgOneMicroModelId => new EgOneTierFacts(
                ModelId: EgOneMicroModelId,
                Title: "EG-1 Micro",
                Tagline: Loc.T("Smallest and fastest"),
                Description: Loc.T("Ultra-lightweight model built for fast local polish on CPU-only laptops and PCs with tighter memory."),
                QualityText: Loc.T("Fast lightweight polish"),
                SpeedText: Loc.T("Fastest"),
                MemoryText: Loc.T("~1.0 GB memory"),
                DefaultDiskSizeText: "~520 MB disk",
                EnglishScoreText: Loc.Format("{0}%", 92),
                InternationalScoreText: Loc.Format("{0}%", 71),
                CompactMemoryText: "~1.0 GB"),
            _ => new EgOneTierFacts(
                ModelId: EgOneFullModelId,
                Title: "EG-1",
                Tagline: Loc.T("Best quality"),
                Description: Loc.T("The most accurate of the three EG-1 sizes. Best on PCs with 24 GB+ RAM and GPU acceleration for long dictation and multilingual cleanup."),
                QualityText: Loc.T("Best accuracy"),
                SpeedText: Loc.T("Standard speed"),
                MemoryText: Loc.T("~3.4 GB memory"),
                DefaultDiskSizeText: "~3.0 GB disk",
                EnglishScoreText: Loc.Format("{0}%", 97),
                InternationalScoreText: Loc.Format("{0}%", 86),
                CompactMemoryText: "~3.4 GB"),
        };

    /// <summary>The name of a model the app runs itself: an EG-1 size, or S1-mini.</summary>
    public static string LocalModelTitle(string? modelId) =>
        IsS1Mini(modelId) ? "S1-mini" : DescribeEgOneTier(modelId).Title;

    private static bool IsS1Mini(string? modelId) =>
        EgOneModelCatalog.TryNormalize(modelId, out var normalized) && normalized == EgOneModelCatalog.S1MiniId;

    public static string DescribeEgOneUnavailableNotice(string? modelId)
    {
        return Loc.Format("{0} is not available to download in this version yet. Choose another AI Polish provider, such as OpenAI, Claude, Gemini, or Ollama.", LocalModelTitle(modelId));
    }

    public static ActivePolishProviderBadgePresentation DescribeActivePolishProvider(
        PolishProvider provider,
        EgOneModelState? selectedEgOneState,
        bool egOneServerExists,
        bool isOllamaHosted) =>
        DescribeActivePolishProvider(
            provider,
            selectedEgOneState,
            egOneServerExists,
            isOllamaHosted,
            OpenAiAuthMode.ApiKey,
            chatGptSession: null,
            chatGptStorageUnreadable: false);

    public static ActivePolishProviderBadgePresentation DescribeActivePolishProvider(
        PolishProvider provider,
        EgOneModelState? selectedEgOneState,
        bool egOneServerExists,
        bool isOllamaHosted,
        OpenAiAuthMode openAiAuthMode,
        ChatGptSessionSnapshot? chatGptSession = null,
        bool chatGptStorageUnreadable = false)
    {
        switch (provider)
        {
            case PolishProvider.EgOne:
                if (selectedEgOneState?.DeliveryStage == SpeechModelDelivery.Downloading)
                {
                    return new ActivePolishProviderBadgePresentation(
                        BadgeText: Loc.T("Downloading..."),
                        StatusText: Loc.T("Preparing EG-1 on this PC."),
                        ChipStyleKey: "BrandAccentChipStyle",
                        ChipTextStyleKey: "BrandAccentChipTextStyle");
                }

                if (selectedEgOneState?.DeliveryStage == SpeechModelDelivery.Activating)
                {
                    return new ActivePolishProviderBadgePresentation(
                        BadgeText: Loc.T("Activating..."),
                        StatusText: Loc.T("Activating EG-1 on this PC."),
                        ChipStyleKey: "BrandAccentChipStyle",
                        ChipTextStyleKey: "BrandAccentChipTextStyle");
                }

                if (selectedEgOneState?.IsInstalled == true && egOneServerExists)
                {
                    return new ActivePolishProviderBadgePresentation(
                        BadgeText: Loc.T("On this PC"),
                        StatusText: Loc.T("Our model for cleaning up dictation on this PC."),
                        ChipStyleKey: "BrandSuccessChipStyle",
                        ChipTextStyleKey: "BrandSuccessChipTextStyle");
                }

                if (selectedEgOneState?.IsInstalled == true)
                {
                    return new ActivePolishProviderBadgePresentation(
                        BadgeText: Loc.T("Needs setup"),
                        StatusText: Loc.T("EG-1 model files are present, but the local EG-1 runtime was not found."),
                        ChipStyleKey: "BrandNeutralChipStyle",
                        ChipTextStyleKey: "BrandNeutralChipTextStyle");
                }

                return new ActivePolishProviderBadgePresentation(
                    BadgeText: Loc.T("Not installed"),
                    StatusText: selectedEgOneState?.HasBundledManifest == true
                        ? Loc.T("Download an EG-1 model size below to run offline dictation polish on this PC.")
                        : Loc.T("EG-1 is not installed on this PC. Choose another AI Polish provider below."),
                    ChipStyleKey: "BrandNeutralChipStyle",
                    ChipTextStyleKey: "BrandNeutralChipTextStyle");

            case PolishProvider.S1Mini:
                return DescribeS1MiniBadge(selectedEgOneState, egOneServerExists);

            case PolishProvider.Ollama:
                return new ActivePolishProviderBadgePresentation(
                    BadgeText: isOllamaHosted ? Loc.T("Runs on Ollama's servers") : Loc.T("On this PC"),
                    StatusText: Loc.T("Local models on this PC or hosted models on Ollama's servers."),
                    ChipStyleKey: "BrandAccentChipStyle",
                    ChipTextStyleKey: "BrandAccentChipTextStyle");

            case PolishProvider.OpenAI:
                if (openAiAuthMode == OpenAiAuthMode.ChatGptPlan)
                {
                    return ChatGptSignInPresentation.DescribeProviderBadge(
                        openAiAuthMode,
                        chatGptSession,
                        chatGptStorageUnreadable)!;
                }

                return new ActivePolishProviderBadgePresentation(
                    BadgeText: Loc.T("Cloud"),
                    StatusText: Loc.T("OpenAI GPT models (requires your API key)."),
                    ChipStyleKey: "BrandAccentChipStyle",
                    ChipTextStyleKey: "BrandAccentChipTextStyle");

            case PolishProvider.Anthropic:
                return new ActivePolishProviderBadgePresentation(
                    BadgeText: Loc.T("Cloud"),
                    StatusText: Loc.T("Anthropic Claude models (requires your API key)."),
                    ChipStyleKey: "BrandAccentChipStyle",
                    ChipTextStyleKey: "BrandAccentChipTextStyle");

            case PolishProvider.Gemini:
                return new ActivePolishProviderBadgePresentation(
                    BadgeText: Loc.T("Cloud"),
                    StatusText: Loc.T("Google Gemini models (requires your API key)."),
                    ChipStyleKey: "BrandAccentChipStyle",
                    ChipTextStyleKey: "BrandAccentChipTextStyle");

            default:
                return new ActivePolishProviderBadgePresentation(
                    BadgeText: Loc.T("Off"),
                    StatusText: Loc.T("AI Polish is disabled."),
                    ChipStyleKey: "BrandNeutralChipStyle",
                    ChipTextStyleKey: "BrandNeutralChipTextStyle");
        }
    }

    private static ActivePolishProviderBadgePresentation DescribeS1MiniBadge(
        EgOneModelState? state,
        bool serverExists)
    {
        var (badge, status, chip) = state switch
        {
            { DeliveryStage: SpeechModelDelivery.Downloading } =>
                (Loc.T("Downloading..."), Loc.T("Preparing S1-mini on this PC."), "Accent"),
            { DeliveryStage: SpeechModelDelivery.Activating } =>
                (Loc.T("Activating..."), Loc.T("Activating S1-mini on this PC."), "Accent"),
            { IsInstalled: true } when serverExists =>
                (Loc.T("On this PC"), Loc.T("Small model by Superwhisper, on this PC and happiest in English."), "Success"),
            { IsInstalled: true } =>
                (Loc.T("Needs setup"), Loc.T("S1-mini model files are present, but the local runtime was not found."), "Neutral"),
            { HasBundledManifest: true } =>
                (Loc.T("Not installed"), Loc.T("Download S1-mini below to run offline dictation polish on this PC."), "Neutral"),
            _ => (Loc.T("Not installed"), Loc.T("S1-mini is not installed on this PC. Choose another AI Polish provider below."), "Neutral"),
        };
        return new ActivePolishProviderBadgePresentation(
            BadgeText: badge,
            StatusText: status,
            ChipStyleKey: $"Brand{chip}ChipStyle",
            ChipTextStyleKey: $"Brand{chip}ChipTextStyle");
    }

    public static EgOneCardPresentation DescribeEgOneCard(
        string modelId,
        string selectedModelId,
        string? recommendedModelId,
        EgOneModelState state,
        bool otherDownloadInFlight,
        bool serverExecutableExists,
        ulong? totalPhysicalMemoryBytes = null,
        ulong? systemUsedMemoryBytes = null,
        EgOneServerActivity serverActivity = EgOneServerActivity.Inactive,
        bool? isLightestOverride = null,
        string? loadedModelId = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        var normalizedId = NormalizeEgOneModelId(modelId);
        var facts = DescribeEgOneTier(normalizedId);
        var sizeLabel = string.IsNullOrWhiteSpace(state.BundleSizeText)
            ? facts.DefaultDiskSizeText
            : state.BundleSizeText;
        var compactDiskSize = SizeText.Shown(StripDiskSuffix(sizeLabel), Loc.Language);
        var diskSizeText = sizeLabel.EndsWith(" disk", StringComparison.OrdinalIgnoreCase)
            ? Loc.Format("{0} disk", compactDiskSize)
            : compactDiskSize;
        var isSelected = string.Equals(normalizedId, NormalizeEgOneModelId(selectedModelId), StringComparison.Ordinal);
        var isRecommended = string.Equals(normalizedId, recommendedModelId, StringComparison.Ordinal);
        var isDownloading = state.DeliveryStage == SpeechModelDelivery.Downloading;
        var isActivating = state.DeliveryStage == SpeechModelDelivery.Activating;
        var isDownloadAvailable = state.HasBundledManifest && state.DeliveryStage != SpeechModelDelivery.CannotDownload;
        var isUnavailable = !state.IsInstalled && !isDownloadAvailable && !isDownloading && !isActivating;

        var statusText = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading => Loc.T("Downloading..."),
            SpeechModelDelivery.Activating => Loc.T("Activating..."),
            SpeechModelDelivery.Failed => Loc.T("Download failed"),
            SpeechModelDelivery.Cancelled => Loc.T("Download cancelled"),
            _ when state.IsInstalled => isSelected && serverExecutableExists ? Loc.T("Installed · Ready") : Loc.T("Installed"),
            _ when isUnavailable => Loc.T("Not available yet"),
            _ => Loc.T("Not installed"),
        };

        var statusDetail = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating or SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled
                when !string.IsNullOrWhiteSpace(state.StatusDetail) => state.StatusDetail!,
            _ when isUnavailable => DescribeEgOneUnavailableNotice(normalizedId),
            _ when state.IsInstalled => serverExecutableExists
                ? Loc.T("Verified on this PC for offline dictation polish.")
                : Loc.T("Local model files found on this PC. EG-1 runtime executable was not found."),
            _ => Loc.Format("Not downloaded yet ({0}).", diskSizeText),
        };

        var showDownloadButton = !state.IsInstalled &&
            !isDownloading &&
            !isActivating &&
            isDownloadAvailable;

        var downloadButtonText = state.DeliveryStage is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled
            ? Loc.T("Retry download")
            : state.HasBundledManifest && !string.IsNullOrWhiteSpace(state.BundleSizeText)
                ? Loc.Format("Download ({0})", compactDiskSize)
                : Loc.T("Download");

        var canSelect = state.IsInstalled || isDownloadAvailable || isDownloading || isActivating || isSelected;
        var showChooseProviderButton = isSelected && isUnavailable;

        var specsSummary = $"{facts.QualityText} · {facts.SpeedText} · {facts.MemoryText} · {diskSizeText}";
        var isLightest = isLightestOverride ?? string.Equals(normalizedId, EgOneMicroModelId, StringComparison.Ordinal);
        var memory = EgOneMemoryBarPresentation.Describe(
            normalizedId,
            facts.Title,
            totalPhysicalMemoryBytes,
            systemUsedMemoryBytes,
            serverActivity,
            isLightest,
            loadedModelId: loadedModelId);
        var automationName = isRecommended
            ? $"{facts.Title}. {Loc.T("Best for this PC")}. {facts.Tagline}. {facts.Description} {memory.AccessibilityValue}"
            : $"{facts.Title}. {facts.Tagline}. {facts.Description} {memory.AccessibilityValue}";

        var showInUsePill = isSelected && state.IsInstalled && serverExecutableExists;
        var showRecommendedPill = !showInUsePill && isRecommended;
        var versionTag = string.IsNullOrWhiteSpace(state.InstalledVersion)
            ? null
            : state.InstalledVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? state.InstalledVersion
                : $"v{state.InstalledVersion}";
        var compactFooterText = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading => Loc.T("Downloading..."),
            SpeechModelDelivery.Activating => Loc.T("Activating..."),
            SpeechModelDelivery.Failed => Loc.T("Download failed"),
            SpeechModelDelivery.Cancelled => Loc.T("Download cancelled"),
            _ when state.IsInstalled && !serverExecutableExists => Loc.Format("Installed \u00B7 {0} (runtime needed)", compactDiskSize),
            _ when state.IsInstalled && versionTag is not null => Loc.Format("Installed \u00B7 {0} \u00B7 {1}", versionTag, compactDiskSize),
            _ when state.IsInstalled => Loc.Format("Installed \u00B7 {0}", compactDiskSize),
            _ when isUnavailable => Loc.T("Not available yet"),
            // The Download button beside it already names the size.
            _ when showDownloadButton => Loc.T("Not installed"),
            _ => Loc.Format("Not installed \u00B7 {0}", compactDiskSize),
        };
        var canRefreshLive = showInUsePill && !isDownloading && !isActivating;
        var canRemoveMenu = state.IsInstalled && state.CanRemove && !isDownloading && !isActivating;
        var showMoreMenu = canRemoveMenu || canRefreshLive;

        return new EgOneCardPresentation(
            ModelId: normalizedId,
            Title: facts.Title,
            Tagline: facts.Tagline,
            Description: facts.Description,
            QualityText: facts.QualityText,
            SpeedText: facts.SpeedText,
            MemoryText: facts.MemoryText,
            DiskSizeText: diskSizeText,
            SpecsSummary: specsSummary,
            IsRecommended: isRecommended,
            IsSelected: isSelected,
            IsInstalled: state.IsInstalled,
            StatusText: statusText,
            StatusDetail: statusDetail,
            ShowDownloadButton: showDownloadButton,
            DownloadButtonText: downloadButtonText,
            DownloadButtonEnabled: !otherDownloadInFlight,
            ShowProgress: isDownloading && state.DownloadPercent is not null,
            DownloadPercent: state.DownloadPercent ?? 0,
            ShowCancelButton: isDownloading,
            ShowRemoveButton: canRemoveMenu,
            RemoveButtonEnabled: !otherDownloadInFlight,
            AutomationName: automationName,
            CanSelect: canSelect,
            ShowChooseProviderButton: showChooseProviderButton,
            Memory: memory,
            EnglishScoreText: facts.EnglishScoreText,
            InternationalScoreText: facts.InternationalScoreText,
            CompactMemoryText: SizeText.Shown(facts.CompactMemoryText, Loc.Language),
            ShowInUsePill: showInUsePill,
            ShowRecommendedPill: showRecommendedPill,
            CompactFooterText: compactFooterText,
            ShowMoreMenu: showMoreMenu,
            CanRefreshLive: canRefreshLive,
            CanRemoveMenu: canRemoveMenu);
    }

    private static string StripDiskSuffix(string sizeText) =>
        sizeText.EndsWith(" disk", StringComparison.OrdinalIgnoreCase)
            ? sizeText[..^5].TrimEnd()
            : sizeText;

    public static EgOneRemovalConfirmation DescribeEgOneRemovalDialog(
        string? modelId,
        bool isCurrentlySelected,
        bool egOneActiveProvider)
    {
        if (IsS1Mini(modelId))
        {
            return new EgOneRemovalConfirmation(
                Title: Loc.T("Remove S1-mini?"),
                Message: Loc.T("S1-mini is currently selected for AI Polish. Removing it deletes the local model file from this PC and stops S1-mini polish until you download it again or switch providers."),
                ConfirmButtonText: Loc.T("Remove model"),
                CancelButtonText: Loc.T("Keep model"));
        }

        var tier = DescribeEgOneTier(modelId);
        var message = isCurrentlySelected && egOneActiveProvider
            ? Loc.Format("{0} is currently selected for AI Polish. Removing it deletes the local model files from this PC and stops offline EG-1 polish until you download a size again or switch providers.", tier.Title)
            : Loc.Format("{0} is currently selected as your EG-1 size. Removing it deletes its local model files from this PC until you download it again.", tier.Title);

        return new EgOneRemovalConfirmation(
            Title: Loc.Format("Remove {0}?", tier.Title),
            Message: message,
            ConfirmButtonText: Loc.T("Remove model"),
            CancelButtonText: Loc.T("Keep model"));
    }

    public static string FormatEgOneInstallStatus(bool serverExecutableExists, bool modelFileExists) =>
        serverExecutableExists && modelFileExists
            ? Loc.T("Ready on this PC")
            : Loc.T("Not installed yet (local model files required)");

    /// <param name="canTranslate">Whether the saved polish model is one Record and translate can use.</param>
    /// <param name="isReady">Whether that model can be used now: it has its key or sign-in.</param>
    public static DictationOutputLanguagePresentation DescribeDictationOutputLanguage(
        PolishProvider provider,
        bool canTranslate,
        bool isReady) =>
        provider == PolishProvider.None
            ? new DictationOutputLanguagePresentation(IsVisible: false, StatusText: string.Empty)
            : new DictationOutputLanguagePresentation(
                IsVisible: true,
                StatusText: !canTranslate
                    ? Loc.T("To turn this on, choose a cloud model here, then set a shortcut for Record and translate on the Keybinds page.")
                    : !isReady
                        ? Loc.T("Finish setting up this model above, then set a shortcut for Record and translate on the Keybinds page.")
                        : Loc.T("To translate a dictation, set a shortcut for Record and translate on the Keybinds page."));
}
