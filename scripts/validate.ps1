param(
    [switch]$IncludeLocalRuntime,
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$Ci,
    [switch]$IncludeLegacyProof,
    [switch]$IncludeNotices,
    [switch]$IncludeManifests,
    # CI runs the two parts side by side; with no -Part this is the whole check (#638).
    [ValidateSet("All", "App", "Tests")]
    [string]$Part = "All",
    # CI runs the tests as two halves, one job each; 0 is every test.
    [ValidateSet(0, 1, 2)]
    [int]$Shard = 0
)

$ErrorActionPreference = "Stop"

if ($Part -ne "All" -and $IncludeLocalRuntime) {
    throw "-IncludeLocalRuntime needs the whole check; leave -Part out."
}
if ($Shard -ne 0 -and $Part -ne "Tests") {
    throw "-Shard splits the tests; use it with -Part Tests."
}
$runApp = $Part -ne "Tests"
$runTests = $Part -ne "App"
# The legacy tests, the privacy acceptance and the manifest checks go with the first half.
$runTestExtras = $runTests -and $Shard -ne 2

# Half 1 is the classes named here, about half the suite's running time. Half 2 is every other class, so a
# new class runs without anyone listing it, and the final CI job checks that the halves add up (#638).
$testHalfOne = @(
    "DesignSystemTokenTests",
    "SessionCompositionTests",
    "GraphicsMemorySequenceTests",
    "Wave2AsrStreamingHardeningTests",
    "RuntimeEnginePreloadTests",
    "RuntimeWorkerSupervisorTests",
    "HistoryDamageRepairTests",
    "SeamCasingOracleTests",
    "DeterministicTextPipelineTests",
    "WindowsTextDeliverySafetyTests",
    "ApplicationLifetimeTests",
    "PowerShortcutsAndTranslationTests")

# The real-model harnesses resolve Release artifacts themselves. Debug is portable-only.
if ($IncludeLocalRuntime -and $Configuration -eq "Debug") {
    throw "Debug supports portable validation only. Use -Configuration Release -IncludeLocalRuntime for model-dependent validation."
}
if ($Ci -and $IncludeLocalRuntime) {
    throw "-Ci and -IncludeLocalRuntime cannot be combined; cloud runners have no local model packs."
}
$repoRoot = Split-Path -Parent $PSScriptRoot

. (Join-Path $PSScriptRoot "eco-qos.ps1")
$ecoTracker = Enable-ProcessTreeEcoQoSOptOut -RequireDescendantTracking
try {
    Write-Host "Opting out of EcoQoS efficiency-core throttling for the build process tree..."
    $ecoStatus = Test-IsEcoQoSOptedOut
    if (-not $ecoStatus.IsOptedOut) {
        Write-Warning "Host process EcoQoS opt-out was not confirmed (Control=0x$($ecoStatus.ControlMask.ToString('X')), State=0x$($ecoStatus.StateMask.ToString('X')))."
    } else {
        Write-Host "  verified: host process opted out of EcoQoS (Control=0x$($ecoStatus.ControlMask.ToString('X')), State=0x$($ecoStatus.StateMask.ToString('X')), Priority=0x$($ecoStatus.PriorityClass.ToString('X')))."
    }
    if ($ecoTracker -and -not $ecoTracker.IsJobAttached) {
        Write-Warning "Process-tree job tracking could not attach; child processes will rely on process-level opt-out."
    } elseif ($ecoTracker) {
        Write-Host "  verified: child process tree tracking active via Win32 Job Object completion port."
    }

# A COMMAND NAMED PYTHON IS NOT NECESSARILY PYTHON. On Windows, `python` resolves by default to a
# Microsoft Store stub that prints an advert and exits 9009. Running it and reporting the failure as
# a check failure blames the wrong thing entirely, so the interpreter is PROBED rather than assumed.
function Resolve-Python {
    # THE STUB DOES NOT MERELY FAIL, IT WRITES TO STDERR - and a native command writing to stderr is
    # a terminating NativeCommandError under this script's ErrorActionPreference, so the probe
    # designed to tolerate a missing Python was itself ending the run. Measured on the dev machine,
    # where `python` is the Microsoft Store alias.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($name in @('python', 'python3')) {
            $command = Get-Command $name -ErrorAction SilentlyContinue
            if ($null -eq $command) { continue }
            $version = & $command.Source --version 2>&1 | Out-String
            if ($LASTEXITCODE -eq 0 -and $version -match 'Python 3') { return $command.Source }
        }
    }
    finally {
        $ErrorActionPreference = $previous
    }

    return $null
}

