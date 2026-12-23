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
    string PlatformChipText,
    string ReleaseSummaryText,
    IReadOnlyList<WhatsNewSectionGroup> Sections);

/// <summary>Pure presentation catalog for the refreshed 2026 Windows What's New parity showcase.</summary>
public static class WhatsNewPresentation
{
    public const string CurrentVersionTitle = "Version 0.19.0";
    public const string CurrentPlatformChipText = "Windows 11 Fluent";
    public const string CurrentReleaseSummaryText =
        "What's new in 2026 for Windows 11: EnviousMeet call recording and summaries, instant Control+F settings search, ChatGPT sign-in, Faster Polish, single-drop file transcription with subtitles, and refined audio, shortcut, and update controls.";

    private static readonly WhatsNewSectionGroup[] CachedSections =
    [
        new(
            "enviousmeet",
            "EnviousMeet Meetings & Calls",
            [
                new(
                    "enviousmeet-dual-track",
                    "\uE716",
                    "Dual-track call recording without meeting bots",
                    "Capture your microphone and system call audio on separate tracks so transcripts stay clear and everything stays on your PC."),
                new(
                    "enviousmeet-call-detection",
                    "\uE774",
                    "Automatic call detection across desktop apps and 22 browser sites",
                    "Detect active meetings automatically in desktop apps and 22 browser calling sites, with caller names carried in from Google Voice."),
                new(
                    "enviousmeet-live-words-mute",
                    "\uE8BD",
                    "Live Words and Follow call mute",
                    "Follow live words while a meeting is running and pause your microphone track automatically when you mute in Zoom, Microsoft Teams, or Google Meet."),
                new(
                    "enviousmeet-engines-summaries",
                    "\uE945",
                    "Per-meeting speech engines and AI summaries",
                    "Choose the speech engine and language for each meeting, then write structured summaries with EG-1, Ollama, or your connected cloud AI account."),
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
                    "Connect your ChatGPT account directly in AI Polish without managing API keys, or bring your own OpenAI, Anthropic, Gemini, OpenRouter, or Groq key."),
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
                    "Single drop area and File Explorer launch",
                    "Drop an audio or video file into one clean drop zone or open supported media directly in EnviousWispr from File Explorer."),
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
                    "Blocked words, look-alike learning, and idle Store auto-updates",
                    "Review blocked words, learn look-alike spellings from your edits, and, in the Microsoft Store version, let updates install quietly while you are idle."),
            ]),
    ];

    private static readonly WhatsNewShowcase CachedShowcase = new(
        CurrentVersionTitle,
        CurrentPlatformChipText,
        CurrentReleaseSummaryText,
        CachedSections);

    public static WhatsNewShowcase BuildShowcase() => CachedShowcase;

    public static WhatsNewSectionGroup[] GetHighlightSections() => CachedSections;
}
