namespace EnviousWispr.Core.Distribution;

/// <summary>What Windows says about whether somebody is at the PC. Null is "could not tell".</summary>
/// <param name="SinceInput">How long ago the last key or mouse input was.</param>
/// <param name="ScreenKeptOn">Whether a program asks for the screen to stay on, as a video or a call does.</param>
/// <param name="FullScreenApp">Whether a full-screen program, a game or a presentation is up.</param>
public readonly record struct AwayMoment(TimeSpan? SinceInput, bool? ScreenKeptOn, bool? FullScreenApp);

/// <summary>Everything a quiet install is decided on, read in one moment.</summary>
/// <param name="Away">What Windows says about the person.</param>
/// <param name="WindowOpen">Whether a window of ours is open, minimised included.</param>
/// <param name="SetupComplete">Whether first-run setup is finished.</param>
/// <param name="WorkRunning">Whether a dictation, a meeting, a file job or a download of ours is running.</param>
public readonly record struct QuietUpdateMoment(AwayMoment Away, bool WindowOpen, bool SetupComplete, bool WorkRunning);

/// <summary>What an offered update waits for, in a website copy.</summary>
public enum QuietUpdateStep
{
    /// <summary>The person decides: the switch is off, or the app cannot go on by itself.</summary>
    LeaveToPerson,
    WaitForUnmeteredNetwork,
    Download,
    Install,
}

/// <summary>Everything the next step of an offered update is decided on.</summary>
/// <param name="SwitchedOn">Whether the person turned automatic updates on.</param>
/// <param name="Offered">Whether an accepted look offers a newer version.</param>
/// <param name="GivenUp">Whether automatic updates gave up on that version.</param>
/// <param name="InstallPressed">Whether an install the person asked for is under way.</param>
/// <param name="Downloaded">Whether the offered Setup is here, whole.</param>
/// <param name="NetworkThere">Whether Windows says there is a network.</param>
/// <param name="Metered">Whether that network costs money by use.</param>
/// <param name="HasRoom">Whether the disk has room for the download and the install.</param>
public readonly record struct QuietUpdateFacts(
    bool SwitchedOn,
    bool Offered,
    bool GivenUp,
    bool InstallPressed,
    bool Downloaded,
    bool NetworkThere,
    bool Metered,
    bool HasRoom);

/// <summary>The rules by which a website copy fetches and installs an update by itself.</summary>
public static class QuietUpdatePolicy
{
    // The Mac's wait: long enough that a pause to read or think is not taken for leaving.
    public static TimeSpan InputNeeded { get; } = TimeSpan.FromMinutes(5);

    // SOME PROGRAMS KEEP THE SCREEN ON ALL DAY, and Windows tells only an administrator which one asks. A film somebody
    // watches and an editor left open look the same from here, so a screen that is kept on asks for a longer wait.
    public static TimeSpan InputNeededWhileScreenIsKeptOn { get; } = TimeSpan.FromMinutes(60);

    // A ready download that found no moment for days is offered openly: some people never close the window. Three days,
    // so that a PC that was off over a weekend does not give up on Monday morning.
    public static TimeSpan LongestWait { get; } = TimeSpan.FromDays(3);

    // A background download that failed this often is offered openly instead of being tried in silence for ever.
    public const int DownloadTries = 3;

    // The downloader has already waited out a short outage when it fails, so the next try is not at once.
    public static TimeSpan DownloadRetryWait { get; } = TimeSpan.FromMinutes(15);

    // Long enough to read why a pressed install did not happen and to press again.
    public static TimeSpan PressAnswerStays { get; } = TimeSpan.FromMinutes(15);

    // Shorter outages are ordinary; six hours without an answer on a working network is worth a report.
    public static TimeSpan CheckFailingAfter { get; } = TimeSpan.FromHours(6);

    /// <summary>Whether the update may be installed now. Anything that could not be told is a no.</summary>
    public static bool MayInstall(QuietUpdateMoment moment) =>
        moment is
        {
            Away: { SinceInput: { } sinceInput, ScreenKeptOn: { } screenKeptOn, FullScreenApp: false },
            WindowOpen: false,
            SetupComplete: true,
            WorkRunning: false,
        } &&
        sinceInput >= (screenKeptOn ? InputNeededWhileScreenIsKeptOn : InputNeeded);

    /// <summary>What happens next with an offered update.</summary>
    /// <remarks>
    /// A NETWORK THAT IS GONE IS STILL A DOWNLOAD UNDER WAY: it goes on by itself when the network is back, and a laptop
    /// that changes rooms must not show the banner and spend the one notice each time.
    /// </remarks>
    public static QuietUpdateStep NextStep(QuietUpdateFacts facts) => facts switch
    {
        { SwitchedOn: false } or { Offered: false } or { GivenUp: true } or { InstallPressed: true } =>
            QuietUpdateStep.LeaveToPerson,
        { Downloaded: true } => QuietUpdateStep.Install,
        { NetworkThere: false } => QuietUpdateStep.Download,
        { Metered: true } => QuietUpdateStep.WaitForUnmeteredNetwork,
        { HasRoom: false } => QuietUpdateStep.LeaveToPerson,
        _ => QuietUpdateStep.Download,
    };

    /// <summary>Whether the banner, the tray badge and the notice are held back, because the update really is under way by itself.</summary>
    public static bool HoldsCues(QuietUpdateStep step) => step is QuietUpdateStep.Download or QuietUpdateStep.Install;

    /// <summary>Whether this many background downloads without a file to install are enough to offer the version openly.</summary>
    public static bool GivesUpDownloading(int tries) => tries >= DownloadTries;

    /// <summary>Whether a download that has been ready this long found no moment and is offered openly.</summary>
    public static bool GivesUpWaiting(TimeSpan readyFor) => readyFor > LongestWait;
}
