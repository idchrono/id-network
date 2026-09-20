# Primary Exit as Relay/Gateway — Implementation Plan

## Concept

Client always sends all internet traffic **only** to primary exit. Primary exit decides whether to release the packet directly to the internet or forward it to a secondary exit-node. Client does not know about secondary and never connects to it directly.

---

## Phase 1: Protocol — Inner Routing Hint

**IdNet.Core/Control.cs**
- Add new frame type `UdpType.Relay` (or reuse existing data frame with header)
- Define inner header for relay packets: `[targetExitNameLen][targetExitName][originalIpPacket]`
- Secondary exit receives such packet, extracts originalIpPacket, releases to internet via its NAT

**Why:** Primary exit needs to know this packet is intended for another exit-node, not for itself. Without the hint it would release the packet to the internet directly.

---

## Phase 2: Server — Relay Policy Management

**IdNet.Server**

1. **Extend `RoutingPolicy`** (`IdNet.Core/RoutingPolicy.cs`)
   - Add field `RelayViaPrimary: bool` (or `GatewayMode: "direct" | "relay"`)
   - When `true`, client always sends to primary, and primary applies rules locally

2. **New logic on primary exit** (`IdNet.Core/MeshNode.cs` or new class `ExitRelay`)
   - On receiving a packet from client with inner routing hint:
     - Extract `targetExitName`
     - Find secondary exit in `_gateways`
     - If found and usable → re-encrypt/forward to secondary
     - If not → release itself (fallback)
   - On receiving a regular data packet from client (without hint):
     - Apply `RoutingPolicy` **on exit-node side** (DomainRouter + RuleMatch)
     - If rule points to another exit → wrap in relay frame and forward
     - Otherwise → release to internet via NAT

3. **Move DomainRouter to exit-node**
   - Currently `DomainRouter` runs on client in `OnTunPacketAsync`
   - Primary exit needs its own `DomainRouter` observing traffic **from clients** (decrypted packets before release)
   - Exit-node builds IP→domain map and applies `RoutingPolicy` to decide: release itself or relay to secondary

4. **Server configuration**
   - Web API: extend `PUT /api/networks/{id}/routing` to support relay mode
   - `NetworkStore`: store relay configuration
   - Broadcast `RoutingUpdated` already exists — clients receive new mode automatically

---

## Phase 3: Client — Simplify to Single-Exit

**IdNet.Core/MeshNode.cs**

1. **Modify `PickExitPeer`**
   - In relay mode: always return primary exit (ignore rules)
   - Client no longer calls `DomainRouter.ExitFor()` for exit selection
   - `DomainRouter` on client can be disabled in relay mode (resource savings)

2. **Packet marking for relay**
   - In `SendIpPacketAsync`: if policy = relay and packet is internet-bound → wrap in relay frame with target hint
   - Alternative: do **not** mark on client at all, let primary exit decide via DomainRouter. Then client just sends regular data frames to primary.

   **Recommendation:** No client-side marking is simpler. Client sends regular traffic to primary, primary decides. Fully matches "client doesn't know about secondary".

3. **Backward compatibility**
   - If `RoutingPolicy.RelayViaPrimary == false` (or field absent) → old behavior (direct PickExitPeer)
   - Old clients without relay support continue working as before

**IdNet.Desktop**
- Remove any client-side secondary exit selection logic (if present in UI)
- Display only primary exit in status
- Show relay mode in state API

**IdNet.Droid**
- Similarly: remove multi-exit UI, show only primary
- `IdNetVpnService`: no changes (MeshNode from Core handles everything)

**IdNet.Mac**
- Similarly: MacEngine/MacNetConfig unchanged in exit selection logic
- Only UI updates if multi-exit display exists

---

## Phase 4: Secondary Exit-Node — Receiving Relay Traffic

**IdNet.Core/MeshNode.cs (exit-node side)**

1. Handle incoming relay frames from primary:
   - Decrypt (shared key with primary or mesh PSK)
   - Extract inner IP packet
   - Release through own TUN/NAT (as regular exit traffic)

2. Return path:
   - Reply from internet → NAT reverse → TUN → MeshNode
   - MeshNode sees source = client from overlay (not mesh peer)
   - Wrap in relay-reply frame → send back to primary
   - Primary decrypts → delivers to client

3. Authorization:
   - Secondary accepts relay traffic only from known primary exits (by nodeId)
   - Rate limiting / accounting for relay traffic

---

## Phase 5: Testing

| Scenario | Expected Behavior |
|---|---|
| Relay-mode ON, traffic to `.ru` | Client → Primary → Secondary(.ru) → internet |
| Relay-mode ON, traffic to `.com` | Client → Primary → internet (directly) |
| Secondary down | Primary fallback: releases itself |
| Relay-mode OFF | Old behavior: client picks exit directly |
| Old client + new server | Works in direct mode (backward compat) |
| Return traffic via relay | Client ← Primary ← Secondary ← internet |

---

## Implementation Order

