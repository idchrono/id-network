---
type: Component
title: macOS client (idnet-client-mac)
description: macOS client built on the shared IdNet.Client.Core — utun TUN, ifconfig/route routing, pf-based DNS redirection for the direct-doh mode, launchd service mode, and the same web UI as the Linux client.
tags: [macos, client]
status: stable
generated: { by: agent/opencode, at: 2026-10-23T01:17:27Z }
---

# macOS client (`idnet-client-mac`) — architecture

The `IdNet.Client.Linux` / `IdNet.Client.Droid` analogue for macOS: one self-contained binary (**`idnet-client-mac`**,
`src/IdNet.Client.Mac`) that reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `ClientConfig`)
**and** the whole client application — profiles, tunnel engine, CLI, web UI — from
[`src/IdNet.Client.Core`](desktop-client.md). What this project contains is the Darwin platform layer and a
`Program.cs`: ~120 lines. That is the point of the split — the Linux and macOS clients cannot drift in anything
but the operating system.

> History: an earlier standalone `src/IdNet.Mac` (a full copy of the client) existed until **2026-09-23**, when it
> was removed because the duplication was diverging from the Linux client. The client returned on **2026-09-26**
> on the shared-core design described here; the macOS glue in `IdNet.Core` (`MacTun`, `UtunFraming`,
> `MacNetConfig`) survived the removal and is reused as-is.

## Where the code lives

| concern | lives in | notes |
|---|---|---|
| protocol, crypto, `MeshNode`, `DnsServer`, `ClientConfig` | `IdNet.Core` | identical on every client |
| utun device, ifconfig/route commands, `/etc/resolver` file | `IdNet.Core` (`MacTun`, `MacNetConfig`) | pure Darwin glue, unit-tested off-macOS through its command/content builders |
| profiles, `Engine` state machine, stats, access rules, CLI, web UI + SPA | `IdNet.Client.Core` | shared byte-for-byte with `idnet-client-linux` |
| the OS seam (`IClientPlatform`) | `IdNet.Client.Core/Platform` | what `Engine` calls instead of the kernel |
| `MacPlatform` + `Program.cs` (usage text, binary name) | `src/IdNet.Client.Mac` | the entire macOS-specific surface |

`ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-mac", Usage, new MacPlatform()))` **is** the program:
one-shot commands, the single-instance socket, service mode, the web UI, signals and shutdown all come from the
shared host.

## The platform layer (`MacPlatform`)

 `IClientPlatform` has nine members; macOS answers each one differently from Linux:

| member | macOS |
|---|---|
| `CreateTun()` | `MacTun` — a `utun` unit on the built-in kernel control socket (see below) |
| `ConfigureInterface` | `ifconfig utunN inet <ip> <netmask>`, `mtu 1400`, `up` (the connected subnet route falls out of the address) |
| `SetupFullTunnel` / `TeardownFullTunnel` | the `/1` default split + a per-server escape route (see below) — runs on every full-tunnel connect; a [mesh-only](../features/exit-routing/mesh-only-mode.md) session skips it entirely |
| `SetupDnsRedirect` / `TeardownDnsRedirect` | marker block in `/etc/pf.conf` (`PfDnsRedirect`) — one rdr rule steering apps' loopback-bound DNS to the local resolver (see below) |
| `ExitNodeUnsupported` | **refused**: exit-node NAT is `iptables` MASQUERADE, which Darwin has no equivalent of |
| `CleanupRouting()` | flushes the `/1` defaults, strips both pf marker blocks (DNS redirect + exit NAT) and removes any legacy resolver file |

Refusals are **by name**, not silent no-ops: the reason string reaches `/api/state` as
`platform.exitNodeReason`, so the shared SPA can explain itself instead of silently doing nothing. This is the one
place the shared UI has to know which binary it is talking to, and it asks rather than assumes.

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

Constants come from Apple's public XNU header `bsd/net/if_utun.h` (`UTUN_CONTROL_NAME`, `UTUN_OPT_IFNAME`). The C
exports are standard source-generated interop (`[LibraryImport("libSystem.B.dylib")]` partials in `DarwinSys`) —
deliberately NOT manual `NativeLibrary` + `GetDelegateForFunctionPointer`: on macOS 26 the hand-rolled stubs were
untrustworthy (`socket()` reported failure with errno still 0, plus a later access-violation crash), while the
runtime's own DllImport path (Kestrel's sockets) worked. Every failure message carries the kernel `errno` (via
`__error()`) so platform regressions are diagnosable. **Root is required** — a non-root `connect()` fails, and
off-macOS the constructor throws a clear "utun is macOS-only" error (guarded by `OperatingSystem.IsMacOS()`) that
surfaces as a connect error (the service stays up for the web UI to retry). The 4-byte framing is pure logic
(`UtunFraming`) and unit-tested off-macOS.

