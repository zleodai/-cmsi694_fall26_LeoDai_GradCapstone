@echo off
setlocal
pushd "%~dp0PlaytestOps.Web" || exit /b 1
set "DOTNET_ENVIRONMENT=Production"
set "ASPNETCORE_ENVIRONMENT=Production"
set "PlaytestOps__MigrateDatabase=true"
set "PlaytestOps__OpenBrowser=true"
if "%PLAYTESTOPS_NO_BROWSER%"=="1" set "PlaytestOps__OpenBrowser=false"
set "PlaytestOps__DemoProject="
set "ConnectionStrings__DefaultConnection=Data Source=App_Data\playtestops.db"
set "ASPNETCORE_URLS=http://localhost:5286"
if /i "%~1"=="demo" (
  set "PlaytestOps__DemoProject=%~dp0Demo\PlaytestOps Arena"
  set "ConnectionStrings__DefaultConnection=Data Source=App_Data\demo.db"
  set "ASPNETCORE_URLS=http://localhost:5287"
)
echo PlaytestOps is starting at %ASPNETCORE_URLS%
echo Keep this window open. Press Ctrl+C here to stop the dashboard.
"%~dp0PlaytestOps.Web\PlaytestOps.Web.exe" --urls %ASPNETCORE_URLS%
set "result=%errorlevel%"
popd
if not "%result%"=="0" if not "%PLAYTESTOPS_NO_BROWSER%"=="1" pause
exit /b %result%
