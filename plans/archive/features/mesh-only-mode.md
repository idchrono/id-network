---
type: feature
status: completed
created: 2026-10-14
updated: 2026-10-14
---

# Mesh-only connection mode ("Full tunnel" checkbox)

## Status: Completed (2026-10-14 — f27bec5)

## Summary

Add a machine-wide "mesh only" connection mode to the desktop clients (Windows, Linux, macOS), expressed as a **"Full tunnel" checkbox** exactly like `IdNet.Client.Droid` (`MainActivity._fullTunnelCb`, `IdNetVpnService.cs:139`). When unchecked, connecting joins the network and makes peers reachable **only by their overlay IPs**, while touching nothing else on the host: no default route via TUN, no per-destination carve-in routes, no system DNS redirection. Everything that contradicts mesh-only (Exit Node panel, DNS card, exit rules/observation) is blocked in the UI and ignored by the engine.

## Context

Today every non-exit-node desktop connection full-tunnels: `Engine.cs:566` (`FullTunnel: !p.ExitNode`) plus a global default-via-TUN rule or local-exit base (PumpAsync, ~1182–1238), and in the doh DNS modes system DNS is redirected unconditionally. The closest existing state ("this device" + gateway mode) still runs `LocalExitRouter` carve-ins for rules/advertised subnets — not a zero-footprint guarantee. Android already implements exactly this: without full tunnel the VPN adds only the overlay-subnet route, skips LAN bypass (`IdNetVpnService.cs:221`) and never touches resolvers; toggling its checkbox just persists settings — effective at next connect (no auto-reconnect).

Precedent reused on desktop: exit-node sessions already run a zone-only resolver with no redirection ("system DNS unchanged", `Engine.cs:920`), and the routing-fallback path already keeps "the tunnel up mesh-only" when route setup fails (`WinNetConfig.cs:191`). The overlay-subnet-via-TUN route comes from `ConfigureInterface`, so peer reachability needs no platform routing calls at all — a true zero-footprint mode is simply *not calling* them.

## Scope

Included:
- Machine-wide persisted setting (routing.json) + `/api/routing` slot; default = full tunnel ON (upgrade-safe).
- Engine mesh-only branch for desktop platforms; `ConnectParams.MeshOnly`.
- Connection page checkbox that blocks the Exit Node panel and DNS card while OFF; Routing page exit-rules/observation controls disabled too.
- Connect-time rejection of mesh-only + exit-node role combination.

Excluded:
- Android (already has this via its own checkbox), CLI `up` flag, server/protocol changes, per-profile mode, live switching mid-session (`*.idnet` name resolution in mesh-only — by design names do not resolve; access is overlay-IP only).

## Acceptance Criteria

- [x] Connection page shows a "Full tunnel" checkbox next to Connect (label parity with Android: full tunnel = all traffic through the exit node); its state persists across client restarts via `~/.config/idnet/routing.json`.
- [x] With the box unchecked and a session connected: no default route / `/1` split / policy rule added, no local-exit routes, system DNS configuration byte-identical to before connect (no redirect chain/anchor/adapter override), internet + DNS work exactly as when disconnected.
- [x] Peers are reachable by overlay IP; `*.idnet` names do NOT resolve through the system resolver; a zone-only loopback resolver may run but nothing points at it.
- [x] While unchecked: Exit Node panel and DNS card (Connection page) plus exit-rules/observation controls (Routing page) are disabled with a hint that mesh only ignores them; engine ignores `ExitNodes.Default`, per-domain rules, observation wishes (`ObserveDns`), advertised-subnet carve-ins and provider routes regardless of stored values.
- [x] Mesh-only + exit-node role → connect refused with error "mesh only conflicts with the exit-node role"; nothing installed before refusal.
- [x] Status/summary line shows `mesh only` instead of `full tunnel`; stats frame reports the session's effective mode (a mid-session checkbox flip does not change what a live session displays until reconnect).
- [x] Toggling while connected changes NOTHING about the live session; hint says it applies at next connect (Android parity — Android persists and takes effect on next Connect, `MainActivity.cs:62–66`).
- [x] With the box checked, behavior is byte-for-byte today's (full tunnel / local base per gateway pick, DNS modes unchanged). Old routing.json files load as full-tunnel ON.

## Approach

1. **Storage — `src/IdNet.Client.Core/Storage/RoutingSettings.cs`**
   - New key `[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FullTunnel` on the file shape; public accessor reads missing/null as `true`; persist only when explicitly false (pre-feature files keep their exact old shape — same pattern as `ObserveDns`). Internal name for consumers: `MeshOnly => FullTunnel == false`.
   - Setter merges like `SetDns` per-slot ("present sets, absent keeps"); watcher hot-reloads memory but the value is applied at CONNECT time only (mirror the DnsMode wording).

