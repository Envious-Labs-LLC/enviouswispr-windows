using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>Why a run did not end well, as far as the words on screen care.</summary>
public enum TranscribeFileProblemKind
{
    CannotRead,
    NoSpeech,
    DictationRunning,
    OtherHolder,
    ModelNotInstalled,
    ModelDidNotLoad,
    Failed,
    PolishFailed,
}

/// <summary>One table from what happened to its title, sentence and buttons. Ref: #924.</summary>
public static class TranscribeFileProblems
{
    /// <summary>The kinds of file the app opens, measured on Windows.</summary>
    public static IReadOnlyList<string> Formats { get; } =
        ["mp4", "mov", "m4v", "mkv", "webm", "avi", "wmv", "wav", "mp3", "m4a", "flac", "wma", "mpg"];

    /// <param name="hasWords">There is a transcript, so only the cleanup can run again.</param>
    /// <param name="modelName">The speech model chosen for this file.</param>
    public static TranscribeFileProblem For(TranscribeFileProblemKind kind, bool hasWords, string modelName)
    {
        var problem = WithoutWords(kind, modelName);
        if (!hasWords)
        {
            return problem;
        }

        return kind == TranscribeFileProblemKind.PolishFailed
            ? new(
                Loc.T("Your words are safe"),
                Loc.T("The transcript is done, but the cleanup did not start. Read it now, or clean it again."),
                TranscribeFileProblemAction.CleanAgain,
                TranscribeFileProblemAction.ReadItNow,
                IsWarning: false)
            : problem with
            {
                Sentence = Loc.T("Your words are still here. Clean it again when you are ready."),
                Primary = TranscribeFileProblemAction.CleanAgain,
                Secondary = null,
            };
    }

    private static TranscribeFileProblem WithoutWords(TranscribeFileProblemKind kind, string modelName) => kind switch
    {
        TranscribeFileProblemKind.CannotRead => new(
            Loc.T("We cannot open this file"),
            Loc.Format("It may be damaged. These types work: {0}.", string.Join(", ", Formats)),
            TranscribeFileProblemAction.ChooseAnotherFile),
        TranscribeFileProblemKind.NoSpeech => new(
            Loc.T("No speech found"),
            Loc.T("We heard no words in this file. Play the file to check that someone talks in it."),
            TranscribeFileProblemAction.ChooseAnotherFile,
            TranscribeFileProblemAction.ChangeModel),
        TranscribeFileProblemKind.DictationRunning => new(
            Loc.T("A dictation is running"),
            Loc.T("Finish your dictation first. Your file and your choices stay here."),
            TranscribeFileProblemAction.TryAgain),
        TranscribeFileProblemKind.OtherHolder => new(
            Loc.T("EnviousWispr is busy"),
            Loc.T("Wait until it finishes. Nothing here is lost."),
            TranscribeFileProblemAction.TryAgain),
        TranscribeFileProblemKind.ModelNotInstalled => new(
            Loc.Format("{0} is not on this PC", modelName),
            Loc.T("Choose a model that is already on this PC."),
            TranscribeFileProblemAction.ChangeModel,
            IsWarning: false),
        TranscribeFileProblemKind.ModelDidNotLoad => new(
            Loc.T("The speech model did not start"),
            Loc.T("Your file is fine and it is still here. Nothing is lost."),
            TranscribeFileProblemAction.TryAgain,
            TranscribeFileProblemAction.ChangeModel),
        // AI polish only fails over words, which the caller words itself; without them the file is unfinished.
        TranscribeFileProblemKind.Failed or TranscribeFileProblemKind.PolishFailed => new(
            Loc.T("The file did not finish"),
            Loc.T("Your file is still here, so you do not need to choose it again."),
            TranscribeFileProblemAction.TryAgain),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
