using EnviousWispr.Core.Onboarding;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Services.Diagnostics;

namespace EnviousWispr.Architecture.Tests;

[Collection("UatHardwareProfileEnv")]
public sealed class HardwareProfileSummaryTests
{
    [Theory]
    [InlineData(64d, GpuAccelerationKind.NvidiaCuda, 24d, 24, "This PC: 64 GB RAM \u00B7 NVIDIA GPU (24 GB VRAM)")]
    [InlineData(32d, GpuAccelerationKind.NvidiaCuda, null, 16, "This PC: 32 GB RAM \u00B7 NVIDIA GPU")]
    [InlineData(24d, GpuAccelerationKind.DiscreteVulkan, 8d, 12, "This PC: 24 GB RAM \u00B7 Discrete GPU (8 GB VRAM)")]
    [InlineData(16d, GpuAccelerationKind.IntegratedVulkan, null, 8, "This PC: 16 GB RAM \u00B7 Integrated GPU")]
    [InlineData(16d, GpuAccelerationKind.None, null, 8, "This PC: 16 GB RAM \u00B7 8-core CPU")]
    [InlineData(0d, GpuAccelerationKind.None, null, 0, "This PC: Local Memory")]
    public void FormatSummaryProducesContentFreeStringsWithoutDashes(
        double totalRamGb,
        GpuAccelerationKind gpuKind,
        double? dedicatedVramGb,
        int physicalCoreCount,
        string expected)
    {
        var formatted = HardwareProfileSummary.FormatSummary(totalRamGb, gpuKind, dedicatedVramGb, physicalCoreCount);

        Assert.Equal(expected, formatted);
        Assert.DoesNotContain('\u2014', formatted);
        Assert.DoesNotContain('\u2013', formatted);
    }

    [Fact]
    public void TryParseUatOverrideParsesLowSpecAndHighSpecProfilesDeterministically()
    {
        Assert.True(HardwareProfileSummary.TryParseUatOverride(
            "ram=8;gpu=none;cores=4",
            ProcessorArchitectureKind.X64,
            120d,
            out var lowSpec));
        Assert.NotNull(lowSpec);
        Assert.Equal(8d, lowSpec.TotalRamGb);
        Assert.Equal(8d, lowSpec.InstalledRamGb);
        Assert.False(lowSpec.HasNvidiaGpu);
        Assert.False(lowSpec.HasVulkanGpu);
        Assert.Equal(GpuAccelerationKind.None, lowSpec.GpuKind);
        Assert.Null(lowSpec.DedicatedVramGb);
        Assert.Equal(4, lowSpec.PhysicalCoreCount);
        Assert.Equal("This PC: 8 GB RAM \u00B7 4-core CPU", lowSpec.SummaryText);
        Assert.Equal(EgOneModelCatalog.MicroId, lowSpec.RecommendedEgOneModelId);
        Assert.Equal(120d, lowSpec.AvailableDiskGb);

        Assert.True(HardwareProfileSummary.TryParseUatOverride(
            "ram=64;gpu=nvidia;vram=24;cores=24;pcores=8;arch=x64;disk=450",
            ProcessorArchitectureKind.Unknown,
            null,
            out var workstation));
        Assert.NotNull(workstation);
        Assert.Equal(64d, workstation.TotalRamGb);
        Assert.True(workstation.HasNvidiaGpu);
        Assert.True(workstation.HasVulkanGpu);
        Assert.Equal(GpuAccelerationKind.NvidiaCuda, workstation.GpuKind);
        Assert.Equal(24d, workstation.DedicatedVramGb);
        Assert.Equal(24, workstation.PhysicalCoreCount);
        Assert.Equal(8, workstation.PerformanceCoreCount);
        Assert.Equal(ProcessorArchitectureKind.X64, workstation.Architecture);
        Assert.Equal(450d, workstation.AvailableDiskGb);
        Assert.Equal("This PC: 64 GB RAM \u00B7 NVIDIA GPU (24 GB VRAM)", workstation.SummaryText);
        Assert.Equal(EgOneModelCatalog.FullId, workstation.RecommendedEgOneModelId);
    }

