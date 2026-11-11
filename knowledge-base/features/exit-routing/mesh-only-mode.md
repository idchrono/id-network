---
type: Domain
title: Mesh-only mode (the "Mesh only" route mode)
description: 'The Mesh only route mode: the session joins the mesh with zero host footprint and peers reachable by overlay IP only; exit rules, app assignments and DNS mode are ignored; applied at connect.'
tags: [client, tunnel, routing, dns, linux, macos, windows, android]
status: stable
generated: { by: agent/128-qwen3.8-flash-next, at: 2026-11-11T16:40:00+05:00 }
sources:
  - id: dns-doh-failover-cache
    resource: https://github.com/idchrono/id-network/issues/131
    title: 'Client resolver: DNS response cache + ordered multi-provider DoH failover via DnsForwarder'
  - id: route-mode-ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ConnectionCard.tsx
    title: '"Routing mode" native select (#route-mode) replacing the "Full tunnel" checkbox'
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectParams.MeshOnly, the connect refusal, routing/DNS skip branches, SessionInfo.MeshOnly
  - id: settings
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RouteMode mesh (stored as the RouteMode key), MeshOnly => RouteMode == Mesh, unknown value → mesh + warning
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: routeMode slot on GET/PUT /api/routing
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: RequestConnect wiring (the choice is read at connect), /api/state meshOnly
  - id: stats
    resource: src/IdNet.Client.Core/Storage/StatsStore.cs
    title: StatsSessionLive.MeshOnly (appended optional slot)
  - id: ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx
    title: Connection page composition — hero, connect bar and the Connection card in one column (DNS settings moved to their own page)
  - id: ui-exit-node-setting
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ExitNodeSetting.tsx
    title: the Connection card's "Exit node" line — replaced by the dim MESH_ONLY_HINT in mesh
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/dns/DnsCard.tsx
    title: DNS card on its own tab — under mesh-only it stays VISIBLE with an in-card warning instead of hiding (plan web-ui-dns-updates-pages)
  - id: ui-routing
    resource: src/IdNet.Client.Core/Web/ui/src/pages/RoutingPage.tsx
    title: Traffic rules / DNS observation / Capture sub-tabs disabled with MESH_ONLY_HINT in mesh
  - id: tests
    resource: tests/IdNet.Tests/MeshOnlyModeTests.cs
    title: Engine matrix (zero platform calls, zone-only forcing, refusal order); settings/API/stats slots in RoutingSettingsTests + DesktopWebApiTests + StatsTests
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
---

# Purpose

The **Mesh only** [route mode](route-modes.md) (`RouteMode: "mesh"`), one of the two options (next to Full tunnel) of the
Connection page's "Routing mode" select on every client (Linux, macOS, Windows, Android). The choice persists and takes effect at the
NEXT connect, never mid-session. A mesh-only session joins the mesh and makes peers reachable by their overlay IPs ONLY.
Everything else on the host stays exactly as when disconnected: no default route, no per-destination carve-ins, no
system-DNS redirection.

> **History.** Plan mesh-only-mode shipped this as the Connection page's "Full tunnel (all traffic through the exit node)"
> checkbox, where unchecked meant mesh-only. Plan route-mode-selector replaced that checkbox with the "Mesh only" route mode, an option of the "Routing mode" select since plan route-mode-combobox.
> The session behaviour below is unchanged.

Two other ways into a mesh-only session:

