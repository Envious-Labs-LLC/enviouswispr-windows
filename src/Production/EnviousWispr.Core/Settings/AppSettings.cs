namespace EnviousWispr.Core.Settings;

public sealed record AppSettings(
    int SchemaVersion,
    int LaunchCount,
    bool HasCompletedOnboarding,
    UserPreferences Preferences,
    ReusableUserData UserData,
    string? PreferredMicrophoneId = null,
    ObservabilityPreferences? Observability = null,
    /// <summary>The build whose release notes this person has already looked at.</summary>
    /// <remarks>
    /// APP STATE, NOT A PREFERENCE, WHICH IS WHY IT SITS BESIDE HasCompletedOnboarding. Nobody
    /// chooses it; the app records it. Putting it in UserPreferences would carry it into a portable
    /// profile, so importing somebody else's settings would mark YOUR release notes as read.
    ///
    /// NULL MEANS NEVER LOOKED, and on a first run that is the truth: the notes are new to them.
    /// </remarks>
    string? LastSeenReleaseNotes = null,

    /// <summary>How many times each language has been offered as a lock.</summary>
    /// <remarks>
    /// APP STATE, NOT A PREFERENCE, FOR THE SAME REASON AS LastSeenReleaseNotes. Nobody chooses it;
    /// the app records it. In UserPreferences it would travel in a portable profile, so importing
    /// somebody else's settings would silence an offer this person has never seen.
    ///
    /// A PROMISE TO GO QUIET THAT A RESTART UNDOES IS NOT A PROMISE. The offer stops after three
    /// times per language, and holding that only in memory gave every relaunch three more.
    ///
    /// NULL MEANS NOBODY HAS BEEN ASKED ANYTHING, which is the truth on a first run.
    /// </remarks>
    string? LanguageOfferHistory = null,

    /// <summary>Up to five recently selected picker languages (e.g. "ja", "en-gb"), newest first.</summary>
    IReadOnlyList<string>? RecentLanguages = null,

    /// <summary>Whether the user dismissed the first-use ChatGPT plan sign-in notice in AI Polish settings.</summary>
    bool ChatGptPlanNoticeAcknowledged = false,

    /// <summary>Whether the person permanently muted the remote desktop discovery card on this PC.</summary>
    bool RemoteDesktopDiscoveryDismissed = false)
{
    public const int CurrentSchemaVersion = 42;

    public static AppSettings Default { get; } = new(
        CurrentSchemaVersion,
        LaunchCount: 0,
        HasCompletedOnboarding: false,
        UserPreferences.Default,
        ReusableUserData.Empty,
        PreferredMicrophoneId: null,
        Observability: ObservabilityPreferences.Default);

    /// <summary>What a person with no settings file at all starts on: the defaults plus the six example snippets.</summary>
    /// <remarks>
    /// ONLY FOR A PROFILE THAT HAS NEVER EXISTED. The store returns this for a missing file and nothing else; an
    /// unreadable, newer, migrated or reset file starts from <see cref="Default"/>, so an example is never added to
    /// a list a person already had (<see cref="SnippetStarters"/>).
    /// </remarks>
    public static AppSettings FreshInstall { get; } = Default with
    {
        UserData = ReusableUserData.Empty.WithSnippets(SnippetStarters.All).WithHasSeededStarterSnippets(true),
    };

    public PortableProfile ToPortableProfile() => new(
        PortableProfile.CurrentSchemaVersion,
        // The recording notice is a promise by the person at this PC, so it never leaves in a profile.
        WithRecordingNotice(Preferences, accepted: false),
        UserData);

    public AppSettings Apply(PortableProfile profile) => this with
    {
        Preferences = WithRecordingNotice(profile.Preferences, Preferences.EffectiveMeetings.RecordingNoticeAccepted),
        UserData = profile.UserData.HasSeededStarterSnippets
            ? profile.UserData
            : profile.UserData.WithHasSeededStarterSnippets(true),
    };

    private static UserPreferences WithRecordingNotice(UserPreferences preferences, bool accepted) =>
        preferences.EffectiveMeetings.RecordingNoticeAccepted == accepted
            ? preferences
            : preferences with
            {
                Meetings = preferences.EffectiveMeetings with { RecordingNoticeAccepted = accepted },
            };
}
