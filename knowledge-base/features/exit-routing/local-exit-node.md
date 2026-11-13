---
type: Domain
title: Local exit node (direct-internet gateway)
description: '"local" as a first-class exit-node choice — per-destination kernel routing sends matching domains out this machine''s own internet instead of the mesh, driven by DNS observation.'
tags: [client, tunnel, routing, gateway]
status: stable
generated: { by: agent/172-qwen3.8-flash-next, at: 2026-11-13T18:42:00+05:00 }
sources:
  - id: issue-172
    resource: https://github.com/idchrono/id-network/issues/172
    title: 'Leak guard must yield to exit-node "this device" — the local target actively restores plain internet'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: linux-platform
    resource: src/IdNet.Client.Linux/LinuxPlatform.cs
    title: LinuxPlatform local-exit members (SetupLocalExitBase / Install+RemoveGlobalTunnelDefault / AddTunnelRoute) — app mode starts on the LOCAL base too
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
  - id: plan-74-dedupe-hints
    resource: https://github.com/idchrono/id-network/issues/74
    title: 'Canonical "this device (direct)" label in every picker (utils.ts LOCAL_OPTION_LABEL); picker sits in the connect bar; host reason rides the single #routing-inert banner'
---

# Purpose

Make "this machine's own internet" a selectable exit destination, on equal footing with mesh gateways — in Routing rules and default AND the Connection-page picker. Traffic for domains whose effective gateway is `local` leaves directly through this host's physical connection; when the *default* itself is `local`, everything unmapped goes direct too and only real-gateway-routed domains enter the tunnel. The kernel decides per destination IP — no userspace proxying, no protocol or server changes (plan local-exit-node).

