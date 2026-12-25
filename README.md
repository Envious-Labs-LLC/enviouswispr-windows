<p align="center">
  <img src="src/Production/EnviousWispr.App/Assets/Brand/EnviousWisprMark.svg" width="80" alt="EnviousWispr rainbow waveform" />
</p>

<h1 align="center">EnviousWispr for Windows</h1>

<p align="center">
  <strong>Talk naturally. Paste perfectly.</strong><br/>
  A free, open-source Windows 11 app for offline voice-to-text, on-device AI polish, and bot-free meeting notes.<br/>
  No subscription, no account required, and your voice stays on your PC.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/status-pre--release%20(in%20development)-f59e0b?style=flat-square" alt="Status: Pre-release" />
  <img src="https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4?style=flat-square" alt="Platform: Windows 11 x64" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3-7c3aed?style=flat-square" alt="License GPLv3" /></a>
  <a href="https://enviouswispr.com"><img src="https://img.shields.io/badge/web-enviouswispr.com-7c3aed?style=flat-square" alt="Website" /></a>
  <a href="https://x.com/EnviousLabs"><img src="https://img.shields.io/badge/follow-@EnviousLabs-black?style=flat-square&logo=x" alt="Follow on X" /></a>
</p>

<p align="center">
  <a href="#why-enviouswispr-for-windows">Overview</a> ·
  <a href="#how-dictation-works">How It Works</a> ·
  <a href="#features">Features</a> ·
  <a href="#pre-release-status">Pre-release Status</a> ·
  <a href="#build-and-validate">Build &amp; Validate</a> ·
  <a href="#security-privacy-support-and-license">Privacy &amp; License</a>
</p>

---

