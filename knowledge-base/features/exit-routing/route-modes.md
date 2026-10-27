---
type: Domain
title: Route modes (Full tunnel / Mesh only)
description: One explicit route mode in routing.json (full | mesh) decides at connect time whether a session routes internet traffic or stays mesh-only. Full tunnel applies the selected apps, then the per-domain exit rules, then one unmatched-traffic target (auto | node | this device) — with keyless inference from FullTunnel, unknown stored values read as mesh, the FullTunnel:false mirror and the Android empty-list mesh fallback.
tags: [client, tunnel, routing, gateway, linux, android, macos, windows]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-27T10:52:50Z }
sources:
  - id: plan
    resource: plans/features/full-tunnel-app-domain-rules.md
    title: Feature plan full-tunnel-app-domain-rules (two modes, rule order, unmatched target, Linux re-slot, Routing → Apps)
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
    title: RouteMode key, keyless inference, unknown → mesh + warning, RouteModeStored, SetRouteMode + error texts, FullTunnel mirror + SetFullTunnel shim
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: ConnectRouteMode (Android empty-list fallback → mesh), ConnectAppsOnlyVpn / AppsOnlyVpn, SessionAllowedApps, /api/state routeMode + platform.appsReason
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectParams.RouteMode / AppsOnlyVpn, RulesApply gating, EffectiveDefault (missing = auto), wantLocalBase, SelectGateway("local") + AppliesAtNextConnect
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: missingDefault ctor parameter — the engine passes null (a missing default is auto)
  - id: rt
    resource: src/IdNet.Core/Net/NetConfig.cs
    title: Linux ip rule slots Rt.PrioLanBypass 96 / PrioAppTunnel 97 / PrioDirect 98 + legacy slots, cleanup-routing drains
  - id: linux
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: app mode in both the TUN base (SetupFullTunnel) and the LOCAL base (SetupLocalExitBase)
  - id: linux-ops
    resource: src/IdNet.Client.Linux/LinuxRoutingOps.cs
    title: InstallAppTunnelDefault = LAN bypass 96 + app rule 97; RemoveAppTunnelDefault removes the app rule only
  - id: host
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: route-mode CLI dispatch, Linux allowlist provider = SessionAllowedApps, AppsUnsupported
  - id: droid-host
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: Android AllowedPackagesProvider — the list only in an AppsOnlyVpn session, else null (every app)
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing routeMode slot (400 for removed and unknown names), fullTunnel alias
  - id: api-tunnel
    resource: src/IdNet.Client.Core/Web/Api/TunnelApi.cs
    title: POST /api/gateway/select answers AppliesAtNextConnect as 200 { appliesAtNextConnect, message }
  - id: cli
    resource: src/IdNet.Client.Core/Cli/RouteModeCommand.cs
    title: route-mode [full|mesh]; removed names exit 2 with the "was removed" message
  - id: cli-exit-rules
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules enable|disable retired (exit 2, points to route-mode full), list banner only in mesh
  - id: ui-selector
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ConnectionCard.tsx
    title: '"Routing mode" native select (#route-mode) with two options, #route-mode-desc, #route-mode-pending'
  - id: ui-picker
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodeSetting.tsx
    title: Full-tunnel target picker (auto / nodes / this device) — the Connection card's "Exit node" line under Transport — persisting ExitNodes.Default and live-selecting
  - id: ui-apps
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AppsPanel.tsx
    title: Routing → Apps sub-tab — selected apps only, immediate save, capability gate
  - id: ui-add-app
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/AddAppModal.tsx
    title: "+ add app" modal with search over the inventory minus the selected apps
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: ROUTE_MODES, nextConnectRouteMode, routeModePending, unmatchedTarget / unmatchedTargetLabel, localTargetOffered
  - id: ui-inert
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/meshOnly.ts
    title: MESH_ONLY_HINT + routingInertHint (mesh, or a host without per-destination routing)
  - id: tests
    resource: tests/IdNet.Tests/RouteModeEngineTests.cs
    title: Mode matrix (Full + target auto/node/local, Android per-app VPN + empty-list fallback, exit-node sessions, session allowlist) — plus RoutingSettingsTests, RouteModeCliTests, DesktopWebApiTests, Linux*CommandTests, ui route-mode / apps-panel tests
