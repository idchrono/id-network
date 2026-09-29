---
type: feature
status: completed
created: 2026-09-22
completed: 2026-09-23 (cc924cb)
---

# Chain Connection (Nested TUN)

## Status: Completed (2026-09-23 — cc924cb)

## Summary

Allow the desktop client to connect through a chain of two IdNet servers using nested TUN devices. The user composes a "chain" from existing profiles (each profile = one link), selects it, and clicks Connect. The client establishes the first tunnel (idnet0) to Server-A normally, then brings up a second tunnel (idnet1) to Server-B whose sockets are bound to idnet0. All application traffic exits through the last link. On any link failure the entire chain is torn down and reconnected from scratch. Proxy mode is removed entirely from the desktop client as part of this work; only split and full-tunnel modes remain.

## Context

- Current architecture: one MeshNode ↔ one server, single TUN (`idnet%d`), three egress modes (split / full-tunnel / proxy). No multi-hop concept exists anywhere in Core or Desktop. Proxy mode (`Socks5Proxy`, fwmark `0x4950`, `ProxyMode`/`ProxyPort` on Profile and ConnectParams) will be removed as part of this work.
- Key files: `Engine.cs` (Session lifecycle, TUN setup, routing), `ProfileStore.cs` (Profile model + persistence), `DesktopApp.cs` (orchestrator), `NetConfig.cs` (policy routing helpers in Core), `MeshNode.Options.ProtectSocket` (socket binding hook — already exists and is the key enabler), `Socks5Proxy.cs` (to be deleted).
- `ProtectSocket` callback on `MeshNode.Options` is designed exactly for binding sockets to a specific interface — this is how Android prevents tunnel loops today. For chain-link #2 we bind to `idnet0` instead of the physical NIC.
- Policy routing uses fwmark `0x4944` (full-tunnel) and `0x4950` (proxy). Proxy mark `0x4950` is freed by removing proxy mode; chain needs additional marks per hop.
- MTU currently hardcoded at 1400. Nested TUN adds ~40-80 bytes overhead per layer; chain MTU must be computed dynamically.
- Existing plans with potential overlap: Extended Mode (per-app routing via nftables marks) — chain routing must not conflict with its mark space.

## Scope

**Included:**
- New `ChainProfile` model: ordered list of 2 profile IDs + label, persisted in `profiles.json`.
- UI: chain creation/editing/deletion in the web UI, chain selection alongside regular profiles, Connect/Disconnect.
- `Engine` refactoring: support a stack of Sessions (currently single `_session`), sequential connect, cascading teardown.
- Per-hop fwmark allocation and policy routing tables so each link's traffic flows through the correct lower layer.
- Automatic MTU calculation for nested TUN (base 1400 minus per-layer overhead).
- DNS handling: local resolver runs only on the last link; intermediate links use their own mesh DNS internally.
- Stats aggregation across all links in the chain.
- State reporting: which link is connecting/connected/failed.
- Remove proxy mode entirely: delete `Socks5Proxy.cs`, remove `ProxyMode`/`ProxyPort` from `Profile` and `ConnectParams`, remove proxy routing setup from `Engine` and `NetConfig`, remove proxy-related UI elements and API endpoints, free fwmark `0x4950`.

**Excluded:**
- Chains longer than 2 links (future extension).
- Partial recovery on link failure (always full reconnect).
- Server-side changes (pure client feature).
- Android/macOS chain support (desktop-only for now).

## Acceptance Criteria

