<#
.SYNOPSIS
  Refuses a direct-download package that is not signed the way a release must be. Ref #42.

.DESCRIPTION
  The packaging tool only warns when it signs nothing, so this looks at the finished files.

  Every .exe and .dll inside the package, and Setup.exe, must have a valid Windows signature. Setup.exe,
  Update.exe (stored in the package as Squirrel.exe), the start stub and every file whose name starts with
  EnviousWispr must also be signed by Envious Labs and carry a timestamp. Certificates last three days, so the
  publisher is recognised by its permanent ID in the certificate and never by a thumbprint.

  Every failure is listed in one message. Each line starts with its kind: NOT SIGNED, BAD SIGNATURE,
  NOT OUR PUBLISHER, NO TIMESTAMP, VERSION or MISSING.
#>
param(
    # The folder the packaging tool wrote, holding the full .nupkg (a zip).
    [Parameter(Mandatory = $true)]
    [string]$PackageDirectory,

    [Parameter(Mandatory = $true)]
    [string]$SetupPath
)

$ErrorActionPreference = 'Stop'

# The Envious Labs publisher ID. It is public: it is inside every signature.
$publisherId = '1.3.6.1.4.1.311.97.442094287.370325647.157228167.873663346'

$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*-full.nupkg' -File)
if ($packages.Count -ne 1) {
    throw "MISSING: expected exactly one full .nupkg in $PackageDirectory, found $($packages.Count)."
}
if (-not (Test-Path -LiteralPath $SetupPath -PathType Leaf)) {
    throw "MISSING: no Setup.exe at $SetupPath."
}
$SetupPath = (Resolve-Path -LiteralPath $SetupPath).ProviderPath

$failures = New-Object System.Collections.Generic.List[string]
$checked = 0
$ours = 0

function Test-Signature([string]$path, [string]$label, [bool]$mustBeOurs) {
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ("$($signature.Status)" -eq 'NotSigned') {
        $failures.Add("NOT SIGNED: $label")
        return
    }
    if ("$($signature.Status)" -ne 'Valid') {
        $failures.Add("BAD SIGNATURE: $label (status $($signature.Status))")
        return
    }
    if (-not $mustBeOurs) {
        return
    }
    $usages = @()
    foreach ($extension in $signature.SignerCertificate.Extensions) {
        if ($extension -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]) {
            foreach ($usage in $extension.EnhancedKeyUsages) {
                $usages += $usage.Value
            }
        }
    }
    if ($usages -cnotcontains $publisherId) {
        $failures.Add("NOT OUR PUBLISHER: $label (signed by $($signature.SignerCertificate.Subject))")
    }
    if ($null -eq $signature.TimeStamperCertificate) {
        $failures.Add("NO TIMESTAMP: $label")
    }
}

$unpack = Join-Path ([IO.Path]::GetTempPath()) "ew-sig-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($packages[0].FullName, $unpack)
    $unpack = (Get-Item -LiteralPath $unpack).FullName

    $programs = @(Get-ChildItem -LiteralPath $unpack -Recurse -File | Where-Object { $_.Extension -eq '.exe' -or $_.Extension -eq '.dll' })
    if ($programs.Count -eq 0) {
        $failures.Add('MISSING: the package holds no .exe or .dll file.')
    }
    foreach ($required in @('Squirrel.exe', '*_ExecutionStub.exe', 'EnviousWispr.App.exe', 'EnviousWispr.App.dll')) {
        if (@($programs | Where-Object { $_.Name -like $required }).Count -eq 0) {
            $failures.Add("MISSING: the package holds no $required.")
        }
    }
    foreach ($program in $programs) {
        $name = $program.Name
        $mustBeOurs = $name -eq 'Squirrel.exe' -or $name -like '*_ExecutionStub.exe' -or $name -like 'EnviousWispr*'
        Test-Signature -path $program.FullName -label $program.FullName.Substring($unpack.Length + 1) -mustBeOurs $mustBeOurs
        $checked++
        if ($mustBeOurs) { $ours++ }
    }

    Test-Signature -path $SetupPath -label 'Setup.exe' -mustBeOurs $true
    $checked++
    $ours++

    $nuspecs = @(Get-ChildItem -LiteralPath $unpack -Filter '*.nuspec' -File)
    if ($nuspecs.Count -ne 1) {
        $failures.Add("MISSING: expected one .nuspec in the package, found $($nuspecs.Count).")
    }
    else {
        [xml]$nuspec = Get-Content -LiteralPath $nuspecs[0].FullName -Raw -Encoding UTF8
        $packageVersion = "$($nuspec.package.metadata.version)".Trim()
        $setupVersion = "$([Diagnostics.FileVersionInfo]::GetVersionInfo($SetupPath).ProductVersion)".Trim([char[]]@(0, 32))
        if ($packageVersion -eq '' -or $setupVersion -cne $packageVersion) {
            $failures.Add("VERSION: Setup.exe says '$setupVersion', the package says '$packageVersion'.")
        }
    }
}
finally {
    Remove-Item -LiteralPath $unpack -Recurse -Force -ErrorAction SilentlyContinue
}

$summary = "Checked $checked files, $ours of which must be signed by Envious Labs."
Write-Host $summary
if ($failures.Count -gt 0) {
    throw "Signature check refused the package ($($failures.Count) failures). $summary`n$($failures -join "`n")"
}
Write-Host 'Signature check passed.'
