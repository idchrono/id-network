---
type: Component
title: macOS client (idnet-client-mac)
description: 'macOS client on the shared Client.Core: utun TUN, ifconfig/route routing, runtime pf anchors (leak guard, DNS redirect proven by an ordered pf proof + loopback self-test before use, exit-node NAT; the app-direct pair is cleanup-only), per-app routing by socket-owner lookup, userspace termination relay for "this device", launchd service.'
tags: [macos, client]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-11-25T01:13:07+05:00 }
sources:
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — the DNS redirect is installed only after an ordered pf proof (enabled, main-ruleset anchor points, read-back) and a loopback self-test, degrading with the failing layer named'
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
    title: PfAnchor — the shared runtime anchor (guard/DNS/NAT names under Apple's wildcard, 0600 rule file, load/read-back/verify/flush)
  - id: pf-dns
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: PfDnsRedirect — the DNS rdr block/plan loaded into com.apple/000.idnet-dns, EnsurePfEnabled (pfctl -s info probe)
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
| profiles, `Engine` state machine, stats, access rules, CLI, web UI + SPA | `IdNet.Client.Core` | shared byte-for-byte with `idnet-client-linux` |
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
| `RefreshControlEscape` / `WatchNetworkChanges` | #177 healing pair: re-carve the escape route off the CURRENT physical gateway before every control re-dial (reads `route -n get default` — never the /1-poisoned server lookup; no-op unless a full-tunnel escape stands); `SCNetworkReachability` watch on a background run-loop → raw events, the HOST debounces + force-reconnects (see [full tunnel](../features/exit-routing/full-tunnel.md)) |
| `SetupDnsRedirect` / `TeardownDnsRedirect` | the runtime rdr anchor `com.apple/000.idnet-dns` (`PfDnsRedirect` + `PfAnchor`) — one rdr rule steering apps' loopback-bound DNS to the local resolver; no `/etc/pf.conf` write (see below) |
| `ExitNodeUnsupported` | **null — supported**: `SetupExitNodeNat` loads the `PfNat` rules into `com.apple/000.idnet-nat` (overlay space NATed out the WAN + ip forwarding on) — see [macOS exit-node NAT](../features/exit-routing/pf-nat.md) |
| `LocalExitUnsupported` / `SetupLocalExitBase` / `AddDirectRoute` / `AddTunnelRoute` | null — per-destination host routes (domain rules, target "this device" = LOCAL base); `AddTunnelSubnet` throws `PlatformNotSupportedException` (advertised LAN subnets are per-IP on macOS in v1) |
| `IAppSplitTunnel` | `AppSplitUnsupported` null, `Inventory` = `MacAppInventory`, `AppRoutesProvider` stored for the flow resolver ([app groups](#app-groups-app-identity-and-the-local-relay)) |
| `IAppFlowIdentities` | `AppFor(flow)` — the socket-owner lookup names the flow's app; the routing table's `app` rows decide its node ([#283](https://github.com/idchrono/id-network/issues/283)); `AppExitNodesUnsupported` null |
| `AppLocalUnsupported` / `AppPaths` / `NormalizeAppId` | `AppLocalPendingReason` ("this device for app groups on macOS is awaiting verification on macOS 26") / true / the real path of a `/…` id |
| `IAppLocalEgress` | `InstallAppDirect` / `RemoveAppDirect` / `Reflect` — the userspace `MacLocalRelay` (terminated TCP flows + UDP/ICMP over one raw-BPF egress; installs **no pf rule**; implemented; not reached while `AppLocalUnsupported` is set) |
| `CleanupRouting()` | flushes the `/1` defaults, flushes the pf anchors (leak guard, DNS redirect, exit NAT) and strips any **pre-#254** marker block plus a **stale** app-direct pair an older run left, the per-destination host routes and provider routes a killed run left |
| `RoutingProbe` (doctor) | the server escape route must leave through a physical interface; an app-direct pf block is **expected never** — a surviving pair is a stale run ("run cleanup-routing", `MacProbe.AppDirectVerdict`) |
| `LeakGuardProbe` (doctor) | reads the live kernel, not a file (#254): `pfctl -s info` (pf status) + `pfctl -sr` (the main ruleset's stock `anchor "com.apple/*"` attachment) + `pfctl -a com.apple/000.idnet -s rules` (the anchor's rules), judged by `MacProbe.ParseGuard`; an unattached anchor is inert, and a host `/etc/pf.conf` syntax error is appended as host state — never a guard verdict |

Refusals are **by name**, not silent no-ops: the reason strings reach `/api/state.platform` (`exitNodeReason`,
`localExitReason`, `appLocalReason`, …), so the shared SPA can explain itself instead of silently doing nothing. This is
the one place the shared UI has to know which binary it is talking to, and it asks rather than assumes.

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
  plan [#283](https://github.com/idchrono/id-network/issues/283)) become LAN bypass routes out the physical gateway. Teardown removes the escape route, the bypasses and the two /1 defaults; `cleanup-routing`
  (crash recovery) flushes the /1 defaults. Without that escape route a full-tunnel client cuts itself off from its
  own server within a minute of NAT/conntrack expiry — which is why setup refuses rather than installs it anyway
  (below).
- **The escape goes FIRST (#177)** — `route add -host <server_ip> <gw>` precedes the two `/1` adds in
  `FullTunnelCommands`; installing the split before its escape left a window where the client's own control traffic
  rode the tunnel (FM2), and teardown+re-install did not close it on a moved network. Healing continues at runtime:
  `MacNetworkMonitor` (SCNetworkReachability on 0.0.0.0, dedicated run-loop thread) → debounced
  `Engine.ForceReconnect` → before every re-dial `RefreshControlEscape` re-reads the physical gateway from
  `route -n get default` — the `/1` split never touches the real default route, while `route -n get -inet <server>`
  is answered by the utun under it — and converges delete-then-add. Never throws, never re-adds after teardown.
- Because the escape route needs the **resolved server IP** and the **physical gateway**, and the /1 routes need
  the **overlay IP** as gateway, `MacPlatform.SetupFullTunnel` refuses (before touching the kernel) when any of
  them is missing — including an unresolvable physical gateway (`ResolveGateway` returned null); the engine keeps
  the tunnel up without full-tunnel routing and logs it. The other values are passed in `TunnelRouting`, captured
  at connect and at teardown.

## DNS (pf rdr anchor)

The shared engine runs a local resolver (`DnsServer` on `127.0.0.1:15353`, `Engine.LocalDnsPort`) that answers
`*.idnet` from the live mesh peers. What happens to every other name is the machine-wide
[client DNS mode](../features/system-dns/client-dns-modes.md):

- **`system` (default)** — the resolver stays zone-only and the host's DNS is untouched; `*.idnet` answers only if
  you query the loopback resolver directly.
- **`dns-forwarding`** — the resolver forwards foreign names out of this machine's own connection (pinned DoH entries
  provider, no plain-UDP fallback), and macOS has no iptables, so the client loads one `rdr` into the runtime pf
  anchor **`com.apple/000.idnet-dns`** (`PfDnsRedirect` + `PfAnchor`) — the pf twin of the Linux `IDNETDNS` chain —
  to point apps' DNS at it. The host's `/etc/pf.conf` is never written or reloaded:

```
rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
```

  One `rdr` captures every loopback-bound DNS query (apps asking the OS stub resolver — macOS always fronts DNS with
  mDNSResponder at `127.0.0.53`) and redirects it to the local resolver, with no resolv.conf surgery (mDNSResponder
  regenerates that file on network churn; a pf rule survives it). The install is proven, not assumed: `pfctl -s info` must
  report `Status: Enabled`, the live main ruleset (`pfctl -s rules`) must attach both stock `com.apple/*` anchor points
  (`rdr-anchor` and `anchor`), the anchor read-back (`pfctl -sn`) must show the redirect target (`-> 127.0.0.1 port
  <localPort>`) and `127.0.0.0/8`, and — the behavioural proof (#312) — a fresh
  `idnet-probe-<16 hex>.invalid` query sent from an ephemeral source port to `127.0.0.53:53` must be **counted** by the
  session resolver within ~1 s. The first three prove the kernel stored a rule; the last proves it translates something.
  Any missing proof stops the install with that layer named (`pf disabled: …`, `main ruleset has no com.apple anchor
  point — …`, the #254 read-back failure, `loopback redirect inert (self-test not seen) — …`), the session degrades to
  `system` and reports `observationActive: false` with the layer in `observationInertReason`; `domain` rows then say they
  are inert instead of silently doing nothing. Loop avoidance needs no clause at all now: the
  resolver sends nothing to udp/53 (its only egress is DoH on 443), so nothing of ours can match the rule and loop
  back, so the rule needs no sender exclusion and works on any host — UNLESS the list carries a plain entry, in which
  case the block gains a leading `no rdr on lo0 … from any port 53500:53515 …` escape ahead of the `rdr` (translation
  rules are first-match-wins; Darwin's pf has no `!` port negation, and the negated form it replaced was a `syntax error`
  that made the whole anchor load fail — #295,
  [pf-dns-redirect](../features/system-dns/pf-dns-redirect.md)). Every dns-forwarding failure degrades the session to
  `system` with a loud log line. The anchor is flushed on disconnect and by `cleanup-routing`; any pre-#254 marker
  block in `/etc/pf.conf` is stripped there too. The client writes no `/etc/resolver` file; the pf anchor is the only
  DNS redirection. If a host proves the pf layers but ordinary lookups still bypass them, the next step is the documented
  Windows-style SystemConfiguration fallback (resolver on `127.0.0.1:53`, the service's DNS servers pointed at it) —
  decided in #312, **not implemented**; browser-internal DoH (Chrome/Firefox) bypasses any OS-level redirect and is a
  known limitation.

## The pf blocks

Since #254 pf carries three runtime **anchors**, all children of the stock `anchor "com.apple/*"` wildcard the system
`/etc/pf.conf` already attaches, plus one cleanup-only marker pair. The install paths never write or reload the host's
file; `Remove` (explicit Disconnect / `cleanup-routing`) flushes the anchor and strips a **pre-#254** marker block once.
pf is enabled through the shared `PfDnsRedirect.EnsurePfEnabled()`:

| block | anchor (legacy markers) | when | content |
|---|---|---|---|
| `PfLeakGuard` | `com.apple/000.idnet` (`# idnet leak guard begin/end`) | a full-tunnel connect desire — armed at the Connect press | the egress block of [leak-guard](../features/exit-routing/leak-guard.md): INPUT/reply passes, LAN/broadcast/multicast/DHCP/DNS-shaped allows, the `<idnetguard>`/`<idnetguard_doh>` const tables and the catch-all `block drop out quick all` |
| `PfDnsRedirect` | `com.apple/000.idnet-dns` (`# idnet dns redirect begin/end`) | DNS mode `dns-forwarding` | one `rdr` — plus a leading `no rdr` source-port escape with a plain entry live, never a negated `rdr` ([DNS](#dns-pf-rdr-anchor), #295); installed only after the ordered proof (pf enabled, live main ruleset's anchor points, anchor read-back) plus the Engine's loopback self-test (#312) |
| `PfNat` | `com.apple/000.idnet-nat` (`# idnet exit node begin/end`) | `--exit-node` | `nat on {wan} … from 100.64.0.0/10` + `pass quick` ([pf-nat](../features/exit-routing/pf-nat.md)) |
| `PfAppDirect` | `# idnet app direct begin/end` only | never installed any more — cleanup only | the userspace termination relay (issue #19) needs **no pf rule**; what survives of this block is its marker pair plus `StripBlock`/`Remove`, so a pair an older version wrote (its two halves: a `no rdr` + `rdr on lo0 … -> 127.0.0.1 port <relay>` translation half + a `pass … route-to (lo0 127.0.0.1)` filter half) is stripped by app-mode teardown and `cleanup-routing` byte-for-byte; a surviving pair is a **stale run** the doctor reports, never a live session ([below](#app-groups-app-identity-and-the-local-relay)) |

`PfAnchor` is the one load path for all three: each rule block goes verbatim into a unique 0600 file in the client
config directory (created 0700 — `$XDG_CONFIG_HOME/idnet`, else `~/.config/idnet`), `pfctl -a <anchor> -f <file>` loads
it, and the kernel is read back with `-s rules` **and** `-s nat` and must contain every signature — guard: the
catch-all deny, the broadcast allow and the tunnel pass when a session has one; DNS: the redirect target, the loopback
destination and the plain source-port escape when configured; NAT: the pool target and the overlay pass source. A
missing signature flushes the anchor best-effort and throws. The `000.` prefix sorts each anchor before Apple's own
children (guard first, then DNS, then NAT); an anchor the live main ruleset does not attach is inert, which is why the
doctor reads `pfctl -sr` too, and since #312 the DNS install refuses to load at all when the live main ruleset does not
carry the stock `com.apple/*` anchor points — a loaded anchor proves nothing if nothing reaches it. A reconnect converges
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
credential material: the device's private key, next to the server's public key `ServerPubHex`), plus `stats.json`, `access-rules.json`,
`routing.json` (the one ordered routing table + DNS/transport choices) next to it. On a root launchd run that
is `/var/root/.config/idnet`. Profiles are import-only (plan #20): a missing, corrupt or empty profile file loads as
no profile at all — the web UI then offers only "import config" and `POST /api/connect` answers 400 `no profile —
import a config first` — and a blank profile left by an older build (no node key, no host) is dropped on load. The
only hand edit is the display name (`PUT /api/profiles/{id}` with `{name}`); the server address, ports, server key and
identity (`NodeKeyHex`, `ClientId`, `Network`, `DeviceName`) change only by importing a new config. Details:
[Linux desktop client](desktop-client.md#configuration-storage-profilestore).

## The local web API

The shared `ClientWebServer` on **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`,
`--web-token CODE`; token precedence flag > env `IDNET_WEB_TOKEN` > the 0600 token file
`~/.config/idnet/web-token` — `/var/root/.config/idnet/web-token` for the root LaunchDaemon — > generated, which is
never printed; plan [#73](https://github.com/idchrono/id-network/issues/73), see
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
starts skip the re-import (a deleted profile stays deleted across restarts and self-updates, a one-time link is burned once)
and reconnect via the store's desired-state restore. On a failed
initial connect it **stays up** — the web UI can import a fresh config (outdated server key, revoked device) and retry without restarting.
The client installs itself: `idnet-client-mac install-service [--join URL|FILE]` (or the one command from the server's
`/downloads/` page) writes a root **LaunchDaemon** (`/Library/LaunchDaemons/network.idnet.mac.plist`, label
`network.idnet.mac`) with `RunAtLoad` + `KeepAlive` (restart-on-exit, like systemd `Restart=always`),
`ProgramArguments = [idnet-client-mac, --join…]` (the join link becomes `--config` in the daemon's arguments),
`ExitTimeOut 10` (graceful SIGTERM teardown), and console logs to `/var/log/idnet-client-mac.{out,err}.log`. The plist
carries **no admin token** (#211) — the token comes from the daemon's own state/console log. A re-run updates the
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
running) — no second state check. `--exit-node` appends `net.inet.ip.forwarding=1` to `/etc/sysctl.conf` once;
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
- **Exit-node NAT placement (fixed, macOS 26.6.2, issue [#46](https://github.com/idchrono/id-network/issues/46); superseded by #254)**: `PfNat` used to append its block — `nat` line included — at the END of `/etc/pf.conf`, which in the stock file is after Apple's `anchor "com.apple/*"` filter statement, and pf requires translation rules before filter rules, so `pfctl -f` refused the whole file ("Rules must be in order"). The fix at the time inserted the block before the first top-level filter statement; since **#254** the NAT (and DNS, and guard) rules are loaded into their own runtime anchors, so the host file's section order no longer constrains us — but the lesson stays: a rule block must keep translation before filtering, and the install reads **both** `pfctl -sn` and `pfctl -sr` back so a silently dropped translation rule cannot pass as armed ([pf-nat](../features/exit-routing/pf-nat.md)).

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
- The pf DNS redirect is installed only while the DNS mode is `dns-forwarding` (its anchor is flushed on degrade/disconnect); no host-shape restriction remains — see [DNS](#dns-pf-rdr-anchor).
