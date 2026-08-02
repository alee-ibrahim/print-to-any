<#
.SYNOPSIS
    Deploys the local "Print Anywhere" capture queue. Runs as SYSTEM via Intune.

.DESCRIPTION
    Creates the single queue every user prints to. Jobs are held locally, never
    printed here, and picked up by the capture agent.

    Design notes that matter:

    * The driver is INBOX. 'Microsoft XPS Document Writer v4' ships with Windows,
      so there is no driver package, no pnputil, no EV certificate and no
      attestation signing. It also exposes 110 paper forms including A4 - unlike
      'Microsoft enhanced Point and Print compatibility driver', which offers 2
      and no A4, and would silently coerce every job to Letter.

    * The queue is NOT shared. Printer sharing is blocked estate-wide by the
      PrintNightmare GPO (RegisterSpoolerRemoteRpcEndPoint = 2), so capture is
      local on each PC and the agent uploads over HTTPS instead.

    * The port is LPT1 deliberately. Any port that cannot drain would do, but a
      dead parallel port ERRORS on an accidental resume, holding the job in the
      queue. A 'nul:' port would silently destroy the document instead.

    * The queue is paused so jobs are held. The agent must re-assert this on
      startup - a user with Manage Printers rights can resume it, and an
      unpaused capture queue quietly discards work to LPT1.

.PARAMETER QueueName
    Name users see in the print dialog.

.PARAMETER DataRoot
    Where the agent stores captured jobs. ACLed to SYSTEM and Administrators
    only - these files are the documents themselves, in the clear, until the
    agent encrypts and uploads them.

.EXAMPLE
    # Intune Win32 app, install context System, 64-bit host:
    #   Install: %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-CaptureQueue.ps1
    # Detection rule (registry):
    #   HKLM\SOFTWARE\PrintToAny  value: QueueVersion  equals  1

.NOTES
    Idempotent - safe to re-run. Exit 0 on success, 1 on failure, so Intune
    reports accurately.
#>
[CmdletBinding()]
param(
    [string]$QueueName = 'Print Anywhere',
    [string]$PortName = 'LPT1',
    [string]$DriverName = 'Microsoft XPS Document Writer v4',

    # Holds agent.json (which carries the API key). ACLed to SYSTEM +
    # Administrators with inheritance broken. No document ever lands here - the
    # agent reads spool bytes straight from the spooler and uploads them.
    [string]$DataRoot = 'C:\ProgramData\PrintToAny',

    # Supply both to write agent.json. Omit both for a queue-only install.
    [string]$ServerUrl,
    [string]$ApiKey,

    [string]$RegKey = 'HKLM:\SOFTWARE\PrintToAny',
    [int]$QueueVersion = 1
)

$LogPath = Join-Path $DataRoot 'logs'

$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------ logging

if (-not (Test-Path $LogPath)) { New-Item -ItemType Directory -Path $LogPath -Force | Out-Null }
$logFile = Join-Path $LogPath ('install-{0:yyyyMMdd-HHmmss}.log' -f (Get-Date))
Start-Transcript -Path $logFile -Force | Out-Null

function Write-Step { param([string]$Message) Write-Host "[install] $Message" }

