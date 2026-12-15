# Build the first-party sample in its own workspace, without touching a paired project.
[CmdletBinding()]
param(
    [string]$CacheDirectory = (Join-Path $env:LOCALAPPDATA 'PlaytestOps\Arena'),
    [string]$UnityPath,
    [switch]$PrepareOnly,
    [switch]$FreshProject,
    [switch]$Rebuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sample = Join-Path $root 'Samples\PlaytestOpsArena'
$packages = Join-Path $root 'UnityPackages'
$archiveName = 'Mirror-96.0.1.unitypackage'
$mirrorHash = 'F8842CB14B4231170A6F60B7CD7F5F2537674431083BC1DAA70738BDE912557F'
$cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheDirectory)
$archive = Join-Path $cache $archiveName
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Test-ArenaOutput([string]$outputPath, [string]$buildId, [string]$sourceRevision) {
    foreach ($file in @('Player.exe','UnityPlayer.dll','Player_Data\boot.config','build-manifest.json',
                         '.playtestops-build','playtestops-streaming.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $outputPath $file) -PathType Leaf)) { return $false }
    }
    try {
        $manifest = Get-Content -LiteralPath (Join-Path $outputPath 'build-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $marker = Get-Content -LiteralPath (Join-Path $outputPath 'playtestops-streaming.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        return ($manifest.buildId -ceq $buildId -and $manifest.sourceRevision -ceq $sourceRevision -and
            $manifest.result -ceq 'Succeeded' -and $manifest.totalErrors -eq 0 -and !$manifest.artifactListTruncated -and
            $manifest.activeTarget -ceq 'StandaloneWindows64' -and $marker.buildGuid -and $marker.buildGuid -ceq $manifest.buildGuid -and
            $marker.protocolVersion -eq 1 -and $marker.packageVersion -ceq '0.1.0' -and
            $marker.capture -ceq 'framebuffer' -and $marker.transport -ceq 'webrtc' -and $marker.input -ceq 'input-system' -and
            'arena-kcp' -cin $marker.launchProfiles -and 'arena-load-v1' -cin $marker.launchProfiles -and
            'arena-soak-v1' -cin $marker.launchProfiles -and $marker.loadMaxPlayers -ge 32)
    } catch { return $false }
}

function Install-ArenaMirror([string]$assets) {
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        Write-Host 'Downloading Mirror 96.0.1 from MirrorNetworking.'
        $ProgressPreference = 'SilentlyContinue'
        $download = Join-Path $cache ([guid]::NewGuid().ToString('N') + '.download')
        try {
            $url = "https://github.com/MirrorNetworking/Mirror/releases/download/v96.0.1/$archiveName"
            Invoke-WebRequest -UseBasicParsing $url -OutFile $download -TimeoutSec 180
            if ((Get-FileHash -LiteralPath $download).Hash -ne $mirrorHash) { throw 'Mirror failed its SHA-256 check.' }
            Move-Item -LiteralPath $download -Destination $archive
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
        }
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne $mirrorHash) {
        throw "Unexpected Mirror archive at $archive. Move it aside to download a verified copy."
    }
    $scratch = Join-Path $cache ('extract-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($scratch) | Out-Null
    try {
        & tar.exe -xzf $archive -C $scratch
        if ($LASTEXITCODE -ne 0) { throw 'Could not unpack Mirror using the Windows tar.exe utility.' }
        $mirrorRoot = Join-Path $assets 'Mirror'
        foreach ($entry in [IO.Directory]::EnumerateDirectories($scratch)) {
            if ([IO.Path]::GetFileName($entry) -eq 'packagemanagermanifest') { continue }
            $name = [IO.File]::ReadAllText((Join-Path $entry 'pathname')).Trim()
            if ($name -notmatch '^Assets/Mirror(/|$)' -or $name -match '^Assets/Mirror/(Examples|Hosting|ScriptTemplates)(/|$)') { continue }
            $file = [IO.Path]::GetFullPath((Join-Path $assets $name.Substring(7)))
            if ($file -ne $mirrorRoot -and !$file.StartsWith($mirrorRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected Mirror package path.' }
            $part = Join-Path $entry 'asset'
            if ([IO.File]::Exists($part)) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file)) | Out-Null
                [IO.File]::Copy($part, $file)
            } else {
                [IO.Directory]::CreateDirectory($file) | Out-Null
            }
            [IO.File]::Copy((Join-Path $entry 'asset.meta'), ($file + '.meta'))
        }
    } finally {
        $resolved = (Resolve-Path -LiteralPath $scratch).Path
        if ($resolved -eq $scratch -and (Split-Path $resolved -Parent) -eq $cache -and (Split-Path $resolved -Leaf) -match '^extract-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}

$hash = [Security.Cryptography.SHA256]::Create()
try {
    $inputs = @(Get-Item -LiteralPath $PSCommandPath) + @(Get-ChildItem -File -Recurse -LiteralPath $sample, $packages | Sort-Object FullName)
    $receipts = foreach ($file in $inputs) {
        # Git for Windows can check out text as CRLF while a tag export uses LF.
        $digest = if ($file.Extension -in @('.ps1','.md','.txt','.cs','.json','.asmdef','.meta','.mat','.prefab','.asset','.unity')) {
            $content = [IO.File]::ReadAllText($file.FullName).Replace("`r`n", "`n")
            [BitConverter]::ToString($hash.ComputeHash($utf8.GetBytes($content))).Replace('-', '')
        } else { (Get-FileHash -LiteralPath $file.FullName).Hash }
        $file.FullName.Substring($root.Length) + ' ' + $digest
    }
    $revision = [BitConverter]::ToString($hash.ComputeHash($utf8.GetBytes(($receipts -join '|')))).Replace('-', '').ToLowerInvariant()
} finally { $hash.Dispose() }

# Release builds must never import a user's editable demo cache.
$leaf = if ($FreshProject) { 'pub-' + [guid]::NewGuid().ToString('N').Substring(0, 16) } else { $revision.Substring(0, 16) }
$homeDir = Join-Path $cache $leaf
if ($FreshProject -and (Test-Path -LiteralPath $homeDir)) { throw 'The release staging path is already occupied.' }
$project = Join-Path $homeDir 'PlaytestOps Arena'
$ready = Join-Path $homeDir 'project-ready.txt'
$receipt = Join-Path $project 'demo.json'
[IO.Directory]::CreateDirectory($homeDir) | Out-Null
$guard = [IO.File]::Open((Join-Path $homeDir 'prepare.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (!(Test-Path -LiteralPath $ready)) {
        $candidate = Join-Path $homeDir ('prepare-' + [guid]::NewGuid().ToString('N'))
        Copy-Item -LiteralPath $sample -Destination $candidate -Recurse
        Copy-Item -LiteralPath $packages -Destination (Join-Path $candidate 'LocalPackages') -Recurse
        $assets = Join-Path $candidate 'Assets'
        foreach ($driver in @('KcpArenaLoad','KcpArenaSoak')) {
            Copy-Item -LiteralPath (Join-Path $packages "com.playtestops.runtime\Samples~\$driver") -Destination (Join-Path $assets $driver) -Recurse
        }
        Copy-Item -LiteralPath (Join-Path $packages 'com.playtestops.editor\Samples~\BridgeSmokeTests') -Destination (Join-Path $assets 'BridgeSmokeTests') -Recurse
        Install-ArenaMirror $assets
        if (Test-Path -LiteralPath $project) { throw "An incomplete project already exists at $project. Choose another cache directory." }
        if ((Resolve-Path -LiteralPath $candidate).Path -ne $candidate -or (Split-Path $candidate -Parent) -ne $homeDir) { throw 'Unexpected staging directory.' }
        [IO.Directory]::Move($candidate, $project)
        [IO.File]::WriteAllText($ready, $revision, $utf8)
    }
    if ([IO.File]::ReadAllText($ready) -ne $revision) { throw 'Demo source fingerprint mismatch.' }
    Write-Host "Unity sample project: $project"
    if ($PrepareOnly) { return $project }
    if (!$Rebuild -and (Test-Path -LiteralPath $receipt)) {
        $saved = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
        if ($saved.buildId -cmatch '^[0-9a-f]{32}$' -and $saved.revision -ceq $revision -and
            (Test-ArenaOutput (Join-Path $project "Builds\PlaytestOps\$($saved.buildId)") $saved.buildId $revision)) {
            return $project
        }
        Write-Host 'The cached build is missing files or capabilities. Building a new Arena player.'
    }
    $build = [guid]::NewGuid().ToString('N')
    $log = Join-Path $homeDir "build-$build.log"
    $arguments = @('-nographics','-buildTarget','Win64','-executeMethod','PlaytestOps.Editor.WindowsBuildExecution.BuildForPipeline','-playtestOpsBuildId',$build,'-playtestOpsSourceRevision',$revision)
    Write-Host "Building the KCP arena. First import can take several minutes. Unity log: $log"
    if (!$UnityPath -and (Get-Command unity -CommandType Application -ErrorAction SilentlyContinue)) {
        & unity run $project --timeout 1800 --log-file $log --no-tail -- @arguments | Out-Host
        $code = $LASTEXITCODE
    } else {
        if (!$UnityPath) { $UnityPath = Join-Path $env:ProgramFiles 'Unity\Hub\Editor\6000.6.0f1\Editor\Unity.exe' }
        if (!(Test-Path -LiteralPath $UnityPath -PathType Leaf)) { throw 'Install Unity 6000.6.0f1 with Windows build support or pass -UnityPath with its Unity.exe path.' }
        $editorArgs = @('-batchmode','-quit','-projectPath',('"' + $project + '"'),'-logFile',('"' + $log + '"')) + $arguments
        $process = Start-Process -FilePath $UnityPath -ArgumentList $editorArgs -WindowStyle Hidden -PassThru -Wait
        $code = $process.ExitCode
    }
    $output = Join-Path $project "Builds\PlaytestOps\$build"
    if ($code -ne 0 -or !(Test-Path -LiteralPath (Join-Path $output 'build-manifest.json'))) {
        throw "Arena build failed (exit $code). Check $log and make sure this sample is closed in the Editor."
    }
    if (Select-String -LiteralPath $log -Pattern 'Unable to parse file (?:ProjectSettings|Assets)[\\/]|\[Parser Failure at line' -Quiet) {
        throw "Unity could not parse a sample project file. Inspect $log before using this build."
    }
    if (!(Test-ArenaOutput $output $build $revision)) {
        throw 'The Arena must support KCP streaming, soak tests and at least the 32-player load milestone.'
    }
    $json = [ordered]@{ buildId = $build; revision = $revision } | ConvertTo-Json
    [IO.File]::WriteAllText($receipt, $json, $utf8)
    return $project
} finally { $guard.Dispose() }
