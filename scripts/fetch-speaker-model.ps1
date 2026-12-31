<#
.SYNOPSIS
  Puts the pinned speaker model under tools\speaker-model and prints its folder.

.DESCRIPTION
  scripts\speaker-model.json is the pin: address, size and SHA-256. It is the one place that says where the
  model comes from. The file is kept and checked against the pin on every run, so a half-written or edited copy
  never reaches a package. The licence and notice the model must ship with are copied beside it. Ref: #836.
#>
param(
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'speaker-model.json') -Raw | ConvertFrom-Json

if ([string]::IsNullOrWhiteSpace($Destination)) {
    $Destination = Join-Path $repoRoot 'tools\speaker-model'
}
$Destination = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

$model = Join-Path $Destination $pin.fileName

function Test-PinnedModel([string]$path) {
    (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Item -LiteralPath $path).Length -eq $pin.size -and
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $pin.sha256
}

if (-not (Test-PinnedModel $model)) {
    $partial = "$model.partial"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri $pin.url -OutFile $partial -UseBasicParsing
    }
    catch {
        throw "The speaker model could not be downloaded from $($pin.url): $($_.Exception.Message)"
    }
    if (-not (Test-PinnedModel $partial)) {
        $actualSize = (Get-Item -LiteralPath $partial).Length
        $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
        Remove-Item -LiteralPath $partial -Force
        throw "The download from $($pin.url) does not match scripts\speaker-model.json: expected $($pin.size) bytes, SHA-256 $($pin.sha256); got $actualSize bytes, SHA-256 $actualHash."
    }
    Move-Item -LiteralPath $partial -Destination $model -Force
}

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'speaker-model-license.txt') -Destination (Join-Path $Destination 'LICENSE') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'speaker-model-notice.txt') -Destination (Join-Path $Destination 'NOTICE') -Force

$Destination
