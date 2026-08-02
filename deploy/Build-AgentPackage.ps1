<#
.SYNOPSIS
    Builds a ready-to-deploy client agent package with the API key already in it.

.DESCRIPTION
    Produces dist\agent containing:

      win-x64\PrintToAny.Agent.exe     native x64 build
      win-arm64\PrintToAny.Agent.exe   native ARM64 build (Snapdragon laptops)
      agent-config.json                server URL + API key, read at install time
      Install-Agent.cmd                double-click install, self-elevating
      Install-Agent.ps1                what Intune calls
      Install-CaptureQueue.ps1
      Uninstall-CaptureQueue.ps1

    The key is in agent-config.json rather than baked into the exe or passed on
    the command line. That matters:

      * a command-line key appears in process listings and in Intune's own logs
      * a key compiled into a binary cannot be rotated without a rebuild, and is
        trivially recoverable with `strings` anyway

    It ends up on every endpoint regardless - that is inherent to the design, and
    why the key grants upload only and nothing else.

.PARAMETER OutputRoot
    Default dist\agent, which is gitignored. THIS FOLDER CONTAINS A SECRET.
#>
[CmdletBinding()]
param(
    [string]$OutputRoot,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string[]]$Architectures = @('win-x64', 'win-arm64'),
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Common.ps1"

$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $OutputRoot) { $OutputRoot = Join-Path $repoRoot 'dist\agent' }

$config = Get-PtaConfig -Root $repoRoot
Assert-PtaConfig -Config $config

if (-not $config.agentApiKey) {
    throw @"
config.json has no agentApiKey.

Run Setup-Server.ps1 first - it generates one and saves it back - or set one by
hand. The server and the agents must carry the same value.
"@
}

if (Test-Path $OutputRoot) { Remove-Item $OutputRoot -Recurse -Force }
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null

# ------------------------------------------------------------------- publish

$project = Join-Path $repoRoot 'agent\PrintToAny.Agent\PrintToAny.Agent.csproj'
foreach ($rid in $Architectures) {
    Write-Host "`n=== publishing $rid ===" -ForegroundColor Cyan
    $dest = Join-Path $OutputRoot $rid

    & dotnet publish $project --configuration $Configuration --runtime $rid `
        --self-contained true --output $dest -p:PublishSingleFile=true --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid (exit $LASTEXITCODE)" }

    $exe = Join-Path $dest 'PrintToAny.Agent.exe'
    if (-not (Test-Path $exe)) { throw "expected binary missing: $exe" }

    # Debug symbols have no business in a deployment package - they inflate it and
    # hand a reader the internal structure for free.
    Get-ChildItem $dest -Filter '*.pdb' -Recurse | Remove-Item -Force

    Write-Host ("  {0}  {1:N0} bytes" -f $rid, (Get-Item $exe).Length) -ForegroundColor Green
}

# -------------------------------------------------------------- bundle config

$agentConfig = [ordered]@{
    serverUrl = $config.internalServerUrl.TrimEnd('/')
    apiKey    = $config.agentApiKey
    queueName = $config.queueName
}
$agentConfig | ConvertTo-Json -Depth 3 |
    Set-Content -Path (Join-Path $OutputRoot 'agent-config.json') -Encoding utf8

foreach ($script in 'Install-Agent.ps1', 'Install-Agent.cmd',
                    'Install-CaptureQueue.ps1', 'Uninstall-CaptureQueue.ps1') {
    Copy-Item (Join-Path $PSScriptRoot $script) -Destination $OutputRoot
}

if ($Zip) {
    $zipPath = Join-Path (Split-Path $OutputRoot -Parent) 'print-to-any-agent.zip'
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $OutputRoot '*') -DestinationPath $zipPath
    Write-Host "`nZipped to $zipPath" -ForegroundColor Green
}

Write-Host @"

Package ready: $OutputRoot

  *** THIS FOLDER CONTAINS THE AGENT API KEY (agent-config.json). ***
  Treat it like a credential: do not email it, do not put it on an open share,
  do not commit it. dist\ is gitignored for that reason.

Deploy it either way:

  Pilot / manual
    Copy the folder to the PC and double-click Install-Agent.cmd.

  Intune (Win32 app, install context System)
    IntuneWinAppUtil.exe -c "$OutputRoot" -s Install-Agent.ps1 -o <outdir>

    Install   : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Agent.ps1
    Uninstall : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-CaptureQueue.ps1
    Detection : registry  HKLM\SOFTWARE\PrintToAny  value AgentVersion  exists

  No -ServerUrl or -ApiKey on the command line: the installer reads
  agent-config.json beside it, so the key stays out of process listings and logs.
  One package covers x64 and ARM64.
"@ -ForegroundColor DarkGray
