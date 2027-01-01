using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>The four steps of the Transcribe a File page, as numbered on its step bar. Ref: #924.</summary>
public enum TranscribeFileStep
{
    ChooseFile = 1,
    SetUp = 2,
    Working = 3,
    Done = 4,
}

/// <summary>A choice opened from Set up, shown in place of its cards.</summary>
public enum TranscribeFileSubPage
{
    None,
    SpeechModel,
    Language,
    AiPolish,
}

/// <summary>What the large button on Set up does.</summary>
public enum TranscribeFileSetupAction
{
    Start,
    TryAgain,
    CleanAgain,
    ChooseSpeechModel,
    FinishPolishSetup,
    CheckingPolish,
}

/// <summary>Which words the finished transcript shows.</summary>
public enum TranscribeFileTextView
{
    Cleaned,
    MarkedUp,
    Original,
}

/// <summary>Everything one run is started with, frozen when Start is pressed.</summary>
/// <param name="Model">Null means the model dictation uses. Never null when <paramref name="Language"/> is set: dictation's engine keeps its own language.</param>
/// <param name="Language">The language for this file alone, or null for dictation's.</param>
public sealed record FileRunRequest(
    string Path,
    FinalAsrEngine? Model,
    string? Language,
    FileTranscriptionPolishConsent Polish);

/// <summary>What the file itself says, read when it is picked.</summary>
public sealed record TranscribeFileMedia(
    string Path,
    string Name,
    long Bytes,
    TimeSpan? Duration,
    string? Codec,
    int? SampleRate,
    int? Channels,
    bool HasVideo);

/// <summary>The picked file in words.</summary>
/// <param name="ShortDetail">For a narrow window.</param>
public sealed record TranscribeFileFacts(string Name, string Detail, string ShortDetail, TimeSpan? Duration, bool HasVideo);

/// <summary>The line at the bottom of every step: where the words go.</summary>
/// <param name="Lead">The short promise, shown in green.</param>
/// <param name="NarrowDetail">What is left of <paramref name="Detail"/> in a narrow window, or null for nothing.</param>
/// <param name="Warning">That dictation is paused, or null.</param>
public sealed record TranscribeFileFooter(string Lead, string? Detail, string? NarrowDetail, string? Warning = null);

/// <summary>One cell of "How it will run".</summary>
public sealed record TranscribeFileChoice(string Label, string Value, string Detail, bool CanChange);

/// <param name="Engine">Null is the row that turns AI polish off.</param>
public sealed record TranscribeFilePolishRow(PolishProvider? Engine, string Name, string Status, string Description, bool IsReady, bool IsSelected);

public sealed record TranscribeFileLanguageRow(string Code, string Name, string? Note, bool IsSelected);

/// <summary>Everything the Set up step shows.</summary>
/// <param name="TimeEstimate">Null while this PC has no measured pace for the model.</param>
public sealed record TranscribeFileSetupModel(
    TranscribeFileFacts File,
    string? Subtitle,
    TranscribeFileChoice Speech,
    TranscribeFileChoice Polish,
    TranscribeFileChoice Language,
    TranscribeFileChoice Speakers,
    string? TimeEstimate,
    TranscribeFileSetupAction Action,
    bool CanGoBack,
    bool CanChangeFile,
    TranscribeFileFooter Footer,
    TranscribeFileSubPage SubPage,
    IReadOnlyList<FileSpeechModelRow> SpeechRows,
    string SpeechLead,
    IReadOnlyList<TranscribeFileLanguageRow> LanguageRows,
    IReadOnlyList<TranscribeFilePolishRow> PolishRows,
    TranscribeFileProblem? Problem = null);

public enum TranscribeFileStageMark
{
    Pending,
    Active,
    Done,
}

/// <param name="Fraction">Null on an active stage whose length is not known.</param>
public sealed record TranscribeFileStage(string Name, TranscribeFileStageMark Mark, string? Value, double? Fraction, string? Detail);

/// <summary>The four numbers beside the stages. Null is not known yet.</summary>
public sealed record TranscribeFileNumbers(string? Transcribed, string? Words, string? Speakers, string? Sections);

/// <summary>Everything the Working step shows.</summary>
/// <param name="HeardFraction">How much of the recording is transcribed, 0 to 1.</param>
public sealed record TranscribeFileWorkingModel(
    string Title,
    string Subtitle,
    IReadOnlyList<TranscribeFileStage> Stages,
    TranscribeFileNumbers Numbers,
    double HeardFraction,
    string? Length,
    int Speakers,
    bool IsCleaning,
    bool IsStopping,
    TranscribeFileFooter Footer,
    // Who talks in each part of the bar, by speaker colour. Null or empty until two or more voices are known.
    IReadOnlyList<int>? SpeakerColours = null,
    double CleanedFraction = 0);

/// <summary>One paragraph of the finished transcript.</summary>
/// <param name="Voice">Null for a recording of one voice.</param>
/// <param name="Colour">Which speaker colour, from 0.</param>
/// <param name="StartMs">Null when the time is not known for certain: the paragraph then shows none and cannot be played from.</param>
/// <param name="Edits">What AI polish changed, in the marked up view only.</param>
public sealed record FileTranscriptLine(
    int? Voice,
    string? Speaker,
    int? Colour,
    long? StartMs,
    long? EndMs,
    string Text,
    IReadOnlyList<MarkedUpRun>? Edits = null);

/// <summary>Everything the Done step shows except the player's moving state.</summary>
/// <param name="SavedText">Whether this version is in History, in words.</param>
/// <param name="People">Empty when there are no speaker labels.</param>
/// <param name="SubtitleHint">Why subtitles cannot be saved, or null when they can.</param>
public sealed record TranscribeFileDoneModel(
    string DocumentId,
    string Title,
    string Facts,
    IReadOnlyList<string> Chips,
    string SavedText,
    bool IsSaved,
    IReadOnlyList<string> Notices,
    bool ShowGoToReview,
    TranscribeFileTextView View,
    bool HasCleanedVersion,
    string? ChangeSummary,
    bool ShowTimestamps,
    bool HasTimes,
    IReadOnlyList<FileTranscriptLine> Lines,
    IReadOnlyList<SpeakerPersonRow> People,
    bool IncludeSpeakerNames,
    string? SubtitleHint,
    bool HasVideo,
    TranscribeFileFooter Footer,
    TranscribeFileProblem? Problem = null);

public enum TranscribeFileProblemAction
{
    ChooseAnotherFile,
    TryAgain,
    ChangeModel,
    CleanAgain,
    ReadItNow,
}

/// <summary>A run that did not end well, in words, with what to do next.</summary>
public sealed record TranscribeFileProblem(
    string Title,
    string Sentence,
    TranscribeFileProblemAction Primary,
    TranscribeFileProblemAction? Secondary = null,
    bool IsWarning = true);

/// <summary>What the file player is doing now.</summary>
/// <param name="Problem">Why the recording cannot be played, or null.</param>
public sealed record FilePlayerSnapshot(
    bool IsReady,
    bool IsPlaying,
    bool HasEnded,
    bool CanSeek,
    bool HasVideo,
    TimeSpan Position,
    TimeSpan Duration,
    double Speed,
    string? Problem)
{
    public static FilePlayerSnapshot Closed { get; } =
        new(false, false, false, false, false, TimeSpan.Zero, TimeSpan.Zero, 1, null);
}

/// <summary>How long the parts of one completed run took, for the next estimate. Lengths only.</summary>
public sealed record FilePaceSample(FinalAsrEngine Engine, TimeSpan Audio, TimeSpan Transcribing, TimeSpan FindingSpeakers, TimeSpan? Polishing);
