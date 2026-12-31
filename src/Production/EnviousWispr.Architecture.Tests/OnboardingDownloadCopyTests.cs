using EnviousWispr.Presentation;
using static EnviousWispr.Presentation.SpeechModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The words over the download cards in first-run setup say what the cards say (#36).</summary>
public sealed class OnboardingDownloadCopyTests
{
    [Theory]
    [InlineData(Downloading, Failed, nameof(OnboardingCopy.DownloadsTitle), nameof(OnboardingCopy.DownloadsSubtitle))]
    [InlineData(Installed, Activating, nameof(OnboardingCopy.DownloadsTitle), nameof(OnboardingCopy.DownloadsSubtitle))]
    [InlineData(Failed, Failed, nameof(OnboardingCopy.DownloadStoppedTitle), nameof(OnboardingCopy.DownloadGoOnSubtitle))]
    [InlineData(Cancelled, Failed, nameof(OnboardingCopy.DownloadStoppedTitle), nameof(OnboardingCopy.DownloadGoOnSubtitle))]
    [InlineData(Cancelled, Cancelled, nameof(OnboardingCopy.DownloadPausedTitle), nameof(OnboardingCopy.DownloadResumeSubtitle))]
    [InlineData(Installed, Cancelled, nameof(OnboardingCopy.DownloadPausedTitle), nameof(OnboardingCopy.DownloadResumeSubtitle))]
    [InlineData(CannotDownload, CannotDownload, nameof(OnboardingCopy.DownloadStoppedTitle), nameof(OnboardingCopy.DownloadUnavailableSubtitle))]
    [InlineData(Installed, Installed, nameof(OnboardingCopy.DownloadsReadyTitle), nameof(OnboardingCopy.DownloadsReadySubtitle))]
    public void TheTitleOverTheDownloadsFollowsTheCards(
        SpeechModelDelivery speech,
        SpeechModelDelivery polish,
        string title,
        string subtitle) =>
        Assert.Equal(
            (Copy(title), Copy(subtitle)),
            OnboardingCopy.DownloadsHeader([speech, polish], speechWouldNotStart: false, driveFull: false));

    [Fact]
    public void AFullDriveAsksForRoomBeforeAnotherTry() =>
        Assert.Equal(
            (OnboardingCopy.DownloadStoppedTitle, OnboardingCopy.DownloadDriveFullSubtitle),
            OnboardingCopy.DownloadsHeader([Failed, Failed], speechWouldNotStart: false, driveFull: true));

    [Theory]
    [InlineData(Downloading, Failed, nameof(OnboardingCopy.DownloadsContinueNote))]
    [InlineData(Installed, Downloading, nameof(OnboardingCopy.DownloadsContinueNote))]
    [InlineData(Failed, Downloading, nameof(OnboardingCopy.DownloadsStoppedNote))]
    [InlineData(Cancelled, Cancelled, nameof(OnboardingCopy.DownloadsStoppedNote))]
    [InlineData(Installed, Installed, null)]
    [InlineData(Installed, Failed, null)]
    public void TheNoteUnderTheDownloadsPromisesOnlyWhatIsHappening(
        SpeechModelDelivery speech,
        SpeechModelDelivery polish,
        string? note) =>
        Assert.Equal(note is null ? null : Copy(note), OnboardingCopy.DownloadsFooter(speech, [speech, polish], speechWouldNotStart: false));

    [Fact]
    public void ASpeechModelThatWouldNotStartIsNotCalledAStoppedDownload()
    {
        Assert.Equal(
            (OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechWouldNotStartDownloadsSubtitle),
            OnboardingCopy.DownloadsHeader([Failed, Installed], speechWouldNotStart: true, driveFull: false));
        Assert.Null(OnboardingCopy.DownloadsFooter(Failed, [Failed, Installed], speechWouldNotStart: true));
        Assert.Equal(
            (OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechWouldNotStartSubtitle),
            OnboardingCopy.GateHeader([Installed, Installed], speechWouldNotStart: true, OnboardingGateDecision.PendingOrBlocked));
    }

    [Theory]
    [InlineData(Downloading, OnboardingGateDecision.PendingOrBlocked, Downloading, nameof(OnboardingCopy.GateTitle), nameof(OnboardingCopy.GateSubtitle))]
    [InlineData(Failed, OnboardingGateDecision.PendingOrBlocked, Failed, nameof(OnboardingCopy.SpeechNotReadyTitle), nameof(OnboardingCopy.SpeechFailedSubtitle))]
    [InlineData(Cancelled, OnboardingGateDecision.PendingOrBlocked, Cancelled, nameof(OnboardingCopy.SpeechNotReadyTitle), nameof(OnboardingCopy.SpeechPausedSubtitle))]
    [InlineData(CannotDownload, OnboardingGateDecision.PendingOrBlocked, Installed, nameof(OnboardingCopy.SpeechNotReadyTitle), nameof(OnboardingCopy.SpeechUnavailableSubtitle))]
    [InlineData(Installed, OnboardingGateDecision.PolishFailedContinueWithout, Failed, nameof(OnboardingCopy.PolishNotReadyTitle), nameof(OnboardingCopy.PolishNotReadySubtitle))]
    [InlineData(Installed, OnboardingGateDecision.PolishFailedContinueWithout, Cancelled, nameof(OnboardingCopy.PolishPausedTitle), nameof(OnboardingCopy.PolishPausedSubtitle))]
    [InlineData(Cancelled, OnboardingGateDecision.PendingOrBlocked, Failed, nameof(OnboardingCopy.SpeechNotReadyTitle), nameof(OnboardingCopy.SpeechGoOnSubtitle))]
    [InlineData(Installed, OnboardingGateDecision.WaitingWithPolishDownloading, Downloading, nameof(OnboardingCopy.GateTitle), nameof(OnboardingCopy.GateSubtitle))]
    public void TheLastCheckDoesNotSayItIsWaitingWhenNothingIsComing(
        SpeechModelDelivery speech,
        OnboardingGateDecision decision,
        SpeechModelDelivery polish,
        string title,
        string subtitle) =>
        Assert.Equal((Copy(title), Copy(subtitle)), OnboardingCopy.GateHeader([speech, polish], speechWouldNotStart: false, decision));

    // "Retry" after the person pressed Pause reads as if something broke.
    [Theory]
    [InlineData(Cancelled, Cancelled, "Resume download", "Resume downloads")]
    [InlineData(Installed, Cancelled, "Resume download", "Resume downloads")]
    [InlineData(Downloading, Cancelled, "Resume download", "Resume downloads")]
    [InlineData(Cancelled, Failed, "Retry download", "Retry downloads")]
    [InlineData(Failed, Installed, "Retry download", "Retry downloads")]
    public void TheButtonSaysResumeOnlyWhenEverythingStandingStillWasPaused(
        SpeechModelDelivery speech,
        SpeechModelDelivery polish,
        string downloads,
        string gate)
    {
        var onlyPaused = OnboardingCopy.OnlyPaused([speech, polish], speechWouldNotStart: false);

        Assert.Equal(downloads, OnboardingCopy.DownloadsRetryLabel(onlyPaused));
        Assert.Equal(gate, OnboardingCopy.GateRetryLabel(onlyPaused));
    }

    // A sentence is translated when it is read, so a row names it and the test reads it.
    private static string Copy(string name) => (string)typeof(OnboardingCopy).GetProperty(name)!.GetValue(null)!;
}
