#requires -Version 5.1
<#
.SYNOPSIS
    Build PlaytestOps and run the offline Windows verification suites.
.DESCRIPTION
    Run .\Tools\Verify.ps1 from a source checkout with .NET 10, Python 3 and Node.js.
    The fixtures own their local processes and databases. No live game, Unity,
    Steam, Sandboxie, UVCS server or credentials are required. The optional
    -IncludeSoakFixture exercises an additional five-minute synthetic player run.
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$KeepArtifacts,
    [switch]$IncludeSoakFixture
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'The player and workspace fixtures require Windows.' }
foreach ($tool in 'dotnet', 'node', 'python') {
    Get-Command $tool -CommandType Application -ErrorAction Stop | Out-Null
}

$repo = Split-Path -Parent $PSScriptRoot
$work = Join-Path $ScratchRoot ('PlaytestOps-checks-' + [guid]::NewGuid().ToString('N'))
$work = (New-Item -ItemType Directory -Path $work).FullName
$checks = [ordered]@{}
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$inherited = @{}
$success = $false

function Invoke-VerificationCommand([string]$Name, [string]$Tool, [string[]]$Arguments) {
    Write-Host "Running $Name"
    # Windows PowerShell treats some native stderr (including unittest summaries)
    # as errors. Capture both streams and check the process exit code explicitly.
    $ErrorActionPreference = 'Continue'
    $lines = @(& $Tool @Arguments 2>&1)
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $output = ($lines | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
    Set-Content -LiteralPath (Join-Path $work "$Name.log") -Value $output -Encoding UTF8
    if ($code -ne 0) {
        Write-Host $output
        throw "$Name failed with exit code $code."
    }
    return $output
}

function Register-Verification([string]$Name, [int]$Count) {
    if ($Count -lt 1) { throw "$Name produced no verified checks. See $work\$Name.log." }
    $checks.Add($Name, $Count)
    Write-Host "  Passed $Count"
}

function Invoke-VerificationSuite([string]$Name, [string]$Tool, [string[]]$Arguments,
        [string]$Summary = '(?im)^(?:[\w ]+: +|Passed +)?([0-9]+)\b[^\r\n]*\bchecks\b') {
    $output = Invoke-VerificationCommand $Name $Tool $Arguments
    if ($output -match '(?m)^NOT RUN\b|^OK \(skipped=') { throw "$Name skipped a check. See $work\$Name.log." }
    if ($Name -eq 'StreamingVerification' -and $output -notmatch 'four-child group launch is accepted') {
        throw 'Streaming did not exercise the multi-process player fixture.'
    }
    # The rules harness emits a PASS line per assertion. Others report a total.
    if ($Name -eq 'PipelineRulesVerification') {
        Register-Verification $Name ([regex]::Matches($output, '(?m)^PASS \S').Count)
    } else {
        $summaries = [regex]::Matches($output, $Summary)
        if (!$summaries.Count) { throw "$Name did not report a check count. See $work\$Name.log." }
        Register-Verification $Name ([int]$summaries[$summaries.Count - 1].Groups[1].Value)
    }
}

Push-Location -LiteralPath $repo
try {
    # A developer may run this from the shell that normally hosts their dashboard.
    # Keep its listeners, workload configuration and databases away from the fixtures.
    foreach ($name in [Environment]::GetEnvironmentVariables('Process').Keys) {
        if ($name -match '^(?:(?:DOTNET_|ASPNETCORE_)?(?:PlaytestOps|Pipelines|SteamSessions|ConnectionStrings|Kestrel|Logging)(?:__|:)|PLAYTESTOPS_|(?:DOTNET_|ASPNETCORE_)(?:URLS|CONTENTROOT|ENVIRONMENT|HTTP_PORTS|HTTPS_PORTS|HTTPS_PORT)$)') {
            $inherited[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
            Remove-Item -LiteralPath "Env:\$name"
        }
    }
    $env:TEMP = $env:TMP = $work
    Write-Host "Isolated fixture directory: $work"
    # A shared compiler started under this TEMP can keep analyzer DLLs locked
    # after the last suite exits. Keep our builds local to each invocation.
    $null = Invoke-VerificationCommand 'solution' dotnet @('build', '--disable-build-servers', 'PlaytestOps.slnx', '-c', 'Release', '--nologo')
    $null = Invoke-VerificationCommand 'readiness' dotnet @('test', '--disable-build-servers', 'Tools/ReadinessVerification', '-c', 'Release',
        '--no-build', '--results-directory', $work, '--logger', 'trx;LogFileName=readiness.trx')
    [xml]$trx = Get-Content -LiteralPath (Join-Path $work 'readiness.trx') -Raw -Encoding UTF8
    $totals = $trx.TestRun.ResultSummary.Counters
    if ([int]$totals.passed -ne [int]$totals.executed -or [int]$totals.executed -ne [int]$totals.total) {
        throw 'Readiness tests failed or were skipped.'
    }
    Register-Verification 'readiness' ([int]$totals.passed)

    # Keep this manifest explicit. PipelineUvcsVerification creates real UVCS
    # repositories, and the Unity and live soak runners require an actual game.
    $null = Invoke-VerificationCommand 'fixture-web' dotnet @('build', '--disable-build-servers', 'PlaytestOps.Web', '-c', 'Release',
        '--no-restore', '-o', (Join-Path $work 'build'))
    $null = Invoke-VerificationCommand 'fixture-player' dotnet @('build', '--disable-build-servers', 'Tools/StreamingVerification/PlayerFixture',
        '-c', 'Release', '-o', (Join-Path $work 'player'))
    $player = Join-Path $work 'player\PlayerFixture.exe'

    foreach ($name in 'PacificTime', 'BuildComparison', 'SoakReport', 'Performance', 'PipelineRules', 'SandboxieLauncher', 'Streaming') {
        $suite = $name + 'Verification'
        $arguments = @('run', '--disable-build-servers', '--project', "Tools/$suite", '-c', 'Release', '--no-launch-profile')
        if ($name -eq 'Streaming') { $arguments += @('--', '--fixture', $player) }
        Invoke-VerificationSuite $suite dotnet $arguments
    }

    # Each bridge fixture selects its own disposable loopback port.
    # The compiled DLL is in build/. Use an independent content root rather than
    # loading appsettings files copied from an operator's configured web project.
    $web = (New-Item -ItemType Directory -Path (Join-Path $work 'fixture-content')).FullName
    Set-Content -LiteralPath (Join-Path $web 'appsettings.json') -Encoding UTF8 -Value '{"Logging":{"LogLevel":{"Default":"Warning"}}}'
    foreach ($name in 'Connection', 'Source', 'VersionControl', 'BuildConfiguration', 'BuildExecution', 'BuildDeletion', 'SingleEditor') {
        $suite = $name + 'Verification'
        Invoke-VerificationSuite $suite dotnet @('run', '--disable-build-servers', '--project', "Tools/$suite", '-c', 'Release',
            '--no-launch-profile', '--', $work, $web)
    }

    Invoke-VerificationSuite 'chain' python @('-B', '-m', 'unittest', 'discover', '-s', 'Tools/BranchPipelineVerification') '(?m)^Ran (\d+) tests? in '
    Invoke-VerificationSuite 'comparison-dashboard' python @('-B', 'Tools/BuildComparisonVerification/dashboard.py')
    foreach ($name in 'theme', 'highlighting', 'pacific-time', 'streaming-input', 'streaming-marker', 'streaming-multistream', 'streaming-steam') {
        Invoke-VerificationSuite $name node @("Tools/UiVerification/$name-checks.cjs")
    }

    if ($IncludeSoakFixture) {
        $outcome = Invoke-VerificationCommand 'soak-http' python @('-B', 'Tools/StreamingVerification/soak_workflow.py',
            (Join-Path $work 'build\PlaytestOps.Web.exe'), $player)
        $verified = ($outcome.Split([char]10)[-1] | ConvertFrom-Json).verified
        if ($verified -notcontains 'five-minute pass') { throw 'Synthetic soak did not complete its five-minute hold.' }
        Register-Verification 'soak-http' $verified.Count
    }
    $success = $true
    Write-Host ("Passed {0} suites with {1} checks." -f $checks.Count, ($checks.Values | Measure-Object -Sum).Sum)
}
finally {
    Pop-Location
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    foreach ($name in $inherited.Keys) {
        [Environment]::SetEnvironmentVariable($name, $inherited[$name], 'Process')
    }
    if ($success -and !$KeepArtifacts) {
        $owned = Get-Item -LiteralPath $work
        if ($owned.Parent.FullName.TrimEnd('\') -ne (Get-Item -LiteralPath $ScratchRoot).FullName.TrimEnd('\') -or
            $owned.Name -notmatch '^PlaytestOps-checks-[a-f0-9]{32}$' -or ($owned.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected verification directory. Preserving $work."
        }
        Remove-Item -LiteralPath $owned.FullName -Recurse -Force
    } else {
        Write-Host "Retained verification logs and fixture data in $work"
    }
}
