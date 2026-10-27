---
type: feature
status: completed
created: 2026-10-27
updated: 2026-10-27
---

# Route mode selector: Full tunnel / App split / Domain routing / Mesh only

## Status: Completed (2026-10-27 — bda23b8)

## Summary

Replace today's implicit, scattered routing choices — the "Full tunnel" checkbox (off = mesh-only), the per-app allowlist
that is "on" whenever it is non-empty, the "this device" pick that silently switches to LOCAL-default, and the per-domain
exit-rules master switch — with ONE explicit, mutually exclusive **route mode** chosen on the Connection page of the shared
web UI: **Full tunnel** (everything through the mesh exit node), **App split** (only the selected apps), **Domain routing**
(only domains matched by exit rules; unmatched traffic goes to a selectable target, direct by default) and **Mesh only**
(peers by overlay IP, host untouched). The machinery for every mode already exists on desktop (plans mesh-only-mode,
local-exit-node, exit-node-domain-rules, linux-per-app-split-tunnel) and for three of them on Android; this plan makes the
choice explicit, stored in one key, and stops switching modes silently erasing the user's app list or gateway pick.

## Context

- Origin: a `find-a-way` discussion on 2026-10-27 (Linux + Android in focus, shared UI so every desktop gets the selector).
  Option **B1 + D0** was chosen; every decision below was settled with the user — none is open.
