<#
.SYNOPSIS
    Bulk-creates the physical printer queues on the print server from a CSV.

.DESCRIPTION
    Release targets are ordinary local Windows print queues on the print server.
    There is deliberately no web UI for creating them: queue creation needs a
    driver decision per model and is an infrastructure task, not something to
    click through fifty times. This script is that task.

    For each row it creates a Standard TCP/IP port and a queue, and sets the
    Location field. Idempotent - existing queues are left alone unless -Force.

    Nothing is shared. Sharing is blocked estate-wide by the PrintNightmare GPO,
    and this design does not need it: the server drives its own local queues on
    the user's behalf.

.PARAMETER Path
    CSV with columns: Name, Address, Driver, Location, DriverInf
      Name      - queue name on the server, e.g. 2F-FIN-BRO-L3551CDW
      Address   - hostname or IP. Prefer a DNS name: printer addresses here are
                  not DHCP-reserved, and a queue pointing at a stale IP prints
                  nowhere.
      Driver    - exact driver name. See -ListDrivers for what is already here.
      Location  - optional, e.g. "2F - Finance". Only groups the fallback picker;
                  the QR sticker label is set in the web UI and does not need it.
      DriverInf - optional path to the driver's .inf. If the driver is not
                  installed yet, it is staged from here automatically.

.NOTES ON DRIVERS
    A queue cannot be created before its driver exists on this server -
    Add-Printer fails outright. Three ways to get one there, best first:

    1. INF package, no vendor installer.
       Download the vendor's "driver only" or "Add Print Wizard" package, unzip
       it, and put the .inf path in the CSV's DriverInf column. This script then
       stages it with pnputil and registers it with the spooler. No vendor tray
       applications, no bundled toolbars, nothing running in the background.

    2. Microsoft IPP Class Driver - no vendor driver at all.
       Inbox, and works with any IPP Everywhere or AirPrint printer. Put
       "Microsoft IPP Class Driver" in the Driver column. Fewer paper sizes and
       no vendor finishing options, but zero driver management. Good for a
       mixed estate where chasing per-model drivers is not worth it.

    3. The vendor's own installer.
       Last resort. It usually creates its own queue and installs software you
       do not want on a server. If you must, install it, delete the queue it
       created, then run this script to create a clean one.

    Only THIS server needs vendor drivers - it does all the rendering. Client
    PCs never get them.

.EXAMPLE
    .\Add-PhysicalPrinters.ps1 -ListDrivers
    .\Add-PhysicalPrinters.ps1 -Path .\printers.csv -WhatIf
    .\Add-PhysicalPrinters.ps1 -Path .\printers.csv

.EXAMPLE
    # Discover what is actually on a subnet before writing the CSV. The IPP probe
    # reports each device's real name, location and supported formats.
    Import-Module ..\tools\IppClient.psm1
    Get-IppPrinterAttributes -Url http://10.0.20.16:631/ipp/print

.NOTES
    Needs an elevated session. Run on the print server.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium')]
