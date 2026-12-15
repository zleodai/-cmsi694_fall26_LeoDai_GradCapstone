# Publish into a new folder. This script never starts an account, updates a repository or edits the source build.
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]{0,55}$')][string]$Version = 'demo',
    [string]$DemoDirectory,
    [string]$UnityPath,
    [switch]$KeepBuildDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'output\releases' }
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$label = "PlaytestOps-$Version-win-x64"
$zip = Join-Path $destination "$label.zip"
$bundle = Join-Path $destination $label
if ((Test-Path -LiteralPath $bundle) -or (Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath "$zip.sha256")) {
    throw "Version $Version already has output in $destination. Use a new version or output folder."
}

if (!$DemoDirectory) { $DemoDirectory = Join-Path $env:LOCALAPPDATA 'PlaytestOps\Arena' }
$cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DemoDirectory)
$options = @{ CacheDirectory = $cache; FreshProject = $true }
if ($UnityPath) { $options.UnityPath = $UnityPath }
$project = & (Join-Path $PSScriptRoot 'Prepare-Demo.ps1') @options
$receipt = Get-Content -LiteralPath (Join-Path $project 'demo.json') -Raw | ConvertFrom-Json
if ($receipt.buildId -cnotmatch '^[a-f0-9]{32}$' -or $receipt.revision -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid demo receipt.' }
$buildFolder = "Builds\PlaytestOps\$($receipt.buildId)"
$build = Join-Path $project $buildFolder
$manifest = Get-Content -LiteralPath (Join-Path $build 'build-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.buildId -cne $receipt.buildId -or $manifest.sourceRevision -cne $receipt.revision -or
    $manifest.result -ne 'Succeeded' -or $manifest.totalErrors -ne 0 -or $manifest.artifactListTruncated -or
    $manifest.activeTarget -ne 'StandaloneWindows64') { throw 'The Arena build manifest does not match this package.' }

$web = Join-Path $bundle 'PlaytestOps.Web'
$arena = Join-Path $bundle 'Demo\PlaytestOps Arena'
$output = Join-Path $arena $buildFolder
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.Directory]::CreateDirectory($output) | Out-Null
$include = @()
$seen = @{}
foreach ($artifact in $manifest.artifacts) {
    $relative = [string]$artifact.path
    # Unity's symbol/debug backup is a sibling of the runtime Data folder.
    if ($relative -match '^Player_BackUpThisFolder_ButDontShipItWithYourGame/') { continue }
    if (!$relative -or $relative -match '(^|/)(\.{1,2}|)(/|$)|[:\\]' -or $seen.ContainsKey($relative)) { throw "Unsafe or duplicate relative path $relative." }
    $seen[$relative] = $true
    $source = [IO.Path]::GetFullPath((Join-Path $build $relative))
    if (!$source.StartsWith($build + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Unexpected artifact location $relative." }
    $dest = Join-Path $output $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
    [IO.File]::Copy($source, $dest)
    $digest = (Get-FileHash -LiteralPath $dest).Hash.ToLowerInvariant()
    if ((Get-Item -LiteralPath $dest).Length -ne $artifact.bytes -or ($artifact.sha256 -and $digest -ne $artifact.sha256)) {
        throw "Artifact $relative no longer matches its build manifest."
    }
    # Unity records sizes alone for some assemblies. Seal the exact bytes in this ZIP.
    $artifact.sha256 = $digest
    $include += $artifact
}
foreach ($name in @('Player.exe', 'UnityPlayer.dll', 'playtestops-streaming.json', 'Player_Data/boot.config')) {
    if (!$seen.ContainsKey($name)) { throw "Missing player component $name." }
}
if ($include.Count -gt 255) { throw 'This Arena exceeds the streaming verifier limit of 255 pinned files.' }
$capability = Get-Content -Raw -LiteralPath (Join-Path $output 'playtestops-streaming.json') | ConvertFrom-Json
if ($capability.buildGuid -cne $manifest.buildGuid -or $capability.transport -cne 'webrtc' -or
    $capability.capture -cne 'framebuffer' -or $capability.input -cne 'input-system' -or
    $capability.protocolVersion -ne 1 -or $capability.packageVersion -cne '0.1.0') {
    throw 'The Arena streaming runtime does not match its build or this dashboard.'
}
$manifest.artifacts = $include
[IO.File]::WriteAllText((Join-Path $output 'build-manifest.json'), ($manifest | ConvertTo-Json -Depth 8), $utf8)
Copy-Item -LiteralPath (Join-Path $build '.playtestops-build') -Destination $output
Copy-Item -LiteralPath (Join-Path $project 'demo.json') -Destination $arena

$notices = Join-Path $bundle 'Notices'
$mirror = Join-Path $project 'Assets\Mirror'
foreach ($file in (Get-ChildItem -Recurse -File -LiteralPath $mirror | Where-Object { $_.Name -match '^LICENSE(\.txt|\.md)?$' })) {
    $notice = Join-Path $notices ('Mirror' + $file.FullName.Substring($mirror.Length))
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($notice)) | Out-Null
    [IO.File]::Copy($file.FullName, $notice)
}
if (!(Test-Path -LiteralPath (Join-Path $notices 'Mirror\LICENSE'))) { throw 'Missing Mirror license.' }
foreach ($package in (Get-ChildItem -Directory -LiteralPath (Join-Path $project 'Library\PackageCache'))) {
    foreach ($file in (Get-ChildItem -File -LiteralPath $package.FullName | Where-Object { $_.Name -match '^(LICENSE|Third Party Notices)(\.md|\.txt)?$' })) {
        $folder = Join-Path $notices $package.Name
        [IO.Directory]::CreateDirectory($folder) | Out-Null
        [IO.File]::Copy($file.FullName, (Join-Path $folder $file.Name))
    }
}
foreach ($dir in @('UnityPackages','Samples','docs')) {
    Copy-Item -LiteralPath (Join-Path $root $dir) -Destination $bundle -Recurse
}
foreach ($name in @('PlaytestOps.cmd','Try-Arena.cmd')) {
    # Build identically from Windows checkouts and LF-only git archives.
    $script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "Distribution\$name"))
    [IO.File]::WriteAllText((Join-Path $bundle $name), ($script -replace '\r?\n', "`r`n"), $utf8)
}
foreach ($name in @('Start-PlaytestOps.ps1','README.md')) {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $bundle
}
[IO.Directory]::CreateDirectory((Join-Path $bundle 'Tools')) | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Prepare-Demo.ps1') -Destination (Join-Path $bundle 'Tools')
[IO.Directory]::CreateDirectory((Join-Path $bundle 'Tools\SandboxieLauncher')) | Out-Null
foreach ($name in @('README.md','VERIFICATION.md')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "SandboxieLauncher\$name") -Destination (Join-Path $bundle 'Tools\SandboxieLauncher')
}
[IO.File]::WriteAllText((Join-Path $bundle 'VERSION.txt'), $Version, $utf8)

