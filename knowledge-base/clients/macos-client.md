---
type: Component
title: macOS client (idnet-client-mac)
description: 'macOS client on the shared Client.Core: utun TUN, ifconfig/route routing, the session resolver on loopback:53 with the active network service''s DNS pointed at it (snapshotted to dns-override.json, restored on teardown/crash, proven through the system resolver), runtime pf anchors (leak guard, exit-node NAT; the app-direct pair and the retired DNS rdr anchor are cleanup-only), per-app routing by socket-owner lookup, userspace termination relay for "this device", launchd service.'
tags: [macos, client]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-25T11:32:25Z }
sources:
  - id: spec-454
    resource: https://github.com/idchrono/id-network/issues/454
    title: 'Docs: macOS help, comments and KB still describe the retired /etc/pf.conf and /etc/resolver design — rewrite to anchors + DNS override'
  - id: pf-leak-guard
    resource: src/IdNet.Core/Net/PfLeakGuard.cs
    title: 'PfLeakGuard — the macOS leak guard: the guard block loaded into the runtime anchor com.apple/000.idnet under the stock com.apple/* wildcard (load + read-back + verify + flush), and the pre-#254 /etc/pf.conf marker block as legacy cleanup only (#254)'
  - id: spec-495
    resource: https://github.com/idchrono/id-network/issues/495
    title: 'OpenWrt: the DNS redirect proof probes `.invalid`, which dnsmasq answers locally under default `boguspriv` — probe the `.idnet` zone and retry across the dnsmasq restart'
  - id: spec-453
    resource: https://github.com/idchrono/id-network/issues/453
    title: 'macOS: sudo runs use the caller''s ~/.config/idnet instead of the daemon''s — pin root runs to /var/root/.config/idnet'
  - id: issue-421
    resource: https://github.com/idchrono/id-network/issues/421
    title: 'macOS: the network-change watch silently never starts — import SystemConfiguration/CoreFoundation by absolute framework path, log the start'
  - id: mac-network-monitor
    resource: src/IdNet.Client.Mac/MacNetworkMonitor.cs
    title: 'MacNetworkMonitor — the SCNetworkReachability network-change watch: absolute /System/Library/Frameworks imports, `UnmanagedType.U1` Boolean returns, `Context.Version` as `nint`, the start/refusal log lines (#421)'
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: issue-363
    resource: https://github.com/idchrono/id-network/issues/363
    title: 'macOS 27: full-tunnel connect cuts off all networking and the leak guard fails to arm — on-link LAN CIDRs skip the gateway bypass route and the guard signature matches both pfctl /32 dialects'
  - id: mac-netconfig
    resource: src/IdNet.Core/Net/MacNetConfig.cs
    title: MacNetConfig — utun ifconfig/route setup, full-tunnel /1 split + server escape, LAN bypass filtering of directly-connected CIDRs, escape refresh, cleanup
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: the DNS override is installed for every forwarding session, which since #352 is every non-exit session'
  - id: spec-349
    resource: https://github.com/idchrono/id-network/issues/349
    title: 'Client web UI: "Disconnect & restore internet" gives no feedback and does not verifiably lift the macOS leak-guard block — the guard anchor''s `Remove` now reads the kernel back and reports the VERIFIED result (`bool`: gone for sure vs the OS may still hold); an unverified removal is never a silent restoration'
  - id: spec-337
    resource: https://github.com/idchrono/id-network/issues/337
    title: 'Network settings reset — Diagnostics → Network settings runs the shared NetworkReset.Run drain (routing/DNS, leak guard, exit-node pf NAT, leftover probe); the card exists only where the client holds root, and platform.networkReset / networkResetReason say why not'
  - id: issue-321
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — item 12: the install-service web-UI line names <config dir>/web-token, never /var/log/idnet-client-mac.err.log'
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the active-service DNS override, dns-override.json, network-change re-apply, teardown/cleanup restore, and the system-resolver proof'
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — the prove-or-degrade contract and the inert-reason layer words (the pf install and its loopback self-test are retired by #322)'
  - id: issue-304
    resource: https://github.com/idchrono/id-network/issues/304
    title: 'install-service on this platform: an equal-version re-run probes launchd and ensures the job is loaded; bootout → bounded wait → replace → verified bootstrap'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS 26 leak guard: the guard, DNS redirect and exit NAT load runtime pf anchors under the stock com.apple/* wildcard instead of rewriting/reloading /etc/pf.conf'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: '#177 control-path healing on this platform (network-change monitor → debounce → re-dial → escape refresh)'
  - id: plan-macos-phase1-verify
    resource: https://github.com/idchrono/id-network/issues/45
    title: 'macOS app groups phase 1: finish on-host verification and commit real pcblist_n fixtures'
  - id: pcb-fixtures
    resource: tests/IdNet.Tests/Fixtures/mac-pcblist-tcp.bin
    title: sanitized real macOS 26.6.2 pcblist_n dumps (tcp + udp) recorded unprivileged, parsed by MacSocketOwnerTests
  - id: plan-manage-running-client
    resource: https://github.com/idchrono/id-network/issues/73
    title: 'Client UX 3/4: manage the running client from the terminal (Unix token file on both binaries; status/connect/disconnect dispatch)'
  - id: mac-token-file
    resource: src/IdNet.Client.Mac/Program.cs
    title: 'passes ConfigPaths.File("web-token") — a generated token persists 0600 and is read back (orchestrator decision: the token file lands on both Unix binaries); usage text still hand-written'
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-import-only-profiles
    resource: https://github.com/idchrono/id-network/issues/20
    title: 'Clients: import-only profiles'
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: platform
    resource: src/IdNet.Client.Mac/MacPlatform.cs
    title: MacPlatform — IClientPlatform + IAppSplitTunnel + IAppFlowIdentities + IAppLocalEgress + IClientDiagnostics
  - id: socket-owner
    resource: src/IdNet.Client.Mac/MacSocketOwner.cs
    title: MacSocketOwner — pcblist_n parser, OwnerPid, AppsOf / AppIdForExecutable
  - id: inventory
    resource: src/IdNet.Client.Mac/MacAppInventory.cs
    title: MacAppInventory — the .app bundles of the Applications folders
  - id: bplist
    resource: src/IdNet.Client.Mac/BinaryPlist.cs
    title: BinaryPlist — pure bplist00 reader for Info.plist
  - id: pf-app-direct
    resource: src/IdNet.Core/Net/PfAppDirect.cs
    title: PfAppDirect — the cleanup-only app-direct marker pair (StripBlock / Remove of a stale block; nothing installs one — the relay needs no pf rule)
  - id: local-relay
    resource: src/IdNet.Client.Mac/MacLocalRelay.cs
    title: MacLocalRelay — the userspace termination relay for "this device" verdicts (TCP flows terminate in LocalTcpFlow, UDP and ICMP echo ride one raw-BPF IUpstreamEgress; replies injected dst = overlay)
  - id: local-tcp-flow
    resource: src/IdNet.Client.Mac/LocalTcpFlow.cs
    title: LocalTcpFlow — the userspace TCP core of one direct flow (app-leg termination + server-leg active open over raw egress, two sequence spaces, RSTs filtered by flow state)
  - id: bpf-device
    resource: src/IdNet.Client.Mac/BpfDevice.cs
    title: BpfDevice / BpfFraming — /dev/bpf tap on the WAN (exact-BIOCGBLEN reads, 18-byte bpf_hdr, own-tx visibility) + frame builders/parsers and next-hop resolution
  - id: pf-nat
    resource: src/IdNet.Core/Net/PfNat.cs
    title: PfNat — the exit-node NAT block
  - id: pf-anchor
    resource: src/IdNet.Core/Net/PfAnchor.cs
    title: PfAnchor — the shared runtime anchor (guard/NAT names under Apple's wildcard, 0600 rule file, load/read-back/verify/flush; the retired DNS anchor is only flushed through it)
  - id: pf-dns
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: PfDnsRedirect — the retired DNS rdr block/plan for com.apple/000.idnet-dns; its Remove() is the legacy flush CleanupRouting runs; EnsurePfEnabled (pfctl -s info probe) is still shared by the guard/NAT roles
  - id: mac-dns-override
    resource: src/IdNet.Core/Net/MacDnsOverride.cs
    title: MacDnsOverride — the ACTIVE network service's DNS override (route/networksetup discovery, the 0600 dns-override.json snapshot, Install/Reapply/Remove, the cache flush)
  - id: mac-resolver-bind
    resource: src/IdNet.Core/Net/MacResolverBind.cs
    title: MacResolverBind — the loopback :53 bind ladder (127.0.0.1, then 127.0.0.2..127.0.0.9; 127.0.0.53 is mDNSResponder's stub and excluded)
  - id: plan-app-groups
    resource: https://github.com/idchrono/id-network/issues/1
    title: 'macOS: traffic-rule app groups (own exit node + "this device") via socket-owner lookup and a pf-fed local relay'
  - id: plan-termination
    resource: https://github.com/idchrono/id-network/issues/19
    title: 'macOS "this device" for app groups via TUN-pump termination and routing-bypass egress (post-spike re-plan of #1 phase 2)'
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
| utun device, ifconfig/route commands, runtime pf anchors | `IdNet.Core` (`MacTun`, `MacNetConfig`, `PfAnchor`) | pure Darwin glue, unit-tested off-macOS through its command/content builders |
| profiles, `Engine` state machine, stats, CLI, web UI + SPA | `IdNet.Client.Core` | shared byte-for-byte with `idnet-client-linux` |
| the OS seam (`IClientPlatform`) | `IdNet.Client.Core/Platform` | what `Engine` calls instead of the kernel |
| `MacPlatform` + `Program.cs` (usage text, binary name) | `src/IdNet.Client.Mac` | the entire macOS-specific surface |

`ClientHost.RunAsync(args, new ClientHostOptions("idnet-client-mac", Usage, new MacPlatform()))` **is** the program:
one-shot commands, the single-instance socket, service mode, the web UI, signals and shutdown all come from the
shared host.

## The platform layer (`MacPlatform`)

`MacPlatform` implements `IClientPlatform` plus the optional capabilities `IAppSplitTunnel`, `IAppFlowIdentities`,
`IAppLocalEgress` (`App/HostCapabilities.cs`) and `IClientDiagnostics`. The members that shape macOS:

| member | macOS |
|---|---|
| `CreateTun()` | `MacTun` — a `utun` unit on the built-in kernel control socket (see below) |
| `ConfigureInterface` | `ifconfig utunN inet <ip> <netmask>`, `mtu 1400`, `up` (the connected subnet route falls out of the address) |
| `SetupFullTunnel` / `TeardownFullTunnel` | the `/1` default split + a per-server escape route (see below) — runs on every full-tunnel connect (every consumer session is one) |
| `RefreshControlEscape` / `WatchNetworkChanges` | #177 healing pair: re-carve the escape route off the CURRENT physical gateway before every control re-dial (reads `route -n get default` — never the /1-poisoned server lookup; no-op unless a full-tunnel escape stands); `SCNetworkReachability` watch on a background run-loop → raw events, the HOST debounces + force-reconnects (see [full tunnel](../features/exit-routing/full-tunnel.md)). Since #322 each event first calls `ReapplyDnsOverride()` — the DNS override moves to the service that now carries the default route, and the old one gets its servers back — before the host reacts. Since #421 the watch **names its own state in the log**: Info `network watch: SCNetworkReachability scheduled on 0.0.0.0 — a network change re-dials the control link` once the reachability is scheduled, and a Warn carrying the dead-link tail on every path that leaves it without a callback — the `TryStart` catch and the run-loop catch name the exception (`network watch: could not start (<exception type>: <message>) — network changes are noticed only by the dead-link deadline` and `network watch: run loop failed (<exception type>: <message>) — …`), the two scheduling refusals name the refused call (`network watch: SCNetworkReachabilitySetCallback refused — …` and `network watch: SCNetworkReachabilityScheduleWithRunLoop refused — …`) — so the fallback to the 60 s dead-link deadline is visible in `/var/log/idnet-client-mac.err.log` and the web UI's Logs page instead of silent; both frameworks load by their absolute `/System/Library/Frameworks/…` path ([Known pitfalls](#known-pitfalls)) |
| `SetupDnsRedirect` / `TeardownDnsRedirect` / `DnsRedirectUsesSystemResolver` | the **active network service's DNS override** (`MacDnsOverride`, `true` for `DnsRedirectUsesSystemResolver`): while a forwarding session runs (since [#352](https://github.com/idchrono/id-network/issues/352) DNS egress is fixed, so every non-exit session is one), the resolver holds loopback `:53` (`MacResolverBind`) and the service's server list points at it, snapshotted to `dns-override.json` and restored on teardown; no `/etc/pf.conf` write, no pf rule (see below). `SetupDnsRedirectWithPlainEscape` is the same install — the plain-escape pf pair is retired with the `rdr` |
| `ExitNodeUnsupported` | **null — supported**: `SetupExitNodeNat` loads the `PfNat` rules into `com.apple/000.idnet-nat` (overlay space NATed out the WAN + ip forwarding on) — see [macOS exit-node NAT](../features/exit-routing/pf-nat.md) |
| `LocalExitUnsupported` / `SetupLocalExitBase` / `AddDirectRoute` / `AddTunnelRoute` | null — per-destination host routes (domain rules, target "this device" = LOCAL base); `AddTunnelSubnet` throws `PlatformNotSupportedException` (advertised LAN subnets are per-IP on macOS in v1) |
| `IAppSplitTunnel` | `AppSplitUnsupported` null, `Inventory` = `MacAppInventory`, `AppRoutesProvider` stored for the flow resolver ([app groups](#app-groups-app-identity-and-the-local-relay)) |
| `IAppFlowIdentities` | `AppFor(flow)` — the socket-owner lookup names the flow's app; the routing table's `app` rows decide its node ([#283](https://github.com/idchrono/id-network/issues/283)); `AppExitNodesUnsupported` null |
| `AppLocalUnsupported` / `AppPaths` / `NormalizeAppId` | `AppLocalPendingReason` ("this device for app groups on macOS is awaiting verification on macOS 26") / true / the real path of a `/…` id |
| `IAppLocalEgress` | `InstallAppDirect` / `RemoveAppDirect` / `Reflect` — the userspace `MacLocalRelay` (terminated TCP flows + UDP/ICMP over one raw-BPF egress; installs **no pf rule**; implemented; not reached while `AppLocalUnsupported` is set) |
| `CleanupRouting()` | flushes the `/1` defaults, flushes the exit-NAT anchor and the **retired** `com.apple/000.idnet-dns` anchor — never the leak-guard anchor (#319: the `cleanup-routing` verb lifts it through `CleanupLeakGuardDebris` → `PfLeakGuard.Remove` unless `--keep-leak-guard`, and `uninstall-service` does too), strips any **pre-#254** marker block plus a **stale** app-direct pair an older run left, restores a killed session's DNS servers from `dns-override.json` (then deletes it), and clears the per-destination host/provider routes a killed run left |
| `RoutingProbe` (doctor) | the server escape route must leave through a physical interface; an app-direct pf block is **expected never** — a surviving pair is a stale run ("run cleanup-routing", `MacProbe.AppDirectVerdict`) |
| `LeakGuardProbe` (doctor) | reads the live kernel, not a file (#254): `pfctl -s info` (pf status) + `pfctl -sr` (the main ruleset's stock `anchor "com.apple/*"` attachment) + `pfctl -a com.apple/000.idnet -s rules` (the anchor's rules), judged by `MacProbe.ParseGuard`; an unattached anchor is inert, and a host `/etc/pf.conf` syntax error is appended as host state — never a guard verdict |

Refusals are **by name**, not silent no-ops: the reason strings reach `/api/state.platform` (`exitNodeReason`,
`localExitReason`, `appLocalReason`, …), so the shared SPA can explain itself instead of silently doing nothing. This is
the one place the shared UI has to know which binary it is talking to, and it asks rather than assumes. `networkReset` /
`networkResetReason` follow the same rule (#337): the Diagnostics → Network settings card renders only where the drains
can actually run — a root client (the launchd service or `sudo`), whose card runs the shared `NetworkReset.Run`
(routing/DNS, leak guard, the exit-node pf NAT, then the leftover probe) behind `cleanup-routing`'s own sequence —
while an unprivileged client answers false with `network settings reset needs root — run the client as its service or
with sudo`, so no teardown the system would refuse is ever offered.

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
  looping back into the tunnel. The routing table's local rows (the leading `local` run in `routing.json`,
  plan [#283](https://github.com/idchrono/id-network/issues/283)) become LAN bypass routes out the physical gateway,
  **except** CIDRs already covered by a directly-connected physical subnet: their connected route already beats the
  `/1` split by prefix length, and adding a gateway route for it on macOS 27 replaced the connected route with a
  self-referential one (the gateway resolved through the route being replaced — "Network is unreachable" / "No route
  to host" for the LAN, DNS and the server escape). The physical-interface scan shared by this filter and the leak
  guard's LAN allow-list (`MacProbe.IsPhysicalLanInterface`) excludes `utun*` by name too: macOS reports utun units as
  `NetworkInterfaceType.Unknown` and their point-to-point mask reads as `100.0.0.0/8`, so the mesh TUN must never be
  treated as a LAN subnet. Teardown removes the escape route, the non-direct bypasses and the
  two /1 defaults without deleting a directly-connected subnet route; `cleanup-routing`
  (crash recovery) flushes the /1 defaults. Without that escape route a full-tunnel client cuts itself off from its
  own server within a minute of NAT/conntrack expiry — which is why setup refuses rather than installs it anyway
  (below).
- **The escape goes FIRST (#177)** — `route add -host <server_ip> <gw>` precedes the two `/1` adds in
  `FullTunnelCommands`; installing the split before its escape left a window where the client's own control traffic
  rode the tunnel (FM2), and teardown+re-install did not close it on a moved network. Healing continues at runtime:
  `MacNetworkMonitor` (SCNetworkReachability on 0.0.0.0, dedicated run-loop thread; since #421 it names its own state
  in the log — Info `network watch: SCNetworkReachability scheduled on 0.0.0.0 — a network change re-dials the control
  link` once scheduled, Warn with the dead-link tail on every path that leaves it without a callback — the
  `TryStart` and run-loop catches naming the exception (`network watch: could not start (…)`,
  `network watch: run loop failed (…)`), the two scheduling refusals naming the refused call
  (`…SCNetworkReachabilitySetCallback refused…`, `…SCNetworkReachabilityScheduleWithRunLoop refused…`)) → debounced
  `Engine.ForceReconnect` → before every re-dial `RefreshControlEscape` re-reads the physical gateway from
  `route -n get default` — the `/1` split never touches the real default route, while `route -n get -inet <server>`
  is answered by the utun under it — and converges delete-then-add. Never throws, never re-adds after teardown.
- Because the escape route needs the **resolved server IP** and the **physical gateway**, and the /1 routes need
  the **overlay IP** as gateway, `MacPlatform.SetupFullTunnel` refuses (before touching the kernel) when any of
  them is missing — including an unresolvable physical gateway (`ResolveGateway` returned null); the engine keeps
  the tunnel up without full-tunnel routing and logs it. The other values are passed in `TunnelRouting`, captured
  at connect and at teardown.

## DNS (resolver on loopback:53, the active service's DNS pointed at it)

The shared engine runs a local resolver (`DnsServer` on `127.0.0.1:15353`, `Engine.LocalDnsPort`) that answers
`*.idnet` from the live mesh peers. What happens to every other name is **FIXED**
([#352](https://github.com/idchrono/id-network/issues/352)): every non-exit session forwards foreign names out this
machine's own connection through **this device's detected DNS servers** — the `system` chain alias alone, expanded at
connect into plain :53 forwarders (ordered failover, no plaintext fallback to an OS resolver of our own choosing;
[client DNS egress](../features/system-dns/client-dns-modes.md)) — and the redirect below is **always armed** for the
session (it used to be the `dns-forwarding` mode's opt-in; the `system` state survives only as the engine-internal
exit-role force and degrade target). macOS has no iptables. Since [#322](https://github.com/idchrono/id-network/issues/322) the
redirect is the shape Windows uses — **the system resolver is pointed at us** — because that is the only thing
mDNSResponder obeys: it resolves through the active network service's DNS servers, not through loopback, so the old pf
`rdr` (even an attached one) never saw ordinary lookups ([pf-dns-redirect](../features/system-dns/pf-dns-redirect.md)):

  - **The resolver holds loopback `:53`.** A network service's DNS list has no per-server port — apps always ask
    `<server>:53` — so `Engine.EnsureLocalDns` binds the session resolver at `MacResolverBind`'s first free address:
    `127.0.0.1:53`, then `127.0.0.2`..`127.0.0.9:53`. All of 127/8 reaches `lo0` on macOS, so no alias is created;
    `127.0.0.53` is mDNSResponder's own stub and is never a candidate. All nine held → no DNS is changed and the session
    degrades with `loopback :53 is taken on every alias — tried: …`.
  - **The ACTIVE network service is pointed at the bound address.** `MacDnsOverride` maps the default route's interface
    (`route -n get default`) to its enabled service (`networksetup -listnetworkserviceorder`) — no default route, no
    service: nothing to override — snapshots that service's `networksetup -getdnsservers` answer (the "There aren't any
    DNS Servers set…" sentence records an empty list, restored as the tool's `Empty`), writes
    `{services:[{name, previous:[…]}]}` to a 0600 **`dns-override.json`** in the client state dir **before** the first
    change, then one `networksetup -setdnsservers "<service>" <address>` and a best-effort cache flush
    (`dscacheutil -flushcache`, `killall -HUP mDNSResponder`). Only the active service is touched; another VPN's scoped
    resolver or a per-interface setting is left alone. A failed set restores the service and keeps the state file for
    `cleanup-routing`; a recorded previous list always wins over a live re-read, and a lone `127.0.0.1..9` list with no
    record (a crash plus a lost state file) is recorded as empty, so "restore" can never point DNS at the dead resolver.
  - **It follows the network.** `WatchNetworkChanges` runs `ReapplyDnsOverride()` before each host event: the new active
    service is snapshotted and pointed at the resolver, the service that lost the default route gets its own servers
    back, and `dns-override.json` ends up listing exactly the services currently overridden (offline → all restored and
    the file deleted).
  - **It is proven through the system resolver, not assumed.** After the apply, `Engine.ProveSystemDnsRedirect` resolves
    fresh `idnet-probe-<16 hex>.idnet` names (the resolver's own zone, forwarded by every forwarding resolver; #495 —
    each name gets a 250 ms attempt window and a new one is re-issued across the 2 s budget) through
    `Dns.GetHostAddressesAsync` — mDNSResponder, not this process's
    socket — and requires the session resolver to **count** one (`DnsServer.Counters.Queries`) within 2 s; NXDOMAIN,
    REFUSED and a forwarded answer all count. A miss restores the previous servers **at once**, records the layer word
    `system DNS does not reach the session resolver (…)` and degrades the session to `system` (`observationActive: false`,
    the layer in `observationInertReason`, the `domain` rows say they are inert) — no install retry, because the override
    was installed and the OS still answered elsewhere. The plain-forwarder source-port escape is gone with the `rdr`: a plain
    entry dials its configured address directly and the OS resolver override never sees it.
  - **Restore.** Disconnect (`TeardownDnsRedirect` → `MacDnsOverride.Remove`) sets every recorded service back to its
    saved list by name, flushes and deletes `dns-override.json`; `cleanup-routing` does the same for a killed session and
    also flushes the retired `com.apple/000.idnet-dns` anchor (see [the pf blocks](#the-pf-blocks)).

  The chain's `system` entry is expanded from the real servers before the override exists, and `DetectSystemDns` serves
  the recorded snapshot while `dns-override.json` yields any recorded server (its own loopback markers filtered from a
  live read), so the chain can never dial the resolver it expands into. The client writes no `/etc/resolver` file and no
  `/etc/pf.conf` rule; browser-internal DoH (Chrome/Firefox) bypasses any OS-level redirect and is a known,
  non-interceptable limitation.

## The pf blocks

Since #254 pf carries runtime **anchors**, all children of the stock `anchor "com.apple/*"` wildcard the system
`/etc/pf.conf` already attaches, plus one cleanup-only marker pair. Since [#322](https://github.com/idchrono/id-network/issues/322)
**two** anchors are installed by a session — the leak guard and the exit node's NAT — and the DNS one is retired:
its anchor is only flushed, never loaded, so an older build's redirect does not outlive the upgrade. The install paths
never write or reload the host's file; `Remove` (explicit Disconnect / `cleanup-routing`) flushes the anchor, strips a
**pre-#254** marker block once and then READS THE ANCHOR BACK, reporting whether the block is truly gone ([#349](https://github.com/idchrono/id-network/issues/349) — `Remove()` is `bool`: gone for sure vs the OS may still hold; an unverified removal is never a silent restoration, see [leak-guard](../features/exit-routing/leak-guard.md)). pf is enabled through the shared `PfDnsRedirect.EnsurePfEnabled()` (the guard and NAT
roles still need it; the DNS override does not):

| block | anchor (legacy markers) | when | content |
|---|---|---|---|
| `PfLeakGuard` | `com.apple/000.idnet` (`# idnet leak guard begin/end`) | a full-tunnel connect desire — armed at the Connect press | the egress block of [leak-guard](../features/exit-routing/leak-guard.md): INPUT/reply passes, LAN/broadcast/multicast/DHCP/DNS-shaped allows, the `<idnetguard>`/`<idnetguard_doh>` const tables and the catch-all `block drop out quick all` |
| `PfDnsRedirect` | `com.apple/000.idnet-dns` (`# idnet dns redirect begin/end`) | **never installed any more** — cleanup only | the retired pf form of DNS redirection ([macOS override](../features/system-dns/pf-dns-redirect.md#the-retired-pf-form-history)): `Install` loads one `rdr` — plus a leading `no rdr` source-port escape with a plain entry live (#295) — only after an ordered proof, but nothing on the macOS path calls it. `PfDnsRedirect.Remove` is the only caller left, from `CleanupRouting`, and it flushes the anchor before stripping a pre-#254 `/etc/pf.conf` marker pair |
| `PfNat` | `com.apple/000.idnet-nat` (`# idnet exit node begin/end`) | `--exit-node` | `nat on {wan} … from 100.64.0.0/10` + `pass quick` ([pf-nat](../features/exit-routing/pf-nat.md)) |
| `PfAppDirect` | `# idnet app direct begin/end` only | never installed any more — cleanup only | the userspace termination relay (issue #19) needs **no pf rule**; what survives of this block is its marker pair plus `StripBlock`/`Remove`, so a pair an older version wrote (its two halves: a `no rdr` + `rdr on lo0 … -> 127.0.0.1 port <relay>` translation half + a `pass … route-to (lo0 127.0.0.1)` filter half) is stripped by app-mode teardown and `cleanup-routing` byte-for-byte; a surviving pair is a **stale run** the doctor reports, never a live session ([below](#app-groups-app-identity-and-the-local-relay)) |

`PfAnchor` is the one load path for the two installed blocks: each rule block goes verbatim into a unique 0600 file in the client
config directory (created 0700 — `$XDG_CONFIG_HOME/idnet`, else `~/.config/idnet`; every root run pins
`XDG_CONFIG_HOME` to `/var/root/.config`, #453), `pfctl -a <anchor> -f <file>` loads
it, and the kernel is read back with `-s rules` **and** `-s nat` and must contain every signature — guard: the
catch-all deny, the input pass (`pass in quick all`), the loopback pass (`pass out quick on lo0`) and the tunnel pass
when a session has one; NAT: the pool target and the overlay pass source. The signatures deliberately avoid the
destination-CIDR allow rules: pf's ruleset optimizer folds enough overlapping CIDR passes (including the broadcast
allow) into an `<__automatic_…>` table, so a CIDR text signature would vanish from a perfectly loaded anchor. A
missing signature flushes the anchor best-effort and throws. The `000.` prefix sorts each anchor before Apple's own
children (guard, then NAT); an anchor the live main ruleset does not attach is inert, which is why the
doctor reads `pfctl -sr` too — the reason the DNS redirect could never be trusted from the kernel side and was replaced
by the system-resolver override (#322). A reconnect converges
because the anchor load replaces its previous content. The only
file mutation left on this platform is the one-time legacy strip: flush the anchor, remove only that block's own
pre-#254 marker pair, reload `/etc/pf.conf` only when the strip changed it — and if macOS 26 refuses that whole-file
reload, the strip is on disk while the old kernel block survives until reboot.

## App groups (app identity and the local relay)

Routing → Traffic rules → the **app rows** of the one ordered table (plan [#283](https://github.com/idchrono/id-network/issues/283); the
predecessors were per-gateway sections under plan [#119](https://github.com/idchrono/id-network/issues/119) and named "App groups" before that)
work on macOS (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1)) with the Linux cgroup v2 semantics, minus `app → local` for
now. Full mechanics: [full tunnel — macOS owner lookup and the local relay](../features/exit-routing/full-tunnel.md#macos-owner-lookup-and-the-local-relay).

- **App identity.** No cgroups, no `fwmark`, and pf cannot match a process, so the app is named per flow on the packet
  that reached the utun: `MacSocketOwner` reads the kernel PCB list (`net.inet.tcp|udp.pcblist_n`), finds the socket bound
  to the flow's source address and port, and takes its owner pid (`so_e_pid` for a delegated socket, else `so_last_pid` —
  delegation is live on macOS 26.6.2, verified 2026-11-07 under plan [#45](https://github.com/idchrono/id-network/issues/45):
  WebKit helper sockets carry `so_e_pid` = the Safari.app pid, `nsurlsessiond` background transfers leave it 0);
  `proc_pidpath` + `realpath` give the executable, and the **outermost** `.app` on that path gives the bundle id
  (`CFBundleIdentifier`; helpers inside the bundle count as the app). Outside a bundle the real executable path is the id.
  So assignable app ids are bundle ids (`com.google.Chrome`) or absolute paths (`/usr/bin/curl`). Root suffices — no
  entitlement, kext, NetworkExtension or Full Disk Access. The xnu layout the parser cites is proven by **sanitized real
  macOS 26.6.2 dumps** committed under `tests/IdNet.Tests/Fixtures/` (recorded non-root; lengths/kinds/counts/ports
  verbatim, addresses/pids synthetic — `MacSocketOwnerTests`); the delegated `so_e_pid ≠ so_last_pid` entry is not among
  them (an unprivileged setter cannot create one on 26.6.2 — a root re-record stands as a manual check).
- **Picker.** `/api/apps` lists the `.app` bundles of `/Applications`, `/Applications/Utilities`, `/System/Applications`,
  `/System/Applications/Utilities` and `/Users/*/Applications` (`MacAppInventory`; Info.plist as XML or binary via
  `BinaryPlist`). CLI tools are added by path in the "+ add app" modal (`platform.appPaths`); the stored id is the
  symlink-resolved real path, and a missing file is a 400.
- **Node pinning.** `MacPlatform.AppFor` → the shared `AppFlowGatewayResolver` over the owner lookup (owner TTL 30 s,
  `OwnerTtlMs`; per-flow cache; a 50 ms PCB snapshot shared by a burst of new flows). A new IPv4 TCP/UDP flow of an
  assigned app exits through its node; open connections keep theirs. Lookup failures answer "no opinion" with at most one
  warning a minute. On-host verified on macOS 26.6.2 under plan
  [#45](https://github.com/idchrono/id-network/issues/45) (2026-11-07): a CLI tool added by path and a GUI bundle's
  helper flows exit with the pinned node's egress IP, unassigned apps beside the assigned ones keep the rule › target order,
  an open connection keeps its node across a gateway re-assignment, a symlinked path is stored resolved.
- **"This device" — the userspace termination relay, disabled.** The whole path is in the tree (`IAppLocalEgress`, the
  engine's app mode, the `MeshNode` `LocalEgress` sink, `MacLocalRelay`, `LocalTcpFlow`, `BpfDevice`), but
  `AppLocalUnsupported` = `AppLocalPendingReason`
  until the shipped termination design (issue [#19](https://github.com/idchrono/id-network/issues/19)) passes its manual
  acceptance on a macOS 26 host. Meanwhile the UI shows "this device" disabled with
  that reason, `PUT /api/routing` refuses a `local` app assignment, and the engine never starts app mode, so sessions use the
  usual LOCAL / TUN bases. Once enabled, `Reflect` hands each direct-verdict packet to `MacLocalRelay.Handle`, which
  **terminates it in userspace** (nothing is ever written back into the utun; the relay's own injected replies are the only
  writes into the session's TUN):
  - **TCP** flows end in a `LocalTcpFlow`: the app leg is answered locally (own SYN-ACK with a random ISN), the server leg
    is an active open with its own sequence space; data splices both ways, half-close and RST work in both directions, there
    is no retransmission or windowing (the app's stack owns loss recovery).
  - **UDP** and **ICMP echo** are carried per packet (one session per app source port reaching any number of destinations —
    each destination's answer is rebuilt for the app; one echo path keeping the app's ICMP id / sequence by construction);
    replies are synthesized into the utun with **dst = the overlay address** — the only injected destination xnu delivers.
  - **Upstream for all three protocols leaves through one raw-BPF tap on the WAN** (`BpfDevice`), bypassing the routing
    table because the app-mode `/1` split makes `IP_BOUND_IF` sockets `ENETUNREACH` on macOS 26 (measured; #19 spike). The
    kernel forges RSTs for tuples whose socket died; they reach the pump and the daemon's flow state filters them — pf
    cannot suppress them (the `tcp_respond` path bypasses the filter) and is not used. The `BpfDevice` fd closes with the
    relay's `Dispose` (ending the tap loop) — **no BPF descriptor survives teardown**; a crash leaves the process to die.
    **No pf rule is installed for the
    relay at all**; a stale `PfAppDirect` pair an older run left is stripped by teardown / `cleanup-routing` and the doctor
    reports it ("run cleanup-routing"), never as a live session.
  - **The TCP-semantics limitation (plainly):** because the app's `connect()` is answered by the relay's local SYN-ACK,
    **a local `connect()` always succeeds; a refused or unreachable upstream surfaces as a reset (RST) *after* connect, not
    as a connect failure.** TCP options are negotiated per leg; UDP / ICMP fragments, other IP protocols (GRE, ESP …) and
    ICMP other than echo are dropped, counted and warned once a minute.
  - History: the phase-2 write-back design (write the packet back into the utun, `route-to` it onto `lo0`, `rdr` it to a
    local listener, splice over `IP_BOUND_IF` sockets) failed on macOS 26.6.2: xnu drops non-local-destination input
    packets, so no pf shape delivers them, and `IP_BOUND_IF` dies under the `/1` split —
    [#1](https://github.com/idchrono/id-network/issues/1) → [#19](https://github.com/idchrono/id-network/issues/19)
    ([details](../features/exit-routing/full-tunnel.md#macos-owner-lookup-and-the-local-relay)).
- **Row switches** (plan [#283](https://github.com/idchrono/id-network/issues/283)). Only ENABLED rows route:
  `SessionAppRoutes()` (the resolver's `AppRoutesProvider`) and `ConnectAppMode` read `AppRoutes.FromRules(Routing.Rules)`,
  so a disabled app row simply drops out and its app follows the rows below it and the Default. The resolver reads the
  routes per new flow, so after Save a row edit reaches new flows live; open connections keep their node. Domain and ip
  rows hot-swap live too (policy hot swap). Stored as the one `Rules` list (per-row `Enabled`, only `false` written;
  [routing settings](../features/exit-routing/routing-settings.md)).
  The UI is the shared one — the one ordered table with the pinned Direct band and the Default picker
  ([full tunnel](../features/exit-routing/full-tunnel.md#row-switches)).
- **Limits.** IPv4 only; Safari / WebKit flows ARE attributed to their app (the kernel sets `so_e_pid` to the Safari.app
  pid on the WebKit helper's socket — macOS 26.6.2), background downloads (`nsurlsessiond`) are not — they resolve to the
  daemon itself, which matches no user assignment; a
  pid reused within 30 s can misattribute a new flow; a path id for an interpreter covers every script it runs.

## Configuration storage

Identical to the Linux client (the code is the same): `~/.config/idnet/profiles.json` (`0600` — a profile is
credential material: the device's private key, next to the server's public key `ServerPubHex`), plus `stats.json`,
`routing.json` (the one ordered routing table + DNS/transport choices) next to it. **Every root run — the
LaunchDaemon or a `sudo` invocation — uses `/var/root/.config/idnet`** (#453): macOS's stock sudoers keeps `HOME`
(`env_keep += "HOME"`), so before the fix a sudo run resolved the CALLER's `~/.config/idnet` while the daemon read
root's — the install banner named the wrong token file, `uninstall-service --purge-data` deleted the caller's
directory and left the device's private key behind, the one-shot verbs could not find the daemon's token, and every
sudo invocation left a root-owned `idnet.db` in the user's home. `MacPlatform.PinRootConfigHome` (called first thing
in `Program.cs`) pins a root process's `XDG_CONFIG_HOME` to `/var/root/.config` — the one pin that moves
`ConfigPaths`, the instance socket (`ctl.sock`) and the pf temp directory together, whatever `HOME` says. An explicit
`XDG_CONFIG_HOME` (the operator asked for another directory — `sudo XDG_CONFIG_HOME=/path idnet-client-mac …`) still
wins, as does a non-root run: both leave the environment untouched. A profile an earlier (pre-#453) sudo run left in
the caller's `~/.config/idnet` is **never migrated** — it is key material; the start-up Warn
(`MacPlatform.SudoProfileHint`, only when the pin applied) names both directories and carries the copy command
(`sudo cp <caller>/.config/idnet/profiles.json /var/root/.config/idnet/profiles.json`). The help footer states the
rule: `<config dir>` is `/var/root/.config/idnet` for every root run; `XDG_CONFIG_HOME` overrides it. Profiles are
import-only (plan #20): a missing, corrupt or empty profile file loads as
no profile at all — the web UI then offers only "import config" and `POST /api/connect` answers 400 `no profile —
import a config first` — and a blank profile left by an older build (no node key, no host) is dropped on load. The
only hand edit is the display name (`PUT /api/profiles/{id}` with `{name}`); the server address, ports, server key and
identity (`NodeKeyHex`, `ClientId`, `Network`, `DeviceName`) change only by importing a new config. Details:
[Linux desktop client](desktop-client.md#configuration-storage-profilestore).

## The local web API

The shared `ClientWebServer` on **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`,
`--web-token CODE`; token precedence flag > env `IDNET_WEB_TOKEN` > the 0600 token file
`~/.config/idnet/web-token` — `/var/root/.config/idnet/web-token` for every root run (LaunchDaemon or sudo, #453) —
> generated, which is never printed; plan [#73](https://github.com/idchrono/id-network/issues/73), see
[desktop client — Command-line surface](desktop-client.md#command-line-surface)). Bearer token with a `?token=` query fallback for
the SSE stream. **The endpoints and the SPA are the desktop client's, byte-for-byte** — see the
[Linux desktop client doc](desktop-client.md#the-local-web-api-token-gated) for the full contract. The only macOS-visible
differences are in the payloads, not the shape:

- `GET /api/state` carries `platform: {name:"macOS", exitNode:true, localExit:true, apps:true, appExitNodes:true,
  appLocal:false, appLocalReason:"this device for app groups on macOS is awaiting verification on macOS 26", appPaths:true, …}`
- `GET /api/apps` answers the `.app` inventory (`{label, package}` with `package` = bundle id)
- `PUT /api/routing` refuses a `local` app assignment (`“this device” is not available on macOS for app rules — …`) and stores a
  path app id as its real path (`app “/x” does not exist on this Mac` otherwise)

## Service mode (launchd)

```
idnet-client-mac --config /etc/idnet/office.json [--web off]
idnet-client-mac --config 'https://admin.example.com/join/AbC…'       # one-time join link, burned on fetch
```

`--config` (a bare positional argument works too) is the whole setup: on FIRST boot (an empty profile store) it imports
the profile and connects — full
tunnel by default (all of this host's traffic routes through the mesh's advertised exit node). The import is bootstrap-only
([#205](https://github.com/idchrono/id-network/issues/205)): once `profiles.json` holds anything it is authoritative, later
starts skip the re-import (the stored profile stays as it is across restarts and self-updates — #351: one profile per device; a one-time link is burned once)
and reconnect via the store's desired-state restore. On a failed
initial connect it **stays up** — the web UI can import a fresh config (outdated server key, revoked device) and retry without restarting.
The client installs itself: `idnet-client-mac install-service [--join URL|FILE]` (or the one command from
[`INSTALL.md`](../../INSTALL.md)) writes a root **LaunchDaemon** (`/Library/LaunchDaemons/network.idnet.mac.plist`, label
`network.idnet.mac`) with `RunAtLoad` + `KeepAlive` (restart-on-exit, like systemd `Restart=always`),
`ProgramArguments = [idnet-client-mac, --join…]` (the join link becomes `--config` in the daemon's arguments),
`ExitTimeOut 10` (graceful SIGTERM teardown), and console logs to `/var/log/idnet-client-mac.{out,err}.log`. The plist
carries **no admin token** (#211) — the daemon generates its own and persists it 0600 to
`/var/root/.config/idnet/web-token`, which is the path the install output names — and since #453 (root runs are
pinned to that directory) the `sudo` install names the same path (#321: never `err.log`, the banner never prints a
generated token). A re-run updates the
binary in place and never rewrites the plist, and since #304 that flow is
`launchctl bootout system/<label>` → **wait (bounded) for the job to leave launchd's registry** → replace the bytes →
**verified** `launchctl bootstrap system <plist>`: `bootout` is asynchronous, and bootstrapping while the old instance
is still tearing down its pf/route state answers `Bootstrap failed: 5: Input/output error` and leaves the new binary
installed with NO registered job (the incident behind #304). The wait is a poll budget, not a wall clock — 50 probes of
`launchctl print system/<label>` with 200 ms pauses (the count mirrors the same `ExitTimeOutSeconds` constant that
writes the plist's `ExitTimeOut`), each probe carries its own `ProbeTimeout` (10 s), plus one final look — and
`BootstrapVerified` only reports success once that same probe says the job is loaded; anything else is a failure
carrying
`sudo launchctl bootstrap system /Library/LaunchDaemons/network.idnet.mac.plist`. Re-running the **same
version** probes first and says what it found: loaded ⇒ `already up to date (vX) — service is running` with no
launchd write at all; not loaded ⇒ bootstrap + the post-probe ⇒
`already up to date (vX) — service was not loaded; started it`; cannot be brought up ⇒ exit 1 with the manual command
(#304). `--dry-run` names the ensure-start step only when the read-only probe says the job is not loaded. The probe is
the one self-update already uses (`launchctl print system/<label>` exits 0; `KeepAlive=true` makes loaded ==
running) — no second state check. `--exit-node` appends `net.inet.ip.forwarding=1` to `/etc/sysctl.conf` once, under
idnet's #319 mark — a gateway installed before #319 carries that line UNMARKED, and the ownership-gated uninstall
revert keeps an unmarked line, so such a leftover must be removed by hand;
`uninstall-service [--purge-data]` boots it out and removes the plist. Full contract:
[install and update](../features/client-updates/install-service.md).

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
- **Exit-node NAT placement (fixed, macOS 26.6.2, issue [#46](https://github.com/idchrono/id-network/issues/46); superseded by #254)**: `PfNat` used to append its block — `nat` line included — at the END of `/etc/pf.conf`, which in the stock file is after Apple's `anchor "com.apple/*"` filter statement, and pf requires translation rules before filter rules, so `pfctl -f` refused the whole file ("Rules must be in order"). The fix at the time inserted the block before the first top-level filter statement; since **#254** the NAT (and guard) rules are loaded into their own runtime anchors, so the host file's section order no longer constrains us — but the lesson stays: a rule block must keep translation before filtering, and the install reads **both** `pfctl -sn` and `pfctl -sr` back so a silently dropped translation rule cannot pass as armed ([pf-nat](../features/exit-routing/pf-nat.md)). The DNS anchor that once shared this shape is retired (#322, [above](#the-pf-blocks)).
- **Framework imports need the absolute `/System/Library/Frameworks/…` path** (`MacNetworkMonitor`, #421, 2026-12-23):
  dyld resolves a bare leaf name (`SystemConfiguration`, `CoreFoundation`, …) only through `DYLD_LIBRARY_PATH`, the
  working directory and the `/usr/local/lib:/usr/lib` fallback — never through `/System/Library/Frameworks` — so the
  monitor's nine `[DllImport("SystemConfiguration")]` / `[DllImport("CoreFoundation")]` imports threw
  `DllNotFoundException` on its first native call. `TryStart` swallowed it without a log line, so the network-change
  watch silently never started: after every Wi-Fi/Ethernet handover the client fell back to the 60 s dead-link deadline
  and the DNS override stayed on the old service. Every import now names the absolute framework path (the convention
  dotnet/runtime itself uses); CF/SC `Boolean` is `unsigned char` and is marshalled
  `[return: MarshalAs(UnmanagedType.U1)]` (the default 4-byte `bool` read the wrong byte back), and `Context.Version`
  is `nint` — `CFIndex`, a `long` in the C struct. The watch logs its start (Info) and every failure (Warn naming the
  exception and the dead-link fallback), and `MacNetworkMonitorTests` pins the convention —
  `Framework_Imports_Use_Absolute_Paths` on any OS (every `DllImport` name in the assembly is a rooted path or a `lib*`
  leaf dyld's fallback serves; the bare names fail), `TryStart_Off_MacOs_Answers_Null_And_Logs_Why` off macOS (null +
  one Warn starting `network watch: could not start (DllNotFoundException:`) and `Every_Framework_Import_Resolves_On_MacOs`
  on a Mac developer host (`NativeLibrary.Load` + `TryGetExport` per import); the device handover check stays manual —
  there is no macOS CI runner.

## MVP limits

- **Needs root** (creates a utun, edits routes, loads pf anchors — and, on a legacy cleanup, strips a pre-#254 `/etc/pf.conf` block). Run as a root LaunchDaemon, or `sudo`.
- The utun control socket is a **public-but-undocumented** kernel interface (stable 15+ years, used by
  wireguard-go/OpenVPN/ziti) — Apple gives no stability guarantee, so pin and test on the target OS versions
  (Sonoma/Sequoia, Apple Silicon). x64 Macs are not built (`osx-arm64` only).
- This client joins and full-tunnels its own traffic. It can also run as a mesh exit node (`--exit-node`; `ExitNodeUnsupported` is null): the `PfNat` rules NAT
  the overlay space out the WAN in the `com.apple/000.idnet-nat` anchor and ip forwarding is turned on ([pf-nat](../features/exit-routing/pf-nat.md)) —
  no `/etc/pf.conf` write.
- App rows: node pinning only for now; `app → local` is implemented (userspace termination
  relay, issue [#19](https://github.com/idchrono/id-network/issues/19)) and waits for the macOS 26 host acceptance before
  the `AppLocalUnsupported` gate flips.
- No menu-bar status item; management is the web UI.
- The DNS override is installed for every forwarding session — since [#352](https://github.com/idchrono/id-network/issues/352)
  that is every non-exit session, DNS egress being fixed — and restored on
  disconnect, on a failed apply and by `cleanup-routing` from `dns-override.json`. All nine loopback aliases must be free
  for a resolver to exist at `:53` — if they are not, no DNS is changed and the session degrades with the named reason —
  see [DNS](#dns-resolver-on-loopback53-the-active-services-dns-pointed-at-it).
