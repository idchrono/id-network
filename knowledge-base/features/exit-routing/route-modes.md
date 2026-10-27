---
type: Domain
title: Route modes (Full tunnel / App split / Domain routing / Mesh only)
description: One explicit, mutually exclusive route mode in routing.json (full | apps | domains | mesh) decides at connect time whether a session full-tunnels, splits by app, applies per-domain exit rules or stays mesh-only — with one-time inference for old files, a FullTunnel:false downgrade mirror, capability degrade and the empty-app-list mesh fallback.
tags: [client, tunnel, routing, gateway, linux, android, macos, windows]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-27T07:30:45Z }
sources:
  - id: plan
    resource: plans/features/route-mode-selector.md
    title: Feature plan route-mode-selector (mode semantics table, decisions, acceptance criteria)
  - id: plan-combobox
    resource: plans/tasks/route-mode-combobox.md
    title: Task plan route-mode-combobox — the Routing mode control became a native select with a description line
  - id: type
    resource: src/IdNet.Client.Core/Storage/RouteMode.cs
    title: RouteMode enum + RouteModes wire names / Parse / TryParse / ToWire
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RouteMode key, inference, RouteModeStored, SetRouteMode, FullTunnel mirror + SetFullTunnel shim, policy always compiled
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: ConnectRouteMode (capability degrade, empty App split → mesh), SessionAllowedApps, /api/state routeMode + platform.appsReason
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectParams.RouteMode + RulesApply gating (rule hooks, observation, LOCAL-default base, LocalExitRouter, SelectGateway("local")), Engine.RouteMode
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: missingDefault ctor parameter — a domain session reads an unset default as direct
  - id: host
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: route-mode CLI dispatch, Linux allowlist provider = SessionAllowedApps, AppsUnsupported
  - id: droid-host
    resource: src/IdNet.Client.Droid/AppHost.cs
    title: Android AllowedPackagesProvider gated on the session mode
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing routeMode slot (400 on unknown), fullTunnel alias
  - id: cli
    resource: src/IdNet.Client.Core/Cli/RouteModeCommand.cs
    title: route-mode [full|apps|domains|mesh]
  - id: cli-exit-rules
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules enable|disable retired (exit 2), list banner names the route mode
  - id: ui-selector
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ConnectionCard.tsx
    title: '"Routing mode" native select (#route-mode), disabled options with reasons, #route-mode-desc description line, pending line'
  - id: ui-picker
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodePanel.tsx
    title: per-mode exit picker; Domain routing persists the unmatched-traffic target
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: ROUTE_MODES, routeModeUnavailable, nextConnectRouteMode, routeModePending, domainTarget
  - id: tests
    resource: tests/IdNet.Tests/RouteModeEngineTests.cs
    title: Mode matrix (engine gating, degrade, empty-apps fallback, session allowlist) — plus RoutingSettingsTests, RouteModeCliTests, DesktopWebApiTests, ui route-mode.test.tsx
---

# Purpose

How this machine routes its traffic while connected is ONE explicit choice, stored in the `RouteMode` key of
[routing.json](routing-settings.md) and picked on the Connection page of the shared web UI. Every client (Linux, macOS,
Windows, Android) gets the same selector. It replaces four implicit switches that used to decide this together:

- the "Full tunnel" checkbox, where off meant mesh-only;
- a non-empty app allowlist, which turned app split on by itself;
- a `local` default exit node, which silently switched the session to the LOCAL-default base;
- the `ExitRulesEnabled` master switch for per-domain exit rules.

The modes are mutually exclusive by design. Apps + domains cannot be combined. Switching modes never clears what another
mode owns: the app list, the rules, the groups and `ExitNodes.Default` all stay stored. The mode applies at **connect
time only**. A live session keeps the mode it connected with, and a change applies at the next connect.

# The four modes

| | Full tunnel (`full`) | App split (`apps`) | Domain routing (`domains`) | Mesh only (`mesh`) |
|---|---|---|---|---|
| Internet | everything → the selected gateway | the selected apps → the selected gateway, the rest direct | a matched rule → its gateway; unmatched → `ExitNodes.Default` (missing = `local` = direct) | untouched |
| Exit rules, DNS observation, capture | not applied | not applied | **applied** | not applied |
| App list | kept, ignored | applied (empty ⇒ the session runs mesh-only) | kept, ignored | kept, ignored |
| Exit picker | auto + nodes, no "this device" | auto + nodes, no "this device" | the target for unmatched traffic, "this device (direct)" first and default | hidden |
| `LocalExitRouter` | never created | never created | created (per-destination routes) | never created |
| Linux / Android / macOS + Windows | ✅ / ✅ / ✅ | ✅ (cgroup v2) / ✅ / disabled | ✅ / disabled / ✅ | ✅ / ✅ / ✅ |

