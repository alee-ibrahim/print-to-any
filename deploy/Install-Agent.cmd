@echo off
REM Double-click to install the capture agent on this PC.
REM
REM Reads agent-config.json sitting beside it for the server URL and API key, so
REM neither appears on a command line. Self-elevates, and forces the 64-bit
REM PowerShell host because the printer cmdlets misbehave in a 32-bit host on
REM 64-bit Windows.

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

"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Agent.ps1"

echo.
echo Press any key to close.
pause >nul
