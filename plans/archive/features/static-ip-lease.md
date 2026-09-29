---
type: feature
status: completed
created: 2026-09-24
completed: 2026-09-24 (b6be180)
---

# Static IP Lease (Persistent IP Assignment)

## Status: Completed (2026-09-24 — b6be180)

## Summary

Persist overlay IP assignments in `clients.json` so that each client always receives the same mesh IP across server restarts and long disconnections. Currently IPs are allocated from an in-memory sequential counter (`CoordinationServer.Net.NextHost`) that resets on every restart, and the short-lived lease mechanism (`Leases`, 5-minute TTL) only survives within a single server session. This feature adds an `AssignedIp` field to `ClientEntry`/`Row` in `ClientStore`, making IP assignment durable and keyed by `nodeIdHex`.

## Context

- **Current allocation**: `CoordinationServer.AllocateIp()` (`CoordinationServer.cs:584-589`) increments `Net.NextHost` sequentially. On server restart the counter resets to 0 and all clients get different IPs.
- **Current lease**: `TakeLeaseLocked()` (`CoordinationServer.cs:441-446`) gives back the same IP if the client reconnects within 5 minutes. Lost on restart.
- **Storage**: `ClientStore` persists `clients.json` via atomic tmp+move (`ClientStore.cs:206-212`). The `Row` class has no IP field.
- **Identity**: Clients are identified by `nodeIdHex` (SHA-256 fingerprint of X25519 public key). No hardware MAC/device ID exists or is needed.
- **Subnet model**: Default network uses `100.64.0.0/16`, additional networks use `100.65.x.0/24` (`NetworkStore.cs:47-48`). `OverlaySubnet.IpAt(offset)` maps a host offset to an address.
- **IP reassignment handling**: Desktop client already watches for IP changes after re-registration (`Engine.cs:548-563`) and reconfigures the TUN — this stays as a safety net but should rarely trigger.

## Scope

**Included:**
- Add nullable `AssignedIp` field to `ClientStore.Row` and `ClientEntry`
- Persist assigned IP when a client first registers (server writes it back to `ClientStore`)
- On registration, prefer persisted IP over sequential allocation
- Initialize `Net.NextHost` past any already-assigned IPs to avoid collisions with new clients
- Validate persisted IPs fall within the network's subnet; ignore invalid ones
- Handle revocation: clear `AssignedIp` when a client is revoked so the IP can be reused

**Excluded:**
- Manual IP assignment via web UI (future enhancement)
- IP reservation without an active client record
- Migration tooling for existing deployments (first registration after upgrade simply assigns and persists a new IP)
- Hardware MAC / device fingerprint collection

## Acceptance Criteria

- [ ] After server restart, a previously-registered client receives the same overlay IP on re-registration
- [ ] A brand-new client gets an IP that does not collide with any persisted assignment
- [ ] Revoking a client frees its persisted IP for future reuse
- [ ] Invalid/stale persisted IPs (outside the current subnet) are silently skipped and a fresh IP is allocated instead
- [ ] Existing `clients.json` files without `AssignedIp` load without error (backward-compatible deserialization)
- [ ] The 5-minute in-memory lease still works for fast reconnects (no regression)
- [ ] All existing tests pass; new tests cover persistence, collision avoidance, and revocation cleanup

## Approach

1. **Extend data model** (`ClientStore.cs`):
   - Add `string? AssignedIp` to `Row` (nullable, default null for backward compat)
   - Add `string? AssignedIp` to `ClientEntry` record
   - Add `SetAssignedIp(string networkId, string nodeIdHex, string ip)` method — finds the row, sets the field, persists
   - Add `ClearAssignedIp(string networkId, string nodeIdHex)` — called on revocation

2. **Wire into registration** (`CoordinationServer.cs`):
   - Change `AddMemberLocked` to check `_clientLookup` for a persisted IP before falling through to `TakeLeaseLocked` → `AllocateIp`
   - After allocating a new IP (either fresh or from lease), call `SetAssignedIp` to persist it
   - Add a callback/delegate from `CoordinationServer` back to `ClientStore` for writing the IP (injected at construction, similar to `_clientLookup`)

3. **Initialize counter safely** (`CoordinationServer.cs`):
   - On startup, after loading networks, scan all clients with `AssignedIp` in each network's subnet
   - Set `Net.NextHost` to max(parsed host offsets) so new allocations start above existing assignments

4. **Revocation cleanup** (`ClientStore.cs`):
   - In `RevokeClient`, clear `AssignedIp` before persisting so the IP becomes available

5. **Validation**:
   - When reading a persisted IP, verify it parses and falls within the network's `OverlaySubnet`; treat as null otherwise

## Risks & Open Questions

- **Subnet change**: If an admin changes a network's subnet after IPs were assigned, all persisted IPs become invalid. The validation step handles this gracefully (falls back to fresh allocation), but clients will get new IPs. Acceptable for now.
- **Race on first registration**: Two servers sharing the same `clients.json` could assign the same IP. Not a concern today (single-server architecture), but worth noting.
- **Counter vs. free-list**: The sequential counter never recycles IPs from revoked clients within a running session (only on restart via the init scan). For small subnets this could exhaust addresses faster. Could add a free-list later if needed.
