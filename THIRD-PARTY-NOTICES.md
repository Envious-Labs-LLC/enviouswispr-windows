# Third-party notices

This inventory is generated from the exact resolved NuGet graphs of the production WinUI app and
runtime worker. Run `scripts/generate-third-party-notices.ps1` after dependency changes and commit
the result. Canonical validation rejects missing license metadata or notice drift.

| Package | Version | License metadata | License-file SHA-256 |
| --- | --- | --- | --- |
| libphonenumber-csharp | 9.0.40 | expression: Apache-2.0 | not-applicable |
| Microsoft.Data.Sqlite | 10.0.5 | expression: MIT | not-applicable |
| Microsoft.Data.Sqlite.Core | 10.0.5 | expression: MIT | not-applicable |
| Microsoft.ML.OnnxRuntime | 1.29.0 | file: embedded package file LICENSE | C250D6278F0B47A6439FB7592B08B58A55EB9F535AA49A1DB63211C3F982B674 |
| Microsoft.ML.OnnxRuntime.Managed | 1.29.0 | file: embedded package file LICENSE.txt | C250D6278F0B47A6439FB7592B08B58A55EB9F535AA49A1DB63211C3F982B674 |
| Microsoft.Web.WebView2 | 1.0.3719.77 | file: embedded package file LICENSE.txt | 0AF8F1B807512AAE39C2AC1AA4D0CAE65CABECB6FD554B8439A5162A0D6ECA55 |
| Microsoft.Windows.AI.MachineLearning | 2.1.74 | file: embedded package file license.txt | 66395F8CB219087FAE2BD025010BD9076B736C14F03B48F20295471C0C376814 |
| Microsoft.Windows.SDK.BuildTools | 10.0.28000.2526 | url: https://aka.ms/WinSDKLicenseURL | not-applicable |
| Microsoft.Windows.SDK.BuildTools.MSIX | 1.7.251221100 | file: embedded package file sdk_license.txt | A7A5C7E7FF998558983D6ACA2702117C328AEB0C6404D298CB275F5623C6FD13 |
| Microsoft.WindowsAppSDK | 2.4.0 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.AI | 2.4.4 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.Base | 2.0.4 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.DWrite | 2.1.0 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.Foundation | 2.3.9 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.InteractiveExperiences | 2.1.6 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.ML | 2.1.74 | file: embedded package file license.txt | 656AAB74C15AA9F9964BCDCC993EB2755CBDB4822D5E0E3BC61D2E281897F758 |
| Microsoft.WindowsAppSDK.Runtime | 2.4.0 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.Search | 2.4.4 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.Widgets | 2.0.5 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| Microsoft.WindowsAppSDK.WinUI | 2.3.6 | file: embedded package file license.txt | 5B11E6347756E40FE0274BC08C97F89201B94F0D50181A09A00F1F4740840501 |
| NAudio.Core | 3.3.0 | expression: MIT | not-applicable |
| NAudio.Wasapi | 3.3.0 | expression: MIT | not-applicable |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.11 | expression: Apache-2.0 | not-applicable |
| SQLitePCLRaw.core | 2.1.11 | expression: Apache-2.0 | not-applicable |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.14 | expression: Apache-2.0 | not-applicable |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.11 | expression: Apache-2.0 | not-applicable |
| System.CodeDom | 10.0.11 | expression: MIT | not-applicable |
| System.Management | 10.0.11 | expression: MIT | not-applicable |
| System.Numerics.Tensors | 9.0.0 | expression: MIT | not-applicable |
| Velopack | 1.2.161 | expression: MIT | not-applicable |
| WeCantSpell.Hunspell | 7.0.1 | file: embedded package file license.txt | F25E0F8A8B9D551C3D5EAD234EFB2C89E2F24A0943C4E919173C89E7D4BE9A23 |

