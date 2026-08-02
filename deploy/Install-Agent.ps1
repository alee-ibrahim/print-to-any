<#
.SYNOPSIS
    Installs the capture queue and the capture agent service. Runs as SYSTEM.

.DESCRIPTION
    One Intune Win32 app covers both x64 and ARM64: the correct binary is chosen
    from the OS architecture at install time, so no applicability rules or
    duplicate apps are needed. Snapdragon laptops get a native ARM64 build rather
    than running under Prism emulation.

    Order matters. The queue is created first, so the service never starts against
    a queue that does not exist yet.

.EXAMPLE
    .\Install-Agent.ps1 -ServerUrl https://print.example.org -ApiKey <key>
#>
[CmdletBinding()]
param(
    # Both optional: by default they come from agent-config.json next to this
    # script, which Build-AgentPackage.ps1 generates. Keeping the key off the
    # command line keeps it out of process listings and Intune's logs.
    [string]$ServerUrl,
    [string]$ApiKey,

    [string]$QueueName,
    [string]$InstallDir = 'C:\Program Files\PrintToAny',
    [string]$DataRoot = 'C:\ProgramData\PrintToAny',
    [string]$ServiceName = 'PrintToAnyAgent',
    [string]$RegKey = 'HKLM:\SOFTWARE\PrintToAny',
    [int]$AgentVersion = 1
)

$ErrorActionPreference = 'Stop'

# Fill anything not passed explicitly from the bundled config. Explicit arguments
# still win, so automation can override.
$bundled = Join-Path $PSScriptRoot 'agent-config.json'
if (Test-Path $bundled) {
    $b = Get-Content $bundled -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $ServerUrl -and $b.serverUrl) { $ServerUrl = $b.serverUrl }
    if (-not $ApiKey    -and $b.apiKey)    { $ApiKey    = $b.apiKey }
    if (-not $QueueName -and $b.queueName) { $QueueName = $b.queueName }
}
if (-not $QueueName) { $QueueName = 'Print Anywhere' }

if (-not $ServerUrl -or -not $ApiKey) {
    throw @"
No server URL or API key.

Expected agent-config.json beside this script. Build the package with:
    deploy\Build-AgentPackage.ps1

Or pass them explicitly:
    Install-Agent.ps1 -ServerUrl https://printsrv.example.org -ApiKey <key>
"@
}

$logDir = Join-Path $DataRoot 'logs'
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
Start-Transcript -Path (Join-Path $logDir ('install-agent-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))) -Force | Out-Null

function Write-Step { param([string]$Message) Write-Host "[agent] $Message" }

$exitCode = 0
try {
    Write-Step "Running as: $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"

    # ------------------------------------------------- pick the architecture

    $osArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    Write-Step "OS architecture: $osArch"

    $rid = switch ($osArch) {
        'X64'   { 'win-x64' }
        'Arm64' { 'win-arm64' }
        default { throw "Unsupported OS architecture '$osArch'. Only x64 and ARM64 are published." }
    }
    Write-Step "Selected build: $rid"

    $sourceExe = Join-Path $PSScriptRoot "$rid\PrintToAny.Agent.exe"
    if (-not (Test-Path $sourceExe)) {
        throw "Missing binary for this architecture: $sourceExe. Build the package with deploy\Build-AgentPackage.ps1."
    }

    # --------------------------------------------------- queue first, always

    $queueScript = Join-Path $PSScriptRoot 'Install-CaptureQueue.ps1'
    if (-not (Test-Path $queueScript)) { throw "Missing $queueScript" }

    Write-Step "Installing capture queue '$QueueName'"
    & $queueScript -QueueName $QueueName -DataRoot $DataRoot -ServerUrl $ServerUrl -ApiKey $ApiKey
    if ($LASTEXITCODE -ne 0) { throw "Capture queue install failed (exit $LASTEXITCODE). Not installing the service against a missing queue." }

    # ------------------------------------------------------- stop if present

    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Step "Service '$ServiceName' exists (status $($existing.Status)); stopping for upgrade"
        if ($existing.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
            $existing.WaitForStatus('Stopped', '00:00:30')
        }
    }

    # ------------------------------------------------------- copy the binary

    if (-not (Test-Path $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
    $targetExe = Join-Path $InstallDir 'PrintToAny.Agent.exe'
    Write-Step "Copying agent to $targetExe"
    Copy-Item -Path $sourceExe -Destination $targetExe -Force

    # ------------------------------------------------------ register service

    if (-not $existing) {
        Write-Step "Creating service '$ServiceName' as LocalSystem"
        # LocalSystem is required: reading other users' spooled jobs needs it, and
        # it is why capture involves no per-user credential at all.
        New-Service -Name $ServiceName `
                    -BinaryPathName "`"$targetExe`"" `
                    -DisplayName 'Print to Any - Capture Agent' `
                    -Description 'Collects held print jobs from the Print Anywhere queue and uploads them for release.' `
                    -StartupType Automatic | Out-Null
    }
    else {
        Write-Step "Updating existing service binary path"
        & sc.exe config $ServiceName binPath= "`"$targetExe`"" start= auto | Out-Null
    }

    # Restart on failure rather than leaving jobs uncollected: 1min, 1min, 1min,
    # counter resets daily.
    & sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null

    Write-Step "Starting '$ServiceName'"
    Start-Service -Name $ServiceName
    (Get-Service -Name $ServiceName).WaitForStatus('Running', '00:00:30')

    # ------------------------------------------------------------- detection

    if (-not (Test-Path $RegKey)) { New-Item -Path $RegKey -Force | Out-Null }
    Set-ItemProperty -Path $RegKey -Name 'AgentVersion'      -Value $AgentVersion -Type DWord
    Set-ItemProperty -Path $RegKey -Name 'AgentArchitecture' -Value $rid
    Set-ItemProperty -Path $RegKey -Name 'AgentInstalledUtc' -Value (Get-Date).ToUniversalTime().ToString('o')

    $svc = Get-Service -Name $ServiceName
    Write-Step "SUCCESS: service '$($svc.Name)' is $($svc.Status), build $rid"
    Write-Step "Agent logs go to the Windows Event Log, source 'PrintToAnyAgent'"
}
catch {
    Write-Host "[agent] FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host $_.ScriptStackTrace
    $exitCode = 1
}
finally {
    Stop-Transcript | Out-Null
}

exit $exitCode
