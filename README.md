<p align="center">
  <img src="src/Production/EnviousWispr.App/Assets/Brand/EnviousWisprMark.svg" width="104" alt="EnviousWispr icon" />
</p>

<h1 align="center">EnviousWispr for Windows</h1>

<p align="center">
  <strong>Talk naturally. Capture perfectly.</strong><br/>
  A free, open-source Windows app for on-device AI dictation and bot-free meeting notes.<br/>
  Built for Windows 11. No account, no subscription, and your voice never leaves your PC.
</p>

<p align="center">
  <a href="https://github.com/Envious-Labs-LLC/enviouswispr-windows/releases/latest"><img src="https://img.shields.io/github/v/release/Envious-Labs-LLC/enviouswispr-windows?style=flat-square&label=latest&color=7c3aed" alt="Latest Release" /></a>
  <a href="https://enviouswispr.com/windows/download?source=github_readme&utm_source=github&utm_medium=referral&utm_campaign=enviouswispr-evergreen-readme"><img src="https://img.shields.io/badge/download-Windows%2011-0078D4?style=flat-square" alt="Download for Windows 11" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3-7c3aed?style=flat-square" alt="License GPLv3" /></a>
  <a href="https://enviouswispr.com/windows/"><img src="https://img.shields.io/badge/web-enviouswispr.com-7c3aed?style=flat-square" alt="Website" /></a>
  <a href="https://x.com/EnviousLabs"><img src="https://img.shields.io/badge/follow-@EnviousLabs-black?style=flat-square&logo=x" alt="Follow on X" /></a>
</p>

<p align="center">
  <a href="#quick-start">Install</a> ·
  <a href="#proof--benchmarks">Proof</a> ·
  <a href="#enviousmeet">EnviousMeet</a> ·
  <a href="#how-it-works">How It Works</a> ·
  <a href="#features">Features</a> ·
  <a href="#next-for-windows">Next</a> ·
  <a href="#building-from-source">Build</a> ·
  <a href="#privacy">Privacy</a> ·
  <a href="#license">License</a>
</p>

---

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/readme/history-dark.png" />
    <img src="docs/readme/history-light.png" width="860" alt="EnviousWispr on Windows 11. The History page shows finished dictations grouped by day, with search on top." />
  </picture>
</p>

