using EnviousWispr.Presentation;
using static EnviousWispr.Presentation.SpeechModelDelivery;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The words over the download cards in first-run setup say what the cards say (#36).</summary>
public sealed class OnboardingDownloadCopyTests
{
    [Theory]
    [InlineData(Downloading, Failed, OnboardingCopy.DownloadsTitle, OnboardingCopy.DownloadsSubtitle)]
    [InlineData(Installed, Activating, OnboardingCopy.DownloadsTitle, OnboardingCopy.DownloadsSubtitle)]
    [InlineData(Failed, Failed, OnboardingCopy.DownloadStoppedTitle, OnboardingCopy.DownloadGoOnSubtitle)]
    [InlineData(Cancelled, Failed, OnboardingCopy.DownloadStoppedTitle, OnboardingCopy.DownloadGoOnSubtitle)]
    [InlineData(Cancelled, Cancelled, OnboardingCopy.DownloadPausedTitle, OnboardingCopy.DownloadResumeSubtitle)]
    [InlineData(Installed, Cancelled, OnboardingCopy.DownloadPausedTitle, OnboardingCopy.DownloadResumeSubtitle)]
    [InlineData(CannotDownload, CannotDownload, OnboardingCopy.DownloadStoppedTitle, OnboardingCopy.DownloadUnavailableSubtitle)]
    [InlineData(Installed, Installed, OnboardingCopy.DownloadsReadyTitle, OnboardingCopy.DownloadsReadySubtitle)]
    public void TheTitleOverTheDownloadsFollowsTheCards(
        SpeechModelDelivery speech,
        SpeechModelDelivery polish,
        string title,
        string subtitle) =>
        Assert.Equal(
            (title, subtitle),
            OnboardingCopy.DownloadsHeader([speech, polish], speechWouldNotStart: false, driveFull: false));

    [Fact]
    public void AFullDriveAsksForRoomBeforeAnotherTry() =>
        Assert.Equal(
            (OnboardingCopy.DownloadStoppedTitle, OnboardingCopy.DownloadDriveFullSubtitle),
            OnboardingCopy.DownloadsHeader([Failed, Failed], speechWouldNotStart: false, driveFull: true));

    [Theory]
    [InlineData(Downloading, Failed, OnboardingCopy.DownloadsContinueNote)]
    [InlineData(Installed, Downloading, OnboardingCopy.DownloadsContinueNote)]
    [InlineData(Failed, Downloading, OnboardingCopy.DownloadsStoppedNote)]
    [InlineData(Cancelled, Cancelled, OnboardingCopy.DownloadsStoppedNote)]
    [InlineData(Installed, Installed, null)]
    [InlineData(Installed, Failed, null)]
    public void TheNoteUnderTheDownloadsPromisesOnlyWhatIsHappening(
        SpeechModelDelivery speech,
        SpeechModelDelivery polish,
        string? note) =>
        Assert.Equal(note, OnboardingCopy.DownloadsFooter(speech, [speech, polish], speechWouldNotStart: false));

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
    [InlineData(Downloading, OnboardingGateDecision.PendingOrBlocked, Downloading, OnboardingCopy.GateTitle, OnboardingCopy.GateSubtitle)]
    [InlineData(Failed, OnboardingGateDecision.PendingOrBlocked, Failed, OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechFailedSubtitle)]
    [InlineData(Cancelled, OnboardingGateDecision.PendingOrBlocked, Cancelled, OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechPausedSubtitle)]
    [InlineData(CannotDownload, OnboardingGateDecision.PendingOrBlocked, Installed, OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechUnavailableSubtitle)]
    [InlineData(Installed, OnboardingGateDecision.PolishFailedContinueWithout, Failed, OnboardingCopy.PolishNotReadyTitle, OnboardingCopy.PolishNotReadySubtitle)]
    [InlineData(Installed, OnboardingGateDecision.PolishFailedContinueWithout, Cancelled, OnboardingCopy.PolishPausedTitle, OnboardingCopy.PolishPausedSubtitle)]
    [InlineData(Cancelled, OnboardingGateDecision.PendingOrBlocked, Failed, OnboardingCopy.SpeechNotReadyTitle, OnboardingCopy.SpeechGoOnSubtitle)]
    [InlineData(Installed, OnboardingGateDecision.WaitingWithPolishDownloading, Downloading, OnboardingCopy.GateTitle, OnboardingCopy.GateSubtitle)]
    public void TheLastCheckDoesNotSayItIsWaitingWhenNothingIsComing(
        SpeechModelDelivery speech,
        OnboardingGateDecision decision,
        SpeechModelDelivery polish,
        string title,
        string subtitle) =>
        Assert.Equal((title, subtitle), OnboardingCopy.GateHeader([speech, polish], speechWouldNotStart: false, decision));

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
}