& dotnet publish (Join-Path $root 'PlaytestOps.Web\PlaytestOps.Web.csproj') -c Release -r win-x64 --self-contained true -o $web -p:DebugType=None -p:DebugSymbols=false --nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Could not publish the Windows dashboard.' }

# Never ship a developer's bindings, connection strings, projects or polling configuration.
$defaults = @{
    ConnectionStrings = @{ DefaultConnection = 'Data Source=App_Data/playtestops.db' }
    AllowedHosts = 'localhost;127.0.0.1;[::1]'
    Logging = @{ LogLevel = @{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning'; 'Microsoft.EntityFrameworkCore.Database.Command' = 'Warning' } }
}
[IO.File]::WriteAllText((Join-Path $web 'appsettings.json'), ($defaults | ConvertTo-Json -Depth 4), $utf8)
$blocked = Get-ChildItem -Recurse -Force -LiteralPath $bundle | Where-Object {
    ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $_.Name -match '^(App_Data|Library|\.git|\.env(\..*)?|secrets\.json|appsettings\..+\.json|UserSettings|Player_BackUp.*)$|\.(db(-.*)?|sqlite3?|pfx|p12|log)$'
}
if ($blocked) { throw "Refusing to include local state or links in the package. Inspect $($blocked[0].FullName)." }

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($bundle, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
$digest = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$digest  $label.zip" + [Environment]::NewLine, $utf8)
if (!$KeepBuildDirectory) {
    $staging = (Resolve-Path -LiteralPath (Split-Path $project -Parent)).Path
    $cacheRoot = (Get-Item -LiteralPath $cache).FullName
    if ((Split-Path $staging -Parent) -ne $cacheRoot -or (Split-Path $staging -Leaf) -notmatch '^pub-[a-f0-9]{16}$' -or
        $project -ne (Join-Path $staging 'PlaytestOps Arena') -or
        ((Get-Item -LiteralPath $staging).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected release staging path. Inspect $staging."
    }
    Remove-Item -LiteralPath $staging -Recurse -Force
}
[pscustomobject]@{ Package = $zip; SHA256 = $digest; ArenaBuild = $manifest.buildId; Version = $Version }
