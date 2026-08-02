# Shared config loading. Dot-source this: . "$PSScriptRoot\Common.ps1"
#
# One file, config.json at the repo root, is the single source of truth for every
# value that differs between deployments. The individual Install-*.ps1 scripts
# still take parameters so they can be driven from automation, but nobody should
# need to pass them by hand.

function Get-PtaConfigPath {
    param([string]$Root = (Split-Path $PSScriptRoot -Parent))
    return Join-Path $Root 'config.json'
}

function Get-PtaConfig {
    <#
      Loads config.json. If it does not exist, creates it from config.sample.json
      and stops - there is nothing sensible to guess about a tenant id.
    #>
    param([string]$Root = (Split-Path $PSScriptRoot -Parent))

    $path = Get-PtaConfigPath -Root $Root
    $sample = Join-Path $Root 'config.sample.json'

    if (-not (Test-Path $path)) {
        if (-not (Test-Path $sample)) { throw "Neither config.json nor config.sample.json found in $Root" }
        Copy-Item $sample $path
        throw @"
Created $path from the sample.

Edit it and run this again. At minimum you need:
  publicBaseUrl       the address phones will reach
  internalServerUrl   the address the agents will reach
  entra.tenantId      from the app registration
  entra.clientId      from the app registration
  entra.clientSecret  from the app registration
  adminSamAccounts    at least your own account, or you cannot manage printers
"@
    }

    try { $config = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { throw "config.json is not valid JSON: $($_.Exception.Message)" }

    # Defaults for anything omitted, so a trimmed-down config still works.
    if (-not $config.queueName)  { $config | Add-Member queueName  'Print Anywhere' -Force }
    if (-not $config.installDir) { $config | Add-Member installDir 'C:\PrintToAny' -Force }
    if (-not $config.dataRoot)   { $config | Add-Member dataRoot   'C:\ProgramData\PrintToAny' -Force }
    if (-not $config.listenUrl)  { $config | Add-Member listenUrl  'http://localhost:5199' -Force }
    if (-not $config.jobTtlHours){ $config | Add-Member jobTtlHours 8 -Force }

    return $config
}

function Save-PtaConfig {
    param(
        [Parameter(Mandatory)]$Config,
        [string]$Root = (Split-Path $PSScriptRoot -Parent)
    )
    $path = Get-PtaConfigPath -Root $Root
    $Config | ConvertTo-Json -Depth 6 | Set-Content -Path $path -Encoding utf8
}

function Assert-PtaConfig {
    <#
      Fails early and specifically. A missing tenant id should be reported here,
      not as an obscure error forty seconds into a deployment.
    #>
    param([Parameter(Mandatory)]$Config, [switch]$RequireEntra)

    $problems = @()

    foreach ($field in 'publicBaseUrl', 'internalServerUrl') {
        $value = $Config.$field
        if (-not $value) { $problems += "$field is required"; continue }
        if ($value -notmatch '^https?://') { $problems += "$field must be a full URL, got '$value'" }
        if ($value -match 'example\.org') { $problems += "$field is still the sample value ('$value')" }
    }

    if ($Config.publicBaseUrl -and $Config.publicBaseUrl -notmatch '^https://' -and
        $Config.publicBaseUrl -notmatch 'localhost') {
        $problems += "publicBaseUrl should be https - the auth cookie is Secure-only"
    }

    if ($RequireEntra) {
        foreach ($field in 'tenantId', 'clientId', 'clientSecret') {
            if (-not $Config.entra.$field) { $problems += "entra.$field is required" }
        }
    }

    if (-not $Config.adminSamAccounts -or @($Config.adminSamAccounts).Count -eq 0) {
        # Not fatal, but they will not be able to label printers or print stickers.
        Write-Warning "adminSamAccounts is empty - nobody will be able to manage printers or print QR stickers."
    }

    if ($problems.Count -gt 0) {
        throw "config.json needs attention:`n  - " + ($problems -join "`n  - ")
    }
}

function New-PtaApiKey {
    # 48 random bytes, base64. Never typed by a human, so length beats memorability.
    $bytes = New-Object byte[] 48
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return [Convert]::ToBase64String($bytes)
}

function Test-PtaElevated {
    $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object System.Security.Principal.WindowsPrincipal($id)).IsInRole(
        [System.Security.Principal.WindowsBuiltInRole]::Administrator)
}