- What exists today (all applies at CONNECT time unless noted):
  - `RoutingSettings` (`src/IdNet.Client.Core/Storage/RoutingSettings.cs`):
    - `FullTunnel` (`_fullTunnel`, written only when `false`), `MeshOnly => !FullTunnel`, `SetFullTunnel(bool)` —
      impact **CRITICAL**: called by the Android legacy migration (`src/IdNet.Client.Droid/LegacySettingsMigration.cs:214`)
      and `RoutingApi`;
    - `AllowedApps` / `SetAllowedApps` — empty = every app routed, non-empty = app split (Android packages / Linux desktop-ids);
    - `ExitRoutingEnabled` (`_exitEnabled`, key `ExitRulesEnabled`, missing = ON) — master switch; the policy is built only
      `if (_exitEnabled ?? true)` (`RoutingSettings.cs:258`), otherwise the shared `ExitRoutingPolicy` is emptied;
    - `ExitNodes.Default` (`_defaultExitNode`, `SetDefaultExitNode`, `MergeExitBlock`) — persisted default, may be the
      `Gateway.Local = "local"` sentinel.
  - `DesktopApp.RequestConnect` (`src/IdNet.Client.Core/App/DesktopApp.cs` ~line 440) builds `ConnectParams` with
    `MeshOnly: Routing.MeshOnly`; it never passes `PreferredExitNodeId` on desktop.
  - `Engine` (`src/IdNet.Client.Core/Tunnel/Engine.cs`):
    - `EffectiveDefault(preferred) => preferred ?? ExitRouting?.Default` (line ~511);
    - `PumpAsync` routing block (~1217–1275): `MeshOnly` branch (zero footprint) → else `wantLocalBase =
      EffectiveDefault(...) == Gateway.Local` → `SetupLocalExitBase` or `SetupFullTunnel`; unsupported local exit degrades
      to full tunnel with a warning; `LocalExitRouter` is created when `LocalExitUnsupported is null`. Impact **HIGH**
      (`RequestConnect`, `ReconnectAsync`, `ConnectCore`).
    - Rule wiring into `MeshNode.Options`: `GatewayCandidatesFor` / `RuleGatewaysFor` built from `ExitRouting` (~605–622).
    - DNS observation wish: `wished = !ExitNode && !MeshOnly && ExitRouting is { WantsObservation: true }` (~856), plus
      `observeOnly`, `rulesInert`, the `onForwardedAnswer` record hook (~861–935).
    - `SelectGateway` accepts `local` without a gateway check, `SetPreferredGateway(id, notifyServer: !isLocal)`, then
      `LocalExit.Apply()` (live LOCAL↔TUN flip).
  - Exit-node picker persistence: the Connection-page picker (`connection/ExitNodePanel.tsx`) only calls
    `POST /api/gateway/select` (live, the server stores real-node preferences); `ExitNodes.Default` is written only when the
    Routing page is saved (`routing/ExitRulesEditor.tsx` "default exit-node … follows your pick on the Connection page —
    stored here when you save"). This is why the domain-mode target must get its own explicit write (Approach step 6).
  - Linux (`src/IdNet.Client.Linux/LinuxPlatform.cs`): `AllowedAppsProvider` wired by `ClientHost` (`ClientHost.cs:251`,
    `() => app.Routing.AllowedApps`); `_appMode` switches `SetupFullTunnel` to `SetupAppMode` + `InstallAppTunnelDefault`
    and also app-mode branches of `SetupLocalExitBase` (line 81), `Install/RemoveGlobalTunnelDefault` (87–88) and
    `AddTunnelRoute` → `AddAppTunnelRoute` (90) — the "apps + domain rules" combination.
  - Android (`src/IdNet.Client.Droid`): `AppHost.cs:75` wires `platform.AllowedPackagesProvider` (null when empty);
    `AndroidPlatform.AllowedPackagesNow()` feeds `AddAllowedApplication` at `Establish()`; `defaultRoute = !p.MeshOnly &&
    !p.ExitNode`; `LocalExitUnsupported` is set (VpnService bakes routes at Establish), so local exit / domain routing is
    impossible there today.
  - API (`src/IdNet.Client.Core/Web/Api/RoutingApi.cs`): `GET /api/routing` returns `fullTunnel`, `allowedApps`, exit block;
    `PUT` is per-key tri-state (`fullTunnel` at ~139 → `SetFullTunnel`). `/api/state.platform.{apps, localExit,
    localExitReason}` are the capability flags (`DesktopApp.GetState` ~194–196).
  - UI (`src/IdNet.Client.Core/Web/ui/src`): `pages/connection/ConnectionCard.tsx` hosts the "Full tunnel" checkbox
    (`useOptimisticRoutingFlag("fullTunnel", …)`); `AppsCard.tsx` (gated on `platform.apps`); `ExitNodePanel.tsx`
    (`meshOnlySet = !fullTunnel`); `fullTunnel` is also read by `DnsCard.tsx`, `ExitRulesEditor.tsx`, `CaptureTable.tsx`,
    `GroupHeaderRow.tsx`, `App.tsx`, `store.ts`, `types.ts`; `connection/meshOnly.ts` has the shared hint.
  - CLI: `exit-rules enable|disable` in `src/IdNet.Client.Core/Cli/ExitRulesCommand.cs` (dispatched from
    `ClientHost.cs:50`).
- Knowledge base: `knowledge-base/features/exit-routing/{routing-settings,mesh-only-mode,exit-node-domain-routing,
  local-exit-node,domain-capture-mode}.md`, `knowledge-base/clients/{desktop-client,android-client}.md`.
- No open plan overlaps; the only open item (`bugs/android-webview-interceptor-jni-sigabrt.md`) is unrelated.

## Scope

Included:

- New `RouteMode` key (`full | apps | domains | mesh`) in `routing.json`, the single source of truth, with one-time
  inference for files that lack it and a `FullTunnel:false` mirror for downgrade.
- Engine/session gating so each mode applies exactly its own machinery (rules and DNS observation only in `domains`,
  allowlist only in `apps`, zero footprint in `mesh`).
- Domain routing's selectable target for unmatched traffic (`ExitNodes.Default`, missing = `local` = direct).
- Replacing the exit-rules master switch with the mode (UI checkbox removed, CLI `enable|disable` retired, new
  `route-mode` CLI).
- Shared web UI: a four-segment selector on the Connection page replacing the "Full tunnel" checkbox; per-mode visibility
  of `AppsCard`, the exit picker and the Routing-page rule controls; unsupported segments disabled with a reason.
- App split with an empty list: UI warning; the session runs as mesh-only on every platform.
- Linux: remove the now-unreachable app-mode local-exit branches.
- All platforms get the selector (Linux, Android, macOS, Windows); availability per capability flags.
- Tests and knowledge-base updates (via the `knowledge-base` skill at commit).

Excluded:

- Domain routing on Android (D0: segment disabled; D1/D2 deferred).
- `RouteMode` in the stats session record (deferred; `SessionInfo.MeshOnly` stays as is).
- Any protocol or server change; exit-node sessions (they keep ignoring apps/domains exactly as today).
- Combining modes (e.g. apps + domains) — explicitly impossible by design.
- App split on macOS/Windows (no capability today).

## Acceptance Criteria

- [x] `routing.json` gains `RouteMode` (`"apps" | "domains" | "mesh"`; `full` is written as NO key, `WhenWritingNull`), and
      `SetRouteMode` accepts exactly the four names (trimmed, case-insensitive) and rejects anything else with a message.
- [x] A file without `RouteMode` reads (once, then persists on next save) as: `FullTunnel=false` → `mesh`; else non-empty
      `AllowedApps` → `apps`; else (`ExitRulesEnabled` ≠ false AND ≥1 applied (grouped) rule) OR `ExitNodes.Default ==
      "local"` → `domains`; else `full`. Pre-feature fixtures for every branch are covered by `RoutingSettingsTests`.
- [x] `mode=mesh` additionally writes `FullTunnel:false`; every other mode writes no `FullTunnel` key — an older build
      reading the file keeps mesh-only working.
- [x] `RoutingSettings.FullTunnel`/`MeshOnly` are derived from the mode; `SetFullTunnel(false)` sets `mesh`,
      `SetFullTunnel(true)` sets `full` only when the mode is `mesh` (otherwise no change); the Android legacy migration is
      untouched and its tests stay green.
- [x] Switching modes never clears `AllowedApps`, rules, groups or `ExitNodes.Default`.
- [x] **Full tunnel**: all traffic through the selected gateway; rules (incl. `local` rules), `ExitNodes.Default` and DNS
      observation/capture are not applied; `LocalExitRouter` is not created; `SelectGateway("local")` is rejected while the
      session is not in domain mode; the picker shows no "this device" entry.
- [x] **App split** (non-empty list): only the selected apps enter the tunnel via the selected gateway (Linux fwmark app mode,
      Android `AddAllowedApplication`); no rules, no observation, no `LocalExitRouter`; picker without "this device".
- [x] **App split with an empty list**: the UI shows a warning ("no apps selected — only the mesh is reachable, internet
      goes direct"); the connect runs with `MeshOnly=true` and logs why, on Linux and Android alike.
- [x] **Domain routing**: rules and DNS observation/capture apply; unmatched traffic goes to `ExitNodes.Default`, where a
      missing value means `local` (direct, LOCAL-default base) and a node id means TUN-default via that node (today's
      RU/EU steering preserved); picking in the Connection picker while in domain mode both live-selects AND persists
      `ExitNodes.Default`; the policy is built regardless of the old `ExitRulesEnabled` key.
- [x] **Mesh only**: byte-identical to today's mesh-only session (existing `MeshOnlyModeTests` green, unchanged).
- [x] A mode the platform cannot do (hand-edited `domains` on Android, `apps` on macOS/Windows or cgroup v1 Linux) degrades to
      `full` at connect with a warning log line; the UI shows that segment disabled with its reason
      (`platform.localExitReason` / an apps-unsupported reason).
- [x] `GET /api/routing` returns `routeMode` and a derived `fullTunnel` (`mode != mesh`); `PUT` accepts `routeMode` (400 on an
      unknown value, validated with the other 400-capable slots, no partial save) and still accepts `fullTunnel` as an alias
      through `SetFullTunnel`.
- [x] Connection page: a four-segment "Routing mode" selector (Full tunnel / App split / Domain routing / Mesh only) replaces
      the checkbox, with the next-connect badge; `AppsCard` renders only in `apps`; the exit picker is hidden in `mesh`, has no
      "this device" in `full`/`apps`, and in `domains` is labelled as the target for unmatched traffic with "this device
      (direct)" as default; Routing-page rule/group/observation controls are enabled only in `domains` (dim hint otherwise);
      the master-switch checkbox is gone.
- [x] CLI: `idnet-client-linux route-mode [full|apps|domains|mesh]` prints/sets the mode (shared `Cli` in Client.Core, works on
      every desktop binary); `exit-rules enable|disable` exits non-zero with a message pointing to `route-mode domains|full`.
- [x] Linux: the app-mode branches of `SetupLocalExitBase`, `InstallGlobalTunnelDefault`/`RemoveGlobalTunnelDefault` and
      `AddTunnelRoute` (and `AddAppTunnelRoute` down the stack if nothing else uses it) are removed after a GitNexus impact
      check; app-mode full tunnel (`SetupAppMode` + `InstallAppTunnelDefault`) stays.
- [ ] `Web/static/index.html` regenerated via `scripts/ui-build.sh`; `dotnet build IdNet.slnx` zero warnings; full test suite
      and the UI vitest suite green.
- [x] Knowledge base updated (routing-settings, mesh-only-mode, exit-node-domain-routing, local-exit-node,
      domain-capture-mode, desktop-client, android-client) plus a new concept page
      `knowledge-base/features/exit-routing/route-modes.md`.

## Approach

### Mode semantics (settled)

| | Full tunnel | App split | Domain routing | Mesh only |
|---|---|---|---|---|
| Internet | all → selected gateway | selected apps → selected gateway, rest direct | matched rule → its gateway; unmatched → `ExitNodes.Default` (missing = direct) | untouched |
| Exit rules + DNS observation/capture | off | off | **on** | off |
| App list | kept, ignored | applied (empty ⇒ mesh-only + warning) | kept, ignored | kept, ignored |
| Exit picker | shown, no "this device" | shown, no "this device" | target for unmatched, "this device (direct)" default | hidden |
| `LocalSubnets` LAN bypass | yes | yes | yes | n/a (as today) |
| Linux / Android / macOS+Windows | ✅ / ✅ / ✅ | ✅ (cgroup v2) / ✅ / disabled | ✅ / disabled (D0) / ✅ | ✅ / ✅ / ✅ |

DNS mode (`system` / `direct-doh`) stays independent of the route mode, as today.

### Before / After

```mermaid
flowchart LR
  subgraph Before
    FT[FullTunnel checkbox] -->|false ⇒ MeshOnly| E[Engine.PumpAsync]
    AA[AllowedApps non-empty] -->|implicit app mode| P[Platform]
    GW[Default = local] -->|implicit LOCAL-default| E
    MS[ExitRulesEnabled] -->|empties policy| E
    E --> P
  end
```

```mermaid
flowchart LR
  subgraph After
    RM[NEW: RouteMode full / apps / domains / mesh]:::changed --> RA[DesktopApp.RequestConnect]
    RM -.mirror when mesh.-> FT[FullTunnel:false in file]
    RA -->|MeshOnly = mesh or apps+empty| E[Engine.PumpAsync]
    RA -->|RouteMode| E
    AA[AllowedApps always kept] -->|only if apps| P[Platform]
    RU[Rules + Default] -->|only if domains| E
    E --> P
  end
  classDef changed stroke-width:3px
```

```mermaid
stateDiagram-v2
  [*] --> full
  full --> apps
  full --> domains
  full --> mesh
  apps --> domains
  apps --> mesh
  domains --> mesh
  note right of mesh: zero host footprint, as today
  note right of domains: Android — disabled (D0)
```

(Every transition is bidirectional; none clears the app list, rules or default.)

### Steps

Follow TDD per step (failing test first). Run GitNexus `impact` upstream on each symbol before editing it, and
`detect_changes` before committing.

1. **Core type.** Add `RouteMode { Full, Apps, Domains, Mesh }` with `Parse`/`TryParse`/`ToWire` helpers (pattern of
   `ParseTransport`/`TransportName` in `RoutingSettings`) — in `IdNet.Client.Core` (e.g. `Storage/RouteMode.cs`).
   Tests: round-trip, case/whitespace, unknown names rejected.

2. **Storage — `RoutingSettings`.**
   - Add `_routeMode` (nullable = not yet stored), `FileShape.RouteMode` (`WhenWritingNull`; `Full` serializes as null).
   - `RouteMode` getter: stored value, else the inference (order in Acceptance Criteria). "Applied rule" = a rule whose
     `Group` resolves to an existing group (same test `ApplyPolicyLocked` uses).
   - `SetRouteMode(RouteMode)`: persists; for `Mesh` also sets `_fullTunnel = false`, for others `_fullTunnel = null`.
   - Rewire `FullTunnel` → `RouteMode != Mesh`; `MeshOnly` unchanged (`!FullTunnel`).
   - `SetFullTunnel(bool)` becomes the shim: `false` → `SetRouteMode(Mesh)`; `true` → `SetRouteMode(Full)` only when the
     current mode is `Mesh`. Its signature/return contract stays, so `LegacySettingsMigration` and its tests are untouched.
   - Drop the `_exitEnabled` gate on policy compilation (line ~258): the policy is always built; the Engine decides per
     session. Keep reading/writing `ExitRulesEnabled` verbatim (downgrade), but nothing new consults `ExitRoutingEnabled`
     except the inference.
   - Watcher reload (`~532`) and `Load`/`Save`/legacy seeding carry `RouteMode` like the other connect-time keys.
   - Tests in `RoutingSettingsTests`: each inference branch from pre-feature fixtures; mirror written/removed; switching
     never clears `AllowedApps`/rules/default; shim behaviour; unknown on-disk value reads via inference (and is rewritten
     canonically on next save).

3. **Connect params — `DesktopApp.RequestConnect`.**
   - Add `RouteMode` to `ConnectParams` (`Engine.cs` record, default `Full` so tests/old call sites keep their meaning).
   - Compute `MeshOnly = mode == Mesh || (mode == Apps && Routing.AllowedApps.Count == 0)`; log the apps-empty reason once.
   - Pass `RouteMode` (after capability degrade — see step 4) so the Engine and platforms see the effective mode.

4. **Capability degrade.** In `RequestConnect` (or Engine `ConnectCore`, whichever already logs capability fallbacks):
   `Domains` with `Platform.LocalExitUnsupported != null` → `Full` + warning; `Apps` without an app capability (`DesktopApp.Apps
   is null`) → `Full` + warning. `/api/state` keeps reporting the stored mode; the live session's effective mode is exposed
   as `/api/state.routeMode` next to `meshOnly` (SPA shows a status line when they differ).

5. **Engine gating (`Engine.cs`, HIGH risk — cover with a mode matrix test, extending `MeshOnlyModeTests` style into a new
   `RouteModeEngineTests`).** Introduce a per-session `RulesApply = p.RouteMode == Domains && !p.ExitNode && !p.MeshOnly`:
   - `GatewayCandidatesFor` / `RuleGatewaysFor`: null unless `RulesApply` (Full/Apps behave like the legacy pick order).
   - Observation wish, `observeOnly`, `rulesInert`, the `onForwardedAnswer` recording hook: require `RulesApply`.
   - Hot-reload `OnExitRoutingChanged` re-apply: a no-op for sessions without `RulesApply`.
   - Routing base in `PumpAsync`: `wantLocalBase = RulesApply && (ExitRouting?.Default ?? Gateway.Local) == Gateway.Local`;
     `LocalExitRouter` is created only when `RulesApply`. Full/Apps always `SetupFullTunnel`.
   - `EffectiveDefault` in domain sessions: `preferred ?? ExitRouting?.Default ?? Gateway.Local`.
   - `SelectGateway("local")`: error (`"'this device' is only available in Domain routing"`) unless the session has
     `RulesApply`.
   - The `MeshOnly` branch itself is not modified.

6. **Domain-mode target persistence.** In domain mode the picker's choice is the persisted unmatched target:
   `ExitNodePanel` (when `routeMode === "domains"`) calls `POST /api/gateway/select` AND `PUT /api/routing
   { exitNodes: { default } }` (existing tri-state slot; `null` clears = direct). In Full/Apps it calls only
   `/api/gateway/select` and never writes `ExitNodes.Default`. `ExitRulesEditor`'s read-only default mirror shows the domain
   target ("unmatched traffic → …", "this device (direct)" when unset).

7. **Platform allowlist providers.**
   - `ClientHost.cs:251`: `split.AllowedAppsProvider = () => app.Routing.RouteMode == RouteMode.Apps ? app.Routing.AllowedApps : []`.
   - `AppHost.cs:75`: same gate (`null` unless mode is Apps and the list is non-empty).
   - Note the Linux scope watcher re-reads the provider every ≤ 5 s while app mode is on: a mode switch away from Apps
     mid-session must NOT tear down live app mode (connect-time semantics) — snapshot the mode at connect for the provider,
     or gate on the session's `RouteMode` rather than the live store. Test in `LinuxPlatformAppModeTests`.

8. **Linux dead-code removal.** With apps and domains exclusive, `LocalExitRouter` never runs during app mode. Remove the
   `_appMode` branches of `SetupLocalExitBase` (line 81), `InstallGlobalTunnelDefault`/`RemoveGlobalTunnelDefault`
   (87–88), `AddTunnelRoute` (90), and — if impact shows no other caller — `LinuxRoutingOps.AddAppTunnelRoute`,
   `NetConfig.AddAppTunnelRoute`/`AppTunnelRouteCommand`. Keep `SetupAppMode`, `InstallAppTunnelDefault`,
   `RemoveAppTunnelDefault` (used by app-mode full tunnel/teardown) and the cleanup commands (crash recovery of older
   builds' state must still delete fwmark-scoped /32 rules — keep `RemoveTunnelRoute`'s fwmark-agnostic delete). Update
   `LinuxLocalExitCommandTests` / `LinuxPlatformAppModeTests` accordingly.

9. **Web API — `RoutingApi.cs`.** `GET`: add `routeMode` (wire name), keep `fullTunnel` derived. `PUT`: `routeMode` slot
   (string; unknown/non-string → 400, validated together with the other 400-capable slots before any write; written with
   the connect-time keys, no policy re-apply), keep `fullTunnel` alias → `SetFullTunnel`. If both are present, `routeMode`
   wins. Tests in `DesktopWebApiTests`. `/api/state`: add the live session's `routeMode` (golden
   `tests/IdNet.Tests/goldens/state-idle.json` updated).

10. **CLI.** New `src/IdNet.Client.Core/Cli/RouteModeCommand.cs`, dispatched in `ClientHost.cs` next to `exit-rules`:
    `route-mode` prints the mode (and, if inferred, says so); `route-mode <name>` sets it ("applies at the next connect").
    `ExitRulesCommand` `enable|disable` → exit code 2 with `error: the exit-rules switch was replaced by route modes — use
    'route-mode domains' or 'route-mode full'`; `list`'s "feature DISABLED" banner becomes "not applied — route mode is
    <mode>" when the mode is not `domains`. Update the usage string.

11. **Shared web UI (`Web/ui/src`).**
    - `types.ts` / `store.ts`: `routeMode` from `GET /api/routing` and the live one from `/api/state`.
    - `pages/connection/ConnectionCard.tsx`: replace the checkbox with a 4-segment selector (radio group, keyboard
      accessible, `ApplyBadge kind="next-connect"`), optimistic PUT `{ routeMode }` with revert + toast (pattern of
      `useOptimisticRoutingFlag`). Segment disabled + tooltip: App split when `platform.apps !== true`; Domain routing when
      `platform.localExit !== true` (tooltip `platform.localExitReason`). Status line when the live session's mode differs
      from the stored one ("applies at the next connect").
    - `AppsCard.tsx`: render only when `routeMode === "apps"` (and `platform.apps`); warning banner when the list is empty.
    - `ExitNodePanel.tsx`: hidden in `mesh`; no `LOCAL_EXIT` option in `full`/`apps`; domain mode → label "Unmatched traffic
      goes to", "this device (direct)" first/default, step-6 persistence.
    - Routing page (`ExitRulesEditor.tsx`, `GroupHeaderRow.tsx`, `CaptureTable.tsx`, observe toggle): enabled only in
      `domains`; otherwise disabled with a dim hint "applies only in Domain routing" (mesh keeps `MESH_ONLY_HINT`); remove
      the master-switch checkbox.
    - `DnsCard.tsx` keeps gating on `fullTunnel` (still derived = not mesh).
    - Vitest: selector (four segments, disabled reasons, optimistic revert), AppsCard visibility + empty warning, picker
      options per mode, Routing controls gating. Regenerate `Web/static/index.html` with `scripts/ui-build.sh`.

12. **Docs.** Via the `knowledge-base` skill at commit: new `features/exit-routing/route-modes.md` (the table above, the
    inference, the mirror, degrade rules) and updates to the pages listed in Acceptance Criteria; `mesh-only-mode.md` notes
    the checkbox became a segment; `exit-node-domain-routing.md` replaces the "Master switch" section.

### Manual verification (deployment-time)

- Linux (GNOME/KDE, cgroup v2): each of the four modes → exit IP per app/domain, `ip rule`/iptables state, clean teardown;
  apps with empty list → mesh-only; domains with target direct vs a node (RU/EU steering).
- Android device: Full / Apps / Mesh; Domain segment disabled with the reason; empty apps → mesh-only.
- macOS/Windows: Full / Domains / Mesh; App split disabled.
- Upgrade: existing `routing.json` from each old shape infers the expected mode; downgrade to the previous build keeps
  mesh-only.

## Alternatives Considered

- **A — UI-only selector over the existing keys.** Rejected: switching away from App split erases `AllowedApps` (empty =
  "all apps"), switching to Domain routing overwrites the gateway pick, and the UI would infer the mode heuristically from
  three keys.
- **B2 — keep `FullTunnel` beside a three-value `RouteMode`.** Rejected: one choice stored in two keys allows contradictory
  states (`FullTunnel:false` + `apps`) and needs a precedence rule.
- **C — independent "App split" and "Domain routing" toggles.** Rejected: allows the apps + domains combination the user
  explicitly excluded, and leaves mesh-only as a separate checkbox.
- **Domain routing "always direct" for unmatched traffic.** Rejected: kills the RU/EU per-domain gateway steering that is the
  core of per-domain exit routing, and would silently change behaviour for migrated users.
- **Android Domain routing D1 — re-`Establish()` VpnService with `addRoute(ip/32)` per observed IP.** Deferred: needs an
  on-device spike (interface replacement may reset open connections; re-establish storms on startup).
- **Android D2 — userspace forwarding (tun2socks-style).** Deferred: requires a full userspace TCP/UDP stack in .NET.
- **Android pre-resolved static routes at connect.** Rejected: rules are regexes, they cannot be resolved in advance; CDN IPs
  rotate.
- **Android PAC / `setHttpProxy`.** Rejected: only proxy-aware apps, no UDP/QUIC, and the server proxy needs credentials.

## Risks & Open Questions

- **Engine.PumpAsync is HIGH risk** (`RequestConnect`, `ReconnectAsync`, `ConnectCore`): mitigated by the mode-matrix test
  and by leaving the mesh-only branch untouched.
- **`RoutingSettings.SetFullTunnel` is CRITICAL** (Android migration, startup): kept as a shim with an unchanged contract;
  migration tests must stay green.
- **Behaviour changes on upgrade:**
  - users with capture mode (`ObserveDns`) but no rules and a node default infer `full`, where capture no longer runs —
    they must pick Domain routing;
  - Linux users who combined app split with domain rules infer `apps` and lose rule application (by design);
  - in Full tunnel `ExitNodes.Default` no longer acts as the fallback candidate — the server-stored real-node preference
    keeps the pick for most users; verify on upgrade.
  Call these out in release notes.
- **Linux scope watcher vs. connect-time semantics** (step 7): the provider must not let a mid-session mode switch flip live
  app mode.
- **Downgrade**: an older build ignores `RouteMode`; only mesh survives via the mirror; a non-empty `AllowedApps` re-enables
  app split there regardless of mode, and `ExitRulesEnabled` keeps whatever value it had. Acceptable.
- **Deferred:** `RouteMode` in the stats session record; Domain routing on Android (D1 after a device spike).
- **Open questions:** none.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | RouteMode type + RoutingSettings storage | done | `Storage/RouteMode.cs`; `RouteMode`/`SetRouteMode`, one-time inference, `FullTunnel:false` mesh mirror, `SetFullTunnel` shim |
| 2 | Engine honours RouteMode | done | `ConnectParams.RouteMode`, per-session `RulesApply`, `SelectGateway("local")` guard, capability degrade, apps+empty → mesh, policy always compiled |
| 3 | Allowlist providers + Linux dead code | done | `DesktopApp.SessionAllowedApps()` for Linux + Android providers; app-mode local-exit branches and `AddAppTunnelRoute` removed |
| 4 | Web API routeMode | done | `routeMode` on `GET/PUT /api/routing` (+ `fullTunnel` alias), `/api/state.routeMode`, `platform.appsReason` |
| 5 | CLI route-mode | done | `route-mode [full|apps|domains|mesh]`; `exit-rules enable|disable` retired; `RouteModeStored` |
| 6 | Web UI selector | done | 4-segment selector, per-mode AppsCard / ExitNodePanel / Routing-page gating, master switch removed, static bundle regenerated |
| 7 | Knowledge base | done | new `features/exit-routing/route-modes.md`; 9 pages + index/log updated |

**Deviations from the plan (recorded during implementation):**
- `full` is written as an explicit `"RouteMode":"full"` when the stored state (app list, applied rule or `local` default) would otherwise infer another mode on the next read; it is omitted only when the file would infer `full` anyway (pre-feature shapes stay identical). Any save freezes an inferred mode into the file.
- `LocalExitRouter` takes an optional `missingDefault` (the Engine passes `local` in domain sessions) so a domain session without a default stays LOCAL-default.
- `DnsStatus.ObservationActive` is reported only for domain sessions; exit-node sessions skip the route-mode fallbacks (a stored `apps`+empty never turns an exit node into a refused mesh-only connect).
- Apps with an empty list reaches the Engine as `Mesh`, so `/api/state.routeMode` reports `mesh`; the UI shows the empty-list warning instead of a "differs" line.
- The Routing page's save no longer writes `exitNodes.default` / `exitRulesEnabled`; only the Connection picker in Domain routing writes the domain target. A domain pick while the live session runs another mode is stored only (toast: applies at the next connect).
- `platform.appsReason` exists only on Linux hosts without cgroup v2; elsewhere the UI shows a generic reason.
- Knowledge base: `features/system-dns/client-dns-modes.md` and `guides/mesh-access.md` also reworded (they described the checkbox as current).

**Changed areas:** `IdNet.Client.Core` (Storage, Tunnel, App, Web/Api, Cli, Web/ui + static bundle, demo backend); `IdNet.Client.Linux` (platform, routing ops, help text); `IdNet.Core/Net/NetConfig.cs`; `IdNet.Client.Droid/AppHost.cs`; `IdNet.Client.Mac`/`IdNet.Client.Windows` help text; `tests/IdNet.Tests`; `knowledge-base/`.
**Verification:** `dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0` 0 warnings / 0 errors; `dotnet test`: 1681/1750 green — 68 of the 70 pre-existing failures (63 CRLF goldens + env tests) plus one load-dependent timeout (`ClientDnsModesTests.Repin_Resolves_The_Provider_Over_Doh_And_Moves_The_Routes`, 3/3 green when run alone); UI: vitest 269/269, `npm run lint` and `npm run build` clean, `scripts/ui-build.sh` regenerated `Web/static/index.html`. GitNexus `detect-changes --scope all`: risk **critical** (57 files, 162 symbols — Engine.PumpAsync and RoutingSettings are hub symbols) — review before commit.
**Not verified here:** `dotnet build IdNet.slnx` (fails without the android workload — NETSDK1147); the Droid edit (`AppHost.cs`, one provider line) is verified by reading only; `dotnet format style` cannot load the projects on this machine (whitespace check clean).
**Manual checks remaining:**
- Android build + on-device: Full / Apps / Mesh; Domain segment disabled with its reason; empty apps → mesh-only.
- Linux GNOME/KDE (cgroup v2): each mode → exit IP per app/domain, `ip rule`/iptables state, clean teardown; Domain routing with target direct vs a node (RU/EU steering).
- macOS/Windows: Full / Domains / Mesh; App split disabled.
- Upgrade from each old `routing.json` shape infers the expected mode; downgrade to the previous build keeps mesh-only.
- Browser pass of the Connection + Routing pages dark/light at desktop and phone widths.
