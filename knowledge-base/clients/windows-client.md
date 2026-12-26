---
type: Component
title: Windows client (idnet-client-win)
description: Windows client built on the shared IdNet.Client.Core — Wintun TUN, IP Helper API full-tunnel routing (/1 split + server escape), LocalSystem service mode, and the same web UI as the Linux/macOS clients.
tags: [windows, client]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-26T00:30:00Z }
sources:
  - id: spec-575
    resource: https://github.com/idchrono/id-network/issues/575
    title: 'scripts/build.sh: fetch_wintun'"'"'s wget fallback has no timeouts — a stalled wintun.net download hangs the build until the 30-minute job timeout'
  - id: build-script
    resource: scripts/build.sh
    title: 'build.sh — cross-builds the release artifacts; fetch_wintun downloads wintun.zip from wintun.net (curl --connect-timeout 30 --max-time 120; the wget fallback bounded with --connect-timeout=30 --read-timeout=30 --tries=2, #575), verifies the two pins and caches the DLL'
  - id: issue-420
    resource: https://github.com/idchrono/id-network/issues/420
    title: 'Windows: an adapter absent at Disconnect keeps DNS on 127.0.0.1 forever — keep failed restores pending by GUID and retry them'
  - id: spec-407
    resource: https://github.com/idchrono/id-network/issues/407
    title: 'Windows: the network monitor busy-spins a CPU core on every client — rewrite on NotifyRouteChange2 callbacks with CancelMibChangeNotify2'
  - id: win-network-monitor
    resource: src/IdNet.Client.Windows/WinNetworkMonitor.cs
    title: 'the network-change watch: NotifyRouteChange2(AF_INET) callbacks (no thread), default-route changes only (WinNetConfig.IsDefaultRouteChange), CancelMibChangeNotify2 on Dispose'
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: the adapter-DNS override is installed for every non-exit session (DNS egress is fixed, there is no mode to opt into)'
  - id: spec-337
    resource: https://github.com/idchrono/id-network/issues/337
    title: 'Network settings reset — Diagnostics → Network settings runs the shared NetworkReset.Run drain (routes, adapter-DNS override, leak guard, leftover probe; the exit-node NAT is a no-op here); the card exists only where the client is elevated, and platform.networkReset / networkResetReason say why not'
  - id: spec-321
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — item 10: WinTun.Dispose joins the reader and takes both ring locks before WintunEndSession (IWintunSys seam, WinTunDisposeTests)'
  - id: spec-320
    resource: https://github.com/idchrono/id-network/issues/320
    title: "build.sh verifies the wintun download; update-server.sh prunes only what it staged"
  - id: spec-319
    resource: https://github.com/idchrono/id-network/issues/319
    title: 'Service host-state cleanup on this platform — the start drain keys on the --service SCM entry (IsServiceProcess), cleanup-routing/uninstall also drain the LocalSystem state dir once the service is confirmed stopped, CleanupRouting never lifts the guard, and install-service applies a protected install-dir DACL before any binary write (failure fails the install)'
  - id: spec-277
    resource: https://github.com/idchrono/id-network/issues/277
    title: "Full-project review 2026-11-20 A: credential files — Windows token ACL (WindowsSecretAcl after every write)"
  - id: spec-279
    resource: https://github.com/idchrono/id-network/issues/279
    title: 'Audit C-chores on this platform — the instance pipe now carries an explicit DACL (creator + NT AUTHORITY\SYSTEM only; the default descriptor was connectable by any same-session user), and build.ps1 verifies the wintun zip against a pinned SHA-256 before unpacking (stable %TEMP% cache; a repeat build skips the download, never the verify)'
  - id: issue-241
    resource: https://github.com/idchrono/id-network/issues/241
    title: 'Shutdown completes the route/DNS/leak-guard teardown before exit — the SCM stop waits up to ClientHost.TeardownGrace (20 s, under SCM ~30 s) for teardown completion; a wedge is logged and the stop proceeds'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: '#177 control-path healing on this platform (network-change monitor → debounce → re-dial → escape refresh)'
  - id: plan-manage-running-client
    resource: https://github.com/idchrono/id-network/issues/73
    title: 'Client UX 3/4: manage the running client from the terminal (token-file read-back precedence; status/connect/disconnect dispatch on every desktop binary)'
  - id: plan-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/71
    title: 'Client UX 1/4: eliminate silent-state traps (Capture save, import burn, hero profile, deep link, bare start, cleanup-routing, update badge)'
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: install-service
    resource: src/IdNet.Client.Windows/WinPlatform.cs
    title: LocalSystem service installer (install/update/remove path, service-args.json + web-token.txt ACL, binPath "<exe>" --service, SCM recovery)
  - id: service-runtime
    resource: src/IdNet.Client.Windows/ServiceRuntime.cs
    title: 'the exe''s Win32 SCM glue (--service: StartServiceCtrlDispatcher, status reporting, STOP/PRESHUTDOWN/SHUTDOWN, the self-update self-stop + teardown watchdog)'
  - id: service-args
    resource: src/IdNet.Client.Core/App/ServiceArgs.cs
    title: parses the installer-generated service-args.json (JSON array of strings)
  - id: win-platform
    resource: src/IdNet.Client.Windows/WinPlatform.cs
    title: the Windows platform layer (Wintun/routing/DNS glue, self-update install write retry + restart plan, ExitSelfGracefully)