if ($runApp) {
    Write-Host "Validating public-release repository compliance..."
    & pwsh -NoProfile -File (Join-Path $repoRoot "scripts\audit-public-release.ps1") -SkipNotices
    if ($LASTEXITCODE -ne 0) {
        throw "Public-release repository compliance failed."
    }

    # BEFORE THE BUILDS, WHICH IS THE WHOLE POINT OF WHERE THIS SITS. An invalid escape in a regular
    # string literal is a compile error, and the compiler reports it ten minutes into a CI round as one
    # error among however many the failure cascades into. This reads C# the way the compiler does and
    # names the file, the line and the escape in about a second.
    #
    # IT WAS ARMED ONLY AFTER BEING PROVED, and the proof changed it. Run with no arguments it read its
    # file list from argv, scanned nothing, and printed "0 problems" - so wiring it up as it stood would
    # have shipped a gate that passes forever and catches nothing. It now walks the repository, reports
    # how many files it scanned, and exits non-zero if that number is ever zero.
    Write-Host "Checking C# string escapes..."

    $python = Resolve-Python
    if ($null -eq $python) {
        if ($Ci) {
            throw "Python 3 is required in -Ci mode for the C# string escape check."
        }
        # SKIPPED LOUDLY, NOT SILENTLY, and only because the check is enforced elsewhere. CI runs on a
        # runner that has Python, so the rule is kept there; a developer machine without it gets a line
        # it cannot miss rather than a green run that quietly proved less. This is the same allowance
        # validation.md already makes for model-dependent checks, with the same obligation to say so.
        Write-Host "  NOT RUN: no working Python 3 on this machine, so the C# escape check was skipped."
        Write-Host "  It is enforced in CI. Install Python 3 to run it here."
    }
    else {
        & $python (Join-Path $repoRoot "scripts\check-cs-escapes.py")
        if ($LASTEXITCODE -ne 0) {
            throw "C# string escape check failed."
        }
    }
}

function Resolve-DotNetSdk {
    param([Parameter(Mandatory = $true)][int]$MajorVersion)

    $candidates = [System.Collections.Generic.List[string]]::new()

    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $candidates.Add((Join-Path $env:DOTNET_ROOT "dotnet.exe"))
    }

    $pathCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -ne $pathCommand) {
        $candidates.Add($pathCommand.Source)
    }

    $userProfile = [Environment]::GetFolderPath("UserProfile")
    if ([string]::IsNullOrWhiteSpace($userProfile)) {
        $userProfile = $env:USERPROFILE
    }
    if (-not [string]::IsNullOrWhiteSpace($userProfile)) {
        $candidates.Add((Join-Path $userProfile ".dotnet\dotnet.exe"))
    }

    foreach ($candidate in ($candidates | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $candidate)) {
            continue
        }

        $installedSdks = & $candidate --list-sdks
        if ($LASTEXITCODE -eq 0 -and ($installedSdks -match "^$MajorVersion\.")) {
            return $candidate
        }
    }

    throw ".NET $MajorVersion SDK is required before running validation."
}

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    # PROCESS-TREE ECOQOS OPT-OUT (#68):
    # Under SSH or background services, Windows puts processes into EcoQoS (Efficiency Mode),
    # scheduling compilations onto efficiency cores. The script uses Win32 SetProcessInformation
    # with ProcessPowerThrottling (PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0) on the host and
    # tracks spawned child worker nodes via a Win32 Job Object completion port so the entire
    # process tree (dotnet, MSBuild worker nodes, Roslyn compiler, test hosts) opts out.
    $sdkDir = Split-Path -Parent $Executable
    $previousDotnetRoot = $env:DOTNET_ROOT
    $prevNodeReuse = $env:MSBUILDDISABLENODEREUSE
    $prevServer = $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER
    if (-not [string]::IsNullOrWhiteSpace($sdkDir) -and (Test-Path -LiteralPath $sdkDir)) {
        $env:DOTNET_ROOT = $sdkDir
    }
    $env:MSBUILDDISABLENODEREUSE = "1"
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
    try {
        & $Executable @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        $env:DOTNET_ROOT = $previousDotnetRoot
        $env:MSBUILDDISABLENODEREUSE = $prevNodeReuse
        $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = $prevServer
    }
}

