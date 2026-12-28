---
type: Component
title: OpenWrt client (idnet-client-openwrt)
description: 'The OpenWrt router client on the shared Client.Core: the router joins the mesh as an ordinary member and full-tunnels its home LAN (MASQUERADE to its own overlay IP + a FORWARD leak guard for IPv4 and IPv6), operator dnsmasq upstreams (https-dns-proxy''s loopback ports included) → session resolver → WAN resolvers, procd/UCI service lifecycle, a hybrid LuCI app (native overview/service, SPA iframe deep pages) over a CORS origin allowlist, musl self-contained publish (aarch64-only) and the openwrt-arm64 release-manifest key.'
tags: [client, openwrt, router, luci, procd, uci, musl, gateway, leak-guard, dns]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2026-12-28T17:32:00+05:00 }
---

# Purpose

The OpenWrt client (`idnet-client-openwrt`, `src/IdNet.Client.OpenWrt`) is the idnet mesh client for OpenWrt
routers — the `idnet-client-linux` analogue on the shared `IdNet.Client.Core` ([architecture](../core/architecture.md)).
The router joins the mesh as an **ordinary member** and acts as a **full-tunnel gateway for its home LAN**: LAN
devices without a client egress through the mesh exit selected by the ONE rules table
([full tunnel](../features/exit-routing/full-tunnel.md)), with the desktop kill-switch promise extended to
**forwarded** traffic (the [FORWARD leak guard](../features/exit-routing/leak-guard.md#openwrt-the-forward-guard)).

Everything above the operating system is shared: `ClientHost` + `DesktopApp` + `Engine` + CLI + the SPA web UI.
This project is only the OpenWrt layer behind the `IClientPlatform` seam — `OpenWrtPlatform` (TUN, routing, DNS,
service, self-update restart), `OpenWrtGateway` (LAN MASQUERADE + FORWARD guard), `OpenWrtDns` / `OpenWrtSystemDns`
(the dnsmasq chain + operator-upstream and WAN resolver detection) and `OpenWrtService` (the procd/UCI renderers). Wire, crypto and
persisted shapes are untouched; the only release-side change is the additive `openwrt-arm64` manifest platform key
(arm64-only dropped the x64 publish).

**Target:** OpenWrt **24.10+** (mature firewall4/nftables) on **powerful aarch64** hardware only — ≥256 MB
RAM, flash/extroot for the ~100 MB install. No x86_64 (the bootstrap refuses one explicitly), no MIPS,
no small-flash targets, no older OpenWrt (the installer refuses with an actionable message before any host state
changes). Published self-contained single-file for `linux-musl-arm64` only — the `linux-musl-x64`
publish is dropped, future releases only: the x64 assets already published on GitHub releases and in server download dirs stay
as they are, but a musl-x64 runtime no longer resolves a platform key (the `no-artifact` state), so an
existing x64 install stops receiving updates. musl SQLite rides the existing `SQLitePCLRaw.bundle_e_sqlite3`
(`SourceGear.sqlite3` ships `linux-musl-*` runtimes — no provider fallback). Workstation GC is pinned in the
csproj (the router has even less RAM to spare than a desktop).

Advertised LAN subnets are NOT revived. The router MASQUERADEs LAN→TUN traffic to its **own
overlay IP**, so replies return to the router and un-NAT back to the LAN client — no wire change, no subnet
advertisement, and mesh→LAN reachability is not a product surface.

# Interface

The shared operator verbs, unchanged (`run` — the Linux per-app systemd user-scope helper — is not offered):
`--config '<join-link>'`, `install-service`, `uninstall-service`, `status`, `connect`, `disconnect`, `doctor`,
`cleanup-routing`, `--web [PORT]` / `--web off` / `--web-host HOST`.

| artefact | path | owner |
|---|---|---|
| binary | `/usr/bin/idnet-client-openwrt` (`OpenWrtService.DefaultPrefix` + `InstalledBinaryName`) | `install-service` |
| procd init | `/etc/init.d/idnet` | `install-service` (never rewritten on update) |
| UCI lifecycle config | `/etc/config/idnet` — `enabled`, `web_host`, optional first-boot `join` | `install-service` writes once; the operator/LuCI edits |
| fw4 zone | `/etc/config/firewall` — zone `idnet` (`device 'idnet+'`, `input REJECT`, `output ACCEPT`, `forward REJECT`) + named forwarding `idnet_lan` (`src=<LAN zone>`, `dest=idnet`); no `masq`, no `mtu_fix`, no `idnet → lan` | `connect` (`SetupFullTunnel` / `SetupLocalExitBase` → `EnsureFirewallZone`) ensures it; `uninstall-service` removes it |
| bundle extraction | `/opt/idnet/.bundle` (`DOTNET_BUNDLE_EXTRACT_BASE_DIR`, flash — never tmpfs) | the init script |
| state dir | `<config dir>` (root: `/root/.config/idnet`) — profile, `routing.json`, `idnet.db`, `web-token` (0600), the DNS/offload snapshots | the shared stores |

UCI owns **only the service lifecycle** — the profile, transport and rules table keep their existing single
stores (`routing.json` unchanged); UCI never restates them, and the web token lives in the 0600 `web-token`
file, never in UCI. The fw4 zone lives in OpenWrt's own `/etc/config/firewall`, not in `/etc/config/idnet`:
a persistent UCI zone that survives fw4 reloads, reboots and LuCI edits, inert while no `idnet*` device exists.

# The LAN gateway (`OpenWrtGateway`)

The policy routing is **reused verbatim** from `IdNet.Core/Net/NetConfig.cs` — table 200, `ip rule` prio 96
(LAN bypass) / 99 (fwmark escape → main) / 100 (catch-all → tunnel table). Policy routing applies to routed
packets, so LAN→WAN forwarding already enters the TUN; `ip-full` (iproute2) is a dependency because busybox
`ip` lacks full `ip rule` fwmark/table support. `OpenWrtGateway` adds only the local halves, via `iptables-nft`
in **named idnet chains** that coexist with fw4's own table for **survival** only — fw4 flushes only its
`inet fw4` table on reload, so idnet's chains and NAT survive a `/etc/init.d/firewall reload`. Coexistence is
not a verdict: fw4's `inet fw4 forward` is a separate base chain on the same netfilter hook, and an accept ends
only its own base chain, so idnet's tunnel ACCEPT cannot outvote fw4's `handle_reject` — the TUN is registered
with fw4 as a UCI **zone `idnet`** (`device 'idnet+'`) plus a `lan → idnet` forwarding:

- **fw4 zone `idnet`** — a persistent zone in `/etc/config/firewall` plus the named forwarding `idnet_lan`
  (`src=<the zone whose network lists lan>`, `dest=idnet`). `EnsureFirewallZone` captures `uci show firewall`
  (bounded) and runs the pure `FirewallZonePlan`: no zone named `idnet` → create it (`device 'idnet+'`,
  `input REJECT` — the verdict mesh-originated packets to the router got with no zone — `output ACCEPT` for the
  router's own tunnel traffic, `forward REJECT` against idnet→idnet transit; no `masq` — IDNETMASQ stays — and
  no `mtu_fix`); the LAN zone with no forwarding from it into `idnet` → add `idnet_lan`; anything planned ends
  with `uci commit firewall` and `/etc/init.d/firewall reload`. An existing zone or forwarding is never
  rewritten (operator edits survive), and there is no `idnet → lan` forwarding. With no LAN zone and no
  forwarding into `idnet` at all it throws with the `uci` recipe to add the forwarding by hand; once the zone
  and a LAN forwarding stand the plan is empty, so a reconnect commits and reloads nothing.
  `EnsureFirewallZone` runs FIRST in `SetupFullTunnel` and `SetupLocalExitBase` (local-exit mode too), before
  any routing, so a failure throws with nothing to tear down. The zone opens no LAN→WAN path — the guard's
  DROP stands. Disconnect, the procd stop hook and `cleanup-routing` leave the zone alone: it is configuration,
  inert while no `idnet*` device exists; only `uninstall-service` removes it.
- **LAN truth** — the ONE LAN-side subnet list of the OpenWrt session, captured once per session by
  `OpenWrtGateway.CaptureLanTruth`: the subnets of the router's interfaces that are UP, not loopback or a
  .NET-recognised tunnel, whose name does not start with `idnet` (the mesh TUN — .NET reports a Linux TUN as
  `Unknown`, so the name check is the only thing that catches it) and that are not a WAN device, merged with
  the configured `LocalSubnets` rows (the router's LANs first, `MergeLanCidrs` dedupes in order). The WAN
  devices come from the kernel's own answer — `WanDevices` takes the name following `dev` on EVERY line of
  `ip -4 route show default` / `ip -6 route show default` (a multipath answer's `nexthop` lines included, so a
  multi-WAN router's secondary WAN is excluded too; fw4 zone names are operator-defined and would miss them).
  A failed default-route capture Warns (naming the command) and the session keeps today's behaviour for that
  session: the truth carries NO WAN exclusion and the session's bypass falls back to the configured rows — a
  WAN subnet in the bypass would send traffic for WAN-side hosts (an upstream modem, a CGNAT range) around the
  tunnel. An unreadable interface table falls back to the configured rows, never to "no LAN". The leak guard's
  allow-list is NOT this list — it is built by `DesktopApp.BuildGuardPolicy` with the shared
  `IsPhysicalLanInterface` filter (a separate surface).
- **LAN bypass** — the prio-96 rules are the IPv4 part of the LAN truth (`BypassCidrs` — table 200 and the
  prio-96 slot are IPv4-only), not the configured `routing.json` rows alone: `OpenWrtPlatform` remembers the
  list in `_localSubnets` and `SetupFullTunnel` / `SetupLocalExitBase` compute it once (the configured rows on
  a failed WAN capture), so a router whose LAN is not the seed's `192.168.1.0/24` keeps its LAN out of the
  tunnel instead of routing every LAN packet into table 200 the moment it connects; `TeardownFullTunnel`
  removes what the session remembered (the configured rows when no session ever set it) and the live switch to
  full tunnel (`InstallGlobalTunnelDefault` / `RemoveGlobalTunnelDefault`) carries the same list.
  `SetupFullTunnel` logs `openwrt gateway: LAN bypass <cidrs>` at Info. The truth is sampled at connect: a LAN
  renumbered while connected keeps the old bypass until the next session — the same snapshot semantics the
  MASQUERADE has.
- **MASQUERADE** — nat chain `IDNETMASQ`, hooked into POSTROUTING (check-then-insert at position 1):
  `MasqCommands` installs one `-s <lan-cidr> -o <tun> -j MASQUERADE` per **IPv4** CIDR of the LAN truth (the
  `IsV4` filter — the v6 part of the truth carries no MASQUERADE rule); the live source is the session capture's
  full merged list (`CaptureLanTruth().Cidrs`) passed to `Install`, not `LanCidrs`. MASQUERADE picks the TUN's
  overlay IP, so the exit sees the router as source.
- **FORWARD leak guard** — filter chains `IDNETFWD` (v4) and `IDNETFWD6` (v6), the `ILeakGuard` implementation:
  armed at the Connect desire only when the opt-in is enabled (off by default — OpenWrt keeps
  `LeakGuardAlwaysOn` false, so the Connection settings Leak-guard toggle renders and the FORWARD guard is opt-in
  like the desktops), released only by Disconnect or an off-tunnel target switch. A v6-half failure after the v4
  FORWARD jump was published throws `PartialGuardInstallException` (the wrap, so the arm is kept and
  the Connected edge retries the v6 half); an IPv4 failure stays the plain exception. See
  [leak guard](../features/exit-routing/leak-guard.md#openwrt-the-forward-guard).
- **Flow offload** — fw4 flow offloading bypasses netfilter hooks for offloaded flows, so while the guard is
  armed both UCI toggles (`firewall.@defaults[0].flow_offloading` / `flow_offloading_hw`) are set to 0,
  committed and fw4 reloaded. The operator's values are snapshotted to `<config dir>/openwrt-offload.json`
  BEFORE the disable — through `ServiceFiles.WriteSecretFile` (temp file, flushed, renamed — a crash
  mid-write can never leave a partial snapshot) — persisted so a crashed run is restorable, and restored on
  release; a failed disable Warns ("offloaded flows may bypass the guard") but never fakes the armed state.
  An UNREADABLE snapshot never loops: the arm Warns (naming the one-line re-enable), deletes it,
  re-captures the live toggles and re-saves; the release leaves the toggles as they are, deletes the file and
  Warns the re-enable commands. Accepted trade-off: no
  offload acceleration while the tunnel is the intended path — the kill-switch promise outranks throughput.

Every command string lives in this one ops class, pure and testable NetConfig-style (the builders take data
and return `NetCommand` lists; no host needed), so a later nft-native swap is local. `SetupFullTunnel` re-adds
the catch-all once through `NetConfig.CleanupRouting` when a killed run left the prio-100 slot occupied
("File exists" — the Linux platform's posture). `Remove()` / `RemoveMasq()` are best effort and idempotent
(absent chains read as success); `LeftoversPresent` counts the gateway chains in captured `iptables -S`
listings (the FORWARD chains only in a run allowed to lift the guard, `--keep-leak-guard`).

# DNS chain (`OpenWrtDns` + `OpenWrtSystemDns`)

dnsmasq holds `:53` for the LAN, so the session resolver binds an **alternate loopback address/port** (the
engine's existing bind-fallback ladder) and dnsmasq forwards EVERY query to it through a UCI upstream:

```text
LAN client → dnsmasq (:53) → session resolver (<loopback>#<port>) → idnet. zone answered locally
                                                                  → foreign names → the operator's
                                                                    dnsmasq upstreams (https-dns-proxy
                                                                    included), else the WAN resolvers
```

- **Install** (`SetupDnsRedirect` → `OpenWrtDns.InstallUpstream`): snapshot `dhcp.@dnsmasq[0]`'s `noresolv` +
  `server` list to `<config dir>/openwrt-dns.json` first — through `ServiceFiles.WriteSecretFile` (temp
  file, flushed, renamed — a crash mid-write can never leave a partial snapshot) — then `noresolv=1`, replace
  the server list with the
  single `<resolverAddress>#<port>` upstream (the address/port the resolver ACTUALLY bound — never assumed
  `127.0.0.1:53`), `uci commit dhcp`, restart dnsmasq. An existing snapshot that will not parse (a
  partial write or a power cut) is recaptured from the live dnsmasq config (`RecaptureSnapshot`: stock over a
  stuck idnet redirect, the operator's own section otherwise) and re-saved atomically. A failed install
  restores the snapshot and throws — the
  engine degrades the session to system DNS.
- **Restore** (`TeardownDnsRedirect`, a failed install, `cleanup-routing`): the captured `noresolv` (unset →
  delete) and server list back, commit, restart. The router is never left without upstreams. An UNREADABLE
  snapshot never loops (`RestorePlan`): the live section is read, and idnet's redirect signature
  (`LooksRedirected` — `noresolv='1'` and every server a loopback `address#port`) decides between the stock
  reset (a stuck redirect — the Warn names the re-add) and leaving the operator's own config alone; the file
  is deleted either way.
- **Operator upstreams FIRST, WAN resolvers as the fallback** (`DetectSystemDns` → `OpenWrtSystemDns.Detect`): the
  `system` alias expands first to **the operator's dnsmasq upstreams** — `uci show dhcp.@dnsmasq[0].server`, or the
  persisted `openwrt-dns.json` snapshot when the live section is idnet's own redirect (its live list then holds only
  the resolver's bind, which would loop the chain back at itself; `SelectOperatorUpstreamSource` picks the source —
  `dnsmasq (uci)` / `dnsmasq (snapshot)`). `ParseDnsmasqServers` parses `address#port` and bare `address`
  (dnsmasq's own :53 default) into plain entries that KEEP loopback carrying a NON-default port —
  https-dns-proxy's `127.0.0.1#5053`/`#5054` are the resolvers this router was configured to trust, and the WAN list
  could never express them — while excluding the dnsmasq stub AND the session resolver's own bind (both loopback :53
  here), plus IPv6, `0.0.0.0`, hostnames, garbage and bad ports; deduped in order. A missing/corrupt snapshot over a
  live self-redirect reads as the honest empty list (one debug line) — the caller falls back to the WAN side: the
  servers netifd writes to `/tmp/resolv.conf.auto`, with a `ubus call network.interface.wan status` `dns-server`
  fallback when that file is empty — **never the dnsmasq stub at :53** (that would loop the chain; the fixed-egress
  contract, [client DNS egress](../features/system-dns/client-dns-modes.md)). The WAN parsers filter through
  `DnsForwarderGrammar` exactly like `LinuxSystemDns` (loopback/any/IPv6 out); the grammar's loopback rejection stays
  exactly where hand-written entries are validated. 5 s cache, never throws — every failure reads as the
  honest empty list.
- **Proof through dnsmasq**: `DnsRedirectUsesSystemResolver = true` selects the macOS-style system-path probe —
  fresh `idnet-probe-<16 hex>.idnet` names resolved through dnsmasq (the OS resolver) and counted by the session
  resolver. The probe lives inside the session resolver's own `.idnet` zone because every forwarding resolver must
  forward it: stock OpenWrt dnsmasq (`option boguspriv '1'` + `/usr/share/dnsmasq/rfc6761.conf`) answers `.invalid`
  locally without forwarding, so a `.invalid` probe never reached the session resolver. Each fresh name gets a
  250 ms attempt window and a new one is re-issued until the 2 s budget expires, so the dnsmasq restart window
  (`/etc/init.d/dnsmasq restart` returns before dnsmasq listens) cannot fail the proof. **A miss is not a verdict** —
  proof hysteresis: consecutive misses accumulate inside a 60 s window, and the destructive `RemoveRedirect` + dnsmasq
  restart needs BOTH the count at 3 AND the failure signature — one fresh probe sent STRAIGHT to the session resolver's
  own bind counted within 1 s (the resolver is alive; dnsmasq is what is not forwarding). Anything else retries the
  proof non-destructively — an already-installed redirect is only re-proved, never reinstalled (reinstalling restarts
  dnsmasq, the destructive part the hysteresis exists to bound) — and when the attempts run out with a miss the
  redirect STAYS UP and the session keeps its mode; a signature that reads the resolver's own stall keeps the redirect
  too — that case belongs to the [hang watchdog](../features/observability/hang-watchdog.md) (the process exits and
  procd restarts it), not to a teardown.
- **LAN queries are observed**: they flow through the session resolver, so DNS observation sees them and
  domain rows steer LAN traffic ([exit-node domain routing](../features/exit-routing/exit-node-domain-routing.md)).
- **Network changes**: `WatchNetworkChanges` polls the `/tmp/resolv.conf.auto` fingerprint (15 s) and re-applies
  the dnsmasq upstream when the WAN resolvers move. A dnsmasq restart briefly drops LAN DNS — the accepted
  residual risk.

# Refused by name

The seam's convention — a feature the platform lacks is refused by NAME, never silently no-oped:

- **Exit-node role** — `ExitNodeUnsupported`: "the exit-node role is not available on OpenWrt yet". The router
  is a gateway FOR its LAN, not an exit for the mesh (possible later).
- **Per-app rows** — `AppExitNodesUnsupported`: "per-app rules are not available on OpenWrt — the router cannot
  see LAN devices' apps". `PUT /api/routing` with an app row is refused with that named reason and the SPA
  shows it.

Domain/ip rows, the `Default` target and the `local` action ARE supported (`LocalExitUnsupported = null`):
per-destination local-exit routing reuses `NetConfig`'s dynamic ip-rule management (the LOCAL base's `ip → gateway`
CIDRs ride its prefix rules into the TUN), and the FORWARD guard jumps
to the shared `IDNETCARVE`/`IDNETCARVE6` carve-out chains before its DROP, so DIRECT allows pass.

# Service lifecycle (procd + UCI)

`install-service` copies the binary to `/usr/bin/idnet-client-openwrt`, renders `/etc/init.d/idnet`
(`OpenWrtService.RenderProcdInit`: `START=95`, `STOP=10`, `USE_PROCD=1`, respawn `3600 5 0`, stdout/stderr to
the log) and writes `/etc/config/idnet` once (`enabled=1`, `web_host`, `join`). The init reads the lifecycle
options from UCI at every start (a LuCI edit takes effect on the next restart); the web port is baked at
install time (UCI carries no port; `--web off` renders `--web off`). It exports
`DOTNET_BUNDLE_EXTRACT_BASE_DIR=/opt/idnet/.bundle` so the ~100 MB single-file self-extraction lands on flash,
not tmpfs. A first boot with `join` set and no profile passes `--config` once; the binary scrubs the UCI option
after the import consumes the token (`ScrubBootstrapArgs`).

- **Update in place** is the same command re-run — the installed binary's `--version` is compared
  (`AppVersion.Compare`): older refuses unless `--force`, equal takes the running/ensure-start branch, newer
  stops → atomic replace (`SelfInstall.ReplaceExecutable`) → start → bounded `running` probe. The init and UCI
  are **never rewritten** on update (a hand-pinned `web_host`/`join` survives).
- **Stop hook** — `stop_service()` runs `cleanup-routing --keep-leak-guard`: routing/DNS drain, but the FORWARD
  guard stays (a restart must not fail-open).
- **Uninstall** — stop + disable, drain routing/DNS AND remove the standing guard (uninstall ends the connect
  desire), then delete the fw4 zone `idnet` and its `idnet_lan` forwarding and reload fw4 (`FirewallZoneRemoveCommands`,
  best effort — an absent section reads as success; a failed commit or reload is named with the manual `uci`
  recipe, never reported as removed; `--dry-run` lists the step), delete init + UCI + binary; `--purge-data`
  also deletes the state dir.
- **`IsServiceProcess`** — PPID 1 under procd (a manual shell start never drains a live service's state).
- **Self-update restart** — the shared `UpdateService`/`SelfInstall` pipeline (write-new + chmod 0755 +
  rename-over) with the procd seam: `/etc/init.d/idnet restart` when running as the service (init script present
  + PPID 1), else re-exec the new binary with exactly the args that started this process
  (`OpenWrtPlatform.PlanSelfRestart`, pure and testable) — the relaunch carries the re-exec hand-over (the old
  PID announced in `IDNET_REEXEC_PARENT_PID`, the child waits for this process to exit before it binds the
  single-instance channel). See [client self-update](../features/client-updates/client-self-update.md).

Operator lifecycle the OpenWrt way:

```sh
uci set idnet.main.enabled='1' && uci commit idnet && /etc/init.d/idnet restart
```

# Web UI + the LuCI hybrid

The SPA/API is the shared Kestrel control plane (`ClientWebServer`) on `web_host:8788` — UCI `web_host` is the
LAN bind for LuCI (empty = the binary's loopback default; a non-loopback bind is an explicit operator choice
and the per-run token then matters).

- **CORS origin allowlist** (the one shared-web-surface addition): `IClientPlatform.WebCorsOrigins`
  (default empty on every other platform — the desktop SPAs are same-origin) answers the router's own LuCI
  origins derived from UCI `web_host` (`http://<host>` + `https://<host>`; empty when unset/loopback — a
  loopback bind is not reachable from a LAN browser). `WebOptions.CorsOrigins` carries them into
  `ClientWebServer`: an allowlisted `Origin` gets the matching `Access-Control-Allow-Origin` (+ `Vary: Origin`,
  allowed headers/methods) and a preflight `OPTIONS` answers 204 **before** the per-request Bearer check, which
  never sees OPTIONS. A non-allowlisted Origin gets no CORS headers. The Bearer check itself is unchanged.
- **`luci-app-idnet`** (`packaging/openwrt/luci-app-idnet/`, a separate ipk depending on `luci-base` + the
  client) is a **hybrid**: native LuCI JS views for **Overview** (live `/api/state`, Connect/Disconnect through
  `/api/*` with the Bearer token) and **Service** (UCI `enabled`/`web_host` via rpcd `uci`), while **Advanced
  UI** embeds the existing SPA in an iframe (`http://<web_host>:8788/?token=…` — the SPA's own boot path; one UI
  logic, no second rules UI outside `@idnet/ui`).
- **The Overview refreshes in place**: LuCI calls a view's `render()` once per page load and mounts what
  it returns, so the Overview never re-renders itself — one `refresh()` re-reads `/api/state` and rewrites the
  five value cells, registered once per page load as the 5 s poll, and Connect and Disconnect call it right
  after their request, so the State row reads the new state as soon as the button re-enables (`/api/connect`
  answers before the session is up: usually `connecting`, the poll moves it on within 5 s). The older
  handlers rebuilt the page into a detached node (`dom.content` with one argument puts nothing on screen) and
  added one poll per press. `OpenWrtPackagingTests.Luci_Views_Render_Once_And_Poll_Once` pins the pattern
  statically — there is no runtime harness for LuCI's `view`/`rpc`/`ui`/`poll`/`dom`.
- **Token access** — the rpcd plugin `/usr/libexec/rpcd/idnet` exposes `token` (the 0600 `web-token` file +
  `web_host`) and `restart` under a **root-only ACL** (`luci-app-idnet.json`); the token is never exposed to a
  non-root LuCI session and never lives in UCI.

# Build, release, distribution

The OpenWrt artifact rides the SAME release pipeline and feed mechanism as every other client — no special
channel, no hardcoded downloads root in packaging (the feed move applies to it like every client):

- **`scripts/build.sh`** — `publish_openwrt` cross-compiles `linux-musl-arm64` from any host
  (self-contained single-file, compression as today, native musl deps embedded); built by default,
  `--no-openwrt` skips. `--release` canonical name: `idnet-client-openwrt-arm64`, with an `openwrt-arm64`
  entry in `.release-stamp` — the x64 RID/name/key is gone with the arm64-only publish).
- **Release integration** — `idnet-client-openwrt-arm64` rides the `openwrt-arm64` manifest key (existing platforms
  keep their canonical bytes; old clients ignore the unknown key). The server's `ReleasePublisher` whitelist that
  carried it for the server's own `/downloads/` catalog was removed with that catalog.
  The official GitHub Release manifest
  (`tools/IdNet.ReleaseManifest`'s canonical release table) carries the OpenWrt platform key — the table
  lists `openwrt-arm64` only; the
  `openwrt-x64` row is retired: no release carries the artifact, so the row is skipped with a warning on every
  release (the skip-with-warning loop stays for genuinely missing canonical platforms; a complete
  directory is warning-free). `UpdateService.LinuxRidFor` selects the key from OS architecture
  + the runtime identifier: a `linux-musl-arm64` runtime → `openwrt-arm64`, a `linux-musl-x64` runtime → no
  artifact (null — never guess one), glibc → the unchanged `linux-*` desktop keys; `FileNameForRid` maps the
  arm64 key to its canonical artifact name and throws for the old `openwrt-x64` one. See the
  [official update feed](../features/client-updates/official-update-feed.md) — the router's only update source,
  like every client's.
- **`install-openwrt.sh`** — the primary bootstrap is the static GitHub Release script `install/install-openwrt.sh`
  (linked from [`INSTALL.md`](../../INSTALL.md):
  `curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh`): it
  reads `releases/latest/download/manifest.json`, selects `openwrt-arm64` only and refuses an x86_64 router
  explicitly ("x86_64 targets are no longer published, arm64 only" — the `openwrt-x64` mapping is retired,
  mirroring the retired server-rendered template's refusal), refuses non-OpenWrt / < 24.10 hosts with actionable messages,
  verifies root + `ip-full` (iproute2, not busybox) + `iptables-nft`
  (nft backend) + `/dev/net/tun` + `ca-bundle` + `libstdcpp6`/`libgcc1` (the .NET musl apphost's C++ runtime — OpenWrt
  ships `libgcc_s.so.1` in `/lib` and `libstdc++.so.6` in `/usr/lib`, so each is probed in both and only the missing
  package is named) BEFORE any download or host state change (absolute probes carry the test-only `IDNET_INSTALL_TEST_ROOT` seam), downloads,
  SHA-256-verifies and hands over to the binary's own `install-service "$@"` (flags after `sh -s --`). Re-running it
  is the supported update path. The server-rendered twin (`GET /downloads/install-openwrt.sh?base=…`,
  `InstallerScripts.RenderOpenWrt`) was removed with the server's downloads;
  [packaging/openwrt/README.md](../../../packaging/openwrt/README.md) also documents the manual ipk path
- **ipk packaging** (`packaging/openwrt/`) — manual `opkg install ./file.ipk` artifacts, **no opkg feed
  hosting**: the client Makefile depends `kmod-tun, ip-full, iptables-nft, kmod-nft-nat, ca-bundle` (the exact
  kmod closure resolved by opkg per target) plus `libstdcpp6, libgcc1`; the procd init is written by
  `install-service` at runtime, not packaged. `luci-app-idnet` is a separate ipk. See
  [packaging/openwrt/README.md](../../packaging/openwrt/README.md).

# Crash recovery / cleanup-routing

`CleanupRouting` drains the reused `NetConfig` routing (incl. the carve-out chains), the LAN MASQUERADE, the
dnsmasq snapshot restore and the per-destination route leftovers (`LocalExitRouter` / `DohProviderRoutes` /
`DirectEndpointRoutes`). The FORWARD guard is **not** lifted by the automatic drain (a standing connect
desire owns it); only the manual `cleanup-routing` removes it (unless `--keep-leak-guard`).
`RoutingLeftoversPresent` probes the reused routing markers, the gateway chains, the dnsmasq snapshot and the offload snapshot (guard-gated);
`NetworkResetUnavailableReason` names root when unprivileged (the Diagnostics → Network settings reset gate). The offload snapshot (`openwrt-offload.json`) and the DNS snapshot (`openwrt-dns.json`) persist under the
state dir so a crashed run's changes are restorable — both written through `ServiceFiles.WriteSecretFile`
(temp file, flushed, renamed, so a partial file can never exist); an absent snapshot means idnet owns
nothing, and an UNREADABLE one gets the explicit recovery of the install/restore sections above instead of a
loop (the file is cleared, so the leftovers probe and Network reset stop reporting it).

# Dependencies

- `IdNet.Client.Core` (the whole shared stack) + `IdNet.Storage` (the `idnet.db` log store; opening it is never
  fatal — a missing musl native fires the ring-only fallback warning and the client keeps running).
- `IdNet.Core`: `LinuxTun` (`/dev/net/tun`, kmod-tun), `NetConfig` policy routing + carve chains,
  `DnsForwarderGrammar`, `SelfInstall`/`SelfRestart`, `ProcessRunner` (bounded host commands).
- Host: OpenWrt 24.10+, `ip-full`, `iptables-nft` (+ `kmod-nft-nat`), `kmod-tun`, `ca-bundle`, `libstdcpp6`,
  `libgcc1`; root for everything that touches host state.

# Known limitations / residual risks

- **No IPv6 tunneling** — the mesh stays IPv4-only; the guard blocks forwarded v6 to WAN while armed
  (link-local, multicast and configured v6 LAN prefixes pass; LAN-local v6 unaffected). The v6 half is skipped
  when ip6tables is absent.
- **dnsmasq restarts briefly drop LAN DNS** (UCI changes, network-change re-apply) — the accepted residual risk; the
  redirect proof re-issues fresh `.idnet` probes across its 2 s budget, but a restart window longer than that misses
  the proof — and a miss alone no longer degrades: the hysteresis keeps the redirect installed and retries the proof
  on the next apply, leaving the session unproven (observation off until the proof lands; reconnect to retry).
- **No offload acceleration while the guard stands** — the kill-switch promise outranks throughput.
- **~100 MB install + runtime RAM** — the declared hardware floor (≥256 MB RAM, flash/extroot); the installer
  refuses unsupported targets.
- **x86_64 routers are no longer targeted** — the publish is arm64-only: the bootstrap refuses an x86_64
  router explicitly, and an existing x64 install stops receiving updates (the client records `no-artifact`); the
  x64 assets already published stay as they are (future releases only, decided with the user).
- **No per-device (MAC/IP) rules** and no exit-node role — refused by name / out of scope v1.
- **Other LAN-side zones (guest, IoT) get no tunnel path** — the client creates only the `lan → idnet`
  forwarding (plus creates the zone if absent); another zone stays offline while the guard is armed, as today.
  Add the forwarding by hand if that zone should ride the tunnel:
  ```sh
  uci add firewall forwarding && uci set firewall.@forwarding[-1].src='<zone>' && uci set firewall.@forwarding[-1].dest='idnet'
  uci commit firewall && /etc/init.d/firewall reload
  ```
  To replace the single `lan → idnet` forwarding instead (this cuts the LAN off the tunnel), run
  `uci set firewall.idnet_lan.src=<zone>`; prefer adding a forwarding above. An existing forwarding
  is never rewritten; `idnet → lan` stays absent and the zone carries no masquerade (IDNETMASQ stays).
- **Multi-WAN setups that keep default routes outside the main table** (e.g. mwan3) can leave a secondary
  WAN's subnet in the LAN truth, so traffic addressed to that subnet goes direct around the tunnel —
  it only concerns that subnet's own hosts, and an operator can still steer it with a `routing.json` row.
- **`uci commit firewall` also commits the operator's staged firewall changes** — the same behaviour as the
  offload toggle; the zone plan is empty once the zone and the forwarding exist, so it happens at most once
  per install.
- The router's own host-originated egress is not OUTPUT-guarded: the guard lives in FORWARD (the LAN's
  forwarded traffic); the host's own packets ride the same policy routing into the tunnel while connected.

# Tests

Off-host command-string and renderer pins (NetConfig-style, no router needed): `OpenWrtGatewayTests`,
`OpenWrtDnsTests`, `OpenWrtSystemDnsTests`, `OpenWrtServiceTests`, `OpenWrtPlatformTests`,
`OpenWrtReleaseTests` (the additive manifest goldens — canonical bytes unchanged for existing platforms),
`OpenWrtPackagingTests` (the static pin over the LuCI views — every `dom.content()` call takes a node and
children, no view re-renders itself, `overview.js` registers exactly one poll),
`ClientWebCorsTests` (the allowlist boundary) and the additive `DesktopWebApiTests` cases (the `OpenWrtInstallerTests`
and `ReleasePublisherTests` classes are gone with their subjects). Device/integration cases (reboot, fw4
reload, offload, LuCI) follow the specification's acceptance criteria.
