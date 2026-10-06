---
type: feature
status: completed
created: 2026-10-03
completed: 2026-10-03
---

# Local Exit Node (direct-internet gateway)

## Status: Completed (2026-10-04 — 08694ca; follow-up fix 1bdb01a)

## Summary

Make "Local" a first-class exit-node choice everywhere an exit node is picked — Routing/Exit-nodes rules and default, AND the Connection-page gateway picker. Traffic for domains whose effective gateway is `local` leaves through this machine's own internet connection instead of mesh → gateway; when the *default* (the Connection pick) is `local`, all unmapped traffic also goes direct and only domains with a real-gateway rule are routed into the tunnel. Implemented as per-destination policy routing driven by the existing DNS observation map — no protocol or server changes, no userspace proxying.

## Context

- Parent feature: [Per-Domain Exit-Node Routing](archive/features/exit-node-domain-rules.md) (implemented, `4f3e0b5`…`1254854`): IP→domain map fed by the opt-in forwarding resolver; `MeshNode.PickExitPeer(destinationIp)` picks per destination (`src/IdNet.Core/Mesh/MeshNode.cs:451`).
- Every connection is unconditionally full tunnel today — the old `fullTunnel` setting was removed ("every connection is full tunnel", `Web/TunnelEndpoints.cs:12`; `_platform.SetupFullTunnel(s.Routing)` at `Engine.cs:509`). A local default therefore needs a NEW session routing mode, not an existing toggle.
- Full-tunnel mechanics this feature reuses: Linux policy routing — table 200 (`default via TUN` + overlay), fwmark escape prio 99, global tunnel rule prio 100, and `localSubnets` bypass rules `to <cidr> lookup main` at prio 98 (`NetConfig.SetupFullTunnel`, `src/IdNet.Core/Net/NetConfig.cs:51`). macOS — /1 split in the main table + per-host escape routes via a resolved physical gateway (`MacNetConfig.FullTunnelCommands`, `ResolveGateway`). This feature is the dynamic per-/32 counterpart of both.
- The Connection pick persists as profile field `PreferredExitNodeId` → `MeshNode.Options.PreferredGatewayNodeId`; Routing's read-only default mirrors it into `routing.json`. Both already flow through one value — a sentinel needs no new plumbing there.

## Scope

**In:**

1. Sentinel gateway value `"local"` accepted in: routing rules + default (`RoutingSettings` validation), CLI (`exit-rules add … --gateway local`, `default set local`), Web UI `<select>`s on BOTH the Routing page and the Connection page (fixed "Local — direct internet" entry; read-only mirror shows it automatically).
2. Dynamic per-IP policy routes driven by `IpDomainMap` changes, two directions:
   - **TUN-default mode** (default ≠ local): bypass /32 → main for every IP whose effective gateway is `local`. Linux: `ip rule add to <ip>/32 priority 98 lookup main`; macOS: `route add -host <ip> <physGw>` (gateway captured at full-tunnel setup, same as the server escape route).
   - **LOCAL-default mode** (default = local): session installs NO global default-via-TUN; into-tunnel /32 → table 200 for every IP whose effective gateway is a real node. Linux: `ip rule add to <ip>/32 priority 100 lookup 200`; macOS: host route via the utun overlay IP (the existing full-tunnel mechanism per-IP).
   - Refcounted IP set (a CDN address mapped from several domains), TTL-synced removals off the map's existing `Sweep`, coalesced kernel calls (~100 ms debounce) to survive first-connect bursts.
3. Live re-application WITHOUT reconnect when the default crosses the local boundary or rules change — extend the existing "rules-present boundary" plumbing path (`OnDnsPolicyChanged` / DNS-policy rebuild in Engine).
4. Teardown + crash recovery: flush all dynamic routes on disconnect and via `cleanup-routing`; idempotent.
5. Unsupported platforms (Windows v1): capability flag from the API; UI disables the Local option with an explanation, save is rejected with an actionable message — no silent misbehavior (same pattern as `ExitNodeUnsupported`).
6. Tests: pure command builders (Linux + macOS), refcount/TTL lifecycle, mode-switch matrix; live verification on the user's Linux machine (route table + egress IP checks) as in prior features.

**Out:** Windows routing support (deferred); Android client (unaffected — desktop-only routing surface); Option-C-as-separate-feature is absorbed here by design (local default IS that mode).

## Acceptance Criteria