- The DNS mode (`system` / `direct-doh`, [client DNS modes](../system-dns/client-dns-modes.md)) stays independent of the
  route mode. Mesh only still forces zone-only DNS.
- `LocalSubnets` LAN bypass applies in every routed mode.
- Exit-node sessions ignore apps and domains exactly as before. A stored `mesh` still conflicts with the exit-node role, and
  the engine refuses that connect.
- Mesh only is byte-identical to the [mesh-only mode](mesh-only-mode.md) session. Only its control changed, from a
  checkbox to an option of the "Routing mode" select.

# Storage

- **Key and wire names.** `RouteMode` holds `full | apps | domains | mesh` (`RouteModes` in `Storage/RouteMode.cs`).
  Parsing is trimmed and case-insensitive. `SetRouteMode(string)` rejects any other name with
  `unknown route mode '<x>' — use full, apps, domains or mesh` and writes nothing. An unknown value found on disk reads
  through the inference and is rewritten canonically on the next save.
- **When `full` is written.** `full` is written as NO key only while the state being written would infer `full` again: no
  app list, no applied rule and no `local` default. That covers every fresh or pre-feature machine, so their files keep
  their exact old shape. With such state stored, `full` lands as an explicit `"RouteMode": "full"`, so a restart cannot
  re-infer another mode.
- **Mesh mirror.** `mesh` also writes `FullTunnel: false`. Every other mode drops that key. An older build that reads the
  file therefore keeps mesh-only working. That is the only mode that survives a downgrade: an older build honours a
  non-empty `AllowedApps` regardless of mode, and `ExitRulesEnabled` keeps whatever value it had.
- **Derived getters.** `RoutingSettings.FullTunnel` is `RouteMode != Mesh`, and `MeshOnly => !FullTunnel` is unchanged.
- **`SetFullTunnel` shim.** It keeps its old signature and return contract, so the Android legacy migration and the web
  API's `fullTunnel` alias still call it. `false` selects `mesh`. `true` selects `full` only when the current mode is
  `mesh`, and is a no-op otherwise.
- **`ExitRulesEnabled`** is still read and written verbatim (downgrade). It no longer gates anything: the exit-routing
  policy is always compiled (`ApplyPolicyLocked`), and the engine decides per session. Its only remaining reader is the
  inference.
- **Carried everywhere.** The watcher hot reload, `Load`/`Save` and the legacy-profile seeding carry `RouteMode` like the
  other connect-time keys.

## Inference for files without the key

A file without a valid `RouteMode` reads as follows. The first match wins:

1. `FullTunnel: false` → `mesh`.
2. A non-empty `AllowedApps` → `apps`.
3. (`ExitRulesEnabled` not `false` AND ≥ 1 applied rule) OR `ExitNodes.Default == "local"` → `domains`. An applied rule is
   one whose group resolves, the same test the policy compiler uses.
4. Otherwise → `full`.

Reading never rewrites the file. The next save of any slot freezes the inferred mode into the file. Until then a keyless
file follows the inference live; for example, the Android migration that lands a legacy allowlist still yields `apps`.
`RouteModeStored` is false only while the mode is such a not-yet-frozen inference. A missing key that infers `full`
counts as stored, because no key is how `full` is written.

Upgrade consequences, by design:

- A machine with capture mode (`ObserveDns`) but no rules and a node default infers `full`, so capture no longer runs until
  the user picks Domain routing.
- A Linux machine that combined app split with domain rules infers `apps`, and its rules stop applying.
- In Full tunnel `ExitNodes.Default` is no longer a fallback candidate. The server-stored real-node preference keeps the pick.

# Connect: the effective mode

`DesktopApp.ConnectRouteMode()` turns the stored mode into the mode a connect runs with. The engine and the platforms see
only this effective mode:

