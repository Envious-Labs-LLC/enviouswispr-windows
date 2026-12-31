using EnviousWispr.Core.Localization;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    /// <summary>Closes the app and opens it again, or returns the sentence that says why not.</summary>
    public Func<Task<string?>>? RelaunchForLanguage { get; set; }

    /// <summary>"Relaunch to apply" pressed on the App language row.</summary>
    internal async Task<string?> RelaunchToApplyLanguageAsync()
    {
        // An Ollama download is followed by this window: closing the app would cut it off. Asked of the download
        // itself: the list can lose its row while the download goes on.
        if (OllamaModels?.Downloading == true)
        {
            return Loc.T("A model is downloading. Relaunch when it finishes.");
        }

        return RelaunchForLanguage is { } relaunch ? await relaunch().ConfigureAwait(true) : null;
    }
}