function New-BuildSolution {
    # ONE BUILD, NOT ONE PER TOOL. Each separate `dotnet build` starts its own MSBuild and works through
    # the whole graph again, because node reuse is off (see Invoke-DotNet), so the tools and tests are
    # listed in one solution and built together (#638).
    #
    # EVERY REFERENCED PROJECT IS LISTED TOO. A project a solution leaves out is built without the
    # solution's Configuration, which means a Debug library inside a Release check.
    param([Parameter(Mandatory = $true)][string[]]$Projects)

    $listed = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $pending = [System.Collections.Generic.Queue[string]]::new()
    foreach ($project in $Projects) {
        $pending.Enqueue([System.IO.Path]::GetFullPath((Join-Path $repoRoot $project)))
    }
    while ($pending.Count -gt 0) {
        $project = $pending.Dequeue()
        if (-not $listed.Add($project)) { continue }
        [xml]$xml = Get-Content -LiteralPath $project -Raw
        foreach ($reference in $xml.SelectNodes('//ProjectReference[@Include]')) {
            $pending.Enqueue([System.IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $project) $reference.Include)))
        }
    }

    # Under obj, which is ignored. Paths are relative to it: two folders up is the repository.
    $directory = Join-Path $repoRoot "obj\validate"
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
    $entries = foreach ($project in $listed) {
        '  <Project Path="..\..\{0}" />' -f $project.Substring($repoRoot.Length).TrimStart('\', '/')
    }
    $solution = Join-Path $directory "validate.slnx"
    Set-Content -LiteralPath $solution -Value (@('<Solution>') + $entries + @('</Solution>')) -Encoding UTF8
    return $solution
}

function Get-DiscoveredTestCount {
    # THE EXPECTED COUNT IS DISCOVERED, NEVER WRITTEN DOWN (see Invoke-DotNetTest).
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$Project
    )

    $sdkDir = Split-Path -Parent $Executable
    $previousDotnetRoot = $env:DOTNET_ROOT
    $prevNodeReuse = $env:MSBUILDDISABLENODEREUSE
    $prevServer = $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER
    if (-not [string]::IsNullOrWhiteSpace($sdkDir) -and (Test-Path -LiteralPath $sdkDir)) {
        $env:DOTNET_ROOT = $sdkDir
    }
    $env:MSBUILDDISABLENODEREUSE = "1"
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $listed = & $Executable @Arguments 2>&1
        $listExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousPreference
        $env:DOTNET_ROOT = $previousDotnetRoot
        $env:MSBUILDDISABLENODEREUSE = $prevNodeReuse
        $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = $prevServer
    }

    # DISCOVERY IS ANOTHER NATIVE PROCESS, WITH ITS OWN FAILURE. A post-run testhost crashed in
    # PortableSymbolReader after all tests finished; counting its missing names hid that primary
    # failure behind "no tests". Emit its captured stdout/stderr and classify it before counting.
    $discoveryAborted = @($listed | Select-String -Pattern 'Test host process crashed|The active test run was aborted|Testhost process exited with error')
    if ($discoveryAborted.Count -gt 0) {
        $listed | ForEach-Object { Write-Host $_ }
        throw ("Test discovery was ABORTED, so it cannot establish the assembly's test count: " +
            ($discoveryAborted[0].ToString().Trim()))
    }
    if ($listExitCode -ne 0) {
        $listed | ForEach-Object { Write-Host $_ }
        throw "Test discovery (--list-tests) failed for $Project with exit code $listExitCode."
    }
    $count = @($listed | Select-String -Pattern '^\s{4}\S').Count
    if ($count -le 0) {
        throw ("Test discovery returned no tests for $Project, so the count this gate compares " +
            "against is meaningless. Fix the discovery rather than removing the check.")
    }
    return $count
}

