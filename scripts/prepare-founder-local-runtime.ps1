param(
    [string]$DataDirectory,

    [string]$ParakeetSourceDirectory,

    [string]$WhisperSourceDirectory,

    [string]$PreviewSourceDirectory,

    [string]$LlamaRuntimeSourceDirectory,

    [string]$EgOneModelPath
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

if ([string]::IsNullOrWhiteSpace($DataDirectory)) {
    $DataDirectory = Join-Path `
        ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) `
        'Envious Labs\EnviousWispr-Founder'
}
$DataDirectory = [IO.Path]::GetFullPath($DataDirectory)

if ([string]::IsNullOrWhiteSpace($ParakeetSourceDirectory)) {
    $ultraCandidate = Join-Path $repoRoot 'models\parakeet-ultra'
    $legacyCandidate = Join-Path $repoRoot 'models\parakeet-tdt-0.6b-v3'
    if (Test-Path -LiteralPath (Join-Path $ultraCandidate 'encoder-model.int8.onnx') -PathType Leaf) {
        $ParakeetSourceDirectory = $ultraCandidate
    }
    else {
        $ParakeetSourceDirectory = $legacyCandidate
    }
}
if ([string]::IsNullOrWhiteSpace($WhisperSourceDirectory)) {
    $WhisperSourceDirectory = Join-Path $repoRoot 'models\whisper-large-v3-turbo'
}
if ([string]::IsNullOrWhiteSpace($PreviewSourceDirectory)) {
    $PreviewSourceDirectory = Join-Path $repoRoot 'models\whisper-small'
}
if ([string]::IsNullOrWhiteSpace($LlamaRuntimeSourceDirectory)) {
    $LlamaRuntimeSourceDirectory = Join-Path $repoRoot 'tools\llama.cpp'
}

$ParakeetSourceDirectory = [IO.Path]::GetFullPath($ParakeetSourceDirectory)
$WhisperSourceDirectory = [IO.Path]::GetFullPath($WhisperSourceDirectory)
$PreviewSourceDirectory = [IO.Path]::GetFullPath($PreviewSourceDirectory)
$LlamaRuntimeSourceDirectory = [IO.Path]::GetFullPath($LlamaRuntimeSourceDirectory)

function Assert-SourceDirectory {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "Required founder-local source directory was not found: $Path"
    }
}

function Copy-DirectoryContents {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    Assert-SourceDirectory -Path $Source
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force
    }
}

Assert-SourceDirectory -Path $ParakeetSourceDirectory
Assert-SourceDirectory -Path $WhisperSourceDirectory
Assert-SourceDirectory -Path $PreviewSourceDirectory
Assert-SourceDirectory -Path $LlamaRuntimeSourceDirectory

$modelsDirectory = Join-Path $DataDirectory 'models'
$runtimeDirectory = Join-Path $DataDirectory 'runtime'
New-Item -ItemType Directory -Force -Path $modelsDirectory | Out-Null
New-Item -ItemType Directory -Force -Path $runtimeDirectory | Out-Null

$parakeetLeaf = Split-Path -Leaf $ParakeetSourceDirectory
$ultraEncoderSha256 = '8A2B47169CF3F1B114010E12C0221BC6F07203289477A65A44847B9E3F1E01ED'
$parakeetInt8EncoderPath = Join-Path $ParakeetSourceDirectory 'encoder-model.int8.onnx'
$parakeetTargetId = if ($parakeetLeaf -eq 'parakeet-tdt-0.6b-v3') {
    'parakeet-tdt-0.6b-v3'
}
elseif ($parakeetLeaf -eq 'parakeet-ultra') {
    'parakeet-ultra'
}
elseif (Test-Path -LiteralPath (Join-Path $ParakeetSourceDirectory 'encoder-model.onnx') -PathType Leaf) {
    'parakeet-tdt-0.6b-v3'
}
elseif ((Test-Path -LiteralPath $parakeetInt8EncoderPath -PathType Leaf) -and
    ((Get-FileHash -LiteralPath $parakeetInt8EncoderPath -Algorithm SHA256).Hash -eq $ultraEncoderSha256)) {
    'parakeet-ultra'
}
else {
    'parakeet-tdt-0.6b-v3'
}