```
1. Control.cs        — relay frame format + RoutingPolicy extension
2. MeshNode.cs       — exit-side: receive relay, forward to internet, reply back
3. MeshNode.cs       — exit-side: DomainRouter on decrypted client traffic + policy decision
4. MeshNode.cs       — client-side: relay-mode → always pick primary, skip local DomainRouter
5. Server Program.cs — configure primary exit with relay capability
6. WebServer.cs      — API for relay mode toggle
7. Desktop/Droid/Mac — UI simplification (single exit display)
8. Tests             — relay flow, fallback, backward compat
```

---

## Risks

- **Double encryption**: client→primary (encrypted) + primary→secondary (re-encrypted). Overhead ~2x crypto. Optimization: primary forwards already-decrypted packet to secondary over protected mesh channel without re-Seal.
- **Latency**: additional hop through primary. Significant for geo-distributed exits.
- **Single point of failure**: primary exit becomes bottleneck. Need health-check + automatic primary failover.
- **Reply path complexity**: return traffic must correctly come back through primary, not directly from secondary to client (otherwise client sees packet from unknown peer).

---

## Progress Log

### Phase 1: Protocol — Relay Frame Format + RoutingPolicy Extension ✅ DONE

**Files changed:**
- `src/IdNet.Core/Wire.cs` — added `UdpType.Relay = 8` to the data-plane enum. Used for exit-to-exit forwarding of client traffic by the primary exit.
- `src/IdNet.Core/RoutingPolicy.cs` — added `RelayViaPrimary: bool` property (JSON-ignored when default/false for backward compat). When true, clients send all internet traffic to the default exit only; that exit applies rules server-side and relays matching traffic to secondary exits.

**Build:** ✅ All projects compile (0 errors).
**Tests:** ✅ 293/293 passed.

---

### Phase 2–4: MeshNode Relay Logic (Exit-Side + Client-Side) ✅ DONE

**Files changed:**
- `src/IdNet.Core/MeshNode.cs`:
  - **Client-side (`PickExitPeer`):** When `RelayViaPrimary == true`, always returns the default gateway peer (or first usable fallback). Skips per-domain rule matching entirely — client never connects to secondary exits directly.
  - **Client-side (`OnTunPacketAsync`):** Skips `DomainRouter.Observe()` in relay mode — DNS observation is now the primary exit's job.
  - **Exit-side (`OnData`):** After decrypting a client packet, if this node is a gateway with `RelayViaPrimary` policy active: observes DNS via local `DomainRouter`, checks routing rules, and if a secondary exit matches → calls `RelayToSecondaryAsync` instead of writing to TUN. Falls back to local TUN write if no rule matches or secondary is unavailable.
  - **Exit-side (`RelayToSecondaryAsync`):** Re-seals the original sealed frame with the secondary exit's session keys and sends as `UdpType.Relay`.
  - **Exit-side (`OnRelay`):** New handler for incoming `UdpType.Relay` frames. Decrypts the inner frame from the primary exit, writes the original IP packet to local TUN for NAT/internet release. Only accepts relay from known gateway peers.
  - **UDP receive loop:** Added `UdpType.Relay` dispatch to `OnRelay`.

**Build:** ✅ All projects compile (0 errors).
**Tests:** ✅ 293/293 passed.

---

### Phase 5–6: Server Configuration + Web API ✅ DONE

**Files changed:**
- `src/IdNet.Server/Web/WebServer.cs` — Updated the empty-policy clear condition in `PUT /api/networks/{id}/routing` to also check `RelayViaPrimary == false`. A policy with only `relayViaPrimary: true` (no rules, no default exit) is now valid and not treated as a clear operation.
- `src/IdNet.Server/Program.cs` — Updated `DescribePolicy()` to include `relay-via-primary` flag in console log output when active.

**No additional server-side code needed:** The existing infrastructure already handles everything:
- `NetworkStore.SetRouting()` persists `RelayViaPrimary` to `networks.json` via standard JSON serialization (camelCase property `relayViaPrimary`)
- `RoutingChanged` event fires → `CoordinationServer.UpdateRouting()` broadcasts `RoutingUpdated` to all connected members
- `Registered.Routing` delivers the policy at registration time including the new field
- Old clients ignore the unknown `relayViaPrimary` field (STJ default behavior) — backward compatible

**Build:** ✅ All projects compile (0 errors).
**Tests:** ✅ 293/293 passed.

---

### Phase 7: Desktop/Droid/Mac — UI Simplification ✅ DONE

**Files changed:**
- `src/IdNet.Desktop/DesktopApp.cs` — Added `relayViaPrimary` field to the `/api/state` routing object so the web UI can detect relay mode.
- `src/IdNet.Desktop/Web/static/app.js` — Updated `renderRouting()`:
  - In relay mode, only the default (primary) exit is shown in the exits table; secondary exits are hidden since the client never connects to them directly.
  - Routing summary text changes to "relay via primary: … applied server-side" when relay mode is active.
  - Rules are still displayed (they're applied server-side by the primary exit).

**No changes needed for Droid or Mac:**
- IdNet.Droid has no exit node listing or routing policy UI — purely connect/disconnect.
- IdNet.Mac has no exit routing section in its web UI at all.
- Both platforms use MeshNode from Core, which already handles relay mode transparently.

**Build:** ✅ All projects compile (0 errors).
**Tests:** ✅ 293/293 passed.

