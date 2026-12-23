namespace EnviousWispr.Core.Diagnostics;

/// <summary>Which part of the paste keystroke Windows did not take.</summary>
public enum PasteSendFailure
{
    /// <summary>The key-down send put in no events: nothing was pressed, so nothing can have pasted.</summary>
    KeyDownNothingSent,

    /// <summary>The key-down send put in some of its events.</summary>
    KeyDownPartlySent,

    /// <summary>The key-down went in whole and the release did not; the words may already have pasted.</summary>
    KeyUpFailed,

    /// <summary>The keystroke could not be sent and there is no count to say how far it got.</summary>
    Unavailable,
}

/// <summary>The desktop receiving input when a send came back short. A kind, never a name.</summary>
public enum PasteDesktopKind
{
    Ordinary,
    Other,
    CouldNotOpen,
}

/// <summary>A paste keystroke that came back short, and how the take's tries ended.</summary>
/// <remarks>
/// ONLY WRITTEN WHEN A SEND CAME BACK SHORT (#499). The failure, the count, the error and the desktop are
/// those of the FIRST short send when a later try delivered, and of the LAST one when none did; Tries is how
/// many key-down sends the take made. Whether one worked is the line's own event.
/// </remarks>
public sealed record PasteKeyDiagnostic(
    PasteSendFailure Failure,
    int Inserted,
    int Win32Error,
    PasteDesktopKind Desktop,
    int Tries)
{
    public const int MaximumInserted = 4;
    public const int MaximumWin32Error = 65_535;
    public const int MaximumTries = 4;

    public bool IsWithinBounds() =>
        Enum.IsDefined(Failure) &&
        Enum.IsDefined(Desktop) &&
        Inserted is >= 0 and <= MaximumInserted &&
        Win32Error is >= 0 and <= MaximumWin32Error &&
        Tries is >= 1 and <= MaximumTries;
}
