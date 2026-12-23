using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Sessions;

/// <summary>How one take ended. Every take that starts ends in exactly one of these (#498).</summary>
/// <remarks>APPEND ONLY: the names are written to the local diagnostic log and read back from it.</remarks>
public enum DictationTakeOutcome
{
    /// <summary>A paste was sent to the target, or the words were written into it directly.</summary>
    Pasted,

    /// <summary>The words were put on the clipboard: the person asked for that, or a paste was not possible.</summary>
    ClipboardOnly,

    /// <summary>Delivery was attempted and the words reached neither the target nor the clipboard.</summary>
    NotDelivered,

    /// <summary>The words were kept for the person to recover, and no delivery was attempted.</summary>
    HeldForRecovery,

    /// <summary>Escape Recovery was asked for and History holds the words.</summary>
    SavedAfterCancel,

    /// <summary>The key was let go too soon for the take to count.</summary>
    TooShort,

    Cancelled,

    /// <summary>The microphone sent nothing but silence.</summary>
    NoSound,

    /// <summary>Sound arrived and no words came out of it.</summary>
    NoSpeech,

    Failed,

    /// <summary>Work the take owns would not stop; the app is waiting for it.</summary>
    Stuck,

    /// <summary>The app was closed while the take was still live.</summary>
    Interrupted,
}

/// <summary>The one ending of one take.</summary>
public sealed record DictationTakeEnding(
    DictationSessionId SessionId,
    DictationTakeOutcome Outcome,
    AppErrorCode? ErrorCode = null);
