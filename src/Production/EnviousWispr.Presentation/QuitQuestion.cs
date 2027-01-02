using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>
/// Decides whether the app may leave while a file's words or meeting notes would be lost. It asks once and never holds the app: a
/// second Quit while the question stands leaves, and so does a question that cannot be shown. Ref: #732.
/// </summary>
public sealed class QuitQuestion
{
    public static string Title => Loc.T("Quit without saving?");
    public static string ConfirmLabel => Loc.T("Quit");
    public static string StillRunningWarning =>
        Loc.T("A file is still being transcribed. If you quit now, its words are lost.");
    public static string MeetingNotesWarning =>
        Loc.T("Your meeting notes couldn't be saved. If you quit now, what you typed is lost.");

    private bool _looking;
    private bool _standing;

    /// <summary>The warning leaving now calls for, or null when nothing would be lost.</summary>
    /// <remarks>A run cut short while polishing is saved like a finished one, so with History on it loses no words.</remarks>
    public static string? WouldLose(FileTranscriptionSaveGuard guard, bool running, bool polishing, bool historyOn) =>
        guard.HasUnsavedDocument ? guard.DiscardWarning
        : running && !(polishing && historyOn) ? StillRunningWarning
        : null;

    /// <param name="lookAgain">Reads History again; waited for no longer than <paramref name="patience"/>.</param>
    /// <param name="warning">What <see cref="WouldLose"/> says once History has been read.</param>
    /// <param name="ask">True to leave, false to stay, null when the question could not be shown.</param>
    public async Task<bool> MayQuitAsync(
        Func<Task> lookAgain,
        Task patience,
        Func<string?> warning,
        Func<string, Task<bool?>> ask)
    {
        if (_standing)
        {
            return true;
        }

        if (_looking)
        {
            return false;
        }

        _looking = true;
        try
        {
            await Task.WhenAny(lookAgain(), patience).ConfigureAwait(true);
            if (warning() is not { } text)
            {
                return true;
            }

            _standing = true;
            return await ask(text).ConfigureAwait(true) != false;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return true;
        }
        finally
        {
            _looking = false;
            _standing = false;
        }
    }
}
