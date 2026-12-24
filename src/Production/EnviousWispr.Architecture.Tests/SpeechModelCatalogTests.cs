using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Every engine a settings file can name has one entry in the model list. Ref: #519.</summary>
public sealed class SpeechModelCatalogTests
{
    [Fact]
    public void TheListHasOneEntryPerEngineInScreenOrder()
    {
        Assert.Equal(
            [FinalAsrEngine.Parakeet, FinalAsrEngine.CohereLarge, FinalAsrEngine.CohereSmall, FinalAsrEngine.Whisper],
            SpeechModels.All.Select(model => model.Engine));
        Assert.Equal(Enum.GetValues<FinalAsrEngine>().Length, SpeechModels.All.Count);
    }

    [Theory]
    [InlineData(FinalAsrEngine.Parakeet, "Parakeet", ParakeetModelIds.Final)]
    [InlineData(FinalAsrEngine.Whisper, "Whisper", WhisperModelIds.Final)]
    public void EachEngineHasItsNameAndModel(FinalAsrEngine engine, string name, string modelId)
    {
        var model = SpeechModels.For(engine);

        Assert.Equal(engine, model.Engine);
        Assert.Equal(name, model.Name);
        Assert.Equal(modelId, model.ModelId);
        Assert.Equal(name, TranscriptionEngineNames.DisplayName(model.ModelId));
    }
}
