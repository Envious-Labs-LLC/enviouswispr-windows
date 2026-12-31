using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Which speech model first-run Setup suggests once Cohere is one of them (#519).</summary>
public sealed class CohereSetupSuggestionTests
{
    [Theory]
    [InlineData("ar")]
    [InlineData("el")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("vi")]
    [InlineData("zh")]
    public void SetupSuggestsCohereForEachMeasuredLanguage(string code)
    {
        var rec = WindowsSetupRecommender.RecommendForSetup(Pc(32, GpuAccelerationKind.DiscreteVulkan, code));

        Assert.Equal(FinalAsrEngine.CohereLarge, rec.Speech.PrimaryEngine);
        Assert.Equal(CohereModelIds.Large, rec.Speech.PrimaryModelId);
        Assert.True(LanguageCatalog.IsSupported(FinalAsrEngine.CohereLarge, code));
    }

    [Fact]
    public void EveryOtherLanguageKeepsItsSuggestion()
    {
        foreach (var entry in LanguageCatalog.PickerEntries)
        {
            if (WindowsSetupRecommender.CohereSetupLanguages.Contains(entry.LockCode))
            {
                continue;
            }

            var pc = Pc(32, GpuAccelerationKind.NvidiaCuda, entry.Code);
            Assert.Equal(
                WindowsSetupRecommender.Recommend(pc).Speech.PrimaryEngine,
                WindowsSetupRecommender.RecommendForSetup(pc).Speech.PrimaryEngine);
        }
    }

    // A 16 GB PC reports a little under 16.
    [Theory]
    [InlineData(15.8, GpuAccelerationKind.NvidiaCuda, FinalAsrEngine.CohereLarge)]
    [InlineData(32, GpuAccelerationKind.DiscreteVulkan, FinalAsrEngine.CohereLarge)]
    [InlineData(12, GpuAccelerationKind.NvidiaCuda, FinalAsrEngine.CohereSmall)]
    [InlineData(64, GpuAccelerationKind.IntegratedVulkan, FinalAsrEngine.CohereSmall)]
    [InlineData(64, GpuAccelerationKind.None, FinalAsrEngine.CohereSmall)]
    public void LargeNeedsItsOwnGraphicsCardAndSixteenGigabytes(
        double usableRamGb, GpuAccelerationKind gpu, FinalAsrEngine expected)
    {
        var installed = HardwareProfileSummary.ChooseInstalledRamGb(null, usableRamGb);

        Assert.Equal(expected, WindowsSetupRecommender.RecommendForSetup(Pc(installed, gpu, "ja")).Speech.PrimaryEngine);
    }

    [Fact]
    public void AnAutomaticLanguageFollowsWindowsAndSettingsKeepsItsSuggestion()
    {
        var pc = Pc(32, GpuAccelerationKind.DiscreteVulkan, "auto") with { SystemLanguageCode = "el-GR" };

        var setup = WindowsSetupRecommender.RecommendForSetup(pc);
        Assert.Equal(FinalAsrEngine.CohereLarge, setup.Speech.PrimaryEngine);
        Assert.Equal("Parakeet is less accurate for Greek", setup.Speech.ParakeetUnavailableReason);
        Assert.Equal(FinalAsrEngine.Whisper, WindowsSetupRecommender.Recommend(pc).Speech.PrimaryEngine);
    }

    private static SetupHardwareSnapshot Pc(double ramGb, GpuAccelerationKind gpu, string language) =>
        new(
            InstalledRamGb: ramGb,
            GpuKind: gpu,
            DedicatedVramGb: null,
            PhysicalCoreCount: 8,
            PerformanceCoreCount: 8,
            Architecture: ProcessorArchitectureKind.X64,
            AvailableDiskGb: 100,
            SelectedLanguageCode: language,
            SystemLanguageCode: "en-US");
}
