using EnviousWispr.Core.Dictation;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline;

/// <summary>
/// The capital that opens a piece recognised on its own, judged by the rule used at the cursor. Ref: #657.
/// </summary>
public static class PieceSeamCasing
{
    /// <summary>The recasing for a piece that this reading produced.</summary>
    /// <param name="reading">What the engine returned, for the language; without one the text is read for it.</param>
    /// <param name="oracle">The word lists. The default loads a language's list the first time it is needed.</param>
    public static Func<string, string, string> For(Transcript? reading, ISeamCasingOracle? oracle = null) =>
        Recasing(reading, oracle, lowerWithoutWordList: true);

    /// <summary>The recasing for a piece of a file: without a word list the capital stays.</summary>
    public static Func<string, string, string> ForFile(Transcript reading) =>
        Recasing(reading, oracle: null, lowerWithoutWordList: false);

    private static Func<string, string, string> Recasing(
        Transcript? reading,
        ISeamCasingOracle? oracle,
        bool lowerWithoutWordList) =>
        (left, piece) => CursorInsertionRepair.CasePieceAfter(
            left,
            piece,
            DictationLanguageResolver.Resolve(
                new LanguageEvidence(
                    reading?.RecognitionLanguage,
                    reading?.DetectedLanguage is not null,
                    reading?.DetectedLanguage),
                string.Concat(left, " ", piece)).Language,
            oracle ?? SeamCasingOracleRuntime.Shared,
            lowerWithoutWordList);
}