    [Fact]
    public void GetCurrentHonorsUatHardwareProfileEnvironmentVariable()
    {
        var previous = Environment.GetEnvironmentVariable(HardwareProfileSummary.UatHardwareProfileEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(
                HardwareProfileSummary.UatHardwareProfileEnvVar,
                "ram=24;gpu=discrete;vram=8;cores=12");

            var profile = HardwareProfileSummary.GetCurrent();
            Assert.Equal(24d, profile.TotalRamGb);
            Assert.Equal(GpuAccelerationKind.DiscreteVulkan, profile.GpuKind);
            Assert.Equal(8d, profile.DedicatedVramGb);
            Assert.Equal(12, profile.PhysicalCoreCount);
            Assert.Equal(EgOneModelCatalog.FullId, profile.RecommendedEgOneModelId);
            Assert.Equal("This PC: 24 GB RAM \u00B7 Discrete GPU (8 GB VRAM)", profile.SummaryText);
        }
        finally
        {
            Environment.SetEnvironmentVariable(HardwareProfileSummary.UatHardwareProfileEnvVar, previous);
        }
    }

    // Usable figure, installed figure Windows gave (null when the call failed), and what the rules pick
    // for a PC with 8 cores, no graphics card and English.
    [Theory]
    [InlineData(7.8, 8d, 8d, "tier-5-8to12gb", "eg-1-micro", "eg-1-micro")]
    [InlineData(15.7, 16d, 16d, "tier-3-16gb-quad-plus", "eg-1-mini", "eg-1-mini")]
    [InlineData(13.9, 16d, 16d, "tier-3-16gb-quad-plus", "eg-1-mini", "eg-1-mini")]
    [InlineData(31.6, 32d, 32d, "tier-2-discrete-vram4-or-heavy-cpu", "eg-1-mini", "eg-1-mini")]
    [InlineData(7.8, null, 8d, "tier-5-8to12gb", "eg-1-micro", "eg-1-micro")]
    [InlineData(15.7, null, 16d, "tier-3-16gb-quad-plus", "eg-1-mini", "eg-1-mini")]
    [InlineData(15.7, 4d, 16d, "tier-3-16gb-quad-plus", "eg-1-mini", "eg-1-mini")]
    [InlineData(13.9, 8d, 14d, "tier-4-12to16gb-english-or-auto", "eg-1-micro", "eg-1-micro")]
    public void TheSetupRulesAreMatchedAgainstTheInstalledMemory(
        double usableRamGb,
        double? readInstalledRamGb,
        double expectedInstalledRamGb,
        string expectedRuleId,
        string expectedSetupModelId,
        string expectedProfileModelId)
    {
        var installed = HardwareProfileSummary.ChooseInstalledRamGb(readInstalledRamGb, usableRamGb);
        Assert.Equal(expectedInstalledRamGb, installed);

        var polish = WindowsSetupRecommender.Recommend(new SetupHardwareSnapshot(
            InstalledRamGb: installed,
            GpuKind: GpuAccelerationKind.None,
            DedicatedVramGb: null,
            PhysicalCoreCount: 8,
            PerformanceCoreCount: 8,
            Architecture: ProcessorArchitectureKind.X64,
            AvailableDiskGb: 100,
            SelectedLanguageCode: "en",
            SystemLanguageCode: "en-US")).Polish;

        Assert.Equal(expectedRuleId, polish.RuleId);
        Assert.Equal(expectedSetupModelId, polish.PrimaryModelId);
        Assert.Equal(
            expectedProfileModelId,
            HardwareProfileSummary.RecommendEgOneModelId(installed, GpuAccelerationKind.None, null, 8));
    }

    [Theory]
    [InlineData(0d, null, 0d)]
    [InlineData(double.NaN, null, 0d)]
    [InlineData(double.PositiveInfinity, double.NaN, 0d)]
    [InlineData(0.4, null, 0.4)]
    [InlineData(0.6, null, 1d)]
    [InlineData(7.8, double.PositiveInfinity, 8d)]
    public void AFigureThatIsNoMemorySizeIsNeverCarriedOn(
        double usableRamGb,
        double? readInstalledRamGb,
        double expectedInstalledRamGb) =>
        Assert.Equal(
            expectedInstalledRamGb,
            HardwareProfileSummary.ChooseInstalledRamGb(readInstalledRamGb, usableRamGb));

    [Fact]
    public void HardwareProfileExposesOnlyContentFreeProperties()
    {
        string[] forbiddenTokens = ["name", "identifier", "deviceid", "path", "serial"];
        var propertyNames = typeof(HardwareProfile).GetProperties().Select(p => p.Name.ToLowerInvariant());

        Assert.All(propertyNames, propertyName =>
            Assert.All(forbiddenTokens, token =>
                Assert.DoesNotContain(token, propertyName, StringComparison.Ordinal)));
    }
}