---

# Windows client (`idnet-client-win`) — architecture

The `IdNet.Client.Linux` / `IdNet.Client.Mac` analogue for Windows: one self-contained binary (**`idnet-client-win.exe`**,
`src/IdNet.Client.Windows`) that reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `ClientConfig`)
**and** the whole client application — profiles, tunnel engine, CLI, web UI — from
[`src/IdNet.Client.Core`](desktop-client.md). What this project contains is the Win32 platform layer and a
`Program.cs`: ~150 lines. That is the point of the split — the Linux, macOS and Windows clients cannot drift in anything
but the operating system.

## Where the code lives

| concern | lives in | notes |
|---|---|---|
| protocol, crypto, `MeshNode`, `DnsServer`, `ClientConfig` | `IdNet.Core` | identical on every client |
| Wintun adapter (P/Invoke), IP Helper routing rows | `IdNet.Core` (`Tun/WinTun.cs`, `Net/WinNetConfig.cs`) | pure Win32 glue, unit-tested off-Windows through the route-list builders and refusal paths |
| system-DNS redirection (adapter override + `:53` bind chain) | `IdNet.Core` (`Net/WinDnsOverride.cs`, `Net/WinResolverBind.cs`) | same discipline: live flows behind injectable seams (enumeration, registry read, external-tool exec, bind probe), pure parts tested anywhere ([concept](../features/system-dns/win-dns-override.md)) |
| profiles, `Engine` state machine, stats, CLI, web UI + SPA | `IdNet.Client.Core` | shared byte-for-byte with `idnet-client-linux` / `-mac` |
| the OS seam (`IClientPlatform`) | `IdNet.Client.Core/Platform` | what `Engine` calls instead of the kernel |
| single-instance channel (named pipe) | `IdNet.Client.Core` (`WinInstanceChannel`, behind `IInstanceChannel`) | Unix keeps its UDS implementation in the same file family |
| client state dir resolution | `IdNet.Client.Core` (`ConfigPaths`) | `%LOCALAPPDATA%\idnet` on Windows, XDG-aware `~/.config/idnet` elsewhere — one helper for all stores + the instance channel |
| `WinPlatform` + `Program.cs` (usage text, binary name, `--service` routing) | `src/IdNet.Client.Windows` | the entire Windows-specific surface; `ServiceRuntime.cs` adds the SCM dispatcher glue, `WinNetworkMonitor.cs` the network-change watch |

`ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-win", Usage, new WinPlatform()))` **is** the program:
one-shot commands (`cleanup-routing`, `peers`, `rules …`), single instance, service mode, web UI and shutdown all
come from the shared host. `--service` is the installer's machine-facing flag (binPath = `"<exe>" --service`) — it routes
into the SCM dispatcher and is deliberately absent from the user-facing usage text.

## The platform layer (`WinPlatform`)

