---
type: Domain
title: Full tunnel (the only connection shape)
description: Every desktop connection is a full tunnel (or an exit-node-role session) — the rule order is the ONE routing rule table (app/domain/ip rows, first enabled match wins, local rows lead, the Default catches the rest), with the per-platform mechanics that carry an app's gateway.
tags: [client, tunnel, routing, gateway, linux, android, macos, windows, openwrt]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-12-25T11:18:04Z }
sources:
  - id: spec-451
    resource: https://github.com/idchrono/id-network/issues/451
    title: 'Linux: app mode aborts the full-tunnel setup on hosts without a usable ip6tables — skip its IPv6 half like the leak guard does'
  - id: spec-407
    resource: https://github.com/idchrono/id-network/issues/407
    title: 'Windows: the network monitor busy-spins a CPU core on every client — rewrite on NotifyRouteChange2 callbacks with CancelMibChangeNotify2'
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt): full-tunnel gateway for the home LAN — the one rules table steers the LAN''s forwarded traffic too; app rows and the exit-node role refused by name'
  - id: issue-370-slot-ceiling
    resource: https://github.com/idchrono/id-network/issues/370
    title: 'Traffic rules: raise Linux per-app exit-node slots 8 → 15 and surface the slot limit — advisory band + runtime overflow banner'
  - id: issue-368-traffic-rules-bands
    resource: https://github.com/idchrono/id-network/issues/368
    title: 'Traffic rules: group exit-node and block rows into labeled bands, like Direct'
  - id: issue-366-text-mode
    resource: https://github.com/idchrono/id-network/issues/366
    title: 'Traffic rules: text mode — edit the routing table as grouped plain text'
  - id: issue-358-local-network-card-retirement
    resource: https://github.com/idchrono/id-network/issues/358
    title: 'Remove the Local network card from the Traffic page — the rules table inherits its next-connect signal'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — the session-shape settings at connect are transport alone; DNS egress is fixed and re-applied at every connect'
  - id: issue-317
    resource: https://github.com/idchrono/id-network/issues/317
    title: 'Routing: stay authoritative on a routing.json write failure, refuse "this device" over block rows, normalize table words'
  - id: issue-165
    resource: https://github.com/idchrono/id-network/issues/165
    title: 'Client web UI: retire the "full tunnel" mode wording left by the routing-mode removal'
  - id: issue-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics — the walk gains an optional IRouteWalkRecorder (null on the packet path), MeshNode.ExplainRoute predicts with it, MeshNode.ArmFlowTap observes one flow''s real verdict, Engine.KernelLocalReason names the kernel carve'
  - id: issue-297
    resource: https://github.com/idchrono/id-network/issues/297
    title: 'A block row''s refusal must reset a SYN_SENT socket, not blackhole it — the TCP refusal RST acknowledges the SYN (ack = the SYN''s seq + 1)'
  - id: refusal
    resource: src/IdNet.Client.Core/Tunnel/EgressRefusal.cs
    title: TryBuild / ReplyTo — the 40-byte IPv4/TCP RST+ACK (seq = the request's ack; ack = the SYN's seq + 1 for a SYN, 0 for an established segment) + ICMP admin-prohibited refusal answers
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: issue-181
    resource: https://github.com/idchrono/id-network/issues/181
    title: 'Linux exit-node role: the role is a process-wide flag (--exit-node / IDNET_EXIT_NODE → DesktopApp.ExitNode), /api/state gains exitNat, desire-restore reconnects in both role directions, port-forwards ride exit sessions, the SPA gates Traffic/DNS + hides the picker off the role, doctor exit-nat, deploy --exit-node'
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: 'escape-before-`/1` macOS install order; OS network-change monitors + escape refresh before every control re-dial (the healing section)'
  - id: spec-161
    resource: https://github.com/idchrono/id-network/issues/161
    title: 'Internet filter (RETIRED by #283 — a block row is the refusal now): the veto semantics (RST / admin-prohibited, never LAN/mesh/DNS) block rows keep'
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
  - id: issue-148
    resource: https://github.com/idchrono/id-network/issues/148
    title: 'Service start never runs cleanup-routing despite docs; stale prio-100 rule degrades a new session to guard-on-no-tunnel'
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: plan-101-connection-dedupe
    resource: https://github.com/idchrono/id-network/issues/101
    title: 'Client web UI: Connection screen renders facts once — the ExitNodeSetting mirror defers to the exported heroExitLine rule, so an explicit target is named by the hero sentence + the bar control only'
  - id: plan-102-ui-copy-dedupe
    resource: https://github.com/idchrono/id-network/issues/102
    title: 'Client web UI: repeated section hints, double card titles and duplicated name columns (dedupe pass)'
  - id: plan-ui-audit-fixes
    resource: https://github.com/idchrono/id-network/issues/92
    title: 'Web UI audit fixes: the exit-node target named once (hero #hero-exit vs the card #gateway-status), the two group header rows consolidated into GroupHeaderRowBase'
  - id: plan-119-static-sections
    resource: https://github.com/idchrono/id-network/issues/119
    title: 'Static exit-node groups — HISTORY: the named group entities were retired and one static section per exit node replaced them; #283 flattened the sections into the one ordered table'
  - id: ui-table
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx
    title: The one ordered table editor — labeled bands (the pinned Direct band, one band per contiguous exit-node run, a Block band — #368; every band folds behind its head chevron — ephemeral pick, the #368 extension), row editors + move/switch/delete, Default picker, check box, Save bar, the slot-ceiling advisory band + runtime overflow banner + per-row "no port slot" marker (#370)
  - id: plan-macos-phase1-verify
    resource: https://github.com/idchrono/id-network/issues/45
    title: 'macOS app groups phase 1: finish on-host verification and commit real pcblist_n fixtures'
  - id: plan-macos-termination
    resource: https://github.com/idchrono/id-network/issues/19
    title: 'macOS "this device" for app groups via TUN-pump termination and routing-bypass egress (post-spike re-plan of #1 phase 2)'
  - id: plan-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/71
    title: 'Client UX 1/4: eliminate silent-state traps (Capture save, import burn, hero profile, deep link, bare start, cleanup-routing, update badge)'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: plan-macos
    resource: https://github.com/idchrono/id-network/issues/1
    title: 'macOS: traffic-rule app groups (own exit node + "this device") via socket-owner lookup and a pf-fed local relay'
  - id: mac-platform
    resource: src/IdNet.Client.Mac/MacPlatform.cs
    title: MacPlatform — IAppSplitTunnel / IAppFlowIdentities / IAppLocalEgress, AppLocalPendingReason, OwnerTtlMs 30 s, NormalizeAppId (real path), InstallAppDirect / RemoveAppDirect / Reflect, CleanupRouting, RoutingProbe
  - id: mac-owner
    resource: src/IdNet.Client.Mac/MacSocketOwner.cs
    title: MacSocketOwner — net.inet.{tcp,udp}.pcblist_n parser (ParsePcbList), OwnerPid (50 ms snapshot reuse), AppsOf / AppIdForExecutable (outermost .app → bundle id, else real path)
  - id: mac-inventory
    resource: src/IdNet.Client.Mac/MacAppInventory.cs
    title: MacAppInventory — .app bundles in the Applications folders (XML or binary Info.plist via BinaryPlist)
  - id: pf-app-direct
    resource: src/IdNet.Core/Net/PfAppDirect.cs
    title: PfAppDirect — the cleanup-only marker-pair remnant (StripBlock / Remove of a stale block; nothing installs it — the relay needs no pf rule)
  - id: mac-relay
    resource: src/IdNet.Client.Mac/MacLocalRelay.cs
    title: MacLocalRelay — Handle (Consumed / Dropped), the TCP flow table of LocalTcpFlow cores, UDP sessions per source port, ICMP echo, one IUpstreamEgress (BpfUpstreamEgress), drop counters
  - id: mac-tcp-flow
    resource: src/IdNet.Client.Mac/LocalTcpFlow.cs
    title: LocalTcpFlow — the userspace TCP core of one direct flow (app-leg termination + server-leg active open, two sequence spaces, own-ISN SYN-ACK, RST filtering by flow state)
  - id: mac-bpf
    resource: src/IdNet.Client.Mac/BpfDevice.cs
    title: BpfDevice — /dev/bpf tap on the WAN (BIOCSETIF, exact-BIOCGBLEN reads, 18-byte bpf_hdr, own-tx visibility); BpfFraming builds/parses the frames + resolves the next hop
  - id: mac-probe
    resource: src/IdNet.Core/Net/MacProbe.cs
    title: HasAppDirectBlock / AppDirectVerdict — the doctor reads any app-direct pf block as a stale run ("run cleanup-routing"); none is ok
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: The one ordered Rules list + Default (seed row, MergeRules validation, lenient ReadRules, retired keys) + the compiled Policy hot swap
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: ConnectAppsOnlyVpn / AppsOnlyVpn, ConnectAppMode, SessionAppRoutes, /api/state platform.appsReason / appExitNodes / appExitNodesReason / appExitNodeSlots / appLocal / appLocalReason / appPaths + top-level appSlotOverflow (#370)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: RulesApply => !ExitNode — every non-exit-node session applies the rules
  - id: caps
    resource: src/IdNet.Client.Core/App/HostCapabilities.cs
    title: 'AppRoutes (TunnelApps → node id or "", LocalApps), IAppSplitTunnel.AppRoutesProvider, IAppFlowGateways (kernel echo: node or null), IAppLocalEgress'
  - id: membership
    resource: src/IdNet.Client.Core/App/AppVpnMembership.cs
    title: Android tunnel membership — Allowed (apps-only tunnel) or Disallowed ("this device" apps), never both
  - id: resolver
    resource: src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs
    title: Per-flow app identity (Android 10+ uid, macOS pid) — owner → app ids → the first app a table row names; flow cache 8 192 (UDP 2 min / TCP 30 min idle), owner cache DefaultOwnerTtlMs 10 min (macOS 30 s)
  - id: platform-seam
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: AppExitNodesUnsupported (default reason), AppLocalUnsupported / AppPaths / NormalizeAppId (defaults null / false / unchanged)
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: Options.RouteFor / RouteDefault / DomainsFor / RouteRefuse — the ONE table walk in PickExitPeer (kernel echo, first live gateway, block refuses, tail last), fragment affinity; Options.PacketAppFor / KernelRouteFor; Options.LocalEgress / the live LocalEgress property, LocalGatewayId, PickEgressPeer / RowEgress, the reflected counter
  - id: flow
    resource: src/IdNet.Core/Protocol/IpPacket.cs
    title: IpV4.TryFlow (allocation-free IPv4 TCP/UDP 5-tuple → FlowKey) and TryFragment
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: missingDefault ctor parameter — the engine passes null (a missing default is auto); noCarveOuts (app mode tracks the effective default only)
  - id: rt
    resource: src/IdNet.Core/Net/NetConfig.cs
    title: Linux ip rule slots 96 / 97 / 98 (masked tunnel-app rule, "this device" rules), app marks 0x4945 | slot << 16 and 0x4946, SNAT port-range slots, cleanup-routing drains
  - id: linux
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: app mode in both bases, IAppFlowGateways (source port → node), the "this device" rule kept in sync
  - id: slots
    resource: src/IdNet.Client.Linux/AppGatewaySlots.cs
    title: Slot table — slots 1–15 per distinct node, sticky, oldest-freed reuse, a sixteenth node → slot 0; the slotless ids ride the snapshot (OverflowNodes, #370)
  - id: watcher
    resource: src/IdNet.Client.Linux/LinuxAppScopeWatcher.cs
    title: scope → mark diff (a gateway change on an app remarks the scope), ≤ 5 s safety rescan
  - id: linux-ops
    resource: src/IdNet.Client.Linux/LinuxRoutingOps.cs
    title: InstallAppTunnelDefault = LAN bypass 96 + masked app rule 97; InstallAppLocalRule / AddAppLocalSubnet / RemoveAppLocalSubnet
  - id: probe
    resource: src/IdNet.Core/Net/LinuxProbe.cs
    title: Doctor rule parsing — tunnel-app rule at 97, the "this device" rule at 98
  - id: host
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: Linux AppRoutesProvider = SessionAppRoutes, the "app groups:" connect note, AppsUnsupported
  - id: droid-host
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: Android VpnMembershipProvider = AppVpnMembership.For(AppsOnlyVpn, SessionAppRoutes) + AppRoutesProvider for the owner lookup
  - id: droid-platform
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: Establish bakes Allowed (AddAllowedApplication) or Disallowed (AddDisallowedApplication) packages; IAppFlowIdentities on API 29+ (GetConnectionOwnerUid); AppExitNodesUnsupported below Android 10
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing — rules wholesale replace + default tri-state (HostApps refusals, normalized app ids); retired keys answered 400 BY NAME; POST /api/routing/check dry run
  - id: api-tunnel
    resource: src/IdNet.Client.Core/Web/Api/TunnelApi.cs
    title: the tunnel area's routes — state, connect, disconnect and the gateways listing (the live-select route left with #347)
  - id: cli-rules
    resource: src/IdNet.Client.Core/Cli/RulesCommand.cs
    title: the rules CLI — list/add/move/enable/disable/remove/default/test on the one table
  - id: ui-picker
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodeSetting.tsx
    title: Full-tunnel target picker (auto / nodes / this device) — the Connection settings card's "Exit node" line — persisting the table Default, applying at the next connect (#347), static next-connect ApplyBadge
  - id: ui-traffic-rules
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx
    title: Routing → Traffic rules sub-tab — ONE Save / Discard bar, the unmatched-traffic line (UnmatchedTargetLine), App rules above Domain rules, one hint
  - id: ui-add-app
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AddAppModal.tsx
    title: '"+ add app" modal — PINNED to the section that opened it (plan #119), search over the inventory minus the apps assigned to ANY section, the "add by path" row with platform.appPaths'
  - id: ui-save
    resource: src/IdNet.Client.Core/Web/ui/src/App.tsx
    title: one Save bar — the table PUTs { rules, default? }; capture keeps its add-only PUT
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: isTrafficDirty / isAppsPartDirty, activeAppSections, tunnelApps, trafficSavedMessage, unmatchedTarget / unmatchedTargetLabel, localTargetOffered, capacityVerdict (#370), reconnectReasons / RECONNECT_REASON_LABEL
  - id: ui-inert
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/routingInert.ts
    title: 'the only inert-host hint: platform.localExit === false'
  - id: tests
    resource: tests/IdNet.Tests/FullTunnelEngineTests.cs
    title: The full-tunnel matrix (target auto/node/local, Android per-app tunnel + the no-tunnel-app fallback to the full-tunnel base, exit-node sessions, session app routes, the flow-hook gate) — plus RoutingSettingsTests, DesktopWebApiTests, AppFlowGatewayPickTests, AppFlowFragmentAffinityTests, AppGatewaySlotsTests, Linux*Tests, AppVpnMembershipTests, AppFlowGatewayResolverTests, app-groups / traffic-switches UI tests
  - id: plan-74-dedupe-hints
    resource: https://github.com/idchrono/id-network/issues/74
    title: "Connection Advanced fold + exit-node picker in the connect bar, one page-level #routing-inert banner + visible Save reason, single App-rules apply badge, all-draft unsaved guard, canonical Gateway-option labels"
---

# Purpose

How this machine routes its traffic while connected is not a choice: **every desktop connection is a full tunnel** —
internet traffic rides the mesh to an exit node, shaped by **one ordered routing rule table** (app, domain and ip rows,
first match wins, local rows lead) with everything unmatched going to one explicit target — the table `Default`. The only other session shape is the **exit-node role**,
which forwards its peers' traffic instead of routing its own and ignores this host's stored routing. The table and the
target live in [routing.json](routing-settings.md) and are edited in the shared web UI (Routing → Traffic rules, plus
the connect bar's "Exit node" target) on every client (Linux, macOS, Windows, Android, OpenWrt).

History: plan route-mode-selector (archived) introduced a `RouteMode` key with four mutually exclusive modes. Plan
full-tunnel-app-domain-rules removed the two middle ones, the former "apps" and "domains" modes; their app list and domain
rules became part of the single full tunnel, and `RouteMode` shrank to a full/mesh switch. Plan
traffic-rules-app-groups turned the flat app list into named **app groups** — a name plus ONE gateway, like the domain
groups were — and merged the Routing page's Rules and Apps sub-tabs into one **Traffic rules** sub-tab with one Save. Plan
traffic-rules-switches renamed its "App groups" section **App rules**, gave App rules and Domain rules each an on/off switch
and every group its own, and moved the read-only "unmatched traffic →" line to the top of the sub-tab. Plan
[#119](https://github.com/idchrono/id-network/issues/119) then retired the named entities: both tables now show **static
per-exit-node sections** (one per gateway + "this device"), a rule / app simply names its gateway, and the per-group
switches became the `DomainGroupsOff` / `AppGroupsOff` gateway lists. Finally
the mode choice itself was removed from the product: there is nothing to pick anymore, the full tunnel is the only
connection shape and `RouteMode` survives only as a retired routing.json key ([Storage](#storage)). Finally plan
[one-routing-table #283](https://github.com/idchrono/id-network/issues/283) flattened the whole policy into
**ONE ordered table**: the per-gateway domain rules, the app assignments, the [internet filter](https://github.com/idchrono/id-network/issues/161)
and the LAN-bypass subnet list all became rows (`app | domain | ip` × `gateway | local | block`), file order IS the
match priority, and the target became the table's `Default` — sections, off-lists, section switches and the filter's
mode/lists are retired keys ([routing settings](routing-settings.md)).

The rows and the `Default` are stored and persist across every change; the table hot-reloads into a live session row
by row (the compiled policy is swapped in place — see [exit-node domain routing](exit-node-domain-routing.md#how-it-works)
only for the DNS plumbing, everything else applies on the next packet). Settings that shape the SESSION SHAPE (transport) are read at **connect time**; a live session keeps what it connected with. DNS egress is no longer such a setting — since [#352](https://github.com/idchrono/id-network/issues/352) it is FIXED (every non-exit session forwards foreign names through this device's detected resolver; [client DNS egress](../system-dns/client-dns-modes.md)) and is re-applied at every connect.

# The rule order in Full tunnel

For the internet-bound traffic of a session that is not the exit-node role, **the table order is the policy**: rows are
walked top to bottom, first ENABLED matching row wins, then the `Default` catches everything else. One `MeshNode` walk,
one compiled `RoutePolicy` ([exit-node domain routing](exit-node-domain-routing.md#how-it-works)).

* **`app` rows** match by flow identity (Linux cgroup scope / SNAT source-port slot, Android owner-uid, macOS socket
  owner): `gateway[:node]` → all of that app's internet traffic through that node (while the node is offline its flows
  fall through to the rows below it, then the picked node, then auto); `local` → direct, outside the tunnel;
  one row per app (the store refuses a second). Because app identity beats destination matching, an app row placed
  ABOVE the domain rows wins even where a domain row would match — placement is the operator's edit now, not a fixed layer.
* **`domain` rows** match by the destination's observed DNS name (regex, case-insensitive):
  `gateway` → tunnel via that node; `local` → direct ([local exit node](local-exit-node.md)); `block` → refused.
* **`ip` rows** match by packet destination CIDR: `local` → direct (the LAN bypass — the seed row is
  `ip 192.168.1.0/24 → local`), `block` → refused. An ip row is never `gateway`.
* **`local` rows lead the table** (enforced at save): the kernel carves the direct routes from the leading local run
  before anything else runs, so a local row below a flow row could never win. The web UI pins them in the **Direct** band — and since [#368](https://github.com/idchrono/id-network/issues/368) the table view renders the whole flat order as labeled bands: one band per contiguous section of it (the leading `local` run in the pinned Direct band, a band per exit node, a Block band), derived at render time and display-only — the bands never reorder rows, the order stays the match priority.
* **`block` rows** answer TCP RST / ICMP admin-prohibited and never reach the tunnel; they need a tunnel as `Default`
  (the store law) and they never speak for LAN/mesh space or the DNS forwarders — mesh traffic and name-resolution
  traffic are not judged by destination rows. The TCP refusal acknowledges the SYN it answers — an RST+ACK with
  ack = the SYN's seq + 1 — so a blocked app's new connection is refused immediately instead of hanging in
  `SYN_SENT` (#297; an established segment's refusal keeps the old ack = 0 shape its socket already accepts).
* **Everything unmatched** → the **target**, stored as the table `Default`:

  | `Default` | target | routing base |
  |---|---|---|
  | missing | **auto** — the first available exit-node | TUN-default (catch-all into the tunnel, direct carve-outs for local rows) |
  | a node id | that node | TUN-default |
  | `"local"` | **this device (direct)** | LOCAL-default (direct by default, per-destination into-tunnel routes for gateway rows) |
  | `"block"` | **refused** | nothing leaves (mesh + LAN stay alive) |

Decided before the rows, always: LAN traffic (the leading `ip → local` rows) stays physical and mesh traffic stays in the mesh.
On Linux a `app → local` row still reaches the mesh; on Android it is outside the tunnel and reaches no mesh peer. Exit-node
sessions ignore the whole table.

Pinning a flow to its app's node needs the app's identity on the data path, which packets inside the tunnel do not carry:
Linux encodes the app's node in the SNAT source-port range ([Linux slots](#linux-ip-rule-and-snat-slots)), Android 10+
asks the system which app owns each new flow ([owner lookup](#app-routes-tunnel-membership-and-the-flow-hook)), macOS reads
the socket's owner from the kernel's PCB list ([macOS owner lookup](#macos-owner-lookup-and-the-local-relay)). Only IPv4
TCP/UDP flows carry it: an assigned app's other traffic (ICMP…) enters the tunnel without a node of its own (node rule › picked
node › auto).

```mermaid
flowchart LR
  Q[flow: app + destination] --> W{rows top → bottom,<br/>first enabled match}
  W -->|app row: node X| N["node X (offline: fall to rows below)"]
  W -->|domain row: gateway| T2[tunnel via that node]
  W -->|any row: local| D[direct, outside the tunnel]
  W -->|any row: block| X[refused: TCP RST / ICMP admin-prohibited]
  W -->|no row matched| U["Default: auto / node / this device / block"]
```

## Per platform

A platform that can do only part of the order applies that part:

| | Linux (cgroup v2) | Linux (cgroup v1) | macOS | Windows | Android 10+ | Android 8–9 |
|---|---|---|---|---|---|---|
| App rules — app assignments (`platform.apps`) | ✅ systemd scopes, live edits | — (`appsReason`) | ✅ `.app` bundles + CLI tools by path (`platform.appPaths`), per new flow | — (no app inventory) | ✅ tunnel membership, next connect | ✅ tunnel membership, next connect |
| An app's own exit node (`platform.appExitNodes`) | ✅ SNAT port-range slot | — | ✅ socket-owner (pid) lookup per new flow | — | ✅ owner-uid lookup per new flow | — (`appExitNodesReason`) |
| Assignment gateway "this device" (`platform.appLocal`) | ✅ direct; the mesh stays reachable | — | ⏸ implemented (app mode + the userspace termination relay) but **disabled** — `appLocalReason` until the macOS 26 host acceptance of the shipped termination design passes | — | ✅ outside the tunnel, no mesh | ✅ outside the tunnel, no mesh |
| Domain rules, DNS observation | ✅ | ✅ | ✅ | ✅ | — (`localExitReason`) | — (`localExitReason`) |
| Target "this device (direct)" | ✅ LOCAL base | ✅ LOCAL base | ✅ LOCAL base (app mode: TUN base + local relay) | ✅ LOCAL base | ✅ = only the tunnel apps use the tunnel | ✅ = only the tunnel apps use the tunnel |

- **OpenWrt** ([#380](https://github.com/idchrono/id-network/issues/380), the router as a full-tunnel gateway for
  its home LAN): the domain/ip rows and the `Default` apply to the router's own AND the LAN's forwarded traffic —
  the reused `NetConfig` policy routing carries both into the TUN, and `OpenWrtGateway` MASQUERADEs LAN→TUN to
  the router's own overlay IP (no advertised LAN subnets, #180 stands). `app` rows are refused with the named
  `AppExitNodesUnsupported` reason ("per-app rules are not available on OpenWrt — the router cannot see LAN
  devices' apps") and the exit-node role with `ExitNodeUnsupported`; `local` rows and the per-destination
  carve-outs work (`LocalExitUnsupported = null` — the FORWARD guard jumps to the shared IDNETCARVE chains).
  DNS observation sees LAN queries through the dnsmasq chain, so domain rows steer LAN traffic. See
  [OpenWrt client](../../clients/openwrt-client.md).
- **Linux (cgroup v2)**: `IClientPlatform.AppExitNodesUnsupported` = `AppSplitUnsupported` (null). Every `app → gateway`
  row names its node (an empty gateway is a 400 on save, a dropped row with a Warn on load); `local` is the other app
  target; `block` is **refused at save** by the dedicated gate `IClientPlatform.AppBlockUnsupported` — on this host
  `LinuxPlatform.KernelSplitBlockReason` ("the kernel split carries no per-flow identity, so an app “block” row cannot be
  enforced here"), because the kernel split names no flow and has no drop slot for a refusal
  ([#285](https://github.com/idchrono/id-network/issues/285)). There is no follow-target row spelling — unmatched
  apps ride the Default. The same host answers `IClientPlatform.AppExitNodeSlots` = 15 (`Rt.AppSlots` − 1 — the SNAT
  port slots the mechanism gives one app session, [below](#linux-ip-rule-and-snat-slots)); the ceiling is advisory —
  nothing in the table caps the node count, the SPA's band warns and never gates the save
  ([#370](https://github.com/idchrono/id-network/issues/370)).
- **Linux (cgroup v1), Windows**: no app list, so `app` rows are unavailable (`appsReason` on cgroup v1, else
  "app selection is not available on this device"; an `app → block` row additionally answers 400 — `AppBlockUnsupported`,
  which on cgroup v1 keeps the no-app-list gate reason verbatim) and the session applies the domain/ip rows + the target.
  On Windows the target decides the base — target "this device" → LOCAL base, auto/node → TUN base with direct carve-outs.
  The interface default of `AppExitNodesUnsupported` ("choosing an exit node per app is not available on this platform")
  covers Windows and test fakes; the default of `AppBlockUnsupported` mirrors it with the block tail ("… — and a
  “block” row for an app needs exactly that flow identity").
- **macOS** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1)): `MacPlatform` is an `IAppSplitTunnel` + `IAppFlowIdentities` + `IAppLocalEgress`;
  `AppExitNodesUnsupported` is null, `AppPaths` true, and `AppLocalUnsupported` = `AppLocalPendingReason` ("this device for
  app groups on macOS is awaiting verification on macOS 26" — the string kept verbatim, plan #119 did not rename it"). So
  today an app can be assigned to a node (or kept in the follow-target bucket), "this device" is refused, and app mode never starts: the session uses the same bases as Windows
  (target "this device" → LOCAL base, auto/node → TUN base with direct `/32` carve-outs for `local` rules) and the per-flow
  hook pins the flows that DO enter the utun. Consequences until app mode is enabled: under target "this device" only
  traffic routed into the tunnel (node-rule destinations) can be pinned, and on the TUN base a `local` rule's carve-out
  route still takes a node app's flow to that destination direct. Observed on a macOS 26.6.2 host (plan
  [#45](https://github.com/idchrono/id-network/issues/45)): a `local`-gateway rule's match injects an `en0` host route for
  the resolved IP, so an assigned app's flow to that destination leaves direct at the routing level — the utun never sees it
  and the app's node is never consulted. App edits reach new flows live (the resolver reads
  the routes per new flow). See [macOS owner lookup and the local relay](#macos-owner-lookup-and-the-local-relay).
- **Android** (`Platform.LocalExitUnsupported` set — VpnService bakes routes at `Establish()`): the table stays
  **editable** on a phone, and the page-level `#routing-inert` banner states the half-truth plainly — `app` rows steer
  the tunnel there, `domain` and `ip` rows are kept and not applied (VpnService has no per-destination carve;
  `platform.localExitReason` carries the OS's words). **Which apps use the tunnel** is baked at `Establish()` (next
  connect) from the compiled table's `Plan()`: the apps of enabled `app → gateway` rows are the tunnel apps — an
  `app → gateway` row plus no local rows → an apps-only tunnel (`AddAllowedApplication` for those apps, everything else
  direct); with `app → local` rows and no gateway rows, exactly those apps stay out (`AddDisallowedApplication`); with
  no app rows at all it is the plain full tunnel; `Default = "local"` reads as the **apps-only** tunnel too (the apps of
  the `gateway`/`block` rows ride it; with no tunnel app named at all the Default of `"local"` still warns and connects
  as a plain full tunnel, exactly as before the change). Android 10+ (API 29) names each
  new flow (`ConnectivityManager.getConnectionOwnerUid`), so its app rows decide what that flow's row says — including
  a block row answering it; Android 8–9 lack that call — `app → block` is refused there (400 by the block gate `AppBlockUnsupported`,
  whose interface default rides the 8–9 `AppExitNodesUnsupported` reason — quoting "…and a "block" row for an app needs exactly
  that flow identity")
  and no flow is ever pinned to a row's node, every tunnel app following the Default. The destination `block` rows
  refuse inside `MeshNode` and work on every version the tunnel runs on. The leak-guard and target warnings print in
  the amber banner instead of the Routing page (plan #74); the Default picker's "this device (direct)" option is
  hidden (`localTargetOffered`).

DNS egress is FIXED since [#352](https://github.com/idchrono/id-network/issues/352) — every non-exit session forwards foreign names through this device's detected resolver ([client DNS egress](../system-dns/client-dns-modes.md)) — an independent machine-wide fact, untouched by how the traffic is routed, and there is nothing to choose.

# Storage

- **The retired `RouteMode` key.** A routing.json still carrying `RouteMode` — any value, the old `full` / `mesh` names or
  garbage — reads as if the key were absent: tolerated, ignored, no warning, no migration; the next save of any slot
  writes it away. The choice it once stored no longer exists in the product.
- **`Rules` + `Default`** are the whole policy — file shape, ordering laws, the seed row and the save-time limits (one
  enabled row per app, local rows first) are in [routing settings](routing-settings.md). `Default` is the
  unmatched-traffic target: missing = auto, `"local"` = this device, `"block"` = refuse, a node id = that node.
- Unknown keys — the retired `ExitNodes` / `InternetFilter` / `LocalSubnets` / section-switch containers — are ignored on
  load and dropped by the next write.

## Row switches

Plan [#283](https://github.com/idchrono/id-network/issues/283) replaced every section and gateway switch with the row's own
`Enabled` flag: a row applies unless it is switched off; off keeps it stored, listed and editable, and only `false` lands
in the file. The compiled `RoutePolicy` skips disabled rows in all three consumers at once — the pick walk, the
observation wish (a disabled domain row does NOT ask for observation; only an ENABLED domain row
does — #353 retired the `ObserveDns` flag that could wish with zero rows) and the `LocalExitRouter` carve-outs (`Plan()` reads the leading ENABLED local run) — and the `Policy.Changed` hot
swap carries an edit into a live session, `rules enable|disable <ruleId>` included.

- **App side**: `AppRoutes.FromRules(Routing.Rules)` (the ENABLED `app` rows: `TunnelApps` app → its row's node id — the
  follow-target bucket is gone, an app row names a node or leaves this device — and `LocalApps` for `app → local` rows)
  feeds every app-route reader — `DesktopApp.SessionAppRoutes()` (Linux scope watcher, macOS resolver, Android tunnel
  membership), `ConnectAppsOnlyVpn` and `ConnectAppMode`. Timing is today's app timing: "any active tunnel app vs none"
  applies at the next connect; other changes reach a live Linux / macOS session within seconds; Android bakes membership
  at the next connect.
- The Android "this device" target flipping between the per-app tunnel and the plain full tunnel counts only ACTIVE tunnel
  apps, so switching off the last enabled tunnel app row there makes the next connect a plain full tunnel, with the
  same UI warning.

# Connect: what the session applies

There is no mode to compute — `ConnectParams.RulesApply => !ExitNode` is the one per-session gate: every session that is
not the exit-node role applies the ONE table — rows, Default, the lot. What IS computed at connect is the
session's **`AppsOnlyVpn`** flag: `DesktopApp.ConnectAppsOnlyVpn()` — a non-exit-node session on a platform with
`LocalExitUnsupported` whose stored default is `local` and where an enabled tunnel app row exists
(`AppRoutes.FromRules(Rules).TunnelApps` non-empty). It travels in `ConnectParams`; `Engine.AppsOnlyVpn` / `DesktopApp.AppsOnlyVpn` report the
live flag (false while idle). On such a host a `local` target with no tunnel app is simply a full tunnel with every app in
it: the engine keeps the full-tunnel base and warns `local exit node not supported on <platform>: <reason> — falling back
to full tunnel`; an `AppsOnlyVpn` session logs `local exit: unmatched traffic of non-selected apps goes direct (per-app
tunnel)` (Info) instead.

## The exit-node role is a process fact (#181)

The role is decided once, at process start — `--exit-node` or `IDNET_EXIT_NODE` set `DesktopApp.ExitNode`, and **no toggle
exists** (UI or API) to flip it mid-run; leaving the role means restarting the client without the flag. What that pins:

- `/api/state.exitNode` reports the ROLE, not a session fact — `true` in every state, idle included — and the new
  `/api/state.exitNat` (`{ok, reason?}`) carries the outcome of the session's `SetupExitNodeNat()` attempt (null while no
  exit session has run; cleared when a session is created). Recorded as `Engine.ExitNat`.
- Desire-restore honors the role both ways: a stored desire reconnects **as an exit node** while the role stands (the
  restore's `ConnectParams.ExitNode` is true → `Engine` calls `platform.SetupExitNodeNat()` right after the session's
  `mesh up:` line) and as a plain full tunnel without it.
- On Linux the role install is `ip_forward=1` + the `IDNET` nat MASQUERADE chain + the `IDFWD` filter chain; the doctor's
  [`exit-nat` check](../observability/diagnostics-doctor.md) observes exactly those three, and
  `install-service --exit-node` puts the flag into the service arguments and persists IP forwarding.
- Toggling the role off is a teardown, not a hope (#247): every exit-role session end runs `platform.TeardownExitNodeNat()`
  (Linux `ExitNode.TeardownNat` — jump deletes first, then flush + chain delete, all quiet and idempotent; macOS
  `PfNat.Remove`), and toggling on re-converges through the existing idempotent setup. The Linux uninstaller runs the
  same teardown plus the sysctl drop-in removal with its `ip_forward` revert
  ([install and update](../client-updates/install-service.md)).
- The SPA keys its honesty off the process flag (role, not OS): the Traffic page renders disabled under a one-line
  banner (the DNS page and its DNS summary left with [#352](https://github.com/idchrono/id-network/issues/352) — the
  exit role forces the engine-internal `system` shape anyway), the exit-target picker disappears, and the hero chip
  reads `EXIT NODE` — see [control-center shell](../client-web-ui/control-center-shell.md).

# Engine gating

`ConnectParams.RulesApply => !ExitNode` is the one per-session gate: the rules apply in every session that is not an
exit-node one. The exit-node data path is not touched.

- **The one hook.** When `RulesApply` holds the session hands its shared compiled table to `MeshNode.Options.RouteFor` —
  the engine wraps it so this session's own DNS egress (the DoH pins + plain forwarder endpoints, `DnsForwarderExempt`)
  never meets a `block` row — plus `RouteDefault` (the table's `Default`, part of the node's tail), `DomainsFor` (this
  session's IP→domain map feeding every query) and `RouteRefuse` (`EgressRefusal.ReplyTo` writing into this TUN — the
  refusal channel plan [internet-filter #161](https://github.com/idchrono/id-network/issues/161) opened, mechanics
  reused verbatim). An exit-node session wires nothing.
- **App identity hooks.** `PacketAppFor = Engine.FlowAppHookFor(p, platform)`: hosts naming a flow's app
  (`IAppFlowIdentities.AppFor` — Android's owner-uid, macOS's socket owner) ride that app on every query, and the
  table's own `app` rows decide what it does — the fixed app-first layer is gone; the order between an app row and a
  domain row is now exactly row order. `KernelRouteFor = Engine.FlowGatewayHookFor(p, platform)`: hosts that already
  routed in the kernel (Linux — `IAppFlowGateways.GatewayFor` reads the flow's SNAT source-port slot back) lead the
  walk with that echo. Windows and exit-node sessions pay one null check per packet and parse nothing.
- **App mode** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1); only a platform implementing `IAppLocalEgress`, i.e. macOS, and only once its
  `AppLocalUnsupported` is null — not yet). `DesktopApp.ConnectAppMode()` (non-exit-node, an
  `IAppLocalEgress` platform, `AppLocalUnsupported` null, `AppRoutes.FromRules(Routing.Rules)` non-empty) sets
  `ConnectParams.AppMode`; `Engine.AppModeFor(p, platform)` re-checks `AppMode && RulesApply` plus the platform half at
  connect and `Engine.AppMode` reports the live flag (false while idle). An app-mode session always takes the TUN base,
  builds `LocalExitRouter(…, noCarveOuts: true)` (it tracks the effective default for `ActiveGatewayNodeId` but never installs
  or removes a route), then calls `IAppLocalEgress.InstallAppDirect(routing)`; on success the engine wires
  `MeshNode.LocalEgress = platform.Reflect` (on macOS: hand the packet to the termination relay) and logs
  `app mode: direct traffic is reflected through pf (target auto|node|this device)` (the log text predates issue #19's
  termination re-design and now names a mechanism that is gone — the install installs no pf rule; changing it is out of this
  run). A failed install calls `RemoveAppDirect`, logs an error and keeps the session up without the relay (direct
  verdicts then go through the tunnel). The 5 s overlay-IP
  watch re-installs for a new overlay address — idempotent, the running relay is kept, it follows the packets' source
  (a failure unwires the sink). Teardown clears the sink and calls
  `RemoveAppDirect`. A live target flip in app mode changes only the default verdict — no route moves. Entering or leaving
  app mode (any enabled `app` row vs none) applies at the next connect.
- **The pick.** `MeshNode.PickExitPeer(destinationIp, flow, dns, out refused)` walks: **the kernel echo** (the live node
  `KernelRouteFor` already gave this flow) → **the rows in table order** (`RouteFor` asked with the packet's destination,
  its flow's app where the host names one, and the session's observed domains: the first live `gateway` wins; a `block`
  row answers `refused = true` — never for DNS packets, never for an overlay-space destination, whose dead peer is the
  mesh path's own no-peer drop — and the packet meets `RouteRefuse`; a `local` row falls through here, its exit is
  decided below the tunnel) → **the tail** (`TailPeer`: the runtime preference → `RouteDefault` — a node id wins while
  advertising, `block` refuses, `local` is a verdict only where a sink or the base can take it → the anchored gateway →
  first available). A dead row gateway falls through to the next row, then to the tail — a departed node never
  blackholes its apps or its domains. With no hook or no destination (the state read) no rows are consulted: exactly
  the tail, byte-identical to the pre-table node, and `ActiveGatewayNodeId` still reports the selection.
- **Explaining the pick** ([#300](https://github.com/idchrono/id-network/issues/300), [route trace](../observability/route-trace.md)).
  `PickExitPeer`, `TailPeer` and `RowEgress` take an optional `IRouteWalkRecorder`. The packet path passes null, so it
  builds no string and allocates nothing. With a recorder, the walk reports every matching row with its outcome
  (chosen, skipped — node offline, refused, block not applied, local decided below the tunnel or reflected) and then
  the tail source that answered (the connect-time preference, the frozen default, anchor, first available, none), recording the deciding step last.
  `MeshNode.ExplainRoute(dest)` runs this same dispatch and walk for a packet that names no app, through
  `EgressRouter.Explain`: the local-egress walk while a sink is wired, the plain walk otherwise. It has no side effects
  (no stats, no fragment affinity, no refusal sent) and answers a `RouteExplanation` (action, source, row index, node,
  steps), so the prediction and the packet path are one piece of code. `MeshNode.ArmFlowTap(dest, port, ttl)` is the
  observation twin. It is a one-shot tap on one flow that records the engine's first verdict for it (`peer` + node,
  `reflected`, `refused`, `no-route`) and counts its packets each way; while disarmed it costs one volatile read.
  `Engine.KernelLocalReason(ip)` adds the layer below the walk: the destination is inside a leading `local` row's CIDR,
  or has a `LocalExitRouter` bypass route, or the session runs on the local default with no into-tunnel route for it.
  App-mode and exit-node sessions answer null.
- **Local egress.** With a `LocalEgress` sink wired (`MeshNode.Options.LocalEgress`, or the live `MeshNode.LocalEgress`
  property the engine sets in app mode), a full tunnel's non-DNS packet to a non-mesh destination goes
  through `PickEgressPeer`: overlay space is never reflected; then the kernel echo; then `RowEgress` walks the table —
  the first live `gateway` wins, a `local` row hands the packet to the sink instead of a peer and counts it
  (`reflected=N` in the minute `stats:` line, `TrafficCounters.ReflectedPackets` — the name predates the relay; it
  counts packets handed to the sink; not in `/api/stats`), a `block` row refuses — then the tail, whose `local` answers
  are verdicts here too. An app the host names rides the same rows: table order decides whether its own gateway row or
  a domain `block` above it speaks first. Mesh members, overlay addresses and DNS are decided as before and never
  handed to the sink. Not wired → the plain walk behind one null check.
- **Fragments.** Only a first fragment carries the ports. When the hook routes one, `FragmentAffinity` remembers its VERDICT
  by (source, destination, protocol, IP identification) for 5 s (at most 1 024 datagrams, oldest evicted) and the later
  fragments follow it, so a large app datagram never splits across two exits: a chosen node while it still advertises; a
  local verdict remembered as `LocalGatewayId`, so its fragments go to the sink too; and an app row's `block` of the first
  fragment remembered as `EgressRouter.RefusedVerdictId` (#294; the `MeshNode` const aliases it) — its later fragments then drop SILENTLY, with no refusal answer of their
  own and never riding a permissive tail (the first fragment already got the RST / ICMP; [#286](https://github.com/idchrono/id-network/issues/286)).
  Only app-row refusals need that memory — ip/domain rows and the `Default` answer every fragment identically. Only a hooked
  node (or one with a `LocalEgress` sink) allocates the table.
- **DNS observation.** The observation wish, the `onForwardedAnswer` recording hook and
  `DnsStatus.ObservationActive` require `RulesApply` and a **proven**
  redirection — the flag is `DnsRedirectInstalled && DnsRedirectProven`, so a redirect the install-time self-test never
  saw counts as none (#312). The RECORD gate reads the wish live — ≥1 enabled `domain` row
  (`RoutePolicy.ObservesDns`; #353 retired the observe flag that could wish with zero rows — the
  [domain capture mode](domain-capture-mode.md) feature is gone) — and since #160 the Android on-fd responder feeds the same map through the
  `AnnounceConnect` sink, not only the desktop loopback resolver.
- **Hot reload.** `OnExitRoutingChanged` returns early for sessions without `RulesApply` (exit-node sessions). App edits do not go
  through it (the policy fingerprint ignores them): the Linux scope watcher and the Android / macOS owner lookups read the session's
  app routes live, and the Android tunnel membership waits for the next connect.
- **Routing base — FROZEN at connect (#347).** The engine captures the table's `DefaultAsDecision()` ONCE at connect
  (`Session.ConnectTarget`: `"local"` | a node id | `"block"` | null = auto) and replays that decision as the node tail's
  `RouteDefault` for the session's whole life; the base decision reads the SAME frozen snapshot —
  `wantLocalBase = RulesApply && Session.ConnectTarget == local`, taken when the session's routing goes up, never a live
  `ExitRouting.Default` read (a `Default` save landing in the connect-establishment window moves neither the base nor the
  tail; the saved target applies at the next connect). On a `LocalExitUnsupported` platform the
  LOCAL base is not available: an `AppsOnlyVpn` session logs `local exit: unmatched traffic of non-selected apps goes
  direct (per-app tunnel)` (Info), any other session warns `local exit node not supported on <platform>: <reason> — falling
  back to full tunnel`. `LocalExitRouter` is created when `RulesApply` holds and the platform supports per-destination
  routing, with `missingDefault: null` (auto) and the frozen target as its `connectDefault`, so its own decision agrees
  with `wantLocalBase` — a policy hot reload moves the ROWS, never the default slot. An app-mode session ignores
  `wantLocalBase`: TUN base always, router with `noCarveOuts` (see App mode above).
- **No runtime selection (#347).** `Engine.SelectGateway` / `Engine.PreferredGatewayNodeId` / `Engine.AppliesAtNextConnect`,
  `MeshNode.SetPreferredGateway` and the runtime live-select HTTP route are gone: the target SAVES through
  `PUT /api/routing { default }` — the table `Default` slot, save-time laws included ([routing settings](routing-settings.md))
  — and applies at the NEXT connect on every platform. A live session keeps its frozen target while the save rides the
  shell's reconnect banner; the `block`-row law (`RoutePolicy.HasEnabledBlockRows`, [#317](https://github.com/idchrono/id-network/issues/317))
  therefore guards the SAVE only: `Default = local` over an enabled block row cannot be stored
  (`RoutingSettings.BlockNeedsTunnel`) — see [local exit node](local-exit-node.md).

## App routes, tunnel membership and the flow hook

Both hosts read the app routes through `DesktopApp.SessionAppRoutes()`: `AppRoutes.FromRules(Routing.Rules)` (only the
ENABLED `app` rows) — `TunnelApps` (app → its row's node id, in table order) and `LocalApps` (the `app → local` rows),
an app in at most one of them (the store keeps one row per app) — for every live session except the exit-node role, which
gets `AppRoutes.Empty`. A pure static half, `SessionAppRoutes(exitNode, rules)`, is what the tests pin.

- **Linux.** `ClientHost` wires `IAppSplitTunnel.AppRoutesProvider = () => app.SessionAppRoutes()`. App edits need no
  reconnect: the scope watcher re-reads the routes every ≤ 5 s, so app edits reach new connections live. `LinuxPlatform` is also the session's `IAppFlowGateways` — the source-port slot names the
  node ([below](#linux-ip-rule-and-snat-slots)). Every session start logs a connect note such as
  `app groups: 2 apps via node gw-eu · 1 app on this device` (the connect-note line kept its "app groups:" label through
  every rename — it names routes, not sections; the per-node counts follow the rows' order)
  (nothing without app routes).
- **Android — tunnel membership.** `AppHost` wires
  `VpnMembershipProvider = () => AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes())`, read fresh at every
  `Establish()`: an apps-only tunnel → `Allowed` = the tunnel apps (`AddAllowedApplication`); any other session → `Disallowed`
  = the "this device" apps (`AddDisallowedApplication`; idnet's own package is never disallowed, unknown packages are
  skipped with a warning); never both (the builder refuses a mix); both null → every app in the tunnel. Membership changes
  apply at the next connect.
- **Android — owner lookup (API 29+).** `AndroidPlatform : IAppFlowIdentities` delegates to the pure
  `AppFlowGatewayResolver` (Client.Core), fed by `AppRoutesProvider = () => app.SessionAppRoutes()`. A NEW flow reads the
  routes live — when no enabled row names an app nothing is asked — then
  `ConnectivityManager.getConnectionOwnerUid(TCP|UDP, (source = the tunnel address, source port), (destination, port))` →
  uid (`Process.INVALID_UID` → no opinion) → `PackageManager.getPackagesForUid` (cached 10 min — uids are reused after an
  uninstall) → the first package a table row names — the ANSWER is the app id (no row-named package → no opinion). The answer,
  null included, is cached per flow — protocol + source port + destination + destination port, at most 8 192 flows,
  forgotten after 2 min (UDP) / 30 min (TCP) without a packet; inserting into a full cache drops the expired flows first,
  then the least recently seen — so an app's node change reaches new flows at once while open ones keep their node. A
  lookup exception answers null with at most one warning per minute. JNI posture: the four Java address objects are
  disposed per call and no reference outlives it (plan bug [android-webview-interceptor-jni-sigabrt](https://github.com/idchrono/id-network/issues/2) must not get a new
  suspect). On Android 8–9 the resolver is never built and the hook answers null at once.
- **The resolver is owner-keyed** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1)): `AppFlowGatewayResolver(ownerOf, appsOf, routes, ownerTtlMs =
  DefaultOwnerTtlMs)` — `ownerOf: FlowKey → int?` (Android: uid; macOS: pid), `appsOf: int → app ids`,
  the owner cache trusting an answer for `ownerTtlMs` (default 10 min; macOS passes 30 s, pids are reused much sooner).
  The ANSWER is the app id — plan [one-routing-table #283](https://github.com/idchrono/id-network/issues/283) made
  naming the app the whole answer (gateway, `local` and `block` rows all name their app; what it does is the ONE
  table's call), and nothing is asked while no enabled row names an app.
- **macOS.** `ClientHost.WireAppSplitTunnel` wires `MacPlatform` exactly like Linux (`AppRoutesProvider = SessionAppRoutes`,
  inventory → `/api/apps`, the connect note); `MacPlatform.AppFor` delegates to one lazily built resolver over a
  `MacSocketOwner` — [below](#macos-owner-lookup-and-the-local-relay).

## macOS owner lookup and the local relay

Darwin has no cgroups, no `fwmark` and no iptables, and pf cannot match a process, so the app is named per flow on the
packet that already reached the utun (the Android 10+ design), and a direct verdict is **terminated in the daemon's
userspace relay** (`MacLocalRelay`), whose upstream leg leaves through a raw-BPF tap on the physical uplink (issue
[#19](https://github.com/idchrono/id-network/issues/19), [the App mode bullet below](#macos-owner-lookup-and-the-local-relay)). Everything is root-only and
needs no NetworkExtension, kext, Developer ID or Full Disk Access.

- **Identity** (`MacSocketOwner`, `src/IdNet.Client.Mac`). A new flow `(protocol, source = the overlay IP, source port)` →
  one `sysctlbyname("net.inet.tcp.pcblist_n" | "net.inet.udp.pcblist_n")` → the pure `ParsePcbList` (kind-tagged,
  length-prefixed `xinpgen` / `xinpcb_n` / `xsocket_n` records, unknown kinds skipped; a malformed blob throws
  `PcbListFormatException`) → `OwnerPid`: the socket with that local port and address (exact address beats UDP
  `INADDR_ANY`; a connected socket must also match the flow's destination, so a TIME_WAIT predecessor never answers) →
  `so_e_pid` when non-zero and different from `so_last_pid` (a delegated socket), else `so_last_pid`; pid 0 → no owner.
  Delegation is live on macOS 26 — observed on a macOS 26.6.2 host (2026-11-07, plan [#45](https://github.com/idchrono/id-network/issues/45)):
  WebKit helper sockets carry `so_e_pid` = the Safari.app pid, and that delegation is what attributes a Safari flow to
  `com.apple.Safari` at all (the helper's own path sits outside any `.app` and would match no assignment), while
  `nsurlsessiond` background-URLSession sockets leave `so_e_pid` 0 and are attributed to the daemon.
  A parsed snapshot per protocol is reused for 50 ms (`SnapshotReuseMs`), so a burst of new flows costs one sysctl; a miss
  in a reused snapshot re-reads once.
- **pid → app id** (`AppsOf` / `AppIdForExecutable`). `proc_pidpath` → `realpath` → the **outermost** `.app` on the path →
  its `CFBundleIdentifier` (cached per bundle path; `Google Chrome Helper` inside `Google Chrome.app` → `com.google.Chrome`),
  else the real executable path itself (`/usr/bin/curl`). Assignable app ids on macOS are therefore bundle ids or absolute paths.
- **Inventory** (`MacAppInventory`, `/api/apps`): the `.app` bundles at depth 1–2 under `/Applications`,
  `/Applications/Utilities`, `/System/Applications`, `/System/Applications/Utilities` and every `/Users/*/Applications`
  (never inside a bundle); Info.plist read as XML or binary (`BinaryPlist`, a pure `bplist00` reader); `package` =
  `CFBundleIdentifier`, label = `CFBundleDisplayName` › `CFBundleName` › file stem; bundles without an id skipped, duplicate
  ids listed once (first root wins), sorted by label then id. CLI tools are not listed — they are added by path.
- **Path ids.** `AppPaths` is true, so `PUT /api/routing` accepts an app id starting with `/`; `MacPlatform.NormalizeAppId`
  stores its real path (every symlink component resolved, `/tmp/x` → `/private/tmp/x` — what the owner lookup reports) and
  refuses a missing file (`app “/x” does not exist on this Mac`) or an unresolvable one (`app “/x” cannot be resolved on this
  Mac (…)`). A path id for an interpreter (`/usr/bin/python3`) covers every script it runs.
- **The pin.** `MacPlatform.AppFor` → `AppFlowGatewayResolver(owner.OwnerPid, owner.AppsOf, routes, ownerTtlMs: 30 s)`:
  per-flow cache, nothing read while no table row names an app; a failing
  sysctl or an unknown layout answers null with at most one warning per minute — the session keeps the plain pick order.
  ICMP and other non-TCP/UDP traffic never reaches the hook. Verified on the same macOS 26.6.2 host (plan
  [#45](https://github.com/idchrono/id-network/issues/45)): a CLI tool added by path and bundle-helper flows exit
  with the assigned node's egress IP while an unassigned app beside the assigned ones keeps the rule › target order, an
  already-open connection keeps its node after the app's gateway is changed and saved (a new connection follows the new
  choice once the change reaches it), and a symlinked path id is stored resolved.
- **App mode — the userspace termination relay** (implemented, **disabled**: `AppLocalUnsupported` = `AppLocalPendingReason`
  until the shipped termination design passes its manual acceptance on a macOS 26 host — issue
  [#19](https://github.com/idchrono/id-network/issues/19)). In app mode (see
  [Engine gating](#engine-gating)) every direct verdict — a "this device" app, a `local` domain rule, target "this
  device" — is made per flow in the `MeshNode` and handed to the `LocalEgress` sink, `MacPlatform.Reflect`, which hands the
  packet to `MacLocalRelay.Handle` (synchronous, never throws, copies what it keeps — the span is the TUN pump's pooled
  buffer). The relay **terminates** it: a relayable packet is `Consumed` (the relay owns it and answers the app itself), a
  malformed or unsupported one is `Dropped`. Nothing is ever written back into the utun — the app's packets end here and the
  relay's own injected replies are the only writes into the session's TUN.

  ```mermaid
  flowchart LR
    A[app] --> U[utun read] --> H{owner → gateway}
    H -->|node| M[mesh / app's node]
    H -->|local| R[MacLocalRelay.Handle]
    R -->|"TCP flow / UDP / ICMP echo: Consumed"| T["LocalTcpFlow / UDP session / echo table"] --> E["BpfUpstreamEgress: raw BPF on en0"]
    E -->|"injected reply, dst = overlay"| U2["MacTun.Write into the utun"] --> A
  ```

  - **Egress — raw BPF, routing table bypassed (the WHY).** All three protocols leave through one `BpfDevice` on the WAN
    (a `/dev/bpf{N}` tap attached with `BIOCSETIF`), wrapped by `BpfUpstreamEgress`: it prepends an Ethernet header (dst =
    the next-hop gateway MAC via `route -n get` + `arp -na`, src = the WAN MAC) and `write(2)`s the frame; replies arrive on
    the same tap. A raw write consults **no routing table**, so the app-mode `/1` split (`0/1 + 128/1` into the utun — which
    app mode itself installs) cannot trap it. This is the whole point of the raw path: on macOS 26.6.2 an `IP_BOUND_IF`
    upstream socket returns `ENETUNREACH` to public IPv4 while any `/1` split covers the destination (spike #2 leg (b), the
    blocker that killed the socket-relay escape — `SocketMarking.TryBindInterface` is deleted). The `/1` split also poisons
    the per-destination `route` lookup (the utun `/1` answers first), so `TryResolveNextHop` falls back to resolving the
    **default route** — the physical gateway the split deliberately leaves alone.
  - **TCP** — the terminating flow lives in `LocalTcpFlow`, one per (overlay src ip, app source port, destination ip,
    destination port), a flow table of 8 192. A SYN on a free tuple opens a flow: the app leg is **terminated** — the relay
    injects its own SYN-ACK (a fresh random ISN per flow) so `connect()` succeeds without the server, and the server leg is
    an **active open** with a second sequence space (src = the WAN address, an ephemeral source port from a rolling pool).
    A re-SYN on a live tuple resets and replaces it (last SYN wins). Data splices both ways (downstream segmented at the
    app's announced MSS, default 536, since the kernel drops an oversized injected segment); a FIN half-closes that
    direction; an RST either way resets the other. There is no retransmission and no windowing — duplicate/out-of-window
    segments are ACKed and ignored, the agreed residual risk of the spike. Upstream connect timeout 10 s, idle 120 s
    (`TryExpire` on the relay's 30 s sweep resets the app and drops the flow).
  - **Replies are injected with dst = the overlay address, never any other destination.** This is the delivery gate the spike
    measured first, and a hard invariant (guarded by tests on both the relay and the platform): xnu delivers a daemon-injected
    utun packet **only** when its destination is one of the machine's own addresses, whatever pf rules are loaded. So every packet
    the relay writes to the reply sink (the session's `ITun.Write`) carries `dst = the app's overlay address`; the byte shape
    is the spike's `BuildTcp` (src = the real server address, window 65535, DF, TTL 64, IP + TCP checksums filled).
  - **Kernel-forged RSTs are filtered by the daemon's own flow state — pf does not suppress them and is not used.** When an
    injected segment hits a tuple whose app socket is gone, xnu forges an RST (src = the overlay) that reaches the pump. pf
    cannot suppress it — the no-socket RST is generated on the `tcp_respond` error path, which bypasses pf's utun filter (spike
    #2 leg (c)) — and need not: `LocalTcpFlow` only honours an app-leg RST whose seq is exactly what it has ACKed, so a forged
    one falls out-of-window and is ignored while the flow is alive, and once the relay no longer owns the flow its segments (and
    that tuple's forged RSTs) are simply `Dropped` under `DroppedUnknownFlow`. Own flow state IS the filter that replaced pf
    suppression.
  - **UDP.** An unfragmented datagram is `Consumed`: it leaves the session of its overlay source port — the app's own datagram
    with its source rewritten to the egress address (**the source port is kept**, so answers demultiplex), sent via
    `IUpstreamEgress.TryTransmit`. One session per overlay source port may reach **many destinations** (the plan's
    two-destinations-one-source-port case); each destination's answer at (remote ip, remote port, local port) returns to the
    session's *current* overlay source, rebuilt by `UdpOverIpv4.Build` with the UDP checksum filled and injected. Sessions
    close after 2 min idle (swept every 30 s); past 1 024 the least recently used one goes.
  - **ICMP echo.** An unfragmented echo request is `Consumed` and put on the wire crafted whole by the relay — the app's
    id and sequence are the relay's own by construction (nothing rewrites them) — remembered as (remote, id, seq) for 10 s
    (1 024 entries); the reply is claimed against that table and rebuilt with the **original** id and sequence for the reply
    sink.
  - **Dropped:** IP fragments of TCP / UDP / ICMP (a terminating relay reassembles nothing — the old "later TCP fragments go
    back for kernel reassembly" nuance died with write-back), other IP protocols (GRE, ESP — other tunneling software), ICMP
    other than echo, and malformed packets — counted per reason and warned at most once a minute.
  - **pf — the relay installs no rule at all.** The write-back redirection (`route-to lo0` + `rdr → 127.0.0.1 listener`) died
    on macOS 26 (see the history note below); the userspace termination relay needs no pf rule. `PfAppDirect` survives as a
    cleanup-only remnant: `MarkerBegin`/`MarkerEnd`, `StripBlock` and `Remove` strip a stale block an **older** version wrote
    byte-for-byte (its two old halves sat between one marker pair; `HasAppDirectBlock` still catches a half-written pair);
    nothing installs the block. `MacPlatform.InstallAppDirect` starts the relay on the WAN (its replies go to the session's
    utun) and only then marks the install (`_appDirectInstalled` — the engine wires `Reflect` as the session's
    `LocalEgress` only once that install succeeded, so no `local` verdict can outrun the relay) — no `PfAppDirect.Install`,
    no relay port. A re-install (overlay-IP change) keeps
    the running relay; a constructor failure leaves nothing half-started. `RemoveAppDirect` clears the install flag, strips
    a stale block (best effort), and disposes the relay — which closes its `BpfDevice` fd (that also ends the tap loop), so
    **no BPF descriptor survives teardown**; a crash leaves the process to die, and `cleanup-routing` re-strips.

  **Limitations, stated plainly.** TCP is **terminated locally**: the relay answers the app's `connect()` with a local
  SYN-ACK before the upstream leg exists, so **a local `connect()` always succeeds — a refused or unreachable upstream
  surfaces as an RST *after* connect**, not as a failed handshake. TCP options (window scaling, ECN, MSS) are negotiated per
  leg. UDP / ICMP fragments and every protocol other than TCP, UDP and ICMP echo are dropped. The egress is one user-space
  hop with no retransmission or windowing (the flow's loss handling is the app's own retransmit).

  > History (why not write-back / pf): the phase-2 write-back design failed on macOS 26.6.2 (arm64, 2026-10-29). Direct
  > packets were written back into the utun for a `pass in … route-to (<wan> <gw>)` + `nat` pf rule to take out en0; pf NATed
  > the SYN out and its state reached ESTABLISHED, but xnu never delivered the un-NATed SYN-ACK to the app's socket — it does
  > not locally deliver an inbound packet whose destination pf rewrote from one local address to another, unlike FreeBSD. That,
  > plus `IP_BOUND_IF` dying under the `/1` split, is why #19 terminated the flow in userspace and wrote raw BPF instead
  > (lineage: plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1) phase 2 → [#19](https://github.com/idchrono/id-network/issues/19)).
- **Without app assignments** nothing changes on macOS: the LOCAL / TUN base with carve-outs, no sink.
- **Cleanup.** `MacPlatform.CleanupRouting` (`cleanup-routing`) runs `PfAppDirect.Remove()` — stale blocks only — next to
  `PfDnsRedirect` and `PfNat`. The doctor's routing probe (`MacPlatform.RoutingProbe`) reads `/etc/pf.conf`:
  `MacProbe.HasAppDirectBlock` + `AppDirectVerdict` — **a block is expected never**; a surviving pair is a stale run and fails
  the probe ("… run cleanup-routing (the relay no longer uses pf)"), no block is ok.
- **Limits.** IPv4 only (the macOS full tunnel is the IPv4 `/1` split); Safari / WebKit flows are attributed to their app
  via the kernel-delegated `so_e_pid` (observed on 26.6.2), `nsurlsessiond` background transfers are not — they resolve to
  `/usr/libexec/nsurlsessiond`, which matches no user assignment; a reused pid within 30 s can misattribute a new flow;
  attribution is per connection, so open connections keep their verdict when an assignment changes.
- **Measured `/dev/bpf` facts (macOS 26.6.2 arm64, spike #2, 2026-11-07) — the raw egress depends on all four.** Reads must
  ask for exactly `BIOCGBLEN` bytes — a larger read fails with `EINVAL`; `struct bpf_hdr` is **18 bytes** on this kernel
  (timeval 8 + caplen 4 + datalen 4 + hdrlen 2, not the classic 26) so a record's payload starts at its own kernel-reported
  `bh_hdrlen`, records advancing by `BPF_WORDALIGN(hdrlen + caplen)`; the rx tap **echoes our own transmitted frames**
  (`BIOCSEESENT`), so the relay tags frames by the WAN MAC and ignores its `Outbound` copies; and the fallback egress — a
  per-flow `/32` host route out the physical gateway (which does make `IP_BOUND_IF` work again under the live `/1`) — exists
  only as the **recorded fallback** if raw BPF proves unreliable on some future Wi-Fi: it is not implemented, because a live
  `/32` escape to D makes every app's traffic to D bypass tunnel capture and per-app policy until the flow is torn down.

## Linux `ip rule` and SNAT slots

App mode (a cgroup v2 host whose app routes name any app — through the tunnel OR on this device) starts in BOTH bases —
`SetupFullTunnel` (TUN) and `SetupLocalExitBase` (LOCAL): `BeginAppSession` → base setup → `SetupAppMode` (the chains and
SNAT slots — the IPv6 half only where the host's ip6tables is usable, decided once per session by the leak guard's probe,
#451) + `InstallAppTunnelDefault` (LAN bypass 96 + the masked tunnel-app rule 97) + `InstallAppLocalRule` (drains
every `0x4946` rule a killed or pre-#180 run left — the advertised-LAN drain included — then adds the local rule 98) +
`StartAppScopeWatcher` (the same session answer rides to the watcher — an `ipv6: false` watcher rewrites the IPv4 chain
only, #451). The app rules are independent of the base; `Install/RemoveGlobalTunnelDefault` (a live target flip)
toggle only the prio-100 catch-all and never touch them.

| prio | rule | constant |
|---|---|---|
| 96 | LAN bypass `to <LocalSubnet> lookup main` | `Rt.PrioLanBypass` |
| 97 | tunnel apps `fwmark 0x4945/0xffff lookup 200` (one rule for every slot) | `Rt.PrioAppTunnel` |
| 98 | direct carve-outs `to <ip>/32 lookup main` (`local` rules on the TUN base) + the "this device" apps `fwmark 0x4946/0xffff lookup main` | `Rt.PrioDirect` |
| 99 | idnet's own marked sockets → main (loop avoidance) | `Rt.PrioMarked` |
| 100 | catch-all into table 200 (TUN base) / per-domain into-tunnel `/32`s (LOCAL base) | `Rt.PrioTunnel` |

The TUN base's catch-all install survives killed-run debris (plan [#148](https://github.com/idchrono/id-network/issues/148)):
when the prio-100 slot holds more than the idempotent teardown's single converge delete removes, the catch-all re-add dies
with `RTNETLINK answers: File exists` — `LinuxPlatform.SetupFullTunnel` catches exactly that, logs one retry line, drains
idnet's **own** command forms (the `cleanup-routing` list through the `ILinuxRoutingOps` seam — a foreign prio-100 rule
survives) and retries once. A second failure surfaces to the engine, whose degraded-base error line then names
`cleanup-routing` as the remedy.

- LAN bypass beats every app rule, so the LAN stays physical for every app. The tunnel-app rule beats the direct
  carve-outs, so a node or not-chosen app enters the tunnel even for a `local` domain. The "this device" rule at 98 sends
  those apps out the main table before the catch-all and the into-tunnel rules; the mesh stays reachable through the main
  table's overlay route.
- **Marks** (`Rt`): tunnel slot k → `0x4945 | k << 16` (`AppTunnelMark`; slot 0 is `Rt.AppMark` = `0x4945`), "this
  device" → `0x4946` (`AppLocalMark`). The rules compare the low 16 bits (`AppMarkMask` = `0xffff`), so one rule routes all
  sixteen slots; idnet's own sockets keep `0x4944`.
- **SNAT port-range slots** (`IDNETAPPNAT`, static for the whole app session): sixteen equal ranges over 1024–65535
  (`AppPortBase` 1024, `AppPortSpan` 4032, `AppPortRange(slot)` / inverse `AppPortSlot(port)`) — since
  [#370](https://github.com/idchrono/id-network/issues/370) the ceiling is 15 node slots (`Rt.AppSlots` 16, slot 0
  reserved):

  | slot | mark | SNAT source ports | carries |
  |---|---|---|---|
  | 0 | `0x4945` | 1024–5055 | non-app TCP/UDP entering the TUN (mark 0, destination outside `100.64.0.0/10`) and the apps of nodes past the 15th → no app opinion |
  | 1 | `0x14945` | 5056–9087 | the 1st exit node the app assignments use |
  | 2 | `0x24945` | 9088–13119 | the 2nd |
  | 3 | `0x34945` | 13120–17151 | the 3rd |
  | 4 | `0x44945` | 17152–21183 | the 4th |
  | 5 | `0x54945` | 21184–25215 | the 5th |
  | 6 | `0x64945` | 25216–29247 | the 6th |
  | 7 | `0x74945` | 29248–33279 | the 7th |
  | 8 | `0x84945` | 33280–37311 | the 8th |
  | 9 | `0x94945` | 37312–41343 | the 9th |
  | 10 | `0xa4945` | 41344–45375 | the 10th |
  | 11 | `0xb4945` | 45376–49407 | the 11th |
  | 12 | `0xc4945` | 49408–53439 | the 12th |
  | 13 | `0xd4945` | 53440–57471 | the 13th |
  | 14 | `0xe4945` | 57472–61503 | the 14th |
  | 15 | `0xf4945` | 61504–65535 | the 15th |
  | local | `0x4946` | — not SNATed into a slot (MASQUERADEd when it leaves the physical interface with the overlay source) | "this device" apps |

  Range 0 is why a node slot holds 4 032 ports and not ≈ 8 000: non-app traffic enters the TUN with arbitrary ephemeral
  ports, so it is confined to its own range instead of being mistaken for an app slot. The sixteen ranges tile
  1024–65535 EXACTLY (16 × 4032 = 64512 = 65536 − 1024 — #370 chose `AppSlots = 16` on that exact tiling), so
  `AppPortSlot` stays total: no clamp. A tunnel app's other protocols take the
  masked `--mark 0x4945/0xffff` SNAT without a port range (iptables accepts ranges only with tcp / udp). The chains
  themselves are listed under [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).
- **Slot table** (`AppGatewaySlots`, one per session): slots 1–15 go to the distinct nodes of the routes in group order
  and are sticky — a node keeps its slot while any assignment uses it. A freed slot keeps pointing at its old node (its
  open connections stay there) until it is reused: a returning node reclaims its own slot, a new node takes a never-used
  slot first, then the oldest-freed one. A sixteenth node (only a hand-edited file gets there — nothing in the table
  caps the node count, #370) rides slot 0 — no app opinion, the domain rules and the Connection page target decide —
  and the session warns ONCE; the slotless ids ride the session's snapshot (`OverflowNodes`) out to
  `GET /api/state.appSlotOverflow` (#370 — the Traffic page's overflow banner and row markers). The scope watcher
  updates the table before it marks any scope.
- **Reading it back.** `LinuxPlatform.GatewayFor(flow)` answers the node of slot k ≥ 1 for a TCP/UDP flow whose source is
  the session's overlay IP (the SNAT source) and whose destination is outside `100.64.0.0/10`; slot 0, mesh destinations,
  other sources and protocols, and a session without app mode have no opinion. It is lock-free (one volatile read, then the
  slot snapshot). Because `LinuxPlatform` implements `IAppFlowGateways`, every Linux full-tunnel session gets the hook and a
  fragment table, app assignments or not.
- **Consequences.** During an app session every new non-app internet connection leaving through the TUN is SNATed into
  1024–5055 (4 032 concurrent connections per destination address / port / protocol; mesh traffic keeps its ports). Open
  connections keep their connmark — their old slot, their old node — across a gateway re-assignment; a slot reused after
  more than 15 nodes in ONE session re-points that slot's surviving connections to the new node.
- **Crash recovery.** Teardown deletes the masked tunnel-app rule at 97 (`AppTunnelDefaultDeleteCommands`) and drains
  every `fwmark 0x4946/0xffff` rule at 98 and 97 (`AppLocalDrainCommands`, delete until absent — no CIDR needs to be
  known). `cleanup-routing` runs the same app-mode teardown first, then drains every rule at 96 and 98 with selector-less
  deletes (`NetCommand.UntilFails`).
- The doctor's routing probe (`LinuxProbe.Assess`) reads this shape: the fwmark escape is mandatory, and the app rules —
  tunnel apps at 97, "this device" at 98 and their LAN rules at 97 — are reported in the healthy detail
  ([diagnostics doctor](../observability/diagnostics-doctor.md)).

More on the app mechanics (scopes, chains, marking, `run` helper): [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).

# Healing the control path (FM2, #177)

**FM2** — the tunnel swallowing its own control traffic — is what the per-server escape exists to prevent; #177 gave the desktop full tunnels the two halves that keep it prevented when the network moves underneath the session:

* **Install order invariant.** The server escape (and the LAN bypasses) are installed BEFORE the `/1` pair on both desktops — a half-installed state never has the tunnel capturing the control path. macOS used to add the two `/1`s first and the escape last; `MacNetConfig.FullTunnelCommands` now emits the escape at index 0, mirroring the order `FullTunnelRoutes` always had on Windows.
* **The escape-healing chain (desktop).** OS network change → platform monitor ([macOS](../../clients/macos-client.md) `SCNetworkReachability`, [Windows](../../clients/windows-client.md) `NotifyRouteChange2` callbacks, default-route changes only — idnet's own `/1`, `/32` escape and `/32` host-route writes never signal, #407) → `ClientHost` debounce (`NetworkChangeDebounce`, 1.5 s quiet window) → `Engine.ForceReconnect` → the control supervisor re-dials — and BEFORE every re-dial (never the first dial: no routes exist yet there) the `MeshNode.Options.OnBeforeControlReconnect` hook runs `IClientPlatform.RefreshControlEscape()`: re-read the physical gateway off the REAL default route (the `/1` split deliberately never touches 0.0.0.0/0 — a server-address lookup IS poisoned by the split's own `/1`s, the very reason the install-time `_physicalGw`/`_physEgress` captures exist), then converge the escape line delete-then-add; the Windows plan converges to a NO-OP when already current — the second terminator of a notification loop, after the Windows watch's default-route filter. Refresh is gated on "an escape is installed right now"; platforms without one answer the interface default (Linux's fwmark rule no handover invalidates, Android reruns the whole VpnService config per change — the pattern's origin). A throwing repair never aborts the attempt — the dial is the fallback, the failure narrates.
* **Doctor corollary.** `server-tcp`'s unreachable hint distinguishes a dead uplink from FM2 via the three-valued `HasDefaultRoute()` probe, and `tun-routing` — the check that reads the escape — is `Unskippable`, so no failed lower gate hides its verdict ([doctor](../observability/diagnostics-doctor.md)).

# Interface

- **Web API.** `GET /api/routing` returns `rules: [{ id, kind, match, action, nodeId?, enabled }]` (the whole table,
  disabled rows included), `default` (OMITTED while auto), `transport`, plus
  nothing else — and NO DNS slots since [#352](https://github.com/idchrono/id-network/issues/352) (the old `dnsMode` /
  `dnsProviders` / `systemDns` keys are gone: DNS egress is fixed), nor an `observeDns` slot since
  [#353](https://github.com/idchrono/id-network/issues/353) (the capture flag is retired); the `exitNodes` / `internetFilter` / `localSubnets` / section-switch slots
  are gone. `PUT` per-key tri-state:
  - `rules`: a present array replaces the whole table (`[]` clears, absent / null keeps); every row shape-check, the
    action matrix, both order laws and the unique-id rule answer `rule #N: …` 400s and a 400 writes nothing;
  - `default`: present sets — `null` / `""` clears to auto — absent keeps; a node id is not checked against a live mesh;
  - `transport` as before; `dnsMode` / `dnsProviders` are IGNORED WITHOUT ERROR (#352 — an old UI or script sending them changes nothing), and so is a retired `observeDns` key (#353 — same contract, nothing left to set); the retired `routeMode` / `fullTunnel` keys stay
    silently-ignored ghosts, **but a body naming a retired POLICY key is refused BY NAME, not dropped**:
    `exitNodes is retired — the rules table (rows + default) is the routing policy now`, `internetFilter is retired — a
    “block” row in the rules table is the refusal now`, `localSubnets is retired — an “ip → local” row in the rules table is
    the LAN bypass now`, likewise the section switches and the group keys (golden `routing-retired-switch`);
  - host capabilities (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1), `RoutingApi.HostApps`, run before anything is written, so these
    400s also write nothing): an `app` row with the `block` action where the host cannot carry per-flow app identity, an
    `app → local` row where the OS cannot reflect it (the exact `AppLocalUnsupported` reason), an app id starting with `/`
    on a host without `AppPaths`; every other trimmed, non-empty app id goes through `IClientPlatform.NormalizeAppId` — its
    error is the 400, its canonical id is what gets stored and duplicate-checked.
  - **Dry run**: `POST /api/routing/check` `{ rules: [draft rows], default?, app?, domain?, ip? }` → `{ errors: [{ index, message }], match: { rowIndex, action, nodeId } | null }`
    — shape errors per row of the body as sent, the verdict answered over the VALID rows (rowIndex null = the Default
    carries the query), a non-IP `ip` is an `{ index: -1 }` error, nothing persisted.

  `/api/state` carries neither `routeMode` nor `meshOnly` — both retired with the choice they once reported. `/api/state.platform.appsReason`
  carries why the app rules are unavailable when the host knows (Linux cgroup v1 text); `platform.appExitNodes` is true
  where an app can name its own node (`apps` and `AppExitNodesUnsupported is null`: Linux cgroup v2, Android 10+,
  macOS) and `appExitNodesReason` says why not while the app list itself works (Android 8–9); `platform.appExitNodeSlots`
  answers how many SNAT port slots this host's data path gives one app session (`IClientPlatform.AppExitNodeSlots`:
  Linux cgroup v2 answers 15 = `Rt.AppSlots` − 1, while idle too — a capability, not a session state; null/omitted
  elsewhere, the per-flow gateways there consume no port slots), and the top-level `appSlotOverflow` lists the node ids
  that got no slot in the LIVE app session (`IClientPlatform.AppFlowSlotOverflow` from the slots' snapshot; null/omitted
  while idle) — the two additive slot surfaces of
  [#370](https://github.com/idchrono/id-network/issues/370), read by the Traffic page's advisory band and overflow banner;
  `platform.appLocal` is true
  where an app may take "this device" (`apps` and `AppLocalUnsupported is null` — false on macOS today, with
  `appLocalReason`), and `platform.appPaths` where an app id may be an absolute executable path (`apps` and `AppPaths`:
  macOS) — see
  [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated). The stats session record follows
  `Engine.SessionInfo.FullTunnel` — true for every non-exit-node session; the appended optional `MeshOnly` slot it once
  carried was deleted with the mode while `FullTunnel` kept its meaning, so persisted stats rows never shifted semantics.
- **CLI**, shared in Client.Core, so it works in every desktop binary:
  - `rules list | add <app|domain|ip> <match> <local|block|gateway[:nodeId]> [--before ruleId] | move <ruleId> up|down|before <targetId> |
    enable <ruleId> | disable <ruleId> | remove <ruleId> | default <nodeId>|local|block|clear | test [--app <id>] [--domain <name>] [--ip <addr>]` edits the ONE table (~/.config/idnet/routing.json);
    `list` prints the table in match order with disabled rows marked and the Default line, `test` runs the same dry run as
    the web check box; every edit hot-reloads into a running client — no reconnect.
> **#144 UI:** Connection is a two-column page — Connection settings left; Profile dropdown, DNS summary and conditional Updates right. The primary action stays in the hero. Profiles management moved to `#/profiles`; DNS settings to `#/dns`. The per-plan details below that mention a profiles table, a DNS/Updates card, a fixed connect dock or Capture/Advertised LANs predate #144.

- **Web UI — Connection page** (shared SPA):
  - There is **no routing-mode control** — the connection shape is not selectable. The card's closed "Advanced · applies at
    the next connect" `<details className="conn-advanced">` (plan #74; hidden while no profile exists) holds only the
    `#transport-select` UDP | TCP selector. The hero's mode chip (`#chip-mode`) carries only the exit-node
    role — "EXIT NODE" while the process runs it, no chip otherwise (plan [#165](https://github.com/idchrono/id-network/issues/165)
    retired the "full tunnel" badge from every user-facing copy; *full tunnel* stays this doc's internal name for the shape).
  - The **target picker** (`ExitNodeSetting`, `#gateway-select`) is a line of the Connection settings card ("Exit node",
    with a static next-connect `ApplyBadge` since [#347](https://github.com/idchrono/id-network/issues/347); the component
    splits by its `part` prop — the picker rides the row, the status/hint lines stay in the card, though since plans #92 / #101
    the card's `#gateway-status` renders only while the hero prints no exit line at all — the hero names ANY live target
    (auto-picked or explicit) through its exported `heroExitLine` rule (connected, non-empty `gatewayStatusLine`), and the
    mirror imports exactly that rule — there is no separate Exit Node card, and the
    Connection page is a single column at every width, ≥1200px included). It is shown always, connected or not.
    Options: "auto (first available)", the exit-nodes (plus an offline stored one), and "this device (direct)"
    where `localTargetOffered` (`platform.localExit === true || platform.apps === true`). A stored `local` the host cannot
    offer stays visible but disabled with the reason. On Android `#gateway-local-hint` reads "this device (direct): only
    the selected apps use the tunnel". A pick does `PUT /api/routing { default }` (auto = null) — the same slot the Routing
    toolbar's Default picker writes — and toasts "exit node saved — applies at the next connect"; while a session is live
    the save also rides the shell's reconnect banner (#347 — the live-select route is gone, the session's
    target is frozen at connect).
  - A next-connect setting saved mid-session rides the reconnect banner, whose reasons are **DNS, exit node, local subnets,
    leak guard and transport** in a fixed order (`RECONNECT_REASON_LABEL`); a table edit raises it when the `default` slot moved
    (#347) or the EFFECTIVE `ip → local` row set moved (#358 — the kernel carve-out freezes at connect; the enabled rows
    compared as a SET of matches, so a reorder among them moves no carve-out and stays silent) — flow-row edits
    hot-swap live.
- **Web UI — Routing page** (bare `#/routing` — #353 retired the sub-tabs; the DNS-observation panel left with the
  capture surface): the retired second segments (`rules`, `apps`, `capture`, `dns` — `RETIRED_ROUTING_SUBS`) still parse and land on the rules table (no dead Back step), and the one inert state this page has — a host without per-destination routing (`platform.localExit === false`) — states its reason ONCE in a page-level `#routing-inert` banner at the top of the page (plan #74; the per-section hint copies are gone).
  - **Traffic rules** (`TrafficRulesPanel`): the ONE table. ONE bar `#traffic-rules-bar` — h2 "Traffic rules" with the
    on-save badge, `#discard-traffic-rules` (confirmed; shown while dirty) and `#save-traffic-rules` (enabled while the
    draft differs from saved) — then the toolbar (`GridToolbar.rules-toolbar`): the **table|text toggle**
    (`#rules-mode`, kit `SegmentedControl` — #366: the pick persists per browser in localStorage
    `idnet.client.rulesTextMode`, default table; in text mode the row-add buttons and the Default picker step aside
    and the textarea (`#rules-text`) shows the whole draft as grouped plain text — grammar
    `pages/routing/routingText.ts`, per-line errors under the box (`#rules-text-errors`), Save disabled while the text
    has errors, the table toggle blocked until it parses, Discard re-serializing the text from the saved snapshot),
    then — in table mode — `+ app row` (`#add-rule-app`; on a host
    with an app inventory it opens the `AddAppModal` browse — `#add-app-search` over `/api/apps` minus assigned apps, the
    macOS path row included — which lands the picked app as a draft gateway row; where there is no inventory it adds a
    plain draft app row), `+ domain row` (`#add-rule-domain`), `+ ip row` (`#add-rule-ip`), the **Default picker**
    (`#routing-default-select`: auto / exit nodes / "this device (direct)" / block — writes the same slot as the
    Connection page's Exit-node picker); then the **check box**
    (`GridToolbar#rules-test`: `#test-domain`, `#test-ip` — the DRY RUN against the draft, debounced, answering into
    `#test-result` with the pinned words `row #N → <node>`, `row #1 → this device (direct)`, `row #2 → blocked`,
    `no row → auto (first available)`, `no row → block — refuse`; row-shape errors outline the offending row's match and
    print `rule #N: …` under it WITHOUT blocking Save). The table (`#routing-table`, table mode — #366's text mode swaps it for the textarea) renders the flat order as labeled BANDS (#368) — one kit `RuleGroup` per contiguous section of it (derived at render time by `utils.ts` `sectionize(rules)`; display-only, the bands never reorder rows, a node used in two separate runs renders two bands), each starting expanded but folding behind its head chevron (the kit `RuleGroup`'s own toggle — an ephemeral per-band pick, never persisted or sent, the #368 extension; the head switch stays disabled): the PINNED `RuleGroup#rules-direct` head "Direct" for the leading `local` rows (direct rows belong to no gateway), a band per exit node (head = the node's display name — its 12-char short form while offline/unknown; "Exit node" while no node is picked), and a "Block" band; the rows inside (`[id^="rule-row-"]`, kit `RuleMember`): per-row enabled `Switch`, kind `Select` (`.rr-kind`), match
    `Input` (`.rr-match`; the app-row browse button `.rr-browse` only where an inventory exists), action `Select`
    (`.rr-action` — `ip` rows offer only local/block), node `Select` (`.rr-node`, only for gateway actions, offline nodes
    kept and marked), an "off" badge for disabled rows, and move-up / move-down / delete IconButtons (move swaps across band boundaries and is disabled only at
    the TABLE ends and at the Direct boundary — the order IS the precedence). A fresh `ip → local` row lands at
    the END of the Direct band, every other fresh row at the very END (under the "Exit node" unpicked band); an action edit into `local` re-places the row into the
    band, out of `local` pulls it back. An empty table shows `EmptyState#rules-empty`. The
    `AddAppModal` browse names its target "the routing table" and carries the macOS by-path row (`appPaths`). One `Hint`
    under the table carries the laws: "First matching row wins, top to bottom — the order *is* the policy. Direct rows
    lead because the OS applies them before the tunnel exists; a disabled row is kept and edited but never matches. Rows
    apply to the live session without reconnect, except on hosts without per-destination routing, where they apply at the
    next connect" plus the routing.json path and the `rules` CLI pointer. There is no unmatched-traffic mirror line — the
    Default picker IS the editor.
  - **Slot ceiling & overflow** ([#370](https://github.com/idchrono/id-network/issues/370)): the TWO moments the host's
    per-app exit-node slot limit surfaces, both PANEL-LEVEL (above the Save bar, so table AND text mode show them) and
    both absent on a host without the slot mechanism (`platform.appExitNodeSlots` null/absent: Android/Windows/macOS,
    Linux cgroup v1). The **advisory band** (`InlineNotice` warn `#rules-capacity`) appears while the DRAFT's distinct
    node ids across ENABLED `app → gateway` rows — the `local` sentinel never counted, the kernel's own law
    (`AppGatewaySlots.NodesOf`) mirrored by the pure `capacityVerdict(rules, slots)` in `utils.ts`, a client-side
    derivation that works offline with no round trip — cross the host's slot count: "N exit nodes — this host gives M of
    them their own port slot; the rest follow the domain rules and the Connection target". It is advisory and NEVER gates
    the save (the check endpoint's philosophy — Save stays enabled, no new 400 law, `POST /api/routing/check` untouched).
    The **runtime overflow** surfaces the LIVE session's truth: the state frame's `appSlotOverflow` (the slotless node
    ids, out of the slots' snapshot) answers a second banner (`#rules-slot-overflow`) in the kernel's OWN warning wording
    — "app groups use more than M exit nodes (routing.json edited by hand?) — <ids> get no port slot this session: their
    apps follow the domain rules and the Connection page target" (`AppGatewaySlots` says the same in the log — log and UI
    say one thing) — and every app row whose node is slotless wears a `no port slot` warn Badge (`.rr-slotless`, its
    title carrying the banner's explanation).
  - **App rows & gates.** An `app` row's match is always free-text (the id is host semantics: desktop-id / package /
    bundle path); the "browse…" button (`.rr-browse`, and the toolbar's `+ app row` opening `AddAppModal` instead of a
    plain draft row) appears only where `platform.apps === true`, and `/api/apps` is fetched lazily on the first browse
    (its failure leaves the free-text posture). An `app → block` row on a host without per-flow app identity,
    `app → local` where `appLocal === false` (the exact `appLocalReason`), and a path id without `appPaths` are refused
    400 on save and painted on the row. The old `#app-groups-empty-warning` ("no app uses the tunnel" while the target
    was `local` and no app rode the tunnel) retired with the section grid; the engine still logs the plain-full-tunnel
    fallback at connect. Apply badge: exactly ONE — the panel head's `on-save` `ApplyBadge` (plan
    [#283](https://github.com/idchrono/id-network/issues/283) retired the per-card badges; the save writes into a live
    session, and the tooltip's wording names the new-connections boundary).
  - **Save** (`saveTrafficRules` in `App.tsx` — the Save bar's WHOLE-DRAFT save, the table's ONE write path since spec
    [#321](https://github.com/idchrono/id-network/issues/321) item 21 deleted Capture's add-only PUT): ONE
    `PUT /api/routing { rules, default? }` (`default` only when the picker moved it); draft rows go out with their
    client ids (`id: ""` where the store must mint one). One toast (`trafficSavedMessage`): "routing table saved — rows
    apply live" / "routing table saved — applies at the next connect" where `localExit === false`. While connected, a
    save whose EFFECTIVE `ip → local` row set moved ALSO dispatches reconnect-pending `subnets` (#358's inherited
    next-connect signal — the banner lists "local subnets"; idle stays silent, the reducer's gate). A 400 keeps the draft,
    paints `rule #N` on the row and leaves Save enabled.
  - **Unsaved.** `isTrafficDirty` (rows compared by id + kind + match + action + nodeId + enabled AND ORDER against the
    saved table — never by client uids — plus the Default) drives the bar, the Routing nav dot ("unsaved traffic rules")
    and the `beforeunload` guard — the rules-table draft is the ONE routing draft since [#358](https://github.com/idchrono/id-network/issues/358)
    retired the card-local draft registry (the store's `draftDirty` / the `draft-dirty` action / `DraftDirtyKey` /
    `isAnyRoutingDraftDirty`; the DNS card left with #352, the Local network card with #358), and the registration stays
    in exactly one place (`UnsavedDot`); Discard (its confirm names "Every row — added,
    edited, moved, switched — and the default") restores rows and the Default together.
  - Domain and ip rows and the check box are enabled on every host that routes per destination.
    `routingInertHint(platform?)` (the only hint in `pages/connection/routingInert.ts`) grays the row controls only on a
    host with `platform.localExit === false` (Android: "domain and ip rows are not applied on <platform> — …; they are
    kept for the next capable session, app rows still steer the tunnel") — since plan #74 that reason reads ONCE in the
    page-level `#routing-inert` banner (the editors still compute `inert` locally but print nothing).

# Verification

- `FullTunnelEngineTests`: target auto/node (TUN base, router, rule hooks, observation, `local` accepted), target
  `local` (LOCAL base), a `LocalExitUnsupported` platform + `local` + a tunnel app (`AppsOnlyVpn`, the per-app log line,
  no fallback warning) and + only "this device" apps (the plain full-tunnel base with the fallback warning), exit-node
  sessions ignore apps/domains (no rule hooks, `local` refused), live session app routes against a mid-session stored
  change, the flow hook handed over only for rule-applying sessions on an `IAppFlowGateways` host, the connect note.
- `AppFlowGatewayPickTests` / `AppFlowFragmentAffinityTests`: an app node beats a matching rule and the selection, an
  offline id leaves them in charge, the same packets without a hook
  follow the old order, DNS and ICMP never reach the hook; fragments follow their first fragment's verdict — peer and
  the #286 refused one (its later fragments drop silently, no refusal answer) — while a destination-only block row refuses
  every fragment alike and pins nothing, nothing is remembered
  without a hook, the table stays bounded. `IpPacketTests`: `TryFlow`.
- `RoutingSettingsTests`: a file carrying the retired `RouteMode` (any value) / `FullTunnel` keys loads as if they were
  absent and both are gone after the next save; the rest of such a file still loads (hot reload included); rows
  (round-trip, lenient load, every merge error), a file carrying the retired `ExitNodes` / `Groups` / `AppGroups` keys loads with them silently dropped —
  the stale parts are gone after the next save.
- `LinuxPlatformAppModeTests`, `LinuxLocalExitCommandTests`, `LinuxAppSplitCommandTests`, `AppGatewaySlotsTests`,
  `LinuxAppScopeWatcherTests`, `DiagChecksTunRoutingTests`: app mode in both bases (also with only "this device" apps),
  exact command lists (per-value restores, per-slot SNAT, catch-all, MASQUERADE, rules 96/97/98), base flips leave the app
  rules alone, cleanup removes every app rule, slot assignment /
  stickiness / reuse / overflow — the 15-node ceiling stays quiet (no warning, empty `OverflowNodes`), the sixteenth node
  rides slot 0 and its id rides the snapshot, overflow resolves with no slot change still republishing (#370) — the
  capability answering while idle and the live session's slotless list (`AppExitNodeSlots` / `AppFlowSlotOverflow`, #370),
  remarking on a gateway change, the probe's verdicts.
- `AppVpnMembershipTests`, `AppFlowGatewayResolverTests`, `AppRoutesTests`: the Android membership split, the owner lookup
  (node, no opinion, shared uid, cache hits, UDP / TCP expiry, 8 192 cap, rate-limited warning, routes change → new flows
  only), the routes split and the connect-note text.
- `DesktopWebApiTests`: `GET /api/routing` emits neither `routeMode` nor `fullTunnel` (a `PUT` carrying them answers 200
  persisting nothing) and omits `default` while auto; `rules` replace / keep / clear, `default` tri-state, each 400, a bad
  row leaves the table unwritten, a PUT naming `exitNodes` / `internetFilter` / `localSubnets` / a section switch is
  refused BY NAME, the platform flags (`appLocal` / `appLocalReason` / `appPaths`), `app` block/local and path ids refused,
  normalized ids stored; the slot capability + the live overflow (`platform.appExitNodeSlots`, top-level `appSlotOverflow`;
  both OMITTED while the host answers null — #370); `POST /api/routing/check` errors + verdict goldens.
- macOS (plans [macos-app-groups](https://github.com/idchrono/id-network/issues/1) + [#19](https://github.com/idchrono/id-network/issues/19), fixtures + on-host facts from plan [#45](https://github.com/idchrono/id-network/issues/45)), all off-macOS: `MacSocketOwnerTests` (PCB-list parser over **sanitized real macOS 26.6.2 dumps** committed under `tests/IdNet.Tests/Fixtures/` — recorded unprivileged, kernel lengths / kinds / counts / ports verbatim, addresses and pids synthetic with classes and equalities kept; layout-derived `PcbBlob`s stay for malformed / truncated / unknown-kind cases and for the delegated `so_e_pid` ≠ `so_last_pid` entry, which an unprivileged setter cannot put into a real dump (a root re-record stands as a manual check) —, 50 ms reuse, `AppIdForExecutable`),
  `BinaryPlistTests`, `MacAppInventoryTests`, `MacPlatformTests` (capabilities, `NormalizeAppId` / `RealPath`, `AppFor`
  pinning a Chrome-helper flow, relay start / re-install keeps it / failed install disposes it / remove disposes it + strips
  a stale pf pair, `Reflect` never writes back — only the relay's injected SYN-ACK / UDP answer reach the utun, each dst =
  overlay — and the end-to-end local-destination guard, doctor verdicts), `PfAppDirectTests` (cleanup-only: stale strip is
  byte-for-byte, half-written pairs, foreign rules and marker pairs intact, idempotent `Remove`), `MacProbeAppDirectTests`
  (a block is always stale — not-ok with the cleanup-routing note; none is ok), `LocalTcpFlowTests` (hand-built IPv4/TCP
  packets through the two sinks: handshake, both-way data, MSS split, half-close both ways, refused upstream → RST after
  connect, duplicate once, forged RST ignored, `TryExpire`), `MacLocalRelayTests` (over a fake egress: SYN terminates
  locally + opens the upstream SYN, re-SYN replaces, forged kernel RST ignored, sweep, flow cap; UDP two destinations one
  source port, sessions apart, idle, LRU; ICMP id preserved both ways; own echoed tap frames dropped; fragments, other
  protocols and non-echo ICMP counted; fuzz never throws; every injected packet dst = overlay), `MacBpfFramingTests`
  (builders with hand-computed checksums, parse round-trips, malformed rejection, own-frame identity, rx records at the
  kernel-reported `bh_hdrlen`),
   `MeshNodeLocalEgressTests` (local app beats node rule, node app beats local rule, defaults, fragments — local
   follow-through and the #286 refusal drop —, destinations never
   handed to the sink, live wiring), `FullTunnelEngineTests` (app mode with a `ReflectingPlatform`: TUN base, no carve-outs,
   install / rollback / teardown, `ConnectAppMode` gating), `AppFlowGatewayResolverTests` (owner TTL, flow-cache TTL and eviction).
- Row switches & the one table (plan [#283](https://github.com/idchrono/id-network/issues/283)): `RoutingSettingsTests`
  (row round-trip, lenient load, both order laws, disabled rows, the seed row, hot reload, the retired `ExitNodes` /
  `Groups` / `AppGroups` keys dropped), `RoutePolicyTests` (Matches/Effective/Plan, disabled rows, the observation wish,
  query kinds, the fingerprint), `FullTunnelEngineTests` (disabled rows count as absent for `ConnectAppsOnlyVpn` /
  `SessionAppRoutes` / `ConnectAppMode`), `CliRulesTests`,
  `DesktopWebApiTests` + goldens (`routing-put-full`, `routing-default`, `routing-disabled-row`, `routing-retired-switch`,
  `routing-check-errors-match`, `routing-check-disabled-row`), Vitest `rules-table.test.tsx`.
- Vitest: `rules-table.test.tsx`,
  `rules-slot-capacity.test.tsx` (#370 — the slot ceiling's two moments at the panel: the advisory band's wording, the
  never-gate law (Save stays enabled, the 16-node table saves), the text-mode presence, the no-mechanism hosts never show
  it, the runtime overflow banner + the per-row markers on exactly the slotless rows),
  `hash-a11y.test.tsx` (labels and the retired `#/routing/<sub>` bookmarks), `apply-semantics.test.tsx`, `store.test.ts`, `utils.test.ts` (since #370 also `capacityVerdict` — the count law, the `local` sentinel, the null ceiling); plan #74 added `glossary-sweep.test.tsx` (the canonical wordings, retired forms pinned absent), `connection-hierarchy.test.tsx` (picker in the bar, profiles above the card, the closed Advanced fold), `routing-inert-banner.test.tsx` (one banner + page order, Android hosts only), `unsaved-guard.test.tsx` (every routing draft + `beforeunload`), `add-app-cap.test.tsx` (200-candidate render cap), `responsive-conventions.test.tsx` (the rule row's shared tracks + the flex-wrap phone fold pinned in style.css).
- Still manual (plans): on a real Linux cgroup v2 host the apps picked through an `app` row's browser show their node's exit IP, "this device" apps
  the host's own IP while still reaching the mesh, open connections stay on their old node after a
  gateway change, large UDP datagrams of a pinned app arrive, `ip rule` / iptables / ip6tables are clean after disconnect
  and after `kill -9` + `cleanup-routing`; on Android 10+ per-app nodes and "this device" apps (and the owner lookup's
  first-packet latency), on Android 8–9 the disabled node select; plus the earlier per-target checks (a `local` rule hit
  by a tunnel app, live target flip); on macOS 26 the
  app-mode host acceptance of the termination relay (issues
  [#1](https://github.com/idchrono/id-network/issues/1) → [#19](https://github.com/idchrono/id-network/issues/19): spike #2
  of 2026-11-07 proved userspace termination, raw-BPF egress under the live `/1` and the RST behaviour; the end-to-end
  app-mode session on a live host is what `AppLocalPendingReason` still waits for — until it passes "this device" stays
  disabled), and a clean `/etc/pf.conf` after disconnect / `kill -9` +
  `cleanup-routing` (a stale app-direct pair from an older run strips byte-for-byte; nothing installs one).
  Already verified on a macOS 26.6.2 host (plan [#45](https://github.com/idchrono/id-network/issues/45),
  2026-11-07 — evidence on the issue): per-app exit IPs (bundle helpers included), a CLI tool by path (a symlink stored
  resolved), the rule › target order next to an assigned app, and an open connection keeping its node across a gateway
  re-assignment.

# Dependencies & scope

- Out of scope (plans): `domain`/`ip` rows on Android (kept, not applied — VpnService bakes routes at `Establish()`); `app` rows in effect on Windows (no app
  inventory) and on Linux cgroup v1; on macOS NetworkExtension / signed `.app` attribution, process-tree tracking and
  IPv6 per-app routing; a per-app "auto" gateway (an `app` row names its target — "this device" or a node; a `block` row names none and
  the walk answers it); CLI editing of app rows IS in (#283 shipped `rules add app …`); per-app statistics, per-app DNS and IPv6 inside the tunnel.
- Builds on [exit-node domain routing](exit-node-domain-routing.md), [local exit node](local-exit-node.md),
  [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) / [Android tunnel membership](../../clients/android-client.md) /
  [macOS client](../../clients/macos-client.md#app-groups-app-identity-and-the-local-relay).
- No protocol or server change: an app's node is decided on the client and its traffic reaches that node as ordinary
  exit traffic.

# Leak guard

Full tunnel's premise — internet rides the tunnel — is what the **leak guard** enforces in the OS firewall (plan [#123](https://github.com/idchrono/id-network/issues/123)): a full-tunnel connect arms it when the #490 opt-in is enabled (off by default; Android always-on), the "this device" target never does (its internet is not the tunnel's job to carry) — and since [#172](https://github.com/idchrono/id-network/issues/172) the guard YIELDS to it actively: a press under that target, an idle target switch (the `RoutingSettings.Changed` event, no session needed) and a start with it as default each lift any standing block (see [leak guard](leak-guard.md)).
