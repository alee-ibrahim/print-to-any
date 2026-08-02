# print-to-any

Follow-me printing for Windows estates. One print queue on every PC instead
of fifty. Users print to **Print Anywhere**, then release the job from a PWA at
whichever printer they are standing next to.

Design rationale and the measurements behind it: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

> **Status: working, not yet in production.** Capture, release, page-setup
> fidelity, the QR flow and the security boundaries have all been verified against
> real hardware — see [Verified](#verified). What has *not* been exercised is Entra
> sign-in against a live tenant, and nothing has run at more than one concurrent
> user. Treat it as a solid starting point rather than a finished product, and read
> [Not yet verified](#not-yet-verified) before deploying it to people.

## How it works

```
Client PC  ── Intune Win32 app, install context System
  "Print Anywhere"          local queue, paused, inbox driver, A4 default
  PrintToAny.Agent          LocalSystem service
      reads spool bytes + DEVMODE straight from the spooler
      POST /api/jobs  ──────────────────┐   (outbound HTTPS only)
                                        │
Print server ── PrintToAny.Server       ▼
  API + PWA + SQLite in one process
  ~50 physical printer queues, installed locally, never shared
      on release: StartDocPrinter(datatype XPS2GDI, captured DEVMODE)
          └─ Windows spooler → that printer's own driver → PCL/PS → TCP 9100
```

Three properties worth knowing, because they are what make it simple:

- **No custom print driver.** The capture queue uses the inbox
  `Microsoft XPS Document Writer v4`, so there is no driver package, no
  `pnputil`, no EV certificate and no attestation signing.
- **No printer sharing.** Blocked estate-wide by the PrintNightmare GPO
  (`RegisterSpoolerRemoteRpcEndPoint = 2`), so capture is local per PC and the
  agent uploads over HTTPS. No spooler RPC is exposed on any host.
- **No rasteriser.** Release re-injects the XPS payload as `XPS2GDI` and the
  destination printer's own driver renders it. That is why a host-based device
  that speaks neither PostScript nor PDF works — see decision 3.

## Finding the right printer: QR stickers

Each printer gets a sticker carrying `https://<host>/p/<code>`. Scan it with the
phone camera, sign in once, tap once. This is the primary way users pick a
printer — the list at `/` is the fallback.

Stickers rather than a location list because **much of the fleet has no Location
field set**, and maintaining one by hand across fifty devices and several floors
would rot immediately. The sticker carries the identity instead.

```
[sticker on printer]  ──scan──▶  /p/PTX6HP
                                    │ not signed in?
                                    ▼
                              Entra SSO ──returns to──▶ /p/PTX6HP
                                    │
                              "1 document waiting"  ──tap──▶ printed here
```

Print the sheet from **`/stickers.html`** (admins only — `AdminSamAccounts`).
Codes are issued automatically for every installed printer at startup, and
existing codes are never reissued, so stickers already on walls keep working.

Details that matter in practice:

- **The code is not a secret.** The sticker is physically stuck to a printer
  where anyone can photograph it. It grants nothing alone: the scanner still
  signs in with Entra and still only ever sees their own jobs. Codes are random
  rather than sequential only so one sticker cannot enumerate the estate.
- **The code is printed as text too**, in a 6-character alphabet with no `0/O`,
  `1/I/L` or `U`. Cameras fail; people type it or read it out to IT. Lower case
  and hyphens are accepted.
- **One tap, not automatic.** `AutoReleaseOnScan` exists but defaults off: a scan
  is easy to trigger by accident or at the wrong device, and printing everything
  unprompted can leave a confidential document in someone else's tray — the exact
  thing pull printing exists to prevent.
- Scanning a printer that has been uninstalled returns a clear message quoting
  the code, so IT can find the sticker.

## Layout

```powershell
dotnet build PrintToAny.sln              # all three projects
.\deploy\Build-AgentPackage.ps1          # agent package, x64 + ARM64, key embedded
```

| Path | What |
|---|---|
| `PrintToAny.sln` | All three projects. |
| [src/PtaSpool/PtaSpool.cs](src/PtaSpool/PtaSpool.cs) | Spooler interop. Its own project, referenced by both agent and server, so capture and release cannot drift apart. Also loaded by the spike via `Add-Type`, which is why it stays free of modern C# syntax. |
| [tools/IppClient.psm1](tools/IppClient.psm1) | IPP client. Used for probing printer capability and live status, not as a transport. |
| [agent/PrintToAny.Agent/](agent/PrintToAny.Agent/) | Capture agent, .NET 8 Windows service. |
| [server/PrintToAny.Server/](server/PrintToAny.Server/) | API + release + PWA + SQLite, one process. |
| [deploy/](deploy/) | Build and Intune install scripts. |
| [tools/Spike-CaptureReinject.ps1](tools/Spike-CaptureReinject.ps1) | Diagnostic harness. Proves capture/re-inject against real hardware. |

## Setting it up

Everything that differs between deployments lives in **one file**: `config.json`
at the repo root. Copy `config.sample.json` over it, or just run the setup script
and it will create it for you.

```powershell
git clone <repo> C:\print-to-any
cd C:\print-to-any

.\Setup-Server.cmd          # double-click also works - it self-elevates
```

First run creates `config.json` and stops so you can fill it in. Run it again and
it does the lot: generates the agent API key, publishes the server, creates the
printer queues if `deploy\printers.csv` exists, writes the secrets file and locks
its ACLs, registers and starts the service, and builds the client agent package.

It is safe to re-run — every step is idempotent.

You still need the Entra app registration first, because the server refuses to
start in Production without it.

### 1. Entra app registration

Web app (not SPA — the server runs the OIDC code flow and issues a cookie).

- Redirect URI: `https://<host>/signin-oidc`
- Front-channel logout: `https://<host>/signout-callback-oidc`
- **API permissions → Microsoft Graph → delegated → `User.Read`** (new
  registrations already have it — confirm it is there and granted)

### Identity mapping: why `User.Read` and not an optional claim

The spooler records the submitter as a bare sAMAccountName (`asmith`), and that
has to be matched to the signed-in user. **There is no
`onpremisessamaccountname` optional claim in Entra** — the
[optional claims reference](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference)
lists only `onprem_sid` for on-premises data. Emitting the account name in a JWT
needs a claims mapping policy created through Graph or PowerShell, plus
`acceptMappedClaims` or a custom signing key.

So the server resolves it itself, trying three routes in order — all
portal-configurable:

| # | Route | Setup |
|---|---|---|
| 1 | An existing claim | Nothing. Only fires if you *have* configured a mapping policy. |
| 2 | **Graph `/me?$select=onPremisesSamAccountName`** | `User.Read` delegated. **Recommended.** One call per sign-in, then cached in the auth cookie. |
| 3 | `onprem_sid` optional claim, translated against the domain | Add the `onprem_sid` optional claim; server must be domain-joined and able to reach a DC. |

Deriving it from the UPN prefix is deliberately **not** attempted unless you set
`AllowUpnPrefixFallback`. Where the prefix differs from sAMAccountName it resolves
to the wrong person, silently — someone would see and be able to print another
person's documents.

If none of the routes work the user signs in fine but sees an explanatory message
instead of a job list. It fails closed rather than guessing.

**Cloud-only accounts have no `onPremisesSamAccountName` at all**, so they can
never be matched to a spooled job. Everyone who prints must be a synced account.

### 2. Server

Runs **on the print server**, because release calls the local Windows spooler.
Install the ~50 physical printers as ordinary local queues; do not share them.

Add your own account to the admin list so you can reach the sticker sheet:

```jsonc
"PrintToAny": { "AdminSamAccounts": [ "asmith" ] }
```

Setting the **Location** field on each queue is optional. It only groups the
fallback picker at `/`; the QR flow does not depend on it, which is the point —
much of the fleet has no Location set. If you do want it, the devices already
report the string over IPP:

```powershell
Import-Module .\tools\IppClient.psm1
(Get-IppPrinterAttributes -Url http://10.0.20.15:631/ipp/print).Attributes['printer-location']
```

Publish it, then let `Install-Server.ps1` handle the secrets — do **not** put them
in `appsettings.json`, which ships inside the publish folder. See
[Secrets](#secrets--the-complete-list) and
[Deploying to the server](#deploying-to-the-server).

```powershell
dotnet publish server\PrintToAny.Server -c Release -o .\publish
```

The server refuses to start in Production without Entra configured.

### 3. Agent

`Setup-Server.ps1` already built this into `dist\agent`. To rebuild it alone:

```powershell
.\deploy\Build-AgentPackage.ps1          # add -Zip to get a single file to hand around
```

**`dist\agent` contains the API key** in `agent-config.json`. Treat the folder as
a credential — `dist/` is gitignored for that reason.

Two ways to deploy it:

**Pilot / manual** — copy the folder to the PC and double-click
`Install-Agent.cmd`. It self-elevates and reads the bundled config.

**Intune** — Win32 app, install context **System**:

```
IntuneWinAppUtil.exe -c .\dist\agent -s Install-Agent.ps1 -o <outdir>

Install   : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Agent.ps1
Uninstall : %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Uninstall-CaptureQueue.ps1
Detection : registry  HKLM\SOFTWARE\PrintToAny  value AgentVersion  exists
```

Note there is **no `-ApiKey` on the command line**. The installer reads
`agent-config.json` beside it, so the key stays out of process listings and out of
Intune's own logs. Passing it explicitly still works for automation.

One package covers x64 and ARM64 — `Install-Agent.ps1` picks by `OSArchitecture`,
so Snapdragon laptops get a native build rather than Prism emulation. Pin the
64-bit PowerShell host; Intune sometimes uses the 32-bit one, in which the printer
cmdlets misbehave, and the installer refuses rather than half-configuring.

## What is reachable without signing in

Measured, not assumed. Everything else redirects (302) to Entra.

| Path | Anonymous | Why |
|---|---|---|
| `/`, `/index.html` | 200 | App shell. Contains no data — it calls `/api/me`, gets `authenticated:false`, and renders a Sign in button. |
| `/manifest.json`, `/sw.js`, `/icon.svg` | 200 | Required for the PWA to install. |
| `/p/{code}` | 200 | Must be, or scanning a sticker while signed out would dead-end instead of prompting sign-in. Serves the same shell; the printer and job data behind it require auth. |
| `/api/me` | 200 | Returns only `authenticated:false` and where to sign in. |
| `/healthz` | 200 | So the tunnel and monitoring can probe it. |
| `/api/jobs` | key | Agent upload. Bearer key, fixed-time compared. Block this at the tunnel edge. |
| **everything else** | **302** | `/api/my/jobs`, `/api/scan/*`, `/api/printers`, `/api/admin/*`, `/admin.html`, `/stickers.html` |

**The admin pages are not static files.** They live in `private/` rather than
`wwwroot/`, outside the reach of the static-file middleware, and are served by an
endpoint that checks the caller is an administrator. A signed-in non-admin gets
**404, not 403** — no point advertising that the page exists. Publishing the admin
UI to anyone who can reach the tunnel would be careless even though its data
endpoints are gated.

## Deploying to the server

Two things go to the print server. The agent payload goes to Intune, not here.

```powershell
# On your build machine
dotnet publish server\PrintToAny.Server -c Release -o .\publish
```

Copy to the server:

| From | To | What |
|---|---|---|
| `.\publish\` | `C:\PrintToAny\` | The application |
| `.\deploy\` | `C:\PrintToAny\deploy\` | Setup scripts |

Then, on the server, elevated, in order:

```powershell
# 1. Install every vendor print driver you need, then create the queues.
#    The server is the ONLY machine that needs vendor drivers - it does the
#    rendering. Clients only ever use the inbox capture driver.
cd C:\PrintToAny\deploy
.\Add-PhysicalPrinters.ps1 -ListDrivers            # exact driver names
.\Add-PhysicalPrinters.ps1 -Path .\printers.csv -WhatIf
.\Add-PhysicalPrinters.ps1 -Path .\printers.csv

# 2. Secrets, ACLs, Windows service. Prints the agent key once - keep it.
.\Install-Server.ps1 -PublishPath C:\PrintToAny `
    -PublicBaseUrl https://print.example.org `
    -TenantId <guid> -ClientId <guid> -ClientSecret '<secret>' `
    -AdminSamAccounts asmith -BehindReverseProxy
```

The server refuses to start in Production without Entra configured, so do the app
registration first, including the ``User.Read`` delegated Graph permission.

Nothing else needs installing: no IIS, no SQL Server, no .NET runtime if you
publish self-contained. `Install-Server.ps1` registers the service as LocalSystem,
which it must be to drive the local print queues.

## Secrets — the complete list

There are exactly **two** secrets in the whole system.

| Secret | Where it lives | Protection |
|---|---|---|
| **`PrintToAny:AgentApiKey`** | Server: `C:\ProgramData\PrintToAny\server.json`<br>Agent: `C:\ProgramData\PrintToAny\agent.json` | Both directories ACLed to SYSTEM + Administrators, inheritance broken |
| **`AzureAd:ClientSecret`** | Server: same `server.json` | Same |

Nothing else is secret. SQLite has no password, and `TenantId` / `ClientId` are
identifiers rather than credentials. The QR codes are not secrets either — they
are stuck to printers in public.

**Secrets are not in `appsettings.json`.** That file ships inside the publish
folder and is readable by anyone who can read the application directory, so it
stays blank. Precedence is `appsettings.json` → `server.json` (ACLed, in
ProgramData) → environment variables, so a service definition can override
without touching disk.

`Install-Server.ps1` writes `server.json`, applies the ACLs, verifies no
Users/Everyone/Authenticated ACE survived, and generates the agent key if you do
not supply one — printing it once so you can pass it to `Install-Agent.ps1`.

```powershell
.\deploy\Install-Server.ps1 -PublishPath C:\PrintToAny `
    -PublicBaseUrl https://print.example.org `
    -TenantId <guid> -ClientId <guid> -ClientSecret '<secret>' `
    -AdminSamAccounts asmith -BehindReverseProxy
```

Worth doing later: replace the Entra client secret with a **certificate**
credential in the machine store (non-exportable). Microsoft.Identity.Web supports
it, and it removes the one secret that otherwise needs rotating on a schedule.

## Exposing it to the internet (Cloudflare Tunnel)

So users on mobile data can release jobs. Three config changes:

```jsonc
"PrintToAny": {
  "PublicBaseUrl": "https://print.example.org",   // baked into every QR sticker
  "BehindReverseProxy": true                        // trust X-Forwarded-Proto
}
```

- **`PublicBaseUrl` must be set before printing any stickers.** Without it the URL
  comes from the incoming request, so printing from the server console encodes
  `http://localhost:5199` into all of them — discovered only after they are on
  fifty printers. The admin pages refuse to be helpful about it and show a warning.
- **`BehindReverseProxy`** makes the app trust `X-Forwarded-Proto`. Without it the
  app thinks the request was plain HTTP: the Secure auth cookie is never sent, and
  `UseHttpsRedirection` loops. Only loopback is trusted as a proxy, which is where
  `cloudflared` connects from.
- Add the public callback to the Entra app registration:
  `https://print.example.org/signin-oidc`.

### Do not expose the agent upload path

```yaml
# cloudflared config.yml
tunnel: <tunnel-id>
credentials-file: C:\Users\<svc>\.cloudflared\<tunnel-id>.json
ingress:
  # Agents must NOT be reachable from the internet. Blocked at the edge, before
  # the tunnel: documents never traverse Cloudflare, and a leaked agent key -
  # which sits on every laptop - cannot be used from outside the building.
  - hostname: print.example.org
    path: ^/api/jobs
    service: http_status:404

  - hostname: print.example.org
    service: http://localhost:5199

  - service: http_status:404
```

Agents then point at the **internal** address, users at the public one. The
consequence is deliberate and worth stating plainly: a laptop on mobile data
cannot *upload* a new job, but it can still *release* one already uploaded. Jobs
print-captured off-network simply wait in the local paused queue until the machine
is back on the network — which is exactly what the paused-queue-as-retry-buffer
design already does.

If you decide capture-from-anywhere is worth more than keeping documents off
Cloudflare's edge, drop that first ingress rule. That is a policy call, not a
technical one: Cloudflare terminates TLS, so every document would be decrypted at
their edge in transit.

Worth adding at the Cloudflare side regardless: rate limiting on `/p/*` and
`/api/*`, and optionally Cloudflare Access as a second gate in front of Entra.

## Performance note

`Win32_Printer` enumeration is **slow** — measured at ~6.4 seconds on a server
with one unreachable printer, because WMI probes each device. Called per request
that made `/api/printers` take 6s and `/api/admin/printers` 12s, while the PWA
polls every 10 seconds.

The printer list is therefore cached and refreshed on a background timer
(`PrinterRefreshSeconds`, default 20), so no user request ever waits on WMI:

| endpoint | per request, uncached | cached |
|---|---|---|
| `/api/printers` | 6,366 ms | **15 ms** |
| `/api/scan/{code}` | 6,336 ms | **31 ms** |
| `/api/admin/printers` | 12,543 ms | **12 ms** |

If enumeration takes over two seconds the server logs a warning naming the likely
cause, since an offline queue is usually the reason.

## Verified

Measured on `WS-0142` against `2F-FIN-BRO-L3551CDW` (a host-based colour Brother
advertising no PostScript and no PDF — the hardest case in the estate):

- Capture holds a job with no paper produced; spool bytes read back via
  `OpenPrinter("Print Anywhere, Job N")` + `ReadPrinter`.
- Payload is a valid XPS OPC package reported as datatype `RAW`.
- Re-injected as `XPS2GDI`, a real A4-landscape PDF rendered correctly on the
  Brother — tables, `Faruma` and `MVBoli` Thaana, `Wingdings2` symbols intact.
- Captured DEVMODE reproduces page setup on release
  (`landscape, paper=9 (A4)`), against a target whose own default is
  `portrait, paper=1 (Letter)`.
- Agent → server upload: multipart, metadata, job store, SQLite, queue drain.
- Agent key rejects missing and wrong tokens with 401 (fixed-time comparison).
- Job data directory ACLed to SYSTEM + Administrators, inheritance broken; a
  non-elevated session is denied even reading the ACL.
- **Release through the API end to end**, using a paused queue as the target so
  the job is held and can be inspected: arrived as datatype `XPS2GDI` with
  `orientation=2`, `paperSize=9`. Page setup survives the full HTTP round trip.
- **Ownership check.** Signed in as a different account: 0 jobs visible, and
  releasing someone else's job returns 404 and logs
  `SECURITY: someoneelse attempted to release job 1 belonging to asmith`.
- Document deleted from disk on release; orphan sweep clears files with no row.
- **QR flow end to end**: codes issued per printer, `/p/<code>` serves the app,
  SVG sticker renders, scan lists only the caller's jobs, one-tap release arrives
  as `XPS2GDI` with `landscape, paper=9 (A4)`, nothing left on disk.
- Code normalisation: `ptx-6hp` resolves the same as `PTX6HP`; an unknown code
  returns 404; a non-admin gets 403 from the sticker endpoints.
- **Driven in a real browser** (Playwright): sign-in, empty state, sticker sheet
  with rendered QR images, scan page, offline/paused warning, and "Print all 2
  documents" → both released to a physical Brother as `XPS2GDI` with landscape
  and portrait preserved respectively. Zero console errors on every page.

## Printer status: use PrinterState, not PrinterStatus

Measured on Windows 11, because this caused two bugs:

| Queue | `PrinterStatus` | `PrinterState` | Reality |
|---|---|---|---|
| paused | 1 | `0x1` | Paused |
| offline | 1 | `0x80` | Offline |
| ready | 3 | `0x0` | Ready |

`PrinterStatus` is `1` ("Other") for both paused and offline, so it cannot tell
them apart. `Win32_Printer.PrinterState` carries the `PRINTER_STATUS_*` bitmask
and can — as does `MSFT_Printer.PrinterStatus` in `root/standardcimv2`, which
reports the same numbers.

Both the agent's pause enforcement and the server's status column depend on this.
Note that `Pause()` on an already-paused queue returns 0, so a wrong check fails
silently rather than loudly.

## Not yet verified

- **Entra sign-in and on-premises account resolution** actually working end to end.
  Everything user-facing depends on that one claim. The release path above was
  exercised through the development sign-in stub instead.
- **Margin fidelity** versus printing direct — needs measuring on paper, not
  eyeballing.
- Anything at more than one concurrent user.

## Development without a tenant

`ASPNETCORE_ENVIRONMENT=Development` with no `AzureAd:ClientId` enables
`/dev/signin?user=<samAccountName>`, which issues the auth cookie for any
identity you name. The PWA shows a warning banner while it is active.

It is reachable **only** when the environment is Development *and* Entra is
unconfigured, and Production refuses to start without Entra at all — so it cannot
be switched on by accident.

To test release without wasting paper, target a paused queue: the job is held,
and `Spike-CaptureReinject.ps1 -Action List` shows the datatype and page setup
that actually arrived.

## Deferred

Pull model only for now: print, open the pinned PWA, release. Web Push
notifications, encryption at rest, and subnet-based printer filtering are all
deliberately out of v1 — see the table in the architecture doc.

## Prior art

`PrintJobExtractor.cs` and `PrnPrinter.cs` from
[FollowMeFree](https://github.com/m1k3mac/FollowMeFree) (MIT) are the origin of
the paused-queue capture technique. The interop here is adapted from them;
the rest is not a fork. Defects deliberately not inherited: printed documents
retained forever in a `Printed` folder, `;`-delimited filenames that corrupt on a
document named `Budget;2026`, and PIN-only authentication.
