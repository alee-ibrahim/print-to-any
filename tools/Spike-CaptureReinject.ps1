<#
.SYNOPSIS
    Spike: prove the FollowMeFree capture/re-inject mechanism on this machine.

.DESCRIPTION
    Validates the load-bearing assumption of the whole architecture:

      1. A print queue on a dead port ("LPT1"), set to Paused, holds jobs as
         spool files instead of printing them.
      2. Raw spool bytes can be read back via OpenPrinter("Queue, Job N") +
         ReadPrinter, together with the spooler's own datatype (RAW or
         "NT EMF 1.008").
      3. Those bytes, re-injected into a DIFFERENT queue via StartDocPrinter
         under the correct datatype, print correctly - because the spool format
         is device-independent, so the DESTINATION driver renders it and emits
         the right PDL for that specific device.

    On the datatype in step 3: the inbox compatibility driver spools an XPS
    package but reports datatype 'RAW'. Re-inject XPS as 'XPS2GDI', not 'RAW' -
    RAW passes bytes to the device untouched and prints garbage. An EMF capture
    goes back under its own 'NT EMF 1.00x' datatype instead.

    Step 3 is the part that must be proven on real hardware. If it works on both
    a PostScript-capable device and a cheap host-based one, no PDL negotiation,
    rasteriser or Ghostscript is needed anywhere in the system.

    Unlike FollowMeFree, job metadata is written to a sidecar .json rather than
    packed into a ';'-delimited filename - a document named "Budget;2026"
    silently corrupts that scheme.

.PARAMETER Action
    Drivers  - list installed drivers with their version (pick a v3 for EMF)
    Setup    - create the paused capture queue
    List     - show held jobs, with datatype / submitter / origin machine
    Capture  - read held jobs to .prn + .json, sniff the page description language
    Send     - re-inject a captured .prn into a target queue
    Teardown - remove the capture queue

.EXAMPLE
    # 1. see what drivers are available and which are v3 (EMF-capable)
    .\Spike-CaptureReinject.ps1 -Action Drivers

    # 2. create the paused queue (admin)
    .\Spike-CaptureReinject.ps1 -Action Setup -DriverName "Microsoft enhanced Point and Print compatibility driver"

    # 3. print something to "PTA Capture" from Word, then look at it
    .\Spike-CaptureReinject.ps1 -Action List
    .\Spike-CaptureReinject.ps1 -Action Capture

    # 4. the actual test - same bytes to two very different printers
    .\Spike-CaptureReinject.ps1 -Action Send -JobFile .\spool\job-3-20260730-101500.prn -TargetPrinter "HP LaserJet Pro M428f-M429f PCL-6 (V4)"
    .\Spike-CaptureReinject.ps1 -Action Send -JobFile .\spool\job-3-20260730-101500.prn -TargetPrinter "Brother DCP-L3551CDW series"

.NOTES
    Setup/Teardown need an elevated shell. Capture/Send do not, provided the
    account can manage the queue.

    Spooler interop adapted from FollowMeFree (MIT) - github.com/m1k3mac/FollowMeFree
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Drivers', 'Setup', 'List', 'Capture', 'Send', 'Teardown')]
    [string]$Action,

    [string]$QueueName = 'PTA Capture',
    [string]$PortName = 'LPT1',
    [string]$DriverName,
    [string]$SpoolPath = (Join-Path $PSScriptRoot '..\spool'),
    [string]$JobFile,
    [string]$TargetPrinter,

    # Override the datatype recorded at capture time. The capture queue reports
    # 'RAW' even when it spooled an XPS package, and RAW means pass-through -
    # which would send XPS bytes to the printer as garbage. Re-inject XPS as
    # 'XPS2GDI' so the spooler converts it for the destination driver.
    [string]$Datatype,

    # Deliberately re-inject WITHOUT the captured page setup, to demonstrate the
    # drift: a landscape document comes out portrait against the target's defaults.
    [switch]$IgnorePageSetup,

    [switch]$Remove
)

$ErrorActionPreference = 'Stop'

# --------------------------------------------------------------- spooler interop

# Interop lives in src\PtaSpool.cs - the same source that graduates into the
# capture agent, so the spike and the product cannot drift apart. It also
# captures and re-applies the submitting DEVMODE, which is what keeps a
# landscape document landscape after re-injection.
if (-not ('PtaSpool' -as [type])) {
    $interopPath = Join-Path $PSScriptRoot '..\src\PtaSpool\PtaSpool.cs'
    if (-not (Test-Path $interopPath)) { throw "Missing interop source: $interopPath" }
    Add-Type -TypeDefinition (Get-Content -Raw $interopPath) -Language CSharp
}

