using EnviousWispr.Core.Meetings;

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
    bool RemoteDesktopDiscoveryDismissed = false,

    /// <summary>The Bluetooth headsets with Fast Bluetooth Mode on: microphone id to the name it was switched on under.</summary>
    /// <remarks>
    /// BESIDE THE PREFERENCES, NOT IN THEM. The ids belong to this PC and the names are personal ("Anna's AirPods"),
    /// so they never travel in a portable profile, and the settings-changed report reads only Preferences. Ref: #840.
    /// </remarks>
    IReadOnlyDictionary<string, string>? FastBluetoothHeadsets = null,

    /// <summary>Whether a copy installed from our website installs updates by itself.</summary>
    /// <remarks>
    /// ON FOR A NEW INSTALL ONLY (<see cref="FreshInstall"/>). Everyone who had the app before keeps what they have, and
    /// a file without this choice means off, so an upgrade never starts to install updates unasked.
    /// BESIDE THE PREFERENCES, NOT IN THEM, because it is a choice about this PC's copy: a portable profile must never
    /// turn it on, and <see cref="UserPreferences.InstallUpdatesAutomatically"/> stays the Store's choice.
    /// </remarks>
    bool InstallWebsiteUpdatesAutomatically = false,

    /// <summary>The newest version this PC has already shown a notification for, so each is announced once.</summary>
    /// <remarks>APP STATE, NOT A PREFERENCE: nobody chooses it, and it must not travel in a portable profile.</remarks>
    string? NotifiedUpdateVersion = null,

    /// <summary>The version this PC stopped trying to install by itself, so it is offered with the usual cues.</summary>
    /// <remarks>APP STATE, NOT A PREFERENCE: it records what happened on this PC and must not travel in a portable profile.</remarks>
    string? GivenUpUpdateVersion = null)
{
    public const int CurrentSchemaVersion = 52;

    /// <summary>The most headsets Fast Bluetooth Mode remembers, and the longest name it keeps.</summary>
    public const int MaximumFastBluetoothHeadsets = 16;
    public const int MaximumHeadsetNameLength = 256;

    public static AppSettings Default { get; } = new(
        CurrentSchemaVersion,
        LaunchCount: 0,
        HasCompletedOnboarding: false,
        UserPreferences.Default,
        ReusableUserData.Empty,
        PreferredMicrophoneId: null,
        Observability: ObservabilityPreferences.Default);

    /// <summary>What a person with no settings file at all starts on: the defaults, automatic updates and six example snippets.</summary>
    /// <remarks>
    /// ONLY FOR A PROFILE THAT HAS NEVER EXISTED. The store returns this for a missing file and nothing else; an
    /// unreadable, newer, migrated or reset file starts from <see cref="Default"/>, so an example is never added to
    /// a list a person already had (<see cref="SnippetStarters"/>) and automatic updates never go on for them.
    /// </remarks>
    public static AppSettings FreshInstall { get; } = Default with
    {
        UserData = ReusableUserData.Empty.WithSnippets(SnippetStarters.All).WithHasSeededStarterSnippets(true),
        InstallWebsiteUpdatesAutomatically = true,
    };

    public PortableProfile ToPortableProfile() => new(
        PortableProfile.CurrentSchemaVersion,
        // The recording notice is a promise by the person at this PC, an input channel belongs to this PC's
        // microphones and an added call app to its folders, so none of them leaves in a profile.
        WithAddedCallApps(WithRecordingNotice(Preferences, accepted: false), apps: null) with { InputChannelByDeviceId = null },
        UserData);

    /// <summary>Takes over an imported profile, keeping what belongs to this PC.</summary>
    /// <param name="profile">The imported profile.</param>
    /// <param name="shorterKeepTimeAccepted">
    /// The person was asked and said yes. Without it a profile with a shorter History keep time leaves this PC's
    /// keep time as it is, so an import never deletes History on its own. Ref: #651.
    /// </param>
    public AppSettings Apply(PortableProfile profile, bool shorterKeepTimeAccepted = false)
    {
        var preferences = WithAddedCallApps(
            WithRecordingNotice(profile.Preferences, Preferences.EffectiveMeetings.RecordingNoticeAccepted),
            Preferences.EffectiveMeetings.AddedCallApps);
        preferences = preferences with { InputChannelByDeviceId = Preferences.InputChannelByDeviceId };
        var keptDays = Preferences.History.RetentionDays;
        if (!shorterKeepTimeAccepted && RetentionDays.Shortens(keptDays, preferences.History.RetentionDays))
        {
            preferences = preferences with { History = preferences.History with { RetentionDays = keptDays } };
        }

        return this with
        {
            Preferences = preferences,
            UserData = profile.UserData.HasSeededStarterSnippets
                ? profile.UserData
                : profile.UserData.WithHasSeededStarterSnippets(true),
        };
    }

    private static UserPreferences WithAddedCallApps(UserPreferences preferences, IReadOnlyList<AddedCallApp>? apps) =>
        ReferenceEquals(preferences.EffectiveMeetings.AddedCallApps, apps)
            ? preferences
            : preferences with { Meetings = preferences.EffectiveMeetings with { AddedCallApps = apps } };

    private static UserPreferences WithRecordingNotice(UserPreferences preferences, bool accepted) =>
        preferences.EffectiveMeetings.RecordingNoticeAccepted == accepted
            ? preferences
            : preferences with
            {
                Meetings = preferences.EffectiveMeetings with { RecordingNoticeAccepted = accepted },
            };
}
