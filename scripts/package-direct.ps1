<#
Builds the direct-download installer (one Setup.exe) for EnviousWispr. Ref #42.

  powershell -ExecutionPolicy Bypass -File scripts/package-direct.ps1 -Version 0.19.1-beta.1

THREE KINDS OF INSTALLER, named so they cannot be confused:
  no switch                            ...-Setup-UNSIGNED.exe  Windows SmartScreen warns. Named testers only.
  -SigningMetadata <file>              ...-Setup-INTERNAL.exe  Signed, carries no reporting keys, stays with us.
  -SigningMetadata <file> -Public      ...-Setup.exe           Signed, carries both reporting keys, for download.
The release workflow (.github/workflows/release.yml) makes the signed ones.

ONE PACKAGE ID FOR TESTS AND RELEASES. Running a newer installer replaces the installed copy, so a tester
moves to the public version without reinstalling. The person's data lives in another folder and is not
touched by installing, updating, or uninstalling.
#>
param(
    # The version people see, for example 0.19.1-beta.1.
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$')]
    [string]$Version,

    [string]$OutputDirectory,

    # Optional explicit directory containing llama-server.exe and its DLL dependencies. Unsigned builds only:
    # a signed build always takes the pinned download.
    [string]$LlamaRuntimeDirectory,

    # The Azure signing metadata file. Signs every program file and Setup.exe; needs an Azure CLI sign-in.
    [string]$SigningMetadata,

    # The build other people download. Needs -SigningMetadata and both reporting keys.
    [switch]$Public,

    # Also leave a copy of the packaging tool's output folder here (the .nupkg and Setup.exe), for checks.
    [string]$KeepPackageDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src\Production\EnviousWispr.App\EnviousWispr.App.csproj'
$packageId = 'EnviousLabs.EnviousWispr'
$channel = 'win-x64'

. (Join-Path $PSScriptRoot 'packaging-common.ps1')

# Everything that can be refused without a build is refused here.
if ($Public -and [string]::IsNullOrWhiteSpace($SigningMetadata)) {
    throw '-Public needs -SigningMetadata: a public download is always signed.'
}
if ($Public -and $Version.Contains('-')) {
    throw "-Public refuses a prerelease version ($Version). Use a plain x.y.z version."
}
$signingArguments = @()
if ($PSBoundParameters.ContainsKey('SigningMetadata')) {
    if ([string]::IsNullOrWhiteSpace($SigningMetadata) -or -not (Test-Path -LiteralPath $SigningMetadata -PathType Leaf)) {
        throw "The signing metadata file does not exist: '$SigningMetadata'"
    }
    $signingArguments = @('--azureTrustedSignFile', (Resolve-Path -LiteralPath $SigningMetadata).ProviderPath)
}
$signed = $signingArguments.Count -gt 0
if ($signed -and -not [string]::IsNullOrWhiteSpace($LlamaRuntimeDirectory)) {
    throw 'A signed build takes the pinned llama.cpp download. Remove -LlamaRuntimeDirectory.'
}
if ($Public) {
    & powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'scripts\validate-artifact-license-inventory.ps1') -RequireApproved
    if ($LASTEXITCODE -ne 0) {
        throw 'A public build needs every licence approved.'
    }
}
if (-not [string]::IsNullOrWhiteSpace($KeepPackageDirectory)) {
    $KeepPackageDirectory = [IO.Path]::GetFullPath($KeepPackageDirectory)
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot 'dist\windows\direct'
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)

$dotnet10 = Resolve-DotNet10
$resolvedLlamaDirectory = if ($signed) {
    & (Join-Path $PSScriptRoot 'fetch-llama-runtime.ps1')
}
else {
    Resolve-LlamaRuntimeDirectory -ExplicitDirectory $LlamaRuntimeDirectory
}
$resolvedTranscribeDirectory = & (Join-Path $PSScriptRoot 'fetch-transcribe-runtime.ps1')
$resolvedSpeakerModelDirectory = & (Join-Path $PSScriptRoot 'fetch-speaker-model.ps1')
$scratchRoot = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) "EnviousWisprDirect-$([Guid]::NewGuid().ToString('N'))"))
$publishDirectory = Join-Path $scratchRoot 'publish'
$packageDirectory = Join-Path $scratchRoot 'package'
New-Item -ItemType Directory -Force -Path $publishDirectory, $packageDirectory | Out-Null

