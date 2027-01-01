using EnviousWispr.Core.Localization;

namespace EnviousWispr.Presentation;

/// <summary>One feature highlight row shown inside the What's New page.</summary>
public sealed record WhatsNewHighlightItem(
    string Id,
    string Glyph,
    string Title,
    string Description);

/// <summary>One grouped capability card rendered on the What's New page.</summary>
public sealed record WhatsNewSectionGroup(
    string Id,
    string Heading,
    IReadOnlyList<WhatsNewHighlightItem> Items);

/// <summary>Complete structured showcase for the Windows What's New page.</summary>
public sealed record WhatsNewShowcase(
    string ReleaseVersionTitle,
    string ReleaseSummaryText,
    IReadOnlyList<WhatsNewSectionGroup> Sections);

/// <summary>Pure presentation catalog for the Windows What's New page.</summary>
public static class WhatsNewPresentation
{
    private const string VersionNumber = "1.0.1";
    public const string CurrentVersionTitle = "Version " + VersionNumber;

    public static string CurrentReleaseSummaryText => Loc.T(
        "This update brings a stuck microphone back without a restart and lets you dictate with a mouse side button.");

    public static WhatsNewShowcase BuildShowcase() => new(
        Loc.Format("Version {0}", VersionNumber),
        CurrentReleaseSummaryText,
        GetHighlightSections());

    // BUILT ON EACH CALL, NEVER KEPT: a kept list would hold the words of whichever language asked first.
    // Every heading, title and description is asked for through Loc; a test fails on one that is not.
    public static WhatsNewSectionGroup[] GetHighlightSections() =>
    [
        new(
            "new-in-this-version",
            Loc.T("New in This Version"),
            [
                new(
                    "new-languages",
                    "\uF2B7",
                    Loc.T("Now in German, French and Spanish"),
                    Loc.T("EnviousWispr follows your Windows language. To pick another, open App Settings, App language, then relaunch.")),
                new(
                    "new-microphone-recovers",
                    "\uE720",
                    Loc.T("A stuck microphone comes back by itself"),
                    Loc.T("If your microphone stops answering, EnviousWispr tries it again on a later press. You no longer have to restart the app.")),
                new(
                    "new-mouse-side-button",
                    "\uE962",
                    Loc.T("Dictate with a mouse side button"),
                    Loc.T("Choose Mouse Back or Mouse Forward in Keybinds, then hold it and speak.")),
                new(
                    "new-stop-when-i-stop",
                    "\uE71A",
                    Loc.T("Better at hearing when you stop speaking"),
                    Loc.T("With Stop recording when I stop speaking on, a fan, typing or music no longer keeps a hands-free recording open the way it did.")),
                new(
                    "new-fast-bluetooth",
                    "\uE702",
                    Loc.T("Fast Bluetooth Mode"),
                    Loc.T("Turn it on for your headset under Microphone, and the headset stays ready for up to two minutes after a dictation.")),
                new(
                    "new-help-answers",
                    "\uE897",
                    Loc.T("Help answers in Send Feedback"),
                    Loc.T("When a help answer fits your message, you see it before you send. Matching runs on your PC.")),
            ]),
        new(
            "enviousmeet",
            Loc.T("EnviousMeet Meetings & Calls"),
            [
                new(
                    "enviousmeet-dual-track",
                    "\uE716",
                    Loc.T("Dual-track call recording without meeting bots"),
                    Loc.T("Capture your microphone and system call audio on separate tracks so transcripts stay clear. Recordings stay on your PC; a cloud summary sends the transcript, your notes, the names of the people on the call and what you entered in About you to the provider you choose.")),
                new(
                    "enviousmeet-call-detection",
                    "\uE774",
                    Loc.T("Automatic call detection across desktop apps and 22 browser sites"),
                    Loc.T("Detect active meetings automatically in desktop apps and 22 browser calling sites, with caller names carried in from Google Voice.")),
                new(
                    "enviousmeet-live-words-mute",
                    "\uE8BD",
                    Loc.T("Live Words and Follow call mute"),
                    Loc.T("Follow live words while a meeting is running, and let your microphone track follow the mute button in supported Zoom, Teams and Google Meet calls.")),
                new(
                    "enviousmeet-engines-summaries",
                    "\uE945",
                    Loc.T("Per-meeting speech engines and AI summaries"),
                    Loc.T("Choose the speech engine and language for each meeting, then write structured summaries with Ollama or your connected cloud AI account.")),
            ]),
        new(
            "ranked-search",
            Loc.T("Ranked Settings Search"),
            [
                new(
                    "settings-search-ctrl-f",
                    "\uE721",
                    Loc.T("Press Control+F anywhere to jump to any setting"),
                    Loc.T("Search every page, tab, and control from anywhere in the window using plain phrases or everyday names.")),
                new(
                    "settings-search-rings-hints",
                    "\uE890",
                    Loc.T("Highlight rings and calm reveal hints"),
                    Loc.T("Land right on the matching control with a clear accent ring and a calm hint showing which toggle or option reveals hidden controls.")),
            ]),
        new(
            "chatgpt-and-polish",
            Loc.T("Sign in with ChatGPT & AI Polish"),
            [
                new(
                    "chatgpt-sign-in",
                    "\uE77B",
                    Loc.T("Sign in with ChatGPT"),
                    Loc.T("Connect your ChatGPT account directly in AI Polish without managing API keys, or bring your own OpenAI, Anthropic, or Gemini key.")),
                new(
                    "faster-polish-eg1",
                    "\uE945",
                    Loc.T("Faster Polish and refreshed EG-1 cards"),
                    Loc.T("Turn on Faster Polish for quicker cloud rewrites and choose the right local EG-1 size from redesigned status and memory cards.")),
                new(
                    "spoken-punctuation-setup",
                    "\uE8D2",
                    Loc.T("Spoken Punctuation setup"),
                    Loc.T("Customize spoken punctuation start words per language and choose whether saying period inserts a symbol or the word itself.")),
            ]),
        new(
            "transcribe-file-subtitles",
            Loc.T("Transcribe a File & Subtitles"),
            [
                new(
                    "single-drop-explorer",
                    "\uE8E5",
                    Loc.T("Single drop area"),
                    Loc.T("Drop an audio or video file into one clean drop zone, or choose one.")),
                new(
                    "cleaned-original-subtitles",
                    "\uE7F0",
                    Loc.T("Cleaned vs. Original review and subtitle export"),
                    Loc.T("Run optional AI cleanup on file transcripts, switch between Cleaned and Original text, and export SRT or WebVTT subtitles.")),
            ]),
        new(
            "audio-shortcuts-craft",
            Loc.T("Audio, Shortcuts & Controls Craft"),
            [
                new(
                    "audio-ducking-channels-bluetooth",
                    "\uE767",
                    Loc.T("Media ducking, input channel selection, and Bluetooth guide"),
                    Loc.T("Lower or pause other audio during dictation, pick a specific channel on multi-channel interfaces, and view Bluetooth headset setup tips.")),
                new(
                    "shortcuts-unpolished-translate-lock",
                    "\uE765",
                    Loc.T("Unpolished, translate, and Hold + Space shortcuts"),
                    Loc.T("Use dedicated shortcuts to dictate without AI Polish or translate on the fly, or press Hold + Space in Push to Talk to lock hands-free mode.")),
                new(
                    "learning-blocked-idle-updates",
                    "\uE736",
                    Loc.T("Blocked words, look-alike learning, and updates you choose"),
                    Loc.T("Review blocked words, learn look-alike spellings from your edits, and install a new version when you choose.")),
            ]),
    ];
}