*Try the [interactive demos on the Windows page](https://enviouswispr.com/windows/).*

## Quick Start

**Requirements:** Windows 11 on a 64-bit Intel or AMD PC, a microphone, and an internet connection for setup. You do not need a graphics card.

1. **Download** [EnviousWispr-Setup.exe](https://enviouswispr.com/windows/download?source=github_readme&utm_source=github&utm_medium=referral&utm_campaign=enviouswispr-evergreen-readme) (about 440 MB, signed by Envious Labs LLC) and open it. EnviousWispr installs and opens by itself.
2. **Follow the setup.** It suggests the speech and AI polish models that fit your PC. Pick the ones you want, and try a practice sentence. AI polish is optional.
3. **Dictate.** Click where you want your text, hold **Ctrl + Win**, speak, and let go.

If Windows shows "Windows protected your PC", press **More info**, check that the publisher is **Envious Labs LLC**, then press **Run anyway**.

- **Updates:** EnviousWispr looks for a new version when it starts and about once an hour. A new install from our website updates itself while nobody is using the PC and its window is closed. If you already had the app, it waits until you press **Install update**. To change this, use **Install updates automatically** in **App Settings**, under **Updates & Licenses**. Your settings, History and models stay.
- **Languages:** the app is in English, German, French and Spanish, and follows your Windows language.
- **Also on Mac:** [EnviousWispr for macOS](https://github.com/saurabhav88/EnviousWispr) (macOS 14+, Apple Silicon).
- **Also on Android:** [EnviousWispr for Android](https://github.com/Envious-Labs-LLC/EnviousWispr-Android) works with the keyboard you already use.

## Proof & Benchmarks

- **Public dictation-cleanup benchmark ([interactive results](https://enviouswispr.com/benchmarks/) | [open-grader repo](https://github.com/saurabhav88/dictation-cleanup-benchmark)):** On 1,462 English dictations, our EG-1 models lead the board: **EG-1 (96.8%)** and **EG-1 Mini (95.6%)** beat FluidVoice (92.7% / 91.2%), Superwhisper (86.8%), OpenWhispr (85.0%), VoiceInk (81.3%), Hex (78.6%) and Spokenly (76.9%). **EG-1 Micro** scored **92.4%**. The scores were measured on the Mac versions of these models.
- **Independent 7-app review of the Mac app ([Mostly Mac on YouTube](https://www.youtube.com/watch?v=tkV_A_6HFRQ&t=385s)):** EnviousWispr ranked **joint #1 overall at 8.5/10**, ahead of paid WisprFlow (7.5/10).
- **Press for the Mac app:** *"The best dictation app, period"* in [SlashGear's roundup of 14 free Mac apps](https://www.slashgear.com/2307518/free-apps-add-helpful-features-to-mac/).

## Two Tools, One App

| | **Dictation** | **EnviousMeet** (Beta) |
|---|---|---|
| **What it does** | Hold a key and speak; clean text lands in the app you are using | Records a call or a meeting in the room, makes the transcript, and gives you a place for notes and an AI summary |
| **Where it runs** | Speech and EG-1 polish on your PC, or polish with your own cloud AI account | Recording and transcript on your PC; summary with Ollama or your own cloud AI account |
| **Why people switch** | Works offline with local models, no subscription | No bot joins your call, and the audio stays on your PC |

## EnviousMeet

Private meeting notes on your PC, with no bot in the participant list:

- **Your mic and the call on separate tracks:** the transcript keeps your words apart from the call.
- **Who said what:** EnviousMeet tells the people on a call apart, on your PC. Type their names, or let a Microsoft Teams call in Chrome or Edge fill them in.
- **Notices your calls:** in Zoom, Microsoft Teams, Slack, Webex, Discord and supported browser calls. Choose **Ask before recording** or **Start automatically**. It always asks first on 22 calling sites, such as Google Voice and HubSpot, and when only your microphone is in use. Add your own call apps under **Call Apps**.
- **Leave my voice out when I'm muted:** in supported Zoom, Microsoft Teams and Google Meet calls, EnviousMeet silences your mic track when it can confirm that you are muted. Teams and Meet need to be in English. A moment around a mute change may be kept or left out. When EnviousMeet cannot confirm that you are muted, it keeps recording your mic.
- **Live Words:** read along while the meeting runs, with a Live Preview model on your PC. Live Words pauses while you dictate.
- **Summaries that write themselves:** choose **Ollama**, **OpenAI**, **Claude** or **Gemini** under **Summaries**, and from then on EnviousMeet writes the summary and names the meeting when it ends. Tick off the action items. You can turn this off and press **Write summary** when you want one.
- **Send the note on:** to Obsidian, Notion or OneNote.
- **Take it with you:** save a meeting as WAV, SRT, VTT or Markdown.

Recording laws vary; get participant consent where required.

## How it works

```
Hold Ctrl + Win --> Record --> Transcribe --> Clean up --> AI Polish --> Paste
```

1. **Trigger anywhere:** hold to talk, or press **Space** while you hold the keys to keep recording with your hands free.
2. **Transcribe on your PC:** with Parakeet Ultra, Cohere Large, Cohere Small or Whisper.
3. **Clean up locally:** applies your Dictionary and Snippets, removes filler words, and formats numbers, dates, spoken emoji and punctuation using your cleanup settings, even when AI polish is off.
4. **Polish with AI:** fixes grammar and punctuation, resolves self-corrections, and formats lists.
5. **Paste:** your text goes into the window where you started. When Windows blocks the paste, your text is copied, ready for **Ctrl + V**.

### Speech models (100% on your PC)

| Model | Best for | Languages | Download |
|---|---|---|---|
| **Parakeet Ultra** (recommended) | Dictation without a graphics card | 25 European languages | 638 MB |
| **Cohere Large** | The larger of the two Cohere models | 14 languages | 1.4 GB |
| **Cohere Small** | The smallest download | 14 languages | 368 MB |
| **Whisper** | The most languages, with automatic detection | 99+ languages | 548 MB |

Cohere and Whisper can use a supported AMD, Intel or NVIDIA graphics card through Vulkan.

### AI polish

| Polish | What it is | Where it runs | Download |
|---|---|---|---|
| **EG-1** (recommended) | Our own dictation-cleanup models: EG-1, Mini and Micro | On your PC, on the graphics card or the processor | 517 MB to 3.0 GB |
| **S1-mini** | A small polish model by Superwhisper | On your PC | 484 MB |
| **Ollama** | A model you downloaded, or a hosted Ollama model | On your PC, or on Ollama's servers | varies |
| **OpenAI / Anthropic / Gemini** | Your own API key, or **Sign in with ChatGPT** with a Plus or Pro plan | Cloud (text only, never audio) | none |

## Features

- **Live Preview:** see your words in the recording pill while you speak, with Parakeet or Whisper.
- **Dictionary that learns:** fix a word right after a dictation and EnviousWispr can learn it. Turn on Vocabulary Packs, or import your own list.
- **Names from your screen:** in English dictation, EnviousWispr can spell people, companies and code names the way supported windows show them. Turn on **Use what’s on screen**, AI polish and automatic paste.
- **Names from your contacts:** import a vCard or CSV file, and EnviousWispr spells your contacts' names correctly.
- **Snippets:** say your keyword and a short phrase, and the full text appears.
- **Record and translate:** speak in one language and get finished text in another, with your own cloud AI account.
- **Transcribe a File:** drop in an audio or video file, and see who said what. Save the text, or export SRT or WebVTT subtitles.
- **Searchable History:** find, play back and export past dictations and meetings. Try another speech model on a dictation while its recording is still there, or on a file while you still have the original.
- **Paste Last Dictation:** press **Alt + Shift + Z** to paste your last dictation again.
- **Mouse side button:** choose **Mouse Back** or **Mouse Forward** in **Keybinds**, hold it and speak.
- **Fast Bluetooth Mode:** keep your Bluetooth headset ready for up to two minutes after a dictation. Turn it on in **Dictation Settings**, under **Microphone**.
- **Settings search:** press **Ctrl + F** and describe what you want to change.
- **Remote desktops:** in supported remote desktop and virtual machine apps, your text is copied, ready to paste with **Ctrl + V**. Automatic paste is there as an experiment in **Dictation Settings**, under **Clipboard**.

## Next for Windows

- [Speaker names from Google Meet and the Zoom app](https://github.com/Envious-Labs-LLC/enviouswispr-windows/issues/837). Follow the issue to hear when it ships.

Something missing? Use **Send Feedback** in the app or [open an issue](https://github.com/Envious-Labs-LLC/enviouswispr-windows/issues/new/choose). See [Releases](https://github.com/Envious-Labs-LLC/enviouswispr-windows/releases) for what's new.

## Building from Source

```powershell
git clone https://github.com/Envious-Labs-LLC/enviouswispr-windows.git
cd enviouswispr-windows
pwsh -NoProfile -File .\scripts\validate.ps1
```

You need Windows, PowerShell 7, and the .NET 8 and .NET 10 SDKs. The script builds the WinUI 3 app, its tools and the earlier .NET 8 proof, and runs the tests. After a Release/x64 build, the app is in `src/Production/EnviousWispr.App/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/`. With the pinned model packs on your machine, add `-IncludeLocalRuntime` to test real speech models too; see [the UAT contract](tools/app-journey-uat/README.md).

<details>
<summary>Repository layout</summary>

```text
src/Production/            the WinUI app, its modules, the speech worker, and the architecture tests
src/EnviousWispr/          the earlier WPF/.NET 8 proof that this app replaced
tools/                     Windows test tools, some of which need local models
scripts/                   validation, packaging, compatibility, performance and release gates
docs/                      privacy, license and release documents
spikes/                    early speech experiments and clip metadata used by the tests
models/                    local model packs (ignored by Git) and tracked model manifests
```

Maintainers: the [public-release gate](docs/distribution/public-release.md) lists what every release must pass.

</details>

**Contributing:** PRs are welcome under GPLv3. Open an issue first for larger changes. Never commit credentials, signing metadata, model weights, audio, transcripts or private paths.

## Privacy

EnviousWispr is built on one rule: **your voice is yours.**

- **Audio stays on your PC:** dictation and meeting audio are processed there and never uploaded.
- **Polish on your PC:** **EG-1** and **local Ollama** models polish your text without sending it anywhere.
- **Cloud AI is your choice:** when you pick OpenAI, Anthropic, Gemini or hosted Ollama for polish, it receives the text, our cleanup instructions, your model choice and your language or translation setting. For a dictation, it can also receive the name of the app you dictate into. When it writes a meeting summary, by itself after a meeting or when you ask, it receives the transcript with times and speaker labels, your notes, caller names and what you entered under **About you**.
- **Usage counts and crash reports:** both are on by default and never contain what you said or typed. Usage counts carry a random ID, the app and Windows versions, a broad hardware class, your model choices, some settings, timings and errors. Turn off either one in **App Settings** under **Privacy**; crash reports stop after a restart.
- **Your data:** it stays on your PC after an uninstall. To remove it, choose **Delete all EnviousWispr data** in **App Settings**, under **Backup**, before you uninstall. Files you exported and models kept by Ollama stay.

Details: the [privacy policy](https://enviouswispr.com/privacy-policy/#windowsapp). Security reports: [SECURITY.md](SECURITY.md). Help: [help pages](https://enviouswispr.com/help/windows/) and [SUPPORT.md](SUPPORT.md).

## License

EnviousWispr is open source under the [GNU General Public License v3](LICENSE) only. Copyright (C) 2026 Envious Labs LLC. Notices for the packages we use are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), and the records for models and native parts are in the [license inventory](docs/distribution/artifact-license-inventory.md).

**The EG-1 models are not open source.** EG-1, EG-1 Mini and EG-1 Micro are our own free models. They download separately under the [EG-1 Community Model License v1.0](https://models.enviouswispr.com/eg1/EG-1-MODEL-LICENSE.txt) and are fine-tuned from Qwen3.5-4B, Qwen3.5-2B and Qwen3.5-0.8B (Apache-2.0). Use them inside EnviousWispr and for personal, research or benchmarking work. You need our written permission to share any part of a model, converted copies included, or to use it in or from a commercial product or service. The same goes for using a model, or its output at scale, to train, fine-tune or distill another model intended for commercial distribution. Keep the license and attribution intact.

The EnviousWispr name and logo are trademarks of Envious Labs LLC and are not covered by the GPL.

---

<p align="center">
  Built by <a href="https://enviouslabs.co">Envious Labs</a> ·
  <a href="https://enviouswispr.com/windows/">Windows</a> ·
  <a href="https://github.com/saurabhav88/EnviousWispr">Mac</a> ·
  <a href="https://enviouswispr.com/android/">Android</a> ·
  <a href="https://enviouswispr.com/help/windows/">Help</a> ·
  <a href="https://x.com/EnviousLabs">@EnviousLabs</a> ·
  <a href="mailto:hello@enviouswispr.com">hello@enviouswispr.com</a>
</p>
