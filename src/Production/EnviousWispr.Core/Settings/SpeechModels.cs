using EnviousWispr.Core.Runtime;

namespace EnviousWispr.Core.Settings;

/// <summary>One speech model the app offers for final transcription.</summary>
public sealed record SpeechModel(FinalAsrEngine Engine, string Name, string ModelId);

/// <summary>
/// The speech models the app offers, in the order the screens list them. Code that needs a model's
/// name or id asks here. Code that behaves differently per model switches over
/// <see cref="FinalAsrEngine"/> with one arm per member and no catch-all, so a new member stops the
/// build at every place that has to decide about it.
/// </summary>
public static class SpeechModels
{
    public static SpeechModel Parakeet { get; } =
        new(FinalAsrEngine.Parakeet, TranscriptionEngineNames.Parakeet, ParakeetModelIds.Final);

    public static SpeechModel CohereLarge { get; } =
        new(FinalAsrEngine.CohereLarge, TranscriptionEngineNames.CohereLarge, CohereModelIds.Large);

    public static SpeechModel CohereSmall { get; } =
        new(FinalAsrEngine.CohereSmall, TranscriptionEngineNames.CohereSmall, CohereModelIds.Small);

    public static SpeechModel Whisper { get; } =
        new(FinalAsrEngine.Whisper, TranscriptionEngineNames.Whisper, WhisperModelIds.Final);

    public static IReadOnlyList<SpeechModel> All { get; } = [Parakeet, CohereLarge, CohereSmall, Whisper];

    /// <summary>Where the model sits in <see cref="All"/>, which is what a settings save carries.</summary>
    public static int PositionOf(FinalAsrEngine engine) => All.TakeWhile(model => model.Engine != engine).Count();

    public static SpeechModel For(FinalAsrEngine engine) => engine switch
    {
        FinalAsrEngine.Parakeet => Parakeet,
        FinalAsrEngine.Whisper => Whisper,
        FinalAsrEngine.CohereLarge => CohereLarge,
        FinalAsrEngine.CohereSmall => CohereSmall,
    };
}
