<#
.SYNOPSIS
  Puts the pinned transcribe.cpp build (Cohere speech models) under tools\transcribe.cpp and prints its folder.

.DESCRIPTION
  scripts\transcribe-runtime.json is the pin: address, size and SHA-256. The downloaded archive is kept and
  checked against the pin on every run, and unpacked again from that checked file, so an edited or
  half-written copy never reaches a package. Changing the build means changing the pin only. Ref: #519.
#>
param(
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'transcribe-runtime.json') -Raw | ConvertFrom-Json

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $repoRoot 'tools\transcribe.cpp'
}
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

$archive = Join-Path $Destination "$($pin.sha256).tar.gz"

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
        throw "The transcribe.cpp runtime could not be downloaded from $($pin.url): $($_.Exception.Message)"
    }
    if (-not (Test-PinnedArchive $partial)) {
        $actualSize = (Get-Item -LiteralPath $partial).Length
        $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
        Remove-Item -LiteralPath $partial -Force
        throw "The download from $($pin.url) does not match scripts\transcribe-runtime.json: expected $($pin.size) bytes, SHA-256 $($pin.sha256); got $actualSize bytes, SHA-256 $actualHash."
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
New-Item -ItemType Directory -Force -Path $unpack | Out-Null
# Windows' own tar, by path: a GNU tar earlier on PATH reads "C:\..." as a remote host.
& (Join-Path $env:SystemRoot 'System32\tar.exe') -xzf $archive -C $unpack
if ($LASTEXITCODE -ne 0) {
    throw "The transcribe.cpp archive could not be unpacked (tar exit $LASTEXITCODE)."
}
Move-Item -LiteralPath (Join-Path $unpack $pin.rootFolder) -Destination $runtime
Remove-Item -LiteralPath $unpack -Recurse -Force

# The library embeds Unicode data tables, and the archive carries no notice for them.
$unicodeFolder = Join-Path $runtime 'licenses\unicode'
New-Item -ItemType Directory -Force -Path $unicodeFolder | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'transcribe-runtime-unicode-license.txt') -Destination (Join-Path $unicodeFolder 'LICENSE')

foreach ($required in @('transcribe.dll', 'ggml.dll', 'ggml-vulkan.dll', 'licenses\LICENSE')) {
    if (-not (Test-Path -LiteralPath (Join-Path $runtime $required) -PathType Leaf)) {
        throw "The transcribe.cpp archive does not contain $required."
    }
}

$runtime
