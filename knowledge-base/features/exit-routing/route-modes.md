---
type: Domain
title: Route modes (Full tunnel / Mesh only)
description: One explicit route mode in routing.json (full | mesh) decides at connect time whether a session routes internet traffic or stays mesh-only. Full tunnel applies the app rules (app groups, each with ONE gateway — an exit node, this device, or not chosen), then the per-domain exit rules, then one unmatched-traffic target (auto | node | this device) — each section and each group with its own on/off switch (off = kept, not applied) — with keyless inference from FullTunnel, unknown stored values read as mesh, the FullTunnel:false mirror, the Linux SNAT port-range slots, the Android VPN membership + owner-uid lookup and the macOS socket-owner lookup (PCB list → pid → bundle id / path; "this device" through the pf-fed local relay in app mode, implemented but disabled) that carry an app's gateway, and the Android mesh fallback for target "this device" without a tunnel app.
tags: [client, tunnel, routing, gateway, linux, android, macos, windows]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-29T08:19:09Z }
sources:
  - id: plan-switches
    resource: plans/features/traffic-rules-switches.md
    title: Traffic rules switches — "App groups" → "App rules", section switches (AppRulesEnabled / DomainRulesEnabled) and per-group Enabled, ActiveAppGroups / ActiveTunnelApps for every app-route reader, the unmatched-traffic line above App rules
  - id: plan-macos
    resource: plans/features/macos-app-groups.md
    title: Feature plan macos-app-groups (owner lookup + node pinning; app mode with direct verdicts carried by the local relay, gated on the macOS 26 relay spike; the reflection design failed)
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
    title: PfAppDirect — the third /etc/pf.conf marker block (no rdr + rdr on lo0 to the relay port in the translation section, pass route-to (lo0 127.0.0.1) half at the end, HasSkipLo0 refusal)
  - id: mac-relay
    resource: src/IdNet.Client.Mac/MacLocalRelay.cs
    title: MacLocalRelay — Handle (WriteBack / Consumed / Dropped), TCP pending table + 127.0.0.1 listener + IP_BOUND_IF splice, UDP sessions per source port, ICMP echo relay, drop counters
  - id: socket-marking
    resource: src/IdNet.Core/Net/SocketMarking.cs
    title: SocketMarking.TryBindInterface — IP_BOUND_IF on macOS
  - id: mac-probe
    resource: src/IdNet.Core/Net/MacProbe.cs
    title: HasAppDirectBlock / AppDirectVerdict — the doctor's reading of the app-direct block
  - id: plan-app-groups
    resource: plans/features/traffic-rules-app-groups.md
    title: Feature plan traffic-rules-app-groups (app groups with their own gateway, the new rule order, Linux SNAT slots, Android membership + owner lookup, the Traffic rules sub-tab)
  - id: plan
    resource: plans/archive/features/full-tunnel-app-domain-rules.md
    title: Archived feature plan full-tunnel-app-domain-rules (two modes, rule order, unmatched target, Linux re-slot, Routing → Apps)
  - id: plan-selector
    resource: plans/archive/features/route-mode-selector.md
    title: Archived predecessor plan route-mode-selector (the one explicit RouteMode key; its four-mode model was replaced)
  - id: plan-combobox
    resource: plans/archive/tasks/route-mode-combobox.md
    title: Archived task plan route-mode-combobox — the Routing mode control is a native select with a description line
  - id: type
    resource: src/IdNet.Client.Core/Storage/RouteMode.cs
    title: RouteMode { Full, Mesh } + RouteModes wire names / Parse / TryParse / ToWire / IsRemoved
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RouteMode key, keyless inference, unknown → mesh + warning, RouteModeStored, SetRouteMode + error texts, FullTunnel mirror + SetFullTunnel shim, AppGroups / TunnelApps / LocalApps
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: ConnectRouteMode (Android this device + no tunnel app → mesh), ConnectAppsOnlyVpn / AppsOnlyVpn, ConnectAppMode, SessionAppRoutes, /api/state routeMode + platform.appsReason / appExitNodes / appExitNodesReason / appLocal / appLocalReason / appPaths
  - id: caps
    resource: src/IdNet.Client.Core/App/HostCapabilities.cs
    title: AppRoutes (TunnelApps → node id or "", LocalApps), IAppSplitTunnel.AppRoutesProvider, IAppFlowGateways (may answer local), IAppLocalEgress
  - id: membership
    resource: src/IdNet.Client.Core/App/AppVpnMembership.cs
    title: Android VPN membership — Allowed (apps-only VPN) or Disallowed ("this device" apps), never both
  - id: resolver
    resource: src/IdNet.Client.Core/App/AppFlowGatewayResolver.cs
    title: Per-flow app gateway (Android 10+ uid, macOS pid) — owner → app ids → tunnel app → node (or local with ReportLocal); flow cache 8 192 (UDP 2 min / TCP 30 min idle), owner cache DefaultOwnerTtlMs 10 min (macOS 30 s)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectParams.RouteMode / AppsOnlyVpn / AppMode, AppModeFor + Engine.AppMode, RulesApply gating, FlowGatewayHookFor, the advertised-subnet hand-off, EffectiveDefault (missing = auto), wantLocalBase, SelectGateway("local") + AppliesAtNextConnect
  - id: platform-seam
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: AppExitNodesUnsupported (default reason), AppLocalUnsupported / AppPaths / NormalizeAppId (defaults null / false / unchanged), AdvertisedSubnetsChanged (default no-op), TunnelRouting.AdvertisedSubnets
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: Options.FlowGatewayFor — the app step first in PickExitPeer (skipped inside live advertised LAN subnets), fragment affinity; Options.LocalEgress / the live LocalEgress property, LocalGatewayId, PickEgressPeer / RuleOrDefaultEgress, the reflected counter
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
    title: app mode in both bases, IAppFlowGateways (source port → node), the "this device" rule and its advertised-LAN rules kept in sync
  - id: slots
    resource: src/IdNet.Client.Linux/AppGatewaySlots.cs
    title: Slot table — slots 1–8 per distinct node, sticky, oldest-freed reuse, a ninth node → slot 0
  - id: watcher
    resource: src/IdNet.Client.Linux/LinuxAppScopeWatcher.cs
    title: scope → mark diff (a group gateway change remarks the scope), ≤ 5 s safety rescan
  - id: linux-ops
    resource: src/IdNet.Client.Linux/LinuxRoutingOps.cs
    title: InstallAppTunnelDefault = LAN bypass 96 + masked app rule 97; InstallAppLocalRule / AddAppLocalSubnet / RemoveAppLocalSubnet
  - id: probe
    resource: src/IdNet.Core/Net/LinuxProbe.cs
    title: Doctor rule parsing — the "this device" rules at 98 / 97 are current, the old prio-101 app rule is debris
  - id: host
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: route-mode CLI dispatch, Linux AppRoutesProvider = SessionAppRoutes, the "app groups:" connect note, AppsUnsupported
  - id: droid-host
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: Android VpnMembershipProvider = AppVpnMembership.For(AppsOnlyVpn, SessionAppRoutes) + AppRoutesProvider for the owner lookup
  - id: droid-platform
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: Establish bakes Allowed (AddAllowedApplication) or Disallowed (AddDisallowedApplication) packages; IAppFlowGateways on API 29+ (GetConnectionOwnerUid); AppExitNodesUnsupported below Android 10
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing routeMode slot (400 for removed and unknown names), fullTunnel alias, exitNodes.appGroups (+ HostAppGroups — local / path 400s, normalized ids), allowedApps → 400
  - id: api-tunnel
    resource: src/IdNet.Client.Core/Web/Api/TunnelApi.cs
    title: POST /api/gateway/select answers AppliesAtNextConnect as 200 { appliesAtNextConnect, message }
  - id: cli
    resource: src/IdNet.Client.Core/Cli/RouteModeCommand.cs
    title: route-mode [full|mesh]; removed names exit 2 with the "was removed" message
  - id: cli-exit-rules
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules on|off (aliases enable|disable) set the Domain rules switch; list shows it and the (off) groups; list banner only in mesh
  - id: ui-selector
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ConnectionCard.tsx
    title: '"Routing mode" native select (#route-mode) with two options, #route-mode-desc, #route-mode-pending'
  - id: ui-picker
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodeSetting.tsx
    title: Full-tunnel target picker (auto / nodes / this device) — the Connection card's "Exit node" line under Transport — persisting ExitNodes.Default and live-selecting
  - id: ui-traffic-rules
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx
    title: Routing → Traffic rules sub-tab — ONE Save / Discard bar, the unmatched-traffic line (UnmatchedTargetLine), App rules above Domain rules, one hint
  - id: ui-app-groups
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AppGroupsEditor.tsx
    title: App rules section — app groups table (AppGroupHeaderRow with its group switch, NewAppGroupModal), the section switch, capability gates, drafts
  - id: ui-add-app
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AddAppModal.tsx
    title: '"+ add app" modal — group select, search over the inventory minus the apps already in a group, the "add by path" row with platform.appPaths'
  - id: ui-gateway-options
    resource: src/IdNet.Client.Core/Web/ui/src/components/GatewayOptions.tsx
    title: AppGatewayOptions — follow the Connection page target / this device / nodes, gated by platform.apps, appLocal and appExitNodes (appLocalWhy)
  - id: ui-save
    resource: src/IdNet.Client.Core/Web/ui/src/App.tsx
    title: saveTrafficRules — ONE PUT with exitNodes.appGroups only when the app part is dirty
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: ROUTE_MODES, nextConnectRouteMode / routeModePending (saved app groups), isTrafficDirty / isAppGroupsDirty, tunnelApps, trafficSavedMessage, unmatchedTarget / unmatchedTargetLabel, localTargetOffered
  - id: ui-inert
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/meshOnly.ts
    title: MESH_ONLY_HINT + routingInertHint (mesh, or a host without per-destination routing)
  - id: tests
    resource: tests/IdNet.Tests/RouteModeEngineTests.cs
    title: Mode matrix (Full + target auto/node/local, Android per-app VPN + the no-tunnel-app fallback, exit-node sessions, session app routes, the flow-hook gate, the advertised-subnet hand-off) — plus RoutingSettingsTests, RouteModeCliTests, DesktopWebApiTests, AppFlowGatewayPickTests, AppFlowFragmentAffinityTests, AppGatewaySlotsTests, Linux*Tests, AppVpnMembershipTests, AppFlowGatewayResolverTests, ui route-mode / app-groups tests
