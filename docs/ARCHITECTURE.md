# print-to-any — architecture

Follow-me / pull printing for Windows estates. One print queue on every PC
instead of fifty, with Entra SSO and a PWA for release.

## Decisions

| # | Decision | Why |
|---|---|---|
| 1 | **Capture with a paused queue on a dead port**, not a custom driver or port monitor | No driver development, no EV cert, no attestation signing, no exposure to Windows Protected Print Mode or the third-party driver deprecation. Proven by FollowMeFree. |
| 2 | **Capture queue uses `Microsoft XPS Document Writer v4`; re-inject with datatype `XPS2GDI`** | Measured, not assumed — see Spike results. The queue spools an XPS OPC package under datatype `RAW`, and `winprint` exposes an `XPS2GDI` datatype that converts XPS to GDI for the destination driver — the same universal-rendering property FollowMeFree gets from EMF, but on the modern documented path. Driver choice is governed by **form capability, not version**: `Microsoft enhanced Point and Print compatibility driver` looks like the sensible generic pick and is disqualified, offering only 2 paper forms with no A4. XPS Document Writer v4 offers 110 including A4 and A3. |
| 2a | **Carry the submitting DEVMODE's public fields across to release** | `StartDocPrinter` has no DEVMODE parameter, so a naive re-inject renders against the *destination* queue's defaults — which on the test Brother meant portrait Letter, silently turning a landscape A4 document into portrait. Capture `JOB_INFO_2.pDevMode`, then push the portable fields in via `OpenPrinter`'s `PRINTER_DEFAULTS`. Never copy a whole DEVMODE blob between drivers: the `dmDriverExtra` tail is private to the originating driver. Tray index (`dmDefaultSource`) is deliberately not carried, as it means different things per device. |
| 3 | **Send by re-injecting into a server-side Windows queue**, not IPP or raw 9100 | The spooler does the PDL conversion. Now evidence-backed: the DCP-L3551CDW advertises `document-format-supported = application/octet-stream, image/urf, image/jpeg, image/pwg-raster` and `CMD:PJL,PCL,PCLXL,URF` — **no PostScript, no PDF**. IPP-direct to this fleet would require building a PWG-Raster rasteriser. Port 9100 is additionally fire-and-forget with no job id or status. |
| 4 | **Physical printers are installed once on the print server**, never on clients | Satisfies the original goal. Also shrinks the floating-IP problem from ~50 PCs to one host. |
| 5 | **Harvest two files from FollowMeFree; do not fork it** | `PrintJobExtractor.cs` and `PrnPrinter.cs` hold the hard-won spooler interop. The rest (WinForms Commander on .NET 4.8, PIN auth, SQL Server, IIS, installers) would all be replaced. MIT — attribution retained. |
| 6 | **PWA for release, no native and no mobile app** | One codebase covers desktop and phone. No app store, no Play Store account, no MAUI toolchain. The FollowMeFree Android client is closed-source anyway, so a fork would have supplied no client. |
| 7 | **Entra SSO as an SPA registration (auth code + PKCE)** | Hybrid-joined devices SSO silently in Edge. No client secret to rotate. |
| 8 | **Job bytes never leave the print server**; only metadata reaches the database | Documents are the sensitive asset. The agent connects outbound only — no inbound ports, no SMB shares exposed to the web tier. |
| 9 | **Postgres in Docker**; agent runs native on Windows | Docker 29.1.3 is present, SQL Server is not. The agent must be native because the spooler API is Windows-only. |

## Shape

```
[Client PCs]  ONE queue connection, stock v3 driver, pushed by Intune
     │
     │ SMB print
     ▼
[Windows print server]
     ├── "Print Anywhere"  ← paused queue on LPT1, holds every job
     ├── ~50 physical printer queues (the only place these exist)
     └── Capture Agent  (.NET 8 Windows service)
            • polls the paused queue, extracts spool bytes + datatype
            • encrypts at rest, enforces TTL, deletes after release
            • outbound HTTPS/SignalR only
            • on release: StartDocPrinter(target queue, original datatype)
                     │
                     │ outbound only
                     ▼
[Docker]  ASP.NET Core API + PWA  ←→  Postgres
                     ▲
                     │ Entra SSO (SPA, PKCE)
[PWA in Edge / phone browser]  →  pick printer, release
```

## Release UX

No native popup is needed, because the release UI never touches print bytes —
it just calls the API.

1. **Primary — pull model.** User prints, walks to a printer, opens the pinned
   PWA, releases. This is what commercial pull printing does, and it is better
   than a print-time popup: no guessing which device is free, and nothing sits
   in an output tray.