Both native buffers must be allocated **pinned** (`GCHandle.Alloc(buf, GCHandleType.Pinned)`): the reader's single
reused read buffer once, and each write frame per call — a Normal handle makes `AddrOfPinnedObject()` throw on every
use (see [Known pitfalls](#known-pitfalls)).

## Routing (`MacNetConfig`)

Shells out to `ifconfig`/`route` — the same "one helper, same errors" approach as `NetConfig` on Linux, with the
command lists exposed as pure builders so they are asserted off-macOS in `MacNetConfigTests`.

- **Split (default):** `ifconfig utunN inet <ip> <netmask>`, `ifconfig utunN mtu 1400`, `ifconfig utunN up`. The
  connected subnet route is created by `ifconfig` itself — macOS 26's rewritten `route(8)` no longer resolves
  interface names as gateways, so no explicit `route add` is issued.
- **Full tunnel:** macOS has no `fwmark`/`SO_MARK` (Linux's loop-avoidance), so full tunnel is the classic
  **/1 default split** — `route add -net 0.0.0.0/1 <overlayIp>` + `route add -net 128.0.0.0/1 <overlayIp>` (all of
  IPv4, without touching the real default route) — plus a per-server escape route `route add -host <server_ip>
  <physical-gateway>` (resolved first via `route -n get -inet <server_ip>`; its output is indented —
  `    gateway: …` — so lines are trimmed before matching), so idnet's own control/data traffic escapes instead of
  looping back into the tunnel. The machine-local `localSubnets` (`routing.json`) become LAN bypass routes out the
  physical gateway. Teardown removes the escape route, the bypasses and the two /1 defaults; `cleanup-routing`
  (crash recovery) flushes the /1 defaults. Without that escape route a full-tunnel client cuts itself off from its
  own server within a minute of NAT/conntrack expiry — which is why setup refuses rather than installs it anyway
  (below).
- Because the escape route needs the **resolved server IP** and the **physical gateway**, and the /1 routes need
  the **overlay IP** as gateway, `MacPlatform.SetupFullTunnel` refuses (before touching the kernel) when any of
  them is missing — including an unresolvable physical gateway (`ResolveGateway` returned null); the engine keeps
  the tunnel up without full-tunnel routing and logs it. The other values are passed in `TunnelRouting`, captured
  at connect and at teardown.

## DNS (pf rdr block)

The shared engine runs a local resolver (`DnsServer` on `127.0.0.1:15353`, `Engine.LocalDnsPort`) that answers
`*.idnet` from the live mesh peers. What happens to every other name is the machine-wide
[client DNS mode](../features/system-dns/client-dns-modes.md):

- **`system` (default)** — the resolver stays zone-only and the host's DNS is untouched; `*.idnet` answers only if
  you query the loopback resolver directly.
- **`direct-doh`** — the resolver forwards foreign names over DoH from this machine's own connection (pinned
  provider, no plain-UDP fallback), and macOS has no iptables, so the client manages a marker-delimited block in
  **`/etc/pf.conf`** (`PfDnsRedirect`) — the pf twin of the Linux `IDNETDNS` chain — to point apps' DNS at it:

```
rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
```

  One rule captures every loopback-bound DNS query (apps asking the OS stub resolver — macOS always fronts DNS with
  mDNSResponder at `127.0.0.53`) and redirects it to the local resolver, with no resolv.conf surgery (mDNSResponder
  regenerates that file on network churn; a pf rule survives it). Loop avoidance needs no clause at all now: the
  resolver sends nothing to udp/53 (its only egress is DoH on 443), so nothing of ours can match the rule and loop
  back — the old `from not 127.0.0.2` sender exclusion died with the forwarding resolver, and with it the old
  stub-resolver-host restriction (the rule now works on any host). Every direct-doh failure degrades the session to
  `system` with a loud log line. The block is removed on disconnect and by `cleanup-routing`.

Legacy: pre-pf versions wrote `/etc/resolver/idnet` (the only macOS form naming a non-53 port); nothing writes it
anymore, but `MacNetConfig.RemoveResolver()` still deletes any leftover file during teardown and crash recovery.

## Configuration storage

Identical to the Linux client (the code is the same): `~/.config/idnet/profiles.json` (`0600` — a profile is
credential material: the device's private key + the network PSK), plus `stats.json`, `access-rules.json`,
`domain-rules.json` and `routing.json` (the machine-local LAN-bypass subnets) next to it. On a root launchd run that
is `/var/root/.config/idnet`. Missing/corrupt profile file → reseeded with one empty profile. Identity fields
(`NodeKeyHex`, `ClientId`, `Network`, `DeviceName`) are import-only — a hand edit cannot change *who* the device is.

## The local web API

The shared `ClientWebServer` on **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`,
`--web-token CODE`; the token is random and printed at start). Bearer token with a `?token=` query fallback for
the SSE stream. **The endpoints and the SPA are the desktop client's, byte-for-byte** — see the
[Linux desktop client doc](desktop-client.md#the-local-web-api) for the full contract. The only macOS-visible
differences are in the payloads, not the shape:

- `GET /api/state` carries `platform: {name:"macOS", exitNode:false, exitNodeReason}`

## Service mode (launchd)

```
idnet-client-mac --config /etc/idnet/office.json [--web off]   # --stealth accepted as a deprecated no-op
idnet-client-mac --config 'http://vps.example.com:8787/join/AbC…'       # one-time join link, burned on fetch
```

`--config` (a bare positional argument works too) is the whole setup: it imports the profile and connects — full
tunnel by default (all of this host's traffic routes through the mesh's advertised exit node; the machine-wide
[mesh-only mode](../features/exit-routing/mesh-only-mode.md) opts out). On a failed
initial connect it **stays up** — the web UI can fix the profile (bad PSK/host) and retry without restarting.
`scripts/install-service-macos.sh --config FILE|URL` installs it: a root **LaunchDaemon**
(`/Library/LaunchDaemons/network.idnet.mac.plist`, label `network.idnet.mac`) with `RunAtLoad` + `KeepAlive`
(restart-on-exit, like systemd `Restart=always`), `ProgramArguments = [idnet-client-mac, --config, FILE, …]`,
`ExitTimeOut 10` (graceful SIGTERM teardown), and console logs to `/var/log/idnet-client-mac.{out,err}.log`. It uses the
`artifacts/idnet-client-mac` binary (osx-arm64 only), building it first if absent. `--remove` boots the daemon out and
removes the plist. Re-running with `--config` updates in place: a daemon left loaded by an earlier install is booted out
first, then re-registered against the updated plist + freshly installed binary (on fresh installs that bootout is a no-op).

The `idnet://` URL scheme is **not** wired on macOS: it needs a `.app` bundle (Info.plist `CFBundleURLTypes`), and
`idnet-client-mac` is a plain binary + launchd. Mac users use the join page's "Download config (.json)" fallback or
`--config URL`. The single-instance control socket (`~/.config/idnet/ctl.sock`) still works — a second
`idnet-client-mac --config URL` hands the import to the running instance and exits 0.

## Build & deploy

`scripts/build.sh` cross-compiles for osx-arm64 from any host (no special toolchain — .NET fetches the osx
runtime packs): `artifacts/idnet-client-mac`, a self-contained single-file Mach-O binary; `--no-macos` skips it.
Gatekeeper: an unsigned/ad-hoc binary is fine to run after `xattr -d com.apple.quarantine <bin>` (or ad-hoc
codesign it) — no notarization is required for a sideloaded root LaunchDaemon, only for distribution.

## Known pitfalls

- **Unpinned `GCHandle`s kill the data plane silently** (`MacTun`, fixed 2026-09-27): both native buffers must be
  allocated with `GCHandleType.Pinned`. With a Normal handle, `AddrOfPinnedObject()` throws
  `InvalidOperationException: Handle is not pinned.` on every call — the reader loop died ~50 ms after start and
  `Write` (called for each *received* IP packet) threw inside `MeshNode.OnData`, which used to kill the UDP receive
  loop with no log line. Symptom in full tunnel: first handshake round-trip succeeds, then every frame "went
  unanswered" while rx stays frozen — peers' replies pile up unread in the socket buffer and look like a dead peer.
  The receive loop now catches per-frame faults and logs them (`udp: receive handler faulted …`), so any future
  variant surfaces instead of vanishing.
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

- **Needs root** (creates a utun, edits routes, manages `/etc/pf.conf`). Run as a root LaunchDaemon, or `sudo`.
- The utun control socket is a **public-but-undocumented** kernel interface (stable 15+ years, used by
  wireguard-go/OpenVPN/ziti) — Apple gives no stability guarantee, so pin and test on the target OS versions
  (Sonoma/Sequoia, Apple Silicon). x64 Macs are not built (`osx-arm64` only).
- Member-only: this client joins and full-tunnels its own traffic (the default — [mesh-only mode](../features/exit-routing/mesh-only-mode.md) opts out); it does not act as a mesh exit
  gateway (no NAT/forwarding) — that is the Linux node agent / server's job. `--exit-node` is refused with that
  reason and `state.exitNode` stays `false`.
- No menu-bar status item; management is the web UI.
- The pf DNS redirect is installed only while the DNS mode is `direct-doh` (removed on degrade/disconnect); no host-shape restriction remains — see [DNS](#dns-pf-rdr-block).