---

# Purpose

How this machine routes its traffic while connected is ONE explicit choice, stored in the `RouteMode` key of
[routing.json](routing-settings.md) and picked in the Connection page's "Routing mode" select of the shared web UI (or with
the `route-mode` CLI). Every client (Linux, macOS, Windows, Android) gets the same select. There are two modes:

- **Full tunnel** (`full`) routes internet traffic. It applies the app groups and the per-domain exit rules in one fixed
  order and sends everything else to one explicit target.
- **Mesh only** (`mesh`) joins the mesh and touches nothing else on the host ([mesh-only mode](mesh-only-mode.md)).

History: plan route-mode-selector (archived) introduced the key with four mutually exclusive modes. Plan
full-tunnel-app-domain-rules removed the two middle ones, the former "apps" and "domains" modes; their app list and domain
rules now apply inside Full tunnel. A stored `apps` / `domains` value now reads as Mesh only (see [Storage](#storage)). Plan
traffic-rules-app-groups turned the flat app list into **app groups** — a name plus ONE gateway, like the domain groups — so
an app can leave through its own exit node, and merged the Routing page's Rules and Apps sub-tabs into one **Traffic rules**
sub-tab with one Save. Plan traffic-rules-switches renamed its "App groups" section **App rules** (code identifiers and JSON
keys keep "app groups"), gave App rules and Domain rules each an on/off switch and every app group and domain group its own
switch (see [Section and group switches](#section-and-group-switches)), and moved the read-only "unmatched traffic →" line
to the top of the sub-tab.

Switching modes never clears anything: the app groups, the rules, the domain groups, the on/off switches and
`ExitNodes.Default` all stay stored. The mode applies at **connect time only**. A live session keeps the mode it connected with, and a change applies
at the next connect.

# The rule order in Full tunnel

For internet-bound traffic of a Full-tunnel session, the first match wins:

1. **An app in an active app group** (routing.json `ExitNodes.AppGroups`, edited in Routing → Traffic rules → App rules;
   active = the App rules section on AND the group on — an app of an off group counts as in no group) → the group's
   gateway, for ALL of that app's internet traffic — even to a domain whose rule says otherwise:
   - **an exit node** → through that node. While it is offline (not advertised) the app's flows fall through to step 2,
     then the picked node, then auto;
   - **this device** (`local`) → direct, outside the tunnel;
   - **not chosen** (`""` — a group migrated from the old flat app list, or one saved on a host that cannot pick a node per
     app) → the tunnel, through a matching node rule › the picked node › auto (the old "selected app" behaviour).
2. **A matching domain rule** ([exit-node domain routing](exit-node-domain-routing.md); only while the Domain rules section
   is on AND the rule's group is on) → a node rule sends it through the
   tunnel via that node; a `local` rule sends it direct ([local exit node](local-exit-node.md)).
3. **Everything unmatched** → the **target** picked on the Connection page, stored as `ExitNodes.Default`:

   | `ExitNodes.Default` | target | routing base |
   |---|---|---|
   | missing | **auto** — the first available exit-node | TUN-default (catch-all into the tunnel, direct carve-outs for `local` rules) |
   | a node id | that node | TUN-default |
   | `"local"` | **this device (direct)** | LOCAL-default (direct by default, per-destination into-tunnel routes for node rules) |

Decided before the order, for every app: LAN traffic (`LocalSubnets` bypass) stays physical, mesh traffic stays in the mesh,
and a destination inside a LAN subnet some gateway advertises ([LAN access](lan-subnet-access.md)) goes to that subnet's
advertiser — only it can reach that LAN, so it outranks an app group's node too. On Linux a "this device" app still reaches
the mesh and the advertised LANs; on Android it is outside the VPN and reaches neither. Exit-node sessions ignore apps and
domains exactly as before.

Pinning a flow to its app's node needs the app's identity on the data path, which packets inside the tunnel do not carry:
Linux encodes the group's node in the SNAT source-port range ([Linux slots](#linux-ip-rule-and-snat-slots)), Android 10+
asks the system which app owns each new flow ([owner lookup](#app-routes-vpn-membership-and-the-flow-hook)), macOS reads
the socket's owner from the kernel's PCB list ([macOS owner lookup](#macos-owner-lookup-and-the-local-relay)). Only IPv4
TCP/UDP flows carry it: a node group's other traffic (ICMP…) enters the tunnel without a node of its own (node rule › picked
node › auto).

```mermaid
flowchart LR
  M{route mode} -->|full| A{app group?}
  A -->|node X| N["node X (offline: rule › picked › auto)"]
  A -->|this device| D1[direct, outside the tunnel]
  A -->|not chosen| T1[tunnel: node rule › picked node › auto]
  A -->|no| R{domain rule?}
  R -->|node| T2[tunnel via that node]
  R -->|local| D2[direct]
  R -->|none| U[target: auto / node / this device]
  M -->|mesh| X[mesh only]
```

## Per platform

A platform that can do only part of the order applies that part:

| | Linux (cgroup v2) | Linux (cgroup v1) | macOS | Windows | Android 10+ | Android 8–9 |
|---|---|---|---|---|---|---|
| App rules — app groups (`platform.apps`) | ✅ systemd scopes, live edits | — (`appsReason`) | ✅ `.app` bundles + CLI tools by path (`platform.appPaths`), per new flow | — (no app inventory) | ✅ VPN membership, next connect | ✅ VPN membership, next connect |
| A group's own exit node (`platform.appExitNodes`) | ✅ SNAT port-range slot | — | ✅ socket-owner (pid) lookup per new flow | — | ✅ owner-uid lookup per new flow | — (`appExitNodesReason`) |
| Group gateway "this device" (`platform.appLocal`) | ✅ direct; mesh + advertised LANs stay reachable | — | ⏸ implemented (app mode + local relay) but **disabled** — `appLocalReason` until the macOS 26 relay spike passes | — | ✅ outside the VPN, no mesh | ✅ outside the VPN, no mesh |
| Domain rules, DNS observation, capture | ✅ | ✅ | ✅ | ✅ | — (`localExitReason`) | — (`localExitReason`) |
| Target "this device (direct)" | ✅ LOCAL base | ✅ LOCAL base | ✅ LOCAL base (app mode: TUN base + local relay) | ✅ LOCAL base | ✅ = only the tunnel apps use the VPN | ✅ = only the tunnel apps use the VPN |
| Mesh only | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |

- **Linux (cgroup v2)**: `IClientPlatform.AppExitNodesUnsupported` = `AppSplitUnsupported` (null). Saving the app groups
  requires a gateway on every group (a node or this device); a migrated not-chosen group keeps working until its app part
  is saved again.
- **Linux (cgroup v1), Windows**: no app list, so the App rules section is inactive (`appsReason` on cgroup v1, else
  "app selection is not available on this device") and Full tunnel = domain rules + target. On Windows Full tunnel
  behaves like the former domain mode — target "this device" → LOCAL base, auto/node → TUN base with direct carve-outs.
  The interface default of `AppExitNodesUnsupported` ("choosing an exit node per app is not available on this platform")
  covers Windows and test fakes.
- **macOS** (plan macos-app-groups): `MacPlatform` is an `IAppSplitTunnel` + `IAppFlowGateways` + `IAppLocalEgress`;
  `AppExitNodesUnsupported` is null, `AppPaths` true, and `AppLocalUnsupported` = `AppLocalPendingReason` ("this device for
  app groups on macOS is awaiting verification on macOS 26"). So today a group can name a node (or keep "follow the
  Connection page target"), "this device" is refused, and app mode never starts: the session uses the same bases as Windows
  (target "this device" → LOCAL base, auto/node → TUN base with direct `/32` carve-outs for `local` rules) and the per-flow
  hook pins the flows that DO enter the utun. Consequences until app mode is enabled: under target "this device" only
  traffic routed into the tunnel (node-rule destinations) can be pinned, and on the TUN base a `local` rule's carve-out
  route still takes a node app's flow to that destination direct. App-group edits reach new flows live (the resolver reads
  the routes per new flow). See [macOS owner lookup and the local relay](#macos-owner-lookup-and-the-local-relay).
- **Android** (`Platform.LocalExitUnsupported` set — VpnService bakes routes at `Establish()`): domain rule controls are
  disabled with `platform.localExitReason`. Which apps use the VPN is baked at `Establish()` (next connect) from the app
  groups: target "this device" + a tunnel app → an apps-only VPN (`AddAllowedApplication` for the tunnel apps, everything
  else direct); any other Full session → every app except the "this device" apps (`AddDisallowedApplication`). Target
  "this device" with no tunnel app → the connect runs mesh only and logs why (see [Connect](#connect-the-effective-mode)).
  Android 10+ (API 29) pins each new flow to its group's node with `ConnectivityManager.getConnectionOwnerUid`; Android 8–9
  lack that call — the node options are disabled with "choosing an exit node per app needs Android 10 or newer", and a
  group there keeps or is saved with "follow the Connection page target", the one way to put apps into the tunnel.

The DNS mode (`system` / `direct-doh`, [client DNS modes](../system-dns/client-dns-modes.md)) stays independent of the
route mode; Mesh only still forces zone-only DNS.

# Storage

- **Key and wire names.** `RouteMode` holds `full | mesh` (`RouteModes` in `Storage/RouteMode.cs`, `Names = "full or mesh"`).
  Parsing is trimmed and case-insensitive. `RouteModes.IsRemoved` recognises the removed names `apps` / `domains` only so
  the CLI and the API can say "was removed" instead of "unknown".
- **Reading the key** (`TryLoadAll` → `ReadRouteMode`, the same path for the watcher hot reload):
  - absent → inference: `FullTunnel: false` → `mesh`, otherwise `full`. The app groups, the rules and the default are no
    inference inputs any more.
  - a known name → that mode.
  - present but unknown, including the removed `apps` / `domains` and garbage → **`mesh`**, with one warning per distinct
    value: `routing.json: route mode '<x>' is no longer supported — reading it as mesh only; pick Full tunnel to route internet traffic`.
    The next save of any slot rewrites it canonically.
- **Writing.** `full` is written as NO key (the pre-feature shape; a keyless file without `FullTunnel:false` infers it
  again). `mesh` is written as `"RouteMode": "mesh"` plus the `FullTunnel: false` mirror, so an older build that reads the
  file keeps mesh-only working. Downgrade compatibility beyond that is not a goal.
- **`RouteModeStored`** is false only while the mode is a not-yet-frozen inference: a keyless file that infers `mesh`.
- **`SetRouteMode(string)`** rejects the removed names with `route mode '<x>' was removed — use full or mesh`
  (`RemovedRouteModeError`) and every other unknown name with `unknown route mode '<x>' — use full or mesh`
  (`UnknownRouteModeError`), writing nothing.
- **Derived getters.** `RoutingSettings.FullTunnel` is `RouteMode != Mesh`; `MeshOnly => !FullTunnel`.
- **`SetFullTunnel` shim.** Unchanged signature and contract, so the Android legacy migration and the web API's
  `fullTunnel` alias still call it: `false` selects `mesh`; `true` selects `full` only from `mesh`, a no-op otherwise.
- **`ExitRulesEnabled`** is round-tripped verbatim and read by nothing. The exit-routing policy is always compiled
  (`ApplyPolicyLocked`); the engine decides per session. It does not drive the Domain rules switch below (a stale `false`
  from an old file never switches domain rules off).
- **`AppRulesEnabled` / `DomainRulesEnabled`** and the per-group `Enabled` — the switches of
  [Section and group switches](#section-and-group-switches); missing = on, only `false` is written.
- **`ExitNodes.Default`** is the Full-tunnel target: missing = auto, `"local"` = this device, a node id = that node.
- **`ExitNodes.AppGroups`** holds the app groups (`[{ "Name", "Gateway", "Apps" }]`), with the top-level `AllowedApps`
  written as a mirror of the tunnel apps; a pre-app-groups `AllowedApps` list loads as one group "Apps" — file shape,
  migration and the save-time limits (unique names, one group per app, at most 8 distinct nodes) are in
  [routing settings](routing-settings.md).

Upgrade consequences, by design (plan Risks):

- former `apps` / `domains` files come up in Mesh only; the user picks Full tunnel again;
- a former domain-mode user without a stored default gets target `auto` and must pick "this device" to keep
  direct-by-default;
- former `full` users: their stored rules and app list start applying, and DNS observation runs in every Full session
  that wishes it;
- a keyless file no longer turns app split on from a non-empty `AllowedApps` (an Android legacy allowlist keeps every app
  in the VPN until "this device" is picked);
- a flat `AllowedApps` list (plan full-tunnel-app-domain-rules) becomes ONE app group "Apps" whose gateway is
  `ExitNodes.Default` when that is a node id, else not chosen — its apps keep using the tunnel exactly as before; on hosts
  that pick a node per app the next save of the app groups asks for a gateway. An older build rewriting the file drops
  `ExitNodes.AppGroups`, but the `AllowedApps` mirror keeps the tunnel apps, so the next upgrade migrates them back;
- downgrading from plan traffic-rules-switches: an older build ignores `AppRulesEnabled` / `DomainRulesEnabled` and the
  group `Enabled` field and drops them on its next write, so every switched-off section and group comes back on. Because
  `AllowedApps` mirrors only the ACTIVE tunnel apps, the apps of off groups are not routed by the older build.

## Section and group switches

Plan traffic-rules-switches. A rule or an app applies only when its **section** is on AND its **group** is on; off keeps
everything stored, listed and editable.

| switch | storage ([routing.json](routing-settings.md)) | API (`/api/routing`) | CLI | effect when off | applies |
|---|---|---|---|---|---|
| App rules section | `AppRulesEnabled` (missing = on) | `appRulesEnabled` | — | every app counts as in no group | like any app-group edit (below) |
| one app group | `ExitNodes.AppGroups[].Enabled` | `exitNodes.appGroups[].enabled` | — | that group's apps count as in no group | like any app-group edit |
| Domain rules section | `DomainRulesEnabled` (missing = on) | `domainRulesEnabled` | `exit-rules on\|off` | no rule matches; observation only from `ObserveDns` | live, no reconnect |
| one domain group | `ExitNodes.Groups[].Enabled` | `exitNodes.groups[].enabled` | — (`list` shows `(off)`) | its rules never match | live, no reconnect |

- **Domain side**: `RoutingSettings.AppliedRules` skips the rules of off groups and `ApplyPolicyLocked` applies none while
  Domain rules is off; `Default` (the target) is untouched. The usual `Policy.Changed` hot swap carries it into a live
  Full-tunnel session — the rule hooks, the observation wish and the `LocalExitRouter` "this device" carve-outs all follow.
- **App side**: `RoutingSettings.ActiveAppGroups` (App rules on → the enabled groups; off → none) and `ActiveTunnelApps`
  feed every app-route reader — `DesktopApp.SessionAppRoutes()` (Linux scope watcher, macOS resolver, Android VPN
  membership), `ConnectRouteMode`, `ConnectAppsOnlyVpn` and `ConnectAppMode`. `AppGroups` / `TunnelApps` stay the stored
  values the API and the UI show. Timing is today's app-group timing: "any active tunnel app vs none" applies at the next
  connect; other changes reach a live Linux / macOS session within seconds; Android bakes membership at the next connect.
- The Android "this device + no tunnel app → mesh" fallback counts only ACTIVE tunnel apps, so switching the last tunnel
  group (or App rules) off there makes the next connect mesh only, with the same UI warning.

# Connect: the effective mode

`DesktopApp.ConnectRouteMode()` turns the stored mode into the mode a connect runs with:

| stored mode | condition | effective mode | log |
|---|---|---|---|
| `mesh` | — | `mesh` (`MeshOnly = true`) | — |
| `full` | exit-node session | `full` (it ignores apps/domains anyway) | — |
| `full` | `Platform.LocalExitUnsupported` set (Android), `ExitNodes.Default == "local"`, no active tunnel app (`RoutingSettings.ActiveTunnelApps` empty — "this device" groups do not count, their apps go direct anyway, and neither do switched-off groups or a switched-off App rules section) | `mesh` (`MeshOnly = true`) | `route mode: unmatched traffic goes direct and no app group uses the tunnel — this session runs mesh only (only the mesh is reachable, internet goes direct)` |
| `full` | otherwise | `full` | — |

`DesktopApp.ConnectAppsOnlyVpn()` computes the session's **`AppsOnlyVpn`** flag: a non-exit-node Full session on a
platform with `LocalExitUnsupported` whose stored default is `local` and where an active app group uses the tunnel (`ActiveTunnelApps`
non-empty). Both travel in `ConnectParams` (`RouteMode` default `Full`, `MeshOnly`, `AppsOnlyVpn`). `Engine.RouteMode`
reports the live session's effective mode (`Mesh` for any mesh-only session, null while idle); `Engine.AppsOnlyVpn` /
`DesktopApp.AppsOnlyVpn` the live flag (false while idle).

# Engine gating

`ConnectParams.RulesApply = RouteMode == Full && !ExitNode && !MeshOnly` is the one per-session gate. The mesh-only branch
of `PumpAsync` is not touched.

- **Rule hooks.** `GatewayCandidatesFor` / `RuleGatewaysFor` are handed to the `MeshNode` when `RulesApply` is true.
- **App flow hook.** `MeshNode.Options.FlowGatewayFor = Engine.FlowGatewayHookFor(p, platform)`: the platform's
  `IAppFlowGateways.GatewayFor` when `RulesApply` holds and the platform implements it (Linux; Android, where it answers
  null below API 29; macOS), else null — mesh-only and exit-node sessions, the server's embedded exit node and Windows
  pay one null check per packet and parse nothing. The contract: an answer is a node id, null (no opinion) or — macOS app
  mode only — `Gateway.Local` (`"local"`, `MeshNode.LocalGatewayId`); Linux and Android never answer `local` (their "this
  device" apps never enter the TUN), and without a wired `LocalEgress` a `local` answer falls through like an offline node.
- **App mode** (plan macos-app-groups; only a platform implementing `IAppLocalEgress`, i.e. macOS, and only once its
  `AppLocalUnsupported` is null — not yet). `DesktopApp.ConnectAppMode()` (non-exit-node, stored mode Full, an
  `IAppLocalEgress` platform, `AppLocalUnsupported` null, `AppRoutes.From(Routing.ActiveAppGroups)` non-empty) sets
  `ConnectParams.AppMode`; `Engine.AppModeFor(p, platform)` re-checks `AppMode && RulesApply` plus the platform half at
  connect and `Engine.AppMode` reports the live flag (false while idle). An app-mode session always takes the TUN base,
  builds `LocalExitRouter(…, noCarveOuts: true)` (it tracks the effective default for `ActiveGatewayNodeId` but never installs
  or removes a route), then calls `IAppLocalEgress.InstallAppDirect(routing)`; on success the engine wires
  `MeshNode.LocalEgress = platform.Reflect` (on macOS: hand the packet to the local relay) and logs
  `app mode: direct traffic is reflected through pf (target auto|node|this device)` (log text unchanged since the reflection
  design). A failed install calls `RemoveAppDirect`, logs an error and keeps the session up without the relay (direct
  verdicts then go through the tunnel). The 5 s overlay-IP
  watch re-installs the block for a new overlay address (a failure unwires the sink). Teardown clears the sink and calls
  `RemoveAppDirect`. A live target flip in app mode changes only the default verdict — no route moves. Entering or leaving
  app mode (any app in any group vs none) applies at the next connect.
- **The pick.** `MeshNode.PickExitPeer(destination, flow)` walks: **the app's node** (only with a flow — a non-DNS IPv4
  TCP/UDP packet that `IpV4.TryFlow` parsed into a `FlowKey`; skipped without asking the host when a live advertised LAN
  subnet contains the destination; an offline, unknown or `local` answer falls through) → rule gateways → advertised LAN
  subnet (longest prefix) → preferred → policy candidates → anchor → first available. Without a flow (no hook, DNS, ICMP…,
  the "active gateway" state read) the walk is exactly the pre-app-groups one, and `ActiveGatewayNodeId` still reports the
  selection; a `local` id simply falls through.
- **Local egress.** With a `LocalEgress` sink wired (`MeshNode.Options.LocalEgress`, or the live `MeshNode.LocalEgress`
  property the engine sets in app mode), a full tunnel's non-DNS packet to a non-mesh, non-advertised-LAN destination goes
  through `PickEgressPeer`: the app's answer first (a live node, or `local`), then `RuleOrDefaultEgress` — the first live or
  `local` matching rule, then the preference (`"local"` → local), then the policy candidates (a `local` default counts only
  while no runtime preference is set). A local verdict is handed to the sink instead of a peer and counted (`reflected=N`
  in the minute `stats:` line, `TrafficCounters.ReflectedPackets` — the name predates the relay; it counts packets handed
  to the sink; not in `/api/stats`). So a local app beats a node rule
  and a node app beats a local rule. Mesh members, overlay addresses, DNS and advertised LAN subnets are decided as before
  and never handed to the sink. Not wired → today's branch behind one null check.
- **Fragments.** Only a first fragment carries the ports. When the hook routes one, `FragmentAffinity` remembers its node
  by (source, destination, protocol, IP identification) for 5 s (at most 1 024 datagrams, oldest evicted) and the later
  fragments follow it while that node still advertises, so a large app datagram never splits across two exits. A local
  verdict is remembered as `LocalGatewayId`, so its fragments go to the sink too. Only a hooked node (or one with a
  `LocalEgress` sink) allocates the table.
- **DNS observation.** The observation wish, observe-only capture, the `onForwardedAnswer` recording hook and
  `DnsStatus.ObservationActive` require `RulesApply` ([domain capture mode](domain-capture-mode.md)).
- **Hot reload.** `OnExitRoutingChanged` returns early for sessions without `RulesApply`. App-group edits do not go
  through it (the policy fingerprint ignores them): the Linux scope watcher and the Android / macOS owner lookups read the session's
  app routes live, and the Android VPN membership waits for the next connect.
- **Advertised LANs.** `Engine.OnAdvertisedSubnetsChanged` re-applies the local-exit router and, for every `RulesApply`
  session, calls `IClientPlatform.AdvertisedSubnetsChanged()` (default no-op; Linux re-syncs the "this device" apps'
  advertised-LAN rules in either base). The session's `TunnelRouting.AdvertisedSubnets` is a live reader of the node's
  advertised LANs.
- **Routing base.** `EffectiveDefault(preferred) = preferred ?? ExitRouting.Default` (missing = auto) and
  `wantLocalBase = RulesApply && EffectiveDefault == local`. On a `LocalExitUnsupported` platform the LOCAL base is not
  available: an `AppsOnlyVpn` session logs `local exit: unmatched traffic of non-selected apps goes direct (per-app VPN)`
  (Info), any other session warns `local exit node not supported on <platform>: <reason> — falling back to full tunnel`.
  `LocalExitRouter` is created when `RulesApply` holds and the platform supports per-destination routing, with
  `missingDefault: null` (auto), so its own mode decision agrees with `wantLocalBase`. An app-mode session ignores
  `wantLocalBase`: TUN base always, router with `noCarveOuts` (see App mode above).
- **`SelectGateway("local")`** is accepted whenever `RulesApply`; mesh-only and exit-node sessions refuse it with
  `'this device' is only available in Full tunnel`. On a `LocalExitUnsupported` platform a live pick that crosses the
  connect-time local / non-local boundary (`Session.ConnectLocalTarget`) switches nothing and returns
  `Engine.AppliesAtNextConnect` ("this exit target applies at the next connect — reconnect to switch"), which
  `POST /api/gateway/select` answers as 200 `{ ok, appliesAtNextConnect: true, message }`.

## App routes, VPN membership and the flow hook

Both hosts read the app groups through `DesktopApp.SessionAppRoutes()` (the successor of the flat-list
`SessionAllowedApps`): `AppRoutes.From(Routing.ActiveAppGroups)` (only the groups that apply — App rules on AND the group
on) — `TunnelApps` (app → its group's node id, or `""` when not
chosen, in group order) and `LocalApps` (the "this device" apps), an app in at most one of them (the first group wins) —
while the **live session's** effective mode is `Full` (the stored mode answers only while idle), `AppRoutes.Empty` for
mesh and exit-node sessions. A pure static half, `SessionAppRoutes(live, exitNode, stored, groups)`, is what the tests pin.

- **Linux.** `ClientHost` wires `IAppSplitTunnel.AppRoutesProvider = () => app.SessionAppRoutes()`. A stored mode switch
  made mid-session never flips the live app mode; the scope watcher re-reads the routes every ≤ 5 s, so app-group edits
  reach new connections live. `LinuxPlatform` is also the session's `IAppFlowGateways` — the source-port slot names the
  node ([below](#linux-ip-rule-and-snat-slots)). Every session start logs a connect note such as
  `app groups: 2 apps via node gw-eu, 1 app via the Connection page target (no node chosen) · 1 app on this device`
  (nothing without app routes).
- **Android — VPN membership.** `AppHost` wires
  `VpnMembershipProvider = () => AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes())`, read fresh at every
  `Establish()`: an apps-only VPN → `Allowed` = the tunnel apps (`AddAllowedApplication`); any other session → `Disallowed`
  = the "this device" apps (`AddDisallowedApplication`; idnet's own package is never disallowed, unknown packages are
  skipped with a warning); never both (the builder refuses a mix); both null → every app in the VPN. Membership changes
  apply at the next connect.
- **Android — owner lookup (API 29+).** `AndroidPlatform : IAppFlowGateways` delegates to the pure
  `AppFlowGatewayResolver` (Client.Core), fed by `AppRoutesProvider = () => app.SessionAppRoutes()`. A NEW flow reads the
  routes live — when no tunnel app's group names a node nothing is asked — then
  `ConnectivityManager.getConnectionOwnerUid(TCP|UDP, (source = the VPN address, source port), (destination, port))` →
  uid (`Process.INVALID_UID` → no opinion) → `PackageManager.getPackagesForUid` (cached 10 min — uids are reused after an
  uninstall) → the first package that is a tunnel app → its group's node (`""` → no opinion; never `local`). The answer,
  null included, is cached per flow — protocol + source port + destination + destination port, at most 8 192 flows,
  forgotten after 2 min (UDP) / 30 min (TCP) without a packet; inserting into a full cache drops the expired flows first,
  then the least recently seen — so a group's node change reaches new flows at once while open ones keep their node. A
  lookup exception answers null with at most one warning per minute. JNI posture: the four Java address objects are
  disposed per call and no reference outlives it (plan bug android-webview-interceptor-jni-sigabrt must not get a new
  suspect). On Android 8–9 the resolver is never built and the hook answers null at once.
- **The resolver is owner-keyed** (plan macos-app-groups): `AppFlowGatewayResolver(ownerOf, appsOf, routes, ownerTtlMs =
  DefaultOwnerTtlMs, reportLocal = false)` — `ownerOf: FlowKey → int?` (Android: uid; macOS: pid), `appsOf: int → app ids`,
  the owner cache trusting an answer for `ownerTtlMs` (default 10 min; macOS passes 30 s, pids are reused much sooner).
  With `ReportLocal` on (settable; macOS turns it on only after the relay and its pf block are installed), an owner app in
  `AppRoutes.LocalApps` answers `local`, and flows are resolved while `LocalApps` is non-empty even if no group names a
  node; flipping it clears the flow cache. Android keeps the defaults and behaves as before.
- **macOS.** `ClientHost.WireAppSplitTunnel` wires `MacPlatform` exactly like Linux (`AppRoutesProvider = SessionAppRoutes`,
  inventory → `/api/apps`, the connect note); `MacPlatform.GatewayFor` delegates to one lazily built resolver over a
  `MacSocketOwner` — [below](#macos-owner-lookup-and-the-local-relay).

## macOS owner lookup and the local relay

Darwin has no cgroups, no `fwmark` and no iptables, and pf cannot match a process, so the app is named per flow on the
packet that already reached the utun (the Android 10+ design), and a direct verdict leaves through the daemon's **local
relay** (`MacLocalRelay`) on sockets scoped to the physical uplink. Everything is root-only and needs no NetworkExtension,
kext, Developer ID or Full Disk Access.

- **Identity** (`MacSocketOwner`, `src/IdNet.Client.Mac`). A new flow `(protocol, source = the overlay IP, source port)` →
  one `sysctlbyname("net.inet.tcp.pcblist_n" | "net.inet.udp.pcblist_n")` → the pure `ParsePcbList` (kind-tagged,
  length-prefixed `xinpgen` / `xinpcb_n` / `xsocket_n` records, unknown kinds skipped; a malformed blob throws
  `PcbListFormatException`) → `OwnerPid`: the socket with that local port and address (exact address beats UDP
  `INADDR_ANY`; a connected socket must also match the flow's destination, so a TIME_WAIT predecessor never answers) →
  `so_e_pid` when non-zero and different from `so_last_pid` (a delegated socket), else `so_last_pid`; pid 0 → no owner.
  A parsed snapshot per protocol is reused for 50 ms (`SnapshotReuseMs`), so a burst of new flows costs one sysctl; a miss
  in a reused snapshot re-reads once.
- **pid → app id** (`AppsOf` / `AppIdForExecutable`). `proc_pidpath` → `realpath` → the **outermost** `.app` on the path →
  its `CFBundleIdentifier` (cached per bundle path; `Google Chrome Helper` inside `Google Chrome.app` → `com.google.Chrome`),
  else the real executable path itself (`/usr/bin/curl`). Group app ids on macOS are therefore bundle ids or absolute paths.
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
  per-flow cache, nothing read while no group names a node (and, with `ReportLocal`, no app is on this device); a failing
  sysctl or an unknown layout answers null with at most one warning per minute — the session keeps the plain pick order.
  ICMP and other non-TCP/UDP traffic never reaches the hook.
- **App mode — the local relay** (implemented, **disabled**: `AppLocalUnsupported` = `AppLocalPendingReason` until the
  relay spike on a macOS 26 host — plan step 9 — proves the path end to end). In app mode (see
  [Engine gating](#engine-gating)) every direct verdict — a "this device" app, a `local` domain rule, target "this
  device" — is made per flow in the `MeshNode` and handed to the `LocalEgress` sink, `MacPlatform.Reflect`, which asks
  `MacLocalRelay.Handle` (synchronous, never throws, copies what it keeps — the span is the TUN pump's pooled buffer) what
  to do with the packet: `WriteBack`, `Consumed` or `Dropped`.

  ```mermaid
  flowchart LR
    A[app] --> U[utun] --> H{owner → group}
    H -->|node| M[mesh / group's node]
    H -->|local| R[MacLocalRelay.Handle]
    R -->|TCP: WriteBack| W[MacTun.Write back into the utun] --> PF["PfAppDirect: route-to lo0 + rdr → 127.0.0.1:P"] --> L["relay listener ⇄ IP_BOUND_IF socket"] --> E[en0 → internet]
    R -->|"UDP / ICMP echo: Consumed"| S["relay's own IP_BOUND_IF socket"] --> E
    S -->|"reply synthesized → utun write"| A
  ```

  - **TCP.** `Handle` answers `WriteBack` for every IPv4 TCP packet; a SYN without ACK first records
    `source port → (destination, port)` in a pending table (8 192 entries, 30 s TTL, last SYN wins). `Reflect` then writes
    the packet back into the session's utun (`MacTun.Write`: the `UtunFraming` AF header + one write). The kernel sees it
    arrive IN on the utun from the session's own overlay address, where the `PfAppDirect` block `route-to`s it onto `lo0`
    and `rdr`s it there to the relay's listener on `127.0.0.1:<P>` (an ephemeral port). The kernel completes the app's
    handshake; the accepted connection's peer port claims the pending entry (none or expired → RST via `SO_LINGER` 0, the
    app retries), an upstream socket scoped to the WAN with `IP_BOUND_IF` (`SocketMarking.TryBindInterface`; macOS scoped
    routing then ignores the utun `/1`s, and a socket the kernel would not scope is refused) connects to the original
    destination within 10 s (failure → RST), and both directions are spliced with half-close (the `Socks5Server` pump,
    copied); a reset on one leg resets the other. The relay's replies go to the overlay address — a local one — so they stay
    on `lo0`, pf undoes the `rdr` and the app's socket receives them.
  - **UDP.** No pf at all (one `rdr` port cannot tell several destinations of one source port apart — pf's state keys
    collide). An unfragmented datagram is `Consumed`: it goes out the session of its overlay source port — one unconnected
    `IP_BOUND_IF` socket per port, `SendTo` any destination (endpoint-independent). Each session's receive loop builds the
    reply with `UdpOverIpv4.Build(remote, overlay, remote port, app port)`, fills in the UDP checksum and writes it into the
    utun, the path every inbound mesh packet takes. Sessions close after 2 min without a datagram either way (swept every
    30 s); past 1 024 sessions the least recently used one is closed.
  - **ICMP echo.** An unfragmented echo request is `Consumed` and sent out one `SOCK_DGRAM` / `IPPROTO_ICMP` socket per
    relay (same factory); the request is remembered as (remote, id, seq) for 10 s (1 024 entries), and the reply is rebuilt
    with the app's ORIGINAL id and sequence and written into the utun.
  - **Dropped:** IP fragments of UDP / ICMP, other IP protocols (GRE, ESP — other VPN clients), ICMP other than echo and
    malformed packets — counted per reason and warned at most once a minute. With target "this device" + app groups that is
    all such host traffic.

  The `PfAppDirect` block:

  ```
  # idnet app direct begin — managed by the idnet client; do not edit between markers
  no rdr on lo0 inet proto tcp from <overlay>/32 to { <overlay>/32, 127.0.0.0/8 }
  rdr on lo0 inet proto tcp from <overlay>/32 to any -> 127.0.0.1 port <P>          ← translation section (before the first filter rule)
  # idnet app direct end
  …
  # idnet app direct begin — managed by the idnet client; do not edit between markers
  pass in quick on <utun> route-to (lo0 127.0.0.1) inet proto tcp from <overlay>/32 to ! 100.64.0.0/10 keep state   ← end of file
  # idnet app direct end
  ```

  Two halves under ONE marker pair because pf refuses a file whose translation rules follow a filter rule and the stock
  file has Apple's `anchor "com.apple/*"`; the `rdr` half is placed by `PfDnsRedirect.InsertInTranslationSection` (which
  never splits an idnet-managed block). There is no `nat` line. The `no rdr` keeps the app's own traffic to its overlay
  address and to loopback out of the redirect; mesh traffic (`100.64.0.0/10`) and peers' packets the engine writes into
  the utun (a peer's source) never match the pass rule. pf must filter `lo0`: `PfAppDirect.Install` refuses a pf.conf with
  `set skip on lo0` (also in a `{ … }` list or via the `lo` group — `HasSkipLo0`) with `pf skips lo0 ("set skip on lo0"
  in /etc/pf.conf) — the app-direct relay needs pf on lo0`, and the session runs without "this device" for app groups.

  `MacPlatform.InstallAppDirect` takes the WAN from the server escape route (`route -n get -inet <server>`, a utun answer
  is refused), starts a `MacLocalRelay` scoped to it (`if_nametoindex`; its replies go to the session's utun), calls
  `PfAppDirect.Install(utun, overlay, relay.Port)` (strip-first, write, `pfctl -f`, `PfDnsRedirect.EnsurePfEnabled`), and
  only then sets `ReportLocal` on; a relay started by a failing call is disposed before the error propagates. A re-install
  (overlay-IP change) keeps the running relay and rewrites only the block. `RemoveAppDirect` switches the resolver back
  first, then `PfAppDirect.Remove` (best effort), then disposes the relay (every listener, connection and session closes).
  No relay or no utun → `Reflect` drops the packet, warned at most once a minute.

  **Limitations.** TCP is terminated locally: the kernel completes the app's handshake before the relay connects upstream,
  so a refused or unreachable destination shows up as a reset after "connected", and TCP options (window scaling, ECN,
  MSS) are negotiated per leg. UDP / ICMP fragments and every protocol other than TCP, UDP and ICMP echo are dropped (see
  above). Cost: direct TCP crosses user space three times (utun read, write back, splice), UDP and ICMP echo twice.

  > History: the first phase-2 design **reflected** direct packets — written back into the utun, then
  > `pass in … route-to (<wan> <gw>)` + a `nat` line took them out en0. It FAILED on macOS 26.6.2 (arm64, 2026-10-29): pf
  > NATed the SYN out and its state reached ESTABLISHED, but xnu never delivered the un-NATed SYN-ACK to the app's socket —
  > it does not locally deliver an inbound packet whose destination pf rewrote from one local address (the WAN's) to
  > another (the overlay's), unlike FreeBSD. IP forwarding, the Application Firewall and NECP filters were ruled out. The
  > relay replaced it (plan macos-app-groups, "Host verification & rollback").
- **Without app groups** nothing changes on macOS: the LOCAL / TUN base with carve-outs, no `PfAppDirect` block, no sink.
- **Cleanup.** `MacPlatform.CleanupRouting` (`cleanup-routing`) also runs `PfAppDirect.Remove()`, next to `PfDnsRedirect` and
  `PfNat`. The doctor's routing probe (`MacPlatform.RoutingProbe`) reads `/etc/pf.conf`: `MacProbe.HasAppDirectBlock` +
  `AppDirectVerdict` — the block is expected while the platform has it installed (`AppDirectInstalled`), and a leftover
  ("… run cleanup-routing") otherwise; either mismatch fails the probe.
- **Limits.** IPv4 only (the macOS full tunnel is the IPv4 `/1` split); Safari / WebKit and `nsurlsessiond` background
  transfers may resolve to system binaries rather than the app; a reused pid within 30 s can misattribute a new flow;
  attribution is per connection, so open connections keep their verdict when a group changes.

## Linux `ip rule` and SNAT slots

App mode (a cgroup v2 host whose app routes name any app — through the tunnel OR on this device) starts in BOTH bases —
`SetupFullTunnel` (TUN) and `SetupLocalExitBase` (LOCAL): `BeginAppSession` → base setup → `SetupAppMode` (the chains and
SNAT slots) + `InstallAppTunnelDefault` (LAN bypass 96 + the masked tunnel-app rule 97) + `InstallAppLocalRule` (drains
every `0x4946` rule a killed run left, adds the local rule 98) + one 97 rule per advertised LAN for the "this device" apps +
`StartAppScopeWatcher`. The app rules are independent of the base; `Install/RemoveGlobalTunnelDefault` (a live target flip)
toggle only the prio-100 catch-all and never touch them.

| prio | rule | constant |
|---|---|---|
| 96 | LAN bypass `to <LocalSubnet> lookup main` | `Rt.PrioLanBypass` |
| 97 | tunnel apps `fwmark 0x4945/0xffff lookup 200` (one rule for every slot) + per advertised LAN `to <cidr> fwmark 0x4946/0xffff lookup 200` (the "this device" apps keep reaching it through the tunnel) | `Rt.PrioAppTunnel` |
| 98 | direct carve-outs `to <ip>/32 lookup main` (`local` rules on the TUN base) + the "this device" apps `fwmark 0x4946/0xffff lookup main` | `Rt.PrioDirect` |
| 99 | idnet's own marked sockets → main (loop avoidance) | `Rt.PrioMarked` |
| 100 | catch-all into table 200 (TUN base) / per-domain into-tunnel `/32`s (LOCAL base) | `Rt.PrioTunnel` |
| 101 | advertised LAN subnets into the tunnel (LOCAL base) | `Rt.PrioTunnelSubnet` |

- LAN bypass beats every app rule, so the LAN stays physical for every app. The tunnel-app rule beats the direct
  carve-outs, so a node or not-chosen app enters the tunnel even for a `local` domain. The "this device" rule at 98 sends
  those apps out the main table before the catch-all and the into-tunnel rules; the mesh stays reachable through the main
  table's overlay route and the advertised LANs through their rules at 97, which `AdvertisedSubnetsChanged` keeps equal to
  the directory's live list in both bases (a failed add is retried on the next change).
- **Marks** (`Rt`): tunnel slot k → `0x4945 | k << 16` (`AppTunnelMark`; slot 0 is `Rt.AppMark` = `0x4945`), "this
  device" → `0x4946` (`AppLocalMark`). The rules compare the low 16 bits (`AppMarkMask` = `0xffff`), so one rule routes all
  nine slots; idnet's own sockets keep `0x4944`.
- **SNAT port-range slots** (`IDNETAPPNAT`, static for the whole app session): nine equal ranges over 1024–65535
  (`AppPortBase` 1024, `AppPortSpan` 7 168, `AppPortRange(slot)` / inverse `AppPortSlot(port)`):

  | slot | mark | SNAT source ports | carries |
  |---|---|---|---|
  | 0 | `0x4945` | 1024–8191 | non-app TCP/UDP entering the TUN (mark 0, destination outside `100.64.0.0/10`), the tunnel apps of not-chosen groups and of nodes past the 8th → no app opinion |
  | 1 | `0x14945` | 8192–15359 | the 1st exit node the app groups use |
  | 2 | `0x24945` | 15360–22527 | the 2nd |
  | 3 | `0x34945` | 22528–29695 | the 3rd |
  | 4 | `0x44945` | 29696–36863 | the 4th |
  | 5 | `0x54945` | 36864–44031 | the 5th |
  | 6 | `0x64945` | 44032–51199 | the 6th |
  | 7 | `0x74945` | 51200–58367 | the 7th |
  | 8 | `0x84945` | 58368–65535 | the 8th |
  | local | `0x4946` | — not SNATed into a slot (MASQUERADEd when it leaves the physical interface with the overlay source) | "this device" groups |

  Range 0 is why a slot holds 7 168 ports and not ≈ 8 000: non-app traffic enters the TUN with arbitrary ephemeral ports,
  so it is confined to its own range instead of being mistaken for an app slot. A tunnel app's other protocols take the
  masked `--mark 0x4945/0xffff` SNAT without a port range (iptables accepts ranges only with tcp / udp). The chains
  themselves are listed under [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).
- **Slot table** (`AppGatewaySlots`, one per session): slots 1–8 go to the distinct nodes of the routes in group order and
  are sticky — a node keeps its slot while any group uses it. A freed slot keeps pointing at its old node (its open
  connections stay there) until it is reused: a returning node reclaims its own slot, a new node takes a never-used slot
  first, then the oldest-freed one. A ninth node (only a hand-edited file gets there — the API caps app groups at 8
  distinct nodes) rides slot 0 and the session warns ONCE. The scope watcher updates the table before it marks any scope.
- **Reading it back.** `LinuxPlatform.GatewayFor(flow)` answers the node of slot k ≥ 1 for a TCP/UDP flow whose source is
  the session's overlay IP (the SNAT source) and whose destination is outside `100.64.0.0/10`; slot 0, mesh destinations,
  other sources and protocols, and a session without app mode have no opinion. It is lock-free (one volatile read, then the
  slot snapshot). Because `LinuxPlatform` implements `IAppFlowGateways`, every Linux full-tunnel session gets the hook and a
  fragment table, app groups or not.
- **Consequences.** During an app session every new non-app internet connection leaving through the TUN is SNATed into
  1024–8191 (7 168 concurrent connections per destination address / port / protocol; mesh traffic keeps its ports). Open
  connections keep their connmark — their old slot, their old node — across a group gateway change; a slot reused after
  more than 8 nodes in ONE session re-points that slot's surviving connections to the new node.
- **Crash recovery.** Teardown deletes the masked tunnel-app rule AND the previous build's exact `fwmark 0x4945` rule at 97
  (`AppTunnelDefaultDeleteCommands`), drains every `fwmark 0x4946/0xffff` rule at 98 and 97 (`AppLocalDrainCommands`, delete
  until absent — no CIDR needs to be known) and the old slots of earlier builds (LAN bypass at 98 = `Rt.LegacyPrioLanBypass`,
  the app rule at 101 = `Rt.LegacyPrioAppTunnel`, always with the fwmark selector). `cleanup-routing` runs the same app-mode
  teardown first, then drains every rule at 96 and 98 with selector-less deletes (`NetCommand.UntilFails`).
- The doctor's routing probe (`LinuxProbe.Assess`) judges the two-mode shapes: mesh = nothing of ours (a "this device" rule
  counts as a leftover); full = the fwmark escape is mandatory, the app rules — tunnel apps at 97 (masked, or the previous
  exact form), "this device" at 98 and their LAN rules at 97 — are reported in the healthy detail, and an app rule at 101
  is debris ([diagnostics doctor](../diagnostics/diagnostics-doctor.md)).

More on the app mechanics (scopes, chains, marking, `run` helper): [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).

# Interface

- **Web API.** `GET /api/routing` returns `routeMode` (`full` | `mesh`), a derived `fullTunnel` (`mode != mesh`),
  `exitNodes.appGroups` (`[{ name, gateway, apps, enabled }]`, `[]` when none; gateway `""` = not chosen; the STORED
  groups, off ones included), `appRulesEnabled` / `domainRulesEnabled` (always booleans) and `allowedApps`, a read-only
  mirror of the stored tunnel apps (omitted while empty). `PUT` accepts:
  - `appRulesEnabled` / `domainRulesEnabled` and every group's `enabled`: present boolean sets, absent / null keeps (a
    group without `enabled` is on); any other type is a 400 (`<key> must be true or false`,
    `exitNodes.groups[i].enabled must be true or false`) before anything is written. They land in the same
    `MergeExitBlock` write as the exit block; a switches-only body goes through the section setters;
  - `routeMode`: a non-string is a 400 (`routeMode must be a string — use full or mesh`); `apps` / `domains` are a 400
    (`route mode '<x>' was removed — use full or mesh`); any other unknown name is a 400
    (`unknown route mode '<x>' — use full or mesh`);
  - it is validated with the other 400-capable slots before anything is written; JSON null means absent;
  - `fullTunnel` is still accepted as an alias through the shim, and ignored when `routeMode` is present;
  - `exitNodes.default`: null = auto, `"local"` = this device, a node id = that node;
  - `exitNodes.appGroups`: a present array replaces (`[]` clears), absent or null keeps. It is validated inside the same
    `MergeExitBlock` as `groups` / `rules` (with `requireAppGateway` = the platform's `AppExitNodesUnsupported is null`), so
    a 400 caused by any part writes nothing: `app group #N: the name must not be empty`,
    `an app group named “X” already exists` (case-insensitive), `app “firefox” is in two groups: “A” and “B”`,
    `app group “X” needs an exit node or this device` (only where a node per app can be picked),
    `app groups can use at most 8 different exit nodes (found N)` (`local` and `""` do not count);
  - any `allowedApps` key is a 400 `allowedApps was replaced by exitNodes.appGroups`, checked with the other pre-write
    validations;
  - host capabilities (plan macos-app-groups, `RoutingApi.HostAppGroups`, run before the first slot is written, so these
    400s also write nothing): a group whose gateway is `local` on a host with `AppLocalUnsupported` →
    `app group “X”: this device is not available on <platform> — <reason>` (macOS today); an app id starting with `/` on a
    host without `AppPaths` → `app “/x”: paths are not supported on this platform`; every other trimmed, non-empty id goes
    through `IClientPlatform.NormalizeAppId` — its error is the 400 (macOS: `… does not exist on this Mac` /
    `… cannot be resolved on this Mac (…)`), its canonical id is what `MergeExitBlock` stores and checks duplicates on.

  `/api/state.routeMode` is the live effective mode (`full` / `mesh`), omitted while idle. `/api/state.platform.appsReason`
  carries why the app groups are unavailable when the host knows (Linux cgroup v1 text); `platform.appExitNodes` is true
  where an app group can name its own node (`apps` and `AppExitNodesUnsupported is null`: Linux cgroup v2, Android 10+,
  macOS) and `appExitNodesReason` says why not while the app list itself works (Android 8–9); `platform.appLocal` is true
  where an app group may take "this device" (`apps` and `AppLocalUnsupported is null` — false on macOS today, with
  `appLocalReason`), and `platform.appPaths` where an app id may be an absolute executable path (`apps` and `AppPaths`:
  macOS) — see
  [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated).
- **CLI**, shared in Client.Core, so it works in every desktop binary:
  - `<binary> route-mode` prints `route mode: full|mesh`, with ` (inferred — not stored yet)` when applicable;
  - `<binary> route-mode full|mesh` sets it: `route mode set to <mode> — applies at the next connect`;
  - `route-mode apps|domains` exits 2 with `error: route mode '<x>' was removed — app and domain rules now apply in full tunnel; use 'route-mode full' or 'route-mode mesh'`;
    another unknown name exits 2 with the error plus usage; extra arguments exit 2 with usage. Validation runs before the
    store is opened, so nothing is written;
  - `exit-rules on|off` (aliases `enable|disable`, plan traffic-rules-switches; before it they exited 2 with "replaced by
    route modes") set the Domain rules switch — applied live by a running Full-tunnel client — and add a
    `(route mode is mesh — 'route-mode full' applies the rules)` line in mesh;
  - `exit-rules list` prints `(not applied — route mode is mesh; the settings below are kept, 'route-mode full' applies them)`
    only in mesh, then the Domain rules state (`domain rules: on` / `(off — kept, not applied; …)`) and `(off)` on
    switched-off groups;
  - the CLI never edits app groups or the App rules switch, and switches no single group (`exit-rules` edits the domain
    groups and rules and the Domain rules switch only).
- **Web UI — Connection page** (shared SPA):
  - "Routing mode": a native `<select id="route-mode">` inside `label.conn-setting` with a next-connect badge and two
    options, "Full tunnel" and "Mesh only" (`ROUTE_MODES`). A pick is saved optimistically with `PUT {routeMode}` and
    reverted with a toast on failure. `#route-mode-desc` spells out the stored mode (`MODE_WORDS`: "full tunnel — selected
    apps and domain rules first, the rest to the target below" / "mesh only — peers reachable by overlay IP, nothing else
    on this machine is touched"). The select's `aria-describedby` is `route-mode-desc`, plus `route-mode-pending` while
    rendered.
  - `#route-mode-pending` appears while the live session runs another mode than the next connect would. The comparison uses
    the effective next-connect mode (`nextConnectRouteMode`: mesh for a host without local exit + target `local` + no tunnel
    app in the SAVED active app groups (`activeAppGroups(exitSaved)`) — " (unmatched traffic goes direct and no app group
    uses the tunnel)"), so the Android
    fallback never reads as pending and an unsaved app-group draft never changes it. The reconnect banner reason is
    "routing mode".
  - The **target picker** (`ExitNodeSetting`, `#gateway-select`) is the Connection card's third setting line, "Exit node",
    under Transport (no apply badge; its status/hint lines sit under it — there is no separate Exit Node card, and the
    Connection page is a single column at every width, ≥1200px included). It is shown in Full tunnel, connected or not,
    and replaced by the dim mesh-only hint in Mesh only. Options: "auto (first available)", the exit-nodes (plus an offline stored one), and "this device (direct)"
    where `localTargetOffered` (`platform.localExit === true || platform.apps === true`). A stored `local` the host cannot
    offer stays visible but disabled with the reason. On Android `#gateway-local-hint` reads "this device (direct): only
    the selected apps use the tunnel". A pick does `PUT /api/routing { exitNodes: { default } }` (auto = null), then —
    only while a Full session is live — `POST /api/gateway/select`; an `appliesAtNextConnect` answer or an idle/mesh
    session toasts "applies at the next connect".
- **Web UI — Routing page** (`#/routing/<sub>`): sub-tabs **Traffic rules | DNS observation | Capture**
  (`RoutingSub = "rules" | "dns" | "capture"`; bare `#/routing` is Traffic rules; an old `#/routing/apps` link opens
  Traffic rules and is rewritten to `#/routing` in place, without a dead Back step).
  - **Traffic rules** (`TrafficRulesPanel`): ONE bar `#traffic-rules-bar` (subtitle "app rules first, then the domain rules —
    the rest goes to the target picked on the Connection page") — h2 "Traffic rules" with the on-save badge,
    `#discard-traffic-rules` (confirmed; shown while dirty) and `#save-traffic-rules`, enabled while anything is dirty and
    the stored mode is not Mesh only (on Android that means app-rule edits, since the domain rules are inert there) — then
    the read-only **unmatched-traffic line** (`UnmatchedTargetLine`: `div#unmatched-target` with `label[for=exit-default]` +
    readonly `input#exit-default`, "unmatched traffic → auto | <node> | this device (direct)", picked on the Connection
    page; the fallback of both sections, shown in every state including Mesh only and hosts without apps), then
    the **App rules** section, then the **Domain rules** section (`ExitRulesEditor`, without a save of its own —
    [exit-node domain routing](exit-node-domain-routing.md#interface)), then one hint that follows the host (Linux menu
    apps and the `run` helper; "App rules come first"; one sentence that each section and each group has its own "on"
    switch; macOS `#traffic-hint-macos` — "App rules apply to new connections; Safari/WebKit and system
    background downloads may not be attributed to their app; CLI tools can be added by path." plus the next-connect / live
    wording written for app mode; Android next connect and "outside the VPN"; no app list).
  - **App rules** (`AppGroupsEditor`, `<h3>App rules`, table `#app-groups`): the section switch `input#app-rules-enabled`
    (a checkbox in `label.toggle-line.section-switch` labelled "on", after the h3 with its next-connect / live badges;
    disabled in Mesh only; absent in the unavailable variant); while off a dim `#app-rules-off` reads "off — kept, not
    applied; switch on and save to apply" and everything stays editable. Like the domain groups — header rows
    (`AppGroupHeaderRow`: the group switch `app-group-enabled-<uid>` first ("enable group <name>"; off → `tr.off` on the
    header and its member rows plus an "off" badge), fold chevron, all folded by default and name-keyed; the name committed on blur / Enter, empty reverts, a duplicate
    toasts + reverts; the gateway select; the app count; delete, confirmed when non-empty, the members go with it) and
    member rows (label + id + `#app-remove-<id>`; the id alone when the inventory lacks it); no ↑/↓, the order means
    nothing. `#new-app-group` ("+ new group") opens `NewAppGroupModal` (name + gateway; it starts on the live pick when that is a node,
    else the first node, else this device — on a host without `appExitNodes` on "follow the Connection page target").
    `#add-app` (disabled until a group exists) opens `AddAppModal`: a group select `#add-app-group` (the last group used,
    else the first), a search box `#add-app-search` (case-insensitive substring on label and id) over `/api/apps` minus the
    apps already in ANY group; a click adds to the draft ("… added to “G” — press Save to keep it", `#add-app-added`) and
    the modal stays open. With `platform.appPaths` (macOS) an "or a program by path" row adds a CLI tool: `#add-app-path`
    (placeholder `/usr/local/bin/tool`) + `#add-app-path-add` (enabled for a trimmed value starting with `/`; Enter adds
    too), added to the draft like a pick; a path already in any group is refused ("… is already in “G”"). The member row
    shows the path as its label; the server resolves symlinks and refuses a missing file at Save.
  - **Gateway options** (`AppGatewayOptions`): "follow the Connection page target" (listed for a `""` group or on a host
    without `appExitNodes`, selectable only there — elsewhere disabled, and the row highlights "pick an exit node", which
    Save refuses), "this device (own internet)" (needs `platform.apps`; on Android titled "outside the VPN — no mesh
    access"; with `platform.appLocal === false` listed — so a stored pick still renders — but disabled as "this device (own
    internet) — not available here", titled with `appLocalReason` (`appLocalWhy`); an absent `appLocal` keeps the apps-only
    gate), then the nodes (`appGatewayOptionIds`: live gateways, rule gateways, the default and every node an app group
    names) — enabled by `platform.appExitNodes`, else disabled with `appExitNodesReason`.
  - **Gates.** Without `platform.apps === true` the section shows only `#app-groups-unavailable` (`appsReason` or "app
    selection is not available on this device") and fetches nothing; with it `/api/apps` is fetched once, when the Traffic
    rules sub-tab is first shown. `#app-groups-nodes-unavailable` gives the node reason ("… — a group can send its apps out
    this device or follow the Connection page target"). In Mesh only `#app-groups-inert` shows `MESH_ONLY_HINT` and the
    controls are disabled. `#app-groups-empty-warning` ("no app group uses the tunnel — only the mesh is reachable, internet
    goes direct") appears on a host without local exit whose target is `local` and whose DRAFT has no active tunnel app
    (`activeAppGroups(draft)` — switching the section or the last tunnel group off raises it).
    `#app-groups-local-unavailable` shows the `appLocalReason` ("… — a group sends its apps through an exit node for now")
    while `appLocal === false`, and a new group then defaults to the first node, else `""` (`defaultAppGateway` never picks
    `local` there). Apply badges: next connect, plus live on Linux and macOS.
  - **Save** (`saveTrafficRules` in `App.tsx`; Capture's "add selected to rules" runs it too, so it saves pending app edits
    as well): ONE `PUT /api/routing { exitNodes: { groups, rules, appGroups? }, appRulesEnabled?, domainRulesEnabled? }`,
    with `appGroups` only when the groups themselves changed (`appGroupsEdited`) and each section flag only when it differs
    from the saved one, so a rules-only save — or an App-rules-switch-only save — never re-validates app groups the user
    did not touch. Off groups go out as `enabled: false`; on groups carry no field. A dirty app
    part with a `""` group on an `appExitNodes` host toasts "app group “X” needs an exit node or this device — pick one in
    its row, then save" and sends nothing. One toast (`trafficSavedMessage`): "traffic rules saved — rules apply live"
    ("traffic rules saved" where `localExit === false`), plus, when the app part (groups or the App rules switch) changed —
    comparing the EFFECTIVE views `activeAppGroups(exitSaved)` → `activeAppGroups(draft)`, so switching App rules or a group
    off reads like removing its apps — on Linux and macOS (which has
    `localExit: true`, so it takes the same branch) "app rules: new
    connections switch within a few seconds (open ones stay where they are)" / "app rules turn on at the next connect" /
    "app rules turn off at the next connect", on Android "app rules apply at the next connect" (+ " (a group's exit-node
    change switches new connections live)" with `appExitNodes`) or, target "this device" without a tunnel app, "no app group
    uses the tunnel — the next connect reaches only the mesh, internet goes direct".
  - **Unsaved.** `isTrafficDirty` (domain groups and rules as before, now with each group's `enabled`; app groups by name
    + gateway + `enabled` in order, apps as sets; both section switches) drives the bar, the Routing nav dot ("unsaved
    traffic rules") and the `beforeunload` guard; Discard (its confirm names "every on/off switch, group, app and rule")
    restores the switches, app groups, domain groups and rules together. The reconnect banner, `nextConnectRouteMode` and
    `routeModePending` read the SAVED active app groups (`activeAppGroups(exitSaved)`), never the draft.
  - Domain rules, groups, their switches (`#domain-rules-enabled`, `group-enabled-<uid>`), DNS observation and Capture are
    enabled in Full tunnel. `routingInertHint` disables them with
    `MESH_ONLY_HINT` in mesh, and with "domain rules are not available on <platform> — <reason>; rules are kept, not
    applied" on a host with `platform.localExit === false` (Android). The read-only mirror reads "unmatched traffic →
    auto | <node> | this device (direct)" (`unmatchedTargetLabel`), picked on the Connection page.
  - The DNS card still keys off the derived `fullTunnel`.

# Verification

- `RouteModeEngineTests`: Full + target auto/node (TUN base, router, rule hooks, observation, `local` accepted), Full +
  target `local` (LOCAL base), a `LocalExitUnsupported` platform + `local` + a tunnel group (AppsOnlyVpn, no fallback
  warning) and + only "this device" groups (mesh), exit-node sessions ignore apps/domains, live `/api/state.routeMode`, the
  session app routes against a mid-session stored change, the flow hook handed over only for rule-applying sessions on an
  `IAppFlowGateways` host, the advertised-subnet hand-off to the platform, the connect note.
- `AppFlowGatewayPickTests` / `AppFlowFragmentAffinityTests`: an app node beats a matching rule and the selection, an
  offline id leaves them in charge, a LAN-bound app flow goes to the subnet's advertiser, the same packets without a hook
  follow the old order, DNS and ICMP never reach the hook; fragments follow their first fragment, nothing is remembered
  without a hook, the table stays bounded. `IpPacketTests`: `TryFlow`.
- `RoutingSettingsTests`: absent key (FullTunnel false/true/absent), `apps` / `domains` / garbage → mesh + warning +
  canonical rewrite, hot reload of a garbled key, full = no key, the mirror, the shim, switching never clears state, app
  groups (round-trip, `AllowedApps` mirror, migration, lenient load, every merge error).
- `LinuxPlatformAppModeTests`, `LinuxLocalExitCommandTests`, `LinuxAppSplitCommandTests`, `AppGatewaySlotsTests`,
  `LinuxAppScopeWatcherTests`, `DiagChecksTunRoutingTests`: app mode in both bases (also with only "this device" apps),
  exact command lists (per-value restores, per-slot SNAT, catch-all, MASQUERADE, rules 96/97/98), base flips leave the app
  rules alone, the advertised-LAN rules follow the directory, cleanup removes new and old forms, slot assignment /
  stickiness / reuse / overflow, remarking on a gateway change, the probe's verdicts.
- `AppVpnMembershipTests`, `AppFlowGatewayResolverTests`, `AppRoutesTests`: the Android membership split, the owner lookup
  (node, no opinion, shared uid, cache hits, UDP / TCP expiry, 8 192 cap, rate-limited warning, routes change → new flows
  only), the routes split and the connect-note text.
- `RouteModeCliTests`, `DesktopWebApiTests`: removed names rejected with the exact messages, nothing written; app groups
  replace / keep / clear, each 400, a bad rule leaves the app groups unwritten, `allowedApps` → 400, the platform flags
  (`appLocal` / `appLocalReason` / `appPaths`), `local` and path ids refused, normalized ids stored.
- macOS (plan macos-app-groups), all off-macOS: `MacSocketOwnerTests` (PCB-list parser over layout-derived blobs — to be
  replaced by recorded macOS 26 dumps —, `so_e_pid` ≠ `so_last_pid`, 50 ms reuse, `AppIdForExecutable`),
  `BinaryPlistTests`, `MacAppInventoryTests`, `MacPlatformTests` (capabilities, `NormalizeAppId` / `RealPath`, `GatewayFor`
  pinning a Chrome-helper flow, relay start / re-install keeps it / failed install disposes it / remove disposes it,
  `Reflect` TCP written back vs UDP consumed, doctor verdicts), `PfAppDirectTests` (block text, no `nat`, placement,
  byte-for-byte strip, `HasSkipLo0`), `MacProbeAppDirectTests`, `MacLocalRelayTests` (loopback: TCP pending claim,
  half-close, RST on no entry / upstream failure / expiry; UDP one port → two servers with synthesized replies, idle
  expiry, LRU cap; ICMP echo id / seq; fragments and other protocols dropped and counted),
  `MeshNodeLocalEgressTests` (local app beats node rule, node app beats local rule, defaults, fragments, destinations never
  handed to the sink, live wiring), `RouteModeEngineTests` (app mode with a `ReflectingPlatform`: TUN base, no carve-outs,
  install / rollback / teardown, `ConnectAppMode` gating), `AppFlowGatewayResolverTests` (owner TTL, `ReportLocal`).
- Switches (plan traffic-rules-switches): `RoutingSettingsTests` (section and group round-trip, keys omitted when on, a
  legacy `ExitRulesEnabled:false` keeps Domain rules on, `AppliedRules` / Domain off / observe-only, `ActiveAppGroups`
  under every combination, the active `AllowedApps` mirror, hot reload), `RouteModeEngineTests` (switched-off app groups
  count as absent for `ConnectRouteMode` / `ConnectAppsOnlyVpn` / `SessionAppRoutes` / `ConnectAppMode`),
  `DesktopWebApiTests` + goldens (`routing-switches`, `routing-bad-switch`, `routing-check-rules-off`), `RouteModeCliTests`
  (`on|off`, aliases, list markers, add into an off group), Vitest `traffic-switches.test.tsx`.
- Vitest: `route-mode.test.tsx` (the banner ignores an unsaved draft; `#exit-default` is the first block under the bar), `app-groups.test.tsx`, `exit-rules.test.tsx`,
  `hash-a11y.test.tsx` (labels and `#/routing/apps`), `apply-semantics.test.tsx`, `store.test.ts`, `utils.test.ts`.
- Still manual (plans): on a real Linux cgroup v2 host each app group's apps show their node's exit IP, "this device" apps
  the host's own IP while still reaching the mesh and advertised LANs, open connections stay on their old node after a
  gateway change, large UDP datagrams of a pinned app arrive, `ip rule` / iptables / ip6tables are clean after disconnect
  and after `kill -9` + `cleanup-routing`; on Android 10+ per-group nodes and "this device" apps (and the owner lookup's
  first-packet latency), on Android 8–9 the disabled node select; plus the earlier per-target checks (a `local` rule hit
  by a tunnel app, live target flip, upgrades from files with `apps`, `domains`, garbage and no key); on macOS 26 the
  relay spike (plan macos-app-groups step 9 — until it passes "this device" stays disabled; the earlier reflection
  spike failed), per-group exit IPs
  (helper processes included), a CLI tool by path, and a clean `/etc/pf.conf` after disconnect / `kill -9` +
  `cleanup-routing`.

# Dependencies & scope

- Out of scope (plans): domain rules on Android (VpnService bakes routes at `Establish()`); app groups on Windows (no app
  inventory) and on Linux cgroup v1; on macOS NetworkExtension / signed `.app` attribution, process-tree tracking and
  IPv6 per-app routing; a per-app "auto" gateway (groups take "this device", a node or — when
  migrated — not chosen); CLI editing of app groups; per-app statistics, per-app DNS and IPv6 inside the tunnel;
  `RouteMode` in the stats session record (`SessionInfo.MeshOnly` stays); removing the `ExitRulesEnabled` key.
- Builds on [exit-node domain routing](exit-node-domain-routing.md), [local exit node](local-exit-node.md),
  [domain capture mode](domain-capture-mode.md), [mesh-only mode](mesh-only-mode.md),
  [LAN access through an exit node](lan-subnet-access.md) and the
  [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) / [Android VPN membership](../../clients/android-client.md) /
  [macOS client](../../clients/macos-client.md#app-groups-app-identity-and-the-local-relay).
- No protocol or server change: an app's node is decided on the client and its traffic reaches that node as ordinary
  exit traffic.
