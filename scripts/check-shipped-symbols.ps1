#Requires -Version 7.0
<#
.SYNOPSIS
  Refuses a package whose EnviousWispr assemblies lack their symbols, or name a folder of the PC that built it.
.DESCRIPTION
  The symbols travel compressed inside each assembly, so a search of the package's bytes cannot see into them.
  This opens them: every source file name, every embedded source, the source link table, and the symbol file
  path in the assembly header. PowerShell 7, because Windows PowerShell cannot read symbols. Ref #50.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Directory
)

$ErrorActionPreference = 'Stop'

# Slashes are made alike first, so no spelling of a path slips past.
function ConvertTo-PlainPath([string]$Text) { $Text.Replace('/', '\') -replace '\\{2,}', '\' }

# The folders of this PC that a build reads from.
$buildFolders = @((Split-Path -Parent $PSScriptRoot), $env:USERPROFILE) |
    Where-Object { $_ } |
    ForEach-Object { (ConvertTo-PlainPath $_).TrimEnd('\') + '\' }

function Test-NamesBuildFolder([string]$Text) {
    $plain = ConvertTo-PlainPath $Text
    foreach ($folder in $buildFolders) {
        if ($plain.Contains($folder, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Read-BlobText([byte[]]$Bytes, [bool]$IsEmbeddedSource) {
    $content = [IO.MemoryStream]::new($Bytes)
    if ($IsEmbeddedSource) {
        # An embedded source is its unpacked size (0 when stored as is), then the text.
        $content.Position = 4
        if ([BitConverter]::ToInt32($Bytes, 0) -ne 0) {
            $content = [IO.Compression.DeflateStream]::new($content, [IO.Compression.CompressionMode]::Decompress)
        }
    }
    return [IO.StreamReader]::new($content, [Text.Encoding]::UTF8, $true).ReadToEnd()
}

$embeddedSource = [Guid]'0E8A571B-6926-466E-B4AD-8AB04611F5FE'
$assemblies = @(Get-ChildItem -LiteralPath $Directory -Filter 'EnviousWispr*.dll' -File)
if ($assemblies.Count -eq 0) {
    Write-Host "No EnviousWispr assembly was found to check in $Directory."
    exit 1
}

$withoutSymbols = @()
$namingFolder = @()
foreach ($assembly in $assemblies) {
    $pe = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($assembly.FullName))
    try {
        $hasSymbols = $false
        $where = $null
        foreach ($entry in $pe.ReadDebugDirectory()) {
            if ($entry.Type -eq 'CodeView' -and (Test-NamesBuildFolder $pe.ReadCodeViewDebugDirectoryData($entry).Path)) {
                $where = 'the assembly header'
            }
            if ($entry.Type -ne 'EmbeddedPortablePdb') { continue }
            $hasSymbols = $true
            $provider = $pe.ReadEmbeddedPortablePdbDebugDirectoryData($entry)
            try {
                $symbols = $provider.GetMetadataReader()
                foreach ($handle in $symbols.Documents) {
                    $name = $symbols.GetString($symbols.GetDocument($handle).Name)
                    if (-not $where -and (Test-NamesBuildFolder $name)) { $where = "a source file name" }
                }
                foreach ($handle in $symbols.CustomDebugInformation) {
                    if ($where) { break }
                    $information = $symbols.GetCustomDebugInformation($handle)
                    $isSource = $symbols.GetGuid($information.Kind) -eq $embeddedSource
                    if (Test-NamesBuildFolder (Read-BlobText $symbols.GetBlobBytes($information.Value) $isSource)) {
                        $where = if ($isSource) { 'an embedded source' } else { 'the debug information' }
                    }
                }
            }
            finally {
                $provider.Dispose()
            }
        }
        if (-not $hasSymbols) { $withoutSymbols += $assembly.Name }
        if ($where) { $namingFolder += "$($assembly.Name) ($where)" }
    }
    finally {
        $pe.Dispose()
    }
}

$settings = 'DebugType, ContinuousIntegrationBuild and EmbedUntrackedSources in src/Production/Directory.Build.props'
if ($namingFolder) {
    Write-Host "A folder of this PC is named in: $($namingFolder -join ', '). Build from a git clone or worktree (a downloaded source archive maps nothing), and keep $settings."
    exit 1
}
if ($withoutSymbols) {
    Write-Host "No symbols inside: $($withoutSymbols -join ', '). Keep $settings."
    exit 1
}
exit 0
