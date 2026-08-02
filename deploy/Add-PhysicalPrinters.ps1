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
    CSV with columns: Name, Address, Driver, Location
      Name     - queue name on the server, e.g. 2F-FIN-BRO-L3551CDW
      Address  - hostname or IP. Prefer a DNS name: printer addresses here are
                 not DHCP-reserved, and a queue pointing at a stale IP prints
                 nowhere.
      Driver   - exact driver name, already installed. See -ListDrivers.
      Location - optional, e.g. "2F - Finance". Only groups the fallback picker; the
                 QR sticker label is set in the web UI and does not depend on it.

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
        throw "CSV is missing required column '$column'. Required: Name, Address, Driver. Optional: Location."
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
        Write-Warning "'$name': driver '$driver' is not installed on this server. Install it first, or run -ListDrivers to see the exact names."
        $failed++
        continue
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
