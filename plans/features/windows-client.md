---
type: feature
status: draft
created: 2026-09-24
---

# Windows Client (IdNet.WinClient)

## Summary

A headless Windows client `idnet-win.exe` (project `src/IdNet.WinClient`) with the same base logic as the Linux desktop client: profiles, one-time config/join-link import, connect/disconnect lifecycle, embedded token-guarded web UI, single-instance control channel, `idnet://` deep link, stats, exit-node mode and runtime exit-node selection (consumes gateways advertised by other nodes), full-tunnel and split modes. Built on the shared `IdNet.Client.Core` library; the Windows-specific layer replaces `LinuxTun` with a **Wintun** virtual adapter (pre-signed driver from the WireGuard project — no kernel driver development) and `NetConfig`'s nftables/ip-rule routing with `netsh`/WFP-user-mode equivalents. No native GUI, no tray icon, no extended mode (per-app/per-domain routing).

## Context

- **Unblocked (2026-09-26, plan `macos-client`)**: `src/IdNet.Client.Core` and its OS seam now exist — `IClientPlatform` (`CreateTun`, `ConfigureInterface`, `SetupFullTunnel`/`TeardownFullTunnel`, `InstallDnsRedirect`/`RemoveDnsRedirect`, `SetupExitNodeNat`, `CreateExtendedMode`, `CleanupRouting`, plus `ExitNodeUnsupported`/`ExtendedModeUnsupported` reason strings) and `IExtendedModeRuntime`. A Windows client is a `WinPlatform : IClientPlatform` plus a `Program.cs` calling `ClientHost.RunAsync`, exactly like `src/IdNet.Mac`. Project renames are cosmetic and not a prerequisite — the layout has settled on `IdNet.Client.Core` + `IdNet.Client.Linux`/`IdNet.Mac`. The one seam still missing is the single-instance channel: `InstanceSocket` is a Unix domain socket (fine on Linux/macOS, needs a named-pipe implementation behind an interface for Windows).
- `IdNet.Core` holds the protocol (`MeshNode`, `ClientConfig`, `DnsServer`, crypto) and is reused verbatim; it already contains `MacTun`/`MacNetConfig` as a precedent for per-OS glue.
- `src/IdNet.Mac` (`idnet-mac`, shipped 2026-09-26) is the worked example of that pattern — ~120 lines of platform layer — so the Windows layer should stay just as thin and confined to `src/IdNet.WinClient`. Note how it refuses exit-node and extended mode **by name** (a reason string surfaced in `/api/state` and the SPA) rather than stubbing them; do the same for whatever Windows cannot do.
- Wintun: user-mode API (`wintun.dll` P/Invoke — official .NET bindings exist via the `Wintun` NuGet or direct P/Invoke), the driver itself is Microsoft-signed and shipped with the app; creates a real L3 adapter visible to the Windows IP stack, packets exchanged through a shared ring buffer session (`WintunStartSession`/`WintunSendPacket`/`WintunReceivePacket`) — a near-mechanical replacement for `LinuxTun`'s read/write loop.

## Scope

