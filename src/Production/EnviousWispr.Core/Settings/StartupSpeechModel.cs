namespace EnviousWispr.Core.Settings;

/// <summary>Which speech model a start runs.</summary>
public static class StartupSpeechModel
{
    /// <summary>
    /// The chosen model when it is on this PC. Otherwise another that is, one that knows the language
    /// first, so a download that never finished does not switch dictation off. Null when none is.
    /// </summary>
    public static FinalAsrEngine? Choose(
        FinalAsrEngine chosen,
        Func<FinalAsrEngine, bool> isInstalled,
        Func<FinalAsrEngine, bool> knowsLanguage)
    {
        ArgumentNullException.ThrowIfNull(isInstalled);
        ArgumentNullException.ThrowIfNull(knowsLanguage);
        if (isInstalled(chosen))
        {
            return chosen;
        }

        var installed = StandIns.Where(isInstalled).ToArray();
        return installed.Where(knowsLanguage).Concat(installed).Select(engine => (FinalAsrEngine?)engine).FirstOrDefault();
    }

    // The one that runs on any PC first; the heaviest last.
    private static readonly FinalAsrEngine[] StandIns =
        [FinalAsrEngine.Parakeet, FinalAsrEngine.CohereSmall, FinalAsrEngine.Whisper, FinalAsrEngine.CohereLarge];
}