- **An unknown stored value.** A `RouteMode` this build does not know
  reads as mesh with a warning (`routing.json: unknown route mode '<x>' — reading it as mesh only; …`)
  until the user picks Full tunnel ([route modes](route-modes.md#storage)).
- **Android, target "this device", no tunnel app.** With Full tunnel stored on a host without per-destination routing,
  a `local` target and no app that uses the tunnel (`RoutingSettings.TunnelApps` empty — "this device" apps do not
  count, their apps go direct anyway), nothing would enter the tunnel. `DesktopApp.ConnectRouteMode` then passes
  `MeshOnly = true` with the effective mode `mesh` and logs
  `route mode: unmatched traffic goes direct and no app group uses the tunnel — this session runs mesh only …` ([route modes](route-modes.md#connect-the-effective-mode)).

# What a mesh-only session skips

- **Zero host footprint (routing).** The Engine's post-connect routing block takes a dedicated branch: it skips
  `SetupFullTunnel`/`SetupLocalExitBase` entirely and never even creates `DohProviderRoutes` or `LocalExitRouter` — no
  default route / global rule, no per-destination carve-ins, no advertised-subnet routes — logging
  `mesh only ON: no routes beyond <overlay subnet> — internet and system DNS untouched`. Peer reachability needs none
  of them: `ConfigureInterface`'s overlay-subnet route already carries it. Teardown paths stay as-is (best-effort
  converge over nothing).
- **MeshNode runs the split data plane.** The node is built with `FullTunnel: false` (the same option value an
  exit-node session uses — see [node-agent](../../core/node-agent.md#exit-node--full-tunnel)): it skips the SO_MARK
  loop-avoidance, and direct sends bypass the TUN. There is no :53 steering anywhere anymore ([node-agent](../../core/node-agent.md)) — DNS rides the tunnel as ordinary packets.
- **DNS is forced zone-only.** The stored `DnsMode`/`DohProviders` are ignored — the provider LIST is likewise ignored, only stored for the next full-tunnel connect (plan [#131](https://github.com/idchrono/id-network/issues/131)): the effective mode is forced to
  `system` ([client DNS modes](../system-dns/client-dns-modes.md) — no provider pre-resolution at connect, no pin, no
  re-pin loop, reported as `dnsMode: "system"`), the resolver runs zone-only and NO
  [redirection](../system-dns/dns-redirect.md) is ever installed.
  `*.idnet` still answers if you query the loopback resolver directly, but nothing points the system at it — mesh names
  do not resolve for host applications, by design: access is overlay-IP only.
- **Exit routing and the app rules are ignored.** The stored default, rules, the off-lists, the observation wish and the app
  assignments never apply (the engine's `RulesApply` gate is false for a mesh-only session, so no flow hook either, and
  `DesktopApp.SessionAppRoutes` is empty) — exactly like an
  exit-node session ignores them for its own flows ([exit-node domain routing](exit-node-domain-routing.md),
  [local exit node](local-exit-node.md)).

**Role-conflict refusal.** `MeshOnly && ExitNode` is refused at the very top of `Engine.ConnectCore` — before the
platform check, endpoint resolution and any TUN creation — with exactly `mesh only conflicts with the exit-node role`
(a refused connect leaves NOTHING installed on the host; via `POST /api/connect` it surfaces as the usual 409).

# Settings, API & lifetime

- **Storage** — `"RouteMode": "mesh"` in `~/.config/idnet/routing.json` ([store](routing-settings.md)). A file
  without the key reads as `full`; a present but unknown value reads as `mesh`. `RoutingSettings.MeshOnly`
  (`RouteMode == Mesh`) is the consumer-facing getter.
- **Applied at CONNECT time only** — the same rule as `DnsMode`: the watcher hot-reloads memory after a hand edit, but
  a live session keeps the mode it connected with; a mid-session flip applies at the next connect (Android parity — no
  auto-reconnect).
- **API** — `GET /api/routing` carries `routeMode` (`"mesh"`). The PUT takes `routeMode: "mesh"`: present sets,
  absent keeps, a non-string or unknown name is a 400.
- **Live reporting** — `DesktopApp.RequestConnect` takes `MeshOnly` from `ConnectRouteMode()` (mesh, or the Android
  empty-list fallback). `/api/state.meshOnly` carries the LIVE session's mode (false while idle), and `/api/state.routeMode`
  reads `mesh` for such a session; the connect log prints `· mesh only · dns zone-only` (the EFFECTIVE resolver
  shape, not the stored wish), and the hero's mode chip (`#chip-mode`) reads `mesh only` instead of `full tunnel`.
  `Engine.SessionInfo` gained a trailing optional `MeshOnly` carried into `StatsSessionLive.MeshOnly` — while
  `FullTunnel` keeps its historical "not an exit node" meaning (a mesh-only session records FullTunnel=true AND
  MeshOnly=true), so persisted stats rows never shift semantics.

# UI (shared SPA, every platform)

- Connection page: "Mesh only" is the second option (`value="mesh"`) of the "Routing mode" select (`<select id="route-mode">`), inside the card's closed "Advanced · applies at the next connect" `<details className="conn-advanced">` (folded together with the transport selector by plan #74; the whole block stays hidden while no profile exists). A pick is saved optimistically
  via `PUT /api/routing {routeMode: "mesh"}` and reverted on failure, with a toast saying it applies at the next connect ([route modes](route-modes.md#interface)).
- While the stored mode is mesh: the Full-tunnel target picker (the "Exit node" select in the hoisted connect bar since plan #74) is not rendered (the stored `ExitNodes.Default` untouched, no auto-clear) and the dim hint `MESH_ONLY_HINT` ("mesh only — internet, DNS and exit routing are untouched") takes its place in the bar (there is no separate Exit Node card; the Connection page is one centred column at every width, ≥1200px included). On the Routing page the Traffic rules (app rules and domain rules — the bar's Save disabled, its reason also a visible line under the bar, plan #74), DNS observation and Capture controls disable; the App rules add/remove controls and the section and gateway on/off switches are disabled (so are the Domain rules switches) — since plan #74 the reason reads ONCE in the page-level `#routing-inert` banner (the `#app-groups-inert` and other per-section copies are gone); the read-only "unmatched traffic →" line at the top of the sub-tab stays visible. Picking another mode restores exactly what was configured.
- The DNS settings no longer sit under this panel: since plan web-ui-dns-updates-pages they live on their own **DNS** tab (`pages/dns/DnsCard.tsx`) and do NOT hide there while mesh-only is set — the card stays visible and editable with an in-card warning "DNS steering is inactive while Mesh Only — these settings apply to full-tunnel connections." (the stored mode likewise untouched, applying at the next full-tunnel connect).
- While connected AND the live session's mode differs from the one the next connect would run, a line
  (`#route-mode-pending`, "this session runs … — … applies at the next connect") explains that the session keeps the
  mode it connected with. The reconnect banner lists the reason as "routing mode".

# Verification

Automated (`MeshOnlyModeTests` — recording platform + real `CoordinationServer`, no root): a mesh-only connect makes
ZERO platform routing/DNS calls beyond create-tun/configure-interface and reports the mode (engine property,
SessionInfo, connect log); zone-only is forced even with `direct-doh` stored (the provider is never contacted, no pin
exists, foreign names REFUSED, `*.idnet` answers from the directory); exit rules present → no carve-ins, no
observation, no redirection; the refusal precedes every platform call (exact message, zero calls, state Idle); the
default connect still installs full tunnel. Settings surface in `RoutingSettingsTests` (default, file shape, unknown value →
mesh + warning, hot reload), the API slot in `DesktopWebApiTests` (present-sets /
absent-keeps / wrong-typed-400, idle `meshOnly=false`), the stats slot in `StatsTests`. Still manual per platform
(plan): routing-table + DNS-config before/after diffs, peer ping by overlay IP, WAN capture showing no client :53/DoH.

# Dependencies & scope

- Every platform: since plan android-web-ui-parity Android runs the same Engine and shared SPA, so the Mesh only
  option is the same there. A CLI `up` flag, server/protocol changes, per-profile modes and live mid-session switching
  are out of scope (plan mesh-only-mode). The one-shot `route-mode mesh` CLI sets the stored mode ([route modes](route-modes.md#interface)).
- No new platform surface: zero footprint is simply *not calling* the existing `IClientPlatform` members — the mode
  reuses the exit-node session's zone-only DNS shape and the overlay-subnet route every session already installs.
