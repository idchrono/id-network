---
type: feature
status: completed
created: 2026-09-24
completed: 2026-09-30 (8ba7033)
---

# Windows Client (IdNet.Client.Windows)

## Status: Completed (2026-09-30 — 8ba7033)

Implemented in `37bf881` (client + scripts + tests), finished by `8ba7033` (single-file build.sh integration). Verified live on Windows 10/11 x64, including the one-file artifact.

## Summary

A headless Windows client `idnet-client-win` (project `src/IdNet.Client.Windows`) with the same base logic as the Linux/macOS desktop clients: profiles, one-time config/join-link import, connect/disconnect lifecycle, embedded token-guarded web UI, single-instance control channel + `idnet://` deep link, stats/logs under `%LOCALAPPDATA%\idnet\`, exit-node mode (if NAT proves feasible) and runtime gateway selection. Every connection is full tunnel — as on Linux/Mac since split/extended modes were removed (`FullTunnel: !p.ExitNode`) — with LAN-bypass subnets from `routing.json` staying on the physical interface, and a zone-only local resolver on 127.0.0.1:15353 (no system DNS redirection). Built on the shared `IdNet.Client.Core`; the Windows layer replaces `/dev/net/tun`/utun with a **Wintun** virtual adapter (pre-signed driver from the WireGuard project — no kernel development) and ip/ifconfig/route routing with IP Helper API P/Invoke. No native GUI, no tray icon.

## Context

- Unblocked by `macos-client`: `IdNet.Client.Core` + its OS seam exist; a platform port is one `IClientPlatform` implementation plus a `Program.cs` calling `ClientHost.RunAsync`. The current seam (after the DNS-forwarding and split/extended-mode removals) is: `Name`, `CreateTun()`, `ConfigureInterface(iface, ip, subnet)`, `SetupFullTunnel(TunnelRouting)` / `TeardownFullTunnel(TunnelRouting)`, `ExitNodeUnsupported` + `SetupExitNodeNat()`, `CleanupRouting()` — where `TunnelRouting = (Interface, ServerIp?, OverlayIp?, LocalSubnets?)`.
- Worked examples: `src/IdNet.Client.Linux` (`idnet-client-linux`) and `src/IdNet.Client.Mac` (`idnet-client-mac`) — each ~50 lines of platform layer plus a usage text. Features a platform cannot do are refused **by name** (a reason string surfaced in `/api/state` and the SPA) rather than stubbed; macOS refuses exit-node this way today.
- OS-specific glue lives in `IdNet.Core`, not in per-OS projects: `LinuxTun` + `NetConfig` (+ `ExitNode`) for Linux, `MacTun.cs`/`MacNetConfig.cs` for macOS — so WinTun goes to `src/IdNet.Core/Tun/WinTun.cs` and WinNetConfig to `src/IdNet.Core/Net/WinNetConfig.cs`.
- Behaviour parity targets (what the shared Engine already does, zero platform work): every desktop connection is full tunnel; there is no split mode; the client never redirects system DNS — a zone-only resolver on 127.0.0.1:15353 answers `*.idnet` from live mesh peers and REFUSEs foreign names (Engine.cs); runtime gateway selection (`SetPreferredGateway`) lives in Core.
- The one seam still missing for Windows is the single-instance channel: `InstanceSocket` is a concrete Unix-domain socket class, hardcoded at `ClientHost.RunAsync` with path `~/.config/idnet/ctl.sock`. It needs an interface + a Windows implementation (.NET supports UDS on Windows too — named pipe or UDS are both viable).
- Config paths (`~/.config/idnet/*.json`) are hardcoded in five places inside Client.Core (ProfileStore, RoutingSettings, AccessRuleStore, StatsStore, InstanceSocket) → need `%LOCALAPPDATA%\idnet` via a small shared OS-aware helper.

## Scope

**Included:**
- New project `src/IdNet.Client.Windows` (TFM `net10.0-windows`, `AssemblyName: idnet-client-win`, `OutputType: Exe`) referencing `IdNet.Client.Core` + `IdNet.Core`; added to `IdNet.slnx` with a guard so Linux builds keep working (`EnableWindowsTargeting` or conditional include — decide before starting)
- `WinTun.cs` in `src/IdNet.Core/Tun/` — Wintun adapter implementing the Core TUN seam: create/open "idnet" adapter, session ring buffer, `ReadAsync`/`WriteAsync` packet pump compatible with `MeshNode`, interface index for routing (LUID → index), dispose closes session+adapter; Windows-only guard like MacTun's Darwin guard
- `WinNetConfig.cs` in `src/IdNet.Core/Net/` — the Windows net layer: set overlay IP + MTU on the adapter (`CreateUnicastIpAddressEntry` P/Invoke); full-tunnel default route via the Wintun interface index with lower metric (`CreateIpForwardEntry2`) installed AFTER LAN-bypass routes for `LocalSubnets` and a /32 host escape to `ServerIp` out the physical gateway (mirror of MacNetConfig's `/1 split + host-escape`; order matters — escapes before the default flip); symmetric teardown; best-effort flush in `CleanupRouting`. No DNS work at all (parity: no system redirection)
- Exit-node mode on Windows: IP forwarding (`netsh interface ipv4 set global` / registry) + NAT for the overlay range via HNetCfg COM or netsh ICS — if impractical, refuse with a clear reason string through `ExitNodeUnsupported` (macOS pattern), revisit later
- Single-instance seam in Client.Core: extract an interface around InstanceSocket's bind/send/dispose surface used by `ClientHost.RunAsync`; keep UDS for Unix; add the Windows implementation (`WinInstanceChannel`) — named pipe `\\.\pipe\idnet-ctl` or UDS (decide)
- Config-dir helper in Client.Core → `%LOCALAPPDATA%\idnet` on Windows, `~/.config/idnet` elsewhere; replace the five hardcoded sites
- `Program.cs` + usage text — same CLI surface as idnet-client-linux/mac via shared CliOptions/ClientHost: `--config FILE|URL`, `--web [PORT|off]`, `--web-host`, `--web-token`, `--stealth`, `--exit-node`; one-shot commands `cleanup-routing`, `peers`, `access-rules`; `-v/-h`. Detect non-admin and fail fast with a clear message (adapter creation + routing need it); graceful shutdown via Console.CancelKeyPress (ClientHost already wires signals)
- Wintun binaries (`wintun.dll`/driver per arch; the driver installs itself through the API on first adapter creation) shipped in the publish output — x64, arm64 if single-file works
- `scripts/build.ps1` producing self-contained single-file `artifacts/idnet-client-win.exe`, mirroring build.sh (version stamping, compression); service install script + docs (`sc create` / New-Service, LocalSystem) as the analogue of install-service-linux/macos; URL-scheme registration for Windows (registry `HKCU\Software\Classes\idnet`) as the analogue of scripts/url-scheme.sh

**Excluded:**
- Native GUI/tray icon — the web UI is the management surface, same as Linux/Mac
- System DNS redirection or per-domain zone claim on Windows (no /etc/resolver equivalent; see Risks)
- Android/server/protocol changes; WHQL/kernel driver work (Wintun is pre-signed)

## Acceptance Criteria

- [x] `idnet-client-win --config <join-url>` imports the one-time link and connects to the mesh on Windows 10/11 x64 as admin
- [x] Wintun adapter "idnet" created, gets the server-assigned overlay IP + MTU; MeshNode pumps packets through the ring session (TUN self-test passes); teardown releases it cleanly
- [x] Full tunnel: all traffic exits via the mesh gateway except LAN-bypass subnets from `%LOCALAPPDATA%\idnet\routing.json` (default 192.168.1.0/24) which stay physical; the client's own control/data sockets to the server escape through a /32 host route out the physical gateway — no routing loop; teardown restores original routes
- [x] Zone-only resolver on 127.0.0.1:15353 answers `*.idnet` from live mesh peers and REFUSEs foreign names (shared Engine behaviour — verify it works on Windows, no platform work); system/adapter DNS unchanged while connected
- [x] Runtime gateway selection without reconnecting: `GET /api/gateways` lists advertised gateways; selecting one routes traffic through it (`SetPreferredGateway`, inherited from Core) as-is over the Wintun adapter
- [x] Single instance: a second `idnet-client-win` with a deep-link URL hands it to the running instance and exits 0; without a URL → clear "already running" error
- [x] `idnet-client-win cleanup-routing` removes leftover routes after a crash (best-effort flush)
- [x] Web UI (`--web`) serves the same pages/API as Linux/Mac from the embedded assets; token guard works
- [x] Profiles/stats/access-rules/routing.json persist under `%LOCALAPPDATA%\idnet\`
- [x] Running without admin fails fast with a clear message before TUN creation; running as a Windows service (LocalSystem) works
- [x] `IdNet.slnx` builds on Linux CI unchanged; idnet-client-win cross-builds from any host (plain net10.0 + `-r win-x64`, no EnableWindowsTargeting); tests pass (WinNetConfigTests/WinPlatformTests/ConfigPathsTests off-Windows)
- [x] `scripts/build.sh` produces exactly ONE file for Windows — `artifacts/idnet-client-win.exe`: self-contained win-x64 PE with wintun.dll + aspnetcorev2_inprocess.dll embedded and self-extracted at startup; runs on Win10/Win11 x64 without .NET or side-by-side files (verified live)
- [x] Exit-node mode either works (forwarding + NAT for the overlay range) or is explicitly refused with a documented reason string — refused by name (`ExitNodeUnsupported`), unit-tested in WinPlatformTests

## Approach

1. **Start from `src/IdNet.Client.Mac` / `src/IdNet.Client.Linux`** — WinPlatform mirrors MacPlatform (~50 lines), Program.cs mirrors theirs (usage text + one ClientHost.RunAsync call). The only shared-code changes needed are the single-instance seam and the config-path helper; everything else already exists in Core.
2. **WinTun**: P/Invoke `wintun.dll` (WintunCreateAdapter, WintunStartSession, AllocateSendPacket/SendPacket, ReceivePacket, EndSession, CloseHandle). Wrap as ITun like MacTun/LinuxTun; GetAdapterLUID → ConvertInterfaceLuidToIndex gives the interface index routing needs.
3. **Routing**: IP Helper P/Invoke (`CreateUnicastIpAddressEntry`, `CreateIpForwardEntry2`/`DeleteIpForwardEntry2`) — atomic, no console parsing, easy teardown by metric/interface-index tag. Mirror MacNetConfig's pure testable command-list pattern: LAN-bypass routes + /32 server escape first (resolve the current physical default gateway before flipping), then a lower-metric 0.0.0.0/0 via the Wintun interface index.
4. **Exit-node NAT**: try HNetCfg COM (`INetSharedAccess`) or netsh ICS; if impractical → `ExitNodeUnsupported` reason string, refused by name in /api/state and the SPA (macOS pattern), revisit later with a WinDivert/NAT decision.
5. **Single-instance seam**: extract an interface around InstanceSocket's surface used by ClientHost.RunAsync (TryBind/OwnsInstance/UrlReceived/SendUrl/Dispose); Unix keeps UDS; Windows gets named pipe `\\.\pipe\idnet-ctl` or UDS — .NET supports both on Windows, pick one.
6. **Config paths**: small internal helper in Client.Core → `%LOCALAPPDATA%\idnet` when OperatingSystem.IsWindows(), else `~/.config/idnet`; replace the five hardcoded sites (ProfileStore, RoutingSettings, AccessRuleStore, StatsStore, InstanceSocket).
7. **Tests**: pure-function tests for WinNetConfig route computation + WinTun marshalling where possible (mirror MacPlatformTests pattern); integration smoke on a Windows runner or documented manual matrix (adapter creation, full-tunnel flip+escape, teardown, cleanup-routing, deep-link handoff).

## Risks & Open Questions

- **Exit-node NAT** is the weakest spot: HNetCfg/ICS APIs are awkward and partly deprecated. Fallback: refuse by name initially with a clear reason string; revisit later (WinDivert/NAT decision).
- **Wintun driver install**: one-time device-install prompt + admin required; AV/EDR may flag adapter creation — document in the usage text/install script.
- **Full-tunnel default route on Windows**: lower-metric 0.0.0.0/0 via interface index (wireguard-go style) vs Mac's /1 split that avoids touching the real default — decide during implementation; either way install LAN-bypass + server escape routes before flipping and verify no loop in the smoke test.
- **No per-domain resolver on Windows**: `*.idnet` is not transparently resolvable for all apps (parity with current Linux/Mac behaviour, where nothing claims a zone since the DNS-forwarding removal). If wanted later: machine-wide redirection or a WFP filter — out of scope here.
- **arm64 support**: Wintun ships arm64; confirm `dotnet publish -r win-arm64` single-file works, else x64 only initially. — resolved: the shared one-file flow (build.sh) is x64-only; win-arm64 remains an exe+dll pair via build.ps1 and stays the untested target.
- **Solution/CI**: IdNet.slnx is an unconditional project list built on Linux CI — adding net10.0-windows needs EnableWindowsTargeting (cross-build from any host) or conditional exclusion; decide before starting. build.ps1 vs extending build.sh with a Windows path. — resolved: plain net10.0, no guard needed in IdNet.slnx; both scripts exist — build.sh cross-builds by default (`--no-windows` to skip), build.ps1 for Windows hosts.
- **Service + session 0**: deep-link handoff to a service-session instance across sessions needs testing (pipe ACLs / UDS visibility); interactive double-start is the common case and works per-user (%LOCALAPPDATA% paths).

## Resolved Decisions (implementation)

- **TFM / cross-build**: plain `net10.0` inherited from Directory.Build.props — NOT `net10.0-windows`. The Windows project has no OS-specific managed APIs, so it builds and tests on Linux CI unchanged; the win-x64 binary comes out of `-r win-x64 --self-contained -p:PublishSingleFile=true` (verified from a Linux host). No EnableWindowsTargeting needed anywhere in IdNet.slnx.
- **Interface identity**: .NET 10 changed `NetworkInterface.Id` to a string, so there is no managed path from adapter name → numeric ifindex/LUID. WinPlatform therefore keeps its own `WinTun` reference and reads the LUID off the open handle (`WintunGetAdapterLUID`, wireguard-go's approach); every routing entry point takes a `NetLuid` directly (no name lookup at all).
- **Full-tunnel shape**: the macOS /1 split + per-server escape, not wireguard-go's lower-metric 0.0.0.0/0 — wins by prefix length alone, so no interface-metric manipulation and nothing to restore on teardown beyond deleting our own rows (matched statelessly: both /1 halves are always ours; escape/bypass match destination+prefix).
- **Exit node**: refused by name (`ExitNodeUnsupported` = "needs iptables MASQUERADE…") — the HNetCfg/ICS route was not attempted, per the plan's fallback.
- **Single instance**: named pipe `\\.\pipe\idnet-ctl` + a `CreateMutexW` liveness marker (the pipe alone can't distinguish "running" from "crashed mid-start"); Unix keeps UDS behind the same `IInstanceChannel` seam.
- **Config dir**: `%LOCALAPPDATA%\idnet` on Windows, XDG-aware `~/.config/idnet` elsewhere — one helper (`IdNet.Client.ConfigPaths`) used by all stores + the instance channel; note a LocalSystem service resolves %LOCALAPPDATA% to systemprofile's profile (documented in install-service-windows.ps1).
- **C# 14 marshalled structs**: CS8983/CS8958 — any struct with field initializers needs an explicit public parameterless constructor. Verified x64/arm64 sizes against the Windows SDK headers + wireguard-windows' Go types: SockaddrInet=28, IpAddressPrefix=30, MIB_UNICASTIPADDRESS_ROW=80 (LUID@32), MIB_IPFORWARD_ROW2=104, MIB_IPINTERFACE_ROW=168 (`NL_INTERFACE_OFFLOAD_ROD` is a 1-byte bitfield struct, not an enum).
- **Wintun distribution**: the WireGuard/wintun GitHub repo carries tags but NO release assets — official builds live at `https://www.wintun.net/builds/wintun-0.14.1.zip` (`bin/<arch>/wintun.dll`). Only the DLL is needed (the .sys driver installs itself through the API on first adapter creation). build.sh stages it into the project dir before publish (cached, gitignored) and embeds it in the single-file exe; build.ps1 places it next to the exe after publish.
- **Build integration (8ba7033)**: scripts/build.sh cross-builds idnet-client-win.exe by default from any host (`--no-windows` opts out), win-x64 only — mirroring mac's osx-arm64. True single file via `-p:IncludeNativeLibrariesForSelfExtract=true`: wintun.dll + aspnetcorev2_inprocess.dll are embedded and self-extracted at startup into a temp dir on the DLL search path, so `DllImport("wintun.dll")` resolves with no side-by-side files (verified from Linux CI and live on Win10/Win11). The csproj Content include fires only for RID win-x64 + staged file present, so an amd64 dll can never leak into a win-arm64 publish; framework-dependent output keeps the exe+dll pair as before.
