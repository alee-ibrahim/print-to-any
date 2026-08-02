<#
.SYNOPSIS
    One-shot server setup. Reads config.json, builds, installs, starts.

.DESCRIPTION
    Run this on the print server after cloning the repo. It:

      1. loads and validates config.json (creating it from the sample on first run)
      2. generates the agent API key if there is not one yet, and saves it back
      3. publishes the server (skipped if the .NET SDK is not present and a build
         already exists)
      4. writes the secrets file, locks its ACLs, registers and starts the service
      5. builds the agent package with the key already embedded

    Safe to re-run: everything it does is idempotent.

.PARAMETER SkipBuild
    Use the existing publish output instead of rebuilding. For servers with no SDK.

.PARAMETER SkipAgentPackage
    Do not build the client agent package.

.EXAMPLE
    .\Setup-Server.ps1
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$SkipAgentPackage
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\deploy\Common.ps1"

function Step { param([string]$Message) Write-Host "`n=== $Message" -ForegroundColor Cyan }
function Info { param([string]$Message) Write-Host "    $Message" }
function Good { param([string]$Message) Write-Host "    $Message" -ForegroundColor Green }

if (-not (Test-PtaElevated)) {
    throw "Run this from an elevated PowerShell session (Run as Administrator). It creates a Windows service and sets ACLs."
}

# ------------------------------------------------------------------- config

Step 'Configuration'
$config = Get-PtaConfig -Root $PSScriptRoot     # throws with instructions if absent
Assert-PtaConfig -Config $config -RequireEntra
Info "public URL : $($config.publicBaseUrl)"
Info "agents use : $($config.internalServerUrl)"
Info "admins     : $(@($config.adminSamAccounts) -join ', ')"

if (-not $config.agentApiKey) {
    $config.agentApiKey = New-PtaApiKey
    Save-PtaConfig -Config $config -Root $PSScriptRoot
    Good "Generated an agent API key and saved it to config.json"
}

# -------------------------------------------------------------------- build

$publishPath = Join-Path $PSScriptRoot 'publish'
$serverExe = Join-Path $publishPath 'PrintToAny.Server.exe'

Step 'Server build'
$haveSdk = $null -ne (Get-Command dotnet -ErrorAction SilentlyContinue)

if ($SkipBuild) {
    if (-not (Test-Path $serverExe)) { throw "-SkipBuild given but no build exists at $serverExe" }
    Info 'skipped, using existing publish output'
}
elseif (-not $haveSdk) {
    if (Test-Path $serverExe) { Info 'no .NET SDK here; using the existing publish output' }
    else {
        throw @"
No .NET SDK on this machine and nothing published yet.

Either install the .NET 8 SDK here, or build on another machine and copy the
output to $publishPath :

    dotnet publish server\PrintToAny.Server -c Release -o .\publish
"@
    }
}
else {
    Info 'publishing...'
    & dotnet publish (Join-Path $PSScriptRoot 'server\PrintToAny.Server') -c Release -o $publishPath --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
    Good "published to $publishPath"
}

# ------------------------------------------------------------------ printers

Step 'Physical printers'
$csv = Join-Path $PSScriptRoot 'deploy\printers.csv'
if (Test-Path $csv) {
    Info "found deploy\printers.csv - creating queues"
    & (Join-Path $PSScriptRoot 'deploy\Add-PhysicalPrinters.ps1') -Path $csv
}
else {
    Info 'no deploy\printers.csv, skipping. Add printers later with:'
    Info '  deploy\Add-PhysicalPrinters.ps1 -ListDrivers'
    Info '  deploy\Add-PhysicalPrinters.ps1 -Path deploy\printers.csv'
}

# ------------------------------------------------------------------- install

Step 'Server install'
$installArgs = @{
    PublishPath      = $publishPath
    PublicBaseUrl    = $config.publicBaseUrl
    TenantId         = $config.entra.tenantId
    ClientId         = $config.entra.clientId
    ClientSecret     = $config.entra.clientSecret
    AgentApiKey      = $config.agentApiKey
    AdminSamAccounts = @($config.adminSamAccounts)
    DataRoot         = $config.dataRoot
    ListenUrl        = $config.listenUrl
    JobTtlHours      = $config.jobTtlHours
}
if ($config.behindReverseProxy) { $installArgs['BehindReverseProxy'] = $true }

& (Join-Path $PSScriptRoot 'deploy\Install-Server.ps1') @installArgs
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { throw "Install-Server.ps1 failed" }

# ---------------------------------------------------------------- cloudflare

if ($config.cloudflare -and $config.cloudflare.enabled) {
    Step 'Cloudflare Tunnel'
    if (-not $config.cloudflare.tunnelToken) {
        Write-Warning 'cloudflare.enabled is true but tunnelToken is empty - skipping. Get the token from Zero Trust > Networks > Tunnels.'
    }
    else {
        & (Join-Path $PSScriptRoot 'deploy\Install-Cloudflared.ps1') -TunnelToken $config.cloudflare.tunnelToken
    }
}

# -------------------------------------------------------------- agent package

if (-not $SkipAgentPackage) {
    Step 'Client agent package'
    if ($haveSdk) {
        & (Join-Path $PSScriptRoot 'deploy\Build-AgentPackage.ps1')
    }
    else {
        Info 'no .NET SDK here - build the agent package on a machine that has one:'
        Info '  deploy\Build-AgentPackage.ps1'
    }
}

# ---------------------------------------------------------------------- done

Step 'Done'
Write-Host @"
    Server:   $($config.publicBaseUrl)
    Admin UI: $($config.publicBaseUrl)/admin.html
    Stickers: $($config.publicBaseUrl)/stickers.html

    Still to do:
      1. Confirm the Entra app registration has:
           - Web redirect URI  $($config.publicBaseUrl)/signin-oidc
           - Microsoft Graph delegated permission  User.Read  (granted)
      2. Label each printer in the admin UI - the label is what users read after
         scanning, so make it a place, not a model number.
      3. Print the stickers and put them on the printers.
      4. Deploy dist\agent to your PCs (Intune, or Install-Agent.cmd for a pilot).
"@ -ForegroundColor DarkGray