All of this runs in the **Full tunnel** [connection shape](full-tunnel.md) — every non-exit-node session (`RulesApply`) on a platform with per-destination routing. An exit-node session never creates the router, and `SelectGateway("local")` fails there with `'this device' is only available in Full tunnel`. A **missing default means auto** (TUN-default via the first available exit-node); the user picks "this device (direct)" as the Full-tunnel target on the Connection page to make unmatched traffic go direct. App rules (the static per-gateway sections of Routing → Traffic rules, while switched on) beat `local` rules ([rule order](full-tunnel.md#the-rule-order-in-full-tunnel)): on Linux an app assigned to a node — or riding the follow-target bucket — hits the tunnel-app rule at prio 97 before the direct carve-outs at 98, and a "this device" app leaves by its own rule at 98 (`fwmark 0x4946/0xffff lookup main`), direct in either base.

# Semantics

- **Sentinel.** `Gateway.Local = "local"` (`ExitRoutingPolicy.cs`) is a gateway value like any other in rules/default/pickers — but it names NO advertised peer, so `MeshNode.PickExitPeer` falls through past it to rules/anchor/auto-pick. The kernel routing does the real work; that fall-through must not be relied on as local semantics (it would leak traffic via an arbitrary mesh node).
- **Effective default** = runtime preferred pick (`SetPreferredGateway`) over the persisted policy `Default`, auto when neither is set (`EffectiveDefault = preferred ?? ExitRouting.Default`; `LocalExitRouter` gets the same reading through its `missingDefault: null` constructor argument). It selects the session's ROUTING MODE:
  - **TUN-default mode** — a global default-via-tunnel is installed; each observed IP gets a bypass route only while its first matching rule says `local`.
  - **LOCAL-default mode** — NO global tunnel rule at all (everything exits directly); an IP gets an into-tunnel route only while its first matching rule names a real node.
- **First matching rule wins, in file order**, across ALL of the IP's live domains (`ExitRoutingPolicy.FirstRuleMatch`) — the same precedence `PickExitPeer` applies, so kernel state always mirrors what the mesh would do with a packet that reaches it (a CDN address claimed by both kinds of rules follows its earliest rule).
- **A real pick replaces only the default**: it forces the TUN-default base (unmatched traffic via that node), but local-rule IPs keep their bypass routes — matched rules outrank the selection. Switching auto ↔ node live keeps those routes without reconnect; picking `local` live flips the mode to LOCAL-default.

# How it works

1. **Base install at connect.** In a Full-tunnel session (`ConnectParams.RulesApply`) the Engine picks the base from the effective default (`Engine.PumpAsync`, `wantLocalBase`; exit-node sessions take `SetupFullTunnel`): LOCAL-default → `SetupLocalExitBase` (full tunnel MINUS the global rule — Linux: table 200 + fwmark escape only, no catch-all; macOS: nothing, since without the /1 split everything is already direct). Unsupported platforms degrade to full tunnel with a visible log line (`… — falling back to full tunnel`) instead of dead-ending the host's internet — except an Android per-app tunnel session (`AppsOnlyVpn`), which honours "this device" by restricting the tunnel to the assigned tunnel apps and logs that instead.
2. **The router.** `LocalExitRouter` (one per Full-tunnel session on a platform with per-destination routing, created only there) recomputes desired sets from live policy + observation and applies only the DELTA — every change source funnels into one marshalled `Apply()`: map `Changed` events (subscribed in its constructor, unsubscribed on dispose), gateway picks (`SelectGateway`, which in a Full-tunnel session accepts the sentinel without a gateway check and keeps it OFF the server via `SetPreferredGateway(notifyServer: false)` — the server stores only real exit-node preferences), policy hot-reload (`OnExitRoutingChanged`), and connect. An IP whose route add failed stays out of "applied" and is retried on the next change; removes are best-effort by platform contract (a stale route dies with cleanup-routing).
3. **Per-destination routes** — the dynamic counterpart of each platform's full-tunnel mechanics:
   - Linux (`NetConfig`): bypass = `ip rule add to <ip>/32 priority 98 lookup main` (`Rt.PrioDirect`, its own slot since the LAN bypass moved to 96; first match beats the catch-all at prio 100); into-tunnel = `… priority 100 lookup table 200`.
     - **App mode on both bases.** A [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) session (app groups naming any app, cgroup v2) installs its tunnel-app rule `fwmark 0x4945/0xffff lookup 200` at prio 97, the "this device" rule `fwmark 0x4946/0xffff lookup main` at 98 and one `to <advertised LAN> fwmark 0x4946/0xffff lookup 200` at 97 per advertised LAN next to EITHER base, plus the LAN bypass at 96 (on the LOCAL base too). The rules are independent of the base: `Install/RemoveGlobalTunnelDefault` (a live auto/node ↔ this-device flip) toggle only the prio-100 catch-all — in an app session the LAN bypass stays — and never touch the app rules. The per-destination members carry no app selector: a tunnel app hits its rule at 97 before any carve-out at 98, so it enters the tunnel even for a `local` domain, and a "this device" app leaves by its rule at 98 before any into-tunnel /32 at 100.
     - `RemoveTunnelRoute`'s `to <ip>/32 priority 100 lookup 200` (`NetConfig.TunnelRouteDeleteCommand`) matches its add exactly (neither names a fwmark); `AddTunnelRoute` runs it first, so the add is idempotent over stale state.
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

- UI: the `local` sentinel reads **"this device (direct)"** in every picker and mirror — the canonical `utils.ts` `LOCAL_OPTION_LABEL` (plan #74; the app/rule pickers used to say "this device (own internet)") — as a gateway choice in the rule editor's and App rules' section headers, and as an option of the Full-tunnel target picker (the connect bar since plan #74) after "auto (first available)" (`AUTO_OPTION_LABEL`) and the nodes; auto is selected while the default is unset. A pick persists `ExitNodes.Default` (`null` = auto) before the live select. The read-only Routing mirror shows that target. The picker offers "this device (direct)" where `platform.localExit === true || platform.apps === true`; on Android (`localExit` false, apps true) it means "only the selected apps use the tunnel" and a live flip across it applies at the next connect. On a host without per-destination routing the Routing page's rule controls are disabled with `platform.localExitReason` — stated once in the page-level `#routing-inert` banner (plan #74). `/api/state.platform.{localExit,localExitReason}` carries the capability (same ask-don't-assume pattern as exit-node).
- **Active-gateway reporting.** While the session's router actually runs LOCAL-default mode, `Engine.ActiveGatewayNodeId` reports the `"local"` sentinel itself — NOT a mesh node: it is gated on `LocalExitRouter.IsLocalDefault`, which flips only once the kernel has switched (a failed switch or an unsupported platform keeps reporting the real gateway, so `/api/state.activeGateway` never lies about where unmapped traffic leaves). A fresh state frame follows each async apply (`SelectGateway` live pick + policy hot-reload), so the Connection picker shows "this device" as selected as soon as the mode lands instead of reverting to a mesh node.
- CLI: `exit-rules add local --pattern '…'` / `default set local` work on every platform (the file is shared; since plan [#119](https://github.com/idchrono/id-network/issues/119) the positional node id IS the static section — the old `--group` flag is retired); they apply in every full-tunnel session. At connect time an unsupported OS logs its fallback instead of failing.
- All three desktop platforms support it (plan desktop-platform-parity): Linux via ip-rules, macOS + Windows via per-/32 host routes. A platform without dynamic route management refuses by name (`LocalExitUnsupported`), and Android does. There a `local` target becomes a per-app tunnel (`AppsOnlyVpn`) when an active app assignment uses the tunnel; with none the connect is a plain full tunnel (the old empty-list mesh fallback is gone — `DesktopApp.ConnectAppsOnlyVpn` simply answers false).

# Dependencies & scope

- Only a **Full tunnel** session (not exit-node, platform with per-destination routing) creates the router. An exit-node session runs the plain full-tunnel base and the stored default and rules are ignored there.
- Built on [exit-node domain routing](exit-node-domain-routing.md): same observation map (its `Changed` event + `LiveIps()` drive this), same policy object (`FirstRuleMatch` is the intent decision that never appends the default — a rule opinion must be told apart from the fallback).
- [routing.json](routing-settings.md) stores it unchanged: `"local"` is just another non-empty gateway string (validation stays shape-only, as before); no new keys.
- The [leak guard](leak-guard.md) YIELDS to this target (#172): "this device" promises plain internet, so a connect press under it, an idle exit-target switch onto it (the picker persist → `RoutingSettings.Changed`), and a client start whose default is it each LIFT an OS block an earlier tunnel-target desire left standing — the guard never merely "skips arming" against this choice; it restores.
- No protocol/server changes. Android cannot route per destination: VpnService bakes routes at `Establish()`, so its rule controls are disabled and "this device" works only as the per-app tunnel described above.