2. **Popup feel — Web Push.** Service worker plus VAPID push raises a Windows
   notification when a job is held; clicking it opens the PWA on the release
   screen. Close to "Ctrl+P → popup" with zero native code.
3. **Fallback, only if push proves unreliable.** A ~200-line WinForms tray shim
   that watches for held jobs and opens the PWA URL. Additive — no server-side
   change. Windows Focus Assist can suppress notifications, so this stays on
   the table.

## Identity

The spooler reports a Windows account name; Entra issues a token. These must be
correlated exactly.

- The estate is **Entra hybrid-joined** (`AzureAdJoined: YES`, `DomainJoined:
  YES`, `EXAMPLE`), so grant the **User.Read** delegated Graph permission
  on the app registration and match it against `JOB_INFO_1.pUserName`.
- **Fail closed** on any mismatch. Never fall back to fuzzy or partial matching:
  a wrong match means one member releasing another's documents.
- **Measured:** for a local submission the spooler reports `pUserName = 'asmith'`
  — bare sAMAccountName, no domain prefix — and `pMachineName = '\\WS-0142'`.
  So compare the claim directly, with no string splitting. Still to confirm:
  the same field for a job arriving over the **SMB share** from another PC,
  which is the real path in production.

## Fixed on the way past

Defects found in FollowMeFree that this design does not inherit:

- **Documents were never deleted.** `PrnPrinter.cs:160` *moves* each printed job
  to a `Printed\` subfolder, which the README tells you to grant `IIS_IUSRS`
  Full Control. Every document anyone prints accumulates there in plaintext.
  Here: encrypted at rest, deleted on release, TTL-purged if never released.
- **Semicolons corrupted job records.** Metadata was packed into a
  `;`-delimited filename while `SanitizeFileName` only stripped
  `Path.GetInvalidFileNameChars()`, which excludes `;`. A document named
  `Budget;2026` shifted every field and threw in `int.Parse` — *after* the paper
  had come out, reporting failure for a job that printed. Here: sidecar JSON.
- **PIN-only auth behind an IP allowlist.** Replaced by Entra SSO.

## Spike results — 2026-07-30

Run on `WS-0142` against `2F-FIN-BRO-L3551CDW` (10.0.20.16), the host-based
colour Brother that was the main risk to the whole design.

**Established:**

- Paused-queue capture works. Job held on `PTA Capture` (inbox v3 compat driver,
  port LPT1, paused), no paper produced, and 80,967 bytes read back via
  `OpenPrinter("PTA Capture, Job 3")` + `ReadPrinter`.
- The payload is a valid XPS OPC package — `FixedDocumentSequence.fdseq`,
  `Documents/1/FixedDocument.fdoc`, `1.fpage` — in interleaved `.piece` form.
- Reported datatype is `RAW`, **not** EMF. The v3-implies-EMF assumption was
  wrong for this driver.
- `winprint` supports `XPS2GDI`. The Brother queue accepted a re-inject under
  that datatype and the spooler converted and drained it.
- Identity: `pUserName = 'asmith'`, `pMachineName = '\\WS-0142'`.
- The Brother accepts no PostScript and no PDF over IPP (see decision 3).
- IPP also yields, for free: `printer-location = "2F - Finance"`, a stable
  `printer-uuid` independent of DHCP, and live toner
  (`marker-levels = 30,30,80,20` for `BK,C,M,Y`).

**Confirmed by inspecting output:** a real A4-landscape PDF (`A2_Sheet 123.pdf`,
despite its name — MediaBox 841.92 × 595.32pt) re-rendered on the Brother with
tables, `Faruma` and `MVBoli` Thaana and `Wingdings2` symbols all intact. **The
PDL problem is solved: no rasteriser, no Ghostscript, no PDL negotiation.**

**But it printed portrait, and diagnosing that changed decision 2.** Two
independent causes:

1. The original capture driver (`enhanced Point and Print compatibility`) offers
   only **2 paper forms and no A4**, so the job could never carry A4 at all.
   Fixed by moving to `Microsoft XPS Document Writer v4` (110 forms).
2. The destination queue's default page setup is **portrait Letter**, and nothing
   was overriding it at release. Fixed by decision 2a.

After both fixes, a Word A4-landscape document captured as
`landscape, paper=9 (A4), formName=A4` and released with that setup applied,
against a target whose own default would have been `portrait, paper=1 (Letter)`.

Aside, unrelated to this project: the Brother's Windows queue defaults to
**Letter** while the device reports `media-ready = iso_a4_210x297mm`. Worth
correcting across the estate.

**Still needs a human at the device:** margin fidelity versus printing direct,
measured rather than eyeballed.

**Note:** a first send went out as `RAW` because of a variable-name collision in
the spike (`$datatype` vs the `$Datatype` parameter — PowerShell names are
case-insensitive, so the override silently self-assigned). That delivered raw XPS
to the device as pass-through and would have emitted junk. Fixed, and the tool
now refuses outright to send an XPS or EMF payload under `RAW`.

## BLOCKER — printer sharing is disabled by policy

`HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Printers\RegisterSpoolerRemoteRpcEndPoint = 2`

That is the GPO **"Allow Print Spooler to accept client connections" = Disabled**,
the mitigation Microsoft published for PrintNightmare (CVE-2021-34527). Being
under `\Policies\` means it is centrally managed. No File-and-Printer-Sharing
inbound firewall rules are enabled either.

Measured consequence: `Set-Printer -Shared $true` fails with
`ERROR_PRINTER_DRIVER_BLOCKED (0x80070790)` for **every** driver tried — Brother
v3, Print To PDF, and XPS Document Writer v4 alike. It is not a driver
limitation.

So decision 4's "clients connect to one shared queue over SMB" — FollowMeFree's
entire client story — is blocked by the security baseline. Three ways round it:

| Option | Engineering | Trade-off |
|---|---|---|
| **A. Exempt the print server** from the policy via its own OU | Least | Needs security sign-off; re-exposes the spooler RPC surface that the mitigation exists to close. Any commercial pull-print product needs the same exemption. |
| **B. Local capture, no sharing anywhere** — capture queue deployed locally per PC by Intune, small agent extracts the spool file and uploads over HTTPS; server re-injects into its own local queues | More | No SMB, no Point-and-Print driver distribution, no spooler RPC exposed on any host. Works for laptops off-network (jobs queue until reconnect). Costs an agent on every PC. |
| **C. Microsoft Universal Print** | Different | Entra-native, no on-prem print server, no SMB. Needs licensing, and does not do follow-me/pull printing natively. |

**RESOLVED — option B chosen.** A security exemption was judged unlikely to be
obtainable, so the design stops depending on printer sharing entirely.

```
Client PC (Intune Win32 app, install context System)
  "Print Anywhere"  ← local queue, paused, inbox driver, A4 default
  Capture Agent (LocalSystem service)
      • extracts spool bytes + DEVMODE, encrypts at rest
      • uploads over HTTPS, outbound only
      • re-asserts the pause on startup
            │
            ▼  HTTPS
  [Docker] API + PWA ←→ Postgres
            │
            ▼  release command
  Print server: agent re-injects into its OWN LOCAL queues (no sharing)
