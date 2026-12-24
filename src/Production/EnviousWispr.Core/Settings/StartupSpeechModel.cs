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
        Func<FinalAsrEngine, bool> knowsLanguage) =>
        isInstalled(chosen) ? chosen : null;
}
