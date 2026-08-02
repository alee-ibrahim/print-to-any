<#
.SYNOPSIS
    Installs Cloudflare Tunnel as a Windows service, from config.json.

.DESCRIPTION
    Downloads cloudflared, installs it as a service with your tunnel token, and
    starts it. Called automatically by Setup-Server.ps1 when config.json has
    cloudflare.enabled = true.

    Getting the token:
      Cloudflare Zero Trust dashboard > Networks > Tunnels > Create a tunnel
      > Cloudflared > copy the token from the install command.

    In the tunnel's Public Hostname configuration, point your hostname at
    http://localhost:5199 (or whatever listenUrl is set to).

.NOTES ON THE AGENT UPLOAD PATH
    /api/jobs must not be reachable from the internet. The agent API key sits on
    every client machine, and documents would otherwise be decrypted at
    Cloudflare's edge in transit.

    Add a path rule in the dashboard sending ^/api/jobs to a 404, AND leave
    rejectAgentUploadViaProxy on (the default) so the server refuses those
    requests itself. The server-side check is the one that matters: it does not
    depend on anyone configuring the dashboard correctly.
#>
[CmdletBinding()]
param(
    [string]$TunnelToken,
    [string]$InstallDir = 'C:\Program Files\cloudflared',
    [string]$ServiceName = 'Cloudflared',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Common.ps1"

if (-not (Test-PtaElevated)) { throw "This needs an elevated PowerShell session." }

if (-not $TunnelToken) {
    $config = Get-PtaConfig -Root (Split-Path $PSScriptRoot -Parent)
    $TunnelToken = $config.cloudflare.tunnelToken
}
if (-not $TunnelToken) {
    throw @"
No tunnel token.

Set cloudflare.tunnelToken in config.json, or pass -TunnelToken. Get it from:
  Cloudflare Zero Trust > Networks > Tunnels > Create a tunnel > Cloudflared
"@
}

function Step { param([string]$m) Write-Host "[cloudflared] $m" }

# --------------------------------------------------------------- get binary

if (-not (Test-Path $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
$exe = Join-Path $InstallDir 'cloudflared.exe'

if ((Test-Path $exe) -and -not $Force) {
    $version = (& $exe --version 2>&1) -join ' '
    Step "already present: $version"
}
else {
    $arch = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
        'X64'   { 'amd64' }
        'Arm64' { 'arm64' }
        default { throw "Unsupported architecture for cloudflared: $_" }
    }
    $url = "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-$arch.exe"

    Step "downloading $url"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri $url -OutFile $exe -UseBasicParsing -TimeoutSec 180
    }
    catch {
        throw @"
Could not download cloudflared: $($_.Exception.Message)

If this server has no internet access, fetch it elsewhere and place it at:
  $exe
then re-run.
"@
    }
    Step "installed to $exe"
}

# ------------------------------------------------------------------ service

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Step "service exists ($($existing.Status)); reinstalling with the current token"
    if ($existing.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try { $existing.WaitForStatus('Stopped', '00:00:30') } catch { }
    }
    & $exe service uninstall 2>&1 | Out-Null
    Start-Sleep -Seconds 2
}

Step 'installing service'
# The token is passed here rather than stored in a config file: cloudflared keeps
# it in the service registration, which is readable only by administrators.
$output = & $exe service install $TunnelToken 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "cloudflared service install failed: $($output -join ' ')"
}

Start-Sleep -Seconds 2
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service) { throw "cloudflared installed but the '$ServiceName' service is missing." }

if ($service.Status -ne 'Running') {
    Start-Service -Name $ServiceName
    try { $service.WaitForStatus('Running', '00:00:30') } catch { }
}

& sc.exe failure $ServiceName reset= 86400 actions= restart/30000/restart/30000/restart/60000 | Out-Null

Step "service is $((Get-Service -Name $ServiceName).Status)"

Write-Host @"

Still to do in the Cloudflare dashboard:

  1. Public Hostname -> point your hostname at the local listener, e.g.
       Service:  HTTP    localhost:5199

  2. Add a path rule ABOVE it that blocks the agent upload endpoint:
       Path:     ^/api/jobs
       Service:  HTTP 404

     The server also refuses agent uploads that arrive through the tunnel
     (rejectAgentUploadViaProxy, on by default), so this is defence in depth
     rather than the only thing standing in the way.

  3. Consider rate limiting /p/* and /api/* at the edge.

Logs: Event Viewer > Applications and Services > cloudflared
"@ -ForegroundColor DarkGray
