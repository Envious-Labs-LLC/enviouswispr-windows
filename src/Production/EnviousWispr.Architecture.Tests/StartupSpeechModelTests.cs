using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class StartupSpeechModelTests
{
    [Fact]
    public void AChosenModelThatNeverDownloadedLeavesDictationOnAnInstalledOne() =>
        Assert.Equal(
            FinalAsrEngine.Parakeet,
            StartupSpeechModel.Choose(FinalAsrEngine.CohereLarge, engine => engine == FinalAsrEngine.Parakeet, _ => true));

    [Fact]
    public void TheChosenModelRunsWhenItIsHere() =>
        Assert.Equal(
            FinalAsrEngine.CohereLarge,
            StartupSpeechModel.Choose(FinalAsrEngine.CohereLarge, _ => true, _ => true));

    [Fact]
    public void AModelThatKnowsTheLanguageComesFirst() =>
        Assert.Equal(
            FinalAsrEngine.Whisper,
            StartupSpeechModel.Choose(
                FinalAsrEngine.CohereLarge,
                engine => engine is FinalAsrEngine.Parakeet or FinalAsrEngine.Whisper,
                engine => engine == FinalAsrEngine.Whisper));

    [Fact]
    public void NothingInstalledRunsNothing() =>
        Assert.Null(StartupSpeechModel.Choose(FinalAsrEngine.CohereLarge, _ => false, _ => true));
}
