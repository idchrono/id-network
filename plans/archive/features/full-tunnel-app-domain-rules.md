---
type: feature
status: completed
created: 2026-10-27
updated: 2026-10-27
---

# Full tunnel with app and domain rules (App split and Domain routing removed)

## Status: Completed (2026-10-27 — b652ffd)

## Summary

Collapse the four route modes into two — **Full tunnel** (`full`) and **Mesh only** (`mesh`) — and make Full tunnel apply
BOTH the per-app list and the per-domain exit rules in one fixed order: a selected app sends all its traffic into the
tunnel (even to a domain whose rule says "this device"), then a matching domain rule decides (node → through that node,
`local` → direct), and everything unmatched goes to an explicit target picked on the Connection page (`auto` | node |
"this device (direct)"). The modes App split (`apps`) and Domain routing (`domains`) disappear; a platform that can do only
one half applies that half (Android: apps, macOS/Windows: domains). The app list moves from the Connection page to a new
**Apps** sub-tab of the Routing page, which shows only the selected apps; the full inventory appears only inside an
"add app" picker. This replaces three overlapping concepts (two modes plus the picker) with one rule order and one
target, keeps every former scenario reachable, and keeps the RU/EU domain steering on every desktop.

## Context

- Origin: a `find-a-way` discussion on 2026-10-27. First round explored a merged "Custom routing" mode; the user then
  changed course to "apply app and domain rules inside Full tunnel, delete the apps/domains modes, move app selection to
  Routing, list only selected apps". Option **A + U1** was chosen; every decision below is settled.
- Predecessor plans (archived): `plans/archive/features/route-mode-selector.md` (bda23b8 — made the four modes mutually
  exclusive and REJECTED combining apps + domains; this plan reverses that), `plans/archive/tasks/route-mode-combobox.md`
  (c4d5246 — the `#route-mode` native select), `plans/archive/features/linux-per-app-split-tunnel.md` (dec0cc4 — Linux
  app mode; it briefly combined apps with domain rules as an INTERSECTION via fwmark-scoped `/32`s, removed in bda23b8).
- Knowledge base: `knowledge-base/features/exit-routing/route-modes.md` (current mode matrix, storage, inference, engine
  gating, UI), `exit-node-domain-routing.md`, `local-exit-node.md`, `domain-capture-mode.md`, `routing-settings.md`,
  `mesh-only-mode.md`, `knowledge-base/clients/desktop-client.md#per-app-tunnel-linux`, `clients/android-client.md`.
