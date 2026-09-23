---
type: Component
title: macOS client (idnet-mac)
description: macOS client with utun TUN driver, ifconfig/route routing, launchd service mode, and shared SPA with desktop client.
tags: [macos, client]
status: deprecated
generated: { by: agent/qwen3.8, at: 2026-09-23T00:00:00Z }
---

# macOS client (`idnet-mac`) — architecture

> **DEPRECATED (2026-09-23):** the `src/IdNet.Mac` app project (the `idnet-mac` binary), its web UI, its tests
> and `scripts/install-service-macos.sh` were removed. What survives in the codebase is the macOS platform glue
> in **`IdNet.Core`** — `MacTun` (utun), `MacTun`'s 4-byte framing, `MacNetConfig` (ifconfig/route) — which
> `NetConfig` still dispatches to on macOS, plus their off-macOS unit tests (`MacTunFramingTests`,
> `MacNetConfigTests`). This document is kept as the architecture record of the removed client.

The `IdNet.Desktop` / `IdNet.Droid` analogue for macOS: one self-contained binary (**`idnet-mac`**,
`src/IdNet.Mac`) that reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `ClientConfig`)
and swaps only the platform glue for Darwin. It had the same front doors as the Linux desktop client:

1. **Profiles + embedded local web UI** (Kestrel, the same token-gated pattern as the server's admin UI) — the
   primary way to manage the client: import a web-UI one-time join link or config file, switch profiles,
   connect/disconnect, watch devices and logs. (No menu-bar tray — the web UI is the management surface, per the
   client's scope.)
2. **Service mode** — `idnet-mac --config FILE|URL` imports the config (a `http://`/`https://` join link is fetched
   over HTTP and burned on the server) and connects immediately; the same binary then runs unattended as a **launchd
   LaunchDaemon** with nothing else to configure.

The `idnet://` URL scheme is **not** wired on macOS: it needs a `.app` bundle (Info.plist `CFBundleURLTypes`), and
`idnet-mac` is a plain binary + launchd. Mac users use the join page's "Download config (.json)" fallback or
`--config URL`.

No protocol code lives in this project; `Engine` is a state machine (`Idle → Connecting → Connected`) that runs
exactly the lifecycle the CLI's `up` runs: TUN create → register → wait for overlay IP (15 s deadline) →
address the interface → optional full-tunnel routing → overlay-IP reassignment watch (a server restart resets the
allocator; the interface is reconfigured when the IP changes) → teardown on stop. The TUN/routing helpers live in
**`IdNet.Core`** (`MacTun.cs`, `MacNetConfig.cs`) and `NetConfig` dispatches to them on macOS, so the shared
`NetConfig` surface is OS-aware without touching the Linux path.

## The TUN device (`MacTun`)

macOS has no `/dev/net/tun`; the TUN equivalent is the built-in **`utun`** kernel driver, which exposes a
user-space data path through a **BSD system control socket** — the exact mechanism wireguard-go, OpenVPN and
Cisco ziti use (no NetworkExtension, no kext, no entitlements, no MDM, no consent dialog). The lifecycle:

1. `socket(AF_SYSTEM, SOCK_DGRAM, SYSPROTO_CONTROL)` — `AF_SYSTEM` is **32 on every macOS** (the 14 in the
    classic table is `AF_LAT`, never a socket domain — it fails with `EAFNOSUPPORT`/47). `MacTun` tries 32
    then 14 at runtime as a belt-and-braces fallback for a hypothetical future renumbering.
2. `ioctl(fd, CTLIOCGINFO, ctl_info)` with `ctl_info.ctl_name = "com.apple.net.utun_control"` → `ctl_id`.
    `CTLIOCGINFO` is `_IOWR('N', 3, struct ctl_info)` = **`0xC0644E03`**, and `struct ctl_info` is
    `{ u32 ctl_id; char ctl_name[96]; }` (**100 bytes, id at offset 0, name at offset 4** —
    `MAX_KCTL_NAME` = 96). A wrong request code or a 256-name/260-byte layout makes the kernel reject the
    ioctl (observed as errno 45 on macOS 26), so the constant and layout must match the header exactly.
3. `connect(fd, sockaddr_ctl{ sc_id = ctl_id, sc_unit = 0 })` — a successful `connect()` **creates `utunN`** and
   `fd` itself becomes the data path (`sc_unit 0` = the kernel allocates a free unit)
4. Read/write **raw L3 IP packets** on `fd`, each framed with a 4-byte header `[0,0,0,AF]`
   (`AF` = `AF_INET` 2 / `AF_INET6` 30, chosen from the packet's IP-version nibble)
5. Interface name via `getsockopt(fd, SYSPROTO_CONTROL, UTUN_OPT_IFNAME)`

Constants come from Apple's public XNU header `bsd/net/if_utun.h` (`UTUN_CONTROL_NAME`, `UTUN_OPT_IFNAME`) and
`sys/sockio.h` (`CTLIOCGINFO = 0xC0404106`). The C exports are standard source-generated interop
(`[Library("libSystem.B.dylib")]` partials in `DarwinSys`) — deliberately NOT manual
`NativeLibrary` + `GetDelegateForFunctionPointer`: on macOS 26 the hand-rolled stubs were untrustworthy
(`socket()` reported failure with errno still 0, plus a later access-violation crash), while the runtime's own
DllImport path (Kestrel's sockets) worked. Every failure message carries the kernel `errno` (via `__error()`)
so platform regressions are diagnosable. **Root is required** — a non-root `connect()` fails, and off-macOS the
constructor throws a clear "utun is macOS-only" error (guarded by `OperatingSystem.IsMacOS()`) that surfaces as
a connect error (the service stays up for the web UI to retry). The 4-byte framing is pure logic (`UtunFraming`)
and unit-tested off-macOS.

## Routing (`MacNetConfig`)

Shells out to `ifconfig`/`route` — the same "one helper, same errors" approach as `NetConfig` on Linux.

- **Split (default):** `ifconfig utunN inet <ip> <netmask>`, `ifconfig utunN mtu 1400`, `ifconfig utunN up`,
  `route add -net <overlay-subnet> utunN`.
- **Full tunnel:** macOS has no `fwmark`/`SO_MARK` (Linux's loop-avoidance), so full tunnel is the classic
  **/1 default split** — `route add -net 0.0.0.0/1 utunN` + `route add -net 128.0.0.0/1 utunN` (all of IPv4,
  without touching the real default route) — plus a per-server escape route `route add -host <server_ip>
  <physical-gateway>` (resolved first via `route -n get -inet <server_ip>`), so idnet's own control/data traffic
  escapes instead of looping back into the tunnel. Teardown removes the escape route + the two /1 defaults;
  `cleanup-routing` (crash recovery) flushes the /1 defaults.

## Configuration storage (`ProfileStore`)

Named profiles persist as one JSON object at **`~/.config/idnet/profiles.json`** (`{"profiles":[…],"active":"<id>"}`)
created **0600** — a profile is credential material (it carries the device's private key + network PSK). On a root
launchd run that is `/var/root/.config/idnet`. Missing/corrupt file → reseeded with one empty profile (the Droid
behaviour). A `Profile` is field-for-field the Linux/Android client's plus a stable `Id`; the identity fields
(`NodeKeyHex`, `ClientId`, `Network`, `DeviceName`) are **import-only** — a hand edit cannot change *who* the
device is (the same `UpsertProfile` rule as the desktop client).

## The local web API (token-gated)

Embedded Kestrel, **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`, `--web-token CODE`
— default token random, printed to the console log at start: `web ui : http://127.0.0.1:8788/?token=…`). Same
contract as the desktop client: Bearer token with a `?token=` query fallback (for the SSE stream), null JSON
properties omitted. **The SPA is the desktop client's, byte-for-byte** (`Web/static/{index.html,app.js,style.css}` —
same Connection/Statistics/Devices/Log cards, the three egress modes, the self-update row, join-link import); the
endpoints below are the full desktop surface, so the two UIs never diverge.

| endpoint | what it does |
|---|---|
| `GET /api/state` | `state` (`idle`/`connecting`/`connected`), `status`, active `profile`, `fullTunnel`, `proxyMode` (always `false`), `stealth`, `exitNode` (always `false`), `overlayIp`, `subnet`, `serverVersion`, `nodeId`, `appVersion`, `update` (`offered?` = `{updateId,version,size,sha256,uploadedAtUtc}`, `fileReady`, `version?`, `status`), `peers[]` (`nodeId`,`name`,`overlayIp`,`gateway`,`version`) |
| `GET /api/stats` | `{txBps, rxBps}` (6 s average), `session?` (live counters since session start), `cumulative` (lifetime totals + `controlDrops`, `sessions`, `drops`), `drops[]` (control-link drop history), `sessions[]` — see the desktop doc's `StatsStore` section |
| `POST /api/connect` | `{profileId?, fullTunnel?, proxyMode?}` → 202 when starting; **409** + `error` for bad/missing profile, empty or non-hex PSK, no host, or "already connected — disconnect first". `proxyMode: true` on an otherwise-valid profile is **409** "proxy mode (SOCKS5) is not supported on macOS" (no SO_MARK to route only the proxy's sockets through the utun — the shared UI shows the mode, macOS refuses it) |
| `POST /api/disconnect` | 202; teardown is async, the UI follows state via SSE |
| `POST /api/update` | start the in-band download of the offered darwin build over the control channel → 202; **409** + `error` when not connected, no offer, or a download is already running; progress rides the SSE `state` stream |
| `POST /api/update/apply` | replace the running binary with the verified download (atomic `.new` + rename) and restart → 202 `{restarting:true}`; the restart is a clean exit so launchd's `KeepAlive` relaunches the new binary when a LaunchDaemon governs the process (parent PID 1), a plain re-exec otherwise |
| `GET /api/profiles` | `{profiles:[…], activeId}` |
| `POST /api/profiles` | create (name+host required; 201); `PUT /api/profiles/{id}` update (identity fields preserved; 404 unknown); `DELETE /api/profiles/{id}` (204; 404; refusal when the tunnel is on it). Profiles carry `proxyPort` + `localSubnets` for UI parity; `localSubnets` is honoured by full-tunnel (LAN bypass routes) |
| `POST /api/import` | raw body = one-time config JSON → 201 + the resulting profile; 400 on parse errors |
| `POST /api/import-link` | `{ "url": "http://…/join/…" }` → fetches the config (burning the link), imports → 201 + the resulting profile; 400 with the fetch/parse error (404 link → "expired, already used, or unknown") |
| `GET /api/logs` | `{lines}` — ring buffer (500 lines) of the app log, which is also mirrored to stderr (the journal) |
| `GET /api/events` | SSE: initial `state` + `stats` snapshots, then `state` on every transition, `presence` on joins/leaves, `log` on each new line, `stats` on every change worth showing (~1 Hz while a session is live); 15 s `: ping` keepalive |

Static SPA is served from **embedded resources** through a flat catch-all route (no traversal) so the single-file
publish stays intact.

## Service mode (launchd)

```
idnet-mac --config /etc/idnet/office.json [--full-tunnel] [--stealth] [--web off]
```

`--config` (a bare positional path works too) is the whole setup: it imports the profile, connects, and on a
failed initial connect **stays up** — the web UI can fix the profile (bad PSK/host) and retry without restarting.
`scripts/install-service-macos.sh --config FILE` installs it: a root **LaunchDaemon**
(`/Library/LaunchDaemons/network.idnet.mac.plist`, label `network.idnet.mac`) with `RunAtLoad` + `KeepAlive`
(restart-on-exit, like systemd `Restart=always`), `ProgramArguments = [idnet-mac, --config, FILE, …]`,
`ExitTimeOut 10` (graceful SIGTERM teardown), and console logs to `/var/log/idnet-mac.{out,err}.log`. It uses the
`artifacts/idnet-mac` binary (osx-arm64 only), building it first if absent. `--remove` boots the daemon out and
removes the plist.

## Build & deploy

`scripts/build.sh` cross-compiles for osx-arm64 from any host (no special toolchain — .NET fetches the osx
runtime packs): `artifacts/idnet-mac`, a self-contained single-file Mach-O binary. Gatekeeper: an
unsigned/ad-hoc binary is fine to run after `xattr -d com.apple.quarantine <bin>` (or ad-hoc codesign it) — no
notarization is required for a sideloaded root LaunchDaemon, only if distributing past the App Store.

## Known pitfalls

- **`CTLIOCGINFO` fails with errno 2 (ENOENT)**: the kernel control `com.apple.net.utun_control` is only
  registered once the utun IOKit driver has attached (`utun_register_control()` in `bsd/net/if_utun.c`).
  ENOENT means the driver is NOT loaded on that Mac — check `ifconfig utun0` (healthy Macs always have
  utun0-3), then reboot; if it persists, `log show --predicate 'eventMessage CONTAINS "utun"'` will show a
  boot-time `utun_register_control - ctl_register failed: N`. (errno 45, by contrast, was our own wrong
  `CTLIOCGINFO` constant/layout — fixed; see the constants above.)
- **Sporadic `AccessViolationException` crash (AV in Kestrel/JITed code) on Apple Silicon**: a .NET runtime
  bug in **compressed single-file** apps on macOS 26 (the single-file image's `RW→RWX` `mprotect` on `MAP_JIT`
  pages intermittently leaves pages non-executable) — dotnet/runtime#132627 / #132710, fixed in the
  **.NET 10.0.13** runtime. Until the binary is built with that runtime: run with `DOTNET_TieredCompilation=0`,
  or rebuild with `scripts/build.sh --no-compress` (disables `EnableCompressionInSingleFile`).

## MVP limits

- **Needs root** (creates a utun + edits routes). Run as a root LaunchDaemon, or `sudo`.
- The utun control socket is a **public-but-undocumented** kernel interface (stable 15+ years, used by
  wireguard-go/OpenVPN/ziti) — Apple gives no stability guarantee, so pin and test on the target OS versions
  (Sonoma/Sequoia, Apple Silicon).
- Member-only: this client joins and (optionally) full-tunnels its own traffic; it does not act as a mesh exit
  gateway (no NAT/forwarding) — that is the Linux node agent / server's job.
- No per-app split tunnel (like the Linux desktop client — full-tunnel or split, no allowlist).
- **No proxy mode** (the desktop client's third egress mode, a local SOCKS5 proxy carrying only its own traffic):
  it needs SO_MARK/fwmark policy routing, which macOS has no equivalent of — the web UI still shows the mode (the
  shared SPA), and a connect with it selected returns the platform 409 above.
- No exit node (`IdNet.Core.ExitNode.SetupNat` is iptables-based; Linux only) — `state.exitNode` stays `false`.
- No menu-bar status item; management is the web UI.
- The OS resolver is not rewritten (same as the Linux `idnet-desktop` client). A hand-made profile's `Dns` list is
  still registered with `MeshNode` and rides through the tunnel to the exit node, but **imported** profiles carry no
  DNS (plan server-controlled-dns — `FromClientConfig` stores `Dns = []`; the server is the mesh's DNS authority and
  delivers its endpoint in `Registered`). The Mac client receives that policy but ignores it for now — automatic
  system DNS on macOS is a follow-up, not implemented.
