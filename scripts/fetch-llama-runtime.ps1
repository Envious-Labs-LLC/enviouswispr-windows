<#
.SYNOPSIS
  Puts the pinned llama.cpp build (the EG-1 text polishing server) under tools\out\llama-runtime and prints its folder.

.DESCRIPTION
  scripts\llama-runtime.json is the pin: address, size and SHA-256. The downloaded archive is kept and checked
  against the pin on every run, and unpacked again from that checked file, so an edited or half-written copy
  never reaches a package. The folder it prints holds only the files the app ships, plus the two licence files.
  The archive carries no llama.cpp licence, so that one comes from scripts\llama-runtime-license.txt.
  Changing the build means changing the pin, checking the licence text, and updating its record in
  docs\distribution\artifact-license-inventory.json, which needs a new approval. Ref: #42.

  The default folder is not tools\llama.cpp on purpose: a package takes this build only when told to.
#>
param(
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'llama-runtime.json') -Raw | ConvertFrom-Json

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $repoRoot 'tools\out\llama-runtime'
}
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

$archive = Join-Path $Destination "$($pin.sha256).zip"

function Test-PinnedArchive([string]$path) {
    (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Item -LiteralPath $path).Length -eq $pin.size -and
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $pin.sha256
}

if (-not (Test-PinnedArchive $archive)) {
    $partial = "$archive.partial"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri $pin.url -OutFile $partial -UseBasicParsing
    }
    catch {
        throw "The llama.cpp runtime could not be downloaded from $($pin.url): $($_.Exception.Message)"
    }
    if (-not (Test-PinnedArchive $partial)) {
        $actualSize = (Get-Item -LiteralPath $partial).Length
        $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
        Remove-Item -LiteralPath $partial -Force
        throw "The download from $($pin.url) does not match scripts\llama-runtime.json: expected $($pin.size) bytes, SHA-256 $($pin.sha256); got $actualSize bytes, SHA-256 $actualHash."
    }
    Move-Item -LiteralPath $partial -Destination $archive -Force
}

$runtime = Join-Path $Destination 'runtime'
$unpack = Join-Path $Destination 'unpack'
foreach ($folder in @($runtime, $unpack)) {
    if (Test-Path -LiteralPath $folder) {
        Remove-Item -LiteralPath $folder -Recurse -Force
    }
}
Expand-Archive -LiteralPath $archive -DestinationPath $unpack -Force
New-Item -ItemType Directory -Force -Path $runtime | Out-Null

# The same names as AddLlamaRuntimeToReleasePayload in EnviousWispr.App.csproj. The archive also holds programs
# the app does not ship.
$shipped = @(
    'llama-server.exe',
    'llama-server-impl.dll',
    'llama-common.dll',
    'llama.dll',
    'mtmd.dll',
    'ggml*.dll',
    'libomp*.dll',
    'LICENSE-LLVM-OpenMP'
)
$files = @(Get-ChildItem -LiteralPath $unpack -File)
foreach ($pattern in $shipped) {
    $found = @($files | Where-Object { $_.Name -like $pattern })
    if ($found.Count -eq 0) {
        throw "The llama.cpp archive does not contain $pattern."
    }
    foreach ($file in $found) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $runtime $file.Name)
    }
}
Remove-Item -LiteralPath $unpack -Recurse -Force

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'llama-runtime-license.txt') -Destination (Join-Path $runtime 'LICENSE-llama.cpp')

$runtime