| member | Windows |
|---|---|
| `CreateTun()` | elevation check first (actionable message — AV/EDR driver-blocks surface as the same access-denied), then a **Wintun** adapter named "idnet" via `wintun.dll` (see below); an existing adapter is reused, so a crash leaves nothing to clean up beyond its routes |
| `ConfigureInterface` | IP Helper: tunnel MTU on the interface row + flush/add our unicast address (`WinNetConfig.ConfigureInterface`) — adding it auto-creates the on-link route for the overlay subnet |
| `SetupFullTunnel` / `TeardownFullTunnel` | the `/1` default split + a per-server escape out the physical gateway (+ LAN-bypass rows from `routing.json`) (see below) — runs on every full-tunnel connect (every consumer session is one); teardown matches routes by destination and never throws |
| `RefreshControlEscape` / `WatchNetworkChanges` | #177 healing pair: re-carve the escape /32 onto the CURRENT physical egress before every control re-dial (decision pure over a `ForwardTable4` snapshot; converges to NO-OP when already current — the second terminator of a notification loop, after the watch's own filter); `WinNetworkMonitor`: `NotifyRouteChange2(AF_INET)` callbacks — IP Helper runs them on its own threads, no thread of ours; `CancelMibChangeNotify2` stops them on `Dispose` — reporting **default-route changes only** (`WinNetConfig.IsDefaultRouteChange`: a `/0` row, or a callback without row data; idnet's own `/1` halves, `/32` escape and `/32` host routes never signal, so they cannot drop a healthy control link) → raw events, the HOST debounces + force-reconnects (see [full tunnel](../features/exit-routing/full-tunnel.md)); #407. Since #420 the same callback ALSO queues `WinDnsOverride.RetryPendingRestores` (single-flight via `Interlocked` — a change burst coalesces into one pass, a change arriving during the run into one more pass after it) so a re-plugged adapter's default-route change through this same monitor lands its kept-pending DNS restore |
| `ExitNodeUnsupported` | **refused**: exit-node NAT is `iptables` MASQUERADE, which Windows has no equivalent of (`SetupExitNodeNat` throws `PlatformNotSupportedException`) |
| `SetupDnsRedirect` / `TeardownDnsRedirect` | the adapter-DNS override: EVERY UP DNS-carrying adapter's server list pointed at the address the bind-fallback chain picked, per-adapter snapshot in `%LOCALAPPDATA%\idnet\dns-override.json` (see [Client DNS](#client-dns-fixed-egress) and [win-dns-override](../features/system-dns/win-dns-override.md)) |
| `CleanupRouting()` | best-effort flush of the `/1` halves a killed process left behind (crash recovery; run elevated) + the invoking user's state dir: adapter-DNS snapshot (incl. its loopback marker alias — the drain is `WinDnsOverride.Remove`, which since #420 keeps a FAILED restore's record pending in `dns-override.json`, keyed by interface GUID, for the next connect / disconnect / service start / cleanup-routing / network-change retry instead of deleting the file) and the local-exit / DoH-provider / mesh-direct route mirrors — and, elevated and with the service confirmed stopped, the LocalSystem service's state dir too (where a crashed service run left those files, #319; a RUNNING service's dir is never touched — the note names the remedy for once it is down). It NEVER lifts the leak guard: the guard lift is `CleanupLeakGuardDebris()` — the manual `cleanup-routing` command's second call (skipped by its `--keep-leak-guard` flag), which also restores the profile policy from the service's snapshot under the same stopped rule |
| `IsServiceProcess` | true when this process came through the SCM dispatcher (`--service` → `ServiceRuntime.IsServiceMode`) — the start-time routing drain keys on this rather than on `--config`, which #277 scrubs after the first boot; a plain elevated desktop run is never the service and never drains (#319) |

Refusals are **by name**, not silent no-ops: the reason string reaches `/api/state` as
`platform.exitNodeReason`, so the shared SPA can explain itself instead of silently doing nothing. `WinPlatform.SetupFullTunnel`
likewise refuses (before any kernel call) when the resolved server IP is missing — Windows has no SO_MARK/fwmark exemption,
so without it there is no loop-avoidance escape route and a full tunnel would cut off its own server. The reset capability
answers the same way (#337): Diagnostics → Network settings renders only where the client is elevated (the service or an
elevated run) and runs the shared `NetworkReset.Run` — the `cleanup-routing` sequence, which on Windows drains the routes,
the adapter-DNS override and the leak guard (the exit-node NAT step is a no-op: this platform refuses the exit role) —
while an unprivileged client answers `platform.networkReset` false with `network settings reset needs administrator
rights — run the client as its service or elevated`, so no teardown Windows would refuse is ever offered.

## The TUN device (`WinTun`)

Windows has no `/dev/net/tun`; the TUN equivalent is **Wintun** — WireGuard's pre-signed layer-3 driver, deployed as
`wintun.dll` next to the executable (the default `DllImport` search path covers that). No kernel development: on first
adapter creation the DLL installs its own `.sys` through the API. The lifecycle mirrors wireguard-go exactly:

1. `WintunOpenAdapter("idnet")`, falling back to `WintunCreateAdapter(name, "TUN", fixed-GUID)` — reuse-first, so a crash
   never strands an adapter and re-runs are idempotent.
2. `WintunStartSession(adapter, capacity)` → the **session ring buffer** is the data path: read with
   `ReceivePacket` (wait on its event), write with `AllocateSendPacket`/`SendPacket`; a full ring drops silently
   (`ERROR_BUFFER_OVERFLOW`) rather than blocking the mesh.
