using EnviousWispr.Pipeline;
using EnviousWispr.Presentation;

namespace EnviousWispr.App;

/// <summary>What the Transcribe a File page asks the app to do with a transcript it already has. Ref: #924.</summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// AI Polish again over a transcript that is not in History, from its words before AI Polish. Saves nothing; the
    /// result holds the given transcript itself when there is no new version.
    /// </summary>
    public Func<FileTranscriptionResult, FileTranscriptionPolishConsent, IProgress<FileTranscriptionProgress>, CancellationToken, Task<FileCleanAgainResult>>? CleanFileTranscriptAgain { get; set; }
}