param(
    [string]$Path,
    [switch]$ListDrivers,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

function Test-Elevated {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object System.Security.Principal.WindowsPrincipal($identity)).IsInRole(
        [System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

if ($ListDrivers) {
    Write-Host "`nInstalled print drivers on this server:`n" -ForegroundColor Cyan
    Get-PrinterDriver | Select-Object Name, MajorVersion | Sort-Object Name | Format-Table -AutoSize
    Write-Host @"
Use the exact Name in the CSV's Driver column. If a model's driver is missing,
install it on the server first - the server is the only machine that needs vendor
drivers, because it does the rendering. Clients only ever need the inbox capture
driver.
"@ -ForegroundColor DarkGray
    return
}

if (-not $Path) { throw "-Path is required (or use -ListDrivers). See: Get-Help .\Add-PhysicalPrinters.ps1" }
if (-not (Test-Path $Path)) { throw "CSV not found: $Path" }
if (-not (Test-Elevated)) { throw "This needs an elevated PowerShell session (Run as Administrator)." }

$rows = @(Import-Csv -Path $Path)
if ($rows.Count -eq 0) { throw "CSV is empty: $Path" }

foreach ($column in @('Name', 'Address', 'Driver')) {
    if ($rows[0].PSObject.Properties.Name -notcontains $column) {
        throw "CSV is missing required column '$column'. Required: Name, Address, Driver. Optional: Location, DriverInf."
    }
}

function Install-DriverFromInf {
    <#
      Stages a driver package into the Windows driver store and registers it with
      the spooler. Two distinct steps that are easy to confuse:

        pnputil /add-driver  puts the package in the driver store
        Add-PrinterDriver    makes the spooler aware of it by name

      Doing only the first leaves Add-Printer still failing with "unknown driver",
      which is a confusing place to end up.
    #>
    param([string]$DriverName, [string]$InfPath)

    if (-not (Test-Path $InfPath)) {
        Write-Warning "  driver INF not found: $InfPath"
        return $false
    }

    Write-Host "  staging driver from $InfPath" -ForegroundColor DarkGray
    $output = & pnputil.exe /add-driver "$InfPath" /install 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "  pnputil failed: $($output -join ' ')"
        return $false
    }

    try {
        Add-PrinterDriver -Name $DriverName -ErrorAction Stop
        Write-Host "  registered driver '$DriverName'" -ForegroundColor Green
        return $true
    }
    catch {
        Write-Warning @"
  the package staged, but the spooler does not recognise the name '$DriverName'.
  The Driver column must match the driver's name EXACTLY as the INF declares it.
  Look inside $InfPath for the model lines, or run -ListDrivers after staging.
  Reported: $($_.Exception.Message)
"@
        return $false
    }
}

$installedDrivers = @(Get-PrinterDriver | Select-Object -ExpandProperty Name)
$created = 0; $skipped = 0; $failed = 0

foreach ($row in $rows) {
    $name = $row.Name.Trim()
    $address = $row.Address.Trim()
    $driver = $row.Driver.Trim()
    $location = if ($row.PSObject.Properties.Name -contains 'Location') { "$($row.Location)".Trim() } else { '' }

    if (-not $name -or -not $address -or -not $driver) {
        Write-Warning "Skipping row with a blank Name, Address or Driver: '$name'"
        $failed++
        continue
    }

    if ($installedDrivers -notcontains $driver) {
        # Inbox drivers are in the driver store already and only need registering
        # with the spooler - no INF, no download.
        $staged = $false
        try {
            Add-PrinterDriver -Name $driver -ErrorAction Stop
            Write-Host "  registered inbox driver '$driver'" -ForegroundColor Green
            $staged = $true
        }
        catch { }

        if (-not $staged) {
            $inf = if ($row.PSObject.Properties.Name -contains 'DriverInf') { "$($row.DriverInf)".Trim() } else { '' }
            if ($inf) { $staged = Install-DriverFromInf -DriverName $driver -InfPath $inf }
        }

        if (-not $staged) {
            Write-Warning @"
'$name': driver '$driver' is not on this server.

Pick one:
  * add a DriverInf column pointing at the vendor's .inf and re-run - the driver
    is staged automatically, with no vendor installer
  * use "Microsoft IPP Class Driver" instead, which is inbox and needs nothing
    installed, if this printer supports IPP Everywhere or AirPrint
  * run -ListDrivers to see the exact spelling of what is already here
"@
            $failed++
            continue
        }

        $installedDrivers += $driver
    }

    $existing = Get-Printer -Name $name -ErrorAction SilentlyContinue
    if ($existing -and -not $Force) {
        Write-Host "  = $name already exists (driver '$($existing.DriverName)', port '$($existing.PortName)')" -ForegroundColor DarkGray
        $skipped++
        continue
    }

    # One port per address, named after it - the convention Windows itself uses.
    $portName = "IP_$address"

    try {
        if (-not (Get-PrinterPort -Name $portName -ErrorAction SilentlyContinue)) {
            if ($PSCmdlet.ShouldProcess($portName, 'Create Standard TCP/IP port')) {
                # SNMP status off: it is slow, frequently blocked, and the app reads
                # live state over IPP anyway.
                Add-PrinterPort -Name $portName -PrinterHostAddress $address
            }
        }

        if ($existing -and $Force) {
            if ($PSCmdlet.ShouldProcess($name, "Reconfigure to driver '$driver' on '$portName'")) {
                Set-Printer -Name $name -DriverName $driver -PortName $portName
                Write-Host "  ~ $name reconfigured -> $address" -ForegroundColor Yellow
            }
        }
        elseif ($PSCmdlet.ShouldProcess($name, "Create queue on '$portName' with driver '$driver'")) {
            Add-Printer -Name $name -DriverName $driver -PortName $portName
            Write-Host "  + $name -> $address" -ForegroundColor Green
            $created++
        }

        if ($PSCmdlet.ShouldProcess($name, 'Apply settings')) {
            # Never shared - see the notes above.
            Set-Printer -Name $name -Shared $false -Published $false
            if ($location) { Set-Printer -Name $name -Location $location }

            # A4 default: the estate is A4, and a Letter default silently mis-scales
            # anything released without an explicit paper size.
            try { Set-PrintConfiguration -PrinterName $name -PaperSize A4 }
            catch { Write-Warning "'$name': could not set A4 default - $($_.Exception.Message)" }
        }
    }
    catch {
        Write-Warning "'$name': $($_.Exception.Message)"
        $failed++
    }
}

Write-Host "`n$created created, $skipped already present, $failed failed." -ForegroundColor Cyan
Write-Host @"

Next:
  1. Restart the print server app (or just open /admin.html) - a QR code is
     issued automatically for each new queue.
  2. In /admin.html set each printer's LABEL to a physical description, e.g.
     "2F - Finance, by the kitchen". That is what users read after scanning; the model
     name means nothing to someone in a corridor.
  3. Print /stickers.html and stick one on each device.
"@ -ForegroundColor DarkGray
