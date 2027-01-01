using EnviousWispr.App.Pages;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Presentation.TranscribeFile;

namespace EnviousWispr.App;

/// <summary>Set up, step 2 of Transcribe a File: what the next run will use, and the choices for this one file. Ref: #924.</summary>
public sealed partial class MainWindow
{
    private bool _filePolishOff;

    // What the person was last shown. Start checks it: what was shown is what runs.
    private FilePolishChoice? _shownFilePolish;

    /// <summary>AI polish for this file: dictation's, as it stands now, or none.</summary>
    private sealed record FilePolishChoice(PolishProvider Dictation, bool IsHosted, string? ModelId, bool IsReady, bool IsOff)
    {
        /// <summary>What the text goes through; None when AI polish is off for this file.</summary>
        public PolishProvider RunsWith => IsOff ? PolishProvider.None : Dictation;

        public FileTranscriptionPolishConsent Consent => RunsWith == PolishProvider.None
            ? FileTranscriptionPolishConsent.Disabled
            : new(
                Enabled: true,
                AllowCloud: FileTranscriptionPolishPresentation.IsCloudOrHostedProvider(Dictation, IsHosted),
                ApprovedProvider: Dictation,
                ApprovedModelId: ModelId);
    }

    private FilePolishChoice CurrentFilePolish()
    {
        if (_transcribeFileUatMock is not null)
        {
            return new(PolishProvider.EgOne, IsHosted: false, ModelId: null, IsReady: true, _filePolishOff);
        }

        var readiness = GetCurrentPolishReadiness();
        return new(
            readiness.IsEnabled ? readiness.Provider : PolishProvider.None,
            readiness.Provider == PolishProvider.Ollama && IsEffectiveOllamaModelHosted(),
            EffectiveFilePolishModelId(readiness.Provider),
            readiness.IsReady,
            _filePolishOff);
    }

    private bool IsEffectiveOllamaModelHosted() =>
        IsSelectedOllamaModelHosted() ||
        (!string.IsNullOrWhiteSpace(_cloudPolishNotice) &&
         _settings?.Preferences.Polish.Provider == PolishProvider.Ollama);

    private string? EffectiveFilePolishModelId(PolishProvider provider)
    {
        var model = !string.IsNullOrWhiteSpace(_selectedPolishModelId)
            ? _selectedPolishModelId.Trim()
            : _settings?.Preferences.Polish.ModelId?.Trim();
        return string.IsNullOrWhiteSpace(model) ? null : model;
    }

    private void OpenFileChoice(TranscribeFileSubPage sub)
    {
        if (sub == TranscribeFileSubPage.None)
        {
            _filePage.CloseSubPage();
        }
        else
        {
            _filePage.OpenSubPage(sub);
        }

        RefreshTranscribeFilePage();
    }

    private void ChooseFilePolish(bool on)
    {
        if (_filePolishOff == on)
        {
            _filePolishOff = !on;
            FileImportJourney().NotePolishChoiceChanged();
        }

        _filePage.CloseSubPage();
        RefreshTranscribeFilePage();
    }

    private TranscribeFileSetupAction CurrentFileAction(FileSpeechModelPresentation speech, FilePolishChoice polish)
    {
        if (!_filePage.HasDocument && !speech.Rows.Any(row => row.IsSelected) && _transcribeFileUatMock is null)
        {
            return TranscribeFileSetupAction.ChooseSpeechModel;
        }

        if (polish.RunsWith != PolishProvider.None && !polish.IsReady)
        {
            return TranscribeFileSetupAction.FinishPolishSetup;
        }

        return _filePage.HasDocument ? TranscribeFileSetupAction.CleanAgain
            : _fileProblem is not null ? TranscribeFileSetupAction.TryAgain
            : TranscribeFileSetupAction.Start;
    }

