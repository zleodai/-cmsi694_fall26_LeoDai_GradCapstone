#requires -Version 7.2
# Smoke-test a trusted, locally produced ZIP in an isolated extraction. No Editor or game processes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [switch]$CheckLaunchers
)
$ErrorActionPreference = 'Stop'
$zip = (Resolve-Path -LiteralPath $Package).Path
$label = [IO.Path]::GetFileNameWithoutExtension($zip)
if ($label -notmatch '^PlaytestOps-[A-Za-z0-9.-]+-win-x64$') { throw 'Choose a Windows x64 PlaytestOps ZIP.' }
$hash = (Get-FileHash -LiteralPath $zip).Hash
if ((Get-Content -Raw -LiteralPath "$zip.sha256").Trim() -ne "$hash  $label.zip") { throw 'ZIP checksum mismatch.' }

$parent = (Resolve-Path -LiteralPath $ScratchRoot).Path
$work = Join-Path $parent ('po-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
$previous = @{}
$success = $false

function Test-WindowsLauncher([string]$Root, [bool]$Demo) {
    $port = if ($Demo) { 5287 } else { 5286 }
    $name = if ($Demo) { 'Try-Arena.cmd' } else { 'PlaytestOps.cmd' }
    if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $port) {
        throw "Cannot verify $name while port $port is in use."
    }
    $expected = Join-Path $Root 'PlaytestOps.Web\PlaytestOps.Web.exe'
    $invocation = [Diagnostics.ProcessStartInfo]::new($env:ComSpec, "/d /c .\$name")
    $invocation.WorkingDirectory = $Root
    $invocation.CreateNoWindow = $true
    $invocation.UseShellExecute = $false
    $invocation.WindowStyle = 'Hidden'
    $invocation.Environment['PLAYTESTOPS_NO_BROWSER'] = '1'
    $invocation.Environment['NoDefaultCurrentDirectoryInExePath'] = '1'
    $process = [Diagnostics.Process]::Start($invocation)
    try {
        for ($i = 0; $i -lt 100; $i++) {
            if ($process.HasExited) { throw "$name exited with code $($process.ExitCode)." }
            try { $page = Invoke-WebRequest -UseBasicParsing "http://localhost:$port/Streaming" -TimeoutSec 2 }
            catch { Start-Sleep -Milliseconds 250; continue }
            $owner = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction Stop | Select-Object -First 1
            $server = Get-Process -Id $owner.OwningProcess
            if ($server.Path -ne $expected -or $server.Parent.Id -ne $process.Id -or
                ($page.Content -like '*data-demo="true"*') -ne $Demo) { throw "$name opened an unexpected dashboard." }
            Write-Host "Verified $name on port $port with current-directory lookup disabled."
            return
        }
        throw "Timed out waiting for $name."
    } finally {
        # The sole child of this disposable shell is the newly extracted web server.
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Invoke-PackageSmokeTest([string]$Root, [switch]$Demo, [switch]$ExpectDamagedAssembly) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $server = $null
    $web = Join-Path $Root 'PlaytestOps.Web'
    if ($Demo) {
        # An invalid normal runner must be ignored completely by the demo.
        $env:Pipelines__Bindings__0__Id = 'must-not-connect'
    }
    try {
        try {
            $server = & (Join-Path $Root 'Start-PlaytestOps.ps1') -Demo:$Demo -Port $port
        } catch {
            if ($ExpectDamagedAssembly -and $_.Exception.Message -like '*SHA-256 validation*') { return }
            throw
        }
        if ($ExpectDamagedAssembly) { throw 'The demo admitted a damaged managed assembly.' }
        $base = "http://localhost:$port"
        $page = Invoke-WebRequest -UseBasicParsing $server.Url -TimeoutSec 15
        if ($page.StatusCode -ne 200) { throw 'The dashboard did not open.' }
        if ($Demo) {
            if ($server.Url -notmatch '/Streaming\?buildId=[a-f0-9]{32}&players=2$' -or
                $page.Content -notlike '*data-demo="true"*' -or $server.Database -ne (Join-Path $web 'App_Data\demo.db')) {
                throw 'The two-player demo opened the wrong mode or database.'
            }
            if ((Invoke-WebRequest -UseBasicParsing "$base/api/pipelines" -SkipHttpErrorCheck).StatusCode -ne 404) {
                throw 'Branch endpoints are enabled in demo mode.'
            }
            $history = Invoke-WebRequest -UseBasicParsing "$base/History"
            if ($history.Content -notlike '*PlaytestOps Arena*') { throw 'The saved demo build is missing from History.' }
            $buildId = ([uri]$server.Url).Query.Split('=')[1].Split('&')[0]
            $details = Invoke-WebRequest -UseBasicParsing "$base/Builds/$buildId"
            if ($details.Content -like '*id="build-delete-actions"*' -or
                $details.Content -notmatch 'id="build-streaming"[^>]+players=2') {
                throw 'The protected demo build needs a two-player action and no delete action.'
            }
        } else {
            $history = Invoke-WebRequest -UseBasicParsing "$base/History"
            if ($server.Database -ne (Join-Path $web 'App_Data\playtestops.db') -or
                $history.Content -like '*PlaytestOps Arena*') { throw 'Normal mode opened demo history.' }
        }
    } finally {
        Remove-Item -LiteralPath 'Env:\Pipelines__Bindings__0__Id' -ErrorAction SilentlyContinue
        if ($server) {
            $owned = Get-Process -Id $server.ProcessId -ErrorAction SilentlyContinue
            if ($owned) {
                if ($owned.Path -ne (Join-Path $web 'PlaytestOps.Web.exe')) { throw 'Dashboard PID was reused.' }
                $owned.Kill()
                if (!$owned.WaitForExit(10000)) { throw 'The disposable server failed to stop.' }
            }
        }
    }
}

try {
    foreach ($key in [Environment]::GetEnvironmentVariables('Process').Keys) {
        if ($key -match '^(?:(?:DOTNET_|ASPNETCORE_)?(?:Pipelines|PlaytestOps|SteamSessions|ConnectionStrings|Kestrel)(?:__|:)|PLAYTESTOPS_|(?:ASPNETCORE_|DOTNET_)(?:URLS|ENVIRONMENT|CONTENTROOT|HTTP_PORTS|HTTPS_PORTS)$)') {
            $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
            Remove-Item -LiteralPath "Env:\$key"
        }
    }
    if (Test-Path -LiteralPath $work) { throw "Unexpected existing path $work." }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $work)
    $root = Join-Path $work $label
    $web = Join-Path $root 'PlaytestOps.Web'
    if (Test-Path -LiteralPath (Join-Path $web 'App_Data')) { throw 'Release contains runtime state.' }
    foreach ($file in 'PlaytestOps.cmd', 'Try-Arena.cmd', 'Notices\Mirror\LICENSE', 'README.md', 'VERSION.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $root $file) -PathType Leaf)) { throw "Missing $file." }
    }
    Invoke-PackageSmokeTest $root -Demo
    Invoke-PackageSmokeTest $root
    if ($CheckLaunchers) {
        Test-WindowsLauncher $root $true
        Test-WindowsLauncher $root $false
    }
    # Only rename the temporary package we just extracted, within its own directory.
    $moved = Join-Path $work 'Moved demo'
    if ((Resolve-Path -LiteralPath $root).Path -ne $root -or (Split-Path $root -Parent) -ne $work -or
        (Split-Path $moved -Parent) -ne $work -or (Test-Path -LiteralPath $moved)) { throw 'Unexpected package path.' }
    Rename-Item -LiteralPath $root -NewName 'Moved demo'
    Invoke-PackageSmokeTest $moved -Demo

    $arena = Join-Path $moved 'Demo\PlaytestOps Arena'
    $id = (Get-Content -Raw -LiteralPath (Join-Path $arena 'demo.json') | ConvertFrom-Json).buildId
    if ($id -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid sample build identity.' }
    $assembly = Join-Path $arena "Builds\PlaytestOps\$id\Player_Data\Managed\System.Runtime.CompilerServices.Unsafe.dll"
    $bytes = [IO.File]::ReadAllBytes($assembly)
    $bytes[0] = $bytes[0] -bxor 1
    [IO.File]::WriteAllBytes($assembly, $bytes)
    Invoke-PackageSmokeTest $moved -Demo -ExpectDamagedAssembly
    $success = $true
    Write-Host "Verified checksum, fresh demo, separate history, disabled runners, relocation and same-size assembly damage."
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
    if ($success) {
        $owned = Get-Item -LiteralPath $work
        if ($owned.Parent.FullName -ne (Get-Item -LiteralPath $parent).FullName -or $owned.Name -notmatch '^po-[a-f0-9]{12}$' -or
            ($owned.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unexpected path $work." }
        Remove-Item -LiteralPath $owned.FullName -Recurse -Force
    } else {
        Write-Host "Check the temporary package in $work."
    }
}
