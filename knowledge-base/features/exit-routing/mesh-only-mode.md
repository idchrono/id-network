---
type: Domain
title: Mesh-only mode ("Full tunnel" checkbox)
description: Machine-wide opt-out of full tunnel — the session joins the mesh with zero host footprint, peers reachable by overlay IP only; stored exit rules, DNS mode and observation wishes are ignored, and the choice applies at connect time only.
tags: [client, tunnel, routing, dns, linux, macos, windows]
status: stable
generated: { by: agent/opencode, at: 2026-10-18T18:09:07Z }
sources:
  - id: plan
    resource: plans/features/mesh-only-mode.md
    title: Feature plan (semantics, decisions, acceptance criteria)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: ConnectParams.MeshOnly, the connect refusal, routing/DNS skip branches, SessionInfo.MeshOnly
  - id: settings
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: FullTunnel key (persisted only when explicitly false), MeshOnly, SetFullTunnel
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/RoutingEndpoints.cs
    title: fullTunnel slot on GET/PUT /api/routing
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: RequestConnect wiring (the choice is read at connect), /api/state meshOnly
  - id: stats
    resource: src/IdNet.Client.Core/Storage/StatsStore.cs
    title: StatsSessionLive.MeshOnly (appended optional slot)
  - id: ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx
    title: The checkbox, the hidden Exit Node panel + dim hint, the mode-pending note (DNS settings moved to their own page)
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/dns/DnsCard.tsx
    title: DNS card on its own tab — under mesh-only it stays VISIBLE with an in-card warning instead of hiding (plan web-ui-dns-updates-pages)
  - id: ui-routing
    resource: src/IdNet.Client.Core/Web/ui/src/pages/RoutingPage.tsx
    title: Exit-rules/groups/observation controls disabled while mesh-only
  - id: tests
    resource: tests/IdNet.Tests/MeshOnlyModeTests.cs
    title: Engine matrix (zero platform calls, zone-only forcing, refusal order); settings/API/stats slots in RoutingSettingsTests + DesktopWebApiTests + StatsTests
---

# Purpose

A machine-wide opt-out of full tunnel for the desktop clients (Linux, macOS, Windows), expressed as the Connection
page's **"Full tunnel (all traffic through the exit node)"** checkbox — label and semantics verbatim from the Android
client's ([android-client](../../clients/android-client.md)): the choice persists and takes effect at the NEXT connect,
never mid-session. Unchecked = **mesh-only**: the session joins the mesh and makes peers reachable by their overlay IPs
ONLY, while everything else on the host stays exactly as when disconnected — no default route, no per-destination
carve-ins, no system-DNS redirection. Checked (the default) is byte-for-byte the historical behavior, and a
pre-feature `routing.json` reads as checked.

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
- **DNS is forced zone-only.** The stored `DnsMode`/`DohProvider` are ignored: the effective mode is forced to
  `system` ([client DNS modes](../system-dns/client-dns-modes.md) — no provider pre-resolution at connect, no pin, no
  re-pin loop, reported as `dnsMode: "system"`), the resolver runs zone-only and NO
  [redirection](../system-dns/dns-redirect.md) is ever installed.
  `*.idnet` still answers if you query the loopback resolver directly, but nothing points the system at it — mesh names
  do not resolve for host applications, by design: access is overlay-IP only.
- **Exit routing is ignored.** The stored default, rules, groups and the observation wish never apply — exactly like an
  exit-node session ignores them for its own flows ([exit-node domain routing](exit-node-domain-routing.md),
  [local exit node](local-exit-node.md)).

**Role-conflict refusal.** `MeshOnly && ExitNode` is refused at the very top of `Engine.ConnectCore` — before the
platform check, endpoint resolution and any TUN creation — with exactly `mesh only conflicts with the exit-node role`
(a refused connect leaves NOTHING installed on the host; via `POST /api/connect` it surfaces as the usual 409).

# Settings, API & lifetime

