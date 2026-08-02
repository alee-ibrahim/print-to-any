@echo off
REM Double-clickable server setup. Self-elevates, then runs Setup-Server.ps1.
REM
REM 64-bit PowerShell is forced via sysnative: the printer cmdlets misbehave in a
REM 32-bit host on 64-bit Windows, and a half-configured print queue is worse than
REM a clear refusal.

net session >nul 2>&1
if %errorLevel% neq 0 (
    echo Requesting administrator rights...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\sysnative\WindowsPowerShell\v1.0\powershell.exe" (
    set "PS=%SystemRoot%\sysnative\WindowsPowerShell\v1.0\powershell.exe"
)

"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Setup-Server.ps1"

echo.
echo Press any key to close.
pause >nul
