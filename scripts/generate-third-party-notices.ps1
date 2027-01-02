param(
    [switch]$Verify
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$noticePath = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md'

function Resolve-DotNet10 {
    $candidates = @(
        (Join-Path ([Environment]::GetFolderPath('UserProfile')) '.dotnet\dotnet.exe'),
        (Get-Command dotnet -ErrorAction SilentlyContinue).Source
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique

    foreach ($candidate in $candidates) {
        if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and
            ((& $candidate --list-sdks) -match '^10\.')) {
            return $candidate
        }
    }

    throw '.NET 10 SDK is required to generate production package notices.'
}

function MarkdownCell([string]$value) {
    return $value.Replace('|', '\|').Replace("`r", '').Replace("`n", ' ')
}

$dotnet = Resolve-DotNet10
$projects = @(
    'src/Production/EnviousWispr.App/EnviousWispr.App.csproj',
    'src/Production/EnviousWispr.RuntimeWorker/EnviousWispr.RuntimeWorker.csproj'
)
$resolved = [System.Collections.Generic.Dictionary[string, object]]::new(
    [StringComparer]::OrdinalIgnoreCase)

Push-Location $repoRoot
try {
    foreach ($project in $projects) {
        $json = @(& $dotnet list $project package --include-transitive --format json) -join [Environment]::NewLine
        if ($LASTEXITCODE -ne 0) {
            throw "Package graph resolution failed for $project."
        }

        $graph = $json | ConvertFrom-Json -ErrorAction Stop
        foreach ($projectGraph in $graph.projects) {
            foreach ($framework in $projectGraph.frameworks) {
                foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
                    if ([string]::IsNullOrWhiteSpace($package.id) -or
                        [string]::IsNullOrWhiteSpace($package.resolvedVersion)) {
                        continue
                    }

                    $key = "$($package.id)|$($package.resolvedVersion)"
                    $resolved[$key] = [pscustomobject]@{
                        Id = [string]$package.id
                        Version = [string]$package.resolvedVersion
                    }
                }
            }
        }
    }

    $globalPackages = ((& $dotnet nuget locals global-packages --list) `
        -replace '^global-packages: ', '').Trim()
    if (-not (Test-Path -LiteralPath $globalPackages -PathType Container)) {
        throw 'The NuGet global package cache could not be located.'
    }

    $allowedLegacyUrls = @('https://aka.ms/WinSDKLicenseURL')
    $rows = foreach ($package in ($resolved.Values | Sort-Object Id, Version)) {
        $packageDirectory = Join-Path `
            (Join-Path $globalPackages $package.Id.ToLowerInvariant()) `
            $package.Version.ToLowerInvariant()
        $nuspec = Get-ChildItem -LiteralPath $packageDirectory -Filter '*.nuspec' -File |
            Select-Object -First 1
        if ($null -eq $nuspec) {
            throw "NuGet metadata is missing for $($package.Id) $($package.Version)."
        }

        [xml]$xml = Get-Content -LiteralPath $nuspec.FullName -Raw
        $metadata = $xml.package.metadata
        $licenseNode = $metadata.SelectSingleNode('*[local-name()="license"]')
        $kind = if ($licenseNode) { $licenseNode.GetAttribute('type') } else { 'url' }
        $value = if ($licenseNode) { $licenseNode.InnerText.Trim() } else { [string]$metadata.licenseUrl }
        $hash = 'not-applicable'

        switch ($kind) {
            'expression' {
                if ($value -notmatch '^[A-Za-z0-9.+() -]{1,120}$') {
                    throw "Unsafe or empty SPDX expression for $($package.Id)."
                }
            }
            'file' {
                $licensePath = [IO.Path]::GetFullPath((Join-Path $packageDirectory $value))
                $expectedRoot = [IO.Path]::TrimEndingDirectorySeparator(
                    [IO.Path]::GetFullPath($packageDirectory)) + [IO.Path]::DirectorySeparatorChar
                if (-not $licensePath.StartsWith($expectedRoot, [StringComparison]::OrdinalIgnoreCase) -or
                    -not (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
                    throw "Embedded license file is missing or unsafe for $($package.Id)."
                }
                $hash = (Get-FileHash -LiteralPath $licensePath -Algorithm SHA256).Hash
                $value = "embedded package file $value"
            }
            'url' {
                if ($value -notin $allowedLegacyUrls) {
                    throw "Unreviewed legacy license URL for $($package.Id): $value"
                }
            }
            default {
                throw "Unsupported license metadata type for $($package.Id): $kind"
            }
        }

        [pscustomobject]@{
            Id = $package.Id
            Version = $package.Version
            Kind = $kind
            License = $value
            Sha256 = $hash
        }
    }

    $criticalPackages = @(
        'Microsoft.ML.OnnxRuntime',
        'Microsoft.WindowsAppSDK',
        'NAudio.Wasapi',
        'Velopack'
    )
    foreach ($critical in $criticalPackages) {
        if ($rows.Id -notcontains $critical) {
            throw "Critical production dependency is absent from the notice graph: $critical"
        }
    }

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('# Third-party notices')
    $lines.Add('')
    $lines.Add('This inventory is generated from the exact resolved NuGet graphs of the production WinUI app and')
    $lines.Add('runtime worker. Run `scripts/generate-third-party-notices.ps1` after dependency changes and commit')
    $lines.Add('the result. Canonical validation rejects missing license metadata or notice drift.')
    $lines.Add('')
    $lines.Add('| Package | Version | License metadata | License-file SHA-256 |')
    $lines.Add('| --- | --- | --- | --- |')
    foreach ($row in $rows) {
        $lines.Add("| $(MarkdownCell $row.Id) | $(MarkdownCell $row.Version) | " +
            "$(MarkdownCell "$($row.Kind): $($row.License)") | $(MarkdownCell $row.Sha256) |")
    }
    $lines.Add('')
    $lines.Add('Model packs, EG-1, and EG-M are separately delivered artifacts, outside this NuGet inventory. No package')
    $lines.Add('carries NVIDIA CUDA or cuDNN libraries, and the app does not download them. Earlier test builds offered')
    $lines.Add('them on NVIDIA PCs under the NVIDIA CUDA Toolkit EULA (https://docs.nvidia.com/cuda/eula/) and the')
    $lines.Add('NVIDIA cuDNN Software License Agreement')
    $lines.Add('(https://docs.nvidia.com/deeplearning/cudnn/backend/latest/reference/eula.html). This version does not')
    $lines.Add('use them and deletes the copies in its own data folder. This NuGet inventory approves no separately delivered')
    $lines.Add('artifact. A public release remains blocked until every')
    $lines.Add('shipped artifact has a reviewed license record. Source evidence and open decisions are tracked in')
    $lines.Add('`docs/distribution/artifact-license-inventory.md`.')
    $lines.Add('')
    $lines.Add('## Native libraries built outside NuGet')
    $lines.Add('')
    $lines.Add('The Whisper and Cohere speech engines use transcribe.cpp by handy-computer, built from the fork')
    $lines.Add('saurabhav88/transcribe.cpp, which adds a guard against repeated phrases, Whisper word times and')
    $lines.Add('fixes for Whisper and Parakeet. The build is')
    $lines.Add('pinned in `scripts/transcribe-runtime.json` and shipped under `runtimes/transcribe`. The license texts,')
    $lines.Add('the Unicode copyright and permission notice included, ship beside it in `runtimes/transcribe/licenses`.')
    $lines.Add('Its Whisper word timing follows openai-whisper and whisper.cpp, whose license texts ship in `licenses`')
    $lines.Add('as `OpenAI-Whisper-MIT.txt` and `whisper.cpp-MIT.txt`.')
    $lines.Add('')
    $lines.Add('| Component | License |')
    $lines.Add('| --- | --- |')
    $lines.Add('| transcribe.cpp | MIT, Copyright (c) 2026 The transcribe.cpp authors |')
    $lines.Add('| ggml (inside transcribe.cpp) | MIT |')
    $lines.Add('| Unicode helpers ported from llama.cpp (inside transcribe.cpp) | MIT |')
    $lines.Add('| miniz (inside transcribe.cpp) | MIT |')
    $lines.Add('| Silero VAD (inside transcribe.cpp) | MIT |')
    $lines.Add('| Unicode data tables (inside transcribe.cpp) | Unicode License v3 |')
    $lines.Add('| Word timing method from openai-whisper (inside transcribe.cpp) | MIT, Copyright (c) 2022 OpenAI |')
    $lines.Add('| Token time estimate from whisper.cpp (inside transcribe.cpp) | MIT, Copyright (c) 2023-2026 The ggml authors |')
    $lines.Add('| Cohere Transcribe 2 model weights (downloaded separately) | Apache-2.0 |')
    $lines.Add('')
    $lines.Add('## Speaker model')
    $lines.Add('')
    $lines.Add('A transcribed file is split by who is speaking with Nemotron-3-Diarization by NVIDIA Corporation, converted to')
    $lines.Add('GGUF by handy-computer, under the OpenMDW License Agreement, version 1.1. It is pinned in')
    $lines.Add('`scripts/speaker-model.json` and shipped unchanged under `speaker-model`, with its `LICENSE` and `NOTICE`')
    $lines.Add('files beside it.')
    $lines.Add('')
    $lines.Add('## S1-mini')
    $lines.Add('')
    $lines.Add('S1-mini by Superwhisper is an optional AI polish model, downloaded only when a person asks for it and not part of')
    $lines.Add('the package. It is licensed under the Apache License 2.0 with one additional term: any use or distribution must')
    $lines.Add('keep identifying the model by its original name, "S1-mini" by "Superwhisper". It is derived from Qwen3-0.6B by')
    $lines.Add('Alibaba Cloud (Apache License 2.0). The license and notice ship in `licenses`, as `S1-MINI-LICENSE.txt` and')
    $lines.Add('`S1-MINI-NOTICE.txt`.')
    $lines.Add('')
    $lines.Add('The file is version 1.0 (Hugging Face revision 34add00a of superwhisper/s1-mini-GGUF), served from')
    $lines.Add('models.enviouslabs.co unchanged from the publisher''s build, with that Hugging Face revision as the second')
    $lines.Add('source. The Superwhisper name and marks belong to Superwhisper and are not covered by the Apache License')
    $lines.Add('(section 6); the app uses the name only to say whose model this is.')
    $lines.Add('')
    $lines.Add('## EG-M')
    $lines.Add('')
    $lines.Add('EG-M is an optional local EnviousMeet meeting summarization model, downloaded only when a person asks for it')
    $lines.Add('and not part of the package. It is distributed by Envious Labs LLC under the Apache License, Version 2.0,')
    $lines.Add('whose full text and attribution ship in `licenses` as `EG-M-MODEL-LICENSE.txt` (and beside the downloaded')
    $lines.Add('model files as `LICENSE.txt`).')
    $lines.Add('')
    $lines.Add('- Base model weights: Gemma 4 12B It (`google/gemma-4-12b-it`), Copyright Google LLC, Apache-2.0')
    $lines.Add('  (https://huggingface.co/google/gemma-4-12b-it)')
    $lines.Add('- Quantized GGUF conversion: `gemma-4-12b-it-IQ4_XS.gguf` (IQ4_XS GGUF quantization by Unsloth), Apache-2.0')
    $lines.Add('- LoRA summary adapter: `egm-12b-biz-dpo-v2-lora.gguf` (`egm-12b-biz-dpo-v2` by Envious Labs LLC), Apache-2.0')
    $lines.Add('')
    $lines.Add('Modifications (Apache-2.0 section 4(b)): Envious Labs LLC modified the distribution by splitting the Unsloth')
    $lines.Add('IQ4_XS GGUF base weights into 24 shards (`egm-base-00001..00024-of-00024.gguf`, with shard 2 transferred in')
    $lines.Add('two parts) for CDN delivery and adding the `egm-12b-biz-dpo-v2-lora.gguf` LoRA adapter. Each file is verified')
    $lines.Add('against its published SHA-256 before use.')
    $lines.Add('')
    $lines.Add('## Speech check model')
    $lines.Add('')
    $lines.Add('With Whisper, the app decides whether anyone is speaking with Silero VAD v6.0 (MIT, Copyright (c) 2020-present')
    $lines.Add('Silero Team), shipped unchanged as `speech-check/silero_vad.onnx` with its license text beside it.')
    $lines.Add('')
    $lines.Add('## Dictionary model')
    $lines.Add('')
    $lines.Add('The app decides whether a corrected word is one to learn, and whether a learned word was meant, with a small')
    $lines.Add('model in `small-models`. Envious Labs made it from multilingual-e5-small by Microsoft (MIT): fewer word pieces,')
    $lines.Add('trained for these two questions, 8-bit weights, converted to ONNX. Its word frequency list is made from')
    $lines.Add('wordfreq by Robyn Speer and from Wikipedia word counts (CC BY-SA 4.0), with rare words left out, counts joined')
    $lines.Add('and rounded, and a hash stored in place of each word. The full credits and license texts ship in `licenses`,')
    $lines.Add('as `dictionary-model-LICENSE.txt`.')
    $lines.Add('')
    $lines.Add('## Name model')
    $lines.Add('')
    $lines.Add('With "Use what''s on screen", the app decides whether a name visible on screen was the name said with a small')
    $lines.Add('model in `small-models`. Envious Labs made it from ELECTRA small by Google (Apache-2.0) and reads with the BERT')
    $lines.Add('uncased word piece list by Google (Apache-2.0): trained for this question, 8-bit weights, converted to ONNX. The')
    $lines.Add('full credits and license text ship in `licenses`, as `screen-name-model-LICENSE.txt`.')
    $lines.Add('')
    $lines.Add('## Code name model')
    $lines.Add('')
    $lines.Add('In code editors, terminals and coding agent apps, a second small model in `small-models` decides whether a code')
    $lines.Add('name visible on screen was the name said. Envious Labs made it from DeBERTa v3 xsmall by Microsoft (MIT): trained')
    $lines.Add('for this question, 32,000 of its word pieces kept, 8-bit weights, converted to ONNX. The full credits and license')
    $lines.Add('text ship in `licenses`, as `code-name-model-LICENSE.txt`.')
    $lines.Add('')
    $lines.Add('## Number words')
    $lines.Add('')
    $lines.Add('The rules that write German and Dutch times use number word lists generated from Unicode CLDR 48.2')
    $lines.Add('(common/rbnf/de.xml and nl.xml, Unicode License v3, Copyright (c) 2004-2026 Unicode, Inc.) and from the')
    $lines.Add('German number lists of NVIDIA NeMo Text Processing 1.2.0 (Apache License 2.0), by way of the macOS app. The')
    $lines.Add('lists are changed into a C# table. Both license texts ship in `licenses`, as `cldr-LICENSE.txt` and')
    $lines.Add('`nemo-text-processing-LICENSE.txt`.')
    $lines.Add('')
    $lines.Add('## Recorded audio')
    $lines.Add('')
    $lines.Add('The app carries 11 seconds of John F. Kennedy''s inaugural address (20 January 1961) to check that a')
    $lines.Add('graphics card hears it correctly. It is a work of the United States government, in the public domain.')
    # Keep generated Markdown stable across Windows and Linux validation hosts.
    $content = ($lines -join "`n") + "`n"

    if ($Verify) {
        if (-not (Test-Path -LiteralPath $noticePath -PathType Leaf)) {
            throw 'THIRD-PARTY-NOTICES.md is missing.'
        }
        # Git may materialize the tracked Markdown with CRLF on Windows even though
        # the generated contract is intentionally LF-only. Normalize checkout line
        # endings before the exact content comparison so CI still verifies every
        # package, version, license value, and hash rather than the Git worktree mode.
        $existing = (Get-Content -LiteralPath $noticePath -Raw) `
            -replace "`r`n", "`n" `
            -replace "`r", "`n"
        if ($existing -ne $content) {
            throw 'THIRD-PARTY-NOTICES.md does not match the resolved production dependency graph.'
        }
        Write-Host "Third-party notice verified: $($rows.Count) production packages."
    }
    else {
        Set-Content -LiteralPath $noticePath -Value $content -Encoding utf8NoBOM -NoNewline
        Write-Host "Third-party notice generated: $($rows.Count) production packages."
    }
}
finally {
    Pop-Location
}