| stored mode | condition | effective mode | log |
|---|---|---|---|
| `mesh` | — | `mesh` (`MeshOnly = true`) | — |
| any | exit-node session | unchanged (it ignores apps/domains anyway) | — |
| `domains` | `Platform.LocalExitUnsupported` set (Android) | `full` | `route mode: domain routing is not supported on <platform> (<reason>) — this session runs as full tunnel` |
| `apps` | no app inventory (`DesktopApp.Apps` null: macOS, Windows, cgroup v1 Linux) | `full` | `route mode: app split is not supported on <platform> (no per-app tunnel selection) — this session runs as full tunnel` |
| `apps` | empty `AllowedApps` | `mesh` (`MeshOnly = true`) | `route mode: app split with no apps selected — this session runs mesh only (only the mesh is reachable, internet goes direct)` |
| otherwise | — | unchanged | — |

The result travels as `ConnectParams.RouteMode` (default `Full`, so old call sites keep their meaning) next to `MeshOnly`.
`Engine.RouteMode` reports the live session's effective mode: `Mesh` for any mesh-only session, and null while idle.

# Engine gating

`ConnectParams.RulesApply = RouteMode == Domains && !ExitNode && !MeshOnly` is the one per-session gate. The mesh-only
branch of `PumpAsync` is not touched.

- **Rule hooks.** `GatewayCandidatesFor` / `RuleGatewaysFor` are handed to the `MeshNode` only when `RulesApply` is true.
  Full and App split sessions keep the legacy pick order: preferred → anchor → first available.
- **DNS observation.** The observation wish, observe-only capture, the inert diagnosis, the `onForwardedAnswer` recording
  hook and `DnsStatus.ObservationActive` all require `RulesApply`. A full or apps session with `direct-doh` resolves through
  DoH but records nothing.
- **Hot reload.** `OnExitRoutingChanged` returns early for sessions without `RulesApply`.
- **Routing base.** `wantLocalBase = RulesApply && EffectiveDefault == local`. In a domain session the effective default is
  `preferred ?? ExitNodes.Default ?? local`, so a missing default means LOCAL-default (direct). `LocalExitRouter` is created
  only when `RulesApply` is true, with `missingDefault: local` so its own mode decision agrees. Full and App split always run
  `SetupFullTunnel`, whatever default is stored.
- **`SelectGateway("local")`** fails with `'this device' is only available in Domain routing` outside a domain session.

## Platform allowlist providers

Both hosts read the app list through `DesktopApp.SessionAllowedApps()`. It returns the stored list while the **live
session's** effective mode is `Apps`, and an empty list otherwise. The stored mode answers only while idle, for the
pre-session connect note.

- **Linux.** `IAppSplitTunnel.AllowedAppsProvider` uses it, so a stored mode switch made mid-session never flips the live
  app mode. The scope watcher re-reads the provider every ≤ 5 s, and list edits inside App split still land live.
- **Android.** `AllowedPackagesProvider` uses it too: an App split session bakes the list at `Establish()`, and Full keeps
  every app routed.

Because App split and Domain routing are exclusive, app mode never meets the local-exit router. The Linux app-mode branches
of `SetupLocalExitBase`, `Install/RemoveGlobalTunnelDefault` and `AddTunnelRoute` are gone, together with
`AddAppTunnelRoute` ([per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux)).

# Domain routing's unmatched-traffic target

In Domain routing the Connection-page picker IS the persisted target for unmatched traffic. A pick does two things:

1. `PUT /api/routing { exitNodes: { default } }`. `null` means "this device (direct)".
2. `POST /api/gateway/select`, but only when the live session itself runs Domain routing. Otherwise a toast says the pick
   applies at the next connect.

In Full tunnel and App split the picker only live-selects and never writes `ExitNodes.Default`. The Routing page's Save no
longer writes the default (nor `exitRulesEnabled`); it shows a read-only mirror, "unmatched traffic →", labelled
"this device (direct)" when unset. Rules keep their RU/EU steering: a node id as target means TUN-default via that node.

# Interface

- **Web API.** `GET /api/routing` returns `routeMode` and a derived `fullTunnel` (`mode != mesh`). `PUT` accepts `routeMode`:
  - a non-string is a 400 (`routeMode must be a string — use …`), and an unknown name is a 400 (`unknown route mode '<x>' — use …`);
  - it is validated with the other 400-capable slots before anything is written, so nothing is partially saved;
  - JSON null means absent;
  - `fullTunnel` is still accepted as an alias through the shim, and is ignored when `routeMode` is present.
  `/api/state.routeMode` is the live effective mode, omitted while idle. `/api/state.platform.appsReason` carries why App
  split is unavailable when the host knows (Linux cgroup v1 text) — see [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated).
