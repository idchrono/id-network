---
type: bug
status: draft
created: 2026-10-12
---

# Local mesh resolver answers NXDOMAIN for the node's own name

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

- [ ] On a connected desktop, resolving `<own-name>.<network>.idnet` through the local resolver returns this node's current overlay IP.
- [ ] The answer tracks re-registration: after reconnect with a reassigned overlay IP, the self record reflects the new address (no stale entry).
- [ ] Before registration completes there is no self answer to lie about — NXDOMAIN/forward as today; foreign peer resolution and all existing zone behavior unchanged.
- [ ] Unit test in the DnsServer/directory suite covering: hit on own name, miss before overlay IP exists, updated after simulated re-registration.

## Approach

1. `gitnexus impact` on `MeshDeviceDirectory.TryResolve` (and the Engine wiring) per AGENTS.md gate — expect LOW risk but confirm consumers first.
2. Extend `MeshDeviceDirectory` with an optional self-provider (`Func<(string Name, string? OverlayIp)?>`) consulted after a peers-miss; keep it null-default so server-side/other callers are byte-identical. Alternative considered: synthesize a fake MeshPeer into the list — rejected as it would leak "self" into peer-facing surfaces (UI lists, stats).
3. Wire at `Engine.cs:803`: name from connect params/profile hostname, overlay IP read live from the node's session state; pass through to both resolver construction sites if GatewayDns shares the seam.

## Risks & Open Questions

- If the server applied a collision suffix to this device's label, self-resolution uses the raw normalized label and may differ from what peers see — acceptable (documented), mirrors the existing caveat in `MeshDeviceDirectory`'s doc comment.
- Decide whether GatewayDns should also answer its own name: harmless and consistent; confirm it doesn't shadow the server authority for any client flow before enabling there too.