    private void ShowFileSetup(TranscribeFilePageView page)
    {
        if (_fileMedia is not { } media)
        {
            return;
        }

        var speech = CurrentFileSpeechModel();
        _fileSpeechModel = speech.Chosen;
        var engine = speech.Chosen ?? DictationFileEngine();
        var polish = _shownFilePolish = CurrentFilePolish();
        var action = CurrentFileAction(speech, polish);
        var hasWords = _filePage.HasDocument;
        var polishing = polish.RunsWith != PolishProvider.None && polish.IsReady;
        var language = LanguageCatalog.EffectiveRecognitionCode(engine, _fileLanguage ?? _settings.Preferences.Dictation.WhisperLanguage);
        var footer = TranscribeFileText.Footer(TranscribeFileMoment.Before, polish.RunsWith, polish.IsHosted);
        page.SetupStep.Show(new TranscribeFileSetupModel(
            TranscribeFileText.Facts(media),
            action == TranscribeFileSetupAction.Start ? Loc.T("These are your usual choices. Press Start, or change one first.") : null,
            TranscribeFileText.SpeechCell(
                SpeechModels.For(engine).Name, EnginePolishPresentation.DescribeModelChoice(engine).Tagline, hasWords),
            TranscribeFileText.PolishCell(
                polish.RunsWith, polish.IsHosted, polish.IsReady || polish.RunsWith == PolishProvider.None ? null : FilePolishStatus()),
            TranscribeFileText.LanguageCell(
                language == LanguageCatalog.AutomaticCode ? null : LanguageScreenNames.InList(FileLanguageEntry(language)), hasWords),
            TranscribeFileText.SpeakersCell(),
            FilePace.EstimateText(FileMemory.PaceOf(engine), media.Duration, polishing, cleanAgain: hasWords),
            action,
            _filePage.CanGoBack,
            CanChangeFile: !hasWords,
            footer,
            _filePage.SubPage,
            speech.Rows,
            speech.ChooserLead,
            _filePage.SubPage == TranscribeFileSubPage.Language ? FileLanguageRows(engine, language) : Array.Empty<TranscribeFileLanguageRow>(),
            FilePolishRows.Build(
                polish.Dictation,
                polish.IsHosted,
                polish.IsReady,
                FilePolishStatus(),
                polish.IsOff,
                _transcribeFileUatMock is null
                    ? FileTranscriptionPolishPresentation.DescribePolishBlock(GetCurrentPolishReadiness(), polish.IsHosted)
                    : null),
            _fileProblem));
        page.ShowFooter(footer, FileBackButton(), FileActionButton(action));
    }

    private string FilePolishStatus() => _transcribeFileUatMock is null ? GetCurrentPolishReadiness().StatusText : Loc.T("Ready");

    private static LanguageEntry FileLanguageEntry(string code) =>
        LanguageCatalog.TryGetEntry(code, out var entry) ? entry : throw new ArgumentOutOfRangeException(nameof(code));

    private List<TranscribeFileLanguageRow> FileLanguageRows(FinalAsrEngine engine, string selected)
    {
        // English (UK) is a way to spell, which is dictation's setting; the speech model hears one English.
        var recent = LanguageCatalog.ResolveRecentEntries(_settings.RecentLanguages, engine)
            .Where(entry => entry.Spelling != EnglishSpelling.British)
            .ToList();
        var rows = new List<TranscribeFileLanguageRow>
        {
            new(
                LanguageCatalog.AutomaticCode,
                Loc.T("Automatic"),
                Loc.T("Good if you are not sure"),
                selected == LanguageCatalog.AutomaticCode),
        };
        rows.AddRange(recent.Select(entry => Row(entry, Loc.T("Recent"))));
        rows.AddRange(LanguageCatalog.EntriesForEngine(engine)
            .Where(entry => entry.Spelling != EnglishSpelling.British && !recent.Contains(entry))
            .Select(entry => Row(entry, null)));
        return rows;

        TranscribeFileLanguageRow Row(LanguageEntry entry, string? note) =>
            new(entry.Code, LanguageScreenNames.InList(entry), note, entry.Code == selected);
    }

    private TranscribeFilePageButton? FileBackButton() =>
        _filePage.SubPage != TranscribeFileSubPage.None ? new(Loc.T("Back"), () => OpenFileChoice(TranscribeFileSubPage.None))
        : _filePage.CanGoBack ? new(Loc.T("Back"), () => MoveFilePage(_filePage.Back, back: true))
        : null;

    private TranscribeFilePageButton FileActionButton(TranscribeFileSetupAction action) => action switch
    {
        TranscribeFileSetupAction.Start => new(Loc.T("Start transcription"), () => _ = StartFileRunAsync(), Arrow: true),
        TranscribeFileSetupAction.TryAgain => new(Loc.T("Try again"), () => _ = StartFileRunAsync(), Arrow: true),
        TranscribeFileSetupAction.CleanAgain => new(Loc.T("Clean it again"), () => _ = CleanFileAgainAsync(), Arrow: true),
        TranscribeFileSetupAction.ChooseSpeechModel => new(Loc.T("Choose a speech model"), ChooseMissingFileModel),
        TranscribeFileSetupAction.FinishPolishSetup => new(Loc.T("Finish AI polish setup"), () => OpenPage("settings-ai-polish")),
        // AI polish is asked at the moment of drawing here, so nothing is ever still being checked.
        TranscribeFileSetupAction.CheckingPolish => throw new ArgumentOutOfRangeException(nameof(action)),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    private void ChooseMissingFileModel()
    {
        if (CurrentFileSpeechModel().Rows.Count > 0)
        {
            OpenFileChoice(TranscribeFileSubPage.SpeechModel);
            return;
        }

        // None is on this PC, so there is nothing to choose here. The engine page has the downloads.
        OpenPage("settings-dictation", "engine");
    }
}