- **CLI**, shared in Client.Core, so it works in every desktop binary:
  - `<binary> route-mode` prints `route mode: <mode>`, with ` (inferred — not stored yet)` when applicable;
  - `<binary> route-mode full|apps|domains|mesh` sets it: `… — applies at the next connect`. A bad name or extra arguments
    exit 2 with usage and write nothing;
  - `exit-rules enable|disable` exits 2 with `error: the exit-rules switch was replaced by route modes — use 'route-mode domains' or 'route-mode full'`;
  - `exit-rules list` prints `(not applied — route mode is <mode>; …)` whenever the mode is not `domains`.
- **Web UI (shared SPA):**
  - The Connection card has a "Routing mode" line: a native `<select id="route-mode">` inside `label.conn-setting`, built
    like the Transport line below it, with a next-connect badge. Its four options are `full`, `apps`, `domains`, `mesh`
    ("Full tunnel", "App split", "Domain routing", "Mesh only"), and its value is the stored mode. A pick is saved
    optimistically with `PUT {routeMode}` and reverted with a toast on failure. On Android the WebView opens the system
    picker instead of four wrapping controls.
  - A mode the host cannot run stays listed as a **disabled** option, so a stored but unavailable mode is still the
    shown value. The option's `title` is "`<label>` is not available here — `<why>`", and the visible
    `#route-mode-unavailable` line lists every unavailable mode's reason (spans `#route-mode-why-<mode>`), with
    "— connects run as full tunnel" after the stored one: App split when `platform.apps !== true` (`appsReason` or a
    generic text), Domain routing when `platform.localExit !== true` (`localExitReason`).
  - A visible `#route-mode-desc` line (`dim hint`) under the select spells out the stored mode (the component's
    `MODE_WORDS`, e.g. "full tunnel — all traffic through the exit node"). It follows the optimistic pick and reverts with it.
  - The select's `aria-describedby` is `route-mode-desc`, plus `route-mode-unavailable` and `route-mode-pending` while
    those lines are rendered.
  - `#route-mode-pending` appears while the live session runs another mode than the next connect would. That comparison uses
    the effective next-connect mode, so a degrade or an empty App split never reads as pending. The reconnect banner reason
    is "routing mode".
  - `AppsCard` renders only in App split and shows `#apps-empty-warning` ("no apps selected — only the mesh is reachable,
    internet goes direct") while the list is empty.
  - The exit picker follows the table above.
  - The Routing page's rule, group, observation and capture controls are enabled only in `domains`. Elsewhere they are
    disabled with a dim hint: `MESH_ONLY_HINT` in mesh, "applies only in Domain routing …" otherwise. The exit-rules
    master-switch checkbox is gone.
  - The DNS card still keys off the derived `fullTunnel`.

# Verification

- `RouteModeEngineTests` holds the mode matrix:
  - full/apps: full tunnel even with a `local` default, no router, no rule hooks, no recording, hot reload a no-op, `local` rejected;
  - domains with the default unset (LOCAL base, router stays LOCAL, observation, carve-ins) and with a node default;
  - the degrade and empty-apps fallback end to end, live `/api/state.routeMode`;
  - the session allowlist against a mid-session stored switch.
- `RoutingSettingsTests` covers every inference branch from pre-feature fixtures, the mirror, the shim, and the rule that
  switching never clears state. `RouteModeCliTests` and `DesktopWebApiTests` cover the CLI and the API. The UI side is
  `route-mode.test.tsx`.
- Still manual (plan): per-platform exit IPs per mode, `ip rule` / iptables state, and a downgrade to the previous build.

# Dependencies & scope

- Out of scope (plan): Domain routing on Android, which stays disabled because VpnService bakes routes at `Establish()`;
  `RouteMode` in the stats session record (`SessionInfo.MeshOnly` stays); app split on macOS and Windows.
- Builds on [exit-node domain routing](exit-node-domain-routing.md), [local exit node](local-exit-node.md),
  [domain capture mode](domain-capture-mode.md), [mesh-only mode](mesh-only-mode.md) and the
  [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) / [Android allowlist](../../clients/android-client.md).
- No protocol or server change.
