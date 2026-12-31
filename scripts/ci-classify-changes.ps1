<#
.SYNOPSIS
  Says which parts of the pull request check this change needs.

.DESCRIPTION
  Every job in .github/workflows/ci.yml runs this on the same commit, does its part or ends at once, and
  publishes `decision`. The required `build-and-test` job is red unless all of them decided the same, so
  a job that read the change wrongly cannot pass as "my part was not needed" (#638).
#>
param([Parameter(Mandatory = $true)][string]$BaseRef)

$ErrorActionPreference = 'Stop'
$mergeBase = & git merge-base $BaseRef HEAD 2>$null
$files = @()
if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($mergeBase)) {
    $files = @(& git diff --name-only "$($mergeBase.Trim())..HEAD" | ForEach-Object { ($_ -replace '\\', '/').Trim() } | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0) { $files = @() }
}

if ($files.Count -eq 0) {
    Write-Host 'Change list could not be determined; running full cloud gate.'
    $needsBuild = $true
    $needsStorePackage = $true
    $needsLegacyProof = $true
    $needsManifests = $true
}
else {
    $docsOnlyPattern = '^(docs/.*\.md|notes/.*|\.github/pull_request_template\.md|(README|PRIVACY|SECURITY|SUPPORT)\.md)$'
    $storePattern = '(?i)(^|/)(Package\.appxmanifest|app\.manifest|NuGet\.Config|packages\.lock\.json|global\.json)$|\.(csproj|props|targets)$|^scripts/(package-store|package-direct|packaging-common|check-shipped-symbols|generate-third-party-notices|fetch-transcribe-runtime|fetch-llama-runtime|fetch-speaker-model|check-signatures|ci-llama-fixture|ci-classify-changes)\.ps1$|^scripts/transcribe-runtime[^/]*$|^scripts/llama-runtime[^/]*$|^scripts/speaker-model[^/]*$|^src/Production/EnviousWispr\.LLM/SmallModels/Files/|^\.config/dotnet-tools\.json$|^THIRD-PARTY-NOTICES\.md$|^\.github/workflows/(ci|release)\.yml$|^src/Production/EnviousWispr\.App/Assets/'
    $legacyPattern = '(?i)^src/EnviousWispr(\.Smoke|\.Tests)?/|^(src/)?(Directory\.[^/]*\.(props|targets)|NuGet\.Config|global\.json|\.editorconfig)$|^scripts/validate\.ps1$'
    $manifestPattern = '^models/manifests/|^tools/model-manifest/'

    $needsBuild = (@($files | Where-Object { $_ -notmatch $docsOnlyPattern }).Count -gt 0)
    $needsStorePackage = (@($files | Where-Object { $_ -match $storePattern }).Count -gt 0)
    $needsLegacyProof = (@($files | Where-Object { $_ -match $legacyPattern }).Count -gt 0)
    $needsManifests = (@($files | Where-Object { $_ -match $manifestPattern }).Count -gt 0)
}

$values = [ordered]@{
    needs_build         = $needsBuild
    needs_store_package = $needsBuild -and $needsStorePackage
    needs_legacy_proof  = $needsLegacyProof
    needs_manifests     = $needsManifests
}
$lines = foreach ($name in $values.Keys) { "$name=$($values[$name].ToString().ToLowerInvariant())" }
$lines = @($lines) + "decision=$(@($lines) -join ' ')"
$lines | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
Write-Host "Changed files: $($files.Count) | $(@($lines)[-1])"