# ------------------------------------------------------------------- helpers

function Test-Elevated {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-Elevated {
    if (-not (Test-Elevated)) {
        throw "-Action $Action needs an elevated PowerShell session (Run as Administrator)."
    }
}

function Get-PdlKind {
    <#
      Identifies the spool payload from its leading bytes. Tells us what the
      capture queue's driver actually emitted, rather than what we assumed.
    #>
    param([byte[]]$Bytes)

    if ($null -eq $Bytes -or $Bytes.Length -lt 4) { return 'empty-or-truncated' }

    $head = [System.Text.Encoding]::ASCII.GetString($Bytes, 0, [Math]::Min(1024, $Bytes.Length))

    if ($head.StartsWith('%!PS-Adobe'))    { return 'PostScript' }
    if ($head.StartsWith('%PDF-'))         { return 'PDF' }
    if ($Bytes[0] -eq 0x50 -and $Bytes[1] -eq 0x4B -and $Bytes[2] -eq 0x03 -and $Bytes[3] -eq 0x04) {
        return 'ZIP container (XPS / OpenXPS)'
    }
    # EMF spool stream: EMR_HEADER carries the ' EMF' signature at offset 40.
    if ($head.Contains(' EMF')) { return 'EMF (GDI records - re-renderable by target driver)' }
    if ($head.Contains("`e%-12345X")) {
        if ($head -match '@PJL\s+ENTER\s+LANGUAGE\s*=\s*(\w+)') { return "PJL-wrapped $($Matches[1])" }
        return 'PJL-wrapped (language undeclared)'
    }
    if ($head.StartsWith("`eE") -or $head.Contains("`e&l")) { return 'PCL5' }
    if ($head.Contains("`e*rbC"))                            { return 'PCL6/PCL-XL' }
    if ($head.StartsWith(')') -and $head.Contains('HP-PCL')) { return 'PCL' }

    $hex = ($Bytes[0..([Math]::Min(15, $Bytes.Length - 1))] | ForEach-Object { '{0:X2}' -f $_ }) -join ' '
    return "unrecognised (first bytes: $hex)"
}

function Get-CaptureQueue {
    $queue = Get-Printer -Name $QueueName -ErrorAction SilentlyContinue
    if (-not $queue) {
        throw "Capture queue '$QueueName' does not exist. Run: -Action Setup"
    }
    return $queue
}

function Resolve-SpoolPath {
    if (-not (Test-Path $SpoolPath)) {
        New-Item -ItemType Directory -Path $SpoolPath -Force | Out-Null
    }
    return (Resolve-Path $SpoolPath).Path
}

# -------------------------------------------------------------------- actions

function Invoke-Drivers {
    Write-Host "`nInstalled print drivers. Paper counts come from any existing queue" -ForegroundColor Cyan
    Write-Host "using that driver - a driver with no queue yet shows '-'.`n" -ForegroundColor Cyan

    # Build driver -> paper capability from live queues. Capability is what
    # actually disqualifies a capture driver, so it belongs in this table.
    $paperByDriver = @{}
    foreach ($c in Get-CimInstance Win32_Printer) {
        if (-not $c.DriverName) { continue }
        $names = @($c.PrinterPaperNames)
        if (-not $paperByDriver.ContainsKey($c.DriverName) -or
            $names.Count -gt @($paperByDriver[$c.DriverName]).Count) {
            $paperByDriver[$c.DriverName] = $names
        }
    }

    Get-PrinterDriver |
        Select-Object Name,
                      MajorVersion,
                      @{ Name = 'Papers'; Expression = {
                            if ($paperByDriver.ContainsKey($_.Name)) { @($paperByDriver[$_.Name]).Count } else { '-' } } },
                      @{ Name = 'A4'; Expression = {
                            if ($paperByDriver.ContainsKey($_.Name)) {
                                if (@($paperByDriver[$_.Name]) -contains 'A4') { 'yes' } else { 'NO' }
                            } else { '-' } } } |
        Sort-Object MajorVersion, Name |
        Format-Table -AutoSize

    Write-Host @"
What matters is that the capture queue spools a DEVICE-INDEPENDENT format, so
one capture queue can feed every model in the estate. Two formats qualify:

  XPS   - an OPC zip package. Reported as datatype 'RAW', which is misleading.
          Re-inject with -Datatype XPS2GDI and the spooler converts it to GDI
          for whichever driver the user picked. This is the modern path, and
          what 'Microsoft enhanced Point and Print compatibility driver' (inbox)
          produces - despite reporting MajorVersion 3, it sits on the XPS core.

  EMF   - legacy device-independent GDI records, datatype 'NT EMF 1.00x'.
          Re-inject under that same datatype. This is what FollowMeFree uses.

Avoid any driver that spools already-committed PDL (PostScript, PCL) under RAW.
That is what breaks a host-based printer such as the DCP-L3551CDW, which
advertises no PostScript and no PDF support at all.

Confirm what you actually got with -Action Capture: it reports both the datatype
and the detected payload, and tells you which -Datatype to re-inject with.
"@ -ForegroundColor DarkGray
}

function Invoke-Setup {
    Assert-Elevated

    if (-not $DriverName) {
        throw "-DriverName is required. Run '-Action Drivers' and pick a v3 driver."
    }

    $driver = Get-PrinterDriver -Name $DriverName -ErrorAction SilentlyContinue
    if (-not $driver) {
        throw "Driver '$DriverName' is not installed. Run '-Action Drivers' to list what is."
    }

    $existing = Get-Printer -Name $QueueName -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Host "Queue '$QueueName' already exists - reusing it." -ForegroundColor Yellow
    }
    else {
        # LPT1 is a legacy port with nothing attached; the queue can never drain.
        # Combined with Paused this is belt and braces: jobs stay put.
        if (-not (Get-PrinterPort -Name $PortName -ErrorAction SilentlyContinue)) {
            Write-Host "Port '$PortName' not present; creating it." -ForegroundColor DarkGray
            Add-PrinterPort -Name $PortName
        }
        Add-Printer -Name $QueueName -DriverName $DriverName -PortName $PortName
        Write-Host "Created queue '$QueueName' on port '$PortName' using '$DriverName'." -ForegroundColor Green
    }

    $cim = Get-CimInstance -ClassName Win32_Printer -Filter "Name='$($QueueName.Replace("'","''"))'"
    $result = Invoke-CimMethod -InputObject $cim -MethodName Pause
    if ($result.ReturnValue -eq 0) {
        Write-Host "Queue paused - jobs will now be held." -ForegroundColor Green
    }
    else {
        Write-Warning "Pause returned $($result.ReturnValue). Pause it by hand before printing, or jobs will error to LPT1 instead of being held."
    }

    $queue = Get-Printer -Name $QueueName
    Write-Host "`nState: PrinterStatus=$($queue.PrinterStatus) Port=$($queue.PortName) Driver=$($queue.DriverName)" -ForegroundColor Cyan

    # The capture queue can only represent page setups its driver understands. A
    # driver with a thin form list silently coerces every job to Letter, which is
    # useless where A4 is standard. 'Microsoft enhanced Point and Print
    # compatibility driver' offers exactly two forms and no A4 - it looks like a
    # sensible generic choice and is not one.
    $cim = Get-CimInstance -ClassName Win32_Printer -Filter "Name='$($QueueName.Replace("'","''"))'"
    $papers = @($cim.PrinterPaperNames)
    Write-Host "Paper forms: $($papers.Count)   A4=$($papers -contains 'A4')   A3=$($papers -contains 'A3')" -ForegroundColor Cyan
    if ($papers -notcontains 'A4') {
        Write-Warning "This driver does not offer A4. Every captured job will be coerced to another size. Pick a driver with a full form list - 'Microsoft XPS Document Writer v4' has 110."
    }
    Write-Host @"

Next: print a real document to '$QueueName' - use Word, and include a table,
an image and a non-Latin font so the re-render is genuinely exercised. Then:

    .\Spike-CaptureReinject.ps1 -Action List
"@ -ForegroundColor DarkGray
}

