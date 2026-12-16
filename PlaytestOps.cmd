@echo off
setlocal
rem Avoid inheriting incompatible PowerShell 7 modules in the Windows PowerShell child.
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
set "mode="
if /i "%~1"=="demo" set "mode=-Arena"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "%~dp0Tools\Start-Release.ps1" %mode%
set "result=%errorlevel%"
if not "%result%"=="0" if not "%PLAYTESTOPS_NO_BROWSER%"=="1" pause
exit /b %result%
