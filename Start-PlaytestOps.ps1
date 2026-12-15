param(
    [ValidateRange(1024, 65535)][int]$Port = 5286,
    [switch]$NoBuild,
    [switch]$Foreground,
    [switch]$Demo,
    [string]$DemoDirectory,
    [string]$UnityPath,
    [switch]$OpenBrowser,
    [string]$DatabasePath
)
$ErrorActionPreference = 'Stop'
$appRoot = Join-Path $PSScriptRoot 'PlaytestOps.Web'
$projectPath = Join-Path $appRoot 'PlaytestOps.Web.csproj'
$packaged = !(Test-Path -LiteralPath $projectPath)
$appDll = Join-Path $appRoot 'bin\Release\net10.0\PlaytestOps.Web.dll'
$appExe = Join-Path $appRoot 'PlaytestOps.Web.exe'
$historyPath = if ([string]::IsNullOrWhiteSpace($DatabasePath)) {
    if ($Demo) { Join-Path $appRoot 'App_Data\demo.db' }
    else { Join-Path $appRoot 'App_Data\playtestops.db' }
}
else {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DatabasePath)
}
$url = "http://localhost:$Port"
if (Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue) {
    throw "Port $Port is already in use. If PlaytestOps is already running, open $url. To use a different port, pass -Port <number>."
}
if (!$packaged -and !$NoBuild) {
    & dotnet build $projectPath --configuration Release --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw 'Dashboard build failed; no server was started.' }
}
if ($packaged -and !(Test-Path -LiteralPath $appExe -PathType Leaf)) { throw 'Extract the entire PlaytestOps package before launching.' }
if (!$packaged -and !(Test-Path -LiteralPath $appDll)) { throw 'Build the dashboard in Release before using -NoBuild.' }
$demoProject = $null
$entry = $url
if ($Demo) {
    $demoProject = Join-Path $PSScriptRoot 'Demo\PlaytestOps Arena'
    if (!$packaged -or $DemoDirectory -or $UnityPath) {
        $options = @{}
        if ($DemoDirectory) { $options.CacheDirectory = $DemoDirectory }
        if ($UnityPath) { $options.UnityPath = $UnityPath }
        $demoProject = & (Join-Path $PSScriptRoot 'Tools\Prepare-Demo.ps1') @options
    }
    $receipt = Get-Content -Raw -LiteralPath (Join-Path $demoProject 'demo.json') | ConvertFrom-Json
    if ($receipt.buildId -cnotmatch '^[a-f0-9]{32}$') { throw 'The Arena build ID is invalid.' }
    $entry = "$url/Streaming?buildId=$($receipt.buildId)&players=2"
}
if ($packaged) {
    $launcher = $appExe
    $arguments = @()
} else {
    $launcher = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $arguments = @($appDll)
}
$arguments += @('--contentRoot', $appRoot)
$logRoot = Join-Path $appRoot 'App_Data\logs'
New-Item -ItemType Directory -Path $logRoot -Force | Out-Null
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($historyPath)) | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$stdoutPath = Join-Path $logRoot "dashboard-$stamp.log"
$stderrPath = Join-Path $logRoot "dashboard-$stamp-errors.log"
$settings = @{
    ASPNETCORE_ENVIRONMENT = $(if ($packaged) { 'Production' } else { 'Development' })
    DOTNET_ENVIRONMENT = $(if ($packaged) { 'Production' } else { 'Development' })
    PlaytestOps__MigrateDatabase = 'true'
    PlaytestOps__DemoProject = $demoProject
    PlaytestOps__OpenBrowser = $(if ($OpenBrowser -and $Foreground) { 'true' } else { 'false' })
    ASPNETCORE_URLS = $url
    ConnectionStrings__DefaultConnection = ('Data Source="{0}"' -f $historyPath)
}
if ($Foreground) {
    # Keep the URL and host messages visible while background services poll SQLite.
    $queryLogging = 'Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command'
    if (-not [Environment]::GetEnvironmentVariable($queryLogging, 'Process')) {
        $settings[$queryLogging] = 'Warning'
    }
}
$previousSettings = @{}
try {
    foreach ($name in $settings.Keys) {
        $previousSettings[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
    }
    if ($Foreground) {
        Write-Host "Open $entry in your browser. Press Ctrl+C in this terminal to stop PlaytestOps."
        & $launcher @arguments
        if ($LASTEXITCODE -notin @(0, 130, -1073741510)) { throw "Dashboard exited with code $LASTEXITCODE." }
        return
    }
    $server = Start-Process -FilePath $launcher `
        -ArgumentList ($arguments | ForEach-Object { '"' + $_ + '"' }) `
        -WorkingDirectory $appRoot -WindowStyle Hidden `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -PassThru
}
finally {
    foreach ($name in $previousSettings.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousSettings[$name], 'Process')
    }
}
$ready = $false
for ($attempt = 0; $attempt -lt 100; $attempt++) {
    if ($server.HasExited) { break }
    try {
        $response = Invoke-WebRequest -UseBasicParsing "$url/Editors" -TimeoutSec 2
        if ($response.StatusCode -eq 200) { $ready = $true; break }
    }
    catch { Start-Sleep -Milliseconds 250 }
}
if (!$ready) {
    if (!$server.HasExited) { Stop-Process -Id $server.Id }
    $reason = Get-Content -LiteralPath $stderrPath -Tail 20 -ErrorAction SilentlyContinue | Where-Object { $_ -like 'Arena startup failed.*' } | Select-Object -First 1
    if ($reason) { throw $reason }
    throw "Dashboard did not become ready. Inspect $stderrPath and $stdoutPath."
}
if ($OpenBrowser) { Start-Process -FilePath $entry }
[pscustomobject]@{
    ProcessId = $server.Id
    Url = $entry
    SourceRoot = $PSScriptRoot
    Database = $historyPath
    OutputLog = $stdoutPath
    ErrorLog = $stderrPath
}