function Invoke-List {
    Get-CaptureQueue | Out-Null

    $jobs = @(Get-PrintJob -PrinterName $QueueName -ErrorAction SilentlyContinue)
    if ($jobs.Count -eq 0) {
        Write-Host "No jobs held in '$QueueName'. Print something to it first." -ForegroundColor Yellow
        return
    }

    Write-Host "`n$($jobs.Count) job(s) held in '$QueueName':`n" -ForegroundColor Cyan

    foreach ($job in $jobs) {
        $detail = [PtaSpool]::GetJobDetail($QueueName, $job.Id)
        [pscustomobject][ordered]@{
            JobId     = $job.Id
            Document  = $job.DocumentName
            # These two decide the Entra identity mapping. Note the exact format.
            UserName  = if ($detail) { $detail.UserName } else { $job.UserName }
            Machine   = if ($detail) { $detail.MachineName } else { '?' }
            Datatype  = if ($detail) { $detail.Datatype } else { '?' }
            Pages     = $job.TotalPages
            SizeBytes = $job.Size
            Status    = $job.JobStatus
        }
    }
}

function Invoke-Capture {
    Get-CaptureQueue | Out-Null
    $outDir = Resolve-SpoolPath

    $jobs = @(Get-PrintJob -PrinterName $QueueName -ErrorAction SilentlyContinue)
    if ($jobs.Count -eq 0) {
        Write-Host "No jobs held in '$QueueName'." -ForegroundColor Yellow
        return
    }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

    foreach ($job in $jobs) {
        # Get-PrintJob surfaces JobStatus as a flags enum from the PrintManagement
        # module, not System.Printing - match on its text form rather than -band.
        if ("$($job.JobStatus)" -match 'Spooling') {
            Write-Host "Job $($job.Id) still spooling - skipping." -ForegroundColor Yellow
            continue
        }

        $detail = [PtaSpool]::GetJobDetail($QueueName, $job.Id)
        $datatype = if ($detail -and $detail.Datatype) { $detail.Datatype } else { 'RAW' }

        try {
            $bytes = [PtaSpool]::ReadJobBytes($QueueName, $job.Id)
        }
        catch {
            Write-Warning "Job $($job.Id): $($_.Exception.Message)"
            continue
        }

        if ($bytes.Length -eq 0) {
            Write-Warning "Job $($job.Id) returned 0 bytes - not fully spooled, or already consumed."
            continue
        }

        # Metadata lives in a sidecar, not the filename. FollowMeFree packs six
        # ';'-delimited fields into the name; a document called "Budget;2026"
        # shifts every field and its int.Parse throws after the job has printed.
        $base = "job-$($job.Id)-$stamp"
        $prnPath = Join-Path $outDir "$base.prn"
        $jsonPath = Join-Path $outDir "$base.json"

        [System.IO.File]::WriteAllBytes($prnPath, $bytes)

        $pdl = Get-PdlKind -Bytes $bytes
        # The submitting DEVMODE's portable fields. Without these the job renders
        # against the DESTINATION queue's defaults, which silently turns a
        # landscape document portrait and drops duplex/copies/colour.
        $setup = $null
        if ($detail -and $detail.Setup) {
            $s = $detail.Setup
            $setup = [ordered]@{
                fields        = $s.Fields
                orientation   = $s.Orientation
                paperSize     = $s.PaperSize
                paperLength   = $s.PaperLength
                paperWidth    = $s.PaperWidth
                scale         = $s.Scale
                copies        = $s.Copies
                printQuality  = $s.PrintQuality
                color         = $s.Color
                duplex        = $s.Duplex
                collate       = $s.Collate
                formName      = $s.FormName
                describe      = $s.Describe()
            }
        }

        $meta = [ordered]@{
            jobId        = $job.Id
            document     = $job.DocumentName
            submitter    = if ($detail) { $detail.UserName } else { $job.UserName }
            machineName  = if ($detail) { $detail.MachineName } else { $null }
            datatype     = $datatype
            detectedPdl  = $pdl
            pages        = $job.TotalPages
            bytes        = $bytes.Length
            capturedUtc  = (Get-Date).ToUniversalTime().ToString('o')
            sourceQueue  = $QueueName
            sourceDriver = (Get-Printer -Name $QueueName).DriverName
            pageSetup    = $setup
        }
        $meta | ConvertTo-Json -Depth 4 | Set-Content -Path $jsonPath -Encoding utf8

        Write-Host "`nJob $($job.Id): $($job.DocumentName)" -ForegroundColor Green
        Write-Host "  datatype    : $datatype"
        Write-Host "  detected    : $pdl"
        if ($setup) { Write-Host "  page setup  : $($setup.describe)" }
        else        { Write-Host "  page setup  : (none captured - job carried no DEVMODE)" -ForegroundColor Yellow }
        Write-Host "  submitter   : $($meta.submitter)   (machine: $($meta.machineName))"
        Write-Host "  bytes       : $('{0:N0}' -f $bytes.Length)"
        Write-Host "  saved       : $prnPath"

        # Two spool formats are device-independent and can therefore be
        # re-rendered by whichever driver the user picks at release time. What
        # matters is sending each one back under the right datatype.
        if ($datatype -match 'EMF') {
            Write-Host "  => EMF spool (device-independent GDI)." -ForegroundColor Green
            Write-Host "     Re-inject with: -Datatype '$datatype'" -ForegroundColor Green
        }
        elseif ($pdl -match 'XPS') {
            Write-Host "  => XPS package, reported as datatype '$datatype' (device-independent)." -ForegroundColor Green
            Write-Host "     Re-inject with: -Datatype XPS2GDI   <- NOT '$datatype'." -ForegroundColor Green
            Write-Host "     RAW would pass the XPS bytes to the device untouched and print garbage." -ForegroundColor DarkGray
        }
        else {
            Write-Host "  => '$pdl' under datatype '$datatype': already committed to one PDL." -ForegroundColor Yellow
            Write-Host "     This will fail on any printer that does not speak it - pick a different" -ForegroundColor Yellow
            Write-Host "     capture driver so the spool format stays device-independent." -ForegroundColor Yellow
        }

        if ($Remove) {
            Remove-PrintJob -PrinterName $QueueName -ID $job.Id
            Write-Host "  removed from queue" -ForegroundColor DarkGray
        }
    }

    if (-not $Remove) {
        Write-Host "`nJobs left in the queue (pass -Remove to clear them as they are captured)." -ForegroundColor DarkGray
    }

    Write-Host @"

Now the real test - send the same bytes to two different models:

    .\Spike-CaptureReinject.ps1 -Action Send -JobFile "<one of the .prn above>" -TargetPrinter "HP LaserJet Pro M428f-M429f PCL-6 (V4)"
    .\Spike-CaptureReinject.ps1 -Action Send -JobFile "<same .prn>" -TargetPrinter "Brother DCP-L3551CDW series"

The Brother is the one that matters. If both produce correct pages, the PDL
problem is solved and no rasteriser is needed.
"@ -ForegroundColor DarkGray
}

