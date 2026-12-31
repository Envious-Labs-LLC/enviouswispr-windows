namespace EnviousWispr.Core.Distribution;

/// <summary>What an update check or install came to, in a Store copy or in a copy installed from our website.</summary>
/// <remarks>
/// ONLY WHAT ONE OF THE TWO CAN PRODUCE. Microsoft signs and delivers a Store package, so a Store copy never reaches
/// <see cref="DownloadFailed"/>, <see cref="Unverified"/> or <see cref="NotInstalled"/>: a direct copy does that work itself.
/// </remarks>
public enum UpdateOperationStatus
{
    /// <summary>This copy has no package identity, so it was not installed from the Store and makes no Store call.</summary>
    NotPackaged,

    /// <summary>A dictation is recording or processing; the install was not requested.</summary>
    BusyDictating,

    /// <summary>A file is being transcribed; it holds the session until it finishes or is stopped. Ref: #211.</summary>
    BusyTranscribingFile,

    /// <summary>A meeting is being recorded; the install was not requested.</summary>
    BusyRecordingMeeting,

    /// <summary>There is nothing newer for this copy.</summary>
    NoUpdate,

    /// <summary>There is a newer version; it is kept pending until the person asks to install it.</summary>
    UpdateAvailable,

    /// <summary>The Store accepted the install, or our update is verified and unpacked; the app closes.</summary>
    Installing,

    /// <summary>The person declined the Store's install prompt, or chose to stay when asked before the update.</summary>
    Cancelled,

    /// <summary>The Store call failed or ended in any state other than completed or cancelled; in a direct copy, the check failed.</summary>
    Failed,

    /// <summary>A direct copy did not get the whole Setup.</summary>
    DownloadFailed,

    /// <summary>A direct copy refused the Setup it downloaded, because the file could not be confirmed as ours; it is deleted.</summary>
    Unverified,

    /// <summary>A direct copy could not unpack an update that is ours, for example on a full disk. The app stays open.</summary>
    NotInstalled,
}

/// <param name="Status">What happened.</param>
/// <param name="Version">The newest version on offer for <see cref="UpdateOperationStatus.UpdateAvailable"/>, the installed version for <see cref="UpdateOperationStatus.NoUpdate"/>; otherwise null.</param>
public sealed record UpdateOperationResult(
    UpdateOperationStatus Status,
    string? Version = null)
{
    public bool CanApply => Status == UpdateOperationStatus.UpdateAvailable;
}