Model packs, EG-1, and EG-M are separately delivered artifacts, outside this NuGet inventory. No package
carries NVIDIA CUDA or cuDNN libraries, and the app does not download them. Earlier test builds offered
them on NVIDIA PCs under the NVIDIA CUDA Toolkit EULA (https://docs.nvidia.com/cuda/eula/) and the
NVIDIA cuDNN Software License Agreement
(https://docs.nvidia.com/deeplearning/cudnn/backend/latest/reference/eula.html). This version does not
use them and deletes the copies in its own data folder. This NuGet inventory approves no separately delivered
artifact. A public release remains blocked until every
shipped artifact has a reviewed license record. Source evidence and open decisions are tracked in
`docs/distribution/artifact-license-inventory.md`.

## Native libraries built outside NuGet

The Whisper and Cohere speech engines use transcribe.cpp by handy-computer, built from the fork
saurabhav88/transcribe.cpp, which adds a guard against repeated phrases, Whisper word times and
fixes for Whisper and Parakeet. The build is
pinned in `scripts/transcribe-runtime.json` and shipped under `runtimes/transcribe`. The license texts,
the Unicode copyright and permission notice included, ship beside it in `runtimes/transcribe/licenses`.
Its Whisper word timing follows openai-whisper and whisper.cpp, whose license texts ship in `licenses`
as `OpenAI-Whisper-MIT.txt` and `whisper.cpp-MIT.txt`.

| Component | License |
| --- | --- |
| transcribe.cpp | MIT, Copyright (c) 2026 The transcribe.cpp authors |
| ggml (inside transcribe.cpp) | MIT |
| Unicode helpers ported from llama.cpp (inside transcribe.cpp) | MIT |
| miniz (inside transcribe.cpp) | MIT |
| Silero VAD (inside transcribe.cpp) | MIT |
| Unicode data tables (inside transcribe.cpp) | Unicode License v3 |
| Word timing method from openai-whisper (inside transcribe.cpp) | MIT, Copyright (c) 2022 OpenAI |
| Token time estimate from whisper.cpp (inside transcribe.cpp) | MIT, Copyright (c) 2023-2026 The ggml authors |
| Cohere Transcribe 2 model weights (downloaded separately) | Apache-2.0 |

## Speaker model

A transcribed file is split by who is speaking with Nemotron-3-Diarization by NVIDIA Corporation, converted to
GGUF by handy-computer, under the OpenMDW License Agreement, version 1.1. It is pinned in
`scripts/speaker-model.json` and shipped unchanged under `speaker-model`, with its `LICENSE` and `NOTICE`
files beside it.

## S1-mini

S1-mini by Superwhisper is an optional AI polish model, downloaded only when a person asks for it and not part of
the package. It is licensed under the Apache License 2.0 with one additional term: any use or distribution must
keep identifying the model by its original name, "S1-mini" by "Superwhisper". It is derived from Qwen3-0.6B by
Alibaba Cloud (Apache License 2.0). The license and notice ship in `licenses`, as `S1-MINI-LICENSE.txt` and
`S1-MINI-NOTICE.txt`.

The file is version 1.0 (Hugging Face revision 34add00a of superwhisper/s1-mini-GGUF), served from
models.enviouslabs.co unchanged from the publisher's build, with that Hugging Face revision as the second
source. The Superwhisper name and marks belong to Superwhisper and are not covered by the Apache License
(section 6); the app uses the name only to say whose model this is.

## EG-M

EG-M is an optional local EnviousMeet meeting summarization model, downloaded only when a person asks for it
and not part of the package. It is distributed by Envious Labs LLC under the Apache License, Version 2.0,
whose full text and attribution ship in `licenses` as `EG-M-MODEL-LICENSE.txt` (and beside the downloaded
model files as `LICENSE.txt`).

- Base model weights: Gemma 4 12B It (`google/gemma-4-12b-it`), Copyright Google LLC, Apache-2.0
  (https://huggingface.co/google/gemma-4-12b-it)
- Quantized GGUF conversion: `gemma-4-12b-it-IQ4_XS.gguf` (IQ4_XS GGUF quantization by Unsloth), Apache-2.0
- LoRA summary adapter: `egm-12b-biz-dpo-v2-lora.gguf` (`egm-12b-biz-dpo-v2` by Envious Labs LLC), Apache-2.0

Modifications (Apache-2.0 section 4(b)): Envious Labs LLC modified the distribution by splitting the Unsloth
IQ4_XS GGUF base weights into 24 shards (`egm-base-00001..00024-of-00024.gguf`, with shard 2 transferred in
two parts) for CDN delivery and adding the `egm-12b-biz-dpo-v2-lora.gguf` LoRA adapter. Each file is verified
against its published SHA-256 before use.

## Speech check model

With Whisper, the app decides whether anyone is speaking with Silero VAD v6.0 (MIT, Copyright (c) 2020-present
Silero Team), shipped unchanged as `speech-check/silero_vad.onnx` with its license text beside it.

## Dictionary model

The app decides whether a corrected word is one to learn, and whether a learned word was meant, with a small
model in `small-models`. Envious Labs made it from multilingual-e5-small by Microsoft (MIT): fewer word pieces,
trained for these two questions, 8-bit weights, converted to ONNX. Its word frequency list is made from
wordfreq by Robyn Speer and from Wikipedia word counts (CC BY-SA 4.0), with rare words left out, counts joined
and rounded, and a hash stored in place of each word. The full credits and license texts ship in `licenses`,
as `dictionary-model-LICENSE.txt`.

## Name model

With "Use what's on screen", the app decides whether a name visible on screen was the name said with a small
model in `small-models`. Envious Labs made it from ELECTRA small by Google (Apache-2.0) and reads with the BERT
uncased word piece list by Google (Apache-2.0): trained for this question, 8-bit weights, converted to ONNX. The
full credits and license text ship in `licenses`, as `screen-name-model-LICENSE.txt`.

## Code name model

In code editors, terminals and coding agent apps, a second small model in `small-models` decides whether a code
name visible on screen was the name said. Envious Labs made it from DeBERTa v3 xsmall by Microsoft (MIT): trained
for this question, 32,000 of its word pieces kept, 8-bit weights, converted to ONNX. The full credits and license
text ship in `licenses`, as `code-name-model-LICENSE.txt`.

## Number words

The rules that write German and Dutch times use number word lists generated from Unicode CLDR 48.2
(common/rbnf/de.xml and nl.xml, Unicode License v3, Copyright (c) 2004-2026 Unicode, Inc.) and from the
German number lists of NVIDIA NeMo Text Processing 1.2.0 (Apache License 2.0), by way of the macOS app. The
lists are changed into a C# table. Both license texts ship in `licenses`, as `cldr-LICENSE.txt` and
`nemo-text-processing-LICENSE.txt`.

## Recorded audio

The app carries 11 seconds of John F. Kennedy's inaugural address (20 January 1961) to check that a
graphics card hears it correctly. It is a work of the United States government, in the public domain.
