---
type: Domain
title: Local exit node (direct-internet gateway)
description: '"local" as a first-class exit-node choice — per-destination kernel routing sends matching domains out this machine''s own internet instead of the mesh, driven by DNS observation; every direct route rides a leak-guard carve-out allow, and both survive an expired mapping for a 120 s grace window (#373).'
tags: [client, tunnel, routing, gateway]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-20T08:45:00+05:00 }
sources:
  - id: issue-373
    resource: https://github.com/idchrono/id-network/issues/373
    title: 'Leak guards drop the domain→this-device carve-outs they route around — every DIRECT route now rides a guard carve-out allow (the router composes allow-then-route / route-then-allow), and a departed mapping''s route + allow survive a 120 s grace window on the router''s own timer'
  - id: issue-317
    resource: https://github.com/idchrono/id-network/issues/317
    title: 'Routing: stay authoritative on a routing.json write failure, refuse "this device" over block rows, normalize table words'
  - id: spec-283
    resource: https://github.com/idchrono/id-network/issues/283
    title: 'One ordered rule table — local rows lead the table (the LAN bypass became an ip → local row), Gateway.Local rides RoutePolicy'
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
    title: Session lifecycle — the frozen connect target (Session.ConnectTarget), wantLocalBase at connect, ActiveGatewayNodeId reporting, state frames after async apply
  - id: router
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: Per-destination route manager (mode switch, diffing, state file) — the DIRECT set composes the leak guard's carve-out allows (#373), and departed carve-outs survive the grace window (DefaultGraceSeconds)
  - id: policy
    resource: src/IdNet.Core/Mesh/RoutePolicy.cs
    title: Gateway.Local sentinel; the intent decision is the first matching row (Matches over the IP's live domains)
  - id: platform
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: Platform surface (SetupLocalExitBase / Install+RemoveGlobalTunnelDefault / Add+Remove{Direct,Tunnel}Route) + the #373 carve-out seam (AddCarveAllow / RemoveCarveAllow / ResyncCarveAllows)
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

All of this runs in the **Full tunnel** [connection shape](full-tunnel.md) — every non-exit-node session (`RulesApply`) on a platform with per-destination routing. An exit-node session never creates the router. The `block`-row law guards the SAVE only ([#347](https://github.com/idchrono/id-network/issues/347) removed the live pick with the runtime switch — there is no `SelectGateway("local")` and no live-select HTTP route anymore): storing `Default = local` over an ENABLED `block` row (`RoutePolicy.HasEnabledBlockRows`, memoized at compile; a disabled block row does not count, [#317](https://github.com/idchrono/id-network/issues/317)) is refused with `RoutingSettings.BlockNeedsTunnel` — the refusal rides the tunnel, so under the local default the block rows would go silently inert ([routing settings](routing-settings.md)); a hand-edited file that breaks the law loads as stored, with the inert-row `AppLog.Warn` per load. A **missing default means auto** (TUN-default via the first available exit-node); the user picks "this device (direct)" as the Full-tunnel target on the Connection page to make unmatched traffic go direct — the pick saves and applies at the NEXT connect, the session's target being frozen at connect. **Local rows lead the table** ([rule order](full-tunnel.md#the-rule-order-in-full-tunnel)), so `local` semantics decide before any flow row; app rows still outrank the tunnel default on their own: on Linux an app row naming a node hits the tunnel-app rule at prio 97 before the direct carve-outs at 98, and an `app → local` row leaves by its own rule at 98 (`fwmark 0x4946/0xffff lookup main`), direct in either base.

# Semantics

- **Sentinel.** `Gateway.Local = "local"` is a gateway value like any other in rows/default/pickers — but it names NO advertised peer: `RoutePolicy` answers a `local` row as `Gateway.Local` itself and the one walk in `MeshNode` treats it as "leave via this device", never as a node to pick. The kernel routing does the real work.
- **Effective default — FROZEN at connect (#347):** the connect-time preference over the compiled table `Default`, auto when neither is set (`EffectiveDefault = preferred ?? ExitRouting?.Default`, a connect-time read), captured once into `Session.ConnectTarget` and handed to `LocalExitRouter` as its `connectDefault` constructor argument (its `missingDefault: null` stays the auto reading; the live `policy.Default` read is GONE — a hot reload moves the rows, never this slot). It selects the session's ROUTING MODE:
  - **TUN-default mode** — a global default-via-tunnel is installed; each observed IP gets a bypass route only while its first matching rule says `local`.
  - **LOCAL-default mode** — NO global tunnel rule at all (everything exits directly); an IP gets an into-tunnel route only while its first matching rule names a real node.
- **First matching row wins, in table order**, across ALL of the IP's live domains (`LocalExitRouter.FirstRuleGateway` runs the same `RoutePolicy.Matches` the mesh walk runs), so kernel state always mirrors what the mesh would do with a packet that reaches it (a CDN address claimed by both kinds of rows follows its earliest row). The kernel carve-outs themselves come from the leading local run — `RoutePolicy.Plan()` / the platform `KernelRouteFor` walk.
- **A real pick replaces only the default**: it forces the TUN-default base (unmatched traffic via that node), but local-rule IPs keep their bypass routes — matched rules outrank the selection. Switching auto ↔ node live keeps those routes without reconnect; picking `local` live flips the mode to LOCAL-default.

# How it works

1. **Base install at connect.** In a Full-tunnel session (`ConnectParams.RulesApply`) the Engine picks the base from the effective default (`Engine.PumpAsync`, `wantLocalBase`; exit-node sessions take `SetupFullTunnel`): LOCAL-default → `SetupLocalExitBase` (full tunnel MINUS the global rule — Linux: table 200 + fwmark escape only, no catch-all; macOS: nothing, since without the /1 split everything is already direct). Unsupported platforms degrade to full tunnel with a visible log line (`… — falling back to full tunnel`) instead of dead-ending the host's internet — except an Android per-app tunnel session (`AppsOnlyVpn`), which honours "this device" by restricting the tunnel to the assigned tunnel apps and logs that instead.
2. **The router.** `LocalExitRouter` (one per Full-tunnel session on a platform with per-destination routing, created only there) recomputes desired sets from live policy + observation and applies only the DELTA — every change source funnels into one marshalled `Apply()`: map `Changed` events (subscribed in its constructor, unsubscribed on dispose), policy hot-swap (the `RoutePolicy.Changed` event — the ROWS only; the frozen default slot never moves mid-session, #347), and connect. An IP whose route add failed stays out of "applied" and is retried on the next change; removes are best-effort by platform contract (a stale route dies with cleanup-routing). The DIRECT set composes the leak guard's carve-out allows (#373): **allow first, then route** on add, **route first, then allow** on remove — the two never diverge at a stable point (the surfaces: [leak guard](leak-guard.md#the-carve-out-half-373)).
3. **Per-destination routes** — the dynamic counterpart of each platform's full-tunnel mechanics. On all three desktops EVERY DIRECT route rides a leak-guard carve-out allow on the same surface as the route (#373 — the guard's static allow-list cannot express what DNS observation discovers mid-session); tunnel routes need no twin (the guard's own interface rule lets them pass):
   - Linux (`NetConfig`): bypass = `ip rule add to <ip>/32 priority 98 lookup main` (`Rt.PrioDirect`, its own slot since the LAN bypass moved to 96; first match beats the catch-all at prio 100); into-tunnel = `… priority 100 lookup table 200`.
     - **App mode on both bases.** A [per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux) session (app groups naming any app, cgroup v2) installs its tunnel-app rule `fwmark 0x4945/0xffff lookup 200` at prio 97 and the "this device" rule `fwmark 0x4946/0xffff lookup main` at 98 next to EITHER base, plus the LAN bypass at 96 (on the LOCAL base too). The rules are independent of the base: `Install/RemoveGlobalTunnelDefault` (a live auto/node ↔ this-device flip) toggle only the prio-100 catch-all — in an app session the LAN bypass stays — and never touch the app rules. The per-destination members carry no app selector: a tunnel app hits its rule at 97 before any carve-out at 98, so it enters the tunnel even for a `local` domain, and a "this device" app leaves by its rule at 98 before any into-tunnel /32 at 100.
     - `RemoveTunnelRoute`'s `to <ip>/32 priority 100 lookup 200` (`NetConfig.TunnelRouteDeleteCommand`) matches its add exactly (neither names a fwmark); `AddTunnelRoute` runs it first, so the add is idempotent over stale state.
    - macOS (`MacNetConfig`): both are plain host routes — out via the captured physical gateway, in via the utun's overlay address (macOS 26 route(8) takes addresses as gateways). The platform captures `_physicalGw/_serverIp/_overlayIp/_localSubnets` at setup while they are still resolvable; a live LOCAL→TUN switch installs LAN-bypass routes WITH the /1s, in `FullTunnelCommands` order.
    - Windows (`WinNetConfig`): both are plain per-/32 forward entries (IP Helper API) — direct on the PHYSICAL LUID with its gateway as next hop, into-tunnel on the Wintun LUID with no next hop (the driver takes whole packets, same as the /1 halves). Prefix length alone beats the /1 split; removal is destination-matched on any interface. The platform captures `_serverIp/_localSubnets` at setup and the physical `Egress` (LUID + gateway) AFTER full-tunnel install — where our own /32 escape row makes a lookup answer with the real egress even over stale crashed state; a live LOCAL→TUN switch re-resolves it fresh in `InstallGlobalTunnelDefault`, before its own /1s exist.
4. **Coalescing.** Delta semantics ARE the coalesce: each distinct IP costs exactly one kernel op per state transition (add once, remove once) no matter how many DNS answers reference it — a first-connect burst of N new domains is N idempotent delete-then-add pairs, not an answer-count storm.
5. **TTL sync — with a grace window (#373).** Routes live and die with the map's lazy expiry (record TTL or the 60 s sweep), but a departed IP's route (and its carve-out allow) is NOT removed at once: a short-TTL domain's in-flight connections must not drop the moment its observation expires. The first departure opens a **grace window** — `LocalExitRouter.DefaultGraceSeconds` (120 s; injectable as the router constructor's last optional `graceSeconds` argument, `0` = no window) — and the route + allow survive until either
   - **a contradicting observation** — the policy moved the IP to the other set — removes it immediately (no grace), or
   - **the deadline** — a single-shot timer, rescheduled on every apply, fires `Apply()` and that pass removes it (an expiry must not wait for the next map event — a quiet session with one departed IP still converges on its own).

   Re-observation clears a stale deadline (a later departure must not inherit it). The mode-switch pass gets NO grace: the base moved, every applied route re-converges (the grace dict is cleared). Grace-retained entries stay in the applied set — and therefore in the state file (mirrored on every apply) — so `Dispose` and `CleanupLeftovers` treat them as installed and remove route AND allow together.

# Teardown & crash recovery

- Clean disconnect: `TeardownAsync` disposes the router BEFORE `TeardownFullTunnel` (per-destination routes first, then the global rule/table flush) — dispose also unsubscribes from the map so a racing answer cannot re-apply mid-teardown. It removes every applied route AND its carve-out allow — grace-retained entries included (both are kernel state, #373) — and stops the grace timer and marks the router disposed before the sets come down, so a deadline callback already in flight when teardown takes the gate recomputes nothing.
- Crash: applied sets are mirrored to `~/.config/idnet/local-exit-routes.json` on every apply (atomic temp+rename); each platform's `CleanupRouting()` calls `LocalExitRouter.CleanupLeftovers`, which removes whatever the file lists — the Direct list IS the carved set, so its guard allows go with it (#373) — and clears it; idempotent, never throws, corrupt files just get deleted. The platform-side carve surfaces drain independently of the state file (Linux flushes + deletes the `IDNETCARVE` chains, macOS flushes `idnetguard_carve`, Windows drains the `idnet leak guard carve` group — under BOTH `--keep-leak-guard` and a manual cleanup; see [leak guard](leak-guard.md#the-carve-out-half-373)).

# Interface & capability flag

- UI: the `local` sentinel reads **"this device (direct)"** in every picker and mirror — the canonical `utils.ts` `LOCAL_OPTION_LABEL` (plan #74; the app/rule pickers used to say "this device (own internet)") — as a gateway choice in the rule editor's and App rules' section headers, and as an option of the Full-tunnel target picker (the connect bar since plan #74) after "auto (first available)" (`AUTO_OPTION_LABEL`) and the nodes; auto is selected while the default is unset. A pick persists the table `Default` (`null` = auto) — and that is all it does (#347): the target applies at the next connect, the session's being frozen at connect. The read-only Routing mirror shows that target. The picker offers "this device (direct)" where `platform.localExit === true || platform.apps === true`; on Android (`localExit` false, apps true) it means "only the selected apps use the tunnel". On a host without per-destination routing the Routing page stays editable and says once, in the page-level `#routing-inert` banner (plan #74, re-worded by [#283](https://github.com/idchrono/id-network/issues/283)), that domain and ip rows are KEPT but not applied there while app rows still steer the tunnel. `/api/state.platform.{localExit,localExitReason}` carries the capability (same ask-don't-assume pattern as exit-node).
- **Active-gateway reporting.** While the session's router actually runs LOCAL-default mode, `Engine.ActiveGatewayNodeId` reports the `"local"` sentinel itself — NOT a mesh node: it is gated on `LocalExitRouter.IsLocalDefault`, which flips only once the kernel has switched (a failed switch or an unsupported platform keeps reporting the real gateway, so `/api/state.activeGateway` never lies about where unmapped traffic leaves). A fresh state frame follows each async apply (the row hot-reload; the mode itself is frozen at connect, #347), so the reported gateway never lags the kernel.
- CLI: `rules add domain '<pattern>' local` (or `ip <cidr> local`) and `rules default local` work on every platform (the file is shared); they apply in every full-tunnel session. At connect time an unsupported OS logs its fallback instead of failing.
- All three desktop platforms support it (plan desktop-platform-parity): Linux via ip-rules, macOS + Windows via per-/32 host routes. A platform without dynamic route management refuses by name (`LocalExitUnsupported`), and Android does. There a `local` target becomes a per-app tunnel (`AppsOnlyVpn`) when an active app assignment uses the tunnel; with none the connect is a plain full tunnel (the old empty-list mesh fallback is gone — `DesktopApp.ConnectAppsOnlyVpn` simply answers false).

# Dependencies & scope

- Only a **Full tunnel** session (not exit-node, platform with per-destination routing) creates the router. An exit-node session runs the plain full-tunnel base and the stored default and table are ignored there.
- Built on [exit-node domain routing](exit-node-domain-routing.md): same observation map (its `Changed` event + `LiveIps()` drive this), same policy object (`Matches` answers rows only — never appends the Default — so a row opinion is told apart from the fallback).
- [routing.json](routing-settings.md) stores it unchanged: a `local` row is just another action word (validation stays shape-only); no new keys. The LAN bypass the old `LocalSubnets` list carried is a plain `ip <cidr> → local` row now — the one row a fresh file seeds for `192.168.1.0/24`.
- The [leak guard](leak-guard.md) YIELDS to this target (#172): "this device" promises plain internet, so a connect press under it, an idle exit-target switch onto it (the picker persist → `RoutingSettings.Changed`), and a client start whose default is it each LIFT an OS block an earlier tunnel-target desire left standing — the guard never merely "skips arming" against this choice; it restores.
- The leak guard also carries a **dynamic carve-out half** for exactly this set (#373): every DIRECT route rides a guard allow (Linux `IDNETCARVE`/`IDNETCARVE6` chains jumped before the catch-all DROP, macOS' `idnetguard_carve` runtime table, Windows' `idnet leak guard carve` WFP group), session-scoped — drained by session teardown and cleanup-routing (under `--keep-leak-guard` too), while the guard's static allow-list and its #319/#349 lifecycle stay untouched. Without it the guard's catch-all would drop the very traffic these routes send out this device — the bug #373 fixed.
- No protocol/server changes. Android cannot route per destination: VpnService bakes routes at `Establish()`, so its rule controls are disabled and "this device" works only as the per-app tunnel described above.
