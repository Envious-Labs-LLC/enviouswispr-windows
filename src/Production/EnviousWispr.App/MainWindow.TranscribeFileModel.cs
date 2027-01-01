using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.App;

/// <summary>Which speech model and language the next file uses, on the Transcribe a File page. Ref: #522, #924.</summary>
/// <remarks>The choices are for one file and are written nowhere. They go with the file and never touch dictation's.</remarks>
public sealed partial class MainWindow
{
    private FinalAsrEngine? _fileSpeechModel;
    private string? _fileLanguage;

    private FileSpeechModelPresentation CurrentFileSpeechModel() =>
        FileSpeechModelPresentation.Build(
            _speechModelStates.Where(pair => pair.Value.IsInstalled).Select(pair => pair.Key),
            DictationFileEngine(),
            _fileSpeechModel,
            _fileLanguage ?? _settings?.Preferences.Dictation.WhisperLanguage);

    // Dictation's engine may be running from a place the model list does not know.
    private bool HasFileSpeechModel(FileSpeechModelPresentation speech) =>
        speech.Rows.Any(row => row.IsSelected) ||
        (speech.Chosen is null && _latestEngineReadiness == SpeechEngineReadiness.Ready);

    // The one that will really run: another model can be standing in for the one dictation is set to.
    private FinalAsrEngine DictationFileEngine() => FileSpeechModelPresentation.RunningModel(
        SelectedFinalEngine(),
        _latestEngineReadiness == SpeechEngineReadiness.Ready ? _latestEngineReadinessEngine : null);

    private void ChooseFileSpeechModel(FinalAsrEngine engine)
    {
        _fileSpeechModel = engine;
        if (_fileLanguage is { } language && !LanguageCatalog.IsSupported(engine, language))
        {
            _fileLanguage = LanguageCatalog.AutomaticCode;
        }

        _fileProblem = null;
        _filePage.CloseSubPage();
        RefreshTranscribeFilePage();
    }

    private void ChooseFileLanguage(string code)
    {
        _fileLanguage = code;
        _filePage.CloseSubPage();
        RefreshTranscribeFilePage();
    }
}
