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
    private const string VersionNumber = "1.1.0";
    public const string CurrentVersionTitle = "Version " + VersionNumber;

    public static string CurrentReleaseSummaryText => Loc.T(
        "This update is in German, French and Spanish too, tells the people in your meetings apart, and writes the summary when a meeting ends.");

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
                    "new-meeting-speakers",
                    "\uE716",
                    Loc.T("See who said what in a meeting"),
                    Loc.T("EnviousMeet tells the people on a call apart on your PC. Type their names, or let a Microsoft Teams call in Chrome or Edge fill them in.")),
                new(
                    "new-automatic-summaries",
                    "\uE945",
                    Loc.T("Meeting summaries write themselves"),
                    Loc.T("When a meeting ends, the summary engine you chose writes the summary and names the meeting, and you can tick off its action items. To turn this off, open EnviousMeet, Summaries.")),
                new(
                    "new-note-apps",
                    "\uE724",
                    Loc.T("Send meeting notes to your notes app"),
                    Loc.T("Send a meeting's note to Obsidian, Notion or OneNote.")),
                new(
                    "new-own-call-apps",
                    "\uE717",
                    Loc.T("Add your own call apps"),
                    Loc.T("Add the app you take calls in under EnviousMeet, Call Apps, and EnviousMeet asks when a call starts there.")),
                new(
                    "new-file-speakers",
                    "\uE8E5",
                    Loc.T("Speaker labels in Transcribe a File"),
                    Loc.T("See who said what in an audio or video file, and give each speaker a name.")),
                new(
                    "new-s1-mini",
                    "\uE8D2",
                    Loc.T("S1-mini, another small polish model"),
                    Loc.T("S1-mini by Superwhisper cleans up your dictations on your PC, offline. Download it in AI Polish.")),
                new(
                    "new-contact-names",
                    "\uE77B",
                    Loc.T("Names from your contacts"),
                    Loc.T("Import a vCard or CSV file, and EnviousWispr spells the names of the people you know correctly.")),
                new(
                    "new-quiet-updates",
                    "\uE895",
                    Loc.T("Updates while you are away"),
                    Loc.T("With Install updates automatically on, a new version installs while nobody is using the PC.")),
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