2. **API — `src/IdNet.Client.Core/Web/RoutingEndpoints.cs`**
   - GET `/api/routing` gains `"fullTunnel": <bool>`; PUT accepts a tri-state `fullTunnel` slot (absent = keep, present replaces), validated before anything is written like the other 400-capable slots.

3. **Engine — `src/IdNet.Client.Core/Tunnel/Engine.cs`**
   - `ConnectParams`: add `bool MeshOnly = false`. Doc-comment: zero host footprint mode; peers reachable by overlay IP only.
   - Connect validation (`RequestConnect` path / top of connect): `MeshOnly && p.ExitNode` → error `"mesh only conflicts with the exit-node role"`, before any TUN/platform call.
   - PumpAsync routing block (~1182–1238): wrap — when `s.Params.MeshOnly`: skip both `_platform.SetupFullTunnel/SetupLocalExitBase`, do NOT create `DohProviderRoutes` or `LocalExitRouter`; log `"mesh only ON: no routes beyond <overlay>/<prefix> — internet and system DNS untouched"`. Teardown paths stay as-is (best-effort converge over nothing).
   - MeshNode options (~566): `FullTunnel: !p.ExitNode && !p.MeshOnly` → node skips SO_MARK loop-avoidance, :53 steering (`MeshNode.cs:575`) and direct sends bypass the TUN.
   - DNS matrix (`EnsureLocalDnsLocked`, 816–820): when `s.Params.MeshOnly` force `kind = ZoneOnly`, `observe = false`, `wantRedirect = false` regardless of `DnsMode`; no re-pin loop (skip `RepinLoopAsync`).
   - Status: expose the session's effective mode — add to status payload alongside `exitNode` (`DesktopApp.cs` ~147) and/or stats frame so the UI shows truth for a live session; connect log line prints "mesh only" instead of "full tunnel".

4. **Wiring — `src/IdNet.Client.Core/App/DesktopApp.cs`**
   - `RequestConnect(Profile)` (~420): pass `MeshOnly: Routing.MeshOnly`.

5. **UI — `src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx`, `RoutingPage.tsx`, `types.ts`, store (`client.ts`)**
   - Checkbox in the `.conn-row` under Connect, label "Full tunnel (all traffic through the exit node)"; value from routing settings (store field alongside `dnsMode`), saved via PUT `/api/routing { fullTunnel }`.
   - When unchecked: hide/disable `#gateway-panel` and `<DnsCard />` with a dim hint ("mesh only — internet, DNS and exit routing are untouched"); summary line shows "· mesh only" instead of "· full tunnel"; while connected but mode-pending (checkbox flipped mid-session) show the applied-at-next-connect note.
   - `RoutingPage.tsx`: disable the Exit nodes rules/groups/observation controls with the same hint when mesh-only is on.

6. **Tests**
   - `tests/IdNet.Tests/RoutingSettingsTests.cs`: default ON; false persists and true omits the key (file shape); hand-edit reload updates memory; per-slot PUT merge.
   - `DesktopWebApiTests`: `/api/routing` GET carries `fullTunnel`; present-sets / absent-keeps roundtrip.
   - Engine matrix tests (`ClientDnsModesTests` style, recording platform + real CoordinationServer): mesh-only connect → zero calls to SetupFullTunnel/SetupLocalExitBase/AddDirectRoute/DnsRedirect; MeshNode built with FullTunnel=false; resolver zone-only and NOT redirected even when stored DnsMode is direct-doh; exit rules present but no carve-in routes applied; `MeshOnly && ExitNode` refused.
   - Manual (per platform): connect mesh-only, verify before/after diff of routing tables + DNS config (`ip route`/`route -n get default`+scutil / Windows `Get-NetRoute`,`Get-DnsClientServerAddress`) is empty except the TUN interface and overlay-subnet route; peer ping by overlay IP works; WAN capture shows no client :53 or DoH from us.

```mermaid
flowchart LR
  subgraph Before[«today»]
    C1[Connect non-exit] --> B1{gateway pick}
    B1 -- real/auto --> FT["SetupFullTunnel: default via TUN"]
    B1 -- local --> LE["local base + LocalExitRouter carve-ins"]
    FT --> D1["DNS redirect in doh modes (always)"]
    LE --> D1
  end
  subgraph After[«mesh only = Full tunnel OFF»]
    C2[Connect NEW flag] --> M2["no platform routing calls at all<br/>NEW: overlay route from ConfigureInterface only"]
    M2 --> D2["zone-only resolver, no redirect,<br/>rules/observation ignored"]
  end
```

## Alternatives Considered