- [x] `local` selectable in Routing rules, Routing default AND the Connection gateway picker; persists via existing mechanisms (`routing.json`, profile field) and hot-reloads. *(UI: "this device (own internet)" entry in both selects + read-only mirror; CLI: `exit-rules add local … / default set local`; store validation is shape-only so no new keys — `RoutingSettingsTests` unchanged, sentinel flows through the existing file)*
- [ ] Linux, TUN-default: a domain with a local rule resolves → its IPs exit directly (route table shows the /32 bypass; egress IP is this machine's), all other traffic still via mesh; removing the rule or TTL expiry restores tunnel routing for those IPs. *(manual — user's Linux machine at deploy time; command shape pinned by `LinuxLocalExitCommandTests`, decision logic + retry/TTL removal by `LocalExitRouterTests`)*
- [ ] Linux, LOCAL-default: at session start unmapped traffic exits direct with no global default-via-TUN installed; a domain with a real-gateway rule goes through that gateway once observed; switching the default back to a mesh node re-installs the global tunnel live — no reconnect in either direction. *(manual — same as above; both directions covered by `LocalExitRouterTests.Picking_Local_Live_Switches…` / `A_Real_Pick_Suppresses…`)*
- [x] A shared/CDN IP mapped from both local and mesh domains follows today's pick precedence (first matching rule in file order, else default) with refcounting preventing premature route removal. *(LocalExitRouterTests.First_Matching_Rule_Wins_Across_An_Ips_Several_Domains + ExitRoutingPolicyTests.FirstRuleMatch_*; an IP leaves the wanted set only when its LAST live name expires — An_Expired_Mapping_Removes_Its_Route_Again)*
- [x] Disconnect / crash recovery leaves zero dynamic rules behind; `cleanup-routing` is idempotent over a crashed run. *(LocalExitRouterTests.Dispose_Removes_Everything… + CleanupLeftovers_* incl. corrupt-file and no-op cases; wired into both platforms' CleanupRouting before the global flush)*
- [x] On unsupported platforms the Local option is disabled + explained and saving it is rejected (no silent no-op). *(`platform.localExit/localExitReason` in /api/state; UI shows a DISABLED entry with the reason tooltip + an explanatory status line for stale picks; Engine logs its full-tunnel fallback at connect instead of failing silently)*
- [x] Full test suite green, including new builder/lifecycle tests. *(538/538: 16 LocalExitRouterTests + LinuxLocalExitCommandTests(3) + MacNetConfig host-route builders(2) + FirstRuleMatch cases(2))*

## Approach

1. **Sentinel.** Constant `Gateway.Local = "local"` in the policy layer; accept it in `RoutingSettings` validation and profile save (`PreferredExitNodeId`). The field is an unvalidated string end-to-end (desktop `Engine.cs:25`, Android `ProfileStore.cs:41`) and `PickExitPeer` already tolerates unknown ids by falling through to first-available gateway — so the sentinel degrades safely even before this feature lands. Nuance: that fall-through must NOT be relied on as local semantics (it would leak traffic via an arbitrary mesh node); LOCAL-default mode is enforced in kernel routing instead, and any packet reaching MeshNode unmapped there is a route-install race artifact for which today's fallback stays acceptable.
2. **Map events.** Expose change callbacks from `IpDomainMap` (add/update in `Record`, removals in `Sweep`) so the Engine can maintain a refcounted classification of live IPs by effective gateway (`local` vs node id) without polling.
3. **Platform surface.** New `IClientPlatform` method(s) for dynamic destination routes — Linux impl in `NetConfig` (pure command builders + tests, mirroring `DnsRedirectCommandsTests`), macOS impl in `MacNetConfig` using the captured physical gateway / utun overlay IP; Windows throws by name.
4. **Session routing mode.** At connect and on default-boundary crossing: choose TUN-default vs LOCAL-default install (the latter = today's full-tunnel setup MINUS the global tunnel rule, plus dynamic into-/32s). Reuse the existing live re-apply path so no reconnect is needed; `localSubnets` handling stays as-is in both modes.
5. **UI/CLI.** Fixed "Local" entry in both selects + capability flag from `/api/routing` (or state) for unsupported platforms; CLI parity per repo convention.
6. **Teardown/cleanup.** Flush dynamic rules on disconnect, profile switch and crash recovery (`CleanupRouting`).

## Risks & Open Questions

- **Semantics to confirm:** picking Local as the default means ALL unmapped traffic exits this machine's own internet — the mesh then carries only overlay + explicitly-routed domains. This inverts "every connection is full tunnel" (a deliberately removed setting). It follows logically from "local exit node selected", but it is a behavior shift worth an explicit user sign-off before implementation starts.
- CDN/shared IP precedence: first-match-in-file-order wins, consistent with today's pick path — document in the knowledge base; alternative (local always loses/wins) rejected as surprising.
- DNS churn: a stale /32 lingers until its TTL expires → transient routing of an already-dead address direct/tunnel is harmless; new addresses get routes on next observation. Accepted, same semantics as the map itself.
- macOS physical-gateway staleness across interface changes — same risk class as the existing server escape route (accepted there).
- First-connect burst: many names resolve at once → debounce/coalesce kernel calls or `ip` storms; cap concurrent rule operations.
- Interaction with [LAN Access Through Exit Node](features/exit-node-lan-access.md): its destination-aware selection also touches pick precedence — the local sentinel must not disturb that path (it never matches an advertised peer, so it falls through to default today).