function Invoke-DotNetTest {
    # A GREEN TEST RUN MUST BE A WHOLE TEST RUN, AND `dotnet test` WILL NOT TELL YOU THAT.
    #
    # When the test host dies, the run is aborted and the summary still begins with the word
    # `Passed!` - beside a total for the tests that happened to finish. Measured four times in one
    # session on the development machine: totals of 1064, 1049, 1064 and 1069 against a complete
    # suite of 1127, each printed under `Passed!`. Only the exit code disagreed. The same shape took
    # 46 tests down with a credential-store failure earlier and reported 694 of 740 as a pass.
    #
    # SO THE EXIT CODE IS NOT ENOUGH ON ITS OWN EITHER. It happens to be correct today, which is
    # exactly what makes it a bad single guard: nothing about the output would look different if a
    # future runner swallowed it, and the failure mode is a silent pass. Two independent checks, and
    # the second one does not depend on the first being right.
    #
    # THE EXPECTED COUNT IS DISCOVERED, NEVER WRITTEN DOWN. `--list-tests` enumerates what the
    # assembly actually contains, including one entry per theory case, so it matches the run's own
    # Total exactly - verified 1127 against 1127. A floor would not do: a floor of 700 still lets 34
    # tests vanish, which is the objection recorded on #79 against the first attempt at this.
    param(
        [Parameter(Mandatory = $true)][string]$Executable,
        [Parameter(Mandatory = $true)][string]$Project,
        [string[]]$ExtraArguments = @(),
        # The solution build above already built this project.
        [switch]$NoBuild
    )

    $common = @("test", $Project, "-c", $Configuration, "--nologo") + $ExtraArguments
    if ($NoBuild) { $common += "--no-build" }
    # ASSIGNED FIRST, THEN BRANCHED. A pipeline reports its LAST command's status, so testing
    # $LASTEXITCODE after piping the output anywhere would report the pipe.
    #
    # AND STDERR IS MERGED UNDER 'Continue', WHICH IS LOAD-BEARING. This script runs with
    # ErrorActionPreference = Stop, and under Stop a native command writing ANYTHING to stderr raises
    # a terminating NativeCommandError at the moment of capture - before any of the checks below can
    # run. Measured: a crashing test host printed its abort line to stderr and the gate died here with
    # `NativeCommandError`, so the run failed for the right reason with the wrong explanation, twice.
    #
    # THE SAME TRAP IS ALREADY DOCUMENTED IN `Resolve-Python` IN THIS FILE, and knowing about it did
    # not stop it being reintroduced fifty lines away. Restored in a finally, so a throw inside the
    # capture cannot leave the rest of the gate running with errors non-terminating.
    $sdkDir = Split-Path -Parent $Executable
    $previousDotnetRoot = $env:DOTNET_ROOT
    $prevNodeReuse = $env:MSBUILDDISABLENODEREUSE
    $prevServer = $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER
    if (-not [string]::IsNullOrWhiteSpace($sdkDir) -and (Test-Path -LiteralPath $sdkDir)) {
        $env:DOTNET_ROOT = $sdkDir
    }
    $env:MSBUILDDISABLENODEREUSE = "1"
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Executable @common 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousPreference
        $env:DOTNET_ROOT = $previousDotnetRoot
        $env:MSBUILDDISABLENODEREUSE = $prevNodeReuse
        $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = $prevServer
    }

    $output | ForEach-Object { Write-Host $_ }

    $aborted = @($output | Select-String -Pattern 'Test host process crashed|The active test run was aborted')
    if ($aborted.Count -gt 0) {
        throw ("The test run was ABORTED, so its summary describes only the tests that finished: " +
            ($aborted[0].ToString().Trim()))
    }

    if ($exitCode -ne 0) {
        throw "dotnet $($common -join ' ') failed with exit code $exitCode"
    }

    # --no-build BECAUSE THE RUN ABOVE USED BYTES THIS SCRIPT JUST BUILT, and re-building here would let
    # a discovery against different bytes agree with a run it never described.
    $listArguments = $common + @("--list-tests")
    if (-not $NoBuild) { $listArguments += "--no-build" }
    $discovered = Get-DiscoveredTestCount -Executable $Executable -Arguments $listArguments -Project $Project
    $reported = 0
    foreach ($match in ($output | Select-String -Pattern 'Total:\s*(\d+)' -AllMatches)) {
        foreach ($item in $match.Matches) {
            $reported += [int]$item.Groups[1].Value
        }
    }

    if ($reported -ne $discovered) {
        throw ("The test run reported $reported tests and the assembly contains $discovered. A run " +
            "that executes fewer tests than exist still prints a pass line for the ones it reached.")
    }

    Write-Host "  verified: $reported of $discovered tests ran."
    return $reported
}

