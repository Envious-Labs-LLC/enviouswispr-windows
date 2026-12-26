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

# A BUILD FOR OTHER PEOPLE CARRIES BOTH REPORTING KEYS, OF THE RIGHT KIND. Without them it sends nothing and says
# nothing; with a private key inside, anyone holding the app holds that key. The build records each setting in the
# program as a name and a value, so this reads the built program itself, which also catches a misspelled setting.
# It answers 'yes', 'no' or 'wrong kind' for each, and never returns or prints a value. Ref #50.
function Get-ReportingKeyState {
    param(
        [Parameter(Mandatory = $true)]
        [string]$AssemblyPath
    )

    # The crash reports of the Windows app go to this project and no other.
    $crashProjectId = '4512506748010496'

    # Latin-1 keeps one character per byte, so a text search is a byte search.
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    $program = $latin1.GetString([IO.File]::ReadAllBytes($AssemblyPath))

    # The record is 01 00, the name's length and bytes, then the value's length and bytes. A value of 128 bytes or
    # more carries its length in two bytes.
    $values = @{}
    foreach ($name in 'EnviousWisprPostHogApiKey', 'EnviousWisprSentryDsn') {
        $values[$name] = ''
        $marker = [string][char]1 + [char]0 + [char]$name.Length + $name
        $at = $program.IndexOf($marker, [StringComparison]::Ordinal)
        if ($at -lt 0) { continue }
        $at += $marker.Length
        $length = [int]$program[$at]
        $at++
        if ($length -ge 0x80) {
            $length = (($length -band 0x3F) -shl 8) -bor [int]$program[$at]
            $at++
        }
        # Trimmed because the app trims it too before use (ObservabilityKeyResolver).
        $values[$name] = [Text.Encoding]::UTF8.GetString($latin1.GetBytes($program.Substring($at, $length))).Trim()
    }

    # THE WHOLE VALUE IS JUDGED, NEVER ITS FIRST CHARACTERS: two keys pasted into one setting would otherwise
    # pass on the first one and carry the second.
    $usageKey = $values['EnviousWisprPostHogApiKey']
    $usage = if ($usageKey -eq '') { 'no' }
    elseif ($usageKey -cmatch '\Aphc_[A-Za-z0-9_-]+\z') { 'yes' }
    else { 'wrong kind' }

    # The host is Sentry's receiving address, not its website. An address with a second part after a colon carries a
    # secret key, which must not ship either.
    $crashAddress = $values['EnviousWisprSentryDsn']
    $address = $null
    $crash = if ($crashAddress -eq '') { 'no' }
    elseif ($crashAddress -notmatch '\s' -and
        [Uri]::TryCreate($crashAddress, [UriKind]::Absolute, [ref]$address) -and
        $address.Scheme -eq 'https' -and
        $address.Host -match '\Ao[0-9]+\.ingest(\.[a-z]+)?\.sentry\.io\z' -and
        $address.IsDefaultPort -and
        $address.UserInfo -ne '' -and -not $address.UserInfo.Contains(':') -and
        $address.AbsolutePath.Trim('/') -eq $crashProjectId -and
        $address.Query -eq '' -and $address.Fragment -eq '') { 'yes' }
    else { 'wrong kind' }

    return [pscustomobject]@{
        UsageKey        = $usage
        CrashAddress    = $crash
        UsageKeyPrivate = $usageKey -cmatch 'phx_'
    }
}

function Assert-ReportingKeys {
    param(
        [Parameter(Mandatory = $true)]
        [string]$AssemblyPath
    )

    $state = Get-ReportingKeyState -AssemblyPath $AssemblyPath
    Write-Host "Usage counts key in this build: $($state.UsageKey)"
    Write-Host "Crash report address in this build: $($state.CrashAddress)"
    if ($state.UsageKeyPrivate) {
        throw 'The usage counts key in this build is a private key (phx_). A private key must never be inside the app. Build again with the project key, which starts with phc_.'
    }
    if ($state.UsageKey -ne 'yes' -or $state.CrashAddress -ne 'yes') {
        throw 'A Store upload needs both reporting keys, of the right kind. Set EnviousWisprPostHogApiKey and EnviousWisprSentryDsn in the environment of this command.'
    }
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

# A PACKAGE NEVER CARRIES NVIDIA'S CUDA OR cuDNN FILES.
function Assert-NoBundledCuda {
    param(
        [string[]]$Paths
    )

    $bundled = @($Paths | Where-Object { [IO.Path]::GetFileName($_) -match '^(cublas|cudnn|cudart|cufft).*\.dll$' })
    if ($bundled.Count -gt 0) {
        throw "A release package must not bundle NVIDIA CUDA/cuDNN redistributables ($($bundled -join ', '))."
    }
}

# NATIVE FILES FOR ANOTHER SYSTEM OR CHIP cannot load on an x64 Windows PC; a package carries none. Ref #521.
function Assert-NoForeignNatives {
    param(
        [string[]]$Paths
    )

    $relative = @($Paths | ForEach-Object { $_ -replace '\\', '/' })
    $foreign = @($relative | Where-Object { $_ -match '^runtimes/([a-z]+/)?(linux|osx|macos|win-arm|win-x86)' })
    if ($foreign.Count -gt 0) {
        throw "The package carries native files an x64 Windows PC cannot load: $($foreign -join ', ')"
    }
}

# EVERY ASSEMBLY OF OURS CARRIES ITS OWN SYMBOLS, WITH SOURCE FOLDERS WRITTEN AS /_/. Without them a crash report
# names no line; unmapped, the assembly holds the folder of the PC that built it. The source-link table inside the
# symbols is the sign: it maps /_/ only when the build mapped its source folders. Ref #50.
function Assert-ShippedSymbols {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Directory
    )

    # Latin-1 keeps one character per byte, so a text search is a byte search.
    $latin1 = [Text.Encoding]::GetEncoding(28591)
    $assemblies = @(Get-ChildItem -LiteralPath $Directory -Filter 'EnviousWispr*.dll' -File)
    if ($assemblies.Count -eq 0) {
        throw "No EnviousWispr assembly was found to check in $Directory."
    }

    $unmapped = foreach ($assembly in $assemblies) {
        $bytes = [IO.File]::ReadAllBytes($assembly.FullName)
        $text = $latin1.GetString($bytes)
        # Embedded symbols are 'MPDB', four bytes of size, then the symbol file deflated.
        $mapped = $false
        $at = $text.IndexOf('MPDB', [StringComparison]::Ordinal)
        while (-not $mapped -and $at -ge 0) {
            $packed = New-Object IO.MemoryStream($bytes, ($at + 8), ($bytes.Length - $at - 8))
            $inflate = New-Object IO.Compression.DeflateStream($packed, [IO.Compression.CompressionMode]::Decompress)
            $symbols = New-Object IO.MemoryStream
            try {
                $inflate.CopyTo($symbols)
                $mapped = $latin1.GetString($symbols.ToArray()).Contains('"/_/*"')
            }
            catch [IO.InvalidDataException] {
                # Four bytes that only look like the marker.
            }
            finally {
                $inflate.Dispose()
            }
            $at = $text.IndexOf('MPDB', $at + 4, [StringComparison]::Ordinal)
        }
        if (-not $mapped) { $assembly.Name }
    }

    if ($unmapped) {
        throw "No symbols with source folders written as /_/ in: $($unmapped -join ', '). Build from a git clone or worktree with an origin remote (a downloaded source archive maps nothing), and keep DebugType and ContinuousIntegrationBuild in src/Production/Directory.Build.props."
    }
}
