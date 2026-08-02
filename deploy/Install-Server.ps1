<#
.SYNOPSIS
    Prepares the print server: secrets file, ACLs, Windows service.

.DESCRIPTION
    Writes every secret to C:\ProgramData\PrintToAny\server.json,
    ACLed to SYSTEM + Administrators with inheritance broken.

    Secrets are deliberately NOT put in appsettings.json: that file ships inside
    the publish folder, which is readable by anyone who can read the application
    directory. Configuration precedence is appsettings.json, then this file, then
    environment variables - so the shipped file can stay blank.

    Generates the agent key if you do not supply one, and prints it once. The same
    value goes to the agents via Install-Agent.ps1 -ApiKey.

.PARAMETER PublishPath
    Where the server was published, e.g. C:\PrintToAny.

.PARAMETER PublicBaseUrl
    Address users and phones will reach, e.g. https://print.example.org.
    Baked into every QR sticker - set it before printing any.

.PARAMETER TenantId / ClientId / ClientSecret
    Entra app registration. Omit to configure Entra later; the server will refuse
    to start in Production until they are set.

.EXAMPLE
    .\Install-Server.ps1 -PublishPath C:\PrintToAny `
        -PublicBaseUrl https://print.example.org `
        -TenantId <guid> -ClientId <guid> -ClientSecret '<secret>' `
        -AdminSamAccounts asmith,bjones -BehindReverseProxy

.NOTES
    Elevated session required. Run on the print server.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishPath,
    [Parameter(Mandatory)][string]$PublicBaseUrl,

    [string]$TenantId,
    [string]$ClientId,
    [string]$ClientSecret,

    [string]$AgentApiKey,
    [string[]]$AdminSamAccounts = @(),
    [switch]$BehindReverseProxy,

    [string]$DataRoot = 'C:\ProgramData\PrintToAny',
    [string]$ServiceName = 'PrintToAnyServer',
    [string]$ListenUrl = 'http://localhost:5199',
    [int]$JobTtlHours = 8
)

$ErrorActionPreference = 'Stop'

function Test-Elevated {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object System.Security.Principal.WindowsPrincipal($id)).IsInRole(
        [System.Security.Principal.WindowsBuiltInRole]::Administrator)
}
if (-not (Test-Elevated)) { throw "This needs an elevated PowerShell session (Run as Administrator)." }

$exe = Join-Path $PublishPath 'PrintToAny.Server.exe'
if (-not (Test-Path $exe)) {
    throw "Server not found at $exe. Publish it first:`n  dotnet publish server\PrintToAny.Server -c Release -o $PublishPath"
}

Write-Host "[server] Data root: $DataRoot"
if (-not (Test-Path $DataRoot)) { New-Item -ItemType Directory -Path $DataRoot -Force | Out-Null }
$jobStore = Join-Path $DataRoot 'jobs'
if (-not (Test-Path $jobStore)) { New-Item -ItemType Directory -Path $jobStore -Force | Out-Null }

# ------------------------------------------------------------------- secrets

if (-not $AgentApiKey) {
    # 48 random bytes, base64. Not a passphrase - it is never typed by a human.
    $bytes = New-Object byte[] 48
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $AgentApiKey = [Convert]::ToBase64String($bytes)
    Write-Host "[server] Generated a new agent API key." -ForegroundColor Yellow
}

$config = [ordered]@{
    AzureAd = [ordered]@{
        TenantId     = $TenantId
        ClientId     = $ClientId
        ClientSecret = $ClientSecret
    }
    PrintToAny = [ordered]@{
        AgentApiKey        = $AgentApiKey
        PublicBaseUrl      = $PublicBaseUrl.TrimEnd('/')
        BehindReverseProxy = [bool]$BehindReverseProxy
        AdminSamAccounts   = @($AdminSamAccounts)
        JobStorePath       = $jobStore
        JobTtlHours        = $JobTtlHours
    }
}

$configPath = Join-Path $DataRoot 'server.json'
$config | ConvertTo-Json -Depth 5 | Set-Content -Path $configPath -Encoding utf8
Write-Host "[server] Wrote secrets to $configPath"

# ---------------------------------------------------------------------- ACLs

# Documents and both secrets live under here. Break inheritance so nothing the
# parent grants leaks in, and grant only SYSTEM and Administrators.
Write-Host "[server] Locking down $DataRoot (SYSTEM + Administrators only)"
$acl = Get-Acl -Path $DataRoot
$acl.SetAccessRuleProtection($true, $false)
foreach ($rule in @($acl.Access)) { $null = $acl.RemoveAccessRule($rule) }
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $account = New-Object System.Security.Principal.SecurityIdentifier($sid)
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        $account, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
}
Set-Acl -Path $DataRoot -AclObject $acl

# Sanity check: prove a normal user cannot read the secrets file.
$check = (Get-Acl $configPath).Access |
    Where-Object { $_.IdentityReference -match 'Users|Everyone|Authenticated' }
if ($check) {
    Write-Warning "server.json still grants access to $($check.IdentityReference -join ', '). Investigate before going live."
}
else {
    Write-Host "[server] Verified: no Users/Everyone/Authenticated ACE on server.json" -ForegroundColor Green
}

# ------------------------------------------------------------------- service

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "[server] Service exists ($($existing.Status)); stopping for upgrade"
    if ($existing.Status -ne 'Stopped') { Stop-Service $ServiceName -Force; $existing.WaitForStatus('Stopped', '00:00:30') }
    & sc.exe config $ServiceName binPath= "`"$exe`"" start= auto | Out-Null
}
else {
    Write-Host "[server] Creating service '$ServiceName'"
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" `
        -DisplayName 'Print to Any - Server' `
        -Description 'Holds captured print jobs and releases them to physical printers.' `
        -StartupType Automatic | Out-Null
}

# The service must run as a principal that can drive the local print queues.
# LocalSystem does; a low-privilege account generally does not.
& sc.exe config $ServiceName obj= 'LocalSystem' | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Null

[Environment]::SetEnvironmentVariable('ASPNETCORE_URLS', $ListenUrl, 'Machine')
[Environment]::SetEnvironmentVariable('ASPNETCORE_ENVIRONMENT', 'Production', 'Machine')

$entraReady = $TenantId -and $ClientId
if ($entraReady) {
    Start-Service $ServiceName
    (Get-Service $ServiceName).WaitForStatus('Running', '00:00:40')
    Write-Host "[server] Service running." -ForegroundColor Green
}
else {
    Write-Warning "Entra is not configured, so the service is not being started - it refuses to run in Production without it. Re-run with -TenantId/-ClientId/-ClientSecret."
}

Write-Host @"

================ AGENT API KEY (shown once) ================
$AgentApiKey
============================================================

Deploy the agents with exactly this value:
  Install-Agent.ps1 -ServerUrl <internal https url> -ApiKey "<above>"

Note the agents use the INTERNAL address, not $PublicBaseUrl. If you are exposing
this through Cloudflare Tunnel, block /api/jobs at the edge so the agent key
cannot be used from the internet and documents never traverse Cloudflare.

Remaining steps:
  1. Entra app registration: add redirect URI $PublicBaseUrl/signin-oidc and
     grant the User.Read delegated Graph permission. Without a way to read
     onPremisesSamAccountName nobody can see their own jobs.
  2. Install the physical printers: Add-PhysicalPrinters.ps1 -Path printers.csv
  3. Set each printer's label at $PublicBaseUrl/admin.html
  4. Print and stick the QR codes from $PublicBaseUrl/stickers.html
"@ -ForegroundColor DarkGray