$runLegacyProof = (-not $Ci) -or $IncludeLegacyProof
$runNotices = (-not $Ci) -or $IncludeNotices
$runManifests = (-not $Ci) -or $IncludeManifests
$runToolHarnesses = (-not $Ci) -or $IncludeLocalRuntime

$dotnet8Exe = if ($runLegacyProof) { Resolve-DotNetSdk -MajorVersion 8 } else { $null }
$dotnet10Exe = Resolve-DotNetSdk -MajorVersion 10

Push-Location $repoRoot
try {
    if ($runLegacyProof) {
        Write-Host "Using .NET 8 SDK from $dotnet8Exe for the preserved proof"
    }
    Write-Host "Using .NET 10 SDK from $dotnet10Exe for production"

    # Which tools and tests this run needs; they are built together further down.
    $projects = @()
    if ($runTestExtras) {
        $projects += "tools/observability-uat/EnviousWispr.Observability.Uat.csproj"
        if ($runManifests) {
            $projects += "tools/model-manifest/EnviousWispr.ModelManifest.Tool.csproj"
        }
    }
    if ($runApp) {
        if ($runToolHarnesses) {
            $projects += @(
                "tools/audio-uat/EnviousWispr.Audio.Uat.csproj",
                "tools/hotkey-uat/EnviousWispr.Hotkey.Uat.csproj",
                "tools/delivery-uat/EnviousWispr.Delivery.Uat.csproj",
                "tools/delivery-target-uat/EnviousWispr.Delivery.Target.Uat.csproj",
                "tools/limited-launch-uat/EnviousWispr.LimitedLaunch.Uat.csproj",
                "tools/polish-uat/EnviousWispr.Polish.Uat.csproj",
                "tools/cloud-polish-uat/EnviousWispr.CloudPolish.Uat.csproj",
                "tools/ollama-uat/EnviousWispr.Ollama.Uat.csproj",
                "tools/runtime-uat/EnviousWispr.Runtime.Uat.csproj",
                "tools/model-delivery-uat/EnviousWispr.ModelDelivery.Uat.csproj",
                "tools/compatibility-uat/EnviousWispr.Compatibility.Uat.csproj",
                "tools/performance-uat/EnviousWispr.Performance.Uat.csproj",
                "tools/asr-uat/EnviousWispr.Asr.Uat.csproj",
                "tools/whisper-uat/EnviousWispr.Whisper.Uat.csproj",
                # BUILT BY THE GATE THOUGH THE GATE CANNOT RUN IT. It needs a model pack and long recordings
                # that are not in the repository, so it is a measuring instrument rather than a check.
                # Compiling it here is what stops it rotting into something that cannot be pointed at the
                # next question.
                "tools/asr-incremental-spike/EnviousWispr.Asr.Incremental.Spike.csproj",
                # THE PREVIEW MODEL BENCH (#127), compiled for the same reason: it runs against the product's
                # own runtime worker and model packs, so a change there that it no longer builds against is
                # found here, not the next time a model has to be chosen.
                "tools/preview-model-bench/EnviousWispr.Preview.Model.Bench.csproj",
                # THE STAGE BUDGET BENCH (#239), compiled for the same reason: the cleanup stages' deadlines are
                # set from what it prints, so it must still build against the stages the next time one changes.
                "tools/stage-budget-bench/EnviousWispr.StageBudget.Bench.csproj",
                "tools/app-journey-uat/EnviousWispr.AppJourney.Uat.csproj")
        }
    }
    if ($runTests) {
        $projects += "src/Production/EnviousWispr.Architecture.Tests/EnviousWispr.Architecture.Tests.csproj"
    }

    if (-not $runApp -and $Shard -ne 1) {
        # The tests read WinUI's own resources from the package the app's restore recorded
        # (WinUiResourceTypeTests, in half 2), so on a machine that did not build the app it is restored here.
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("restore", "src/Production/EnviousWispr.App/EnviousWispr.App.csproj", "--nologo", "-p:Platform=x64")
    }

    # The pinned small models: the app carries them and the tests run them, so both parts fetch them.
    $smallModels = & (Join-Path $PSScriptRoot "fetch-small-models.ps1")

    if ($runApp) {
        if ($runLegacyProof) {
            Write-Host "Building EnviousWispr app ($Configuration)..."
            Invoke-DotNet -Executable $dotnet8Exe -Arguments @("build", "src/EnviousWispr/EnviousWispr.csproj", "-c", $Configuration, "--nologo")

            Write-Host "Building smoke harness ($Configuration)..."
            Invoke-DotNet -Executable $dotnet8Exe -Arguments @("build", "src/EnviousWispr.Smoke/EnviousWispr.Smoke.csproj", "-c", $Configuration, "--nologo")
        }

        # The speech library, the same pinned build a package takes, beside the speech worker.
        $transcribeRuntime = & (Join-Path $PSScriptRoot "fetch-transcribe-runtime.ps1")

        Write-Host "Building production WinUI app and module graph ($Configuration, x64)..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("build", "src/Production/EnviousWispr.App/EnviousWispr.App.csproj", "-c", $Configuration, "--nologo", "-p:Platform=x64", "-p:EnviousWisprTranscribeRuntimeDir=$transcribeRuntime", "-p:EnviousWisprSmallModelsDir=$smallModels")

        Write-Host "Validating the WinUI-bundled runtime worker can launch..."
        $bundledWorker = Join-Path $repoRoot "src\Production\EnviousWispr.App\bin\x64\$Configuration\net10.0-windows10.0.26100.0\win-x64\EnviousWispr.RuntimeWorker.exe"
        & $bundledWorker 2>$null
        if ($LASTEXITCODE -ne 2) {
            throw "The WinUI-bundled runtime worker could not launch (exit $LASTEXITCODE)."
        }

        if ($runNotices) {
            Write-Host "Verifying production third-party notices..."
            & pwsh -NoProfile -File (Join-Path $repoRoot "scripts\generate-third-party-notices.ps1") -Verify
            if ($LASTEXITCODE -ne 0) {
                throw "Production third-party notice verification failed."
            }
        }
    }

    # One build for the tools and the tests. The app is not in it: it is x64 only, and was built above.
    # The CI app part has none of either.
    if ($projects.Count -gt 0) {
        Write-Host "Building tools and tests together ($Configuration, $($projects.Count) named projects)..."
        $solution = New-BuildSolution -Projects $projects
        $solutionArguments = @("build", $solution, "-c", $Configuration, "--nologo")
        if ($runApp) {
            $solutionArguments += "-p:EnviousWisprTranscribeRuntimeDir=$transcribeRuntime"
            $solutionArguments += "-p:EnviousWisprSmallModelsDir=$smallModels"
        }
        Invoke-DotNet -Executable $dotnet10Exe -Arguments $solutionArguments
    }

    if ($runTestExtras) {
        # RUN, NOT MERELY BUILD, AND IN BOTH LANES. This harness proves the hardest promise the product
        # makes - that no dictated content crosses the network - and it was compiled by this gate and
        # executed by nothing, here or in CI. A privacy gate that only has to compile is not a gate.
        # It needs no model, no microphone and no GPU: it stands up a loopback listener and reads back a
        # file, so there is no reason for it to sit behind -IncludeLocalRuntime.
        Write-Host "Running the privacy-safe observability acceptance..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/observability-uat/EnviousWispr.Observability.Uat.csproj", "-c", $Configuration, "--no-build")

        if ($runManifests) {
            # VERIFY EVERY BUNDLED MANIFEST FROM SOURCE, not only through the embedded copy the tests read.
            # A manifest edited by hand without its digest recomputed would otherwise be found by a user.
            Get-ChildItem -Path "models/manifests" -Filter "*.json" | ForEach-Object {
                Write-Host "Verifying bundled manifest $($_.Name)..."
                Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--no-build", "-c", $Configuration, "--project", "tools/model-manifest/EnviousWispr.ModelManifest.Tool.csproj", "--", "verify", $_.FullName)
            }
        }
    }

    if ($IncludeLocalRuntime) {
        Write-Host "Running contract and local model runtime tests..."
        $null = Invoke-DotNetTest -Executable $dotnet8Exe -Project "src/EnviousWispr.Tests/EnviousWispr.Tests.csproj"
        Write-Host "Running production speech acceptance..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/asr-uat/EnviousWispr.Asr.Uat.csproj", "-c", $Configuration, "--no-build")
        Write-Host "Running production CPU and graphics card Whisper acceptance..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/whisper-uat/EnviousWispr.Whisper.Uat.csproj", "-c", $Configuration, "--no-build")
        Write-Host "Running the production WinUI public-fixture journey..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/app-journey-uat/EnviousWispr.AppJourney.Uat.csproj", "-c", $Configuration, "--no-build")
        Write-Host "Running the production WinUI English Parakeet journey..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/app-journey-uat/EnviousWispr.AppJourney.Uat.csproj", "-c", $Configuration, "--no-build", "--", "--english-parakeet")
        # ARMS THE HEAD-START CHECK, WHICH IS THE POINT OF ADDING IT. The streaming head start polls
        # every 500 ms and every other journey holds a recording for a fraction of that, so nothing
        # here had ever reached the first poll: the feature was abandoned 511 ms into every recording
        # from the day it shipped and the gate stayed green throughout. A guard nobody runs is not a
        # guard, so this costs the four seconds it takes to hold a recording long enough to matter.
        Write-Host "Running the streaming head-start journey..."
        Invoke-DotNet -Executable $dotnet10Exe -Arguments @("run", "--project", "tools/app-journey-uat/EnviousWispr.AppJourney.Uat.csproj", "-c", $Configuration, "--no-build", "--", "--english-parakeet", "--head-start")
    }
    elseif ($runLegacyProof -and $runTestExtras) {
        Write-Host "Running portable contract tests..."
        $null = Invoke-DotNetTest -Executable $dotnet8Exe -Project "src/EnviousWispr.Tests/EnviousWispr.Tests.csproj" -ExtraArguments @("-p:ExcludeLocalOnlyTests=true")
        Write-Host "Local model runtime tests were not requested. Use -IncludeLocalRuntime on a configured Windows machine."
    }

    if ($runTests) {
        $testProject = "src/Production/EnviousWispr.Architecture.Tests/EnviousWispr.Architecture.Tests.csproj"
        $halfFilter = @()
        if ($Shard -ne 0) {
            $classes = $testHalfOne | ForEach-Object { "EnviousWispr.Architecture.Tests.$_." }
            $expression = if ($Shard -eq 1) {
                ($classes | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
            } else {
                ($classes | ForEach-Object { "FullyQualifiedName!~$_" }) -join "&"
            }
            $halfFilter = @("--filter", $expression)
        }
        if ($env:GITHUB_ACTIONS -eq 'true') {
            # A test host that dies says nothing about which test did it. This leaves the list of tests and a small
            # dump behind, only when it dies; the workflow uploads them (#701).
            $halfFilter += @("--blame-crash", "--blame-crash-dump-type", "mini", "--results-directory", (Join-Path $env:RUNNER_TEMP "test-blame"))
        }
        Write-Host "Running production architecture and foundation tests$(if ($Shard) { " (half $Shard)" })..."
        $ran = Invoke-DotNetTest -Executable $dotnet10Exe -Project $testProject -ExtraArguments $halfFilter -NoBuild
        if ($Shard -ne 0) {
            # The final CI job adds what the two halves ran and compares it with the whole suite.
            $total = Get-DiscoveredTestCount -Executable $dotnet10Exe -Project $testProject -Arguments @("test", $testProject, "-c", $Configuration, "--nologo", "--no-build", "--list-tests")
            Write-Host "  half ${Shard}: $ran of $total tests."
            if ($env:GITHUB_OUTPUT) {
                "tests_ran=$ran", "tests_total=$total" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
            }
        }
    }

    # Stop tracker, join worker thread, and fail-closed if any child opt-out failed
    Disable-ProcessTreeEcoQoSOptOut -Tracker $ecoTracker
    $ecoTracker = $null

    Write-Host "Validation passed."
}
finally {
    Pop-Location
}
}
finally {
    Disable-ProcessTreeEcoQoSOptOut -Tracker $ecoTracker -CheckFailures:$false
}
