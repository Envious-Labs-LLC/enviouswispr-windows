using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;

namespace EnviousWispr.Presentation;

/// <summary>What the S1-mini card on the AI Polish page says and which buttons it shows.</summary>
public sealed record S1MiniCardPresentation(
    string SpecsText,
    string StatusText,
    bool ShowDownloadButton,
    string DownloadButtonText,
    bool DownloadButtonEnabled,
    bool ShowProgress,
    double DownloadPercent,
    bool ShowCancelButton,
    bool ShowRemoveButton,
    bool RemoveButtonEnabled);

public static class S1MiniPresentation
{
    // THE NAME AND THE MAKER ARE THE LICENCE'S OWN SPELLING: "S1-mini" by "Superwhisper". Ref: #841.
    public const string Name = "S1-mini";
    public const string MakerLine = "by Superwhisper";
    public static string Description => Loc.T("A small model that cleans up dictation on this PC. Tone, structure and context steer how the result reads.");

    // Windows counts 1 MB as 1024 x 1024 bytes, as the progress line does. The Mac says 484 MB because it counts in 1000s.
    public const string DownloadSizeText = "462 MB";

    /// <summary>Measured on this PC with the app's own server settings; the larger of card and processor.</summary>
    public static string MemoryText => Loc.T("~0.9 GB memory");

    public static S1MiniCardPresentation Describe(
        EgOneModelState state,
        bool otherDownloadInFlight,
        bool serverExecutableExists)
    {
        ArgumentNullException.ThrowIfNull(state);
        var downloading = state.DeliveryStage == SpeechModelDelivery.Downloading;
        var activating = state.DeliveryStage == SpeechModelDelivery.Activating;
        var canDownload = state.HasBundledManifest && state.DeliveryStage != SpeechModelDelivery.CannotDownload;
        var stopped = state.DeliveryStage is SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled;
        var status = state.DeliveryStage switch
        {
            SpeechModelDelivery.Downloading or SpeechModelDelivery.Activating or
                SpeechModelDelivery.Failed or SpeechModelDelivery.Cancelled
                when !string.IsNullOrWhiteSpace(state.StatusDetail) => state.StatusDetail!,
            _ when state.IsInstalled => serverExecutableExists
                ? Loc.T("Installed. The downloaded file was checked on this PC.")
                : Loc.T("Installed, but the local runtime was not found."),
            _ when !canDownload => EnginePolishPresentation.DescribeEgOneUnavailableNotice(EgOneModelCatalog.S1MiniId),
            _ => Loc.T("Not installed"),
        };

        return new S1MiniCardPresentation(
            SpecsText: Loc.Format("{0} download", SizeText.Shown(DownloadSizeText, Loc.Language)) + " · " + MemoryText,
            StatusText: status,
            ShowDownloadButton: !state.IsInstalled && !downloading && !activating && canDownload,
            DownloadButtonText: stopped ? Loc.T("Retry download") : Loc.Format("Download ({0})", SizeText.Shown(DownloadSizeText, Loc.Language)),
            DownloadButtonEnabled: !otherDownloadInFlight,
            ShowProgress: downloading && state.DownloadPercent is not null,
            DownloadPercent: state.DownloadPercent ?? 0,
            ShowCancelButton: downloading,
            ShowRemoveButton: state.IsInstalled && state.CanRemove && !downloading && !activating,
            RemoveButtonEnabled: !otherDownloadInFlight);
    }
}