> **Pre-release notice:** EnviousWispr for Windows is currently in active development. There is no public Microsoft Store listing or public direct-download release available yet. Looking for a shipping version today? EnviousWispr is already live for [macOS](https://github.com/saurabhav88/EnviousWispr) and [Android](https://github.com/Envious-Labs-LLC/EnviousWispr-Android) ([enviouswispr.com](https://enviouswispr.com)).

## Why EnviousWispr for Windows

EnviousWispr brings fast, private voice-to-text natively to Windows 11 (.NET 10 / WinUI 3). Hold your push-to-talk key, speak naturally, release, and cleaned text lands straight in the window where you were working.

- **Your voice stays on your PC:** Microphone capture, speech recognition, deterministic cleanup, and local **EG-1** AI polish all run offline on your machine.
- **No subscription or account wall:** The app is free and open source under GPLv3, with zero paywalls and no Envious Labs account required.
- **Built for real Windows workflows:** Delivers text reliably into the window that held focus when you started speaking, with instant clipboard fallback when Windows restricts access.
- **Your choice of local or cloud AI:** Run our custom **EG-1** cleanup models locally on CPU or GPU, connect local **Ollama**, or opt into cloud polish with your own **OpenAI** (API key or **Sign in with ChatGPT**), **Anthropic**, **Gemini**, **OpenRouter**, **Groq**, or **hosted Ollama** account.

## How dictation works

1. **Press and speak:** Trigger recording anywhere with global push-to-talk (or press Hold + Space to lock hands-free mode), backed by low-latency WASAPI audio capture.
2. **Transcribe on-device:** Choose the local speech model that fits your PC and languages:
   - **Parakeet Ultra** (recommended default, 638 MB, 25 languages): fast, accurate local transcription that runs smoothly on most PCs without needing a graphics card.
   - **Cohere Large** (1.4 GB) and **Cohere Small** (368 MB, 14 languages): powered by our custom `transcribe.cpp` build for strong accuracy or compact CPU-friendly speed.
   - **Whisper** (548 MB, 99+ languages): broad multilingual coverage with automatic language detection and Vulkan GPU acceleration (AMD, Intel, NVIDIA) or optional CUDA.
3. **Clean up deterministically:** Applies your custom dictionary, spoken snippets, filler-word cleanup, spoken punctuation and emoji, inverse text normalization, and cursor-aware repair.
4. **Polish with EG-1 or your chosen provider:**
   - **EG-1** (on-device): Envious Labs' custom dictation-cleanup model family in three sizes (**EG-1**, **EG-1 Mini**, and **EG-1 Micro**), running locally via `llama.cpp` on CPU or optional on-demand NVIDIA CUDA.
   - **Ollama**: Run your own local Ollama models on your PC, or connect hosted Ollama models.
   - **Cloud polish (opt-in):** Use your own API key for OpenAI, Anthropic, Gemini, OpenRouter, or Groq, **Sign in with ChatGPT** for OpenAI, or hosted Ollama, with optional **Faster Polish**. Choosing a cloud or hosted option sends text only to the provider or service you select; audio never leaves your PC.
5. **Deliver to your active app:** Inserts the finished text into the target window that had focus when recording began, preserving clipboard state and falling back cleanly when Windows blocks cross-process input.

## Features

- **EnviousMeet (in development):** Dual-track call and microphone capture without bots joining your call, automatic call detection across desktop apps and 22 browser calling sites, **Follow call mute** for Zoom, Microsoft Teams, and Google Meet, Live Words, and structured local or cloud AI summaries.
- **Self-Learning Dictionary & Snippets:** Learn corrections and look-alike spellings from your edits, configure Hard Swap vs. Self-Learning rules, import/export custom vocabulary, and trigger spoken shortcuts.
- **Live Preview:** See preliminary text in the overlay while you speak. Live Preview supports Parakeet and multilingual Whisper, and stays separate from the final transcript.
- **Transcribe a File & Subtitles:** Drop an audio or video file (or launch from File Explorer), switch between Cleaned and Original transcripts, and export SRT or WebVTT subtitles.
- **Searchable History & Re-transcription:** Browse past dictations and meetings with audio playback, edit history, export, and undoable re-transcription using a different speech model.
- **Ranked Settings Search (`Ctrl+F`):** Jump straight to any setting across pages and tabs using everyday terms.
- **Onboarding, Tray & Diagnostics:** Guided first-run setup with model recommendations, system tray controls, privacy-safe local diagnostics, accessibility support, and localization foundations.

## Pre-release status

EnviousWispr for Windows is **pre-release** and is not publicly distributed yet. This repository contains the .NET 10 / WinUI 3 production application alongside a preserved founder-tested WPF/.NET 8 proof that it is replacing capability by capability. No Windows app build has been approved for public distribution yet.

Two public distribution routes are planned once release gates pass:

- **Microsoft Store:** A Store-signed MSIX package with Store-managed idle updates.
- **Direct download:** A signed per-user installer (`Setup.exe`) that preserves settings, history, and downloaded models across updates. Today it exists only as an unsigned test build for engineering validation.

See the [public-release gate](docs/distribution/public-release.md) for the full Store and direct-download admission checklists, capability justifications, and sign-off requirements.

## Current measured evidence

On 2026-08-26, one AC-powered Windows 11 25H2 NVIDIA desktop produced these production-path results:

| Measurement | Observed result |
| --- | ---: |
| WinUI shell warm startup p95 | 609 ms |
| App plus Parakeet worker warm startup p95 | 2,313 ms |
| Combined ready working set | 973-975 MB |
| Parakeet CPU, 10 / 20 / 91.5 second public fixtures | 390 / 696 / 3,786 ms |
| Production WinUI public-fixture journey | 3/3 passed; 8,827-12,206 ms |
| Reliability lifecycle | 1,000 cycles, handle delta 9 |
| Portable contract suites | 34 proof + 377 production tests |

Those single-machine numbers do not establish public hardware requirements. Whisper CPU latency, bounded German fixture quality, CUDA runtime delivery, battery and thermal behavior, lower-spec laptops, signed lifecycle testing, and multi-machine private-beta daily use remain open release evidence.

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
- **Privacy:** Read the baseline engineering privacy notice in [PRIVACY.md](PRIVACY.md) (covers local processing, diagnostics, and initial OpenAI, Anthropic, and Gemini BYOK; newer cloud options such as ChatGPT sign-in, OpenRouter, Groq, and hosted Ollama follow the same opt-in, text-only rule and are pending formal pre-release privacy notice updates).
- **Support:** Use the bounded private-beta reporting rules in [SUPPORT.md](SUPPORT.md).
- **App license (open source):** EnviousWispr source code is open source under the GNU General Public License v3 only; see [LICENSE](LICENSE). Production NuGet notices are generated in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), and separate model and native runtime evidence is tracked in the [artifact license inventory](docs/distribution/artifact-license-inventory.md).
- **EG-1 model license (not open source):** **EG-1, EG-1 Mini, and EG-1 Micro are not open source.** They are Envious Labs LLC's free on-device polish models downloaded separately under the [EG-1 Community Model License v1.0](https://models.enviouswispr.com/eg1/EG-1-MODEL-LICENSE.txt) (fine-tuned from Qwen3.5-4B, Qwen3.5-2B, and Qwen3.5-0.8B, which are Apache-2.0). You may use them inside EnviousWispr and for personal, research, or benchmarking use, but you may not redistribute, mirror, or bundle the weights into other products, or use them to train or distill competing commercial models.

Copyright (C) 2026 Envious Labs LLC.