function Invoke-Send {
    if (-not $JobFile)       { throw "-JobFile is required." }
    if (-not $TargetPrinter) { throw "-TargetPrinter is required." }
    if (-not (Test-Path $JobFile)) { throw "Job file not found: $JobFile" }

    $target = Get-Printer -Name $TargetPrinter -ErrorAction SilentlyContinue
    if (-not $target) {
        Write-Host "`nInstalled printers:" -ForegroundColor Yellow
        Get-Printer | Select-Object -ExpandProperty Name | ForEach-Object { Write-Host "  $_" }
        throw "Target printer '$TargetPrinter' not found."
    }

    $prnPath = (Resolve-Path $JobFile).Path
    $jsonPath = [System.IO.Path]::ChangeExtension($prnPath, '.json')

    # NOTE: do not name this $datatype. PowerShell variable names are
    # case-insensitive, so $datatype IS the $Datatype parameter - assigning to it
    # silently destroys the caller's override. That mistake sent raw XPS to a
    # printer as pass-through RAW once already.
    $sendDatatype = 'RAW'
    $docName = [System.IO.Path]::GetFileName($prnPath)
    $detectedPdl = $null
    $meta = $null
    if (Test-Path $jsonPath) {
        $meta = Get-Content $jsonPath -Raw | ConvertFrom-Json
        if ($meta.datatype) { $sendDatatype = $meta.datatype }
        if ($meta.document) { $docName = $meta.document }
        $detectedPdl = $meta.detectedPdl
    }
    else {
        Write-Warning "No sidecar JSON beside '$prnPath' - assuming datatype RAW."
    }

    if ($Datatype) {
        Write-Host "Datatype override: '$sendDatatype' -> '$Datatype'" -ForegroundColor Yellow
        $sendDatatype = $Datatype
    }

    # Hard stop: RAW means the spooler passes bytes to the device untouched. An
    # XPS or EMF payload sent that way prints as garbage and wastes paper.
    if ($sendDatatype -eq 'RAW' -and $detectedPdl -match 'XPS|EMF') {
        throw @"
Refusing to send: payload was detected as '$detectedPdl' but the datatype is RAW.
RAW passes bytes straight to the device, which will emit garbage.
Re-run with -Datatype XPS2GDI (for XPS) or -Datatype 'NT EMF 1.008' (for EMF).
"@
    }

    $bytes = [System.IO.File]::ReadAllBytes($prnPath)

    Write-Host "`nRe-injecting" -ForegroundColor Cyan
    Write-Host "  file     : $prnPath"
    Write-Host "  document : $docName"
    Write-Host "  bytes    : $('{0:N0}' -f $bytes.Length)"
    Write-Host "  datatype : $sendDatatype"
    Write-Host "  target   : $TargetPrinter  (driver: $($target.DriverName))"

    # Rebuild the captured page setup and push it in via OpenPrinter's
    # PRINTER_DEFAULTS. StartDocPrinter has no DEVMODE parameter, so without this
    # the job renders against the destination queue's own defaults.
    $setup = $null
    if ($meta -and $meta.pageSetup -and -not $IgnorePageSetup) {
        $ps = $meta.pageSetup
        $setup = New-Object 'PtaSpool+PageSetup'
        $setup.Fields       = [int]$ps.fields
        $setup.Orientation  = [int16]$ps.orientation
        $setup.PaperSize    = [int16]$ps.paperSize
        $setup.PaperLength  = [int16]$ps.paperLength
        $setup.PaperWidth   = [int16]$ps.paperWidth
        $setup.Scale        = [int16]$ps.scale
        $setup.Copies       = [int16]$ps.copies
        $setup.PrintQuality = [int16]$ps.printQuality
        $setup.Color        = [int16]$ps.color
        $setup.Duplex       = [int16]$ps.duplex
        $setup.Collate      = [int16]$ps.collate
        $setup.FormName     = [string]$ps.formName
        Write-Host "  applying : $($setup.Describe())" -ForegroundColor Green

        $default = [PtaSpool]::GetQueueDefaultSetup($TargetPrinter)
        if ($default) {
            Write-Host "  (target default would have been: $($default.Describe()))" -ForegroundColor DarkGray
        }
    }
    elseif ($IgnorePageSetup) {
        Write-Host "  page setup: SKIPPED (-IgnorePageSetup) - expect the target's defaults" -ForegroundColor Yellow
    }
    else {
        Write-Host "  page setup: none in sidecar - target defaults apply" -ForegroundColor Yellow
    }

    $written = [PtaSpool]::SendBytes($TargetPrinter, $bytes, $docName, $sendDatatype, $setup)
    Write-Host "`nWrote $('{0:N0}' -f $written) bytes to '$TargetPrinter'." -ForegroundColor Green
    Write-Host @"

Go and look at the paper. Judge it on:
  - does it print at all, or emit garbage / a wall of code?
  - correct page count, no extra blank pages?
  - text, tables, images and non-Latin glyphs all intact?
  - margins and page size unshifted vs printing direct?

Margin, orientation and paper-size drift is the known weak spot: the spool
stream carries the CAPTURE queue's DEVMODE, so page setup was negotiated against
the wrong device. Worth measuring now rather than discovering it in production.
"@ -ForegroundColor DarkGray
}

function Invoke-Teardown {
    Assert-Elevated

    $queue = Get-Printer -Name $QueueName -ErrorAction SilentlyContinue
    if (-not $queue) {
        Write-Host "Queue '$QueueName' does not exist - nothing to do." -ForegroundColor Yellow
        return
    }

    $jobs = @(Get-PrintJob -PrinterName $QueueName -ErrorAction SilentlyContinue)
    foreach ($job in $jobs) {
        Remove-PrintJob -PrinterName $QueueName -ID $job.Id
    }
    if ($jobs.Count -gt 0) {
        Write-Host "Cleared $($jobs.Count) held job(s)." -ForegroundColor DarkGray
    }

    Remove-Printer -Name $QueueName
    Write-Host "Removed queue '$QueueName'." -ForegroundColor Green
    Write-Host "Port '$PortName' left in place (it is a stock Windows port)." -ForegroundColor DarkGray
}

# ---------------------------------------------------------------------- main

switch ($Action) {
    'Drivers'  { Invoke-Drivers }
    'Setup'    { Invoke-Setup }
    'List'     { Invoke-List }
    'Capture'  { Invoke-Capture }
    'Send'     { Invoke-Send }
    'Teardown' { Invoke-Teardown }
}