3. Dispose ends the session and closes the adapter — nothing else to tear down. It is ordered so no Wintun call can
   touch a freed ring (spec [#321](https://github.com/idchrono/id-network/issues/321) item 10 — a freed ring is a native
   access violation that kills the process, not an exception): `Dispose` cancels the reader, signals the read event, joins
   the reader loop (bounded, and skipped when `Dispose` runs on the reader's own thread from inside the packet callback),
   then takes BOTH ring locks — the write lock held across allocate → copy → send, the read lock held across receive →
   copy → release — before `WintunEndSession`. Each side re-checks the live flag under its lock, so once `Dispose` has
   returned no Wintun call is running and none can start; a later `Write` throws `ObjectDisposedException`. The session
   calls go through an `IWintunSys` seam (production = the P/Invokes one-to-one), which `WinTunDisposeTests` drives with a
   fake on any OS.

**Interface identity is read off the open handle, not looked up by name**: `WintunGetAdapterLUID` gives the LUID that all
routing rows install on. This matters because .NET 10 changed `NetworkInterface.Id` from an int to a string — there is no
managed path from adapter name → numeric ifindex/LUID anymore, so any design that resolved "idnet" through managed
networking would be dead on arrival (wireguard-go's open-handle approach sidesteps it entirely).

## Routing (`WinNetConfig`)

IP Helper API P/Invoke — atomic row operations, no console parsing. The full-tunnel shape is the **macOS pattern**, not
wireguard-go's lower-metric 0.0.0.0/0: all of IPv4 as a `/1` split on the Wintun LUID (`CreateIpForwardEntry2` for
`0.0.0.0/1` + `128.0.0.0/1`, next hop "no gateway" — the driver takes whole packets), which wins by prefix length alone, so
**no interface-metric manipulation is needed at all**. Installed in this order:

1. **LAN-bypass rows first** (from machine-local `routing.json`): each CIDR stays on the physical egress out its gateway.
2. **The per-server escape**: a `/32` host route for the resolved server IP out the physical default gateway — idnet's own
   control/data traffic must stay on the wire, because Windows has no SO_MARK/fwmark to exempt it (same reason macOS needs
   this). A half-installed state can never capture its own traffic: the escape exists before either /1 lands — the invariant #177 brought macOS in line with. At runtime a handover is healed the same way as on macOS: `NotifyRouteChange2` (a default-route change only — a handover always adds, removes or re-metrics a `0.0.0.0/0`, and idnet never writes one on Windows, so its own route writes, this re-carve included, do not re-trigger the watch; #407) → debounced `Engine.ForceReconnect` → `WinNetConfig.RefreshControlEscape(serverIp)` re-carves the /32 onto the real 0.0.0.0/0's LUID+gateway (the /1 split never moves it; the `GetBestRoute4` answer under a stale escape would be the tunnel itself).
3. **The `/1` flip** last.

Teardown is a **stateless matcher**, not an undo log (`IsOurRoute`): both `/1` halves are always ours (nothing else in the
world installs that pair), and escape/bypass rows match by exact destination+prefix — so it works even after a crash, with
no saved state. `cleanup-routing` is just this flush with no inputs.

The marshalled structs (`MIB_IPFORWARD_ROW2`, `MIB_UNICASTIPADDRESS_ROW`, `MIB_IPINTERFACE_ROW`, …) are laid out field-for-field
against the Windows SDK headers and wireguard-windows' Go types; verified x64/arm64 sizes: SockaddrInet=28, IpAddressPrefix=30,
unicast row=80 (LUID@32), forward row 2=104, interface row=**168**. Two traps that cost real time — see [Known pitfalls](#known-pitfalls).

## Client DNS (fixed egress)

Same shared Engine resolver as Linux/macOS on `127.0.0.1:15353`: it answers `*.idnet` from live mesh peers; what happens to foreign names is **FIXED** ([#352](https://github.com/idchrono/id-network/issues/352)) — every non-exit session forwards them out this machine's own connection through **this device's detected DNS servers** (the `system` chain alias alone, expanded at connect into plain :53 forwarders with ordered failover — [client DNS egress](../features/system-dns/client-dns-modes.md)); there is no mode to pick and nothing stored (`routing.json` carries no DNS keys since #352). System-DNS redirection exists on
Windows as an **adapter-DNS override**, not a packet filter
([win-dns-override](../features/system-dns/win-dns-override.md)): every forwarding session — since #352, every non-exit session — gets EVERY UP adapter
that carries a DNS server list pointed at the resolver, written
via powershell's `Set-DnsClientServerAddress` (the v1 undocumented iphlpapi export is gone — it does not exist on Windows 11
24H2+) with exact per-adapter snapshot/restore through `dns-override.json`. Adapter DNS entries carry no port, so the
redirecting resolver binds loopback `:53` — through a fallback chain (`WinResolverBind`: plain `127.0.0.1:53` → `SO_REUSEADDR`
coexistence → a `127.0.0.54..58` marker alias added via netsh, never the dnscache stub's `127.0.0.53`), and the adapters point
at whatever address the chain actually holds. Kernel-mode redirection (WFP callout) stays deliberately out of scope; a
failed install degrades the session to the engine-internal `system` shape (log line). When ≥1 exit rule is active but observation could not come
up, the log says so plainly (`routing rules inert: …`) and `/api/state` + the Routing page carry the reason.

## Configuration storage & single instance

All per-machine state lives under **`%LOCALAPPDATA%\idnet\`** (`profiles.json`, `routing.json`,
`stats.json`) — resolved by the shared `ConfigPaths` helper (XDG-aware `~/.config/idnet` on Unix). A profile is credential
material, same as everywhere else. Note: a **LocalSystem service resolves `%LOCALAPPDATA%` to**
`C:\Windows\System32\config\systemprofile\AppData\Local\idnet` — that's where the service instance keeps its state (the
install script documents it; `-PurgeData` removes it).

Single instance is behind one seam, `IInstanceChannel`: Unix binds a UDS (`~/.config/idnet/ctl.sock`, unchanged), Windows
listens on the named pipe **`\\.\pipe\idnet-ctl`** plus a `CreateMutexW` liveness marker — the pipe alone can't distinguish
"running" from "crashed mid-start", so the mutex is what makes double-start detection reliable. Since
[#279](https://github.com/idchrono/id-network/issues/279) the pipe is created with an **explicit DACL** — creating user +
`NT AUTHORITY\SYSTEM`, read/write + synchronize, nothing else (`NamedPipeServerStreamAcl.Create`, the cross-TFM door to
`PipeSecurity` on the plain `net10.0` surface): the default descriptor let a *different-user* process in the same session
connect and push `idnet://` URLs into the running client, and an explicit ACL replaces it wholesale, so such a connect
now fails with `ERROR_ACCESS_DENIED` (the Unix channel's 0700/0600 socket files are the model). A second instance with an
`idnet://join?url=…` URL hands it to the running one and exits 0; without a URL it fails with a clear "already running".
A deep link that finds **no** running instance never starts one — it exits 2 with "no running client instance — start it
first", before any TUN/pipe/web-port work (shared `ClientHost`, plan #71; an explicit `--config` run is service mode, not a
deep link).

## Service mode (LocalSystem)

```
idnet-client-win --config C:\idnet\office.json [--web off]
idnet-client-win --config 'https://admin.example.com/join/AbC…'       # one-time join link, burned on fetch
```

`--config` (a bare positional works too) is the whole setup — same as Linux/macOS, bootstrap-only included
([#205](https://github.com/idchrono/id-network/issues/205)): imported into an empty profile store on first boot; later
starts skip the re-import and reconnect via the store's desired-state restore. `idnet-client-win.exe install-service
[--join URL|FILE]` (or the one command from [`INSTALL.md`](../../INSTALL.md)) installs it: a **LocalSystem** service
(`sc.exe create`, auto-start; LocalSystem is elevated, which Wintun + routing require), binary copied to
`C:\Program Files\idnet\` — and before anything is copied in, the install dir gets a **protected DACL** (#319):
SYSTEM and Administrators FullAccess, Users ReadAndExecute, inheritable, inherited ACEs stripped
(`WindowsSecretAcl.InstallDirSddl`) — a `--prefix` on a shared folder used to inherit user-writable ACEs onto a
LocalSystem binary (an escalation path), so the grant re-fires before every image replacement and a **failed grant
fails the install** with the manual `icacls`. The published exe is one file with `wintun.dll` embedded and self-extracted, and the
installer also copies a `wintun.dll` it finds (a local `build.ps1` output ships one beside the exe; a single-file run
has the extracted copy) into the install dir, so the driver loader always finds it next to the exe — the probe checks
the app directory **and** the single-file extraction directories. The service's arguments are written into an
ACL-restricted `service-args.json` beside the exe, so a join URL never touches the SCM ImagePath. A re-run updates the exe and restarts the service without rewriting `service-args.json`;
`uninstall-service [--purge-data]` removes it — after the stop it first runs the best-effort drain over the client
STATE DIRS (#247 under #319): the invoking user's own dir always, and the LocalSystem service's dir only once the SCM
confirmed STOPPED (the crashed guarded session ran as the service, so its DNS snapshot, route files and guard restore
snapshot live there); a service that never reports STOPPED leaves that dir alone and one result line names
`cleanup-routing` as the remedy for once it is down. Per drained dir the drain restores the adapter-DNS snapshot and
the route mirrors and restores the profile firewall policy from that dir's `leak-guard.json`, clearing routing/DNS
state including a crashed guarded run's persistent leak-guard block, before the binary goes. See [install and update](../features/client-updates/install-service.md).
The exe
itself is the service process: binPath is just `"<exe>" --service`, and `--service` enters the Win32 SCM dispatcher
(`ServiceRuntime` — `StartServiceCtrlDispatcher`, an own-process service), which reports START_PENDING → RUNNING and runs
the shared client host as the payload. SCM STOP/PRESHUTDOWN/SHUTDOWN cancel the host's stop token, so a service stop runs
the exact existing graceful teardown (engine shutdown, stats flush, routes) — since [#241](https://github.com/idchrono/id-network/issues/241)
synchronously: the stop blocks up to `ClientHost.TeardownGrace` (20 s, kept under the SCM ~30 s kill window) for the teardown to
COMPLETE before the process exits, and a teardown wedged past the grace is `Error`-logged with the stop proceeding anyway (see
[Graceful shutdown](desktop-client.md#graceful-shutdown-spec-241)). `Start-Service` therefore genuinely works and
auto-start survives the boot. (A powershell wrapper as binPath would never call the SCM status API, so the service would
sit in START_PENDING until SCM error **1053** / the 30 s timeout (7009) — which is why the exe itself is the service.)

The client's own arguments never travel in binPath: the installer writes them (the same values the CLI consumes —
`--config`, `--web`, `--web-host`, …) into a generated **`service-args.json`** beside the exe — a JSON **array of
strings** (`ConvertTo-Json -Compress`), so join-link URLs with `&`/`%` and secrets never touch SCM quoting or `sc qc`
output — and `ServiceArgs.Load` (IdNet.Client.Core) parses it at start-up (a missing/invalid file fails before the
service ever reports RUNNING). Re-running the installer regenerates it. An empty **`web-token.txt`** is pre-created beside
the exe: when the service auto-generates its web UI token and the web UI actually came up, the client persists
`<url>\n<token>` there, so the operator can retrieve it without a service console (the file is deleted when the web UI is
off, the token was user-supplied, or the web start failed — no stale token is left behind). Since plan
[#73](https://github.com/idchrono/id-network/issues/73) the file is also **read back** at start — token precedence
`--web-token` > env `IDNET_WEB_TOKEN` > file > generate — so a restart reuses the stored token instead of minting a new
one; a one-shot command's own fallback still reads `<config dir>/web-token`, not this installer file, so on Windows pass
`--web-token`/env explicitly. Both files get their inherited
ACLs stripped after every write by `WindowsSecretAcl.Apply` (IdNet.Client.Core, #277 — restored after the C# port
dropped the old installer's `icacls` step): protected DACL, full access only to SYSTEM (`S-1-5-18`) and Administrators
(`S-1-5-32-544`), applied via `SetFileSecurityW` on an SDDL descriptor; best-effort — on failure the write is logged as a
Warn and the file keeps the Program Files ACL (a token is never lost over an ACL).

Re-running updates the service in place **while it is running**: the old service is stopped and deleted BEFORE any file is
copied (a running service holds the exe image locked), and the installer polls until the SCM has actually dropped the deleted
name (~10 s cap instead of a fixed sleep) before recreating it — both calls are no-ops on a fresh machine. After
`New-Service` the installer configures SCM recovery (`sc.exe failure … reset= 86400 actions= restart/5000 ×3` plus
`sc.exe failureflag … 1`, both best-effort — a warning, not an install failure), which is now **meaningful**: the exe registers with the SCM itself, so a
crash is a real counted failure and the client auto-restarts ~5 s later (first three failures, counter reset after a clean
day) instead of lying down until a reboot or manual start. Payload failures count too — a bad `service-args.json` or engine
crash reports STOPPED with a nonzero exit code — and so does the self-update's planned restart: the service re-runs the
installer's exact recovery lines itself (`sc.exe failure …` and `sc.exe failureflag … 1`; idempotent, best-effort) and then stops ITSELF with a distinctive
(`ERROR_SERVICE_SPECIFIC_ERROR`, specific 1) STOPPED report, so the recovery actions are intended to bring the already-replaced binary back
~5 s later — no `sc stop`/`sc start` helper child (plan windows-service-self-update-restart; see
[client self-update](../features/client-updates/client-self-update.md)). This planned self-stop is a **non-crash stop-with-error**, so automatic recovery also requires
`sc.exe failureflag <service> 1` (`FAILURE_ACTIONS_ON_NONCRASH_FAILURES`) — the reason both the installer and the self-ensure set it; live verification on 2026-10-18 (before the flag was added) found it false, the service stopped correctly with event 7024, and SCM did not restart it until a manual `sc start`
([restart follow-up](../features/client-updates/windows-service-self-update-restart-followup.md)). `-Remove` stops and deletes the service (`-PurgeData` also removes
LocalSystem's state dir) and keeps `C:\Program Files\idnet` (exe, `service-args.json`, `web-token.txt`, `wintun.dll`) —
delete the folder manually if unwanted. Its console output goes nowhere by default (no journal) — the web UI token is in
`web-token.txt`, or pass `--web-token` to pin one. Service and interactive instances remain mutually exclusive through the
existing single-instance channel: one instance per machine (a service running while a desktop instance starts — or the
reverse — gets the clear "already running" refusal).

The **`idnet://` URL scheme IS wired on Windows** (unlike macOS): `scripts/url-scheme-windows.ps1` writes
`HKCU:\Software\Classes\idnet` per user (`(URL Protocol)` + a `command` default of `"exe" "%1"` — no admin needed), so the
join page's "Open in idnet app" button works; `-Remove` unregisters.

## Build & deploy

- **Cross-builds from any host**: the project targets plain `net10.0` (no OS-specific managed APIs) and is published with
  `-r win-x64 --self-contained -p:PublishSingleFile=true` — no `EnableWindowsTargeting`, so `IdNet.slnx` builds on Linux CI
  unchanged. `scripts/build.sh` does this by default from any host (`--no-windows` opts out) and produces exactly ONE file,
  `artifacts/idnet-client-win.exe`: with `-p:IncludeNativeLibrariesForSelfExtract=true`, wintun.dll (and the ASP.NET Core
  in-process handler's native lib) are embedded in the PE and self-extracted at startup into a temp dir on the DLL search
  path, so `DllImport("wintun.dll")` resolves with no side-by-side files. Version stamped inside via InformationalVersion,
  same convention as build.ps1.
- **Windows hosts / arm64**: `scripts/build.ps1` publishes an exe+dll pair (self-contained by default; `-FrameworkDependent`
  for portable output) and supports `-Runtime win-arm64`; it downloads the right wintun.dll arch next to the published exe
  after publish. The csproj Content include fires only for RID `win-x64` with a staged file present, so build.sh's amd64 dll
  can never leak into an arm64 or framework-dependent (RID-less) publish — those keep the exe+dll pair as before.
- **wintun.dll comes from wintun.net**: the WireGuard/wintun GitHub repo carries tags but *no release assets* — official
  builds live at `https://www.wintun.net/builds/wintun-0.14.1.zip` (`bin/<arch>/wintun.dll`). build.sh stages it into
  `src/IdNet.Client.Windows/` before publish (cached, gitignored); build.ps1 places it next to the exe after publish. Only
  the DLL is needed; the driver `.sys` installs itself through the API on first adapter creation. Since
  [#279](https://github.com/idchrono/id-network/issues/279) build.ps1 verifies the zip against a **pinned SHA-256** before
  unpacking (a mismatch aborts naming both hashes — the pin bumps together with the version; the same artifact is pinned
  upstream by Tailscale and Firezone) and keeps the verified zip in a stable `%TEMP%` cache — a repeat build skips the
  download, never the verify. Since [#320](https://github.com/idchrono/id-network/issues/320) build.sh verifies too, with
  two pins: `WINTUN_ZIP_SHA256` (the same value as build.ps1's) is checked **before unzip**, and `WINTUN_DLL_SHA256` (the
  extracted `bin/amd64/wintun.dll`) after the copy — a mismatch aborts naming both hashes and leaves no cached DLL. The
  cache is reused only while it matches the DLL pin; a stale or unverified copy is deleted and re-fetched (a `note:` on
  stderr). Hashing uses `sha256sum`, else `shasum -a 256`; with neither on PATH the fetch **fails closed**. `scripts/build.sh`
  bounds the `curl` download's whole transfer with `--max-time 120` after the 30 s `--connect-timeout`, and since
  [#575](https://github.com/idchrono/id-network/issues/575) the `wget` fallback too —
  `--connect-timeout=30 --read-timeout=30 --tries=2` (the read timeout kills an open-then-stalled connection, the
  2026-12-25 incident mode that held `release-build` to its full 30-minute job timeout) — so a stalled
  `wintun.net` connection fails the fetch (and the release build) instead of hanging it. Bump both pins
  (build.sh and build.ps1) with any wintun version change.

## Known pitfalls

- **C# 14 struct rules break marshalled structs silently** (`WinNetConfig`, hit during implementation): CS8983 — a struct
  with field initializers must declare an explicit constructor; CS8958 — its parameterless one must be public. The fix is a
  `public SockaddrInet() { }`-style ctor plus dropping redundant scalar pad initializers (CLR natural alignment already pads).
- **`NL_INTERFACE_OFFLOAD_ROD` is not an enum**: it's a bitfield struct of eight `BOOLEAN : 1` members — one byte, align 1.
  Modelling it as a C-style enum (4 bytes) shifts every later field in `MIB_IPINTERFACE_ROW` and corrupts the row at runtime;
  wireguard-windows' Go type (`uint8`) is the reference for what it really is.
- **.NET 10 changed `NetworkInterface.Id` to a string** — any name→ifindex/LUID lookup through managed networking stopped
  working in that upgrade; read identity off the open Wintun handle instead (see [The TUN device](#the-tun-device-wintun)).
- **`TokenElevation` is TOKEN_INFORMATION_CLASS 20, not 12** (`WinPlatform.IsElevated`, hit in production): the enum starts
  at 1 (`TokenUser=1`), so class 12 is **TokenSessionId** — the elevation check spent its whole life testing "session id ≠ 0":
  every interactive process (session ≥ 1) passed and the LocalSystem service (session 0) read as "not elevated" and refused
  to create the TUN. Surfaced only when service mode started working for real. `WinPlatformTests.Is_Elevated_Agrees_With_The_Token_Predicate_Authority`
  pins the predicate against the authoritative `WindowsPrincipal`/`IsSystem` check (and `IsElevated` short-circuits `IsSystem` —
  service tokens are elevated by definition). Generalizable: an elevation predicate written at a desktop console can be
  silently wrong for services — verify it against a second authority (and mind the neighbours: TokenElevationType=18,
  TokenLinkedToken=19).
- **`sc failure` alone does not recover the self-update's planned self-stop** (observed live 2026-10-18): the service reports STOPPED with
  `(ERROR_SERVICE_SPECIFIC_ERROR 1066, specific 1)`, which SCM surfaces as event 7024, but `FAILURE_ACTIONS_ON_NONCRASH_FAILURES` was false
  (`sc qfailureflag idnet-client-win`), so the configured `restart/5000` actions did not run. The installer and the update path's recovery
  self-ensure therefore also set `sc.exe failureflag <service> 1` (`WinPlatform.RecoveryFailureFlagArguments`); without it the self-stop
  leaves the service down despite having valid failure actions. See [Windows service self-update restart follow-up](../features/client-updates/windows-service-self-update-restart-followup.md).
- **Never `Environment.Exit`/`GenerateConsoleCtrlEvent` inside a service process** (plan windows-service-self-update-restart,
  hit in production 2026-10-18): a session-0 service has no console — `GenerateConsoleCtrlEvent` fails, and the old
  `Environment.Exit(0)` fallback hung the process inside the CLR finalizer pass (live handles deadlock finalization in
  session 0), leaving an SCM-unresponsive zombie ("stop failed") with the service down and nothing restarting it. The only
  immediate exits from a service are `Environment.FailFast` (skips finalizers entirely — the teardown watchdog's fallback)
  and `Process.GetCurrentProcess().Kill()` (TerminateProcess — the console-less interactive fallback). The service's own
  update-restart path sidesteps the question: it cancels its stop token and the graceful teardown + SCM recovery do
  everything (no child processes, no console semantics).

- **A `NotifyRouteChange2` handle is not a waitable object** (`WinNetworkMonitor`, #407, measured on a Windows 11 host 2026-12-22):
  the handle only identifies the registration for `CancelMibChangeNotify2`. The #177 monitor parked a thread on it with
  `WaitForSingleObject(handle, 500)`, which failed at once (`ERROR_INVALID_HANDLE`) — ≈2.4 M loop turns a second, one core
  at 100% for the whole process lifetime, the service included. Its cancel import `NotifyRouteChangeCancel` was not an
  iphlpapi export either, and the callback forwarded every IPv4 route change, idnet's own host routes included (each one
  dropped a healthy control link 1.5 s later). The monitor now rides the documented contract: IP Helper calls the callback on
  its own threads, `CancelMibChangeNotify2` stops it — and WAITS for running callbacks, so `Dispose` is never called from
  inside one. Pinned by `WinNetworkMonitorTests` (Windows-only: an armed monitor idles under 250 ms CPU per 1 s window;
  `Dispose` is idempotent; the default-route filter runs on any OS) and by the class's row in
  `WinNetConfigTests.Every_System_PInvoke_Resolves_To_A_Real_Export`. The Wi-Fi-switch handover stays the on-host manual check.

## MVP limits

- **Needs elevation** (creating/opening a Wintun adapter, editing routes): run from an administrator terminal or as the
  LocalSystem service. A non-elevated start fails fast with that message before any kernel call; AV/EDR driver-blocks look
  identical to access-denied and are called out in the same message.
- Member-only: joins and full-tunnels its own traffic; it does not act as a mesh exit gateway —
  `--exit-node` is refused with that reason and `state.exitNode` stays `false`.
- The adapter-DNS override ([Client DNS](#client-dns-fixed-egress)) keeps narrow platform gaps — the old "one adapter only /
  static DNS only" limitations are fixed (multi-adapter override, bind-fallback chain): an adapter appearing MID-SESSION (Wi-Fi off→on, dongles) keeps its own DNS until the next connect/re-setup; a user
  manually squatting `127.0.0.54..58` loses the marker-alias fallback (logged at selection); netsh's loopback interface name
  is localized, so on a non-English Windows whose alias adds fail the chain throws loudly instead of aliasing; each adapter
  write spawns powershell (~0.5-1 s, one-shot setup/teardown paths only).
- arm64: Wintun ships it and build.ps1 supports `-Runtime win-arm64`, but x64 is the tested target; the one-file artifact
  from build.sh is win-x64 only (mirrors mac's osx-arm64-only default).