- [ ] User can create a chain of exactly 2 existing profiles via the web UI.
- [ ] Selecting a chain and clicking Connect brings up two TUN devices sequentially; application traffic exits through the second server.
- [ ] Disconnecting tears down both TUNs in reverse order; no orphaned interfaces or routes remain.
- [ ] If either link fails during connection or loses connectivity mid-session, the entire chain disconnects and attempts a full reconnect.
- [ ] Full-tunnel mode works correctly: all non-local traffic traverses the chain; LocalSubnets bypass both TUNs.
- [ ] Proxy mode is fully removed: `Socks5Proxy.cs` deleted, `ProxyMode`/`ProxyPort` fields gone from Profile and ConnectParams, no proxy routing logic remains, fwmark `0x4950` is freed.
- [ ] MTU is set correctly on both TUNs accounting for nesting overhead; no fragmentation issues under normal load.
- [ ] DNS resolution works through the chain (resolvers from the last link's profile).
- [ ] Stats (traffic, speed) aggregate both links and display correctly in the web UI.
- [ ] Regular (non-chain) profiles continue to work identically — no regressions.
- [ ] Chain config persists across restarts; corrupted chain entries degrade gracefully (skip + log).

## Approach

### 1. Data Model

Add `ChainProfile` to `ProfileStore.cs`:
```csharp
public sealed record ChainProfile(
    string Id,
    string Name,
    List<string> ProfileIds  // exactly 2, ordered: [hop0, hop1]
);
```
Extend `FileShape` to include `List<ChainProfile> Chains`. Migrate existing files (missing field → empty list).

### 2. Engine Refactoring

Replace single `Session? _session` with `List<Session> _chain` (ordered by hop index). New methods:
- `ConnectChainAsync(IReadOnlyList<ConnectParams> hops)` — sequential connect, each hop's ProtectSocket binds to previous hop's TUN name.
- `TeardownChainAsync()` — reverse-order teardown, idempotent.
- Single-hop `ConnectAsync` becomes a special case of `ConnectChainAsync` with one element.

Fwmark scheme: base `0x4944` + hop index (`0x4944` for hop 0, `0x4945` for hop 1). Each hop gets its own routing table.

### 3. Routing

For hop N > 0:
- Default route → dev `idnet{N-1}` (traffic flows through the lower TUN).
- Hop N's own sockets marked `0x4944 + N`, routed via `idnet{N-1}` table.
- Last hop's full-tunnel rules apply to application traffic (existing logic, adjusted mark).

LocalSubnets: installed once on the physical interface table, shared across all hops.

### 4. MTU

`ComputeChainMtu(int hopIndex)`: base 1400 - (hopIndex * 60). Clamp to minimum 1280 (IPv6 minimum MTU). Apply at TUN setup.

### 5. DNS

Only the last hop starts `DnsServer` + optional DoH. Intermediate hops rely on their mesh's built-in DNS for server resolution during handshake (already handled by MeshNode internally).

### 6. State & Events

`TunnelState` becomes per-chain: Idle → Connecting(hop N) → Connected. `StateChanged` fires on each transition. Web API extended with `/api/chain/*` endpoints mirroring `/api/profiles/*`.

### 7. Error Handling

Any link failure triggers `TeardownChainAsync()` followed by `ConnectChainAsync()` with exponential backoff (reuse existing MeshNode reconnect logic for individual hops, but cascade at the chain level). Max retries before giving up: configurable, default 3.

## Risks & Open Questions

- **Routing loop risk**: Incorrect fwmark/table setup could cause packets to loop between TUNs. Mitigation: integration test with LoopbackTun pair validating packet flow; explicit TTL/hop-limit check in routing rules.
- **Mark space collision with Extended Mode**: Extended Mode plan uses nftables process marks. Need to coordinate mark allocation. Current marks: `0x4944` (full-tunnel). Proxy mark `0x4950` freed by proxy removal. Chain adds `0x4945`. Reserve range `0x4944-0x494F` for chain/tunnel, confirm no overlap with Extended Mode's planned marks.
- **MTU path discovery**: Static MTU reduction may be too aggressive for some paths. Consider PMTUD or ICMP-based adjustment in a follow-up.
- **Teardown race**: If hop 0 dies while hop 1 is mid-write, the socket error must propagate cleanly. Need thorough testing of failure-at-each-stage scenarios.
- **Profile deletion while in a chain**: What happens if a user deletes a profile that's part of a saved chain? Options: prevent deletion, auto-remove from chain, mark chain as broken. Decision needed.
- **Performance overhead of nested kernel TUN forwarding**: Two passes through the kernel networking stack per packet. Acceptable for 2 hops but should be benchmarked before considering 3+ in the future.