Write-Host 'Provisioning Parakeet final-transcription files...'
Copy-DirectoryContents `
    -Source $ParakeetSourceDirectory `
    -Destination (Join-Path $modelsDirectory $parakeetTargetId)

Write-Host 'Provisioning Whisper final-transcription files...'
Copy-DirectoryContents `
    -Source $WhisperSourceDirectory `
    -Destination (Join-Path $modelsDirectory 'whisper-large-v3-turbo')

Write-Host 'Provisioning Whisper Live Preview files...'
Copy-DirectoryContents `
    -Source $PreviewSourceDirectory `
    -Destination (Join-Path $modelsDirectory 'whisper-small')

$llamaDestination = Join-Path $runtimeDirectory 'llama.cpp'
New-Item -ItemType Directory -Force -Path $llamaDestination | Out-Null
$llamaFiles = Get-ChildItem -LiteralPath $LlamaRuntimeSourceDirectory -File | Where-Object {
    $_.Extension -eq '.dll' -or
    $_.Name -eq 'llama-server.exe' -or
    $_.Name -like 'LICENSE*'
}
if (@($llamaFiles | Where-Object Name -eq 'llama-server.exe').Count -ne 1) {
    throw 'The llama.cpp founder runtime does not contain exactly one llama-server.exe.'
}
Write-Host 'Provisioning the founder-local llama.cpp runtime...'
$llamaFiles | Copy-Item -Destination $llamaDestination -Force

$egOneProvisioned = $false
if (-not [string]::IsNullOrWhiteSpace($EgOneModelPath)) {
    $EgOneModelPath = [IO.Path]::GetFullPath($EgOneModelPath)
    if (-not (Test-Path -LiteralPath $EgOneModelPath -PathType Leaf)) {
        throw "The founder-local EG-1 model was not found: $EgOneModelPath"
    }

    $egOneDirectory = Join-Path $modelsDirectory 'eg-1'
    New-Item -ItemType Directory -Force -Path $egOneDirectory | Out-Null
    Write-Host 'Provisioning the development-only founder EG-1 model...'
    Copy-Item -LiteralPath $EgOneModelPath -Destination (Join-Path $egOneDirectory 'active.gguf') -Force
    $egOneProvisioned = $true
}

$requiredModelFiles = @(
    (Join-Path $modelsDirectory "$parakeetTargetId\encoder-model.int8.onnx"),
    (Join-Path $modelsDirectory 'whisper-large-v3-turbo\ggml-large-v3-turbo-q5_0.bin'),
    (Join-Path $modelsDirectory 'whisper-large-v3-turbo\ggml-large-v3-turbo.bin'),
    (Join-Path $modelsDirectory 'whisper-small\ggml-small-q5_1.bin'),
    (Join-Path $llamaDestination 'llama-server.exe')
)
if (Test-Path -LiteralPath (Join-Path $ParakeetSourceDirectory 'encoder-model.onnx') -PathType Leaf) {
    $requiredModelFiles += (Join-Path $modelsDirectory "$parakeetTargetId\encoder-model.onnx")
}
if (@($requiredModelFiles | Where-Object { -not (Test-Path -LiteralPath $_ -PathType Leaf) }).Count -gt 0) {
    throw 'Founder-local provisioning completed with one or more required runtime files missing.'
}
if ($egOneProvisioned -and
    -not (Test-Path -LiteralPath (Join-Path $modelsDirectory 'eg-1\active.gguf') -PathType Leaf)) {
    throw 'Founder-local EG-1 provisioning completed without active.gguf.'
}
$receipt = [ordered]@{
    schemaVersion = 1
    preparedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    channel = 'founder'
    parakeet = $true
    whisper = $true
    livePreview = $true
    egOneDevelopmentModel = $egOneProvisioned
}
$receiptPath = Join-Path $DataDirectory 'founder-local-provisioning.json'
$receipt | ConvertTo-Json | Set-Content -LiteralPath $receiptPath -Encoding utf8

Write-Host "Founder-local runtime is ready at $DataDirectory"
Write-Output $receiptPath