- **Sentinel `Gateway.None` in the exit-node dropdown (live-switchable)** — mode would live inside gateway selection and could not "block" it; live teardown of global rule + DNS redirection mid-session is the most fragile part of the DNS subsystem. Rejected by user decision ("отдельная настройка, блокирующая exit node и dns").
- **Connection-mode combobox (full / local-exit / mesh-only)** — duplicates the existing `"local"` gateway sentinel; requires reworking `ExitNodes.Default` storage + migration for no extra capability. Deferred until modes multiply.
- **Enum refactor of FullTunnel/ExitNode/sentinels** — clean model but touches every consumer across client and UI; overkill for v1 (natural later evolution).
- **"Recipe" documentation only ("this device" + gateway DNS mode)** — not strict: LocalExitRouter still carves rules/advertised-subnet routes, observation can redirect. Rejected by the zero-footprint requirement.

## Risks & Open Questions

- Decided during planning (recorded here so nobody re-asks): checkbox flip mid-session does NOT reconnect or change the live session — applies at next connect (Android parity); mesh-only + exit-node role is refused at connect; zone-only loopback resolver keeps running without redirection.
- `SessionInfo.FullTunnel` currently means "not an exit node" and feeds StatsStore rows (`StatsStore.cs:14,324`) — decide during implementation whether to reinterpret it (full-tunnel base only) or add a separate field; must not silently change historical stats semantics.
- Overlay-space collision with the host's LAN is unchanged from today (mesh-only actually reduces exposure); no new handling in scope.
- GitNexus index was 26 commits behind at planning time — re-run impact analysis on `Engine.ConnectCore/PumpAsync/EnsureLocalDnsLocked`, `RoutingSettings.Set*` and `RequestConnect` before editing, per AGENTS.md; gate every commit with `detect_changes`.

## Implementation Result

**Status:** completed · **Date:** 2026-10-14 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | RoutingSettings: FullTunnel/MeshOnly slot | done | `FullTunnel` key (persisted only when explicitly false), `MeshOnly` accessor, `SetFullTunnel`; both static writers preserve it; 5 new store tests |
| 2 | API: `fullTunnel` slot on /api/routing | done | GET carries `fullTunnel`; PUT tri-state (present sets / absent keeps / non-bool 400); roundtrip tests |
| 3 | Engine: `MeshOnly` connect mode | done | `ConnectParams.MeshOnly`; refusal before ANY platform call; routing block + provider routes + LocalExitRouter skipped; DNS matrix forced zone-only (effective mode gateway — no pin/re-pin/redirect); `Engine.MeshOnly`; `SessionInfo.MeshOnly` appended (FullTunnel semantics untouched); new `MeshOnlyModeTests` (5 scenarios) |
| 4 | Wiring + live-mode reporting | done | `RequestConnect` passes `Routing.MeshOnly`; `/api/state.meshOnly` (live session); `StatsSessionLive.MeshOnly` from SessionInfo; tests |
| 5 | UI: "Full tunnel" checkbox + gating | done | Android-parity checkbox in the conn-row; summary keys off `st.meshOnly`; Exit Node panel + DNS card hidden with hint; RoutingPage rules/groups/observation disabled (values kept); mode-pending note; embedded `static/index.html` regenerated |
| 6 | Knowledge-base update | done | New concept `features/exit-routing/mesh-only-mode.md`; 12 docs updated (routing-settings, client-dns-modes, dns-redirect, desktop/macos/windows clients, node-agent, mesh-access, index, log) |

**Changed areas:**
- `src/IdNet.Client.Core/Storage/` — RoutingSettings (fullTunnel slot), StatsStore (live-frame MeshOnly)
- `src/IdNet.Client.Core/Tunnel/Engine.cs` — connect-mode branch, refusal, DNS matrix, mode reporting
- `src/IdNet.Client.Core/Web/` — RoutingEndpoints, DesktopApp wiring/state, SPA (ConnectionPage, RoutingPage, store, types, App), regenerated embedded index.html
- `tests/IdNet.Tests/` — RoutingSettingsTests +5, MeshOnlyModeTests (new, 5), DesktopWebApiTests +2, StatsTests +1
- `knowledge-base/` — 12 updated + 1 new concept file

**Verification:** `dotnet build IdNet.slnx -c Release` 0 errors; `dotnet test` 958/958 green (baseline was 946; +12 new tests); UI `npm run build` clean (tsc + vite). `detect_changes(scope: all)`: complete — cumulative CRITICAL (RoutingSettings/Engine/StatsStore are central hubs reached from 81 symbols); every affected flow is covered by the green suite. GitNexus index was refreshed at run start (the plan's staleness note is resolved).

**Manual checks remaining:** per platform (Linux/Windows/macOS): connect mesh-only and diff routing tables + DNS config before/after (`ip route` / `route -n get default`+scutil / `Get-NetRoute`,`Get-DnsClientServerAddress`) — expect empty except the TUN interface + overlay-subnet route; peer ping by overlay IP; `*.idnet` does NOT resolve through the system resolver; WAN capture shows no client :53 or DoH from us.

**Decisions taken (risk #2 resolved):** `SessionInfo.FullTunnel` keeps its historical "not an exit node" meaning — the effective mode rides a NEW appended optional `MeshOnly` slot, so persisted stats semantics never shift.
