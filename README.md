<p align="center">
  <img src="src/Production/EnviousWispr.App/Assets/Brand/EnviousWisprMark.svg" width="80" alt="EnviousWispr rainbow waveform" />
</p>

<h1 align="center">EnviousWispr for Windows</h1>

<p align="center">
  <strong>Talk naturally. Paste perfectly.</strong><br/>
  Fast, private, free voice-to-text for Windows. Hold a key, speak, and clean text lands where you type. Your voice never leaves your PC.<br/>
  Open source, no account, no subscription. On-device AI polish and bot-free meeting notes included.
</p>

<p align="center">
  <a href="https://enviouswispr.com/windows/"><img src="https://img.shields.io/badge/download-Windows%2011-7c3aed?style=flat-square" alt="Download for Windows 11" /></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4?style=flat-square" alt="Platform: Windows 11 x64" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3-7c3aed?style=flat-square" alt="License GPLv3" /></a>
  <a href="https://enviouswispr.com"><img src="https://img.shields.io/badge/web-enviouswispr.com-7c3aed?style=flat-square" alt="Website" /></a>
  <a href="https://x.com/EnviousLabs"><img src="https://img.shields.io/badge/follow-@EnviousLabs-black?style=flat-square&logo=x" alt="Follow on X" /></a>
</p>

<p align="center">
  <a href="#why-enviouswispr-for-windows">Overview</a> ·
  <a href="#how-dictation-works">How It Works</a> ·
  <a href="#features">Features</a> ·
  <a href="#download">Download</a> ·
  <a href="#build-and-validate">Build &amp; Validate</a> ·
  <a href="#security-privacy-support-and-license">Privacy &amp; License</a>
</p>

---

