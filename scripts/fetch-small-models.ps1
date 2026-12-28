<#
.SYNOPSIS
  Puts the pinned small on-device models under tools\small-models and prints the folder.

.DESCRIPTION
  scripts\small-models.json is the pin: for each file its address, size and SHA-256. A file already there is
  checked against its pin on every run; a missing or different one is downloaded again. The app checks the
  same pins before it reads a file. Changing a model means changing the pin here and in the app.
#>
param(
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'small-models.json') -Raw | ConvertFrom-Json

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $repoRoot 'tools\small-models'
}
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

function Test-Pinned([string]$path, $file) {
    (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Item -LiteralPath $path).Length -eq $file.size -and
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $file.sha256
}

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
foreach ($file in $pin.files) {
    $target = Join-Path $Destination $file.name
    if (Test-Pinned $target $file) {
        continue
    }

    $partial = "$target.partial"
    try {
        Invoke-WebRequest -Uri $file.url -OutFile $partial -UseBasicParsing
    }
    catch {
        throw "The model file $($file.name) could not be downloaded from $($file.url): $($_.Exception.Message)"
    }
    if (-not (Test-Pinned $partial $file)) {
        $actualSize = (Get-Item -LiteralPath $partial).Length
        $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
        Remove-Item -LiteralPath $partial -Force
        throw "The download from $($file.url) does not match scripts\small-models.json: expected $($file.size) bytes, SHA-256 $($file.sha256); got $actualSize bytes, SHA-256 $actualHash."
    }
    Move-Item -LiteralPath $partial -Destination $target -Force
}

$Destination
