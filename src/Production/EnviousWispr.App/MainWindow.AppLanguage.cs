using EnviousWispr.Core.Localization;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    /// <summary>Closes the app and opens it again, or returns the sentence that says why not.</summary>
    public Func<string?>? RelaunchForLanguage { get; set; }

    /// <summary>"Relaunch to apply" pressed on the App language row.</summary>
    internal string? RelaunchToApplyLanguage() =>
        // An Ollama download is followed by this window: closing the app would cut it off.
        OllamaModels?.View.Rows.Any(row => row.Downloading) == true
            ? Loc.T("A model is downloading. Relaunch when it finishes.")
            : RelaunchForLanguage?.Invoke();
}