- **Storage** — the `"FullTunnel"` key of `~/.config/idnet/routing.json` ([store](routing-settings.md)): default ON;
  only an explicit OFF lands in the file (`SetFullTunnel(true)` removes the key, so a machine that never unticks keeps
  the exact pre-feature file shape). `RoutingSettings.MeshOnly => !FullTunnel` is the consumer-facing name. The
  one-time migrations (static `Save`, `SeedFromLegacyProfiles`) never flip a stored mesh-only choice back.
- **Applied at CONNECT time only** — the same rule as `DnsMode`: the watcher hot-reloads memory after a hand edit, but
  a live session keeps the mode it connected with; a mid-session flip applies at the next connect (Android parity — no
  auto-reconnect).
- **API** — `GET /api/routing` always carries `fullTunnel` (a missing file key reads as `true`); the PUT slot is
  tri-state like every other: present sets, absent keeps, a non-bool value is a 400.
- **Live reporting** — `DesktopApp.RequestConnect` reads `Routing.MeshOnly`; `/api/state.meshOnly` carries the LIVE
  session's mode (false while idle), the connect log prints `· mesh only · dns zone-only` (the EFFECTIVE resolver
  shape, not the stored wish), and the hero's mode chip (`#chip-mode`) reads `mesh only` instead of `full tunnel`.
  `Engine.SessionInfo` gained a trailing optional `MeshOnly` carried into `StatsSessionLive.MeshOnly` — while
  `FullTunnel` keeps its historical "not an exit node" meaning (a mesh-only session records FullTunnel=true AND
  MeshOnly=true), so persisted stats rows never shift semantics.

# UI (shared SPA, every desktop platform)

- Connection page: the checkbox (`#full-tunnel-cb`) sits as one of two stacked `.conn-settings` lines in the card below the hoisted connect bar — an optimistic flip persisted
  via `PUT /api/routing {fullTunnel}`, reverted on failure, with a toast saying it applies at the next connect.
- While the setting is OFF: the Exit Node panel hides (`display:none` — the stored gateway pick untouched, no auto-clear) with the dim hint "mesh only — internet, DNS and exit routing are untouched" in its place, and the Routing page's exit-rules/groups/observation/capture controls disable with an equivalent hint ("rules are kept, not applied") — flipping the box back on restores exactly what was configured.
- The DNS settings no longer sit under this panel: since plan web-ui-dns-updates-pages they live on their own **DNS** tab (`pages/dns/DnsCard.tsx`) and do NOT hide there while mesh-only is set — the card stays visible and editable with an in-card warning "DNS steering is inactive while Mesh Only — these settings apply to full-tunnel connections." (the stored mode likewise untouched, applying at the next full-tunnel connect).
- While connected AND the checkbox disagrees with the live session's mode, a note (`#mode-pending-note`) explains that
  the session keeps the mode it connected with and the new one applies at the next connect.

# Verification

Automated (`MeshOnlyModeTests` — recording platform + real `CoordinationServer`, no root): a mesh-only connect makes
ZERO platform routing/DNS calls beyond create-tun/configure-interface and reports the mode (engine property,
SessionInfo, connect log); zone-only is forced even with `direct-doh` stored (the provider is never contacted, no pin
exists, foreign names REFUSED, `*.idnet` answers from the directory); exit rules present → no carve-ins, no
observation, no redirection; the refusal precedes every platform call (exact message, zero calls, state Idle); the
default connect still installs full tunnel. Settings surface in `RoutingSettingsTests` (default, only-false file shape,
legacy-file byte-identity, hot reload, migration preservation), the API slot in `DesktopWebApiTests` (present-sets /
absent-keeps / wrong-typed-400, idle `meshOnly=false`), the stats slot in `StatsTests`. Still manual per platform
(plan): routing-table + DNS-config before/after diffs, peer ping by overlay IP, WAN capture showing no client :53/DoH.

# Dependencies & scope

- Desktop only: Android already ships the same mode through its own checkbox; a CLI `up` flag, server/protocol
  changes, per-profile modes and live mid-session switching are all out of scope (plan mesh-only-mode).
- No new platform surface: zero footprint is simply *not calling* the existing `IClientPlatform` members — the mode
  reuses the exit-node session's zone-only DNS shape and the overlay-subnet route every session already installs.
