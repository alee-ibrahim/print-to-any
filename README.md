# print-to-any

**Follow-me printing for Windows estates.** One print queue on every PC instead of
fifty. People print to a single queue called *Print Anywhere*, walk to any printer,
scan the QR sticker on it, and their document comes out.

No per-printer queues on client machines. No custom print driver. No print server
shares. No rasteriser.

---

## Contents

- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Quick start](#quick-start)
- [Entra app registration](#entra-app-registration)
- [Adding printers](#adding-printers)
- [QR stickers](#qr-stickers)
- [Deploying the agent](#deploying-the-agent)
- [Publishing to the internet](#publishing-to-the-internet)
- [Configuration reference](#configuration-reference)
- [Security model](#security-model)
- [Operations](#operations)
- [Troubleshooting](#troubleshooting)
- [Project status](#project-status)
- [Licence](#licence)

---

## Features

**For people printing**

- Print from any application to one queue, then choose the printer afterwards.
- Scan the QR sticker on a printer, sign in with your work account, tap once.
- Works from a phone on mobile data as well as from a desk.
- Installs as a phone or desktop app (PWA) — no app store, no install required.
- Nothing prints until you are standing at the device, so documents never sit
  forgotten in an output tray.
- Page setup is preserved: orientation, paper size, duplex, colour and copies all
  come out as they were set.

**For administrators**

- One Intune app for the whole estate, x64 and ARM64 in a single package.
- Printers are managed on the server only; clients never see them.
- QR stickers generated automatically, printable as a sheet or one at a time.
- Friendly per-printer labels — *"2F — Finance, by the kitchen"* — independent of
  the Windows queue name.
- Live printer status: ready, offline, paused, out of paper, door open, toner low.
- Held jobs are deleted automatically after a configurable period.
- One `config.json` and one setup script for the entire deployment.

**Technical**

- **No custom print driver.** Uses the inbox *Microsoft XPS Document Writer*, so
  there is no driver package, EV certificate or attestation signing.
- **No printer sharing.** Nothing depends on the print spooler accepting remote
  connections, so it works under PrintNightmare hardening
  (`RegisterSpoolerRemoteRpcEndPoint = 2`).
- **No rasteriser and no Ghostscript.** Each printer's own driver renders the job,
  so devices that understand neither PostScript nor PDF still print correctly.
- **Documents never touch client disk.** The agent reads the spooled job straight
  from the Windows spooler and uploads it.
- **Works offline.** Jobs printed away from the network wait in the local queue
  and upload when the machine reconnects.

---

## How it works

```
Client PC                                    one Intune app, installed as SYSTEM
  ┌──────────────────────────────────────┐
  │ "Print Anywhere"  local queue, paused│   nothing prints here; jobs are held
  │ PrintToAny.Agent  LocalSystem service│
  │     reads spooled bytes + page setup │
  │     uploads over HTTPS ──────────────┼──┐   outbound only
  └──────────────────────────────────────┘  │
                                            ▼
Print server                          ┌───────────────────────────────────┐
                                      │ PrintToAny.Server                 │
  ~50 printer queues, local only      │   API + web app + SQLite          │
  (the only machine with vendor       │   holds jobs until released       │
   drivers installed)                 └───────────────────────────────────┘
                                            ▲
                                            │  scan sticker, sign in, tap
                                      ┌─────┴─────┐
                                      │ phone or  │
                                      │  desktop  │
                                      └───────────┘
```

On release the server hands the job to the chosen Windows queue, and that
printer's own driver renders it and sends it to the device. That single decision
is why no format conversion is needed anywhere in the system.

Full design rationale and the measurements behind each decision:
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Requirements

### Print server

| | |
|---|---|
| **OS** | **Windows Server 2022 or 2025.** Not Windows 10 (out of support). Windows 11 works but Windows Protected Print Mode disables third-party print drivers, and this server needs them — it does the rendering. |
| **CPU** | 4 vCPU. Rendering is CPU-bound and roughly single-threaded per job, so cores buy concurrency. |
| **RAM** | 8 GB minimum, 16 GB comfortable. Each release is buffered in memory, and the upload limit defaults to 200 MB. |
| **Disk** | 100 GB. Held jobs are full spool files and expire on a TTL. |
| **Network** | Static IP, and **routable to every printer subnet**. With printers spread across floors and VLANs this is the constraint most likely to bite. |
| **Certificate** | Agents connect over HTTPS. Internal CA or ACME. |
| **Drivers** | Every printer model's vendor driver must be installed here. This is the only machine that needs them. |

Domain join is not required — identity matching is a claim comparison — but is
recommended for patching and management.

The server is a single point of failure for printing. Held jobs are ephemeral
(TTL, default 8 hours), so losing it means people reprint rather than lose work; a
nightly snapshot is sufficient.

### Client PCs

Windows 10 or 11, x64 or ARM64. Nothing else — no runtime, no vendor drivers, no
printer queues.

### Identity

Microsoft Entra ID with **directory-synced accounts**. Cloud-only accounts have no
on-premises account name and cannot be matched to a print job.

---

## Quick start

```powershell
git clone https://github.com/alee-ibrahim/print-to-any C:\print-to-any
cd C:\print-to-any
.\Setup-Server.cmd
```

Double-clicking `Setup-Server.cmd` works too — it requests administrator rights
itself.

The first run creates `config.json` and stops so you can fill it in. Run it again
and it does everything else:

1. generates the agent API key and saves it back to `config.json`
2. publishes the server
3. creates the printer queues, if `deploy\printers.csv` exists
4. writes the secrets file and locks its permissions
5. registers and starts the Windows service
6. builds the client agent package with the key already embedded

Every step is idempotent, so re-run it whenever you change configuration.

---

## Entra app registration

Create an app registration before running setup — the server refuses to start
without one.

| Setting | Value |
|---|---|
| Platform | **Web** (not SPA — the server runs the OIDC flow and issues a cookie) |
| Redirect URI | `https://your-host/signin-oidc` |
| Front-channel logout | `https://your-host/signout-callback-oidc` |
| API permission | **Microsoft Graph → Delegated → `User.Read`**, granted |
| Client secret | Create one; put it in `config.json` |

### Why `User.Read`

The Windows spooler records who submitted a job as a bare account name such as
`asmith`. To show someone their own jobs, that has to be matched to the signed-in
user.

**Entra has no `onpremisessamaccountname` optional claim** — the
[optional claims reference](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference)
lists only `onprem_sid` for on-premises data. Putting the account name in a token
requires a claims mapping policy, `acceptMappedClaims` and possibly a custom
signing key.

So the server resolves it, trying three routes in order:

| Route | What it needs |
|---|---|
| An existing claim | Nothing. Used if you have configured a mapping policy. |
| **Microsoft Graph `/me`** | `User.Read`. **Recommended.** One call per sign-in, then cached in the session. |
| `onprem_sid`, translated against the domain | The `onprem_sid` optional claim, and a domain-joined server. |

If none succeed the person signs in normally but sees an explanation instead of a
job list. It never guesses.

---

## Adding printers

Printers are ordinary Windows print queues on the print server, and **a queue
cannot be created before its driver exists there** — `Add-Printer` fails
outright. Three ways to get the driver on the server, best first:

| Approach | When |
|---|---|
| **INF package** — vendor's "driver only" download, path in the CSV's `DriverInf` column | Preferred. The script stages it with `pnputil` and registers it. No vendor tray applications or background services on your server. |
| **`Microsoft IPP Class Driver`** — inbox, nothing to install | Any IPP Everywhere or AirPrint printer. Fewer paper sizes and no vendor finishing options, but zero driver management. Good for a mixed estate. |
| **Vendor installer** | Last resort. It creates its own queue and installs software you do not want on a server. Install it, delete the queue it made, then use the script for a clean one. |

Only the **server** ever needs vendor drivers — it does all the rendering. Client
PCs never get them, which is also why ARM64 laptops need nothing special.

Then create the queues from a CSV:

```powershell
cd C:\print-to-any\deploy
.\Add-PhysicalPrinters.ps1 -ListDrivers                    # exact driver names
.\Add-PhysicalPrinters.ps1 -Path .\printers.csv -WhatIf    # dry run
.\Add-PhysicalPrinters.ps1 -Path .\printers.csv
```

`printers.csv` — see [deploy/printers.sample.csv](deploy/printers.sample.csv):

```csv
Name,Address,Driver,Location,DriverInf
2F-FIN-BRO-L3551CDW,prn-2f-fin.example.org,Brother DCP-L3551CDW series,2F - Finance,D:\drivers\brother\BROHL17A.INF
1F-REC-KYO-M2540,prn-1f-rec.example.org,Microsoft IPP Class Driver,1F - Reception,
```

`DriverInf` is optional — supply it and a missing driver is staged automatically;
omit it and the driver must already be present, or be inbox.

Use DNS names rather than IP addresses unless every printer has a DHCP
reservation. The script creates the port, creates the queue, sets A4 as the
default and never shares it. Existing queues are left alone unless you pass
`-Force`.

If a driver name does not match, the error tells you exactly what to do rather
than just failing — the `Driver` column must match the name the INF declares,
character for character.

New queues are picked up automatically and issued a QR code.

---

## QR stickers

Each printer gets a sticker carrying `https://your-host/p/CODE`. Scan it, sign in
once, tap once.

Stickers rather than a printer list because the Windows *Location* field is
usually unset across a real estate, and maintaining one by hand rots immediately.

**Manage printers** at `https://your-host/admin.html` (administrators only):

- **Set the label.** This is what someone reads after scanning, so describe a
  place — *"2F — Finance, by the kitchen"* — not a model number. Default labels
  are the queue name, which means nothing in a corridor.
- **Print one sticker** to replace a damaged label, or the whole sheet from
  `https://your-host/stickers.html`.
- **Issue a new code** if a sticker is damaged or moved. The old code stops
  working immediately, so replace the label before anyone tries to print.
- **Remove** printers that have been decommissioned.

Practical notes:

- Set `publicBaseUrl` **before printing any stickers.** It is baked into every QR
  code, and getting it wrong is only discovered after they are on the wall. The
  admin pages warn until it is set.
- The code is printed as text as well as in the QR, using an alphabet with no
  `0/O`, `1/I/L` or `U`. Cameras fail; people type it or read it out. Lower case
  and hyphens are accepted.
- The code is **not a secret** — the sticker is on a printer where anyone can
  photograph it. It grants nothing on its own.

---

## Deploying the agent

`Setup-Server.ps1` builds the package into `dist\agent`. To rebuild it alone:

```powershell
.\deploy\Build-AgentPackage.ps1          # -Zip for a single file
```

**Pilot or manual** — copy the folder to a PC and double-click
`Install-Agent.cmd`. It requests administrator rights and reads its own
configuration.

**Intune** — Win32 app, install context **System**:

```
IntuneWinAppUtil.exe -c .\dist\agent -s Install-Agent.ps1 -o <outdir>

Install   : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Agent.ps1
Uninstall : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-CaptureQueue.ps1
Detection : registry  HKLM\SOFTWARE\PrintToAny  value AgentVersion  exists
```

One package covers x64 and ARM64; the installer picks the right binary, so
Snapdragon laptops get a native build. Use the 64-bit PowerShell path shown above
— Intune sometimes invokes the 32-bit host, in which the printer cmdlets misbehave.

> `dist\agent` contains the API key in `agent-config.json`. Treat the folder as a
> credential. `dist/` is excluded from source control.

---

## Publishing to the internet

So people on mobile data can release jobs. Cloudflare Tunnel is installed and run
for you — set it in `config.json` and `Setup-Server.cmd` does the rest:

```jsonc
"publicBaseUrl": "https://print.example.org",
"behindReverseProxy": true,
"cloudflare": {
  "enabled": true,
  "tunnelToken": "eyJhIjoi..."
}
```

Get the token from **Cloudflare Zero Trust → Networks → Tunnels → Create a tunnel
→ Cloudflared**. Setup downloads `cloudflared`, installs it as a Windows service,
configures restart-on-failure and starts it. Re-running setup reinstalls it with
the current token.

In the tunnel's **Public Hostname** configuration, point your hostname at
`HTTP → localhost:5199`.

`behindReverseProxy` makes the app trust `X-Forwarded-Proto`. Without it the
sign-in cookie is never sent and HTTPS redirection loops.

### The agent upload path is never exposed

`/api/jobs` must not be reachable from the internet. The agent key sits on **every
client machine**, so one leaked key would let anyone submit print jobs — and
Cloudflare terminates TLS, so uploaded documents would be decrypted at its edge.

**The server enforces this itself.** Any request to `/api/jobs` carrying proxy
headers (`CF-Ray`, `CF-Connecting-IP`, `X-Forwarded-For`, `X-Original-For`,
`X-Forwarded-Host`) is refused with *not found*, before the API key is even
checked. Agents connect directly to `internalServerUrl` and carry none of them.

| Request | Result |
|---|---|
| Direct from an agent | accepted |
| Same key, arriving through the tunnel | **404** |

Add a path rule in the dashboard blocking `^/api/jobs` as well — but as defence in
depth. The server-side check is the one that does not depend on a dashboard being
configured correctly. Set `rejectAgentUploadViaProxy` to `false` only if your
agents genuinely reach the server through a proxy.

The consequence is deliberate: a laptop on mobile data cannot upload a *new* job,
but can release one already uploaded. Jobs captured off-network wait in the local
queue until the machine is back on the network.

Also worth adding at the edge: rate limiting on `/p/*` and `/api/*`.

---

## Configuration reference

One file, `config.json`, at the repository root. Copy from
[config.sample.json](config.sample.json).

| Key | Default | Purpose |
|---|---|---|
| `publicBaseUrl` | — | Address people reach. **Baked into every QR sticker.** |
| `internalServerUrl` | — | Address agents reach. Usually differs from the above. |
| `entra.tenantId` | — | App registration. |
| `entra.clientId` | — | App registration. |
| `entra.clientSecret` | — | App registration. |
| `adminSamAccounts` | `[]` | Who may manage printers and print stickers. Empty means nobody. |
| `agentApiKey` | generated | Shared by server and agents. Created on first setup. |
| `behindReverseProxy` | `true` | Trust `X-Forwarded-Proto` behind a tunnel or proxy. |
| `jobTtlHours` | `8` | Unreleased jobs are deleted after this long. |
| `queueName` | `Print Anywhere` | What people see in the print dialog. |
| `installDir` | `C:\PrintToAny` | Server application directory. |
| `dataRoot` | `C:\ProgramData\PrintToAny` | Secrets, held jobs, logs. |
| `listenUrl` | `http://localhost:5199` | Where the service listens locally. |

Server-side settings not usually changed live in
[appsettings.json](server/PrintToAny.Server/appsettings.json), including
`maxUploadBytes`, `purgeIntervalMinutes`, `printerRefreshSeconds`,
`excludedPrinters` and `autoReleaseOnScan`.

**`autoReleaseOnScan`** prints everything the moment a sticker is scanned, with no
tap. It defaults to off: a scan is easy to trigger by accident or at the wrong
device, and printing unprompted can leave a confidential document in someone
else's tray — the thing follow-me printing exists to prevent.

---

## Security model

### Identity is the boundary

A job is only ever shown to the account the spooler recorded as its submitter.
Every check fails closed — a mismatch returns *not found*, and is logged. There is
no fuzzy matching. Deriving the account from the email prefix is available as
`allowUpnPrefixFallback` but **off by default**, because where the two differ it
resolves to the wrong person silently.

### What is reachable without signing in

| Path | Anonymous | Why |
|---|---|---|
| `/`, static assets | yes | App shell only. Contains no data. |
| `/p/{code}` | yes | Otherwise scanning a sticker while signed out would dead-end. |
| `/api/me` | yes | Returns only whether you are signed in. |
| `/healthz` | yes | Monitoring and tunnel probes. |
| `/api/jobs` | key | Agent upload. Block at the edge if internet-facing. |
| everything else | **no** | Redirects to Entra. |

The administration pages are **not** static files — they are served only to
administrators, and a signed-in non-administrator gets *not found* rather than
*forbidden*.

### Documents

- Never written to disk on client machines. The agent reads them from the spooler
  and uploads them.
- On the server, stored under `dataRoot` with permissions restricted to SYSTEM and
  Administrators, and filenames that reveal nothing.
- Deleted the moment they are released, and purged on TTL if never released.
- Orphaned files with no database record are swept at startup.

### Secrets

Two, neither in source control nor in the application directory:

| Secret | Location |
|---|---|
| Agent API key | `%ProgramData%\PrintToAny\server.json` and `agent.json` |
| Entra client secret | `%ProgramData%\PrintToAny\server.json` |

Both directories are restricted to SYSTEM and Administrators with inheritance
broken; setup verifies this and warns if anything else retains access.

The agent key grants **upload only** — there is no read or release endpoint behind
it — so a leaked key permits submitting junk jobs, not reading documents.

Consider replacing the Entra client secret with a certificate in the machine
store; it removes the only credential that needs rotating.

---

## Operations

### Logs

| | |
|---|---|
| Server | Windows Event Log, and `%ProgramData%\PrintToAny\logs` |
| Agent | Windows Event Log, source `PrintToAnyAgent` |
| Install scripts | `%ProgramData%\PrintToAny\logs` |

### Upgrading

```powershell
cd C:\print-to-any
git pull
.\Setup-Server.cmd
```

Configuration and issued QR codes are preserved — codes are never reissued, so
stickers already on walls keep working. Rebuild and redeploy the agent package
only if the agent itself changed.

### Uninstalling a client

```powershell
.\Uninstall-CaptureQueue.ps1
```

Stops and removes the service, discards held jobs, removes the queue, and deletes
the data directory including the stored API key.

---

## Troubleshooting

**Someone signs in but sees no jobs, with a message about their account name.**
The `User.Read` Graph permission is missing or not granted. If the account is
cloud-only rather than directory-synced, it cannot be matched at all.

**A document prints in the wrong orientation or paper size.** Check the
destination queue's defaults on the server. Also confirm the application set page
setup explicitly — some silent-print paths use printer defaults and ignore the
document.

**A printer is missing from the list.** It must be installed as a local queue on
the print server, must not be in `excludedPrinters`, and must not be paused,
offline or session-redirected. The list refreshes on a timer, so allow a few
seconds.

**Scanning a sticker says the printer is no longer installed.** The queue was
removed or renamed. The message quotes the code so you can find the sticker; fix
the queue or remove the entry in the admin page.

**QR codes point at the wrong address.** `publicBaseUrl` was unset or wrong when
they were printed. Correct it and reprint — the codes themselves stay valid.

**Jobs pile up on a client and never upload.** The machine cannot reach
`internalServerUrl`. This is expected off-network; they upload on reconnect. If it
persists, check the Event Log on that machine.

**Nothing is captured at all.** The *Print Anywhere* queue must exist and be
paused. The agent re-pauses it automatically if something resumes it; if the queue
is missing, reinstall the agent package.

---

## Project status

Working and verified against real hardware — capture, release, page-setup
fidelity, the QR flow and the security boundaries all confirmed end to end. Not
yet exercised against a live Entra tenant, and not yet run at more than one
concurrent user. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for what was
measured and what remains open.

Contributions welcome, particularly deployment reports from estates with different
printer fleets.

---

## Licence

MIT — see [LICENSE](LICENSE).

Spooler capture and re-injection techniques are adapted from
[FollowMeFree](https://github.com/m1k3mac/FollowMeFree) (MIT); see
[NOTICE](NOTICE) for the attribution.
