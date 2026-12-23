@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
set "FIRST_ARG=%~1"

rem If user dragged BaoMiHua.exe onto this script, pass it as -ExePath
if /I "%~nx1"=="BaoMiHua.exe" (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%LaunchBaoMiHua.ps1" -ExePath "%~1"
    exit /b %ERRORLEVEL%
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%LaunchBaoMiHua.ps1" %*
exit /b %ERRORLEVEL%
