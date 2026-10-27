---
type: Domain
title: Local exit node (direct-internet gateway)
description: '"local" as a first-class exit-node choice — per-destination kernel routing sends matching domains out this machine''s own internet instead of the mesh, driven by DNS observation.'
tags: [client, tunnel, routing, gateway]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-26T23:45:25Z }
sources:
  - id: route-mode-plan
    resource: plans/features/route-mode-selector.md
    title: Route mode selector — local exit only in Domain routing, missing default = local, app-mode local-exit branches removed
  - id: app-split-plan
    resource: plans/features/linux-per-app-split-tunnel.md
    title: Linux per-app tunnel selection (its fwmark-scoped local-exit variant was removed by route-mode-selector)
  - id: linux-platform
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: LinuxPlatform local-exit members (SetupLocalExitBase / Install+RemoveGlobalTunnelDefault / AddTunnelRoute) — no app-mode branches
  - id: plan
    resource: plans/features/exit-rules-mandatory-groups-collapse.md
    title: Feature plan (mandatory group membership + collapsible UI groups)
  - id: local-plan
    resource: plans/archive/features/local-exit-node.md
    title: Feature plan (semantics + acceptance criteria)
  - id: override-plan
    resource: plans/archive/features/rules-override-gateway-pick.md
    title: Rules take precedence over the Connection-page pick
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Session lifecycle — SelectGateway sentinel handling, ActiveGatewayNodeId reporting, state frames after async apply
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: Per-destination route manager (mode switch, diffing, state file)
  - id: policy
    resource: src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs
    title: Gateway.Local sentinel + FirstRuleMatch intent decision
  - id: platform
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: Platform surface (SetupLocalExitBase / Install+RemoveGlobalTunnelDefault / Add+Remove{Direct,Tunnel}Route)
  - id: netconfig
    resource: src/IdNet.Core/Net/NetConfig.cs
    title: Linux ip-rule builders + Rt priorities
  - id: winnetconfig
    resource: src/IdNet.Core/Net/WinNetConfig.cs
    title: Windows per-/32 forward entries (IP Helper) + egress resolution
---

# Purpose

Make "this machine's own internet" a selectable exit destination, on equal footing with mesh gateways — in Routing rules and default AND the Connection-page picker. Traffic for domains whose effective gateway is `local` leaves directly through this host's physical connection; when the *default* itself is `local`, everything unmapped goes direct too and only real-gateway-routed domains enter the tunnel. The kernel decides per destination IP — no userspace proxying, no protocol or server changes (plan [local-exit-node](../../../plans/archive/features/local-exit-node.md)).

All of this runs only in the **Domain routing** [route mode](route-modes.md). A Full tunnel or App split session always installs the plain full tunnel, never creates the router, and ignores `local` rules and a `local` default; the picker offers no "this device" entry there, and `SelectGateway("local")` fails with `'this device' is only available in Domain routing`. In Domain routing a **missing default means `local`**: unmatched traffic goes direct until a node is picked as the target.

# Semantics

- **Sentinel.** `Gateway.Local = "local"` (`ExitRoutingPolicy.cs`) is a gateway value like any other in rules/default/pickers — but it names NO advertised peer, so `MeshNode.PickExitPeer` falls through past it to rules/anchor/auto-pick. The kernel routing does the real work; that fall-through must not be relied on as local semantics (it would leak traffic via an arbitrary mesh node).
- **Effective default** = runtime preferred pick (`SetPreferredGateway`) over the persisted policy `Default`, over `local` when neither is set (`EffectiveDefault` in a domain session; `LocalExitRouter` gets the same reading through its `missingDefault: local` constructor argument). It selects the session's ROUTING MODE:
  - **TUN-default mode** — a global default-via-tunnel is installed; each observed IP gets a bypass route only while its first matching rule says `local`.
  - **LOCAL-default mode** — NO global tunnel rule at all (everything exits directly); an IP gets an into-tunnel route only while its first matching rule names a real node.
