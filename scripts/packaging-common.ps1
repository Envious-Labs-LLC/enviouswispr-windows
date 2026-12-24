# What the Store package and the direct-download installer both need. Dot-source it after setting $repoRoot. Ref #42.

function Resolve-LlamaRuntimeDirectory {
    param(
        [string]$ExplicitDirectory
    )

    $requiredFiles = @('llama-server.exe', 'LICENSE-llama.cpp', 'LICENSE-LLVM-OpenMP')
    foreach ($explicit in @($ExplicitDirectory, $env:ENVIOUSWISPR_LLAMA_RUNTIME_DIRECTORY)) {
        if (-not [string]::IsNullOrWhiteSpace($explicit)) {
            $full = [IO.Path]::GetFullPath($explicit)
            foreach ($req in $requiredFiles) {
                if (-not (Test-Path -LiteralPath (Join-Path $full $req) -PathType Leaf)) {
                    throw "The specified llama.cpp runtime directory is missing required file '$req': $full"
                }
            }
            return $full
        }
    }

    $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
    $candidates = @(
        (Join-Path $repoRoot 'tools\llama.cpp'),
        (Join-Path $localAppData 'Envious Labs\EnviousWispr\runtime\llama.cpp'),
        (Join-Path $localAppData 'Envious Labs\EnviousWispr-Founder\runtime\llama.cpp')
    )
    foreach ($candidate in $candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }
        $allPresent = $true
        foreach ($req in $requiredFiles) {
            if (-not (Test-Path -LiteralPath (Join-Path $candidate $req) -PathType Leaf)) {
                $allPresent = $false
                break
            }
        }
        if ($allPresent) {
            return [IO.Path]::GetFullPath($candidate)
        }
    }

    throw 'Every release package must bundle runtime\llama-server.exe, LICENSE-llama.cpp, LICENSE-LLVM-OpenMP, and their dependencies (Store policy 10.2.2). Supply -LlamaRuntimeDirectory or stage tools\llama.cpp.'
}

function Resolve-DotNet10 {
    $candidate = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $candidate) {
        $sdks = & $candidate --list-sdks
        if ($LASTEXITCODE -eq 0 -and ($sdks -match '^10\.')) {
            return $candidate
        }
    }

    $pathDotNet = (Get-Command dotnet -ErrorAction Stop).Source
    $sdks = & $pathDotNet --list-sdks
    if ($LASTEXITCODE -eq 0 -and ($sdks -match '^10\.')) {
        return $pathDotNet
    }

    throw '.NET 10 SDK is required to package the Windows application.'
}

# CUDA AND cuDNN ARE DELIVERED ON DEMAND (models/manifests/cuda-runtime.json), NEVER INSIDE A PACKAGE.
function Assert-NoBundledCuda {
    param(
        [string[]]$Paths
    )

    $bundled = @($Paths | Where-Object { [IO.Path]::GetFileName($_) -match '^(cublas|cudnn|cudart|cufft).*\.dll$' })
    if ($bundled.Count -gt 0) {
        throw "A release package must not bundle NVIDIA CUDA/cuDNN redistributables ($($bundled -join ', ')); they ship via the on-demand cuda-runtime manifest."
    }
}

# WHISPER'S NATIVE FILES: the processor, CUDA and Vulkan builds for Windows x64, and nothing for another
# system or chip. A rule in the build leaves the others out; this fails the package if it stops matching,
# or takes one we need. Ref #521.
function Assert-WhisperNatives {
    param(
        [string[]]$Paths
    )

    $relative = @($Paths | ForEach-Object { $_ -replace '\\', '/' })
    $required = @(
        'runtimes/win-x64/whisper.dll',
        'runtimes/cuda/win-x64/whisper.dll',
        'runtimes/vulkan/win-x64/whisper.dll',
        'runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll'
    )
    $missing = @($required | Where-Object { $relative -notcontains $_ })
    if ($missing.Count -gt 0) {
        throw "The package is missing Whisper native files: $($missing -join ', ')"
    }

    $foreign = @($relative | Where-Object { $_ -match '^runtimes/([a-z]+/)?(linux|osx|macos|win-arm|win-x86)' })
    if ($foreign.Count -gt 0) {
        throw "The package carries native files an x64 Windows PC cannot load: $($foreign -join ', ')"
    }
}
