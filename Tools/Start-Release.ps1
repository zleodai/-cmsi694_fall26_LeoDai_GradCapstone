#requires -Version 5.1
# Use the published, self-contained Windows build. For a source build use Start-PlaytestOps.ps1.
[CmdletBinding()]
param([switch]$Arena, [ValidateRange(1024, 65535)][int]$Port)

$ErrorActionPreference = 'Stop'
$release = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Distribution\windows-demo.json') | ConvertFrom-Json
$version = $release.version
if ($version -cnotmatch '^[0-9][a-zA-Z0-9.-]{0,55}$' -or $release.sha256 -cnotmatch '^[0-9a-f]{64}$') {
    throw 'Invalid Windows demo version or checksum.'
}
$label = "PlaytestOps-$version-win-x64"
$url = "https://github.com/zleodai/-cmsi694_fall26_LeoDai_GradCapstone/releases/download/v$version/$label.zip"
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitOperatingSystem) {
    throw 'The packaged PlaytestOps demo requires Windows x64.'
}

$cache = Join-Path $env:LOCALAPPDATA 'PlaytestOps'
$install = Join-Path $cache $version
if (!$Port) { $Port = if ($Arena) { 5287 } else { 5286 } }

function Install-PlaytestOpsRelease {
    [IO.Directory]::CreateDirectory($cache) | Out-Null
    # Stage beside the destination so a failed download never becomes a runnable install.
    $stage = Join-Path $cache ('tmp-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
    $work = New-Item -ItemType Directory -Path $stage
    try {
        $zip = Join-Path (Split-Path $PSScriptRoot -Parent) "$label.zip"
        if (!(Test-Path -LiteralPath $zip -PathType Leaf)) {
            $zip = Join-Path $stage 'download.zip'
            Write-Host "First run: downloading the Windows demo (115 MiB) from GitHub."
            $ProgressPreference = 'SilentlyContinue'
            $protocol = [Net.ServicePointManager]::SecurityProtocol
            [Net.ServicePointManager]::SecurityProtocol = $protocol -bor [Net.SecurityProtocolType]::Tls12
            try { Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip -TimeoutSec 600 }
            catch { throw "Download failed. Put $label.zip beside Try-Arena.cmd and try again. Download: $url" }
            finally { [Net.ServicePointManager]::SecurityProtocol = $protocol }
        }
        Write-Host 'Verifying the release checksum...'
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $release.sha256) {
            throw "Checksum mismatch. Nothing was installed. Download a fresh copy from $url"
        }
        Write-Host "Extracting to $install"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
        $source = Join-Path $stage $label
        try { [IO.Directory]::Move($source, $install) }
        catch [IO.IOException] {
            # Another launcher may have just finished the same atomic installation.
            if (!(Test-Path -LiteralPath $install -PathType Container)) { throw }
        }
    } finally {
        $owned = Get-Item -LiteralPath $work.FullName -Force
        if ($owned.Parent.FullName -eq $cache -and $owned.Name -cmatch '^tmp-[a-f0-9]{12}$' -and
            !($owned.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $owned.FullName -Recurse -Force
        }
    }
}

if (!(Test-Path -LiteralPath $install)) { Install-PlaytestOpsRelease }
foreach ($file in 'Start-PlaytestOps.ps1','PlaytestOps.Web\PlaytestOps.Web.exe','Demo\PlaytestOps Arena\demo.json') {
    if (!(Test-Path -LiteralPath (Join-Path $install $file) -PathType Leaf)) {
        throw "Incomplete installation. Stop PlaytestOps, rename $install to keep its data, then launch again."
    }
}

& (Join-Path $install 'Start-PlaytestOps.ps1') -Port $Port -Foreground -Demo:$Arena -OpenBrowser:($env:PLAYTESTOPS_NO_BROWSER -ne '1')
