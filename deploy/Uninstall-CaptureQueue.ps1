<#
.SYNOPSIS
    Removes the local "Print Anywhere" capture queue. Runs as SYSTEM via Intune.

.DESCRIPTION
    Reverses Install-CaptureQueue.ps1 and Install-Agent.ps1.

    Held jobs are discarded, and the data directory is removed - it holds
    agent.json, which carries the API key. -KeepData leaves it for diagnostics.

    No documents are stored on the client: the agent reads spool bytes straight
    from the spooler and uploads them, so anything not yet uploaded lives only in
    the held queue and goes when the queue does.

    The LPT1 port and the inbox driver are left in place: both are stock Windows
    components that other queues may rely on.
#>
[CmdletBinding()]
param(
    [string]$QueueName = 'Print Anywhere',
    [string]$DataRoot = 'C:\ProgramData\PrintToAny',
    [string]$InstallDir = 'C:\Program Files\PrintToAny',
    [string]$ServiceName = 'PrintToAnyAgent',
    [string]$RegKey = 'HKLM:\SOFTWARE\PrintToAny',
    [switch]$KeepData
)

$LogPath = Join-Path $DataRoot 'logs'

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $LogPath)) { New-Item -ItemType Directory -Path $LogPath -Force | Out-Null }
Start-Transcript -Path (Join-Path $LogPath ('uninstall-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) -Force | Out-Null

function Write-Step { param([string]$Message) Write-Host "[uninstall] $Message" }

$exitCode = 0
try {
    Write-Step "Running as: $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"

    # Stop the agent before removing the queue it is polling, so it cannot log a
    # stream of errors about a queue that has just vanished.
    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($service) {
        Write-Step "Stopping and removing service '$ServiceName'"
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            try { $service.WaitForStatus('Stopped', '00:00:30') } catch { }
        }
        & sc.exe delete $ServiceName | Out-Null
    }
    else {
        Write-Step "Service '$ServiceName' not present"
    }

    $queue = Get-Printer -Name $QueueName -ErrorAction SilentlyContinue
    if ($queue) {
        $jobs = @(Get-PrintJob -PrinterName $QueueName -ErrorAction SilentlyContinue)
        if ($jobs.Count -gt 0) {
            Write-Step "Discarding $($jobs.Count) held job(s) - these were never released"
            foreach ($job in $jobs) {
                try { Remove-PrintJob -PrinterName $QueueName -ID $job.Id }
                catch { Write-Step "  could not remove job $($job.Id): $($_.Exception.Message)" }
            }
        }
        Write-Step "Removing queue '$QueueName'"
        Remove-Printer -Name $QueueName
    }
    else {
        Write-Step "Queue '$QueueName' not present"
    }

    if (Test-Path $InstallDir) {
        Write-Step "Removing $InstallDir"
        Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path $DataRoot) {
        if ($KeepData) {
            Write-Step "WARNING: -KeepData set. agent.json still holds the API key in $DataRoot"
        }
        else {
            # agent.json carries the shared API key - leaving it on a decommissioned
            # machine is the whole reason this branch exists.
            Write-Step "Removing $DataRoot (including agent.json and its API key)"
            Stop-Transcript | Out-Null
            Remove-Item -Path $DataRoot -Recurse -Force -ErrorAction SilentlyContinue
            $script:transcriptStopped = $true
        }
    }

    if (Test-Path $RegKey) {
        Write-Step "Removing detection marker $RegKey"
        Remove-Item -Path $RegKey -Recurse -Force
    }

    Write-Step "Port and inbox driver left in place (stock Windows components)"
    Write-Step 'SUCCESS'
}
catch {
    Write-Host "[uninstall] FAILED: $($_.Exception.Message)" -ForegroundColor Red
    $exitCode = 1
}
finally {
    # The transcript lives under DataRoot, so it may already have been stopped and
    # the directory removed above.
    if (-not $script:transcriptStopped) { try { Stop-Transcript | Out-Null } catch { } }
}

exit $exitCode