- **First matching rule wins, in file order**, across ALL of the IP's live domains (`ExitRoutingPolicy.FirstRuleMatch`) — the same precedence `PickExitPeer` applies, so kernel state always mirrors what the mesh would do with a packet that reaches it (a CDN address claimed by both kinds of rules follows its earliest rule).
- **A real pick replaces only the default** ([plan](../../../plans/archive/features/rules-override-gateway-pick.md)): it forces the TUN-default base (unmatched traffic via that node), but local-rule IPs keep their bypass routes — matched rules outrank the selection. Switching auto ↔ node live keeps those routes without reconnect; picking `local` live flips the mode to LOCAL-default.

# How it works

1. **Base install at connect.** In a Domain-routing session (`ConnectParams.RulesApply`) the Engine picks the base from the effective default (`Engine.PumpAsync`; every other routed session takes `SetupFullTunnel`): LOCAL-default → `SetupLocalExitBase` (full tunnel MINUS the global rule — Linux: table 200 + fwmark escape only, no catch-all; macOS: nothing, since without the /1 split everything is already direct). Unsupported platforms degrade to full tunnel with a visible log line instead of dead-ending the host's internet.
2. **The router.** `LocalExitRouter` (one per Domain-routing session, created only there) recomputes desired sets from live policy + observation and applies only the DELTA — every change source funnels into one marshalled `Apply()`: map `Changed` events (subscribed in its constructor, unsubscribed on dispose), gateway picks (`SelectGateway`, which in a domain session accepts the sentinel without a gateway check and keeps it OFF the server via `SetPreferredGateway(notifyServer: false)` — the server stores only real exit-node preferences), policy hot-reload (`OnExitRoutingChanged`), and connect. An IP whose route add failed stays out of "applied" and is retried on the next change; removes are best-effort by platform contract (a stale route dies with cleanup-routing).
3. **Per-destination routes** — the dynamic counterpart of each platform's full-tunnel mechanics:
   - Linux (`NetConfig`): bypass = `ip rule add to <ip>/32 priority 98 lookup main` (the LAN-bypass slot, first match beats the catch-all at prio 100); into-tunnel = `… priority 100 lookup table 200`.
     - **No app mode here.** App split and Domain routing are exclusive [route modes](route-modes.md), so the local-exit members never run in a [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) session: the allowlist provider answers empty outside App split. Plan linux-per-app-split-tunnel had added app-mode branches here: fwmark-scoped /32s, rule 101 toggling in `Install/RemoveGlobalTunnelDefault`, and app chains in the LOCAL-default base. Plan route-mode-selector removed them, together with `NetConfig.AddAppTunnelRoute`.
     - `RemoveTunnelRoute`'s `to <ip>/32 priority 100 lookup 200` (`NetConfig.TunnelRouteDeleteCommand`) names no fwmark, so it still removes an older build's fwmark-scoped form, and the crash-recovery cleanup covers it unchanged.
    - macOS (`MacNetConfig`): both are plain host routes — out via the captured physical gateway, in via the utun's overlay address (macOS 26 route(8) takes addresses as gateways). The platform captures `_physicalGw/_serverIp/_overlayIp/_localSubnets` at setup while they are still resolvable; a live LOCAL→TUN switch installs LAN-bypass routes WITH the /1s, in `FullTunnelCommands` order.
    - Windows (`WinNetConfig`): both are plain per-/32 forward entries (IP Helper API) — direct on the PHYSICAL LUID with its gateway as next hop, into-tunnel on the Wintun LUID with no next hop (the driver takes whole packets, same as the /1 halves). Prefix length alone beats the /1 split; removal is destination-matched on any interface. The platform captures `_serverIp/_localSubnets` at setup and the physical `Egress` (LUID + gateway) AFTER full-tunnel install — where our own /32 escape row makes a lookup answer with the real egress even over stale crashed state; a live LOCAL→TUN switch re-resolves it fresh in `InstallGlobalTunnelDefault`, before its own /1s exist.
4. **Coalescing.** Delta semantics ARE the coalesce: each distinct IP costs exactly one kernel op per state transition (add once, remove once) no matter how many DNS answers reference it — a first-connect burst of N new domains is N idempotent delete-then-add pairs, not an answer-count storm.
5. **TTL sync.** Routes live and die with the map's lazy expiry: when an IP's last name expires (record or 60 s sweep), `Changed` fires and the route goes away again — a dead address never keeps steering traffic past its TTL floor.

# Teardown & crash recovery

