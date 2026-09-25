---
type: feature
status: completed
created: 2026-09-25
---

# Client Exit-Node Selection

## Status: Completed (2026-09-25 — f639c64, 83338ba)

## Summary

Allow any IdNet.Client to advertise itself as an exit-node (`--exit-node` already exists) and let other full-tunnel clients choose which exit-node to route traffic through — with runtime switching (no reconnect required) and DNS routed through the selected exit-node. The server acts purely as a relay; no protocol changes needed beyond adding a preferred-gateway field to control messages.

## Context

The infrastructure for client-as-exit-node is ~90% complete:
- `Register.Gateway` / `PeerEntry.Gateway` wire fields exist (`src/IdNet.Core/Control.cs`)
- `ExitNode.SetupNat()` is shared between server and client (`src/IdNet.Core/ExitNode.cs`)
- CLI flag `--exit-node` works on the client (`src/IdNet.Client/Program.cs:104`)
- `MeshNode._gateways` tracks multiple gateways (`src/IdNet.Core/MeshNode.cs:151`)
- Server broadcasts gateway flags via `PeerJoined` (`src/IdNet.Core/CoordinationServer.cs:336`)

**Gaps:**
1. `PickExitPeer()` picks the first gateway seen and sticks with it — no selection mechanism (`MeshNode.cs:390-395`)
2. `_gatewayNodeId` is never cleared when a gateway leaves (`MeshNode.cs:275-303`)
3. DNS endpoint resolution picks `FirstOrDefault(gateway)` — not tied to chosen exit-node (`DnsController.cs:74`)
4. No UI for selecting among multiple exit-nodes in the client web UI
5. No runtime switching — changing exit-node requires reconnect

## Scope

**Included:**
- Preferred gateway selection in `MeshNode.Options` and `ConnectParams`
- Runtime gateway switch via new control message or API call (no reconnect)
- Per-client DNS routing through the selected exit-node
- Client web UI dropdown listing available exit-nodes with live status
- Fix `_gatewayNodeId` stale anchor bug on gateway departure
- Android support for consuming (not advertising) exit-node selection

**Excluded:**
- Exit-node advertisement from Android/iOS clients (Linux only due to NAT)
- Multi-hop exit-node chaining
- Exit-node health checking / automatic failover (future work)
- Server-side exit-node (existing `--exit-node` on server remains unchanged)

## Acceptance Criteria

- [x] A client started with `--exit-node` registers as a gateway and appears in other clients' peer lists with `Gateway=true`
- [x] A full-tunnel client can specify a preferred exit-node by nodeIdHex at connect time
- [x] A full-tunnel client can switch exit-node at runtime without reconnecting
- [x] When a preferred exit-node is selected, all internet-bound traffic (including DNS) routes through it
- [x] When the selected exit-node goes offline, traffic falls back to another available gateway (or drops if none)
- [x] The client web UI shows a list of available exit-nodes and allows selecting one
- [x] The `_gatewayNodeId` stale anchor bug is fixed: when a gateway leaves, the anchor updates to a surviving gateway or clears
- [x] Existing single-gateway behavior is preserved when no preference is set

## Approach

### Phase 1: Core — MeshNode gateway selection + runtime switch

1. Add `PreferredGatewayNodeId: string?` to `MeshNode.Options`
2. Rewrite `PickExitPeer()`: preferred → anchor → any → null
3. Fix stale anchor: in `PeerLeft` handler, if departed peer == `_gatewayNodeId`, pick next from `_gateways` or clear
4. Add public method `SetPreferredGateway(string? nodeIdHex)` that updates preference and triggers immediate re-evaluation of routing (no reconnect)
5. Expose `AvailableGateways` property (snapshot of `_gateways`) for UI consumption

### Phase 2: Control plane — runtime switch message

6. Add `SelectGateway` control message (client → server, optional acknowledgment) so the server can update per-client DNS endpoint
7. In `CoordinationServer`, track per-client preferred gateway; use it in DNS endpoint resolution instead of `FirstOrDefault`
8. Push updated `DnsPolicy` to the specific client when their preferred gateway changes

### Phase 3: Client integration

9. Add `PreferredExitNodeId: string?` to `ConnectParams` in `Engine.cs`
10. Wire `SetPreferredGateway()` into Engine's session management
11. Add REST endpoint in client web API: `GET /api/gateways` (list), `POST /api/gateway/select` (switch)
12. Update client web UI (`app.js`): dropdown of gateways with online/offline status, selection triggers POST
13. Persist last-selected gateway per profile in client config

### Phase 4: Android

14. Add gateway selection to `IdNet.Droid` connection settings UI (consume-only, no advertise)
15. Wire through Android's `Engine` equivalent

## Risks & Open Questions

- **DNS race on switch**: When switching exit-nodes at runtime, in-flight DNS queries may go to the old gateway. Acceptable transient inconsistency, or need to flush?
- **Per-client DNS tracking on server**: Currently `DnsPolicy` is broadcast per-network. Making it per-client increases server state and message volume. Alternative: embed the selected gateway's overlay IP in the client's local DNS config instead of server-pushed policy.
- **Gateway health**: No mechanism to detect a "zombie" gateway that is registered but not actually forwarding. Future work, but worth noting.
- **Backward compatibility**: Older clients without `SelectGateway` support will ignore the message. Older servers will reject unknown message types gracefully (existing behavior). Verify this.
