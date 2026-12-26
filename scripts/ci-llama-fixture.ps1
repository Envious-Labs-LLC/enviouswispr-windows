<#
.SYNOPSIS
  Writes a minimal stand-in for the llama.cpp runtime, for the package jobs on GitHub.

.DESCRIPTION
  Hosted runners do not carry the gitignored local llama.cpp binaries. This stages just enough of them to
  exercise AddLlamaRuntimeToReleasePayload and each packaging script's full verification path. Run it with
  Windows PowerShell: Add-Type in PowerShell 7 cannot write an exe.
#>
param([Parameter(Mandatory = $true)][string]$Directory)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $Directory | Out-Null
$fixtureExe = Join-Path $Directory 'llama-server.exe'
Add-Type -OutputAssembly $fixtureExe -OutputType ConsoleApplication -TypeDefinition 'public static class Program { public static int Main(string[] args) { return 0; } }'
foreach ($dll in @('llama-server-impl.dll', 'llama-common.dll', 'llama.dll', 'mtmd.dll', 'ggml.dll', 'ggml-base.dll', 'libomp.dll')) {
    [IO.File]::WriteAllBytes((Join-Path $Directory $dll), [byte[]]@(0x4D, 0x5A))
}
foreach ($licenseFile in @('LICENSE-llama.cpp', 'LICENSE-LLVM-OpenMP')) {
    Set-Content -LiteralPath (Join-Path $Directory $licenseFile) -Encoding UTF8 -Value 'CI fixture notice'
}
