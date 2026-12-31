# Model and native-runtime license inventory

This records the upstream license evidence and founder release dispositions for the model, native-runtime, and
public-test artifacts outside the production NuGet graph. The machine-readable source is
`artifact-license-inventory.json`.

| Artifact | Upstream evidence | Current decision |
| --- | --- | --- |
| Parakeet final model | NVIDIA identifies Parakeet TDT 0.6B v3 as CC-BY-4.0; Parakeet Ultra (post-trained by moondream) ONNX int8 export pinned to `Olicorne/parakeet-tdt-0.6b-v3-ultra-onnx` commit `3b80a92332b5d34c364a35a880ef049c7fede9f2` (`models/manifests/parakeet-ultra.json`) | Approved by Saurabh Vaish (2026-12-01), aligned with macOS and Android attribution practice. The [pinned export card](https://huggingface.co/Olicorne/parakeet-tdt-0.6b-v3-ultra-onnx/blob/3b80a92332b5d34c364a35a880ef049c7fede9f2/README.md) identifies both parents and the manifest preserves the CC-BY-4.0 notice. |
| Whisper final and preview models | OpenAI's repository licenses Whisper code and model weights under MIT; GGML conversions pinned to `ggerganov/whisper.cpp` commit `5359861c739e955e79d9a303bcbc70fb988958b1` (`models/manifests/whisper-large-v3-turbo.json` and `models/manifests/whisper-small.json`) | Approved by Saurabh Vaish (2026-12-01). Both downloads ship only quantized weights, and the package includes the [OpenAI notice](https://github.com/openai/whisper/blob/6e3be77e1a105e59086e3e21ff5f609fd6fa89a5/LICENSE) and [conversion project's notice](https://github.com/ggml-org/whisper.cpp/blob/c7dc37f97c9a09c5544143a99446d5c8dd73d5469/LICENSE) under `licenses/`. |
| EG-1 | All three pack manifests identify the [EG-1 Community Model License v1.0](https://models.enviouswispr.com/eg1/EG-1-MODEL-LICENSE.txt). The Windows Full, Mini and Micro releases derive from Qwen3.5-4B, 2B and 0.8B respectively, while earlier macOS EG-1 releases derived from Qwen3-4B-Instruct-2507. | Approved by Saurabh Vaish (2026-12-01). The hosted `EG-1-MODEL-LICENSE.txt` on `models.enviouswispr.com` and `models.enviouslabs.co` was updated on 2026-12-01 to credit both Qwen3-4B-Instruct-2507 (earlier macOS) and Qwen3.5-4B/2B/0.8B (current macOS, Windows, Android) while preserving EG-1 Community Model License v1.0 terms. |
| S1-mini by Superwhisper | [Apache-2.0 with a naming term](https://huggingface.co/superwhisper/s1-mini-GGUF/blob/34add00a48a2e5d24e5a4ee5405a99620a3a240c/LICENSE): the model keeps being called "S1-mini" by "Superwhisper"; derived from Qwen3-0.6B (Apache-2.0); GGUF pinned by revision, size and SHA-256 in `models/manifests/s1-mini.json`; downloaded on request, not packaged; license and notice under `licenses/` | Waiting for approval by Saurabh Vaish. |
| Windows llama.cpp server | Upstream project is MIT; local Windows x64 runtime pinned to `ggml-org/llama.cpp` build `b10615` commit `f280b2698` (Clang 20.1.8, `llama-server.exe` SHA-256 `ba3d12e43cc2867d977dfa0501a8487561a6490833da05a98318900c7584ea1f`, `llama-server-impl.dll` SHA-256 `2e20b3f59c6a9ef091421e05ee3faa3a5f7823013fc5d89f8fc4033521f126e3`), with `LICENSE-llama.cpp` (MIT) and `LICENSE-LLVM-OpenMP` (Apache-2.0 WITH LLVM-exception for `libomp.dll`) | Approved by Saurabh Vaish (2026-12-01). The MSIX server and all 23 bundled runtime DLLs match the [upstream release archive](https://github.com/ggml-org/llama.cpp/releases/tag/b10615) (SHA-256 `3289f3f3ac986a1ccd431628fdd068ecb960fe8b34f65d55f72490979ee807ce`), with bundled MIT and LLVM notices verified. |
| transcribe.cpp Windows library (Whisper and Cohere models) | MIT; our fork's `ew-547-win-v0.6.0.1` release asset pinned by size and SHA-256 in `scripts/transcribe-runtime.json`, with the MIT notices of ggml, miniz and Silero VAD shipped beside it under `runtimes/transcribe/licenses/`, and those of openai-whisper and whisper.cpp (its Whisper word timing) under `licenses/` | Approved by Saurabh Vaish (2026-12-31). |
| Cohere Transcribe 2.0 and 2.0 nano models | Apache-2.0; GGUF conversions by handy-computer pinned by revision, size and SHA-256 in `models/manifests/cohere-transcribe-*.json`; downloaded on request, not packaged | Approved by Saurabh Vaish (2026-12-31). |
| Speaker model (Nemotron 3 Diarization Q8_0) | OpenMDW-1.1; NVIDIA's model converted to GGUF by handy-computer at revision `dfb4385f5adcd8a108821404b787dbf3835b4590`, 108,664,384 bytes, SHA-256 `8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028`, pinned in `scripts/speaker-model.json`; shipped under `speaker-model/` with the repository's `LICENSE` and `NOTICE` | Approved by Saurabh Vaish (2026-12-31). |
| Speech check model (Silero VAD v6.0) | MIT, Copyright (c) 2020-present Silero Team; `silero_vad.onnx` as published at tag `v6.0` of `snakers4/silero-vad`, 2,327,524 bytes, SHA-256 `597d30b3ec076608d059477bb14cfeffdf951bf5cae370d38f65d33bbfe82004`, shipped under `speech-check/` with its license text | Approved by Saurabh Vaish (2026-12-31). |
| Dictionary model (dj-1) | MIT for `multilingual-e5-small` by Microsoft, which Envious Labs changed; CC BY-SA 4.0 for the word frequency list made from `wordfreq` and Wikipedia counts; three files kept in the repository, pinned by size and SHA-256 in `DictionaryModelPin`, shipped under `small-models/` with `licenses/dictionary-model-LICENSE.txt` | Approved by Saurabh Vaish (2026-12-31). |
| CUDA runtime subset | NVIDIA's CUDA EULA limits redistribution to identified distributable portions | Approved by Saurabh Vaish (2026-12-01) for on-demand mirror delivery outside the Store package. Four Attachment A files (cuBLAS, cuBLASLt, CUDA runtime, cuFFT from nvidia-cublas 13.6.0.2, nvidia-cuda-runtime 13.3.29, nvidia-cufft 12.3.0.29) are pinned by size and SHA-256, with NVIDIA notices, in the `cuda-runtime` manifest of the test builds that offered them. Current builds do not offer the download. |
| cuDNN runtime subset | NVIDIA's cuDNN agreement identifies runtime `.dll` files as distributable subject to its requirements | Approved by Saurabh Vaish (2026-12-01) for on-demand mirror delivery outside the Store package. Eight `cudnn*64_9.dll` files from nvidia-cudnn-cu13 9.24.0.43 are pinned in the `cuda-runtime` manifest of the test builds that offered them, under the [cuDNN supplement](https://docs.nvidia.com/deeplearning/cudnn/backend/latest/reference/eula.html#cudnn-supplement-to-software-license-agreement-for-nvidia-software-development-kits). |
| MINDS-14 public UAT fixtures | PolyAI dataset is CC-BY-4.0 at the pinned fixture revision (`40ce77cb32a384e4d50a568e1ec39ac804019d33`, 12 reviewed WAV fixtures in `tools/whisper-uat/fixtures/manifest.json`) | Approved by Saurabh Vaish (2026-12-01) with checked-in attribution manifest. |
| British spelling table (`british-spelling.json`) | VarCon 2020.12.07, under its own copyright notice: permission to use, copy, modify, distribute and sell with the notice retained; 5,570 forms: 5,763 generated by the macOS repository's pinned `generate-british-spelling.py` (VarCon tarball SHA-256 `3b0720c5718008f37c02658a83d51d5598dd86531f0a2206d410c854006cb184`; generated table SHA-256 `d615937cbae19406fee75583454875e7de41f2184da602414bcd7fe6012a3a63`, byte-identical to the macOS copy), less 193 wrong forms removed here (table SHA-256 `c58169842273c447287dd6027785423dcdfa871ff293ca0f2d59e020cb12c8c5`) | Approved by Saurabh Vaish (2026-12-01) with `licenses/varcon-LICENSE.txt` shipped beside the app. |
| Ordinary English words (`ordinary-words.txt`) | SCOWL 2020.12.07, under its own copyright notice: permission to use, copy, modify, distribute and sell with the notice retained; 117,818 words generated by the macOS repository's pinned `generate-ordinary-words.py` (SCOWL tarball SHA-256 `5587667caa20c4891390c2d42dbb4d5c4c3f41bee77af1457ece3ba23fb859cc`; list SHA-256 `816c8f2e2392c608613dfe5a0df9cb864cd40a7c954a84eab7d94bac805b73cf`), byte-identical to the macOS copy; `licenses/scowl-LICENSE.txt` shipped beside it | Approved by Saurabh Vaish (2026-12-31). |
| German and Dutch number words (compiled tables) | Unicode CLDR 48.2 `common/rbnf/de.xml` and `nl.xml` (Unicode License v3, commit `11299982335beb974c1c63c45265184e759c0f41`) and the German number lists of `NVIDIA/NeMo-text-processing` r1.2.0 (Apache-2.0, commit `7efa127d968c081793ebf11fa94dfb4257302d48`), generated by way of the macOS repository; `licenses/cldr-LICENSE.txt` and `licenses/nemo-text-processing-LICENSE.txt` shipped beside the app | Approved by Saurabh Vaish (2026-12-31). |
| Phone number data and code | Google libphonenumber 9.0.40 through `libphonenumber-csharp` 9.0.40 (Apache-2.0); `PhoneNumbers.dll` with `licenses/libphonenumber-LICENSE.txt` shipped beside the app | Approved by Saurabh Vaish (2026-12-31). |
| Seam-casing Hunspell dictionaries (`Resources/Casing/*.dic.br`, `*.aff.br`) | 11 languages from `wooorm/dictionaries` (`en` MIT/BSD, `de` GPL-2.0/GPL-3.0, `fr` MPL-2.0, `it` GPL-3.0, `es` GPL-3.0+/LGPL-3.0+/MPL-1.1+, `pt` LGPL-3.0/MPL-2.0, `nl` BSD-3-Clause/CC-BY-3.0, `da` Stavekontrolden 2.8 GPL-2.0/LGPL-2.1/MPL-1.1, `sv` LGPL-3.0, `ru` BSD-3-Clause, `tr` MIT) plus Finnish from `fginter/hunspell-fi` 0.2 (`CC0-1.0`, TurkuNLP/Voikko) | Approved by Saurabh Vaish (2026-12-01), including Danish Stavekontrolden 2.8 under LGPL-2.1 GPLv3 compatibility and all twelve notices verified under `licenses/casing/`. |
| Seam-casing and language identification | The shipped weights match the retained training outputs. The casing model used BY and BY-SA inputs. The 21-language detector also used four noncommercial training sources. | Approved by Saurabh Vaish (2026-12-01). Founder reviewed the four CC BY-NC-SA training sources used only to produce the statistical weights of `langid_v1.bin.br` and chose to ship all 21 languages as-is in the free GPLv3 product, accepting the low residual risk. |

Both NVIDIA rows are records for test builds. The files can still be downloaded from the model server.

The llama.cpp hashes above are of the upstream files. A signed build adds a signature to each program file, so
the shipped bytes of those files differ from the recorded hashes. `scripts/llama-runtime.json` pins the upstream
archive.

### Language detector training sources

The r2.15 training files on disk matched the upstream Git blobs. Of the 23 treebanks used across both models, four declare noncommercial terms. All four occur in the language detector's training list. The separate casing model uses 14 treebanks with BY or BY-SA terms. The inventory records the SHA-256 of each decompressed model so reviewers can identify the affected release.

| Language | Dataset at the training revision | Declared license |
| --- | --- | --- |
| Bulgarian | [Bulgarian-BTB](https://github.com/UniversalDependencies/UD_Bulgarian-BTB/tree/r2.15) | CC BY-NC-SA 3.0 |
| Hungarian | [Hungarian-Szeged](https://github.com/UniversalDependencies/UD_Hungarian-Szeged/tree/r2.15) | CC BY-NC-SA 3.0 |
| Polish | [Polish-PDB](https://github.com/UniversalDependencies/UD_Polish-PDB/tree/r2.15) | CC BY-NC-SA 4.0 |
| Ukrainian | [Ukrainian-IU](https://github.com/UniversalDependencies/UD_Ukrainian-IU/tree/r2.15) | CC BY-NC-SA 4.0 |

Run the structural gate at any time:

```powershell
pwsh -NoProfile -File .\scripts\validate-artifact-license-inventory.ps1
```

The strict release gate passes only when every record is approved. It does not pass while the S1-mini record waits for
approval.

```powershell
pwsh -NoProfile -File .\scripts\validate-artifact-license-inventory.ps1 -RequireApproved
```

Saurabh Vaish approved eleven of the 19 records on 2026-12-01 (the two Whisper records share one row) and seven
more on 2026-12-31, for the public direct download as well as the Store. Each approval applies only to the exact
pinned payload, revision, and notice recorded above; a different model conversion, llama.cpp build, CUDA/cuDNN
release, or file set requires a new review before release.