```

Consequences, all favourable except the last:

- **No driver package to sign or distribute.** `Microsoft XPS Document Writer v4`
  is inbox, so no `pnputil`, no EV certificate, no attestation signing — the
  three things that would have made a custom driver painful. `Add-PrinterDriver`
  stages it from the local driver store.
- **No Point-and-Print**, which is itself a post-PrintNightmare headache.
- **No spooler RPC exposed on any host**, client or server.
- **Laptops work off-network** — jobs queue locally until the agent reconnects.
- **Cost:** an agent on every PC rather than only on the server.

## Deployment

Intune Win32 app (`.intunewin`), install context **System**, 64-bit PowerShell host.

| | |
|---|---|
| Install | `%windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-CaptureQueue.ps1` |
| Uninstall | same, `Uninstall-CaptureQueue.ps1` |
| Detection | registry `HKLM\SOFTWARE\PrintToAny`, value `QueueVersion` equals `1` |

Pin the 64-bit host explicitly: Intune can invoke a 32-bit PowerShell, in which
the printer cmdlets misbehave on 64-bit Windows. The installer detects this and
refuses rather than half-configuring.

Verified on `WS-0142`: queue created paused on LPT1 with 110 forms and an A4
default, spool directory ACLed to SYSTEM + Administrators with inheritance
broken — a non-elevated session is denied even reading the ACL — and a Word
A4-landscape job captured as `landscape, paper=9 (A4)` with submitter `asmith`.

Two details the installer encodes deliberately:

- **Port is LPT1, not `nul:`.** Either would hold jobs while paused, but a dead
  parallel port *errors* on an accidental resume and keeps the job queued;
  `nul:` would silently destroy the document.
- **The agent must re-assert the pause on startup.** A user with Manage Printers
  rights can resume the queue, and an unpaused capture queue quietly discards
  work to LPT1.

## Printer state: use PrinterState, not PrinterStatus

Measured on Windows 11. This caused two separate bugs before it was understood.

| Queue | `PrinterStatus` | `PrinterState` | Reality |
|---|---|---|---|
| paused | 1 | `0x1` | Paused |
| offline | 1 | `0x80` | Offline |
| ready | 3 | `0x0` | Ready |

`Win32_Printer.PrinterStatus` reports `1` ("Other") for **both** paused and
offline, so it cannot distinguish them. `PrinterState` carries the
`PRINTER_STATUS_*` bitmask and can; `MSFT_Printer.PrinterStatus` in
`root/standardcimv2` reports the same numbers.

Both the agent's pause enforcement and the server's status column depend on this.
The trap is that `Pause()` on an already-paused queue returns `0`, so a wrong
check fails **silently** — the original agent would have re-paused and logged a
warning every five seconds on every machine in the estate. The other bug was an
offline printer being offered as a working target, because `WorkOffline` is
`False` even for a queue Windows itself calls Offline.

## Performance: the printer list must be cached

`Win32_Printer` enumeration is slow — measured at **6.4 seconds** on a server with
one unreachable printer, because WMI probes each device. Calling it per request
was catastrophic, and the PWA polls every ten seconds.

| Endpoint | Uncached | Cached |
|---|---|---|
| `/api/printers` | 6,366 ms | **15 ms** |
| `/api/scan/{code}` | 6,336 ms | **31 ms** |
| `/api/admin/printers` | 12,543 ms | **12 ms** |

`/api/admin/printers` was doing two enumerations per request. The list is now
refreshed on a background timer (`PrinterRefreshSeconds`, default 20) so no user
request ever waits on WMI, and enumeration taking over two seconds logs a warning
naming the likely cause.

## Verification performed

Measured against a host-based colour laser advertising neither PostScript nor PDF
— the hardest device in the test fleet.

- Capture holds a job with no paper produced; spool bytes read back via
  `OpenPrinter("<queue>, Job N")` + `ReadPrinter`.
- Payload is a valid XPS OPC package reported as datatype `RAW`.
- Re-injected as `XPS2GDI`, a real A4-landscape PDF rendered correctly — tables,
  two Thaana fonts and a symbol font all intact.
- Captured DEVMODE reproduces page setup on release (`landscape, paper=9 (A4)`)
  against a target whose own default is `portrait, paper=1 (Letter)`.
- Agent → server upload: multipart, metadata, job store, SQLite, queue drain.
- Agent key rejects missing and wrong tokens with 401, fixed-time compared.
- Data directory restricted to SYSTEM + Administrators; a non-elevated session is
  denied even reading the ACL.
- Release through the API arrives as `XPS2GDI` with page setup intact.
- Ownership check: a different account sees zero jobs and gets 404 on release,
  logged as a security event.
- Documents deleted on release; orphans swept at startup.
- QR flow driven in a real browser: sign-in, sticker sheet with rendered codes,
  scan page, offline warning, and release of two documents to a physical printer
  with landscape and portrait each preserved. No console errors on any page.
- Code normalisation, unknown codes (404) and non-admin access (403) all verified.

**Not verified:** Entra sign-in against a live tenant, the Graph identity path in
anger, margin fidelity measured rather than eyeballed, and any concurrency beyond
a single user.

## Development without a tenant

Setting `ASPNETCORE_ENVIRONMENT=Development` with no `AzureAd:ClientId` enables
`/dev/signin?user=<name>`, which issues the auth cookie for any identity named.
The web app shows a warning banner while it is active.

It is reachable **only** when the environment is Development *and* Entra is
unconfigured, and Production refuses to start without Entra at all — so it cannot
be switched on by accident.

To exercise release without wasting paper, target a paused queue: the job is held
and `tools\Spike-CaptureReinject.ps1 -Action List` shows the datatype and page
setup that actually arrived.

## Open

- **Printer IPs are not DHCP-reserved**, across many subnets and floors. Now a
  single-host problem, but still real. Preference: reservations, or DNS names
  instead of literal IPs. Failing that, key printers on MAC/serial in the
  database and re-resolve. Needs a decision.
- **Location model** — the PWA should offer the 2–3 printers near the user, not
  a flat list of fifty. Subnet, AD site or a QR sticker per device.
- **EMF re-render fidelity.** The spool stream carries the *capture* queue's
  DEVMODE, so page setup is negotiated against the wrong device. Margin and
  paper-size drift is the known weak spot — measure it in the spike.
- **HTTPS for the PWA.** Service workers and Web Push require it outside
  localhost. Internal CA or ACME via DNS.
- **RDP/AVD sessions**, if any: "the printer next to me" has no meaning there.
- **Page counting** for any future quota or cost recovery means parsing the
  spool stream — not free.

## Prior art

This is a product category: *follow-me printing*, *pull printing*, *find-me
printing*. PaperCut MF, Vasion/PrinterLogic, uniFLOW, Pharos, Equitrac.
[FollowMeFree](https://github.com/m1k3mac/FollowMeFree) (MIT) is the closest
open-source implementation and the source of decisions 1–3.
