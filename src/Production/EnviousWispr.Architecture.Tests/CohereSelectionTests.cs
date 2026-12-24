using System.Text.Json;
using EnviousWispr.ASR;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What choosing a Cohere model changes outside the engine itself. Ref: #519.</summary>
public sealed class CohereSelectionTests
{
    [Theory]
    [InlineData(FinalAsrEngine.CohereLarge, "CohereLarge")]
    [InlineData(FinalAsrEngine.CohereSmall, "CohereSmall")]
    public void TheChoiceIsSavedByNameAndReadBack(FinalAsrEngine engine, string saved)
    {
        Assert.Equal(saved, FinalAsrEngineChoices.ToPersistedValue(engine));
        Assert.True(FinalAsrEngineChoices.TryParse(saved, out var read));
        Assert.Equal(engine, read);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("7")]
    public void ASavedNumberNoVersionWroteIsRefusedRatherThanReadAsACohereModel(string json)
    {
        var options = new JsonSerializerOptions { Converters = { new FinalAsrEngineJsonConverter() } };

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FinalAsrEngine>(json, options));
    }

    [Theory]
    [InlineData(FinalAsrEngine.CohereLarge, FinalAsrEngine.CohereSmall)]
    [InlineData(FinalAsrEngine.CohereSmall, FinalAsrEngine.CohereLarge)]
    public void AMeetingThatCannotUseACohereModelTriesTheOtherSizeThenWhisperThenParakeet(
        FinalAsrEngine target,
        FinalAsrEngine otherSize) =>
        Assert.Equal(
            [otherSize, FinalAsrEngine.Whisper, FinalAsrEngine.Parakeet],
            MeetingTranscriptEngineCatalog.FallbackEngines(target, dictationEngine: target));

    [Theory]
    [InlineData("el", true)]
    [InlineData("sv", false)]
    public void CohereOffersOnlyItsOwnLanguages(string code, bool supported)
    {
        Assert.Equal(supported, LanguageCatalog.IsSupported(FinalAsrEngine.CohereSmall, code));
        Assert.Equal(supported ? code : LanguageCatalog.AutomaticCode,
            LanguageCatalog.EffectiveRecognitionCode(FinalAsrEngine.CohereSmall, code));
    }

    [Fact]
    public void AnyGraphicsCardRunsCohereAndTheProcessorIsTheFallback()
    {
        var hardware = new HardwareSnapshot(
            HardwareProbeStatus.Complete,
            ProcessorArchitectureKind.X64,
            ProcessorVendor.Intel,
            PhysicalCoreCount: 16,
            LogicalProcessorCount: 24,
            TotalPhysicalMemoryBytes: 32UL * 1024 * 1024 * 1024,
            GraphicsAdapters: [new GraphicsAdapterCapability(GraphicsVendor.Amd, IsActive: true, IsDirectMlCandidate: true)],
            IsDirectMlRuntimeAvailable: false,
            Cuda: new CudaDriverCapability(IsDriverAvailable: false, DeviceCount: 0, DriverVersion: null),
            IsOnnxRuntimeCudaDependencySetAvailable: false,
            IsWhisperCudaDependencySetAvailable: false);

        Assert.Equal(
            new CohereRuntimeSelection(RuntimeProviderKind.Vulkan, ThreadCount: 4, ProcessorFallbackThreads: 8),
            CohereRuntimeSelector.Select(hardware));
        Assert.Equal(
            RuntimeProviderKind.Cpu,
            CohereRuntimeSelector.Select(hardware with { GraphicsAdapters = [] }).Provider);
    }
}
