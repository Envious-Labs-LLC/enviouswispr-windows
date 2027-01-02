param(
    [switch]$RequireApproved
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$inventoryPath = Join-Path $repoRoot 'docs\distribution\artifact-license-inventory.json'

function Require-ExactProperties(
    [string]$label,
    [object]$value,
    [string[]]$expected)
{
    $actual = @($value.PSObject.Properties.Name | Sort-Object)
    $wanted = @($expected | Sort-Object)
    if (Compare-Object -ReferenceObject $wanted -DifferenceObject $actual)
    {
        throw "$label has unexpected or missing properties."
    }
}

if (-not (Test-Path -LiteralPath $inventoryPath -PathType Leaf))
{
    throw 'The model/native artifact license inventory is missing.'
}

$inventory = Get-Content -LiteralPath $inventoryPath -Raw |
    ConvertFrom-Json -ErrorAction Stop
Require-ExactProperties 'Artifact inventory' $inventory @(
    'schemaVersion',
    'evidenceObservedAt',
    'artifacts')
$evidenceObservedAt = [DateTimeOffset]::MinValue
if ($inventory.schemaVersion -ne 1 -or
    -not [DateTimeOffset]::TryParse(
        [string]$inventory.evidenceObservedAt,
        [ref]$evidenceObservedAt))
{
    throw 'The artifact inventory schema or evidence date is invalid.'
}

$requiredIds = @(
    'parakeet-final-model',
    'whisper-final-model',
    'whisper-preview-model',
    'eg1-model',
    's1-mini-model',
    'egm-model',
    'llama-server-windows',
    'transcribe-cpp-windows',
    'cohere-transcribe-models',
    'silero-vad-speech-check',
    'speaker-model',
    'dictionary-model',
    'nvidia-cuda-runtime',
    'nvidia-cudnn-runtime',
    'minds14-public-uat-fixtures',
    'british-spelling-table',
    'ordinary-english-words',
    'spoken-number-words',
    'phone-number-data',
    'seam-casing-hunspell-dictionaries',
    'seam-casing-and-langid-models')
$expectedEvidence = @{
    'parakeet-final-model' = @(
        'CC-BY-4.0',
        'https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3')
    'whisper-final-model' = @(
        'MIT',
        'https://github.com/openai/whisper/blob/main/LICENSE')
    'whisper-preview-model' = @(
        'MIT',
        'https://github.com/openai/whisper/blob/main/LICENSE')
    'eg1-model' = @(
        'Apache-2.0 AND LicenseRef-EG-1-Community-Model-1.0',
        'https://models.enviouswispr.com/eg1/EG-1-MODEL-LICENSE.txt')
    's1-mini-model' = @(
        'Apache-2.0 AND LicenseRef-S1-mini-naming-term',
        'https://huggingface.co/superwhisper/s1-mini-GGUF/blob/34add00a48a2e5d24e5a4ee5405a99620a3a240c/LICENSE')
    'egm-model' = @(
        'Apache-2.0',
        'https://models.enviouswispr.com/egm/EG-M-MODEL-LICENSE.txt')
    'llama-server-windows' = @(
        'MIT',
        'https://github.com/ggml-org/llama.cpp/blob/master/LICENSE')
    'transcribe-cpp-windows' = @(
        'MIT',
        'https://github.com/saurabhav88/transcribe.cpp/blob/ew-547-win-v0.6.0.1/LICENSE')
    'cohere-transcribe-models' = @(
        'Apache-2.0',
        'https://www.apache.org/licenses/LICENSE-2.0')
    'speaker-model' = @(
        'OpenMDW-1.1',
        'https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf/blob/dfb4385f5adcd8a108821404b787dbf3835b4590/LICENSE')
    'silero-vad-speech-check' = @(
        'MIT',
        'https://github.com/snakers4/silero-vad/blob/v6.0/LICENSE')
    'dictionary-model' = @(
        'MIT AND CC-BY-SA-4.0',
        'https://huggingface.co/intfloat/multilingual-e5-small')
    'nvidia-cuda-runtime' = @(
        'LicenseRef-NVIDIA-CUDA-EULA',
        'https://docs.nvidia.com/cuda/eula/')
    'nvidia-cudnn-runtime' = @(
        'LicenseRef-NVIDIA-cuDNN-SLA',
        'https://docs.nvidia.com/deeplearning/cudnn/backend/latest/reference/eula.html')
    'minds14-public-uat-fixtures' = @(
        'CC-BY-4.0',
        'https://huggingface.co/datasets/PolyAI/minds14/tree/40ce77cb32a384e4d50a568e1ec39ac804019d33')
    'british-spelling-table' = @(
        'LicenseRef-VarCon',
        'https://wordlist.aspell.net/varcon/')
    'spoken-number-words' = @(
        'Unicode-3.0 AND Apache-2.0',
        'https://github.com/NVIDIA/NeMo-text-processing')
    'phone-number-data' = @(
        'Apache-2.0',
        'https://github.com/google/libphonenumber')
    'ordinary-english-words' = @(
        'LicenseRef-SCOWL',
        'https://wordlist.aspell.net/')
    'seam-casing-hunspell-dictionaries' = @(
        'MULTI-PERMISSIVE-GPL3-COMPATIBLE-LGPL-2.1-DA-FLAGGED',
        'https://github.com/wooorm/dictionaries')
    'seam-casing-and-langid-models' = @(
        'CC-BY-4.0 AND CC-BY-SA-4.0 AND CC-BY-NC-SA-3.0 AND CC-BY-NC-SA-4.0',
        'https://universaldependencies.org/')
}
$artifacts = @($inventory.artifacts)
$artifactIdDifference = @(Compare-Object `
    -ReferenceObject @($requiredIds | Sort-Object) `
    -DifferenceObject @($artifacts.id | Sort-Object))
if ($artifacts.Count -ne $requiredIds.Count -or
    $artifactIdDifference.Count -ne 0)
{
    throw 'The artifact inventory does not contain the exact required artifact set.'
}

# An approval covers one build. The record must name the exact archive a package takes, so a new pin needs a new
# record and a new approval.
$pins = @{
    'llama-server-windows' = 'llama-runtime.json'
    'transcribe-cpp-windows' = 'transcribe-runtime.json'
    'speaker-model' = 'speaker-model.json'
}
foreach ($id in $pins.Keys)
{
    $pin = Get-Content -LiteralPath (Join-Path $PSScriptRoot $pins[$id]) -Raw |
        ConvertFrom-Json -ErrorAction Stop
    if ([string]$pin.sha256 -cnotmatch '\A[0-9a-f]{64}\z')
    {
        throw "scripts/$($pins[$id]) has no valid SHA-256."
    }
    $record = @($artifacts | Where-Object { $_.id -ceq $id })
    if ($record.Count -ne 1 -or -not ([string]$record[0].sourceRevision).Contains([string]$pin.sha256))
    {
        throw "Artifact $id does not name the archive that scripts/$($pins[$id]) downloads. Update the record and ask for approval again."
    }
}

$pending = [System.Collections.Generic.List[string]]::new()
foreach ($artifact in $artifacts)
{
    $fields = @(
        'id',
        'artifactClass',
        'plannedPayload',
        'upstreamIdentity',
        'observedLicense',
        'sourceUrl',
        'sourceRevision',
        'shipDisposition',
        'approvedBy',
        'approvedAt',
        'openRequirements')
    if ($artifact.id -ceq 'eg1-model')
    {
        $fields += 'baseLicenseUrls'
        $expectedBaseLicenses = @(
            'https://huggingface.co/Qwen/Qwen3.5-4B/blob/851bf6e806efd8d0a36b00ddf55e13ccb7b8cd0a/LICENSE',
            'https://huggingface.co/Qwen/Qwen3.5-2B/blob/15852e8c16360a2fea060d615a32b45270f8a8fc/LICENSE',
            'https://huggingface.co/Qwen/Qwen3.5-0.8B/blob/2fc06364715b967f1860aea9cf38778875588b17/LICENSE')
        if ($artifact.baseLicenseUrls -isnot [array] -or
            $artifact.baseLicenseUrls.Count -ne $expectedBaseLicenses.Count -or
            (Compare-Object $expectedBaseLicenses $artifact.baseLicenseUrls -CaseSensitive))
        {
            throw 'EG-1 must retain the reviewed license URL for each of its three base models.'
        }
    }
    Require-ExactProperties "Artifact $($artifact.id)" $artifact $fields

    foreach ($field in @(
        'id',
        'artifactClass',
        'plannedPayload',
        'upstreamIdentity',
        'observedLicense',
        'sourceRevision'))
    {
        if ([string]::IsNullOrWhiteSpace([string]$artifact.$field))
        {
            throw "Artifact $($artifact.id) has an empty $field."
        }
    }

    $source = $null
    if (-not [Uri]::TryCreate([string]$artifact.sourceUrl, [UriKind]::Absolute, [ref]$source) -or
        $source.Scheme -ne [Uri]::UriSchemeHttps)
    {
        throw "Artifact $($artifact.id) has an invalid source URL."
    }

    $expected = $expectedEvidence[[string]$artifact.id]
    if ($artifact.observedLicense -cne $expected[0] -or
        $artifact.sourceUrl -cne $expected[1])
    {
        throw "Artifact $($artifact.id) does not match its reviewed upstream evidence."
    }

    if ($artifact.artifactClass -notin @('model', 'native-runtime', 'test-data', 'data'))
    {
        throw "Artifact $($artifact.id) has an unsupported artifact class."
    }

    if ($artifact.shipDisposition -notin @('pending-review', 'approved-to-ship'))
    {
        throw "Artifact $($artifact.id) has an unsupported ship disposition."
    }

    $requirements = @($artifact.openRequirements)
    if (@($requirements | Where-Object {
                [string]::IsNullOrWhiteSpace([string]$_) -or
                ([string]$_).Length -gt 300
            }).Count -gt 0)
    {
        throw "Artifact $($artifact.id) has an invalid open requirement."
    }
    $approved = $artifact.shipDisposition -eq 'approved-to-ship'
    if ($approved)
    {
        $approvedAt = [DateTimeOffset]::MinValue
        if ($requirements.Count -ne 0 -or
            [string]::IsNullOrWhiteSpace([string]$artifact.approvedBy) -or
            -not [DateTimeOffset]::TryParse([string]$artifact.approvedAt, [ref]$approvedAt) -or
            $artifact.sourceRevision -eq 'PENDING' -or
            $artifact.observedLicense -match 'PENDING|UNKNOWN')
        {
            throw "Artifact $($artifact.id) has an incomplete approval record."
        }
    }
    else
    {
        if ($requirements.Count -eq 0 -or
            $null -ne $artifact.approvedBy -or
            $null -ne $artifact.approvedAt)
        {
            throw "Artifact $($artifact.id) has an inconsistent pending record."
        }
        $pending.Add([string]$artifact.id)
    }
}

if ($RequireApproved -and $pending.Count -gt 0)
{
    throw "Artifact license approval is incomplete: $($pending -join ', ')"
}

Write-Host "Artifact license inventory validated: $($artifacts.Count) records, $($pending.Count) pending approval."
