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
    public const string CurrentVersionTitle = "Version 1.0.1";
    public const string CurrentReleaseSummaryText =
        "This update brings a stuck microphone back without a restart and adds a mouse button for dictation. Below it is everything you can do with EnviousWispr.";

    private static readonly WhatsNewSectionGroup[] CachedSections =
    [
        new(
            "new-in-this-version",
            "New in This Version",
            [
                new(
                    "new-microphone-recovers",
                    "\uE720",
                    "A stuck microphone comes back by itself",
                    "If your microphone stops answering, EnviousWispr tries it again on a later press. You no longer have to restart the app."),
                new(
                    "new-mouse-side-button",
                    "\uE962",
                    "Dictate with a mouse side button",
                    "Choose Mouse Back or Mouse Forward in Keybinds, then hold it and speak."),
                new(
                    "new-stop-when-i-stop",
                    "\uE71A",
                    "Better at hearing when you stop speaking",
                    "With Stop recording when I stop speaking on, a fan, typing or music no longer keeps a hands-free recording open the way it did."),
                new(
                    "new-fast-bluetooth",
                    "\uE702",
                    "Fast Bluetooth Mode",
                    "Turn it on for your headset under Microphone, and the headset stays ready for up to two minutes after a dictation."),
                new(
                    "new-help-answers",
                    "\uE897",
                    "Help answers in Send Feedback",
                    "When a help answer fits your message, you see it before you send. Matching runs on your PC."),
            ]),
        new(
            "enviousmeet",
            "EnviousMeet Meetings & Calls",
            [
                new(
                    "enviousmeet-dual-track",
                    "\uE716",
                    "Dual-track call recording without meeting bots",
                    "Capture your microphone and system call audio on separate tracks so transcripts stay clear. Recordings stay on your PC; a cloud summary sends the transcript, your notes, the names of the people on the call and what you entered in About you to the provider you choose."),
                new(
                    "enviousmeet-call-detection",
                    "\uE774",
                    "Automatic call detection across desktop apps and 22 browser sites",
                    "Detect active meetings automatically in desktop apps and 22 browser calling sites, with caller names carried in from Google Voice."),
                new(
                    "enviousmeet-live-words-mute",
                    "\uE8BD",
                    "Live Words and Follow call mute",
                    "Follow live words while a meeting is running, and let your microphone track follow the mute button in supported Zoom, Teams and Google Meet calls."),
                new(
                    "enviousmeet-engines-summaries",
                    "\uE945",
                    "Per-meeting speech engines and AI summaries",
                    "Choose the speech engine and language for each meeting, then write structured summaries with Ollama or your connected cloud AI account."),
            ]),
        new(
            "ranked-search",
            "Ranked Settings Search",
            [
                new(
                    "settings-search-ctrl-f",
                    "\uE721",
                    "Press Control+F anywhere to jump to any setting",
                    "Search every page, tab, and control from anywhere in the window using plain phrases or everyday names."),
                new(
                    "settings-search-rings-hints",
                    "\uE890",
                    "Highlight rings and calm reveal hints",
                    "Land right on the matching control with a clear accent ring and a calm hint showing which toggle or option reveals hidden controls."),
            ]),
        new(
            "chatgpt-and-polish",
            "Sign in with ChatGPT & AI Polish",
            [
                new(
                    "chatgpt-sign-in",
                    "\uE77B",
                    "Sign in with ChatGPT",
                    "Connect your ChatGPT account directly in AI Polish without managing API keys, or bring your own OpenAI, Anthropic, or Gemini key."),
                new(
                    "faster-polish-eg1",
                    "\uE945",
                    "Faster Polish and refreshed EG-1 cards",
                    "Turn on Faster Polish for quicker cloud rewrites and choose the right local EG-1 size from redesigned status and memory cards."),
                new(
                    "spoken-punctuation-setup",
                    "\uE8D2",
                    "Spoken Punctuation setup",
                    "Customize spoken punctuation start words per language and choose whether saying period inserts a symbol or the word itself."),
            ]),
        new(
            "transcribe-file-subtitles",
            "Transcribe a File & Subtitles",
            [
                new(
                    "single-drop-explorer",
                    "\uE8E5",
                    "Single drop area",
                    "Drop an audio or video file into one clean drop zone, or choose one."),
                new(
                    "cleaned-original-subtitles",
                    "\uE7F0",
                    "Cleaned vs. Original review and subtitle export",
                    "Run optional AI cleanup on file transcripts, switch between Cleaned and Original text, and export SRT or WebVTT subtitles."),
            ]),
        new(
            "audio-shortcuts-craft",
            "Audio, Shortcuts & Controls Craft",
            [
                new(
                    "audio-ducking-channels-bluetooth",
                    "\uE767",
                    "Media ducking, input channel selection, and Bluetooth guide",
                    "Lower or pause other audio during dictation, pick a specific channel on multi-channel interfaces, and view Bluetooth headset setup tips."),
                new(
                    "shortcuts-unpolished-translate-lock",
                    "\uE765",
                    "Unpolished, translate, and Hold + Space shortcuts",
                    "Use dedicated shortcuts to dictate without AI Polish or translate on the fly, or press Hold + Space in Push to Talk to lock hands-free mode."),
                new(
                    "learning-blocked-idle-updates",
                    "\uE736",
                    "Blocked words, look-alike learning, and updates you choose",
                    "Review blocked words, learn look-alike spellings from your edits, and install a new version when you choose."),
            ]),
    ];

    private static readonly WhatsNewShowcase CachedShowcase = new(
        CurrentVersionTitle,
        CurrentReleaseSummaryText,
        CachedSections);

    public static WhatsNewShowcase BuildShowcase() => CachedShowcase;

    public static WhatsNewSectionGroup[] GetHighlightSections() => CachedSections;
}
