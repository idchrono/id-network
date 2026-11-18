---
type: Domain
title: Full tunnel (the only connection shape)
description: Every desktop connection is a full tunnel (or an exit-node-role session) — the rule order (app assignments, then the internet filter, then domain rules, then the unmatched-traffic target), with the per-platform mechanics that carry an app's gateway.
tags: [client, tunnel, routing, gateway, linux, android, macos, windows]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-18T18:25:00+05:00 }
  - id: issue-165
    resource: https://github.com/idchrono/id-network/issues/165
    title: 'Client web UI: retire the "full tunnel" mode wording left by the routing-mode removal'
sources:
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
    title: 'Internet filter: All / WhiteList / BlackList client egress control — the filter step (2) in the rule order'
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
    title: 'Static exit-node groups — the named group entities are retired; Traffic rules tables render one static section per exit node, the off switch becomes the DomainGroupsOff / AppGroupsOff gateway lists, the store keeps a flat [{App,Gateway}] array and synthesizes the per-gateway view'
  - id: ui-section-header
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/SectionHeaderRow.tsx
    title: "The one static section header row both Traffic rules tables render (plan #119): fold, label + count, the gateway\u2019s own on/off switch, '+ add rule'/'+ add app', dimmed offline variant"
  - id: ui-app-sections
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AppGroupsEditor.tsx
    title: App rules table — static per-gateway sections (AppGroupsEditor), the section switch, capability gates, drafts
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
    title: MacPlatform — IAppSplitTunnel / IAppFlowGateways / IAppLocalEgress, AppLocalPendingReason, OwnerTtlMs 30 s, NormalizeAppId (real path), InstallAppDirect / RemoveAppDirect / Reflect, CleanupRouting, RoutingProbe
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
    title: The retired RouteMode key (reads as absent, gone after the next save), AppRulesEnabled / DomainRulesEnabled, ExitNodes.Apps via AppGroups / TunnelApps / LocalApps, the ActiveAppGroups / ActiveTunnelApps views
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: ConnectAppsOnlyVpn / AppsOnlyVpn, ConnectAppMode, SessionAppRoutes, /api/state platform.appsReason / appExitNodes / appExitNodesReason / appLocal / appLocalReason / appPaths
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: RulesApply => !ExitNode — every non-exit-node session applies the rules
  - id: caps
    resource: src/IdNet.Client.Core/App/HostCapabilities.cs
    title: AppRoutes (TunnelApps → node id or "", LocalApps), IAppSplitTunnel.AppRoutesProvider, IAppFlowGateways (may answer local), IAppLocalEgress
  - id: membership
    resource: src/IdNet.Client.Core/App/AppVpnMembership.cs
    title: Android tunnel membership — Allowed (apps-only tunnel) or Disallowed ("this device" apps), never both
  - id: resolver
    resource: src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs
    title: Per-flow app gateway (Android 10+ uid, macOS pid) — owner → app ids → tunnel app → node (or local with ReportLocal); flow cache 8 192 (UDP 2 min / TCP 30 min idle), owner cache DefaultOwnerTtlMs 10 min (macOS 30 s)
  - id: platform-seam
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: AppExitNodesUnsupported (default reason), AppLocalUnsupported / AppPaths / NormalizeAppId (defaults null / false / unchanged)
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: Options.FlowGatewayFor — the app step first in PickExitPeer, fragment affinity; Options.LocalEgress / the live LocalEgress property, LocalGatewayId, PickEgressPeer / RuleOrDefaultEgress, the reflected counter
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
    title: Slot table — slots 1–8 per distinct node, sticky, oldest-freed reuse, a ninth node → slot 0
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
    title: Establish bakes Allowed (AddAllowedApplication) or Disallowed (AddDisallowedApplication) packages; IAppFlowGateways on API 29+ (GetConnectionOwnerUid); AppExitNodesUnsupported below Android 10
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing — exitNodes.apps (+ HostApps — local / path 400s, normalized ids); the retired routeMode / fullTunnel PUT keys are silently ignored
  - id: api-tunnel
    resource: src/IdNet.Client.Core/Web/Api/TunnelApi.cs
    title: POST /api/gateway/select answers AppliesAtNextConnect as 200 { appliesAtNextConnect, message }
  - id: cli-exit-rules
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules on|off (aliases enable|disable) set the Domain rules switch; list shows it and the (off) gateways
  - id: ui-picker
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodeSetting.tsx
    title: Full-tunnel target picker (auto / nodes / this device) — the connect bar's "Exit node" line — persisting ExitNodes.Default and live-selecting
  - id: ui-traffic-rules
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx
    title: Routing → Traffic rules sub-tab — ONE Save / Discard bar, the unmatched-traffic line (UnmatchedTargetLine), App rules above Domain rules, one hint
  - id: ui-add-app
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AddAppModal.tsx
    title: '"+ add app" modal — PINNED to the section that opened it (plan #119), search over the inventory minus the apps assigned to ANY section, the "add by path" row with platform.appPaths'
  - id: ui-gateway-options
    resource: src/IdNet.Client.Core/Web/ui/src/components/GatewayOptions.tsx
    title: appLocalWhy — why the local section refuses new apps when platform.appLocal is false (the gateway pickers retired with plan #119; canonical labels live in utils)
  - id: ui-save
    resource: src/IdNet.Client.Core/Web/ui/src/App.tsx
    title: saveTrafficRules — ONE PUT with exitNodes.apps / domainOff / appOff only when those parts are dirty
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: isTrafficDirty / isAppsPartDirty, activeAppSections, tunnelApps, trafficSavedMessage, unmatchedTarget / unmatchedTargetLabel, localTargetOffered, reconnectReasons / RECONNECT_REASON_LABEL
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
internet traffic rides the mesh to an exit node, shaped by the app assignments, the [internet filter](internet-filter.md)
and the per-domain exit rules in one fixed order, with everything unmatched going to one explicit target. The only other session shape is the **exit-node role**,
which forwards its peers' traffic instead of routing its own and ignores this host's stored routing. The rules and the
target live in [routing.json](routing-settings.md) and are edited in the shared web UI (Routing → Traffic rules, plus
the connect bar's "Exit node" target) on every client (Linux, macOS, Windows, Android).

History: plan route-mode-selector (archived) introduced a `RouteMode` key with four mutually exclusive modes. Plan
full-tunnel-app-domain-rules removed the two middle ones, the former "apps" and "domains" modes; their app list and domain
rules became part of the single full tunnel, and `RouteMode` shrank to a full/mesh switch. Plan
traffic-rules-app-groups turned the flat app list into named **app groups** — a name plus ONE gateway, like the domain
groups were — and merged the Routing page's Rules and Apps sub-tabs into one **Traffic rules** sub-tab with one Save. Plan
traffic-rules-switches renamed its "App groups" section **App rules**, gave App rules and Domain rules each an on/off switch
and every group its own, and moved the read-only "unmatched traffic →" line to the top of the sub-tab. Plan
[#119](https://github.com/idchrono/id-network/issues/119) then retired the named entities: both tables now show **static
per-exit-node sections** (one per gateway + "this device"), a rule / app simply names its gateway, and the per-group
switches became the `DomainGroupsOff` / `AppGroupsOff` gateway lists — while the internal C# view keeps the old vocabulary
(`AppGroups` is now the per-gateway view synthesized from the flat `Apps` list, `Name` being the gateway itself). Finally
the mode choice itself was removed from the product: there is nothing to pick anymore, the full tunnel is the only
connection shape and `RouteMode` survives only as a retired routing.json key ([Storage](#storage)).

The app assignments, the rules, the off-lists, the on/off switches and
`ExitNodes.Default` are all stored and persist across every change. Settings that shape the session are read at **connect
time**; a live session keeps what it connected with.

# The rule order in Full tunnel

For the internet-bound traffic of a session that is not the exit-node role, the first match wins:

1. **An app assigned to a gateway** (routing.json `ExitNodes.Apps`, edited in Routing → Traffic rules → App rules;
   active = the App rules section on AND the app's gateway not listed in `AppGroupsOff` — an app under an off gateway counts
   as assigned to nothing) → that gateway, for ALL of that app's internet traffic — even to a domain whose rule says otherwise:
   - **an exit node** → through that node. While it is offline (not advertised) the app's flows fall through to step 3
     (the filter judges them then), then the picked node, then auto;
   - **this device** (`local`) → direct, outside the tunnel;
   - **follow the target** (`""` — the follow-target bucket, saved on a host that cannot pick a node per app, or a hand edit) → the tunnel, through a
     matching node rule › the picked node › auto.
2. **The internet filter** ([#161](https://github.com/idchrono/id-network/issues/161), [internet filter](internet-filter.md); only while a filter is
   configured) — not a gateway but a veto: a destination the mode refuses answers with TCP RST / ICMP admin-prohibited and
   never reaches the tunnel; LAN / mesh destinations and the session's DNS forwarders are never judged, and
   assigned apps answered by step 1 bypass it (the spec's "app assignments bypass the block").
3. **A matching domain rule** ([exit-node domain routing](exit-node-domain-routing.md); only while the Domain rules section
   is on AND the rule's gateway is not switched off) → a node rule sends it through the
   tunnel via that node; a `local` rule sends it direct ([local exit node](local-exit-node.md)).
4. **Everything unmatched** → the **target** picked on the Connection page, stored as `ExitNodes.Default`:

   | `ExitNodes.Default` | target | routing base |
   |---|---|---|
   | missing | **auto** — the first available exit-node | TUN-default (catch-all into the tunnel, direct carve-outs for `local` rules) |
   | a node id | that node | TUN-default |
   | `"local"` | **this device (direct)** | LOCAL-default (direct by default, per-destination into-tunnel routes for node rules) |

Decided before the order, for every app: LAN traffic (`LocalSubnets` bypass) stays physical and mesh traffic stays in the mesh.
On Linux a "this device" app still reaches the mesh; on Android it is outside the tunnel and reaches no mesh peer. Exit-node
sessions ignore apps and domains exactly as before.

Pinning a flow to its app's node needs the app's identity on the data path, which packets inside the tunnel do not carry:
Linux encodes the app's node in the SNAT source-port range ([Linux slots](#linux-ip-rule-and-snat-slots)), Android 10+
asks the system which app owns each new flow ([owner lookup](#app-routes-tunnel-membership-and-the-flow-hook)), macOS reads
the socket's owner from the kernel's PCB list ([macOS owner lookup](#macos-owner-lookup-and-the-local-relay)). Only IPv4
TCP/UDP flows carry it: an assigned app's other traffic (ICMP…) enters the tunnel without a node of its own (node rule › picked
node › auto).

```mermaid
flowchart LR
  A{app assigned?} -->|node X| N["node X (offline: filter › rule › picked › auto)"]
  A -->|this device| D1[direct, outside the tunnel — filter never speaks]
  A -->|follow target| F{filter blocks?}
  A -->|no| F
  F -->|yes| X[refused: TCP RST / ICMP admin-prohibited]
  F -->|no| R{domain rule?}
  R -->|node| T2[tunnel via that node]
  R -->|local| D2[direct]
  R -->|none| U[target: auto / node / this device]
```

## Per platform

A platform that can do only part of the order applies that part:

| | Linux (cgroup v2) | Linux (cgroup v1) | macOS | Windows | Android 10+ | Android 8–9 |
|---|---|---|---|---|---|---|
| App rules — app assignments (`platform.apps`) | ✅ systemd scopes, live edits | — (`appsReason`) | ✅ `.app` bundles + CLI tools by path (`platform.appPaths`), per new flow | — (no app inventory) | ✅ tunnel membership, next connect | ✅ tunnel membership, next connect |
| An app's own exit node (`platform.appExitNodes`) | ✅ SNAT port-range slot | — | ✅ socket-owner (pid) lookup per new flow | — | ✅ owner-uid lookup per new flow | — (`appExitNodesReason`) |
| Assignment gateway "this device" (`platform.appLocal`) | ✅ direct; the mesh stays reachable | — | ⏸ implemented (app mode + the userspace termination relay) but **disabled** — `appLocalReason` until the macOS 26 host acceptance of the shipped termination design passes | — | ✅ outside the tunnel, no mesh | ✅ outside the tunnel, no mesh |
| Domain rules, DNS observation, capture | ✅ | ✅ | ✅ | ✅ | — (`localExitReason`) | — (`localExitReason`) |
| Target "this device (direct)" | ✅ LOCAL base | ✅ LOCAL base | ✅ LOCAL base (app mode: TUN base + local relay) | ✅ LOCAL base | ✅ = only the tunnel apps use the tunnel | ✅ = only the tunnel apps use the tunnel |

- **Linux (cgroup v2)**: `IClientPlatform.AppExitNodesUnsupported` = `AppSplitUnsupported` (null). Saving app assignments
  requires a concrete gateway on every app (a node or this device — no follow-target section exists on such hosts); a
  stored `""` assignment keeps working (lenient load) until its app part is saved again.
- **Linux (cgroup v1), Windows**: no app list, so the App rules section is inactive (`appsReason` on cgroup v1, else
  "app selection is not available on this device") and the session applies the domain rules + the target. On Windows
  the target decides the base — target "this device" → LOCAL base, auto/node → TUN base with direct carve-outs.
  The interface default of `AppExitNodesUnsupported` ("choosing an exit node per app is not available on this platform")
  covers Windows and test fakes.
- **macOS** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1)): `MacPlatform` is an `IAppSplitTunnel` + `IAppFlowGateways` + `IAppLocalEgress`;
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
- **Android** (`Platform.LocalExitUnsupported` set — VpnService bakes routes at `Establish()`): domain rule controls are
  disabled with `platform.localExitReason`. Which apps use the tunnel is baked at `Establish()` (next connect) from the app
  assignments: target "this device" + a tunnel app → an apps-only tunnel (`AddAllowedApplication` for the tunnel apps, everything
  else direct); any other session → every app except the "this device" ones (`AddDisallowedApplication`). Target
  "this device" with **no** tunnel app is a plain full-tunnel connect — every app rides the tunnel; the engine keeps the
  full-tunnel base and warns (`local exit node not supported on <platform>: … — falling back to full tunnel`), and the
  Traffic rules editor and the save toast warn before the connect ([Interface](#interface)).
  Android 10+ (API 29) pins each new flow to its app's node with `ConnectivityManager.getConnectionOwnerUid`; Android 8–9
  lack that call — the per-node sections are hidden from the picker there, and an app is kept or saved in the
  "follow the Connection page target" bucket, the one way to put apps into the tunnel.

The DNS mode (`system` / `dns-forwarding`, [client DNS modes](../system-dns/client-dns-modes.md)) is an independent
machine-wide choice, untouched by how the traffic is routed.

# Storage

- **The retired `RouteMode` key.** A routing.json still carrying `RouteMode` — any value, the old `full` / `mesh` names or
  garbage — reads as if the key were absent: tolerated, ignored, no warning, no migration; the next save of any slot
  writes it away. The choice it once stored no longer exists in the product.
- **`AppRulesEnabled` / `DomainRulesEnabled`** and the `ExitNodes.DomainGroupsOff` / `AppGroupsOff` gateway lists — the switches of
  [Section and gateway switches](#section-and-gateway-switches); missing / unlisted = on, only `false` / non-empty lists are written.
- **`ExitNodes.Default`** is the unmatched-traffic target: missing = auto, `"local"` = this device, a node id = that node.
- **`ExitNodes.Apps`** holds the app assignments (`[{ "App", "Gateway" }]`, plan [#119](https://github.com/idchrono/id-network/issues/119)) —
  file shape and the save-time limits (one gateway per app, at most 8 distinct nodes) are in [routing settings](routing-settings.md).
- Unknown keys are ignored on load and dropped by the next write.

## Section and gateway switches

Plan traffic-rules-switches + [#119](https://github.com/idchrono/id-network/issues/119). A rule or an app applies only when
its **section** is on AND its **gateway** is not switched off; off keeps everything stored, listed and editable.

| switch | storage ([routing.json](routing-settings.md)) | API (`/api/routing`) | CLI | effect when off | applies |
|---|---|---|---|---|---|
| App rules section | `AppRulesEnabled` (missing = on) | `appRulesEnabled` | — | every app counts as assigned to nothing | like any app edit (below) |
| one app gateway | `ExitNodes.AppGroupsOff` (gateway ids; `""` allowed) | `exitNodes.appOff` | — | that section's apps count as assigned to nothing | like any app edit |
| Domain rules section | `DomainRulesEnabled` (missing = on) | `domainRulesEnabled` | `exit-rules on\|off` | no rule matches; observation only from `ObserveDns` | live, no reconnect |
| one domain gateway | `ExitNodes.DomainGroupsOff` (gateway ids) | `exitNodes.domainOff` | — (`list` shows `(off)` on its rows) | its rules never match | live, no reconnect |

- **Domain side**: `RoutingSettings.AppliedRules` skips the rules under off gateways and `ApplyPolicyLocked` applies none while
  Domain rules is off; `Default` (the target) is untouched. The usual `Policy.Changed` hot swap carries it into a live
  session — the rule hooks, the observation wish and the `LocalExitRouter` "this device" carve-outs all follow.
- **App side**: `RoutingSettings.ActiveAppGroups` (plan #119: the per-gateway view synthesized from the flat `Apps` list —
  App rules on → the gateways not in `AppGroupsOff`; off → none; `AppGroup.Enabled` is the off-list membership) and
  `ActiveTunnelApps` feed every app-route reader — `DesktopApp.SessionAppRoutes()` (Linux scope watcher, macOS resolver,
  Android tunnel membership), `ConnectAppsOnlyVpn` and `ConnectAppMode`. `AppGroups` / `TunnelApps`
  stay the stored values the API and the UI show. Timing is today's app timing: "any active tunnel app vs none" applies at
  the next connect; other changes reach a live Linux / macOS session within seconds; Android bakes membership at the next
  connect.
- The Android "this device" target flipping between the per-app tunnel and the plain full tunnel counts only ACTIVE tunnel
  apps, so switching the last tunnel section (or App rules) off there makes the next connect a plain full tunnel, with the
  same UI warning.

# Connect: what the session applies

There is no mode to compute — `ConnectParams.RulesApply => !ExitNode` is the one per-session gate: every session that is
not the exit-node role applies the app assignments, the domain rules and the target. What IS computed at connect is the
session's **`AppsOnlyVpn`** flag: `DesktopApp.ConnectAppsOnlyVpn()` — a non-exit-node session on a platform with
`LocalExitUnsupported` whose stored default is `local` and where an active app assignment uses the tunnel
(`ActiveTunnelApps` non-empty). It travels in `ConnectParams`; `Engine.AppsOnlyVpn` / `DesktopApp.AppsOnlyVpn` report the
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
  restore's `ConnectParams.ExitNode` is true → `Engine` calls `platform.SetupExitNodeNat()` after the port-forward relay
  applies) and as a plain full tunnel without it.
- On Linux the role install is `ip_forward=1` + the `IDNET` nat MASQUERADE chain + the `IDFWD` filter chain; the doctor's
  [`exit-nat` check](../observability/diagnostics-doctor.md) observes exactly those three, and
  `install-service --exit-node` puts the flag into the service arguments and persists IP forwarding.
- Toggling the role off is a teardown, not a hope (#247): every exit-role session end runs `platform.TeardownExitNodeNat()`
  (Linux `ExitNode.TeardownNat` — jump deletes first, then flush + chain delete, all quiet and idempotent; macOS
  `PfNat.Remove`), and toggling on re-converges through the existing idempotent setup. The Linux uninstaller runs the
  same teardown plus the sysctl drop-in removal with its `ip_forward` revert
  ([install and update](../client-updates/install-service.md)).
- The SPA keys its honesty off the process flag (role, not OS): Traffic and DNS pages render disabled under a one-line
  banner, the exit-target picker disappears, the hero chip reads `EXIT NODE`, and the DNS summary reports the forced
  `system` mode — see [control-center shell](../client-web-ui/control-center-shell.md).

# Engine gating

`ConnectParams.RulesApply => !ExitNode` is the one per-session gate: the rules apply in every session that is not an
exit-node one. The exit-node data path is not touched.

- **Rule hooks.** `GatewayCandidatesFor` / `RuleGatewaysFor` are handed to the `MeshNode` when `RulesApply` is true.
- **App flow hook.** `MeshNode.Options.FlowGatewayFor = Engine.FlowGatewayHookFor(p, platform)`: the platform's
  `IAppFlowGateways.GatewayFor` when `RulesApply` holds and the platform implements it (Linux; Android, where it answers
  null below API 29; macOS), else null — exit-node sessions and Windows pay one null check per packet and parse nothing. The contract: an answer is a node id, null (no opinion) or — macOS app
  mode only — `Gateway.Local` (`"local"`, `MeshNode.LocalGatewayId`); Linux and Android never answer `local` (their "this
  device" apps never enter the TUN), and without a wired `LocalEgress` a `local` answer falls through like an offline node.
- **App mode** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1); only a platform implementing `IAppLocalEgress`, i.e. macOS, and only once its
  `AppLocalUnsupported` is null — not yet). `DesktopApp.ConnectAppMode()` (non-exit-node, an
  `IAppLocalEgress` platform, `AppLocalUnsupported` null, `AppRoutes.From(Routing.ActiveAppGroups)` non-empty) sets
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
  app mode (any app in any active section vs none) applies at the next connect.
- **The pick.** `MeshNode.PickExitPeer(destination, flow)` walks: **the app's node** (only with a flow — a non-DNS IPv4
  TCP/UDP packet that `IpV4.TryFlow` parsed into a `FlowKey`; an offline, unknown or `local` answer falls through) → rule
  gateways → preferred → policy candidates → anchor → first available. Without a flow (no hook, DNS, ICMP…,
  the "active gateway" state read) the walk is exactly the pre-per-app one, and `ActiveGatewayNodeId` still reports the
  selection; a `local` id simply falls through.
- **Local egress.** With a `LocalEgress` sink wired (`MeshNode.Options.LocalEgress`, or the live `MeshNode.LocalEgress`
  property the engine sets in app mode), a full tunnel's non-DNS packet to a non-mesh destination goes
  through `PickEgressPeer`: the app's answer first (a live node, or `local`), then `RuleOrDefaultEgress` — the first live or
  `local` matching rule, then the preference (`"local"` → local), then the policy candidates (a `local` default counts only
  while no runtime preference is set). A local verdict is handed to the sink instead of a peer and counted (`reflected=N`
  in the minute `stats:` line, `TrafficCounters.ReflectedPackets` — the name predates the relay; it counts packets handed
  to the sink; not in `/api/stats`). So a local app beats a node rule
  and a node app beats a local rule. Mesh members, overlay addresses and DNS are decided as before
  and never handed to the sink. Not wired → today's branch behind one null check.
- **Fragments.** Only a first fragment carries the ports. When the hook routes one, `FragmentAffinity` remembers its node
  by (source, destination, protocol, IP identification) for 5 s (at most 1 024 datagrams, oldest evicted) and the later
  fragments follow it while that node still advertises, so a large app datagram never splits across two exits. A local
  verdict is remembered as `LocalGatewayId`, so its fragments go to the sink too. Only a hooked node (or one with a
  `LocalEgress` sink) allocates the table.
- **DNS observation.** The observation wish, observe-only capture, the `onForwardedAnswer` recording hook and
  `DnsStatus.ObservationActive` require `RulesApply` ([domain capture mode](domain-capture-mode.md)). The RECORD gate
  reads the COMBINED wish live — exit rules OR the [internet filter](internet-filter.md) (#160) — and since #160 the
  Android on-fd responder feeds the same map through the `AnnounceConnect` sink, not only the desktop loopback resolver.
- **Hot reload.** `OnExitRoutingChanged` returns early for sessions without `RulesApply` (exit-node sessions). App edits do not go
  through it (the policy fingerprint ignores them): the Linux scope watcher and the Android / macOS owner lookups read the session's
  app routes live, and the Android tunnel membership waits for the next connect.
- **Routing base.** `EffectiveDefault(preferred) = preferred ?? ExitRouting.Default` (missing = auto) and
  `wantLocalBase = RulesApply && EffectiveDefault == local`. On a `LocalExitUnsupported` platform the LOCAL base is not
  available: an `AppsOnlyVpn` session logs `local exit: unmatched traffic of non-selected apps goes direct (per-app tunnel)`
  (Info), any other session warns `local exit node not supported on <platform>: <reason> — falling back to full tunnel`.
  `LocalExitRouter` is created when `RulesApply` holds and the platform supports per-destination routing, with
  `missingDefault: null` (auto), so its own decision agrees with `wantLocalBase`. An app-mode session ignores
  `wantLocalBase`: TUN base always, router with `noCarveOuts` (see App mode above).
- **`SelectGateway("local")`** is accepted whenever `RulesApply`; an exit-node session refuses it with
  `'this device' is only available in Full tunnel`. On a `LocalExitUnsupported` platform a live pick that crosses the
  connect-time local / non-local boundary (`Session.ConnectLocalTarget`) switches nothing and returns
  `Engine.AppliesAtNextConnect` ("this exit target applies at the next connect — reconnect to switch"), which
  `POST /api/gateway/select` answers as 200 `{ ok, appliesAtNextConnect: true, message }`.

## App routes, tunnel membership and the flow hook

Both hosts read the app routes through `DesktopApp.SessionAppRoutes()`: `AppRoutes.From(Routing.ActiveAppGroups)` (only the
sections that apply — App rules on AND the gateway not in `AppGroupsOff`) — `TunnelApps` (app → its gateway's node id, or
`""` for the follow-target bucket, in first-seen order) and `LocalApps` (the "this device" apps), an app in at most one of
them — for every live session except the exit-node role, which gets `AppRoutes.Empty`. A pure static half,
`SessionAppRoutes(exitNode, appGroups)`, is what the tests pin.

- **Linux.** `ClientHost` wires `IAppSplitTunnel.AppRoutesProvider = () => app.SessionAppRoutes()`. App edits need no
  reconnect: the scope watcher re-reads the routes every ≤ 5 s, so app edits reach new connections live. `LinuxPlatform` is also the session's `IAppFlowGateways` — the source-port slot names the
  node ([below](#linux-ip-rule-and-snat-slots)). Every session start logs a connect note such as
  `app groups: 2 apps via node gw-eu, 1 app via the Connection page target (no node chosen) · 1 app on this device` (the connect-note line kept its label through plan #119 — it names routes, not sections)
  (nothing without app routes).
- **Android — tunnel membership.** `AppHost` wires
  `VpnMembershipProvider = () => AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes())`, read fresh at every
  `Establish()`: an apps-only tunnel → `Allowed` = the tunnel apps (`AddAllowedApplication`); any other session → `Disallowed`
  = the "this device" apps (`AddDisallowedApplication`; idnet's own package is never disallowed, unknown packages are
  skipped with a warning); never both (the builder refuses a mix); both null → every app in the tunnel. Membership changes
  apply at the next connect.
- **Android — owner lookup (API 29+).** `AndroidPlatform : IAppFlowGateways` delegates to the pure
  `AppFlowGatewayResolver` (Client.Core), fed by `AppRoutesProvider = () => app.SessionAppRoutes()`. A NEW flow reads the
  routes live — when no tunnel app is assigned to a node nothing is asked — then
  `ConnectivityManager.getConnectionOwnerUid(TCP|UDP, (source = the tunnel address, source port), (destination, port))` →
  uid (`Process.INVALID_UID` → no opinion) → `PackageManager.getPackagesForUid` (cached 10 min — uids are reused after an
  uninstall) → the first package that is a tunnel app → its gateway's node (`""` → no opinion; never `local`). The answer,
  null included, is cached per flow — protocol + source port + destination + destination port, at most 8 192 flows,
  forgotten after 2 min (UDP) / 30 min (TCP) without a packet; inserting into a full cache drops the expired flows first,
  then the least recently seen — so an app's node change reaches new flows at once while open ones keep their node. A
  lookup exception answers null with at most one warning per minute. JNI posture: the four Java address objects are
  disposed per call and no reference outlives it (plan bug [android-webview-interceptor-jni-sigabrt](https://github.com/idchrono/id-network/issues/2) must not get a new
  suspect). On Android 8–9 the resolver is never built and the hook answers null at once.
- **The resolver is owner-keyed** (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1)): `AppFlowGatewayResolver(ownerOf, appsOf, routes, ownerTtlMs =
  DefaultOwnerTtlMs, reportLocal = false)` — `ownerOf: FlowKey → int?` (Android: uid; macOS: pid), `appsOf: int → app ids`,
  the owner cache trusting an answer for `ownerTtlMs` (default 10 min; macOS passes 30 s, pids are reused much sooner).
  With `ReportLocal` on (settable; macOS turns it on only once the relay is running — see [App mode](#engine-gating)), an owner app in
  `AppRoutes.LocalApps` answers `local`, and flows are resolved while `LocalApps` is non-empty even if no app names a
  node; flipping it clears the flow cache. Android keeps the defaults and behaves as before.
- **macOS.** `ClientHost.WireAppSplitTunnel` wires `MacPlatform` exactly like Linux (`AppRoutesProvider = SessionAppRoutes`,
  inventory → `/api/apps`, the connect note); `MacPlatform.GatewayFor` delegates to one lazily built resolver over a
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
- **The pin.** `MacPlatform.GatewayFor` → `AppFlowGatewayResolver(owner.OwnerPid, owner.AppsOf, routes, ownerTtlMs: 30 s)`:
  per-flow cache, nothing read while no app names a node (and, with `ReportLocal`, no app is on this device); a failing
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
    utun) and only then sets `ReportLocal` — no `PfAppDirect.Install`, no relay port. A re-install (overlay-IP change) keeps
    the running relay; a constructor failure leaves nothing half-started. `RemoveAppDirect` switches the resolver back, strips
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
SNAT slots) + `InstallAppTunnelDefault` (LAN bypass 96 + the masked tunnel-app rule 97) + `InstallAppLocalRule` (drains
every `0x4946` rule a killed or pre-#180 run left — the advertised-LAN drain included — then adds the local rule 98) +
`StartAppScopeWatcher`. The app rules are independent of the base; `Install/RemoveGlobalTunnelDefault` (a live target flip)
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
  nine slots; idnet's own sockets keep `0x4944`.
- **SNAT port-range slots** (`IDNETAPPNAT`, static for the whole app session): nine equal ranges over 1024–65535
  (`AppPortBase` 1024, `AppPortSpan` 7 168, `AppPortRange(slot)` / inverse `AppPortSlot(port)`):

  | slot | mark | SNAT source ports | carries |
  |---|---|---|---|
  | 0 | `0x4945` | 1024–8191 | non-app TCP/UDP entering the TUN (mark 0, destination outside `100.64.0.0/10`), the tunnel apps of the follow-target bucket and of nodes past the 8th → no app opinion |
  | 1 | `0x14945` | 8192–15359 | the 1st exit node the app assignments use |
  | 2 | `0x24945` | 15360–22527 | the 2nd |
  | 3 | `0x34945` | 22528–29695 | the 3rd |
  | 4 | `0x44945` | 29696–36863 | the 4th |
  | 5 | `0x54945` | 36864–44031 | the 5th |
  | 6 | `0x64945` | 44032–51199 | the 6th |
  | 7 | `0x74945` | 51200–58367 | the 7th |
  | 8 | `0x84945` | 58368–65535 | the 8th |
  | local | `0x4946` | — not SNATed into a slot (MASQUERADEd when it leaves the physical interface with the overlay source) | "this device" apps |

  Range 0 is why a slot holds 7 168 ports and not ≈ 8 000: non-app traffic enters the TUN with arbitrary ephemeral ports,
  so it is confined to its own range instead of being mistaken for an app slot. A tunnel app's other protocols take the
  masked `--mark 0x4945/0xffff` SNAT without a port range (iptables accepts ranges only with tcp / udp). The chains
  themselves are listed under [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).
- **Slot table** (`AppGatewaySlots`, one per session): slots 1–8 go to the distinct nodes of the routes in first-seen order and
  are sticky — a node keeps its slot while any assignment uses it. A freed slot keeps pointing at its old node (its open
  connections stay there) until it is reused: a returning node reclaims its own slot, a new node takes a never-used slot
  first, then the oldest-freed one. A ninth node (only a hand-edited file gets there — the API caps app assignments at 8
  distinct nodes) rides slot 0 and the session warns ONCE. The scope watcher updates the table before it marks any scope.
- **Reading it back.** `LinuxPlatform.GatewayFor(flow)` answers the node of slot k ≥ 1 for a TCP/UDP flow whose source is
  the session's overlay IP (the SNAT source) and whose destination is outside `100.64.0.0/10`; slot 0, mesh destinations,
  other sources and protocols, and a session without app mode have no opinion. It is lock-free (one volatile read, then the
  slot snapshot). Because `LinuxPlatform` implements `IAppFlowGateways`, every Linux full-tunnel session gets the hook and a
  fragment table, app assignments or not.
- **Consequences.** During an app session every new non-app internet connection leaving through the TUN is SNATed into
  1024–8191 (7 168 concurrent connections per destination address / port / protocol; mesh traffic keeps its ports). Open
  connections keep their connmark — their old slot, their old node — across a gateway re-assignment; a slot reused after
  more than 8 nodes in ONE session re-points that slot's surviving connections to the new node.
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
* **The escape-healing chain (desktop).** OS network change → platform monitor ([macOS](../../clients/macos-client.md) `SCNetworkReachability`, [Windows](../../clients/windows-client.md) `NotifyRouteChange2`) → `ClientHost` debounce (`NetworkChangeDebounce`, 1.5 s quiet window) → `Engine.ForceReconnect` → the control supervisor re-dials — and BEFORE every re-dial (never the first dial: no routes exist yet there) the `MeshNode.Options.OnBeforeControlReconnect` hook runs `IClientPlatform.RefreshControlEscape()`: re-read the physical gateway off the REAL default route (the `/1` split deliberately never touches 0.0.0.0/0 — a server-address lookup IS poisoned by the split's own `/1`s, the very reason the install-time `_physicalGw`/`_physEgress` captures exist), then converge the escape line delete-then-add; the Windows plan converges to a NO-OP when already current — the terminator of the notification loop its own re-carving opens. Refresh is gated on "an escape is installed right now"; platforms without one answer the interface default (Linux's fwmark rule no handover invalidates, Android reruns the whole VpnService config per change — the pattern's origin). A throwing repair never aborts the attempt — the dial is the fallback, the failure narrates.
* **Doctor corollary.** `server-tcp`'s unreachable hint distinguishes a dead uplink from FM2 via the three-valued `HasDefaultRoute()` probe, and `tun-routing` — the check that reads the escape — is `Unskippable`, so no failed lower gate hides its verdict ([doctor](../observability/diagnostics-doctor.md)).

# Interface

- **Web API.** `GET /api/routing` returns `exitNodes` `{ default, rules: [{ id, pattern, gateway }], apps: [{ app, gateway }], domainOff: [...], appOff: [...] }`
  (the STORED lists, members of switched-off gateways included; `[]` when none), `appRulesEnabled` / `domainRulesEnabled` (always booleans)
  and the other routing slots (`localSubnets`, `observeDns`, `transport`, `dnsMode`, `dnsProviders`). It carries
  **no** `routeMode` — the key it once carried is retired. `PUT` accepts:
  - `appRulesEnabled` / `domainRulesEnabled`: present boolean sets, absent / null keeps; any other type is a 400 (`<key> must be true or false`) before anything is written. They land in the same
    `MergeExitBlock` write as the exit block; a switches-only body goes through the section setters;
  - the retired `routeMode` / `fullTunnel` JSON keys: **silently ignored** — a body carrying them answers 200 and nothing is
    persisted from them (they join the unknown keys the next write drops);
  - `exitNodes.default`: null = auto, `"local"` = this device, a node id = that node;
  - `exitNodes.rules` / `apps` / `domainOff` / `appOff`: a present array replaces (`[]` clears), absent or null keeps. An off-list that is not an array of strings is a 400 (`exitNodes.domainOff must be an array of gateway ids`). They are validated inside the same
    `MergeExitBlock` (with `requireAppGateway` = the platform's `AppExitNodesUnsupported is null`), so
    a 400 caused by any part writes nothing: `rule #N: the gateway must be a non-empty node id`, `app “firefox” is assigned to two gateways: “A” and “B”`,
    `app “firefox” needs an exit node or this device — this host picks a node per app, so there is no follow-the-target section` (only where a node per app can be picked),
    `app assignments can use at most 8 different exit nodes (found N)` (`local` and `""` do not count);
  - host capabilities (plan [macos-app-groups](https://github.com/idchrono/id-network/issues/1), `RoutingApi.HostApps`, run before the first slot is written, so these
    400s also write nothing): an assignment with the `local` gateway on a host with `AppLocalUnsupported` →
    `“this device” is not available on <platform> for app rules — <reason>` (macOS today); an app id starting with `/` on a
    host without `AppPaths` → `app “/x”: paths are not supported on this platform`; every other trimmed, non-empty id goes
    through `IClientPlatform.NormalizeAppId` — its error is the 400 (macOS: `… does not exist on this Mac` /
    `… cannot be resolved on this Mac (…)`), its canonical id is what `MergeExitBlock` stores and checks duplicates on.

  `/api/state` carries neither `routeMode` nor `meshOnly` — both retired with the choice they once reported. `/api/state.platform.appsReason`
  carries why the app rules are unavailable when the host knows (Linux cgroup v1 text); `platform.appExitNodes` is true
  where an app can name its own node (`apps` and `AppExitNodesUnsupported is null`: Linux cgroup v2, Android 10+,
  macOS) and `appExitNodesReason` says why not while the app list itself works (Android 8–9); `platform.appLocal` is true
  where an app may take "this device" (`apps` and `AppLocalUnsupported is null` — false on macOS today, with
  `appLocalReason`), and `platform.appPaths` where an app id may be an absolute executable path (`apps` and `AppPaths`:
  macOS) — see
  [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated). The stats session record follows
  `Engine.SessionInfo.FullTunnel` — true for every non-exit-node session; the appended optional `MeshOnly` slot it once
  carried was deleted with the mode while `FullTunnel` kept its meaning, so persisted stats rows never shifted semantics.
- **CLI**, shared in Client.Core, so it works in every desktop binary:
  - `exit-rules on|off` (aliases `enable|disable`, plan traffic-rules-switches) set the Domain rules switch — applied live
    by a running client — and nothing else;
  - `exit-rules list` prints the Domain rules state (`domain rules: on` / `(off — kept, not applied; …)`), `(off)` on
    switched-off gateways and the `sections off:` line;
  - the CLI never edits app assignments or the App rules switch, and switches no single section (`exit-rules` edits the domain
    rules and the Domain rules switch only).
> **#144 UI:** Connection is a two-column page — Connection settings left; Profile dropdown, DNS summary and conditional Updates right. The primary action stays in the hero. Profiles management moved to `#/profiles`; DNS settings to `#/dns`. The per-plan details below that mention a profiles table, a DNS/Updates card, a fixed connect dock or Capture/Advertised LANs predate #144.

- **Web UI — Connection page** (shared SPA):
  - There is **no routing-mode control** — the connection shape is not selectable. The card's closed "Advanced · applies at
    the next connect" `<details className="conn-advanced">` (plan #74; hidden while no profile exists) holds only the
    `#transport-select` UDP | TCP selector. The hero's mode chip (`#chip-mode`) carries only the exit-node
    role — "EXIT NODE" while the process runs it, no chip otherwise (plan [#165](https://github.com/idchrono/id-network/issues/165)
    retired the "full tunnel" badge from every user-facing copy; *full tunnel* stays this doc's internal name for the shape).
  - The **target picker** (`ExitNodeSetting`, `#gateway-select`) sits in the hoisted connect bar next to the toggle ("Exit node",
    no apply badge; plan #74 split the component by a required `part: "picker" | "status"` prop — the picker rides the bar, the status/hint lines stay in the Connection card, though since plans #92 / #101 the card's `#gateway-status` renders only while the hero prints no exit line at all — the hero names ANY live target (auto-picked or explicit) through its exported `heroExitLine` rule (connected, non-empty `gatewayStatusLine`), and the mirror imports exactly that rule — there is no separate Exit Node card, and the
    Connection page is a single column at every width, ≥1200px included). It is shown always, connected or not.
    Options: "auto (first available)", the exit-nodes (plus an offline stored one), and "this device (direct)"
    where `localTargetOffered` (`platform.localExit === true || platform.apps === true`). A stored `local` the host cannot
    offer stays visible but disabled with the reason. On Android `#gateway-local-hint` reads "this device (direct): only
    the selected apps use the tunnel". A pick does `PUT /api/routing { exitNodes: { default } }` (auto = null), then —
    only while a non-exit-node session is live (`liveFull`) — `POST /api/gateway/select`; an `appliesAtNextConnect` answer
    or an idle / exit-node session toasts "applies at the next connect".
  - A next-connect setting saved mid-session rides the reconnect banner, whose reasons are only **DNS, local subnets and
    transport** (`RECONNECT_REASON_LABEL`); an app or rule edit never raises it.
- **Web UI — Routing page** (`#/routing/<sub>`): sub-tabs **Traffic rules | DNS observation** (the Capture sub-tab was removed in #144; `#/routing/capture` falls back to rules)
  (`RoutingSub = "rules" | "dns" | "capture"`; bare `#/routing` is Traffic rules; an old `#/routing/apps` link opens
  Traffic rules and is rewritten to `#/routing` in place, without a dead Back step). The sub-tab section renders ABOVE the two collapsed LAN cards (order flipped by plan #74), and the one inert state this page has — a host without per-destination routing (`platform.localExit === false`) — states its reason ONCE in a page-level `#routing-inert` banner at the top of the page (plan #74; the per-section hint copies are gone).
  - **Traffic rules** (`TrafficRulesPanel`): ONE bar `#traffic-rules-bar` (no subtitle since plan [#102](https://github.com/idchrono/id-network/issues/102) — the priority sentence lives once in the sub-tab's Hint below, and where the default
    lives is named once by the read-only mirror line directly under the bar) — h2 "Traffic rules" with the on-save badge,
    `#discard-traffic-rules` (confirmed; shown while dirty) and `#save-traffic-rules`, enabled while anything is dirty
    (on Android that means app-rule edits, since the domain rules are inert there) — then
    the read-only **unmatched-traffic line** (`UnmatchedTargetLine`: `div#unmatched-target` with `label[for=exit-default]` +
    readonly `input#exit-default`, "unmatched traffic → auto | <node> | this device (direct)", picked on the Connection
    page; the fallback of both sections, shown in every state including hosts without apps), then
    the **App rules** section, then the **Domain rules** section (`ExitRulesEditor`, without a save of its own —
    [exit-node domain routing](exit-node-domain-routing.md#interface)), then one hint that follows the host (Linux menu
    apps and the `run` helper; "App rules come first"; one sentence that each section and each exit-node subsection has its own "on"
    switch; macOS `#traffic-hint-macos` — "App rules apply to new connections; system background downloads may not be
    attributed to their app (Safari/WebKit are); CLI tools can be added by path." plus the next-connect / live
    wording written for app mode; Android next connect and "outside the tunnel"; no app list).
  - **App rules** (`AppGroupsEditor`, `<h3>App rules`, table `#app-groups`): the section switch `#app-rules-enabled`
    (a kit `Switch` — a `role="switch"` button labelled "on" since plan [#156](https://github.com/idchrono/id-network/issues/156) — in `div.toggle-line.section-switch`, after the h3 with its single apply badge (plan #74: `live` on Linux/macOS with a `wording` override naming the next-connect boundary, `next-connect` elsewhere — the contradictory next-connect/live pair is gone);
    absent in the unavailable variant); while off a dim `#app-rules-off` reads "off — kept, not
    applied; switch on and save to apply" and everything stays editable. Since plan [#119](https://github.com/idchrono/id-network/issues/119) the table holds **static per-gateway sections** shared with the domain table through one `SectionHeaderRow`: one header per advertised gateway + `local` ("this device (direct)") + the follow-target bucket (only where `platform.appExitNodes !== true`, or while data names `""`) + the dimmed offline tail; each header (`#app-section-<gateway>`) carries the gateway's own off switch `#app-section-enabled-<gateway>` ("enable section <label>"; off → `tr.off` on the header and its member rows plus an "off" badge; membership is the `appOff` list, never a stored flag), a member count, a fold chevron (all folded by default, keyed on the gateway id, nothing persisted) and a "+ add app" button `#add-app-<gateway>` (the local section's button is DISABLED with the `appLocalReason` title when `platform.appLocal === false` — the refusal the old gateway picker drew on the option). Headers cannot be renamed or deleted — there is no `#new-app-group`, no `AddAppModal` group select and no gateway `Select` anywhere; `AddRuleModal` is gone too (the domain "+ add rule" appends an inline row straight into its section). Member rows (`tr[data-app]`, label + id + `#app-remove-<id>`; the id alone when the inventory lacks it; no ↑/↓, the order means nothing) sit only under their gateway's header — an app has exactly ONE assignment across all sections.
    `#add-app-<gateway>` opens `AddAppModal` PINNED to that section (title "Add an app — <label>"): no select at all, a search box `#add-app-search` (case-insensitive substring on label and id) over `/api/apps` minus the apps assigned to ANY section (`#add-app-pick-<package>`, `#add-app-empty`, a `#add-app-more` overflow line); a click adds to the draft under the pinned gateway ("… added to “<section>” — press Save to keep it", `#add-app-added`) and the modal stays open, unfolding that section. With `platform.appPaths` (macOS) an "or a program by path" row adds a CLI tool: `#add-app-path` (placeholder `/usr/local/bin/tool`) + `#add-app-path-add` (enabled for a trimmed value starting with `/`; Enter adds too); a path another section already routes is refused ("… already routes via <section> — remove it there first"). The member row shows the path as its label; the server resolves symlinks and refuses a missing file at Save.
  - **Gates.** Without `platform.apps === true` the section shows only `#app-groups-unavailable` (`appsReason` or "app
    selection is not available on this device") and fetches nothing; with it `/api/apps` is fetched once, when the Traffic
    rules sub-tab is first shown. `#app-groups-nodes-unavailable` gives the node reason ("… — apps route through the target
    bucket or out this device"). `#app-groups-empty-warning` ("no app uses the tunnel — every connection
    goes through it") appears on a host without local exit whose target is `local` and whose DRAFT has no active tunnel app
    (`tunnelApps(activeAppSections(draft))` — switching the section or the last tunnel section off raises it): that connect
    is a plain full tunnel with every app in it, so the warning must be impossible to miss.
    `#app-groups-local-unavailable` shows the `appLocalReason` ("… — apps route through an exit node for now")
    while `appLocal === false`. Apply badge: exactly ONE (plan #74) — `live` on Linux and macOS, `next-connect` elsewhere; the `live` tooltip wording names both boundaries (saved edits reach new connections within seconds; switching the section on/off applies at the next connect).
  - **Save** (`saveTrafficRules` in `App.tsx` — the Save bar's WHOLE-DRAFT save; since plan #71 Capture's "add selected to
    rules" no longer runs it but has its own add-only PUT, so pending app edits never ride along — [domain capture mode](domain-capture-mode.md)): ONE `PUT /api/routing { exitNodes: { rules, apps?, domainOff?, appOff? }, appRulesEnabled?, domainRulesEnabled? }` (plan [#119](https://github.com/idchrono/id-network/issues/119)),
    with `apps` / `domainOff` / `appOff` only when their part changed (`appsEdited` / `domainOffEdited` / `appOffEdited` — SET comparison, off-lists order-free) and each section flag only when it differs
    from the saved one, so a rules-only save — or an App-rules-switch-only save — never re-validates app assignments the user
    did not touch. Switched-off sections go out in the off-lists; on gateways carry no entry. A dirty app
    part with a `""` assignment on an `appExitNodes` host toasts "app “X” needs an exit node or this device — open its section and add it there, then save" and sends nothing. One toast (`trafficSavedMessage`): "traffic rules saved — rules apply live"
    ("traffic rules saved" where `localExit === false`), plus, when the app part (assignments, off-lists or the App rules switch) changed —
    comparing the EFFECTIVE views `activeAppSections(exitSaved)` → `activeAppSections(draft)`, so switching App rules or a section
    off reads like removing its apps — on Linux and macOS (which has
    `localExit: true`, so it takes the same branch) "app rules: new
    connections switch within a few seconds (open ones stay where they are)" / "app rules turn on at the next connect" /
    "app rules turn off at the next connect", on Android "app rules apply at the next connect" (+ " (an app's exit-node
    switch changes new connections live)" with `appExitNodes`) or, target "this device" without a tunnel app, "no app
    uses the tunnel — the next connect sends every connection through the mesh".
  - **Unsaved.** `isTrafficDirty` (rules by content AND order against the saved rules; apps and both off-lists as SETS;
    both section switches) drives the bar, the Routing nav dot ("unsaved
    traffic rules") and the `beforeunload` guard — since plan #74 the guard covers EVERY routing draft: the Local subnets / DNS card drafts ride the store's `draftDirty` registry and the combined `isAnyRoutingDraftDirty` predicate drives dot + guard (a DNS-only draft dots the DNS nav item; registration stays in exactly one place);
    Discard (its confirm names "every on/off switch, app and rule")
    restores the switches, assignments, off-lists and rules together.
  - Domain rules, their per-gateway switches (`#domain-rules-enabled`, `#domain-section-enabled-<gateway>`), DNS observation and Capture are
    enabled on every host that routes per destination. `routingInertHint(platform?)` (the only hint in `pages/connection/routingInert.ts`) grays them only on a host with `platform.localExit === false` (Android: "domain rules are not available on <platform> — <reason>; rules are kept, not
    applied") — since plan #74 that reason reads ONCE in the page-level `#routing-inert` banner (the editors still compute `inert` locally but print nothing). The read-only mirror reads "unmatched traffic →
    auto | <node> | this device (direct)" (`unmatchedTargetLabel`), picked on the Connection page.

# Verification

- `FullTunnelEngineTests`: target auto/node (TUN base, router, rule hooks, observation, `local` accepted), target
  `local` (LOCAL base), a `LocalExitUnsupported` platform + `local` + a tunnel app (`AppsOnlyVpn`, the per-app log line,
  no fallback warning) and + only "this device" apps (the plain full-tunnel base with the fallback warning), exit-node
  sessions ignore apps/domains (no rule hooks, `local` refused), live session app routes against a mid-session stored
  change, the flow hook handed over only for rule-applying sessions on an `IAppFlowGateways` host, the connect note.
- `AppFlowGatewayPickTests` / `AppFlowFragmentAffinityTests`: an app node beats a matching rule and the selection, an
  offline id leaves them in charge, the same packets without a hook
  follow the old order, DNS and ICMP never reach the hook; fragments follow their first fragment, nothing is remembered
  without a hook, the table stays bounded. `IpPacketTests`: `TryFlow`.
- `RoutingSettingsTests`: a file carrying the retired `RouteMode` (any value) / `FullTunnel` keys loads as if they were
  absent and both are gone after the next save; the rest of such a file still loads (hot reload included); app
  assignments (round-trip, lenient load, every merge error), a file carrying the retired `Groups` / `AppGroups` keys loads with them silently dropped —
  the stale parts are gone after the next save.
- `LinuxPlatformAppModeTests`, `LinuxLocalExitCommandTests`, `LinuxAppSplitCommandTests`, `AppGatewaySlotsTests`,
  `LinuxAppScopeWatcherTests`, `DiagChecksTunRoutingTests`: app mode in both bases (also with only "this device" apps),
  exact command lists (per-value restores, per-slot SNAT, catch-all, MASQUERADE, rules 96/97/98), base flips leave the app
  rules alone, cleanup removes every app rule, slot assignment /
  stickiness / reuse / overflow, remarking on a gateway change, the probe's verdicts.
- `AppVpnMembershipTests`, `AppFlowGatewayResolverTests`, `AppRoutesTests`: the Android membership split, the owner lookup
  (node, no opinion, shared uid, cache hits, UDP / TCP expiry, 8 192 cap, rate-limited warning, routes change → new flows
  only), the routes split and the connect-note text.
- `DesktopWebApiTests`: `GET /api/routing` emits neither `routeMode` nor `fullTunnel` and a `PUT` carrying them answers 200
  persisting nothing; app assignments
  replace / keep / clear, each 400, a bad rule leaves the assignments unwritten, the platform flags
  (`appLocal` / `appLocalReason` / `appPaths`), `local` and path ids refused, normalized ids stored.
- macOS (plans [macos-app-groups](https://github.com/idchrono/id-network/issues/1) + [#19](https://github.com/idchrono/id-network/issues/19), fixtures + on-host facts from plan [#45](https://github.com/idchrono/id-network/issues/45)), all off-macOS: `MacSocketOwnerTests` (PCB-list parser over **sanitized real macOS 26.6.2 dumps** committed under `tests/IdNet.Tests/Fixtures/` — recorded unprivileged, kernel lengths / kinds / counts / ports verbatim, addresses and pids synthetic with classes and equalities kept; layout-derived `PcbBlob`s stay for malformed / truncated / unknown-kind cases and for the delegated `so_e_pid` ≠ `so_last_pid` entry, which an unprivileged setter cannot put into a real dump (a root re-record stands as a manual check) —, 50 ms reuse, `AppIdForExecutable`),
  `BinaryPlistTests`, `MacAppInventoryTests`, `MacPlatformTests` (capabilities, `NormalizeAppId` / `RealPath`, `GatewayFor`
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
   `MeshNodeLocalEgressTests` (local app beats node rule, node app beats local rule, defaults, fragments, destinations never
   handed to the sink, live wiring), `FullTunnelEngineTests` (app mode with a `ReflectingPlatform`: TUN base, no carve-outs,
   install / rollback / teardown, `ConnectAppMode` gating), `AppFlowGatewayResolverTests` (owner TTL, `ReportLocal`).
- Switches (plans traffic-rules-switches + [#119](https://github.com/idchrono/id-network/issues/119)): `RoutingSettingsTests` (section and gateway off-list round-trip, keys omitted when on,
  `AppliedRules` / Domain off / observe-only, `ActiveAppGroups` under every combination, hot reload, the retired `Groups` / `AppGroups` keys dropped), `FullTunnelEngineTests` (switched-off sections
  count as absent for `ConnectAppsOnlyVpn` / `SessionAppRoutes` / `ConnectAppMode`),
  `DesktopWebApiTests` + goldens (`routing-switches`, `routing-bad-switch`, `routing-check-rules-off`), Vitest `traffic-switches.test.tsx`.
- Vitest: `app-groups.test.tsx`, `exit-rules.test.tsx`,
  `hash-a11y.test.tsx` (labels and `#/routing/apps`), `apply-semantics.test.tsx`, `store.test.ts`, `utils.test.ts`; plan #74 added `glossary-sweep.test.tsx` (the canonical wordings, retired forms pinned absent), `connection-hierarchy.test.tsx` (picker in the bar, profiles above the card, the closed Advanced fold), `routing-inert-banner.test.tsx` (one banner + page order, Android hosts only), `app-rules-badge.test.tsx` (single badge per platform), `unsaved-guard.test.tsx` (every routing draft + `beforeunload`), `add-app-cap.test.tsx` (200-candidate render cap).
- Still manual (plans): on a real Linux cgroup v2 host each app section's apps show their node's exit IP, "this device" apps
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

- Out of scope (plans): domain rules on Android (VpnService bakes routes at `Establish()`); app rules on Windows (no app
  inventory) and on Linux cgroup v1; on macOS NetworkExtension / signed `.app` attribution, process-tree tracking and
  IPv6 per-app routing; a per-app "auto" gateway (an app takes "this device", a node or — where a node per app cannot
  be picked — the follow-target bucket); CLI editing of app assignments; per-app statistics, per-app DNS and IPv6 inside the tunnel.
- Builds on [exit-node domain routing](exit-node-domain-routing.md), [local exit node](local-exit-node.md),
  [domain capture mode](domain-capture-mode.md),
  [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) / [Android tunnel membership](../../clients/android-client.md) /
  [macOS client](../../clients/macos-client.md#app-groups-app-identity-and-the-local-relay).
- No protocol or server change: an app's node is decided on the client and its traffic reaches that node as ordinary
  exit traffic.

# Leak guard

Full tunnel's premise — internet rides the tunnel — is what the **leak guard** enforces in the OS firewall (plan [#123](https://github.com/idchrono/id-network/issues/123)): a full-tunnel connect arms it, the "this device" target never does (its internet is not the tunnel's job to carry) — and since [#172](https://github.com/idchrono/id-network/issues/172) the guard YIELDS to it actively: a press under that target, an idle target switch (the `RoutingSettings.Changed` event, no session needed) and a start with it as default each lift any standing block (see [leak guard](leak-guard.md)).
