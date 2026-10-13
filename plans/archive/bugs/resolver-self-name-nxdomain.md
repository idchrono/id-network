---
type: bug
status: completed
created: 2026-10-12
updated: 2026-10-12
---

# Local mesh resolver answers NXDOMAIN for the node's own name

## Status: Completed (2026-10-12 — 3bbb68b (marked in 787456f))

## Summary

A desktop client cannot resolve `<own-name>.<network>.idnet` on its own machine: the local `*.idnet` zone is built exclusively from the live peer list, which never contains self. Observed 2026-10-12 on ubuntu-dev — browser attempts to open a locally served UI at `http://ubuntu-dev.default.idnet:14096/` produced repeated `dns: ubuntu-dev.default.idnet -> NXDOMAIN`, while foreign peer names resolved fine (`secondary-node.default.idnet → 100.64.0.3`). The service is reachable via `localhost` / overlay IP, so this is purely a zone-completeness gap; it also makes any self-referencing tooling (health checks, copy-paste of one's own mesh URL) fail confusingly.

## Context

- Zone source: `MeshDeviceDirectory.TryResolve` (`src/IdNet.Core/Dns/MeshDeviceDirectory.cs`) walks only `_peers()` — the live directory from `Registered.Peers`; self is by definition absent, so its name falls through to NXDOMAIN (or upstream `.lan` guesses).
- Wiring points that build this zone: desktop local resolver at `src/IdNet.Client.Core/Tunnel/Engine.cs:803` (`new MeshDeviceDirectory(() => s.Node.GetPeers(), …)`) and the exit-node's mesh DNS service `GatewayDns` (`src/IdNet.Client.Core/Tunnel/GatewayDns.cs`, same pattern). Both share the gap.
- The node knows its own name (profile hostname, normalized like a peer label — see `MeshNode.cs:526` comment) and learns its overlay IP at registration; both are available where the directory is constructed/refreshed.

## Scope

Included: self answers in the client-side zone (`<own-name>.<network>.idnet → own overlay IP`) for the desktop local resolver, with `GatewayDns` following if it shares the construction seam.
Excluded: server-side DNS authority (it already knows all members), Android (no local resolver — its phone resolves via the gateway's service which has the full directory), collision-suffix visibility (a client cannot know a suffix the server added to its own label; same documented limitation as today).

## Acceptance Criteria

- [x] On a connected desktop, resolving `<own-name>.<network>.idnet` through the local resolver returns this node's current overlay IP. (Engine e2e test `ClientDnsModesTests.Local_Zone_Answers_Own_Name_From_Live_Session_State`, oracle = server authority)
- [x] The answer tracks re-registration: after reconnect with a reassigned overlay IP, the self record reflects the new address (no stale entry). (live provider read at query time; `GatewayDnsComponentTests.Answers_Own_Name_From_The_Live_Self_Provider` demonstrates tracking without rebuild/rebind)
- [x] Before registration completes there is no self answer to lie about — NXDOMAIN/forward as today; foreign peer resolution and all existing zone behavior unchanged. (NXDOMAIN-before-registration asserted in the gateway component test; unknown-name NXDOMAIN + foreign REFUSED in the e2e; full suite green otherwise)
- [x] Unit test in the DnsServer/directory suite covering: hit on own name, miss before overlay IP exists, updated after simulated re-registration. (+4 tests in `MeshDeviceDirectoryTests`)

## Approach

1. `gitnexus impact` on `MeshDeviceDirectory.TryResolve` (and the Engine wiring) per AGENTS.md gate — expect LOW risk but confirm consumers first.
2. Extend `MeshDeviceDirectory` with an optional self-provider (`Func<(string Name, string? OverlayIp)?>`) consulted after a peers-miss; keep it null-default so server-side/other callers are byte-identical. Alternative considered: synthesize a fake MeshPeer into the list — rejected as it would leak "self" into peer-facing surfaces (UI lists, stats).
3. Wire at `Engine.cs:803`: name from connect params/profile hostname, overlay IP read live from the node's session state; pass through to both resolver construction sites if GatewayDns shares the seam.

## Risks & Open Questions

- If the server applied a collision suffix to this device's label, self-resolution uses the raw normalized label and may differ from what peers see — acceptable (documented), mirrors the existing caveat in `MeshDeviceDirectory`'s doc comment.
- Decide whether GatewayDns should also answer its own name: **decided — included.** It shares the construction seam (both directories are built in Engine from `s.Node`), and zone queries (`*.idnet`) never reach upstream or server authority — DnsServer answers zone names locally, NXDOMAIN on miss; only non-zone names forward. So answering the gateway's own name cannot shadow any existing client flow; today that one name is just an NXDOMAIN there too (asserted in `GatewayDnsComponentTests`).

## Implementation Result

**Status:** completed · **Date:** 2026-10-12 · **Commit:** `3bbb68b` (+ plan mark `787456f`)

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core self answer in MeshDeviceDirectory (+ MeshNode registration name) | done | Optional live `self` provider on `MeshDeviceDirectory` (consulted only after the peer loop misses, same normalization; null-default keeps existing callers byte-identical); new public `MeshNode.RegisteredName` as single source of truth for the Register hostname; +4 unit tests in the directory suite |
| 2 | Wire the self provider into Engine local resolver + GatewayDns (e2e tests) | done | Live session lambdas at both construction sites (`Engine.cs:803`, `~1057`); optional trailing `self` param on BOTH `GatewayDns` ctors passed through per bind; new Engine e2e test vs server authority + gateway component test incl. live reassignment tracking without rebuild |

**Changed areas:** IdNet.Core — `Dns/MeshDeviceDirectory.cs`, `Mesh/MeshNode.cs`; IdNet.Client.Core — `Tunnel/Engine.cs` (both wiring sites), `Tunnel/GatewayDns.cs` (ctor param + per-bind pass-through); tests — `MeshDeviceDirectoryTests.cs` (+4 unit), `ClientDnsModesTests.cs` (+1 e2e, `Connect` helper gained optional deviceName defaulting to null), `GatewayDohDnsTests.cs` (+1 component).

**Verification:** `dotnet build IdNet.slnx` 0 errors; full suite **879/880 green** — the single failure is pre-existing and unrelated (`DesktopWebApiTests.Index_And_Assets_Are_Served_From_The_Binary`, missing embedded web assets in this env, failing before any change); GitNexus `detect_changes(scope: all)` clean (no partial/truncated): changed symbols confined to these files, affected processes = DNS/session-lifecycle flows only. Pre-edit impact on the touched hub symbols flagged HIGH by interface-dispatch accounting; concrete consumers verified and the changes are additive/null-default.

**Manual checks remaining:** On a real connected desktop, open `http://<own-name>.<network>.idnet:<port>/` in a browser and confirm it resolves to this node's overlay IP (the original ubuntu-dev repro), including after reconnect with an reassigned overlay IP.