Push-Location $repoRoot
try {
    & $dotnet10 publish $project `
        -c Release `
        -r win-x64 `
        --self-contained true `
        --nologo `
        '-p:Platform=x64' `
        "-p:Version=$Version" `
        '-p:EnviousWisprInstallOrigin=direct' `
        "-p:EnviousWisprLlamaRuntimeDir=$resolvedLlamaDirectory" `
        "-p:EnviousWisprTranscribeRuntimeDir=$resolvedTranscribeDirectory" `
        "-p:EnviousWisprSpeakerModelDir=$resolvedSpeakerModelDirectory" `
        -o $publishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw 'Self-contained publish failed.'
    }

    $requiredFiles = @(
        'EnviousWispr.App.exe',
        'EnviousWispr.App.dll',
        'EnviousWispr.App.pri',
        'App.xbf',
        'MainWindow.xbf',
        'EnviousWispr.RuntimeWorker.exe',
        'EnviousWispr.RuntimeWorker.dll',
        'coreclr.dll',
        'hostfxr.dll',
        'Microsoft.ui.xaml.dll',
        'Velopack.dll',
        'UIAutomationClient.dll',
        'WindowsBase.dll',
        'licenses\LICENSE-GPLv3.txt',
        'licenses\THIRD-PARTY-NOTICES.md',
        'PhoneNumbers.dll',
        'licenses\libphonenumber-LICENSE.txt',
        'runtime\llama-server.exe',
        'runtime\llama.dll',
        'runtime\ggml.dll',
        'runtime\LICENSE-llama.cpp',
        'runtime\LICENSE-LLVM-OpenMP',
        'runtimes\transcribe\transcribe.dll',
        'runtimes\transcribe\ggml-vulkan.dll',
        'runtimes\transcribe\licenses\LICENSE',
        'runtimes\transcribe\licenses\unicode\LICENSE',
        'speech-check\silero_vad.onnx',
        'speech-check\LICENSE.txt',
        'speaker-model\Nemotron-3-Diarization-Q8_0.gguf',
        'speaker-model\LICENSE',
        'speaker-model\NOTICE',
        'small-models\dictionary-dj1.onnx',
        'small-models\dictionary-dj1.pieces.unigram',
        'small-models\dictionary-dj1.words.bin',
        'licenses\dictionary-model-LICENSE.txt',
        'licenses\S1-MINI-LICENSE.txt',
        'licenses\S1-MINI-NOTICE.txt',
        'licenses\EG-M-MODEL-LICENSE.txt'
    )
    $missing = @($requiredFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $publishDirectory $_) -PathType Leaf) })
    if ($missing.Count -gt 0) {
        throw "The installer payload is missing required files: $($missing -join ', ')"
    }

    Assert-NoBundledCuda -Paths @(Get-ChildItem -LiteralPath $publishDirectory -Recurse -File | ForEach-Object { $_.Name })
    Assert-NoForeignNatives -Paths @(Get-ChildItem -LiteralPath $publishDirectory -Recurse -File | ForEach-Object { $_.FullName.Substring($publishDirectory.Length + 1) })
    Assert-ShippedSymbols -Directory $publishDirectory

    $appAssembly = Join-Path $publishDirectory 'EnviousWispr.App.dll'
    if ($Public) {
        Assert-ReportingKeys -AssemblyPath $appAssembly
    }
    elseif ($signed) {
        $keys = Get-ReportingKeyState -AssemblyPath $appAssembly
        if ($keys.UsageKey -ne 'no' -or $keys.CrashAddress -ne 'no') {
            throw 'An internal signed build must send nothing, and a reporting key is inside this one. Clear EnviousWisprPostHogApiKey and EnviousWisprSentryDsn in the environment of this command, or add -Public.'
        }
    }

    # Both helper programs must start from the payload alone. The worker answers 2 when it is given no work.
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & (Join-Path $publishDirectory 'EnviousWispr.RuntimeWorker.exe') 2>&1 | Out-Null
        $workerExitCode = $LASTEXITCODE
        & (Join-Path $publishDirectory 'runtime\llama-server.exe') --version 2>&1 | Out-Null
        $llamaExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousPreference
    }
    if ($workerExitCode -ne 2) {
        throw "The runtime worker could not start from the installer payload (exit $workerExitCode)."
    }
    if ($llamaExitCode -ne 0) {
        throw "runtime\llama-server.exe could not start from the installer payload (exit $llamaExitCode)."
    }

    & $dotnet10 tool restore
    if ($LASTEXITCODE -ne 0) {
        throw 'The Velopack packaging tool could not be restored.'
    }

    # win11: Setup refuses an older Windows (Velopack reads 11 as build 22000, the product's minimum).
    # vcredist144: speech recognition and EG-1 are native code that needs the Microsoft Visual C++ runtime,
    # which a new PC does not have. Setup downloads it from Microsoft when it is missing or older than 14.40;
    # vcredist143 would accept 14.30, which those libraries can crash on.
    $brand = Join-Path $publishDirectory 'Assets\Brand'
    & $dotnet10 tool run vpk -- pack `
        --packId $packageId `
        --packVersion $Version `
        --packDir $publishDirectory `
        --mainExe 'EnviousWispr.App.exe' `
        --packTitle 'EnviousWispr' `
        --packAuthors 'Envious Labs LLC' `
        --icon (Join-Path $brand 'EnviousWispr.ico') `
        --splashImage (Join-Path $brand 'EnviousWisprAppIcon.png') `
        --framework 'vcredist144-x64' `
        --shortcuts 'StartMenuRoot' `
        --channel $channel `
        --runtime 'win11-x64' `
        --noPortable `
        --outputDir $packageDirectory `
        @signingArguments
    if ($LASTEXITCODE -ne 0) {
        throw 'Velopack packaging failed.'
    }

    $setups = @(Get-ChildItem -LiteralPath $packageDirectory -Filter '*-Setup.exe' -File)
    if ($setups.Count -ne 1) {
        throw "Expected exactly one Setup.exe, found $($setups.Count)."
    }

    # The packaging tool only warns when it signs nothing, so a signed build is checked before it is handed out.
    if ($signed) {
        & (Join-Path $PSScriptRoot 'check-signatures.ps1') -PackageDirectory $packageDirectory -SetupPath $setups[0].FullName
    }

    if (-not [string]::IsNullOrWhiteSpace($KeepPackageDirectory)) {
        New-Item -ItemType Directory -Force -Path $KeepPackageDirectory | Out-Null
        Copy-Item -Path (Join-Path $packageDirectory '*') -Destination $KeepPackageDirectory -Recurse -Force
    }

    $suffix = if ($Public) { '' } elseif ($signed) { '-INTERNAL' } else { '-UNSIGNED' }
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $destination = Join-Path $OutputDirectory "EnviousWispr-$Version-Setup$suffix.exe"
    Copy-Item -LiteralPath $setups[0].FullName -Destination $destination -Force

    Write-Host "Installer: $destination"
    Write-Host ("Size: {0:N0} MB" -f ((Get-Item -LiteralPath $destination).Length / 1MB))
    Write-Host "SHA-256: $((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash)"
    if ($Public) {
        Write-Host 'PUBLIC: signed, with both reporting keys. Publish only after the release checklist passes.'
    }
    elseif ($signed) {
        Write-Host 'INTERNAL: signed, sends no reports. It stays with us. Do not publish this file.'
    }
    else {
        Write-Host 'UNSIGNED: for named testers only. Do not publish this file.'
    }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $scratchRoot -Recurse -Force -ErrorAction SilentlyContinue
}
