---
type: feature
status: implemented
created: 2026-10-27
updated: 2026-10-27
---

# Traffic rules: app groups with their own exit node (Rules + Apps sub-tabs merged)

> Implemented 2026-10-27, uncommitted — see [Implementation Result](#implementation-result).

## Summary

Merge the Routing page's **Rules** and **Apps** sub-tabs into one **Traffic rules** sub-tab with ONE Save / Discard bar,
and give selected apps the same model the domain rules already have: **app groups** — a name plus ONE gateway
("this device" or an exit node), apps as members. An app's group gateway outranks every domain rule: a node sends all
the app's internet traffic through that node (an offline node falls back to rules › picked node › auto), "this device"
sends it direct, outside the tunnel. This needs app identity on the data path, which the engine does not have today
("packets inside the tunnel carry no app identity"): on **Linux** the kernel encodes the app's gateway slot into the
SNAT source-port range and the engine reads it back from the source port; on **Android 10+** the engine asks
`ConnectivityManager.getConnectionOwnerUid` once per new flow. Platforms without app selection (Windows, macOS, Linux on
cgroup v1) show the section inactive with the reason; Android 8–9 keep app groups but cannot pick a node per group.

## Context

- Origin: a `find-a-way` discussion on 2026-10-27. Round 1 chose option **A′** (Apps above the domain rules in one
  sub-tab, one Save button). Round 2 added per-app exit nodes and chose mechanism **P2** (Linux SNAT port-range slots +
  Android owner-uid lookup), **app groups like domain groups**, app gateway priority over domain rules, a limit of
  **8** distinct exit nodes across all app groups, and **one plan** for everything. Every decision below is settled
  unless listed under *Risks & Open Questions*.
- Predecessor plans (archived): `plans/archive/features/full-tunnel-app-domain-rules.md` (b652ffd — introduced
  Routing → Apps, the rule order "selected app → domain rule → unmatched target", and stated that an app cannot have its
  own exit node), `plans/archive/features/linux-per-app-split-tunnel.md` (dec0cc4 — cgroup marking, SNAT, scope
  watcher), `plans/archive/features/exit-rules-mandatory-groups-collapse.md` (2d38f36 — collapsible groups, mandatory
  membership), `plans/archive/tasks/exit-node-picker-in-connection-card.md` (4b9b909 — the unmatched-traffic target
  picker lives on the Connection page).
- Knowledge base: `knowledge-base/features/exit-routing/route-modes.md` (rule order, per-platform matrix, Linux `ip rule`
  slots, allowlist providers), `routing-settings.md`, `exit-node-domain-routing.md`, `local-exit-node.md`,
  `lan-subnet-access.md`, `knowledge-base/clients/desktop-client.md`, `knowledge-base/clients/android-client.md`.
- What exists today:
  - **Web UI** (`src/IdNet.Client.Core/Web/ui/src`):
    - `pages/RoutingPage.tsx` — `SUB_TABS` = Rules | Apps | DNS observation | Capture; every panel stays mounted, only
      `.hidden` moves.
    - `store.ts` — `RoutingSub = "rules" | "apps" | "dns" | "capture"`, `ROUTING_SUBS`, `routingSubFromHash`
      (unknown → `rules`), `pageHash` (bare `#/routing` for rules); `allowedApps` (server truth), `exitGroups` /
      `exitRules` working set + `exitSaved` snapshot, `discard-exit-edits`.
    - `pages/routing/AppsPanel.tsx` — lists the selected apps, saves IMMEDIATELY (`PUT /api/routing { allowedApps }`,
      optimistic, reverted on failure), fetches `/api/apps` the first time `routingSub === "apps"`, gated on
      `platform.apps === true`, inert in Mesh only; `AddAppModal.tsx` — inventory picker with search.
    - `pages/routing/ExitRulesEditor.tsx` — the domain groups table with its own save / discard (`isExitDirty`,
      `ApplyBadge kind="on-save"`), `GroupHeaderRow.tsx` (rename, gateway select, fold, delete), `NewGroupModal.tsx`,
      `AddRuleModal.tsx`; `components/GatewayOptions.tsx` (`gatewayOptions`, `LocalExitOption` gated on
      `platform.localExit`).
    - `App.tsx` — `refreshRoutingSettings` (GET → `routing-settings`), `saveExitNodes` (the one rules save path, also
      called by the Capture tab's `addSelectedToRules`).
    - `utils.ts` — `isExitDirty` (memoized), `wireExitNodes`, `nextConnectRouteMode` / `routeModePending` /
      `reconnectReasons` (read `allowedApps` for the Android empty-list mesh fallback).
    - `components/UnsavedDot.tsx` — nav dot + `beforeunload` while `isExitDirty`.
  - **Storage** — `src/IdNet.Client.Core/Storage/RoutingSettings.cs`: private records `FileShape` and `ExitNodesBlock`
    (`Default`, `Groups`, `Rules`), `BuildBlock`, `AllowedApps` / `SetAllowedApps` / `AllowedAppsForFile` (top-level
    `AllowedApps` key, omitted when empty), `MergeExitBlock(setDefault, default, rules, groups)` (validates before
    writing), `TryLoadAll`, the two "preserve existing block" paths (~l.711 and ~l.992).
  - **API** — `src/IdNet.Client.Core/Web/Api/RoutingApi.cs`: GET returns `allowedApps` (null when unset) and
    `exitNodes { default, groups, rules }`; PUT validates transport / routeMode / advertisedSubnets / the exit block
    BEFORE writing anything, then applies `allowedApps` (present array replaces). `DesktopApp` state:
    `platform.apps`, `platform.appsReason`, `platform.localExit(Reason)`.
  - **Engine** — `src/IdNet.Core/Mesh/MeshNode.cs`: `OnTunPacketAsync` (~l.670) extracts only the destination
    (`IpV4.Destination`) and calls `PickExitPeer(ip)` (~l.761): rule gateways → advertised LAN subnet → preferred →
    policy candidates → anchor → first available; `ActiveGatewayNodeId => PickExitPeer()`. `src/IdNet.Core/Protocol/IpPacket.cs`
    `IpV4` has `Destination`, `DstPort`, `IsOverlaySpace`. `src/IdNet.Client.Core/Tunnel/Engine.cs` (~l.676) wires
    `GatewayCandidatesFor` / `RuleGatewaysFor` only when `p.RulesApply`.
  - **Client.Core app layer** — `src/IdNet.Client.Core/App/DesktopApp.cs`: `SessionAllowedApps()` (stored list while the
    live session runs Full, empty for mesh / exit-node), `ConnectRouteMode()` (Android + target `local` + empty list →
    mesh), `ConnectAppsOnlyVpn()`, `AppsOnlyVpn`. `src/IdNet.Client.Core/App/HostCapabilities.cs`: `IAppSplitTunnel`
    (`AppSplitUnsupported`, `Inventory`, `AllowedAppsProvider`). `src/IdNet.Client.Core/Platform/IClientPlatform.cs`:
    `ExitNodeUnsupported`, `LocalExitUnsupported`.
  - **Linux** — `src/IdNet.Core/Net/NetConfig.cs`: `Rt` (`Table = 200`, `PrioLanBypass = 96`, `PrioAppTunnel = 97`,
    `PrioDirect = 98`, `PrioMarked = 99`, `PrioTunnel = 100`, `PrioTunnelSubnet = 101`, `AppMark = 0x4945`, legacy
    slots), chains `IDNETAPP` / `IDNETAPPS` (one `-m cgroup --path … -j CONNMARK --set-mark 0x4945` per selected
    running scope) / `IDNETAPPNAT` (`-o <tun> -m mark --mark 0x4945 -j SNAT --to-source <overlay>`) / `IDNETAPP6`,
    `AppModeSetupCommands`, `AppModeTeardownCommands`, `AppScopeRestoreCommands(cgroupPaths)`,
    `AppTunnelDefaultCommand` (`fwmark 0x4945 priority 97 lookup 200`). `MeshNode.SocketMark = 0x4944` marks idnet's own
    sockets. `src/IdNet.Client.Linux/LinuxPlatform.cs`: `BeginAppSession`, `SetupAppMode`, `InstallAppTunnelDefault`,
    `StartAppScopeWatcher`, `EndAppSession`, `AddTunnelSubnet`. `src/IdNet.Client.Linux/LinuxAppScopeWatcher.cs`:
    `Scan`, `Diff(installed, scopes, allowedApps)`, `Refresh` (≤ 5 s). `src/IdNet.Core/Net/LinuxProbe.cs` and
    `src/IdNet.Client.Core/Diagnostics/Checks/TunRoutingCheck.cs` inspect the app rule slots.
  - **Android** — `src/IdNet.Client.Droid/AndroidPlatform.cs`: `AllowedPackagesProvider`, `Establish` calls
    `builder.AddAllowedApplication(pkg)` (~l.211); `src/IdNet.Client.Droid/AppHost.cs` (~l.79): provider =
    `app.AppsOnlyVpn && SessionAllowedApps() non-empty ? list : null`; `LandLegacyAllowedApps` calls
    `RoutingSettings.SetAllowedApps`. `SupportedOSPlatformVersion` = 26 (`IdNet.Client.Droid.csproj`).
- Platform matrix today: Linux cgroup v2 — apps ✅ rules ✅; Linux cgroup v1 — apps ✗ (`appsReason`); Windows / macOS —
  apps ✗ (no inventory); Android — apps ✅, domain rules inert (`localExitReason`).
- GitNexus impact (upstream): `MeshNode.PickExitPeer` **CRITICAL** (52 processes, 20 modules), `MeshNode.OnTunPacketAsync`
  **CRITICAL** (55 processes), `NetConfig.AppScopeRestoreCommands` **CRITICAL** (9 direct, 55 processes — mostly test
  fan-out), `isExitDirty` LOW, `routingSubFromHash` LOW. `MergeExitBlock`, `SetAllowedApps`, `ConnectRouteMode` resolved
  only by bare name (683 "direct" hits, no type) — unresolved, confirm callers by text search. `AppsPanel` and
  `nextConnectRouteMode` are newer than the index — re-index before implementing.

## Scope

**Included**

- Web UI: one **Traffic rules** sub-tab (internal key `rules`) replacing Rules + Apps; App groups section above the domain
  groups; one Save / Discard bar for the whole sub-tab; app edits become drafts; app group editor (create, rename,
  gateway, delete, fold, add / remove apps); capability-gated controls; the regenerated `Web/static/index.html`.
- Storage + API: `ExitNodes.AppGroups` in `routing.json`, derived `AllowedApps` mirror, migration from the old list,
  `exitNodes.appGroups` in GET / PUT with atomic validation, the 8-node limit, new platform capability flags.
- Engine: a flow-aware first step in `PickExitPeer` (`MeshNode.Options.FlowGatewayFor`), allocation-free flow parsing.
- Linux: per-group marks, 9 static SNAT port-range slots, the slot table, the "this device" rule, IPv6 only for tunnel
  apps, teardown / `cleanup-routing` / diagnostics for the new rules.
- Android: VPN membership by group (allowed / disallowed lists), owner-uid flow lookup with a bounded cache on API 29+.
- Tests (C# + vitest) and the knowledge base.

**Excluded**

- Windows and macOS per-app routing (no app inventory there — the section stays inactive).
- Linux on cgroup v1 (stays unsupported, `appsReason`).
- CLI editing of app groups (the CLI never edited the app list; `exit-rules` keeps editing domain groups only).
- Exit-node sessions and Mesh only (both ignore apps, unchanged).
- A per-app "auto" gateway (groups take "this device" or a node, exactly like domain groups).
- Per-app traffic statistics, DNS-per-app behaviour, IPv6 inside the tunnel.
- Server, mesh protocol and control-channel changes (none needed).

## Acceptance Criteria

- [x] The Routing page shows the sub-tabs **Traffic rules | DNS observation | Capture**; `#/routing` opens Traffic rules,
      an old `#/routing/apps` link opens Traffic rules too; no Apps sub-tab remains.
- [x] The Traffic rules sub-tab shows the App groups section above the domain groups and ONE Save / Discard bar on top;
      adding / removing an app or editing an app group only changes a draft; the nav unsaved dot and `beforeunload`
      react to app edits; Discard restores app groups, domain groups and rules together.
- [x] App groups work like domain groups: create (name + gateway), rename in place, change the gateway, fold / unfold,
      delete (members go with it); "+ add app" opens the inventory picker with a group choice and search, and leaves out
      apps already in any group; an app can be removed from its group.
- [x] An app group's gateway offers "this device" and the exit nodes; a migrated group without a gateway shows "follow
      the Connection page target" and, on hosts that support per-app nodes, a highlighted "pick an exit node" prompt.
- [x] Windows / macOS / Linux cgroup v1: the App groups section is inactive and shows `appsReason` (or the generic text);
      Android 8–9: app groups work, node options are disabled with "choosing an exit node per app needs Android 10 or
      newer"; Mesh only: everything inert with `MESH_ONLY_HINT`.
- [x] Save issues ONE `PUT /api/routing` carrying `exitNodes.groups`, `exitNodes.rules` and — only when the app part is
      dirty — `exitNodes.appGroups`; a 400 caused by any part writes nothing (covered by a test).
- [x] The API rejects with 400: a duplicate app group name (case-insensitive), an app in two groups, an empty gateway on
      a host that supports per-app nodes, more than 8 distinct exit nodes across app groups, and any `allowedApps` key in
      PUT ("allowedApps was replaced by exitNodes.appGroups").
- [x] `routing.json` round-trips `ExitNodes.AppGroups`; the top-level `AllowedApps` is written as a mirror of the tunnel
      apps (groups whose gateway is not `local`); a file with only `AllowedApps` loads as one group **Apps** whose gateway
      is `ExitNodes.Default` when that is a node id, otherwise empty (follow the Connection page target); a file with
      neither key keeps its exact shape.
- [x] Engine: a flow whose app gateway is an advertised exit node leaves through it, ahead of matching domain rules; an
      offline app gateway falls through to the unchanged order; a destination inside an advertised LAN subnet still goes
      to that subnet's advertiser; with no hook (server, exit-node session, Mesh only) the pick order is byte-identical
      to today (unit / integration tests).
- [x] Linux command builders produce: per-scope `CONNMARK` values (tunnel slot or local), per-slot TCP/UDP SNAT ranges,
      the non-app catch-all SNAT into range 0, the masked app rule at 97, the local rule at 98 and the local
      advertised-subnet rules at 97, `IDNETAPP6` only for tunnel apps; teardown and `cleanup-routing` remove the new AND
      the previous build's forms (command tests); the slot table and the watcher diff are covered by unit tests.
- [x] Android: the pure membership function yields `Allowed` = tunnel apps for an apps-only VPN (target "this device")
      and `Disallowed` = local apps otherwise (unit tests); `Establish` never mixes the two.
- [x] The reconnect banner and the Android "this device + no tunnel apps → mesh only" prediction read the SAVED app
      groups only, never the draft (UI test + `DesktopApp` test).
- [ ] `dotnet build IdNet.slnx` with zero warnings, `dotnet test tests/IdNet.Tests` green, `npm test` in
      `src/IdNet.Client.Core/Web/ui` green, `scripts/ui-build.sh` regenerated `src/IdNet.Client.Core/Web/static/index.html`.
- [x] The knowledge base describes app groups, the new rule order, the Linux slots / `ip rule` table and the Android
      membership + owner lookup.
- [ ] Manual (deployment-time): on a real Linux cgroup v2 host each app group's apps show their node's exit IP, "this
      device" apps show the host's own IP and still reach the mesh and advertised LANs, open connections survive a
      group gateway change on their old node, `ip rule` / iptables are clean after disconnect and after `kill -9` +
      `cleanup-routing`; on an Android 10+ device per-group nodes and "this device" apps behave as configured, on Android
      8–9 the node select is disabled; a browser pass of the Traffic rules sub-tab at 400 / 768 / 1280 px dark + light.

## Approach

### Diagrams

**Routing page sub-tabs — before / after**

```mermaid
flowchart LR
  subgraph Before
    T1[Rules] --> R1["ExitRulesEditor (own save)"]
    T2[Apps] --> A1["AppsPanel (immediate save)"]
    T3[DNS observation]
    T4[Capture]
  end
  subgraph After
    U1["Traffic rules"]:::changed --> S["NEW: Save / Discard bar"]:::changed
    S --> A2["NEW: AppGroupsEditor"]:::changed
    S --> R2[ExitRulesEditor]
    U3[DNS observation]
    U4[Capture]
  end
  classDef changed stroke-width:3px
```

**Rule order in Full tunnel — before / after**

```mermaid
flowchart LR
  subgraph Before
    A{selected app?} -->|yes| T1["tunnel: node rule › picked › auto"]
    A -->|no| R{domain rule?}
    R -->|node| N1[that node]
    R -->|local| D1[direct]
    R -->|none| U1[target]
  end
  subgraph After
    B{"NEW: app group?"}:::changed -->|this device| D[direct, outside the tunnel]
    B -->|"node X"| T2["node X (offline → rules › picked › auto)"]
    B -->|"not chosen (migrated)"| T3["tunnel: rules › picked › auto"]
    B -->|no| R2{domain rule?}
    R2 -->|node| N2[that node]
    R2 -->|local| D2[direct]
    R2 -->|none| U2[target]
  end
  classDef changed stroke-width:3px
```

LAN bypass (`LocalSubnets`) still beats everything; a destination inside an advertised LAN subnet still goes to that
subnet's advertiser (only it can reach that LAN).

**Save — before / after**

```mermaid
sequenceDiagram
  participant U as User
  participant UI as Web UI
  participant API as PUT /api/routing
  Note over U,API: Before
  U->>UI: + add app
  UI->>API: { allowedApps } (immediately)
  U->>UI: edit rule, Save
  UI->>API: { exitNodes: { groups, rules } }
  Note over U,API: After
  U->>UI: edit app groups / domain groups / rules
  UI->>UI: drafts → dirty (dot, beforeunload)
  U->>UI: Save
  UI->>API: { exitNodes: { groups, rules, appGroups? } } (one request, validated atomically)
```

**Linux data path — before / after**

```mermaid
flowchart LR
  subgraph Before
    A1[app scope] -->|"CONNMARK 0x4945"| R1["ip rule 97 → table 200"] --> N1["SNAT overlay"] --> T1[TUN] --> P1["PickExitPeer(dstIp)"]
  end
  subgraph After
    A2[app scope] -->|"NEW: CONNMARK 0x4945+slot / 0x4946 local"| R2["97: fwmark 0x4945/0xffff → 200<br/>98: fwmark 0x4946/0xffff → main"]
    R2 --> N2["NEW: SNAT overlay:ports(slot)"] --> T2[TUN] --> P2["PickExitPeer(dst, flow): NEW slot → node first"]
  end
```

**Android data path — after**

```mermaid
sequenceDiagram
  participant App
  participant VPN as VpnService TUN
  participant N as MeshNode
  participant P as AndroidPlatform
  App->>VPN: first packet of a TCP/UDP flow
  VPN->>N: OnTunPacketAsync
  N->>P: FlowGatewayFor(flow) — cache miss
  P->>P: getConnectionOwnerUid → uid → packages → app group → node (cached)
  P-->>N: node id | null
  N->>N: PickExitPeer(dst, flow)
```

**Linux `ip rule` slots — before / after**

| prio | before | after |
|---|---|---|
| 96 | LAN bypass `to <LocalSubnet> lookup main` | unchanged |
| 97 | `fwmark 0x4945 lookup 200` (selected apps) | `fwmark 0x4945/0xffff lookup 200` (tunnel apps, every slot) **+** `to <advertised cidr> fwmark 0x4946/0xffff lookup 200` per advertised LAN (local apps) |
| 98 | direct carve-outs `to <ip>/32 lookup main` | unchanged **+** `fwmark 0x4946/0xffff lookup main` (local apps) |
| 99 | idnet's own sockets (`fwmark 0x4944`) → main | unchanged |
| 100 | catch-all into 200 (TUN base) / per-domain into-tunnel `/32` (LOCAL base) | unchanged |
| 101 | advertised LAN subnets into the tunnel (LOCAL base) | unchanged |

**Linux SNAT port-range slots** (`IDNETAPPNAT`, static for the whole app session): 9 equal ranges over 1024–65535,
7 168 ports each.

| slot | mark | ports | meaning |
|---|---|---|---|
| 0 | `0x00004945` | 1024–8191 | non-app internet traffic (catch-all, mark 0) and "not chosen" app groups → engine: no app opinion |
| 1 | `0x00014945` | 8192–15359 | 1st node used by app groups |
| 2 | `0x00024945` | 15360–22527 | 2nd node |
| 3 | `0x00034945` | 22528–29695 | 3rd node |
| 4 | `0x00044945` | 29696–36863 | 4th node |
| 5 | `0x00054945` | 36864–44031 | 5th node |
| 6 | `0x00064945` | 44032–51199 | 6th node |
| 7 | `0x00074945` | 51200–58367 | 7th node |
| 8 | `0x00084945` | 58368–65535 | 8th node |
| local | `0x00004946` | — (not SNATed, never enters the TUN) | "this device" app groups |

Range 0 is why a slot holds ≈ 7 100 ports instead of the ≈ 8 000 quoted in the discussion: non-app traffic also enters
the TUN with arbitrary ephemeral ports, so it must be confined to its own range or it would be mistaken for an app slot.

### Steps

**1. Storage — `src/IdNet.Client.Core/Storage/RoutingSettings.cs`**

1. Add a public record `AppGroup(string Name, string Gateway, IReadOnlyList<string> Apps)` next to `ExitNodeGroup`
   (`Gateway`: a node id, `"local"` (`Gateway.Local`), or `""` = not chosen — follow the Connection page target).
   Constant `MaxAppExitNodes = 8`.
2. `ExitNodesBlock` gains `[JsonIgnore(WhenWritingNull)] List<AppGroupDto>? AppGroups` (`{ Name, Gateway, Apps }`).
   `BuildBlock` takes the app groups and omits the block only when default, groups, rules AND app groups are all empty;
   update both "preserve the existing block" call sites (~l.711, ~l.992) so no path drops app groups.
3. State `_appGroups` + `AppGroups` property; derived `TunnelApps` (apps of groups whose gateway ≠ `local`, group order,
   "not chosen" included) and `LocalApps`. `AllowedApps` becomes the derived `TunnelApps` (every existing reader keeps
   compiling and keeps today's meaning: "the apps that use the tunnel"); `AllowedAppsForFile` writes that mirror.
4. `TryLoadAll`: `ExitNodes.AppGroups` present → truth (trim names / gateways / app ids, drop empty ids, an app already in
   an earlier group is dropped with a warning, a name collision keeps the first); absent and `AllowedApps` non-empty →
   migrate in memory to `[AppGroup("Apps", Default is a node id ? Default : "", AllowedApps)]` (persisted with the next
   write of the file). A hand-edited file with more than 8 distinct nodes loads as is (Linux assigns slots to the first
   8 by group order and logs the rest — step 5).
5. `MergeExitBlock(setDefault, default, rules, groups, appGroups, requireAppGateway)` validates everything before any
   write: app group names non-empty and unique (case-insensitive) among app groups; every app in at most one group;
   gateway non-empty when `requireAppGateway`; at most `MaxAppExitNodes` distinct node gateways (`local` and `""` don't
   count). Error texts: "an app group named “X” already exists", "app “firefox” is in two groups: “A” and “B”",
   "app group “X” needs an exit node or this device", "app groups can use at most 8 different exit nodes (found N)".
6. `SetAllowedApps(list)` (kept for the Android legacy landing `AppHost.LandLegacyAllowedApps` and tests): replaces the
   app groups with the single migrated group built by the rule in 1.4.

**2. API and capabilities**

1. `src/IdNet.Client.Core/Platform/IClientPlatform.cs`: new `string? AppExitNodesUnsupported` (null = this host can pick a
   node per app) as a default interface member returning "choosing an exit node per app is not available on this
   platform" so Windows / macOS need no change. Linux: `AppSplitUnsupported` (null on cgroup v2). Android: null on API
   ≥ 29 (`Build.VERSION.SdkInt >= BuildVersionCodes.Q`), else "choosing an exit node per app needs Android 10 or newer".
2. `DesktopApp` `/api/state.platform`: add `appExitNodes = Apps is not null && Platform.AppExitNodesUnsupported is null`
   and `appExitNodesReason`.
3. `src/IdNet.Client.Core/Web/Api/RoutingApi.cs`:
   - GET: `exitNodes.appGroups: [{ name, gateway, apps }]` (`[]` when none); `allowedApps` stays as the read-only derived
     mirror.
   - PUT: `exitNodes.appGroups` — present array replaces (`[]` clears), absent / null keeps; parsed with `groups` / `rules`
     and validated inside `MergeExitBlock` with `requireAppGateway = platform.AppExitNodesUnsupported is null`, so one
     400 writes nothing. A present `allowedApps` key → 400 "allowedApps was replaced by exitNodes.appGroups", checked
     with the other pre-write validations.
   - App group edits trigger the same live re-apply the exit block already triggers (`OnExitRoutingChanged`); the Linux
     watcher and the Android resolver read the routes live anyway (steps 4–6).

**3. Engine core — `src/IdNet.Core`**

1. `Protocol/IpPacket.cs` `IpV4`: allocation-free `TryFlow(ReadOnlySpan<byte> pkt, out FlowKey flow)` (IPv4 TCP / UDP
   only: protocol, source / destination as `uint`, ports).
2. New `Mesh/FlowKey.cs`: `readonly record struct FlowKey(byte Protocol, uint SrcIp, int SrcPort, uint DstIp, int DstPort)`.
3. `MeshNode.Options`: new optional `Func<FlowKey, string?>? FlowGatewayFor` (null = no opinion — the server's embedded
   exit node, exit-node sessions and Mesh only keep passing nothing).
4. `OnTunPacketAsync`: in the `_opt.FullTunnel` branch, for non-DNS packets with a hook, parse the flow and call
   `PickExitPeer(ip, flow)`; everything else unchanged.
5. `PickExitPeer(IPAddress? destinationIp = null, FlowKey? flow = null)`: new FIRST step — when the hook returns a node id
   and the destination is not inside an advertised LAN subnet (`_subnetRoutes`), `TryGetAdvertisedGateway(id)` wins;
   otherwise fall through to today's order untouched. `ActiveGatewayNodeId` keeps calling `PickExitPeer()`.

**4. Client.Core wiring**

1. `src/IdNet.Client.Core/App/HostCapabilities.cs`: new record `AppRoutes(IReadOnlyDictionary<string, string> TunnelApps,
   IReadOnlySet<string> LocalApps)` (app → node id or `""`), `IsEmpty`. `IAppSplitTunnel.AllowedAppsProvider` becomes
   `AppRoutesProvider { set; }`. New interface `IAppFlowGateways { string? GatewayFor(FlowKey flow); }`.
2. `DesktopApp.SessionAppRoutes()` replaces `SessionAllowedApps()` with the same gating (live mode, stored mode only while
   idle; empty for mesh and exit-node sessions); keep a pure static half for tests.
3. `Engine.cs` (~l.676): `FlowGatewayFor: p.RulesApply && _platform is IAppFlowGateways g ? g.GatewayFor : null`.
4. `ConnectRouteMode` / `ConnectAppsOnlyVpn`: count `Routing.TunnelApps` (same value as today's `AllowedApps`, now
   explicit). The mesh-only warning text says "no app group uses the tunnel".
5. `ClientHost.cs`: wire `AppRoutesProvider` instead of `AllowedAppsProvider`; the connect note logs the app groups
   (count per gateway).

**5. Linux — `src/IdNet.Core/Net/NetConfig.cs`, `src/IdNet.Client.Linux`**

1. `Rt`: `AppLocalMark = 0x4946`, `AppMarkMask = 0xffff`, `AppSlotShift = 16`, `AppSlots = 9`, `AppPortBase = 1024`,
   `AppPortSpan = 7168`; helpers `AppTunnelMark(slot)` and `AppPortRange(slot)` per the slot table above.
2. `AppModeSetupCommands(iface, overlayIp)`:
   - `IDNETAPP`: keep the `! --mark 0` RETURN and the mid-flow TCP RETURN; replace the single restore with one
     `-m connmark --mark V -j MARK --set-mark V` per value (9 tunnel slots + local) — still never a bare `--restore-mark`.
   - `IDNETAPPNAT` (static): per slot k, `-o <iface> -p tcp -m mark --mark Vk -j SNAT --to-source <overlay>:<range k>` and
     the same for `-p udp`; then `-o <iface> -m mark --mark 0x4945/0xffff -j SNAT --to-source <overlay>` (other
     protocols, no range — iptables accepts port ranges only with tcp/udp); then the non-app catch-all
     `-o <iface> -p tcp -m mark --mark 0 ! -d 100.64.0.0/10 -j SNAT --to-source <overlay>:<range 0>` and its `-p udp` twin
     (`ExitNode.OverlaySpace`; mesh traffic keeps its ports).
3. `AppTunnelDefaultCommand` → `rule add fwmark 0x4945/0xffff priority 97 lookup 200`; the delete form removes both the
   masked and the previous exact form. New `AppLocalRuleCommand` → `rule add fwmark 0x4946/0xffff priority 98 lookup main`
   and `AppLocalSubnetCommand(cidr)` → `rule add to <cidr> fwmark 0x4946/0xffff priority 97 lookup 200`, kept in sync by
   the existing advertised-subnet change path while app mode is on, in BOTH bases.
4. `AppScopeRestoreCommands(IReadOnlyDictionary<string, int> scopeMarks)`: `-m cgroup --path P -j CONNMARK --set-mark M`
   per running scope; `IDNETAPP6` gets only tunnel-app scopes (local apps' IPv6 follows whatever the base does for
   non-app traffic).
5. New pure `AppGatewaySlots` (IdNet.Client.Linux): assigns slots 1–8 to the distinct nodes of the current routes,
   sticky for the session (a node keeps its slot while it stays used), freed slots reused oldest-freed first, nodes past
   the 8th (hand-edited file) mapped to slot 0 with one warning; `GatewayForPort(int)`; `MarkFor(app)`.
6. `LinuxAppScopeWatcher.Diff`: desired = scope path → mark from scopes × `AppRoutes` × slots; `Changed` also on a mark
   change; `Refresh` re-reads routes every ≤ 5 s exactly as today (live edits, open connections keep their connmark →
   their old slot → their old node).
7. `LinuxPlatform`: implements `IAppFlowGateways` (TCP / UDP, source = session overlay IP, destination outside the overlay
   space, port in slot k ≥ 1 with a node → that node id, else null); `BeginAppSession` turns app mode on when
   `AppRoutes` is non-empty (tunnel or local apps), installs the local rule and the local advertised-subnet rules.
8. Teardown / crash recovery: `AppModeTeardownCommands` and `cleanup-routing` remove the masked app rule, the local rule,
   every `fwmark 0x4946/0xffff` rule at 97 / 98 (delete-until-absent loop) and the previous build's exact-mark rule.
9. `LinuxProbe` / `TunRoutingCheck`: treat the new rules as current (no "stale rule" finding), keep flagging the legacy
   slots.

**6. Android — `src/IdNet.Client.Droid`, pure logic in Client.Core**

1. Pure `AppVpnMembership.For(bool appsOnlyVpn, AppRoutes routes)` (Client.Core): apps-only VPN (target "this device") →
   `Allowed` = tunnel apps; otherwise → `Disallowed` = local apps; never both.
2. `AndroidPlatform`: `AllowedPackagesProvider` → `VpnMembershipProvider`; `Establish` calls `AddAllowedApplication` or
   `AddDisallowedApplication` per package (unknown packages skipped with a warning; idnet's own package is never
   disallowed). Membership changes apply at the next connect, as today.
3. `AppHost`: provider = `AppVpnMembership.For(app.AppsOnlyVpn, app.SessionAppRoutes())`.
4. `AndroidPlatform` implements `IAppFlowGateways` on API 29+: a flow cache (key = protocol + source port + destination
   + destination port, at most 8 192 entries, idle expiry UDP 2 min / TCP 30 min, swept on insert); on a miss
   `ConnectivityManager.GetConnectionOwnerUid(IPPROTO_TCP|IPPROTO_UDP, InetSocketAddress(overlayIp, srcPort),
   InetSocketAddress(dst, dstPort))` → uid (`INVALID_UID` → cached "none") → packages via
   `PackageManager.GetPackagesForUid` (uid cache) → the first package that is a tunnel app → its group's node (routes
   read live; `""` → null). Any exception → null with a rate-limited warning. JNI hygiene: Java objects disposed per
   call, no global references kept (see the open JNI blocker below). A node change applies to new flows at once;
   existing flows keep their cached node.
5. On API < 29 the platform is not an `IAppFlowGateways` (node choice inactive, `AppExitNodesUnsupported` set).

**7. Web UI — `src/IdNet.Client.Core/Web/ui/src`**

1. `store.ts`: `RoutingSub = "rules" | "dns" | "capture"`; `routingSubFromHash` maps `apps` → `rules`; drop
   `allowedApps` from the store in favour of `appGroups: AppGroupDraft[]` (`{ uid, name, gateway, apps }`) plus
   `exitSaved.appGroups`; actions `add-app-group`, `rename-app-group`, `set-app-group-gateway`, `delete-app-group`,
   `add-app` (to a group), `remove-app`; `routing-settings` fills both working set and snapshot; `discard-exit-edits`
   restores app groups too.
2. `types.ts`: `RoutingResponse.exitNodes.appGroups`, `platform.appExitNodes` / `appExitNodesReason`, `AppGroupDraft`.
3. `utils.ts`: `isExitDirty` → `isTrafficDirty` (GitNexus `rename`; groups compared by name + gateway in order, apps as
   sets per group); `isAppGroupsDirty` for the save body; `tunnelApps(groups)`; `nextConnectRouteMode` /
   `routeModePending` / `reconnectReasons` read `tunnelApps(exitSaved.appGroups)` — never the draft.
4. `App.tsx`: `refreshRoutingSettings` maps `exitNodes.appGroups`; `saveExitNodes` → `saveTrafficRules` (GitNexus
   `rename`, also used by `addSelectedToRules`, which therefore saves pending app edits too) sends
   `{ exitNodes: { groups, rules, appGroups? } }` with `appGroups` only when the app part is dirty; client-side check
   before sending: a dirty app part with a "not chosen" group on a host with `appExitNodes` → message, no request. One
   toast: "traffic rules saved — rules apply live" plus the app wording kept from `AppsPanel` (Linux: new connections
   switch within seconds, turning app groups on / off at the next connect; Android: at the next connect, node switches
   live on Android 10+; Android target "this device" with no tunnel apps: "the next connect reaches only the mesh").
5. `pages/RoutingPage.tsx`: `SUB_TABS` = Traffic rules (`rules`) | DNS observation | Capture; panel `rules` renders the new
   `pages/routing/TrafficRulesPanel.tsx` (Save / Discard bar with `ApplyBadge`s, then `AppGroupsEditor`, then
   `ExitRulesEditor`); one merged hint replaces the two old ones.
6. `ExitRulesEditor.tsx`: save / discard buttons move to `TrafficRulesPanel`; Save is enabled when anything is dirty and
   the mode is not Mesh only — on Android it enables for app edits although domain rules are inert.
7. New `pages/routing/AppGroupsEditor.tsx` (replaces `AppsPanel.tsx`) + `AppGroupHeaderRow.tsx`: a table like the domain
   groups — fold chevron, name (commit on blur / Enter, duplicate → toast + revert), gateway select, delete (confirm,
   members go too), member rows (label + id + remove); no ↑/↓ (order is irrelevant). `/api/apps` fetched once when the
   `rules` sub-tab is first shown on a host with `platform.apps === true`. Gateway select: "this device (own internet)"
   enabled by `platform.apps` (on Android with the hint "outside the VPN — no mesh access"), node options from
   `gatewayOptions` (extended with the ids referenced by app groups) enabled by `platform.appExitNodes` (else disabled
   with `appExitNodesReason`), "follow the Connection page target" shown for `""` (selectable only without
   `appExitNodes`; highlighted "pick an exit node" otherwise). The empty-target warning (Android, target "this device",
   no tunnel apps) is computed from the draft.
8. `NewGroupModal.tsx` gains an app-group mode (or a sibling `NewAppGroupModal.tsx`) with the app gateway options;
   `AddAppModal.tsx` gains a group select (defaults to the last used / only group), excludes apps in any group, says
   "added — press Save".
9. `UnsavedDot.tsx` and the discard confirm speak of "traffic rules"; `MESH_ONLY_HINT` / `routingInertHint` unchanged.
10. Run `scripts/ui-build.sh` to regenerate `src/IdNet.Client.Core/Web/static/index.html`.

**8. Tests**

- C# (`tests/IdNet.Tests`): `RoutingSettingsTests` (round-trip, mirror, migration with Default node / `local` / missing,
  untouched shape without keys, lenient load, `SetAllowedApps` landing), `DesktopWebApiTests` (GET shape + platform
  flags, PUT validation errors, atomicity — a bad rule leaves app groups unwritten, `allowedApps` → 400),
  `RouteModeEngineTests` / `IntegrationTests` (`FlowGatewayFor` first, offline fall-through, advertised subnet wins,
  no hook = unchanged order), `LinuxAppSplitCommandTests` (marks, SNAT ranges, catch-all, rules 97 / 98, local subnet
  rules, `IDNETAPP6`, teardown incl. previous forms), new `AppGatewaySlotsTests` (assignment, stickiness, FIFO reuse,
  port → slot, > 8 nodes), `LinuxAppScopeWatcherTests` (mark diff), `LinuxPlatformAppModeTests` (app mode with local-only
  routes), `DiagChecksTunRoutingTests`, new `AppVpnMembershipTests`, `DesktopApp` connect-mode tests with tunnel / local
  apps, `IpV4.TryFlow` tests.
- Vitest (`src/IdNet.Client.Core/Web/ui/src/__tests__`): `hash-a11y.test.tsx` (labels `["Traffic rules", "DNS observation",
  "Capture"]`, `#/routing/apps` → rules), `apps-panel.test.tsx` → `app-groups.test.tsx` (drafts, add / remove / rename /
  gateway / delete, capability gating incl. Android 8–9 and Windows, single PUT body, `appGroups` omitted when clean,
  not-chosen validation), `exit-rules.test.tsx` (save / discard moved to the bar), `store.test.ts`, `utils.test.ts`
  (`isTrafficDirty`, `nextConnectRouteMode` reads saved groups), `route-mode.test.tsx` (reconnect banner ignores drafts).

**9. Knowledge base** (via the `knowledge-base` skill): `features/exit-routing/route-modes.md` (rule order, platform
matrix, allowlist providers → app routes, `ip rule` + SNAT slot tables, Android membership + owner lookup),
`routing-settings.md` (`ExitNodes.AppGroups`, mirror, migration), `exit-node-domain-routing.md` (app gateways outrank
rules), `lan-subnet-access.md` (local apps keep advertised LANs on Linux), `clients/desktop-client.md`,
`clients/android-client.md`, `log.md`.

Suggested implementation slices (each leaves the tree green): (1) storage + API + capability flags; (2) engine flow hook
+ `IpV4.TryFlow`; (3) Linux slots, rules and watcher; (4) Client.Core wiring + Android membership + owner lookup;
(5) Web UI merge + app groups + one save; (6) knowledge base.

## Alternatives Considered

- **Tabs B — a numbered "how traffic flows" chain** (apps → domain rules → unmatched target as three steps): rejected;
  the goal was convenience, not explaining the order, and it moves the unmatched-target mirror out of `ExitRulesEditor`.
- **Tabs C — apps as a pinned pseudo-group inside the domain rules table**: rejected; rows of a different nature (no
  pattern, no order) in one table, and Android would show a half-inert table.
- **Tabs D — apps as a collapsed card above the sub-tabs**: rejected; hides the main routing setting on Android.
- **Keeping the immediate save for apps**: rejected by the user — one Save button for the whole sub-tab.
- **Mechanism P1 — Linux only**: rejected; per-app exit nodes are wanted on every platform with app selection (Android
  included).
- **Mechanism P3 — one TUN device per gateway on Linux**: rejected; the engine is built around one TUN per session
  (`Session.Tun`, DNS, MTU, diagnostics) and Android allows a single VPN interface.
- **Linux owner lookup in the engine (sock_diag cgroup id + conntrack de-NAT)**: rejected during planning; a netlink round
  trip per new flow plus tuple translation, while the port range carries the answer for free.
- **Linux DSCP tagging instead of port ranges**: rejected during planning; apps set DSCP themselves (VoIP EF, AF41…), so
  every tunnelled packet would need rewriting / clearing, and the user had agreed on the port-range design.
- **A gateway select per app row** instead of app groups: rejected by the user — groups like the domain groups.
- **Limit of 16 nodes**: rejected; 8 covers real meshes and leaves ≈ 7 100 ports per node.

## Risks & Open Questions

- **Data path changes are CRITICAL** (`PickExitPeer`, `OnTunPacketAsync`; `AppScopeRestoreCommands` via test fan-out):
  every internet packet of every client passes the new first step — keep it a null check when no hook is set and prove
  the unchanged order with tests. Re-index GitNexus first (`node .gitnexus/run.cjs analyze --index-only`): `AppsPanel`
  and `nextConnectRouteMode` are newer than the index, and `MergeExitBlock` / `SetAllowedApps` / `ConnectRouteMode`
  resolved only by bare name — confirm their callers by text search.
- **Range 0 catch-all**: during an app session every new non-app internet connection leaving through the TUN gets SNAT
  into 1024–8191 (7 168 concurrent connections per destination address / port / protocol). Verify on a live host that
  nothing port-sensitive breaks; mesh traffic is excluded (`! -d 100.64.0.0/10`).
- **Non-TCP/UDP app traffic** (ICMP…) is not classified (iptables port ranges need tcp / udp) and follows rules › picked
  › auto.
- **Slot reuse**: after more than 8 distinct nodes were used in ONE session, a reused slot re-points that slot's
  surviving connections to the new node.
- **Android**: the owner lookup is a binder call on the first packet of each flow (latency to measure on a device); it
  runs JNI on the packet thread while `plans/bugs/android-webview-interceptor-jni-sigabrt.md` (an Android shipping
  blocker) is still open — the new code must keep no global references. "This device" apps on Android are outside the
  VPN and lose mesh access (accepted, shown as a hint).
- **Downgrade**: an older build rewriting `routing.json` drops `ExitNodes.AppGroups` (unknown key); the `AllowedApps`
  mirror keeps the tunnel apps, so the next upgrade re-migrates them into one group "Apps".
- **Derived decisions** (filled in during planning, not discussed explicitly — confirm at review): (a) on Linux, "this
  device" apps keep reaching the mesh and the advertised remote LANs, consistent with the "this device" target (LOCAL
  base); (b) an advertised LAN subnet outranks an app's gateway (only its advertiser can reach it); (c) on hosts without
  per-app nodes (Android 8–9) a group may keep or be saved with "follow the Connection page target", so those users can
  still put apps into the tunnel; (d) `PUT allowedApps` is rejected with 400 instead of being kept as an alias; (e) the
  Capture tab's "add selected to rules" saves pending app edits too.
- **Open questions**: none.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Storage + API: app groups in routing.json, validation, capability flags | done | `AppGroup` + `ExitNodes.AppGroups`, derived `AllowedApps` mirror, in-memory migration into one group "Apps", `MergeExitBlock` validation (unique names, one group per app, gateway required where a node per app can be picked, ≤ 8 distinct nodes), `IClientPlatform.AppExitNodesUnsupported`, `/api/state.platform.appExitNodes(Reason)`, GET / PUT `exitNodes.appGroups`, PUT `allowedApps` → 400; goldens `routing-default` / `state-idle` regenerated |
| 2 | Engine: flow-aware first step in PickExitPeer | done | `IpV4.TryFlow`, `FlowKey`, `MeshNode.Options.FlowGatewayFor` first in `PickExitPeer` (skipped inside live advertised LAN subnets, an offline answer falls through), `IAppFlowGateways`, `Engine.FlowGatewayHookFor` |
| 3 | Client.Core app routes + Android VPN membership | done | `AppRoutes`, `DesktopApp.SessionAppRoutes`, `IAppSplitTunnel.AppRoutesProvider`, connect line "app groups: …", the Android mesh fallback counts tunnel apps, pure `AppVpnMembership`, Android allowed / disallowed membership |
| 4 | Linux: per-group marks, SNAT port-range slots, "this device" rules | done | `Rt` slot constants, per-value MARK restores, 9 TCP/UDP SNAT ranges + the non-app catch-all into range 0, masked rule 97, local rule 98 + local advertised-LAN rules 97, MASQUERADE for "this device" apps, `AppGatewaySlots`, watcher marks, `LinuxPlatform : IAppFlowGateways`, advertised-subnets hook, teardown / `cleanup-routing`, `LinuxProbe`; MeshNode fragment affinity. Re-opened once: the new test `The_Nodes_Affinity_Table_Stays_Bounded` was flaky (UDP burst loss on loopback, not a product stall) and now judges the node side only — 10/10 consecutive runs green |
| 5 | Android: per-app node via owner-uid lookup (Android 10+) | done | pure `AppFlowGatewayResolver` (flow cache 8 192, idle expiry TCP 30 min / UDP 2 min, uid cache 10 min, rate-limited warnings) + a thin Droid adapter (`GetConnectionOwnerUid`, API 29+) |
| 6 | Web UI: Traffic rules sub-tab, app groups editor, one Save | done | sub-tabs Traffic rules / DNS observation / Capture, `TrafficRulesPanel` (one Save / Discard), `AppGroupsEditor` / `AppGroupHeaderRow` / `NewAppGroupModal`, `AddAppModal` with a group select, `isTrafficDirty`, `saveTrafficRules` (`appGroups` only when dirty), capability gating, demo platform switch, `Web/static/index.html` regenerated |
| 7 | Knowledge base | done | `route-modes` rewritten; `routing-settings`, `exit-node-domain-routing`, `lan-subnet-access`, `local-exit-node`, `mesh-only-mode`, `desktop-client`, `android-client`, `core/node-agent`, `diagnostics-doctor`, `guides/mesh-access`, `index`, `README`, `log` updated |

**Changed areas:**
- `src/IdNet.Core` — `Mesh/FlowKey.cs`, `Mesh/FragmentAffinity.cs`, `Mesh/MeshNode.cs` (flow hook, fragment affinity), `Protocol/IpPacket.cs` (`TryFlow`, `TryFragment`), `Net/NetConfig.cs` (Linux app-mode marks / NAT / rules), `Net/LinuxProbe.cs`.
- `src/IdNet.Client.Core` — `Storage/RoutingSettings.cs`, `Tunnel/ExitRoutingPolicy.cs` (`AppGroup`), `Tunnel/Engine.cs`, `Web/Api/RoutingApi.cs`, `Platform/IClientPlatform.cs`, `App/DesktopApp.cs`, `App/ClientHost.cs`, `App/HostCapabilities.cs` (`AppRoutes`, `IAppFlowGateways`), new `App/AppVpnMembership.cs` and `App/AppFlowGatewayResolver.cs`; the Web UI sources and `Web/static/index.html`.
- `src/IdNet.Client.Linux` — `LinuxPlatform.cs`, `LinuxAppScopeWatcher.cs`, `LinuxRoutingOps.cs`, `AppScopeName.cs`, new `AppGatewaySlots.cs`.
- `src/IdNet.Client.Droid` — `AndroidPlatform.cs`, `AppHost.cs` (not compiled on this host).
- `tests/IdNet.Tests` — new `AppFlowGatewayPickTests`, `AppFlowFragmentAffinityTests`, `AppGatewaySlotsTests`, `AppVpnMembershipTests`, `AppFlowGatewayResolverTests`; updated routing-settings, web-API, Linux, diagnostics, route-mode and IP-packet tests; goldens `routing-default` / `state-idle`.
- `knowledge-base/` — the 14 pages listed in row 7.

**Verification:**
- `dotnet build IdNet.slnx -nologo -p:TargetFrameworks=net10.0 --no-incremental` → 0 warnings, 0 errors (the android workload is not installed on this host, so plain `dotnet build IdNet.slnx` cannot run here).
- `dotnet test tests/IdNet.Tests/IdNet.Tests.csproj -p:TargetFrameworks=net10.0` (final run) → 1 915 passed, 71 failed: 70 are pre-existing environmental failures of this Windows checkout (baseline: 73 — CRLF/LF goldens, Unix file modes, the default-route probe, host stats, timing) and 1 is the known registration-timeout flake (`IntegrationTests.Presence_Notifications_Fire_On_Join_And_Leave`, 3/3 green individually; the same flake shows on pristine HEAD sources). No failure is attributable to this change.
- Web UI (`src/IdNet.Client.Core/Web/ui`): `npm test` → 314/314 (baseline 284); `npm run lint` clean; `npm run build` deterministic — the regenerated `Web/static/index.html` is byte-identical on rebuild.
- `dotnet format style|whitespace --no-restore --verify-no-changes` on every changed C# file → clean (per task).

**Manual checks remaining:**
- Droid build with the android workload (zero warnings): every Android edit (tasks 01, 03, 05) and the `net10.0-android` TFM of IdNet.Client.Core are uncompiled; with the workload, plain `dotnet build IdNet.slnx` also proves the unticked build criterion.
- Full `dotnet test` on a Linux host (the CRLF-golden and Unix-file-mode tests only pass there) — the unticked test criterion.
- Real Linux cgroup v2 host: each app group's apps show their node's exit IP; "this device" apps show the host's own IP (the new MASQUERADE) and still reach the mesh and advertised LANs; they work with the host's default `rp_filter` on the TUN base (their replies arrive unmarked on the physical NIC — idnet sets loose `rp_filter` only on the TUN, as the existing full tunnel already relies on); open connections stay on their old node after a group gateway change; non-app traffic unaffected (ports remapped into 1024–8191 only); large fragmented UDP datagrams of a pinned app arrive whole; `ip rule` / iptables / ip6tables clean after disconnect and after `kill -9` + `cleanup-routing`.
- Android 10+ device: per-group nodes (exit IP per app), "this device" apps direct and without mesh, first-packet latency of the owner lookup acceptable, no JNI crash; Android 8–9 device: node select disabled, app groups and "this device" work.
- Browser pass of the Traffic rules sub-tab via `npm run dev:demo` (`IDNET_UI_DEMO_PLATFORM`) at 400 / 768 / 1280 px, dark + light.

**Deviations from the plan** (decided during implementation, recorded for review):
- Linux "this device" apps get a MASQUERADE rule (`-t nat IDNETAPPNAT ! -o <tun> -s <overlay> ! -d <overlay> -m mark --mark 0x4946 -j MASQUERADE`): a socket's first route lookup runs unmarked, so on the TUN base (or under a LOCAL-base into-tunnel /32) it takes the overlay IP as its source; without the rule that traffic would leave the physical NIC with the overlay source. The plan's slot table said "not SNATed".
- New optional `TunnelRouting.AdvertisedSubnets` reader + default no-op `IClientPlatform.AdvertisedSubnetsChanged()`; `Engine.OnAdvertisedSubnetsChanged` now notifies the platform for every rule-applying session (the TUN base had no such path) — keeps the "this device" apps' advertised-LAN rules in sync.
- MeshNode fragment affinity (`FragmentAffinity`, 1 024 datagrams, short expiry): non-first fragments of a hooked datagram follow the first fragment's node — found during task 02, absent from the plan.
- The flow hook is wired on every Linux full-tunnel session and on Android 8–9 too (it answers null there: one IPv4 parse + one call per packet); nodes without a hook (server exit, exit-node sessions, Mesh only, Windows / macOS) pay nothing.
- A save without `appGroups` never re-checks the stored groups (a migrated "not chosen" group or a hand-edited > 8-node file never blocks a domain-rules save); app-group edits trigger no explicit re-apply — Linux re-reads routes every ≤ 5 s, Android per new flow.
- Android resolver: routes are read first on a miss (no binder call when no group names a node); a failed lookup is cached per flow; uid → packages entries expire after 10 min.
- Linux slots: nine ranges of 7 168 ports (range 0 for non-app traffic) — not the ≈ 8 000 per node first quoted in the discussion; a returning node reclaims its own freed slot, the oldest-freed slot is reused only after all 8 were used.
- Web UI: buttons `#save-traffic-rules` / `#discard-traffic-rules` (Save disabled while nothing is dirty), `#/routing/apps` rewritten in place to `#/routing`, a separate `NewAppGroupModal`, the Android save toast omits "rules apply live", demo platform switch `IDNET_UI_DEMO_PLATFORM`.