**Included:**
- New project `src/IdNet.WinClient` (TFM `net*-windows`, `AssemblyName: idnet-win`, `OutputType: Exe`), references `IdNet.Client.Core` + `IdNet.Core`; added to `IdNet.slnx` (solution builds on Windows; Linux CI skips it or guards by TFM)
- `WinTun.cs` — Wintun adapter implementing the `IdNet.Client.Core` TUN seam: create/open adapter ("idnet"), session ring, `ReadAsync`/`WriteAsync` packet pump compatible with `MeshNode`, `Name`/index for interface configuration, dispose closes session+adapter
- `WinNetConfig.cs` — the Windows `INetConfig`: set overlay IP + MTU on the adapter (`netsh interface ipv4 set address` or `CreateUnicastIpAddressEntry` P/Invoke), split-mode route for `100.64.0.0/16`, full-tunnel default-route flip (add 0.0.0.0/0 via adapter with lower metric, keep physical gateway reachable for the server endpoints — the Windows analogue of the Linux table-200/fwmark escape: explicit host routes to the control/data endpoints via the real gateway), `cleanup-routing` recovery, local DNS redirect (set adapter DNS to 127.0.0.1, and for full-tunnel optionally override the physical adapters' DNS)
- Exit-node mode on Windows: enable IP forwarding (`IPEnableRouter` registry / `netsh interface ipv4 set global`) + ICS/NAT for the overlay range (`HNetCfg` COM or documented `netsh` approach) — if NAT proves impractical, exit-node is refused with a clear error (see Risks)
- `WinInstanceChannel` — named pipe `\\.\pipe\idnet-ctl` implementing the single-instance/deep-link handoff seam
- `Program.cs` — same CLI surface as the Linux client: `--config FILE|URL`, `--web [PORT]`, `--web-host`, `--web-token`, `--full-tunnel`, `--stealth`, `--exit-node`, `cleanup-routing`, `-v/-h`; requires Administrator (adapter creation + routing) — detect and fail with a clear message; `Console.CancelKeyPress` for graceful shutdown; runs as a Windows Service via `sc create` (document; no `ServiceBase` rework unless trivial via `UseWindowsService()`)
- `idnet://` URL-scheme registration script for Windows (registry `HKCU\Software\Classes\idnet` — analogue of `scripts/url-scheme.sh`)
- Wintun binaries (`wintun.dll` per-arch, `wintun.cat`/driver install handled by the Wintun API at adapter creation) shipped in the publish output; x64 + arm64
- Build/publish script or `scripts/build.ps1` producing `artifacts/idnet-win.exe` (single-file, matching the Linux publish pattern)

**Excluded:**
- Extended mode (per-app/per-domain routing) — Linux-only for now
- Tray icon, any native GUI
- Android package/artifact changes, server changes, protocol changes
- WHQL/kernel driver work (Wintun driver is pre-signed)

## Acceptance Criteria

- [ ] `idnet-win --config <join-url>` imports the one-time link and connects to the mesh on Windows 10/11 x64
- [ ] Wintun adapter "idnet" is created, gets the server-assigned overlay IP, and disappears (or goes unused) after disconnect; `MeshNode` pumps packets through the ring session
- [ ] Split mode: only `100.64.0.0/16` goes through the adapter; general internet untouched
- [ ] Full tunnel: all traffic exits via the mesh gateway; the client's own control/data-plane sockets to the server stay on the physical interface (no routing loop); teardown restores the original routing/DNS
- [ ] Local DNS resolver on 127.0.0.1:5353 answers `*.idnet` from mesh peers, forwards per the server DNS policy, and the adapter's DNS points at it while connected
- [ ] Exit-node selection works at runtime without reconnecting: `GET /api/gateways` lists advertised gateways, selecting one routes traffic + DNS through it (`SetPreferredGateway`, inherited from Core)
- [ ] Single instance: a second `idnet-win` with a deep-link URL hands it to the running instance over the named pipe and exits 0; without a URL it exits with the "already running" error
- [ ] `idnet-win cleanup-routing` removes leftover routes/DNS overrides after a crash
- [ ] Web UI (`--web`) serves the same pages/API as the Linux client from the embedded assets; token guard works
- [ ] Profiles/stats/logs persist under `%LOCALAPPDATA%\idnet\` (Windows analogue of `~/.config/idnet`)
- [ ] Running without Administrator fails fast with a clear message; running as a Windows Service works (`sc create idnet binPath= …`)
- [ ] `IdNet.slnx` builds on Windows; Linux-only projects still build on Linux; tests pass
- [ ] Exit-node mode either works (forwarding + NAT for overlay range) or is explicitly refused with a documented reason

## Approach

1. **Start from `src/IdNet.Mac`** — the TUN/routing/DNS seams already exist in `IdNet.Client.Core`; copy the shape of `MacPlatform` + `Program.cs`. Only the single-instance channel still needs a seam (Unix socket → named pipe).
2. **WinTun**: P/Invoke `wintun.dll` (CreateAdapter, StartSession, AllocateSendPacket/SendPacket, ReceivePacket, EndSession, CloseAdapter, GetAdapterLUID). Wrap as the `ITun` the Core seam expects. `GetAdapterLUID` → `ConvertInterfaceLuidToIndex` gives the interface index for route/socket binding.
3. **Routing**: prefer P/Invoke (`CreateUnicastIpAddressEntry`, `CreateIpForwardEntry2`) over shelling `netsh` — atomic, no console parsing, easy teardown by tag/metric. Full-tunnel escape: host routes (/32) to the server TCP/UDP endpoints via the physical gateway installed before the default-route flip, mirroring the Linux fwmark escape.
 4. **Exit-node selection** needs no platform work: gateway discovery, runtime switching (`SetPreferredGateway`) and the web UI endpoints live in `IdNet.Core`/shared client code — verify they surface through the Wintun adapter as-is (chain connections were removed from the codebase; exit-node selection replaced them).
 5. **Config dir**: `ProfileStore.DefaultPath` etc. move behind the platform seam or use `Environment.SpecialFolder.LocalApplicationData` on Windows.
 6. **Tests**: add `WinTun`/`WinNetConfig` unit tests where possible (route computation pure functions); integration smoke on a Windows runner or documented manual test matrix.

## Risks & Open Questions

- **Exit-node NAT on Windows** is the weakest spot: `HNetCfg`/ICS APIs are awkward and partly deprecated. Fallback: mark `--exit-node` unsupported on Windows initially (clear error), revisit with a WinDivert/NAT decision later.
- **Wintun driver install** triggers a one-time device-install prompt and requires admin; antivirus/EDR may flag adapter creation — document.
- **Full-tunnel DNS**: overriding the physical adapters' DNS is intrusive; decide between adapter-DNS-only (works when apps honor per-interface DNS) vs. machine-wide resolver redirect.
- **arm64 support**: Wintun ships arm64; confirm `dotnet publish -r win-arm64` single-file works or restrict to x64 initially.
- **Solution/CI**: `IdNet.slnx` currently builds on Linux; adding a `net*-windows` project needs a Windows build step or TFM-conditional exclusion — pick one before starting.
- **Windows Service + admin**: service runs as LocalSystem (fine for Wintun); interactive deep-link handoff to a service-session instance needs testing (session 0 isolation).