- Clean disconnect: `TeardownAsync` disposes the router BEFORE `TeardownFullTunnel` (per-destination routes first, then the global rule/table flush) — dispose also unsubscribes from the map so a racing answer cannot re-apply mid-teardown.
- Crash: applied sets are mirrored to `~/.config/idnet/local-exit-routes.json` on every apply (atomic temp+rename); each platform's `CleanupRouting()` calls `LocalExitRouter.CleanupLeftovers`, which removes whatever the file lists and clears it — idempotent, never throws, corrupt files just get deleted.

## Advertised LAN subnets

The router's second job ([LAN access through an exit node](lan-subnet-access.md)): while running LOCAL-default it also installs each gateway-advertised subnet as a CIDR rule pointing at the tunnel (`PrioTunnelSubnet = 101`, lookup 200 — above `PrioMarked` so SO_MARK escapes never loop, and off slot 100 because global-default install/remove delete non-selectively there). The applied set is mirrored into the same state file (crash-recovered + removed by `cleanup-routing`) and tracks live changes via `MeshNode.AdvertisedSubnetRoutesChanged`. On platforms whose `AddTunnelSubnet` throws `PlatformNotSupportedException` (macOS/Windows in v1) it logs once, sets a session-lifetime flag and skips subnets entirely — per-IP routing keeps working.

# Interface & capability flag

- UI: "this device" is a gateway choice in the rule rows, and in Domain routing also in the Connection picker. There it is "this device (direct)", listed first and selected while the default is unset. The picker labels itself "Unmatched traffic goes to", and a pick persists `ExitNodes.Default` (`null` = direct) before the live select. The read-only Routing mirror shows that target. In Full tunnel and App split the picker has no "this device" entry. On a platform without per-destination routing (`platform.localExit` false), the Domain routing segment of the route-mode selector is disabled with `platform.localExitReason` as its reason, and the picker behaves like Full tunnel. `/api/state.platform.{localExit,localExitReason}` carries the capability (same ask-don't-assume pattern as exit-node).
- **Active-gateway reporting.** While the session's router actually runs LOCAL-default mode, `Engine.ActiveGatewayNodeId` reports the `"local"` sentinel itself — NOT a mesh node: it is gated on `LocalExitRouter.IsLocalDefault`, which flips only once the kernel has switched (a failed switch or an unsupported platform keeps reporting the real gateway, so `/api/state.activeGateway` never lies about where unmapped traffic leaves). A fresh state frame follows each async apply (`SelectGateway` live pick + policy hot-reload), so the Connection picker shows "this device" as selected as soon as the mode lands instead of reverting to a mesh node.
- CLI: `exit-rules add local --pattern '…' --group <name>` / `default set local` work on every platform (the file is shared; `--group` is required on every add path and must name an existing group); `route-mode domains` makes them apply. At connect time an unsupported OS logs its fallback instead of failing.
- All three desktop platforms support it (plan [desktop-platform-parity](../../../plans/archive/features/desktop-platform-parity.md)): Linux via ip-rules, macOS + Windows via per-/32 host routes. A platform without dynamic route management refuses by name (`LocalExitUnsupported`), and Android does. There `DesktopApp.ConnectRouteMode` degrades a stored `domains` to full tunnel with a warning, instead of dead-ending the host's internet ([route modes](route-modes.md#connect-the-effective-mode)).

# Dependencies & scope

- Only a **Domain routing** session creates the router. A [mesh-only](mesh-only-mode.md) session (the "Mesh only" route mode, or App split with an empty list) installs nothing: no base, no per-destination carve-ins, no advertised-subnet routes, since zero host footprint is the whole point. Full tunnel and App split sessions run the plain full-tunnel base. In all of them the stored default and rules are ignored.
- Built on [exit-node domain routing](exit-node-domain-routing.md): same observation map (its `Changed` event + `LiveIps()` drive this), same policy object (`FirstRuleMatch` is the intent decision that never appends the default — a rule opinion must be told apart from the fallback).
- [routing.json](routing-settings.md) stores it unchanged: `"local"` is just another non-empty gateway string (validation stays shape-only, as before); no new keys.
- No protocol/server changes. Android cannot run it: VpnService bakes routes at `Establish()`, so the Domain routing segment is disabled there.