---

# Purpose

How this machine routes its traffic while connected is ONE explicit choice, stored in the `RouteMode` key of
[routing.json](routing-settings.md) and picked in the Connection page's "Routing mode" select of the shared web UI (or with
the `route-mode` CLI). Every client (Linux, macOS, Windows, Android) gets the same select. There are two modes:

- **Full tunnel** (`full`) routes internet traffic. It applies the app list and the per-domain exit rules in one fixed
  order and sends everything else to one explicit target.
- **Mesh only** (`mesh`) joins the mesh and touches nothing else on the host ([mesh-only mode](mesh-only-mode.md)).

History: plan route-mode-selector (archived) introduced the key with four mutually exclusive modes. Plan
full-tunnel-app-domain-rules removed the two middle ones, the former "apps" and "domains" modes; their app list and domain
rules now apply inside Full tunnel. A stored `apps` / `domains` value now reads as Mesh only (see [Storage](#storage)).

Switching modes never clears anything: the app list, the rules, the groups and `ExitNodes.Default` all stay stored. The
mode applies at **connect time only**. A live session keeps the mode it connected with, and a change applies at the next
connect.

# The rule order in Full tunnel

For internet-bound traffic of a Full-tunnel session, the first match wins:

1. **A selected app** (routing.json `AllowedApps`, edited in Routing → Apps) → the tunnel, always — even to a domain whose
   rule says "this device". Its gateway: a matching node rule → the picked node → auto. Packets inside the tunnel carry no
   app identity, so an app cannot have its own exit node.
2. **A matching domain rule** ([exit-node domain routing](exit-node-domain-routing.md)) → a node rule sends it through the
   tunnel via that node; a `local` rule sends it direct ([local exit node](local-exit-node.md)).
3. **Everything unmatched** → the **target** picked on the Connection page, stored as `ExitNodes.Default`:

   | `ExitNodes.Default` | target | routing base |
   |---|---|---|
   | missing | **auto** — the first available exit-node | TUN-default (catch-all into the tunnel, direct carve-outs for `local` rules) |
   | a node id | that node | TUN-default |
   | `"local"` | **this device (direct)** | LOCAL-default (direct by default, per-destination into-tunnel routes for node rules) |

LAN traffic (`LocalSubnets` bypass) and mesh traffic are unaffected for every app. Exit-node sessions ignore apps and
domains exactly as before.

```mermaid
flowchart LR
  M{route mode} -->|full| A{selected app?}
  A -->|yes| T1[tunnel: node rule › picked node › auto]
  A -->|no| R{domain rule?}
  R -->|node| T2[tunnel via that node]
  R -->|local| D[direct]
  R -->|none| U[target: auto / node / this device]
  M -->|mesh| X[mesh only]
```

## Per platform

A platform that can do only one half of the order applies that half:

| | Linux (cgroup v2) | Linux (cgroup v1) | macOS / Windows | Android |
|---|---|---|---|---|
| Selected apps | ✅ (systemd scopes, live edits) | — (`appsReason`) | — (no app inventory) | ✅ only with target "this device" (per-app VPN), next connect |
| Domain rules, DNS observation, capture | ✅ | ✅ | ✅ | — (`localExitReason`) |
| Target "this device (direct)" | ✅ LOCAL base | ✅ LOCAL base | ✅ LOCAL base | ✅ = only the selected apps use the VPN |
| Mesh only | ✅ | ✅ | ✅ | ✅ |

- **macOS / Windows**: Full tunnel behaves like the former domain mode — target "this device" → LOCAL base, auto/node →
  TUN base with direct carve-outs. The Apps sub-tab shows the "not available" reason.
- **Android** (`Platform.LocalExitUnsupported` set — VpnService bakes routes at `Establish()`): domain rule controls are
  disabled with `platform.localExitReason`. Target auto/node → every app in the VPN. Target "this device" + a non-empty
  app list → `AddAllowedApplication` for the selected apps only, everything else direct. Target "this device" + an empty
  list → the connect runs mesh only and logs why (see [Connect](#connect-the-effective-mode)).

The DNS mode (`system` / `direct-doh`, [client DNS modes](../system-dns/client-dns-modes.md)) stays independent of the
route mode; Mesh only still forces zone-only DNS.

# Storage

- **Key and wire names.** `RouteMode` holds `full | mesh` (`RouteModes` in `Storage/RouteMode.cs`, `Names = "full or mesh"`).
  Parsing is trimmed and case-insensitive. `RouteModes.IsRemoved` recognises the removed names `apps` / `domains` only so
  the CLI and the API can say "was removed" instead of "unknown".
- **Reading the key** (`TryLoadAll` → `ReadRouteMode`, the same path for the watcher hot reload):
  - absent → inference: `FullTunnel: false` → `mesh`, otherwise `full`. The app list, the rules and the default are no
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
  (`ApplyPolicyLocked`); the engine decides per session.
- **`ExitNodes.Default`** is the Full-tunnel target: missing = auto, `"local"` = this device, a node id = that node.

Upgrade consequences, by design (plan Risks):

- former `apps` / `domains` files come up in Mesh only; the user picks Full tunnel again;
- a former domain-mode user without a stored default gets target `auto` and must pick "this device" to keep
  direct-by-default;
- former `full` users: their stored rules and app list start applying, and DNS observation runs in every Full session
  that wishes it;
- a keyless file no longer turns app split on from a non-empty `AllowedApps` (an Android legacy allowlist keeps every app
  in the VPN until "this device" is picked).

# Connect: the effective mode

`DesktopApp.ConnectRouteMode()` turns the stored mode into the mode a connect runs with:

| stored mode | condition | effective mode | log |
|---|---|---|---|
| `mesh` | — | `mesh` (`MeshOnly = true`) | — |
| `full` | exit-node session | `full` (it ignores apps/domains anyway) | — |
| `full` | `Platform.LocalExitUnsupported` set (Android), `ExitNodes.Default == "local"`, empty `AllowedApps` | `mesh` (`MeshOnly = true`) | `route mode: unmatched traffic goes direct and no apps are selected — this session runs mesh only (only the mesh is reachable, internet goes direct)` |
| `full` | otherwise | `full` | — |

`DesktopApp.ConnectAppsOnlyVpn()` computes the session's **`AppsOnlyVpn`** flag: a non-exit-node Full session on a
platform with `LocalExitUnsupported` whose stored default is `local` and whose list is non-empty. Both travel in
`ConnectParams` (`RouteMode` default `Full`, `MeshOnly`, `AppsOnlyVpn`). `Engine.RouteMode` reports the live session's
effective mode (`Mesh` for any mesh-only session, null while idle); `Engine.AppsOnlyVpn` / `DesktopApp.AppsOnlyVpn` the live
flag (false while idle).

# Engine gating

`ConnectParams.RulesApply = RouteMode == Full && !ExitNode && !MeshOnly` is the one per-session gate. The mesh-only branch
of `PumpAsync` is not touched.

- **Rule hooks.** `GatewayCandidatesFor` / `RuleGatewaysFor` are handed to the `MeshNode` when `RulesApply` is true. App
  traffic that enters the tunnel gets its gateway from `MeshNode.PickExitPeer` (rule gateways → advertised LAN subnet →
  preferred → policy candidates → anchor → first available); a `local` id simply falls through.
- **DNS observation.** The observation wish, observe-only capture, the `onForwardedAnswer` recording hook and
  `DnsStatus.ObservationActive` require `RulesApply` ([domain capture mode](domain-capture-mode.md)).
- **Hot reload.** `OnExitRoutingChanged` returns early for sessions without `RulesApply`.
- **Routing base.** `EffectiveDefault(preferred) = preferred ?? ExitRouting.Default` (missing = auto) and
  `wantLocalBase = RulesApply && EffectiveDefault == local`. On a `LocalExitUnsupported` platform the LOCAL base is not
  available: an `AppsOnlyVpn` session logs `local exit: unmatched traffic of non-selected apps goes direct (per-app VPN)`
  (Info), any other session warns `local exit node not supported on <platform>: <reason> — falling back to full tunnel`.
  `LocalExitRouter` is created when `RulesApply` holds and the platform supports per-destination routing, with
  `missingDefault: null` (auto), so its own mode decision agrees with `wantLocalBase`.
- **`SelectGateway("local")`** is accepted whenever `RulesApply`; mesh-only and exit-node sessions refuse it with
  `'this device' is only available in Full tunnel`. On a `LocalExitUnsupported` platform a live pick that crosses the
  connect-time local / non-local boundary (`Session.ConnectLocalTarget`) switches nothing and returns
  `Engine.AppliesAtNextConnect` ("this exit target applies at the next connect — reconnect to switch"), which
  `POST /api/gateway/select` answers as 200 `{ ok, appliesAtNextConnect: true, message }`.

## Platform allowlist providers

Both hosts read the app list through `DesktopApp.SessionAllowedApps()`: the stored list while the **live session's**
effective mode is `Full` (the stored mode answers only while idle), empty for mesh and exit-node sessions.

- **Linux.** `IAppSplitTunnel.AllowedAppsProvider` uses it. A stored mode switch made mid-session never flips the live app
  mode; the scope watcher re-reads the provider every ≤ 5 s, so list edits land live.
- **Android.** `AllowedPackagesProvider = app.AppsOnlyVpn && list non-empty ? list : null`. `null` keeps every app in the
  VPN; the list is baked at `Establish()`.

## Linux `ip rule` slots

App mode (a non-empty list on a cgroup v2 host) starts in BOTH bases — `SetupFullTunnel` (TUN) and `SetupLocalExitBase`
(LOCAL): `BeginAppSession` → base setup → `SetupAppMode` + `InstallAppTunnelDefault` + `StartAppScopeWatcher`. The app rule
is independent of the base; `Install/RemoveGlobalTunnelDefault` (a live target flip) toggle only the prio-100 catch-all
and never touch the app rule.

| prio | rule | constant |
|---|---|---|
| 96 | LAN bypass `to <LocalSubnet> lookup main` | `Rt.PrioLanBypass` |
| 97 | selected apps `fwmark 0x4945 lookup 200` | `Rt.PrioAppTunnel` |
| 98 | direct carve-outs `to <ip>/32 lookup main` (`local` rules on the TUN base) | `Rt.PrioDirect` |
| 99 | idnet's own marked sockets → main (loop avoidance) | `Rt.PrioMarked` |
| 100 | catch-all into table 200 (TUN base) / per-domain into-tunnel `/32`s (LOCAL base) | `Rt.PrioTunnel` |
| 101 | advertised LAN subnets into the tunnel (LOCAL base) | `Rt.PrioTunnelSubnet` |

- LAN bypass beats the app rule, so the LAN stays physical for selected apps; the app rule beats the direct carve-outs, so
  a selected app enters the tunnel even for a `local` domain.
- In an app session the LAN bypass is installed by `InstallAppTunnelDefault` even on the LOCAL base, and a live flip to
  the LOCAL base (`RemoveGlobalTunnelDefault`) removes only the catch-all, keeping the bypass.
- Crash recovery: teardown also deletes the old slots of earlier builds (LAN bypass at 98 = `Rt.LegacyPrioLanBypass`, the
  app rule at 101 = `Rt.LegacyPrioAppTunnel`, always with the fwmark selector). `cleanup-routing` runs the app-mode
  teardown and drains every rule at 96 and 98 with selector-less deletes (`NetCommand.UntilFails`).
- The doctor's routing probe (`LinuxProbe.Assess`) judges the two-mode shapes: mesh = nothing of ours; full = the fwmark
  escape is mandatory, an app rule at 101 is debris ([diagnostics doctor](../diagnostics/diagnostics-doctor.md)).

More on the app mechanics (scopes, marking, `run` helper): [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux).

# Interface

- **Web API.** `GET /api/routing` returns `routeMode` (`full` | `mesh`) and a derived `fullTunnel` (`mode != mesh`). `PUT`
  accepts `routeMode`:
  - a non-string is a 400 (`routeMode must be a string — use full or mesh`); `apps` / `domains` are a 400
    (`route mode '<x>' was removed — use full or mesh`); any other unknown name is a 400
    (`unknown route mode '<x>' — use full or mesh`);
  - it is validated with the other 400-capable slots before anything is written; JSON null means absent;
  - `fullTunnel` is still accepted as an alias through the shim, and ignored when `routeMode` is present;
  - `exitNodes.default`: null = auto, `"local"` = this device, a node id = that node.

  `/api/state.routeMode` is the live effective mode (`full` / `mesh`), omitted while idle. `/api/state.platform.appsReason`
  carries why the Apps sub-tab is unavailable when the host knows (Linux cgroup v1 text) — see
  [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated).
- **CLI**, shared in Client.Core, so it works in every desktop binary:
  - `<binary> route-mode` prints `route mode: full|mesh`, with ` (inferred — not stored yet)` when applicable;
  - `<binary> route-mode full|mesh` sets it: `route mode set to <mode> — applies at the next connect`;
  - `route-mode apps|domains` exits 2 with `error: route mode '<x>' was removed — app and domain rules now apply in full tunnel; use 'route-mode full' or 'route-mode mesh'`;
    another unknown name exits 2 with the error plus usage; extra arguments exit 2 with usage. Validation runs before the
    store is opened, so nothing is written;
  - `exit-rules enable|disable` exits 2 with `error: the exit-rules switch was replaced by route modes — use 'route-mode full' (rules apply in full tunnel)`;
  - `exit-rules list` prints `(not applied — route mode is mesh; the settings below are kept, 'route-mode full' applies them)`
    only in mesh.
- **Web UI — Connection page** (shared SPA):
  - "Routing mode": a native `<select id="route-mode">` inside `label.conn-setting` with a next-connect badge and two
    options, "Full tunnel" and "Mesh only" (`ROUTE_MODES`). A pick is saved optimistically with `PUT {routeMode}` and
    reverted with a toast on failure. `#route-mode-desc` spells out the stored mode (`MODE_WORDS`: "full tunnel — selected
    apps and domain rules first, the rest to the target below" / "mesh only — peers reachable by overlay IP, nothing else
    on this machine is touched"). The select's `aria-describedby` is `route-mode-desc`, plus `route-mode-pending` while
    rendered.
  - `#route-mode-pending` appears while the live session runs another mode than the next connect would. The comparison uses
    the effective next-connect mode (`nextConnectRouteMode`: mesh for a host without local exit + target `local` + empty
    list), so the Android fallback never reads as pending. The reconnect banner reason is "routing mode".
  - The **target picker** (`ExitNodeSetting`, `#gateway-select`) is the Connection card's third setting line, "Exit node",
    under Transport (no apply badge; its status/hint lines sit under it — there is no separate Exit Node card, and the
    Connection page is a single column at every width, ≥1200px included). It is shown in Full tunnel, connected or not,
    and replaced by the dim mesh-only hint in Mesh only. Options: "auto (first available)", the exit-nodes (plus an offline stored one), and "this device (direct)"
    where `localTargetOffered` (`platform.localExit === true || platform.apps === true`). A stored `local` the host cannot
    offer stays visible but disabled with the reason. On Android `#gateway-local-hint` reads "this device (direct): only
    the selected apps use the tunnel". A pick does `PUT /api/routing { exitNodes: { default } }` (auto = null), then —
    only while a Full session is live — `POST /api/gateway/select`; an `appliesAtNextConnect` answer or an idle/mesh
    session toasts "applies at the next connect".
- **Web UI — Routing page** (`#/routing/<sub>`): sub-tabs **Rules | Apps | DNS observation | Capture**.
  - Rules, groups, DNS observation and Capture are enabled in Full tunnel. `routingInertHint` disables them with
    `MESH_ONLY_HINT` in mesh, and with "domain rules are not available on <platform> — <reason>; rules are kept, not
    applied" on a host with `platform.localExit === false` (Android). The read-only mirror reads "unmatched traffic →
    auto | <node> | this device (direct)" (`unmatchedTargetLabel`), picked on the Connection page. The Rules hint says
    selected apps (the Apps tab) beat the rules.
  - **Apps** (`#/routing/apps`, `AppsPanel`): lists ONLY the selected apps (`#apps-list`: label + id + remove button
    `#app-remove-<id>`; id only when the inventory no longer has it). "+ add app" (`#add-app`) opens `AddAppModal`: a
    search box `#add-app-search` (case-insensitive substring on label and id) over `/api/apps` minus the selected apps;
    a click adds and saves, and the modal stays open. Add/remove save at once with `PUT /api/routing { allowedApps }`,
    optimistic with revert + toast on failure. Without `platform.apps === true` the panel shows `#apps-unavailable`
    (`appsReason` or "app selection is not available on this device") and fetches nothing; with it, `/api/apps` is fetched
    once, the first time the sub-tab is shown. `#apps-empty-warning` appears when the host has no local exit, the target
    is `local` and the list is empty (Android: the next connect would be mesh only). In mesh the panel shows `#apps-inert`
    (`MESH_ONLY_HINT`) and disables add/remove. Apply badges: Linux turning the list on/off → next connect, edits while
    on → live; Android → next connect.
  - The DNS card still keys off the derived `fullTunnel`.

# Verification

- `RouteModeEngineTests`: Full + target auto/node (TUN base, router, rule hooks, observation, `local` accepted), Full +
  target `local` (LOCAL base), a `LocalExitUnsupported` platform + `local` + list (AppsOnlyVpn, no fallback warning) and +
  empty list (mesh), exit-node sessions ignore apps/domains, live `/api/state.routeMode`, the session allowlist against a
  mid-session stored change.
- `RoutingSettingsTests`: absent key (FullTunnel false/true/absent), `apps` / `domains` / garbage → mesh + warning +
  canonical rewrite, hot reload of a garbled key, full = no key, the mirror, the shim, switching never clears state.
- `LinuxPlatformAppModeTests`, `LinuxLocalExitCommandTests`, `LinuxAppSplitCommandTests`: app mode in both bases, exact
  command lists with slots 96/97/98, base flips leave the app rule alone, cleanup removes new and old slots.
- `RouteModeCliTests`, `DesktopWebApiTests`: removed names rejected with the exact messages, nothing written.
- Vitest: `route-mode.test.tsx`, `apps-panel.test.tsx`, `exit-rules.test.tsx`, `hash-a11y.test.tsx`,
  `apply-semantics.test.tsx`.
- Still manual (plan): per-app exit IPs on Linux with each target, a `local` rule hit by a selected app, `ip rule` state per
  slot, live target flip, `kill -9` + `cleanup-routing`, Android this device + list / + empty list / node, upgrades from
  files with `apps`, `domains`, garbage and no key.

# Dependencies & scope

- Out of scope (plan): domain rules on Android (VpnService bakes routes at `Establish()`); app selection on macOS and
  Windows (no app inventory); a per-app exit node; `RouteMode` in the stats session record (`SessionInfo.MeshOnly`
  stays); removing the `ExitRulesEnabled` key.
- Builds on [exit-node domain routing](exit-node-domain-routing.md), [local exit node](local-exit-node.md),
  [domain capture mode](domain-capture-mode.md), [mesh-only mode](mesh-only-mode.md) and the
  [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) / [Android allowlist](../../clients/android-client.md).
- No protocol or server change.