- What exists today:
  - `src/IdNet.Client.Core/Storage/RouteMode.cs` — `RouteMode { Full, Apps, Domains, Mesh }`, `RouteModes` wire names,
    `Parse`/`TryParse`/`ToWire`, `Names = "full, apps, domains or mesh"`.
  - `src/IdNet.Client.Core/Storage/RoutingSettings.cs` — `_routeMode` (null = not stored / unknown → inference),
    `InferRouteMode` (FullTunnel:false → mesh; AllowedApps → apps; rules or `local` default → domains; else full),
    `RouteModeStored`, `SetRouteMode`, `RouteModeForFileLocked` (full written as no key while state infers full),
    `FullTunnel:false` mirror for mesh, `SetFullTunnel` shim (impact **CRITICAL**: Android `LegacySettingsMigration`,
    `RoutingApi`), `TryLoadAll` parses `RouteMode` with `RouteModes.Parse` (unknown → null).
  - `src/IdNet.Client.Core/App/DesktopApp.cs` — `ConnectRouteMode()` (~l.517: domains → full on `LocalExitUnsupported`,
    apps → full without inventory, apps + empty list → mesh), `SessionAllowedApps()` (~l.97: list only when the session
    mode is `Apps`), `/api/state.routeMode` / `platform.appsReason` / `platform.localExit(Reason)`.
  - `src/IdNet.Client.Core/Tunnel/Engine.cs` — `ConnectParams.RulesApply => RouteMode == Domains && !ExitNode && !MeshOnly`
    (l.55); `EffectiveDefault` (l.557: domain sessions read a missing default as `local`); `wantLocalBase` (l.1275);
    `LocalExitRouter` created only with `RulesApply` and `missingDefault: Gateway.Local` (l.1313-1318);
    `SelectGateway("local")` rejected without `RulesApply` (l.532); rule hooks / DNS observation gated by `RulesApply`.
  - `src/IdNet.Core/Mesh/MeshNode.cs` `PickExitPeer` (l.761): rule gateways → advertised LAN subnet → preferred →
    policy candidates → anchor → first available; a `local` (non-advertised) id simply falls through. **This already gives
    app traffic that enters the tunnel a live gateway** — no MeshNode change is needed.
  - Linux `ip rule` priorities (`src/IdNet.Core/Net/NetConfig.cs` `Rt`): 98 = direct `/32` (`AddDirectRoute`,
    `PrioMarked - 1`) **and** LAN bypass (`SetupFullTunnel` / `InstallGlobalTunnelDefault` `localSubnets`); 99 = idnet's own
    marked sockets → main; 100 = catch-all into table 200 (TUN base) or per-domain into-tunnel `/32` (LOCAL base);
    101 = `PrioAppTunnel` (`fwmark 0x4945 lookup 200`, app-mode catch-all) sharing the slot with `PrioTunnelSubnet`.
  - `src/IdNet.Client.Linux/LinuxPlatform.cs` — app mode (`BeginAppSession`, `SetupAppMode`, `LinuxAppScopeWatcher`)
    only on the `SetupFullTunnel` path; l.76 comment: "App split and Domain routing are exclusive … No app-mode branches".
  - `src/IdNet.Client.Core/App/ClientHost.cs` (Linux `AllowedAppsProvider`) and `src/IdNet.Client.Droid/AppHost.cs:78`
    (`AllowedPackagesProvider`) both read `DesktopApp.SessionAllowedApps()`.
  - CLI: `Cli/RouteModeCommand.cs` (`route-mode [full|apps|domains|mesh]`), `Cli/ExitRulesCommand.cs` (enable/disable
    retired, list banner names the mode). API: `Api/RoutingApi.cs` (`routeMode`, `fullTunnel` alias).
  - Web UI (`src/IdNet.Client.Core/Web/ui/src`): `pages/connection/ConnectionCard.tsx` (`#route-mode`, `MODE_WORDS`,
    `#route-mode-unavailable`, `#route-mode-pending`), `pages/connection/ExitNodePanel.tsx` (per-mode picker; "this
    device" only in domains), `pages/connection/AppsCard.tsx` (full inventory with checkboxes, only in `apps`),
    `pages/connection/meshOnly.ts`, `pages/RoutingPage.tsx` (sub-tabs Rules | DNS observation | Capture),
    `pages/routing/ExitRulesEditor.tsx` / `GroupHeaderRow.tsx` / `CaptureTable.tsx` (enabled only in `domains`),
    `utils.ts` (`ROUTE_MODES`, `routeModeUnavailable`, `nextConnectRouteMode`, `routeModePending`, `domainTarget`,
    `LOCAL_EXIT`, `localExitSupported`), `types.ts`, `store` (`RoutingSub`), `components/Modal`.
- Impact analysis (GitNexus, repo `id-network`): `DesktopApp.ConnectRouteMode` reported **CRITICAL** (682 direct, mostly
  tests — looks inflated by same-name symbols, re-check with `target_uid`); `RouteModes` LOW; `NetConfig.SetupAppMode`
  1 direct caller; `SessionAllowedApps` **UNKNOWN** (symbol not resolved — confirm by text search: `ClientHost.cs`,
  `AppHost.cs`, `DesktopApp.cs`, tests). Known hubs from the predecessor plan: `Engine.PumpAsync` **HIGH**,
  `RoutingSettings.SetFullTunnel` **CRITICAL**. Run `impact` again on every symbol before editing it (AGENTS.md).
- No protocol or server change.

## Scope

Included:

- `RouteMode` reduced to `Full | Mesh`; `apps`/`domains` removed from the enum, wire names, CLI, API and UI.
- Full tunnel applies the app list and the domain rules (plus DNS observation / capture) in every non-exit-node session,
  per platform capability.
- Explicit unmatched-traffic target in the Connection picker, persisted in `ExitNodes.Default`; missing = `auto`.
- Linux: app mode in both the LOCAL and the TUN base; `ip rule` priorities re-slotted so selected apps beat direct domain
  rules while LAN bypass still wins; crash recovery of the old slots.
- Android: "this device" target restricts the VPN to the selected apps; empty list + "this device" → mesh only.
- Storage: unknown `RouteMode` values (including the former `apps`/`domains`) read as `mesh`; keyless files infer from
  `FullTunnel` only.
- Web UI: two-option Routing mode select; new Routing → **Apps** sub-tab (selected apps only + "add app" modal with
  search); Routing page controls enabled in Full tunnel, disabled in Mesh only; texts and hints.
- Tests (C# + Vitest) and knowledge-base updates (via the `knowledge-base` skill at commit).

Excluded:

- Downgrade compatibility with older builds (explicitly not needed).
- A per-app exit node (impossible: packets inside the tunnel carry no app identity — all SNAT'd to the overlay IP).
- Domain rules on Android (VpnService bakes routes at `Establish()`; still deferred, see predecessor plan D1/D2).
- App split on macOS / Windows (no app inventory).
- Removing the `ExitRulesEnabled` key from `routing.json` (round-tripped verbatim, read by nothing).
- `RouteMode` in the stats session record (`SessionInfo.MeshOnly` stays).
- Any protocol or server change; exit-node sessions keep ignoring apps and domains.

## Acceptance Criteria

- [x] `RouteMode` has exactly `Full` and `Mesh`; `RouteModes.Names` = "full or mesh"; `Parse` accepts only `full`/`mesh`
      (trimmed, case-insensitive).
- [x] Reading `routing.json`: a missing `RouteMode` key → `mesh` if `FullTunnel:false`, otherwise `full`; a present but
      unknown value (including `apps`, `domains`, garbage) → `mesh` with one warning log line
      (`routing.json: route mode '<x>' is no longer supported — reading it as mesh only; pick Full tunnel to route internet traffic`);
      the next save rewrites it canonically (mesh: `"RouteMode": "mesh"` + `FullTunnel:false`). The watcher hot reload
      follows the same rule.
- [x] `full` is still written as no key; `mesh` keeps the `FullTunnel:false` mirror; `SetFullTunnel` keeps its contract
      (false → mesh, true → full only from mesh); Android `LegacySettingsMigration` tests stay green. Switching modes never
      clears `AllowedApps`, rules, groups or `ExitNodes.Default`.
- [x] `ExitNodes.Default` semantics: missing = `auto`; `"local"` = this device (direct); a node id = that node.
- [x] Full tunnel (non-exit-node) session: `RulesApply` is true; rule hooks, DNS observation/capture, `LocalExitRouter` and
      hot reload of exit rules are active (where the platform supports per-destination routing); `SelectGateway("local")`
      is accepted.
- [ ] Order of decisions for internet-bound traffic on Linux: selected app → tunnel (gateway: matching node rule → picked
      node → auto); otherwise matching domain rule (node → tunnel via that node, `local` → direct); otherwise the target
      (`auto`/node → tunnel, `local` → direct). LAN bypass (`LocalSubnets`) and mesh traffic are unaffected for every app.
- [ ] Linux with target `auto`/node (TUN base): a selected app reaching a domain whose rule is `local` goes through the
      tunnel; a non-selected app reaching it goes direct.
- [ ] Linux with target "this device" (LOCAL base): selected apps and node-rule destinations go through the tunnel,
      everything else direct; editing the list while connected applies within ≤ 5 s (scope watcher); empty ↔ non-empty
      applies at the next connect.
- [x] Linux: changing the target live (this device ↔ node) flips the base via `Install/RemoveGlobalTunnelDefault` without
      touching the app rule; `cleanup-routing` and teardown remove both the new and the old priority slots.
- [ ] macOS / Windows: Full tunnel behaves like today's Domain routing (target "this device" → LOCAL base; node/auto →
      TUN base with direct carve-outs); the Apps sub-tab shows the "not available" reason.
- [ ] Android: target "this device" + non-empty list → VPN for the selected apps only (`AddAllowedApplication`); target
      "this device" + empty list → connect runs mesh only and logs why; target `auto`/node → all apps in the VPN; domain
      rule controls are disabled with `platform.localExitReason`. A live target change that flips this state shows
      "applies at the next connect".
- [x] CLI: `route-mode` prints `route mode: full|mesh`; `route-mode full|mesh` sets it; `route-mode apps|domains` exits 2
      with `error: route mode '<x>' was removed — app and domain rules now apply in full tunnel; use 'route-mode full' or 'route-mode mesh'`
      and writes nothing; `exit-rules enable|disable` points to `route-mode full`; `exit-rules list` shows the
      "not applied" banner only in mesh.
- [x] API: `GET /api/routing.routeMode` ∈ {full, mesh}; `PUT routeMode` `apps`/`domains` → 400
      (`route mode '<x>' was removed — use full or mesh`), other unknown → 400 (`unknown route mode '<x>' — use full or mesh`),
      validated before any write; `fullTunnel` alias still works; `/api/state.routeMode` is the live effective mode
      (`full`/`mesh`, omitted while idle).
- [x] Connection page: `#route-mode` has two options (Full tunnel, Mesh only); `#route-mode-desc` updated;
      `#route-mode-unavailable` removed; `#route-mode-pending` still works (Android empty-list fallback included);
      `AppsCard` no longer renders there; the exit picker in Full tunnel offers `auto`, the nodes and — where
      `platform.localExit === true || platform.apps === true` — "this device (direct)"; a pick persists
      `ExitNodes.Default` and live-selects; hidden in Mesh only.
- [x] Routing page: sub-tabs `Rules | Apps | DNS observation | Capture` (`#/routing/apps`). Apps shows only selected apps
      (label + id + remove button; id only when the inventory no longer has it), a "+ add app" button opening a `Modal`
      with a search box over `/api/apps` minus the selected ones; add/remove save immediately (`PUT allowedApps`),
      optimistic with revert + toast on failure; hint "apps beat domain rules"; without `platform.apps === true` the panel
      shows the reason (`appsReason` or a generic text) and fetches nothing. Rules / DNS observation / Capture / Apps
      are enabled in Full tunnel and disabled with `MESH_ONLY_HINT` in Mesh only. The read-only mirror reads
      "unmatched traffic → auto | <node> | this device (direct)".
- [ ] All existing C# and Vitest suites green after the rewrite; new tests listed in Approach step 11 pass.

## Approach

Diagrams first, then the ordered steps.

**Routing decision — before / after**

```mermaid
flowchart LR
  subgraph before[Before]
    M{route mode} -->|full| T[everything → tunnel]
    M -->|apps| A{selected app?}
    M -->|domains| R{domain rule?}
    M -->|mesh| X[mesh only]
  end
```

```mermaid
flowchart LR
  subgraph after[After]
    M{route mode} -->|full| A{selected app?}:::changed
    A -->|yes| T1[tunnel: node rule › picked node › auto]
    A -->|no| R{domain rule?}:::changed
    R -->|node| T2[tunnel via that node]
    R -->|local| D[direct]
    R -->|none| U[target: auto / node / this device]:::changed
    M -->|mesh| X[mesh only]
  end
  classDef changed stroke-width:3px
```

**Linux `ip rule` slots — before / after**

| prio | before | after |
|---|---|---|
| 96 | — | **LAN bypass** `to <LocalSubnet> lookup main` (`Rt.PrioLanBypass`, NEW) |
| 97 | — | **app rule** `fwmark 0x4945 lookup 200` (`Rt.PrioAppTunnel`, moved from 101) |
| 98 | direct `/32` **and** LAN bypass | direct `/32` only (`Rt.PrioDirect`) |
| 99 | idnet's own sockets → main | unchanged |
| 100 | catch-all (TUN base) / per-domain into-tunnel `/32` (LOCAL base) | unchanged |
| 101 | app catch-all + advertised subnets | advertised subnets only (`PrioTunnelSubnet`) |

The app rule is independent of the base: installed at session setup when the list is non-empty, removed at teardown;
`Install/RemoveGlobalTunnelDefault` only toggle the prio-100 catch-all (+ LAN bypass) as on a non-app session.

**UI — before / after**

```mermaid
flowchart LR
  subgraph before[Before]
    C[Connection page] --> AC[AppsCard: whole inventory with checkboxes, App split only]
    RP[Routing page] --> RT[Rules · DNS observation · Capture]
  end
  subgraph after[After]
    C2[Connection page] --> P[Routing mode: Full / Mesh + target picker]
    RP2[Routing page] --> RT2[Rules · NEW Apps · DNS observation · Capture]:::changed
    RT2 --> L[selected apps only + add app]:::changed
    L --> MD[Modal: search over the full inventory]:::changed
  end
  classDef changed stroke-width:3px
```

**Steps** (run GitNexus `impact` upstream on each symbol before editing it; report HIGH/CRITICAL):

1. **Route mode type** — `Storage/RouteMode.cs`: drop `Apps`/`Domains` from `RouteMode` and `RouteModes`
   (`Names = "full or mesh"`, `ToWire`, `Parse`, `TryParse`); keep `RouteModes.Apps`/`Domains` only as private
   "removed names" for the CLI/API error text (e.g. `RouteModes.IsRemoved(string)`). Update XML docs.

2. **Storage** — `Storage/RoutingSettings.cs`:
   - `TryLoadAll` keeps the raw string: absent → `null` (inference); present + `Parse` ok → value; present + unknown →
     `RouteMode.Mesh` and a one-time `AppLog.Warn` (text in Acceptance Criteria). Same path for the watcher hot reload
     (~l.628).
   - `InferRouteMode(bool? fullTunnel)` → `fullTunnel == false ? Mesh : Full` (drop the apps/rules/default inputs);
     `RouteModeStored`, `RouteModeForFileLocked` simplify accordingly (full = no key; mesh = key + mirror).
   - `SetRouteMode(string)` error: `unknown route mode '<x>' — use full or mesh`; removed names get the "was removed"
     text. `SetFullTunnel` shim unchanged.
   - `ExitRulesEnabled` stays round-tripped verbatim and is read by nothing.

3. **Connect-time effective mode** — `App/DesktopApp.cs`:
   - `ConnectRouteMode()`: `mesh` → mesh; exit-node session → unchanged; Full on a platform with `LocalExitUnsupported`
     (Android) whose effective target is `local` and whose `AllowedApps` is empty → `(Mesh, true)` with
     `route mode: unmatched traffic goes direct and no apps are selected — this session runs mesh only (only the mesh is reachable, internet goes direct)`;
     otherwise `(Full, false)`. Remove the apps/domains degrade branches.
   - Compute and keep for the session an `AppsOnlyVpn` flag (Android: `LocalExitUnsupported != null` AND effective target
     `local` AND list non-empty), exposed to `AppHost`.
   - `SessionAllowedApps(RouteMode? live, …)`: the stored list while the live (or, idle, the next-connect) mode is
     `Full`, empty otherwise. Android's provider additionally requires `AppsOnlyVpn` (otherwise `null` = every app).
   - `/api/state.platform.appsReason` stays (now explains the Apps sub-tab).

4. **Engine** — `Tunnel/Engine.cs`:
   - `ConnectParams.RulesApply => RouteMode == RouteMode.Full && !ExitNode && !MeshOnly`.
   - `EffectiveDefault`: one rule for every routed session — `preferred ?? ExitRouting?.Default` (missing = auto).
   - `wantLocalBase = RulesApply && EffectiveDefault(...) == Gateway.Local`; when `LocalExitUnsupported` is set, do not
     warn "falling back to full tunnel" if the session is `AppsOnlyVpn` — log `local exit: unmatched traffic of non-selected apps goes direct (per-app VPN)` instead.
   - `LocalExitRouter` `missingDefault`: pass `null` (auto) instead of `Gateway.Local`; verify its mode decision agrees
     with `wantLocalBase` for the missing/local/node cases.
   - `SelectGateway("local")`: allowed when `RulesApply`; on a `LocalExitUnsupported` platform a live flip between
     `local` and a node returns a "applies at the next connect" result instead of switching.
   - Update comments that mention Domain routing / App split (rule hooks, observation, `OnExitRoutingChanged`).

5. **Linux routing** — `Core/Net/NetConfig.cs`, `Client.Linux/LinuxRoutingOps.cs`, `Client.Linux/LinuxPlatform.cs`:
   - New `Rt.PrioLanBypass = 96`; `Rt.PrioAppTunnel = 97`; `Rt.PrioDirect = 98` (replace `PrioMarked - 1` uses).
     LAN bypass add/del in `SetupFullTunnel`, `TeardownFullTunnel`, `Install/RemoveGlobalTunnelDefault` move to 96.
   - App mode starts in BOTH `SetupFullTunnel` and `SetupLocalExitBase` (`BeginAppSession` + `SetupAppMode` +
     `StartAppScopeWatcher`); `Install/RemoveGlobalTunnelDefault` never touch the app rule; `InstallAppTunnelDefault` /
     `RemoveAppTunnelDefault` become "install/remove the app rule at 97" (no catch-all replacement any more).
   - `cleanup-routing` / teardown: delete rules at 96, 97, 98 AND the old forms (LAN bypass at 98, app rule at 101,
     fwmark-scoped `/32` from dec0cc4) for crash recovery of older builds.
   - Replace the l.76 "exclusive" comment; update class docs.

6. **Android** — `Client.Droid/AppHost.cs:78`: `AllowedPackagesProvider = () => app.AppsOnlyVpn && app.SessionAllowedApps() is { Count: > 0 } p ? p : null`.
   `LocalExitUnsupported` stays (domain controls disabled with its reason).

7. **CLI** — `Cli/RouteModeCommand.cs`: usage `route-mode [full|mesh]`; `apps`/`domains` → exit 2 with the "was removed"
   message (Acceptance Criteria), other unknown → usage + exit 2; nothing written. `Cli/ExitRulesCommand.cs`:
   enable/disable message → `use 'route-mode full'`; list banner only in mesh.

8. **Web API** — `Api/RoutingApi.cs`: `routeMode` slot accepts `full|mesh`; removed names → 400 "was removed"; unknown →
   400; validated with the other 400-capable slots before any write; `fullTunnel` alias unchanged. `exitNodes.default`
   PUT: `null` = auto, `"local"` = this device, node id = node (check the existing parser treats null as "unset").
   `/api/state.routeMode` → `full|mesh`.

9. **Web UI — Connection page**:
   - `utils.ts`: `ROUTE_MODES` = full, mesh; delete `routeModeUnavailable`; `nextConnectRouteMode` returns `mesh` for
     Android (`platform.localExit !== true`) + target `local` + empty list; `routeModePending` unchanged in shape;
     rename `domainTarget`/`domainTargetLabel` to `unmatchedTarget`/`unmatchedTargetLabel` (missing → "auto").
   - `ConnectionCard.tsx`: two options; `MODE_WORDS.full` = "full tunnel — selected apps and domain rules first, the rest
     to the target below"; remove `#route-mode-unavailable` and its `aria-describedby` entry.
   - `ExitNodePanel.tsx`: in Full tunnel always the target picker: `auto (first available)`, nodes, and "this device
     (direct)" when `platform.localExit === true || platform.apps === true` (Android hint: "only the selected apps use
     the tunnel"); a pick does `PUT /api/routing { exitNodes: { default } }` then, when connected, `POST /api/gateway/select`
     (or the "applies at the next connect" toast when the engine says so); real-node picks keep notifying the server as
     today. Hidden in Mesh only.
   - `ConnectionPage.tsx`: remove `AppsCard`. `meshOnly.ts`: drop `apps`/`domains` references.

10. **Web UI — Routing page**:
    - `store` `RoutingSub` gains `"apps"`; hash `#/routing/apps`; `RoutingPage.tsx` `SUB_TABS` = Rules, Apps, DNS
      observation, Capture; Rules hint rewritten ("Rules apply in Full tunnel … selected apps (Apps tab) beat them …
      unmatched traffic goes to the target picked on the Connection page").
    - Move `pages/connection/AppsCard.tsx` → `pages/routing/AppsPanel.tsx` (`git mv`) and rewrite: gate on
      `platform.apps === true` (else the reason line, no fetch); fetch `/api/apps` once when the panel is first shown,
      used for labels and the modal (failure → ids only); list of selected apps `#apps-list` with remove buttons
      (`#app-remove-<id>`); apply badges as today (Linux live edits / next connect on-off; Android next connect);
      Android-only `#apps-empty-warning` when the target is "this device" and the list is empty; disabled in mesh.
    - New `pages/routing/AddAppModal.tsx` on `components/Modal`: search input `#add-app-search` (label/id substring,
      case-insensitive), inventory minus selected, click adds + saves and closes (or stays open for multi-add — keep it
      simple: add and keep open, close button).
    - `ExitRulesEditor.tsx`, `GroupHeaderRow.tsx`, `CaptureTable.tsx`, `DnsObservationPanel.tsx`: enable in `full`,
      disable with `MESH_ONLY_HINT` in `mesh`; mirror text "unmatched traffic → …".
    - `types.ts`: `RouteMode = "full" | "mesh"`. Rebuild `Web/static` if the repo commits built assets (check
      `index.html` references).

11. **Tests**:
    - `RoutingSettingsTests`: absent key (FullTunnel false/true/absent), `apps`/`domains`/garbage → mesh + warning +
      canonical rewrite, hot reload of a garbled key, full = no key, mirror, shim, switching never clears state.
    - `RouteModeEngineTests` rewritten as the new matrix: Full + target auto/node (TUN base, router, rule hooks,
      observation, `local` accepted), Full + target local (LOCAL base), `LocalExitUnsupported` platform + local + list
      (AppsOnlyVpn, no fallback warning) and + empty list (mesh), exit-node session ignores apps/domains, live
      `/api/state.routeMode`, session allowlist vs a mid-session stored change.
    - `LinuxPlatformAppModeTests` / `LinuxLocalExitCommandTests` / `LinuxAppSplitCommandTests`: app mode in both bases,
      exact command lists with the new priorities, base flips leave the app rule alone, cleanup removes new and old slots.
    - `RouteModeCliTests`, `DesktopWebApiTests`: removed names rejected with the exact messages, nothing written.
    - `ClientDnsModesTests`, `DnsCaptureIntegrationTests`: observation now active in Full.
    - Vitest: `route-mode.test.tsx` (two options, desc, pending incl. Android fallback), `apps-card.test.tsx` →
      `apps-panel.test.tsx` (selected-only list, modal search/add/remove, optimistic revert, no fetch without capability,
      reason text, mesh disabled), `exit-rules.test.tsx` (enabled in full), `hash-a11y.test.tsx` (`#/routing/apps`),
      `apply-semantics.test.tsx`.

12. **Knowledge base** (via the `knowledge-base` skill at commit): rewrite `features/exit-routing/route-modes.md` (two
    modes, rule order, target semantics, storage/unknown → mesh, Linux slots, platform matrix); update
    `exit-node-domain-routing.md`, `local-exit-node.md`, `domain-capture-mode.md`, `routing-settings.md`,
    `mesh-only-mode.md`, `system-dns/client-dns-modes.md`, `clients/desktop-client.md` (per-app tunnel, Web UI, CLI),
    `clients/android-client.md`, `guides/mesh-access.md`, `index.md`, `log.md`.

**Manual verification** (deployment-time): Linux exit IP per selected / non-selected app with target "this device" and
with a node target, a `local` rule hit by a selected app, LAN reachable for selected apps, `ip rule` state per slot,
live target flip, `kill -9` + `cleanup-routing`; Android this device + list / + empty list / node; Windows + macOS
Full with this device and with a node; upgrade from `routing.json` files with `apps`, `domains`, garbage and no key.

## Alternatives Considered

- **Separate "Custom routing" mode** (first `find-a-way` round, wire `custom`, three modes Full / Custom / Mesh). Replaced
  by the user's decision to apply the rules inside Full tunnel and keep two modes.
- **B — implicit target: a non-empty app list means "everything else direct"**, no "this device" in the picker.
  Rejected: brings back the implicit list-driven switch that route-mode-selector removed, and loses Domain routing's
  direct-by-default (RU/EU steering) on macOS/Windows, which have no app list.
- **Apps beside the picker get their own exit node** (`ExitNodes.Apps`, a second picker). Rejected: packets in the tunnel
  carry no app identity, so it could only work while the target is direct — a picker that is sometimes inert.
- **Apps as a kind of rule inside the domain rule editor.** Rejected: an app rule's target could only ever be "tunnel"
  (same reason), and it needs a large data/UI migration for no behavioural gain.
- **Intersection semantics** (domain rules only for the selected apps — dec0cc4's Linux combination). Rejected: the user
  chose the union.
- **U2 — apps as a collapsed card on top of the Routing page.** Rejected: detaches apps from the rules they outrank.
- **U3 — apps section inside the Rules tab.** Rejected: mixes immediate-save (apps) with Save-button drafts (rules) in one
  panel.
- **Renaming Full tunnel to "Tunnel"** (it is not "full" when the target is this device). Rejected by the user: keep
  "Full tunnel".
- **Migrating `apps`/`domains` into `full` with a rewritten `ExitNodes.Default`.** Rejected by the user: any unknown stored
  value, including the removed names, reads as Mesh only and the user re-picks Full tunnel.
- **Accepting `apps`/`domains` as silent aliases of `full` in CLI/API.** Rejected: the command would no longer do what
  its name says; an explicit error with a hint is clearer.

## Risks & Open Questions

- **`Engine.PumpAsync` HIGH / `ConnectRouteMode` CRITICAL (index)** — mitigated by the rewritten mode matrix; re-run
  `impact` with `target_uid` for an exact caller list. `SessionAllowedApps` is UNKNOWN in the index — confirm its callers
  by text search before changing the signature.
- **`RoutingSettings.SetFullTunnel` CRITICAL** — contract unchanged; Android migration tests must stay green.
- **Linux priority re-slot** — touches every full-tunnel/local-exit setup and teardown; a mistake breaks LAN or loops
  traffic. Cover with exact command-list tests and the manual `ip rule` check; crash recovery must delete both old and
  new slots.
- **`LocalExitRouter` `missingDefault`** — changing it from `local` to auto must keep its internal mode decision equal to
  `wantLocalBase`; verify with the engine matrix.
- **Upgrade behaviour (release notes)**:
  - former `apps` / `domains` users come up in Mesh only and must pick Full tunnel;
  - former `domains` users without a stored default get target `auto` after switching to Full and must pick "this device"
    to keep direct-by-default;
  - former `full` users: stored rules and app list start applying; DNS observation runs in every Full session;
  - keyless files no longer turn app split on from a non-empty `AllowedApps` (Android legacy allowlists keep all apps in
    the VPN until "this device" is picked).
- **Observation always on in Full** — DNS observation/capture cost now applies to every Full session that has rules or
  capture enabled (`WantsObservation`); acceptable, verify no regression in the DoH path.
- **Android live target flip** — needs a reconnect (VpnService); the UI must say so rather than silently doing nothing.
- No open product questions; all decisions settled in the `find-a-way` discussion of 2026-10-27.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** b652ffd

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Backend: two route modes, rules inside Full tunnel | done | `RouteMode` = Full/Mesh; storage reads an unknown or removed value as mesh with one warning, and a missing key from `FullTunnel`; `ConnectRouteMode`, `SessionAllowedApps`, `AppsOnlyVpn` (Android); Engine `RulesApply` in Full, missing default = auto, `SelectGateway("local")` in Full, `Engine.AppliesAtNextConnect` for Android target flips (`POST /api/gateway/select` → 200 + `appliesAtNextConnect`); CLI/API reject `apps`/`domains`; Droid `AppHost` provider gated on `AppsOnlyVpn` |
| 2 | Linux: app mode in both bases, `ip rule` re-slot | done | `Rt.PrioLanBypass` 96 / `PrioAppTunnel` 97 / `PrioDirect` 98 (`LegacyPrioLanBypass` 98, `LegacyPrioAppTunnel` 101 kept for cleanup); app mode in `SetupFullTunnel` and `SetupLocalExitBase`; base flips never touch the app rule; an app session keeps LAN bypass on the LOCAL base too (selected apps' LAN traffic would otherwise enter the tunnel); `cleanup-routing` empties 96/98 with repeated deletes (new `NetCommand.UntilFails`) and removes the app rule at 97 and 101; `LinuxProbe` doctor check moved to the two-mode model |
| 3 | Web UI: Connection page, Routing controls in Full | done | Two-option `#route-mode`; Full-tunnel target picker (auto / nodes / "this device" when `localExit` or `apps`), also shown while disconnected, persisting `exitNodes.default` and live-selecting (toast on `appliesAtNextConnect`); `#route-mode-unavailable` removed; Routing rule/capture/observation controls enabled in full (disabled in mesh, and on hosts with `localExit === false` with the host's reason); `unmatchedTarget` helpers; bundle rebuilt |
| 4 | Web UI: Routing → Apps sub-tab | done | `AppsCard` moved with `git mv` to `pages/routing/AppsPanel.tsx`: only selected apps, remove buttons, "+ add app" opens `AddAppModal` (search over the inventory without the selected apps, add keeps the modal open); inventory fetched once when the tab is first shown; Android empty-list warning; `#/routing/apps`; `apps-panel.test.tsx` (19 tests); bundle rebuilt |
| 5 | Update the knowledge base | done | `route-modes.md` rewritten; exit-routing, DNS-modes, diagnostics-doctor, desktop/android client, mesh-access, `index.md` and `log.md` updated |

**Changed areas:**
- `IdNet.Client.Core`: Storage, App, Tunnel (Engine, `LocalExitRouter`), CLI, Web API, Diagnostics comments, Web UI and the committed `Web/static` bundle.
- `IdNet.Core`: Net (`NetConfig` slots, `LinuxProbe`).
- `IdNet.Client.Linux`: `LinuxPlatform`, `LinuxRoutingOps`.
- `IdNet.Client.Droid`: `AppHost`.
- `tests/IdNet.Tests`: route-mode, routing settings, CLI, web API, DNS, Linux command-list and doctor tests.
- `knowledge-base/`.

**Verification:**
- `dotnet test tests/IdNet.Tests -p:TargetFrameworks=net10.0`: 1789/1861 pass. All 72 failures were already failing on the baseline before this work (67 `ApiContractGoldenTests`, two timing-sensitive `DesiredConnectionSupervisorTests`, `WinNetConfigTests`, `EmbeddedExitNodeTests`, `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape`), so nothing new fails. That is why the last acceptance criterion stays unticked.
- UI: `npm test` 281/281, `npm run lint` clean, `npm run build` ok.
- `dotnet format` (whitespace + per-project style) is clean on the changed files.
- Not compiled: `dotnet build IdNet.slnx` and the Droid project fail on this machine because the android workload is missing (also true before this work). The Droid `AppHost` change was checked by reading it.

**Manual checks remaining** (also why the Linux traffic, macOS/Windows and Android acceptance criteria stay unticked; Linux rule order and slots are covered by exact command-list tests only):
- **Linux:**
  - exit IP for a selected and a non-selected app, with target "this device" and with a node target;
  - a selected app hitting a `local` domain rule goes through the tunnel;
  - LAN stays reachable for selected apps;
  - `ip rule` slots 96–101;
  - a live target flip;
  - `kill -9` + `cleanup-routing`.
- **Android:** needs the android workload and a device. Check "this device" + list, "this device" + empty list (mesh only), a node target, and that domain controls are disabled with a reason.
- **Windows and macOS:** Full tunnel with "this device" and with a node target; the Apps tab shows the reason.
- **Upgrade:** `routing.json` with `apps`, `domains`, garbage and with no `RouteMode` key.
- **Browser pass** with `npm run dev:demo`: the Connection select, the target picker, and Routing → Apps, including phone width.

**Deviations worth reviewing:**
- In app sessions the LAN bypass stays on the LOCAL base.
- The `tun-routing` doctor check no longer flags a missing catch-all on the TUN base, because it cannot tell the target.
- The target picker is shown while disconnected.
- On hosts with `localExit === false`, the Routing rule controls are disabled even in Full tunnel.