$exitCode = 0
try {
    Write-Step "Running as: $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"
    Write-Step "Process bitness: $(if ([Environment]::Is64BitProcess) { '64-bit' } else { '32-BIT' })"

    if (-not [Environment]::Is64BitProcess -and [Environment]::Is64BitOperatingSystem) {
        throw "Running in a 32-bit PowerShell host on 64-bit Windows. The printer cmdlets will not behave correctly. Relaunch via %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe."
    }

    # -------------------------------------------------------------- spooler

    $spooler = Get-Service -Name Spooler
    if ($spooler.Status -ne 'Running') {
        Write-Step "Spooler is $($spooler.Status) - starting it"
        Start-Service -Name Spooler
        (Get-Service -Name Spooler).WaitForStatus('Running', '00:00:30')
    }

    # --------------------------------------------------------------- driver

    if (-not (Get-PrinterDriver -Name $DriverName -ErrorAction SilentlyContinue)) {
        Write-Step "Staging inbox driver '$DriverName' from the driver store"
        Add-PrinterDriver -Name $DriverName
    }
    else {
        Write-Step "Driver '$DriverName' already present"
    }

    # Fail loudly rather than deploying a queue that cannot express A4.
    # This is the check whose absence cost us a wrong driver choice once.

    # ----------------------------------------------------------------- port

    if (-not (Get-PrinterPort -Name $PortName -ErrorAction SilentlyContinue)) {
        Write-Step "Creating port '$PortName'"
        Add-PrinterPort -Name $PortName
    }
    else {
        Write-Step "Port '$PortName' already present"
    }

    # ---------------------------------------------------------------- queue

    $queue = Get-Printer -Name $QueueName -ErrorAction SilentlyContinue
    if (-not $queue) {
        Write-Step "Creating queue '$QueueName'"
        Add-Printer -Name $QueueName -DriverName $DriverName -PortName $PortName
    }
    else {
        Write-Step "Queue '$QueueName' already exists"
        if ($queue.DriverName -ne $DriverName -or $queue.PortName -ne $PortName) {
            Write-Step "  reconfiguring: driver '$($queue.DriverName)' -> '$DriverName', port '$($queue.PortName)' -> '$PortName'"
            Set-Printer -Name $QueueName -DriverName $DriverName -PortName $PortName
        }
    }

    # Never shared - sharing is blocked by policy and capture is local.
    Set-Printer -Name $QueueName -Shared $false -Published $false

    # Verify form capability before declaring success.
    $cim = Get-CimInstance -ClassName Win32_Printer -Filter "Name='$($QueueName.Replace("'","''"))'"
    $papers = @($cim.PrinterPaperNames)
    Write-Step "Paper forms: $($papers.Count) (A4 present: $($papers -contains 'A4'))"
    if ($papers -notcontains 'A4') {
        throw "Driver '$DriverName' does not offer A4 on this machine. Every captured job would be coerced to another size. Aborting rather than deploying a broken queue."
    }

    Write-Step "Setting default paper to A4"
    Set-PrintConfiguration -PrinterName $QueueName -PaperSize A4

    # ---------------------------------------------------------------- pause

    # Held, not printed. Belt and braces with the dead port.
    $result = Invoke-CimMethod -InputObject $cim -MethodName Pause
    if ($result.ReturnValue -ne 0) {
        throw "Failed to pause '$QueueName' (ReturnValue=$($result.ReturnValue)). An unpaused capture queue discards jobs to $PortName."
    }
    Write-Step "Queue paused - jobs will be held"

    # ----------------------------------------------------- data dir + config

    # The agent reads spool bytes straight out of the spooler and uploads them,
    # so no document is ever written here. What IS here is agent.json holding the
    # API key - so the ROOT must be locked down, not just a subdirectory.
    if (-not (Test-Path $DataRoot)) {
        Write-Step "Creating $DataRoot"
        New-Item -ItemType Directory -Path $DataRoot -Force | Out-Null
    }

    Write-Step "Locking down ACLs on $DataRoot (SYSTEM + Administrators only)"
    $acl = Get-Acl -Path $DataRoot
    $acl.SetAccessRuleProtection($true, $false)   # break inheritance, drop inherited rules
    foreach ($rule in @($acl.Access)) { $null = $acl.RemoveAccessRule($rule) }
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {   # LocalSystem, BUILTIN\Administrators
        $account = New-Object System.Security.Principal.SecurityIdentifier($sid)
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
            $account, 'FullControl',
            'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    }
    Set-Acl -Path $DataRoot -AclObject $acl

    if ($ServerUrl -and $ApiKey) {
        $configPath = Join-Path $DataRoot 'agent.json'
        Write-Step "Writing agent config to $configPath"
        $config = [ordered]@{
            Agent = [ordered]@{
                QueueName = $QueueName
                ServerUrl = $ServerUrl
                ApiKey    = $ApiKey
            }
        }
        # Inherits the locked-down ACL from $DataRoot.
        $config | ConvertTo-Json -Depth 4 | Set-Content -Path $configPath -Encoding utf8
    }
    else {
        Write-Step "No -ServerUrl/-ApiKey supplied; skipping agent.json (queue-only install)"
    }

    # -------------------------------------------------- detection marker

    if (-not (Test-Path $RegKey)) { New-Item -Path $RegKey -Force | Out-Null }
    Set-ItemProperty -Path $RegKey -Name 'QueueName'    -Value $QueueName
    Set-ItemProperty -Path $RegKey -Name 'QueueVersion' -Value $QueueVersion -Type DWord
    Set-ItemProperty -Path $RegKey -Name 'DataRoot'     -Value $DataRoot
    Set-ItemProperty -Path $RegKey -Name 'InstalledUtc' -Value (Get-Date).ToUniversalTime().ToString('o')

    $final = Get-Printer -Name $QueueName
    Write-Step "SUCCESS: '$($final.Name)' status=$($final.PrinterStatus) driver=$($final.DriverName) port=$($final.PortName) shared=$($final.Shared)"
}
catch {
    Write-Host "[install] FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host $_.ScriptStackTrace
    $exitCode = 1
}
finally {
    Stop-Transcript | Out-Null
}

exit $exitCode