> **[Download EnviousWispr for Windows](https://enviouswispr.com/windows/)**: free, for Windows 11 on a 64-bit Intel or AMD PC. Also available for [macOS](https://github.com/saurabhav88/EnviousWispr) and [Android](https://github.com/Envious-Labs-LLC/EnviousWispr-Android).

## Why EnviousWispr for Windows

EnviousWispr brings fast, private voice-to-text natively to Windows 11 (.NET 10 / WinUI 3). Hold your push-to-talk key, speak naturally, release, and cleaned text lands straight in the window where you were working.

- **Your voice stays on your PC:** Microphone capture, speech recognition, deterministic cleanup, and local **EG-1** AI polish all run on your machine, offline once the models are downloaded.
- **No subscription or account wall:** The app is free and open source under GPLv3, with zero paywalls and no Envious Labs account required.
- **Built for real Windows workflows:** Puts text into the window that held focus when you started speaking, and leaves it on the clipboard when Windows blocks the paste.
- **Your choice of local or cloud AI:** Run our custom **EG-1** cleanup models locally on CPU or GPU, connect local **Ollama**, or opt into cloud polish with your own **OpenAI** (API key or **Sign in with ChatGPT**), **Anthropic**, **Gemini**, or **hosted Ollama** account.

## How dictation works

1. **Press and speak:** Trigger recording anywhere with global push-to-talk (or press Hold + Space to lock hands-free mode), backed by low-latency WASAPI audio capture.
2. **Transcribe on-device:** Choose the local speech model that fits your PC and languages:
   - **Parakeet Ultra** (recommended default, 638 MB, 25 languages): local transcription that does not need a graphics card.
   - **Cohere Large** (1.4 GB) and **Cohere Small** (368 MB, 14 languages): powered by our custom `transcribe.cpp` build for strong accuracy or compact CPU-friendly speed.
   - **Whisper** (548 MB, 99+ languages): broad multilingual coverage with automatic language detection and Vulkan GPU acceleration (AMD, Intel, NVIDIA).
3. **Clean up deterministically:** Applies your custom dictionary, spoken snippets, filler-word cleanup, spoken punctuation and emoji, inverse text normalization, and cursor-aware repair.
4. **Polish with EG-1 or your chosen provider:**
   - **EG-1** (on-device): Envious Labs' custom dictation-cleanup model family in three sizes (**EG-1**, **EG-1 Mini**, and **EG-1 Micro**), running locally via `llama.cpp` on your graphics card (AMD, Intel, or NVIDIA, through Vulkan) or on the processor.
   - **Ollama**: Run your own local Ollama models on your PC, or connect hosted Ollama models.
   - **Cloud polish (opt-in):** Use your own API key for OpenAI, Anthropic, or Gemini, **Sign in with ChatGPT** for OpenAI, or hosted Ollama, with optional **Faster Polish**. Choosing a cloud or hosted option sends text only to the provider or service you select; audio never leaves your PC.
5. **Deliver to your active app:** Inserts the finished text into the target window that had focus when recording began, preserving clipboard state and falling back cleanly when Windows blocks cross-process input.

## Features

- **EnviousMeet (Beta):** Dual-track call and microphone capture without bots joining your call, automatic call detection across desktop apps and 22 browser calling sites, **Follow call mute** for Zoom, Microsoft Teams, and Google Meet, Live Words, and structured local or cloud AI summaries.
- **Self-Learning Dictionary & Snippets:** Learn corrections and look-alike spellings from your edits, configure Hard Swap vs. Self-Learning rules, import/export custom vocabulary, and trigger spoken shortcuts.
- **Live Preview:** See preliminary text in the overlay while you speak. Live Preview supports Parakeet and multilingual Whisper, and stays separate from the final transcript.
- **Transcribe a File & Subtitles:** Drop or choose an audio or video file, switch between Cleaned and Original transcripts, and export SRT or WebVTT subtitles.
- **Searchable History & Re-transcription:** Browse past dictations and meetings with audio playback, edit history, export, and undoable re-transcription using a different speech model.
- **Ranked Settings Search (`Ctrl+F`):** Jump straight to any setting across pages and tabs using everyday terms.
- **Onboarding, Tray & Diagnostics:** Guided first-run setup with model recommendations, system tray controls, privacy-safe local diagnostics, accessibility support, and localization foundations.

## Download

Get the signed installer from [enviouswispr.com/windows](https://enviouswispr.com/windows/) or from [Releases](https://github.com/Envious-Labs-LLC/enviouswispr-windows/releases/latest).

- **What you need:** Windows 11 on a 64-bit Intel or AMD PC, a microphone, and an internet connection for setup. A graphics card is optional.
- **If Windows shows "Windows protected your PC":** press **More info**, check that the publisher is **Envious Labs LLC**, then press **Run anyway**.
- **Updates:** the app looks for a new version once a day and installs it only when you press **Install update**. It checks our signature first.
- **Your data:** settings, history and downloaded models stay on your PC across updates and after an uninstall. **Delete all EnviousWispr data**, in **App Settings** under **Backup**, removes them after you confirm.

Maintainers: the [public-release gate](docs/distribution/public-release.md) lists what every release must pass. The repository also keeps the earlier WPF/.NET 8 proof that this app replaced.

## Build and validate

Run the canonical Windows gate from the repository root:

```powershell
pwsh -NoProfile -File .\scripts\validate.ps1
```

It builds the preserved .NET 8 proof, the .NET 10 production application and UAT tools, verifies the bundled runtime worker, checks release-compliance artifacts, and runs both contract suites. On a machine with the gitignored pinned model packs, add `-IncludeLocalRuntime` for the real Parakeet, Whisper, and production WinUI public-fixture journey gates. The journey's physical microphone and global-key boundary still requires a separate human pass; see [its UAT contract](tools/app-journey-uat/README.md).

The production executable after a Release/x64 build is under:

```text
src/Production/EnviousWispr.App/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/
```

Never commit signing metadata, credentials, model weights, private machine paths, audio, transcripts, or user content.

## Repository layout

```text
src/EnviousWispr/          preserved WPF/.NET 8 proof
src/Production/            production WinUI app, modules, worker, and architecture tests
tools/                     native and model-dependent Windows UAT tools
scripts/                   canonical validation, packaging, compatibility, performance, and release gates
docs/                      privacy, license, and release-compliance documentation
spikes/                    early runtime spike scripts and clip metadata used by the ASR tests
models/                    local model packs (ignored by Git) and tracked model manifests
```

## Security, privacy, support, and license

- **Security:** Report vulnerabilities through [GitHub private vulnerability reporting](https://github.com/Envious-Labs-LLC/enviouswispr-windows/security/advisories/new), not a public issue. See [SECURITY.md](SECURITY.md) (baseline security policy; cloud polish sends text only to whichever provider the user explicitly selects).
- **Privacy:** Read [PRIVACY.md](PRIVACY.md) and the [privacy policy](https://enviouswispr.com/privacy-policy/#windowsapp): what stays on your PC, what a cloud provider receives when you choose one, and what usage counts and crash reports are sent and how to turn them off.
- **Support:** See [SUPPORT.md](SUPPORT.md) and the [help pages](https://enviouswispr.com/help/windows/).
- **App license (open source):** EnviousWispr source code is open source under the GNU General Public License v3 only; see [LICENSE](LICENSE). The EnviousWispr name and logo are trademarks of Envious Labs LLC and are not covered by the GPL. Production NuGet notices are generated in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), and separate model and native runtime evidence is tracked in the [artifact license inventory](docs/distribution/artifact-license-inventory.md).
- **EG-1 model license (not open source):** **EG-1, EG-1 Mini, and EG-1 Micro are not open source.** They are Envious Labs LLC's free on-device polish models downloaded separately under the [EG-1 Community Model License v1.0](https://models.enviouswispr.com/eg1/EG-1-MODEL-LICENSE.txt) (fine-tuned from Qwen3.5-4B, Qwen3.5-2B, and Qwen3.5-0.8B, which are Apache-2.0). You may use them inside EnviousWispr and for personal, research, or benchmarking use, but you may not redistribute, mirror, or bundle the weights into other products, or use them to train or distill competing commercial models.

Copyright (C) 2026 Envious Labs LLC.
