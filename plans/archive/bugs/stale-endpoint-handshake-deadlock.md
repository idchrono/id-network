---
type: bug
status: completed
created: 2026-10-12
updated: 2026-10-13
---

# Stale endpoint after peer restart deadlocks the handshake (no relay fallback, no refresh)

## Status: Completed (2026-10-13 — c47b411)

## Summary

When a member restarts, its public UDP endpoint changes (NAT rebind), but peers keep sending `HsInit` to the stale candidate forever: while any non-loopback candidate exists, `SendFrameAsync` never falls back to relay, and there is no path that propagates an updated endpoint outside of join snapshots. The result is a permanent blackhole — observed live 2026-10-12 on ubuntu-dev → desktop (`desktop left/joined` at 00:10; `HsInit -> …direct to candidate endpoint 178.72.83.173:37506` unanswered in a loop for 20+ minutes, peer stuck `online=false`, its web service unreachable). This is FM5 from the troubleshooting guide taken to its terminal form; today's only remedy is restarting one of the clients until it re-broadcasts via join.

## Context

- Client send-path (`src/IdNet.Core/Mesh/MeshNode.cs`):
  - `SendFrameAsync` (~:869) branch order: confirmed direct → candidate (when `_directSendsBypassTunnel && !ForceRelay && !LastRxViaRelay`) → relay. A stale-but-present candidate always wins; relay is unreachable for this peer until it empties or a frame arrives via relay first.
  - `FirstRoutableEndpoint` (~:897): most-recently-appended non-loopback entry — correct while appends happen, but nothing re-appends after the restart.
  - Handshake retry loop (~:815–832) logs "went unanswered — re-initiating" and resends through the same branch forever; `peer.Endpoints` is append-only with no expiry (FM5).
- Server (`src/IdNet.Core/Coordination/CoordinationServer.cs`) already holds a fresh view: `Member.ObservedUdp` updates from WhoAmI probes (~every 10 s) and from any relayed packet's source (:716), so **relay delivery reaches the restarted peer even when every peer-cached endpoint is stale** — it just never gets used.
- The refresh channel exists but has no producer: `PunchHint` (Control.cs:150) client handler appends endpoints and opportunistically handshakes (MeshNode.cs:1356), yet the only server-side emitter, `OnPunchRequest`, waits for a `PunchRequest` that no client ever sends.

## Scope

Included:
- Client: after N consecutive unanswered handshake attempts to candidates, dual-copy subsequent re-initiated `HsInit`s (direct candidate + relay copy) until the session is established or endpoints change underneath.
- Server: broadcast an endpoint-change notification by emitting a `PunchHint` from the member whose `ObservedUdp` changed (reusing the existing wire type and client handler), rate-limited to actual changes.

Excluded:
- Endpoint TTL/expiry inside `Peer.Endpoints` (dual-copy makes it unnecessary in v1; revisit if retry noise shows up).
- macOS per-socket tunnel exemption / FM4 semantics — untouched; dual-send must respect the existing `_directSendsBypassTunnel == false → relay-only` rule.
- New wire message types, server ACLs, discovery UX changes.

## Acceptance Criteria

- [x] Regression test (MeshConnectivityTests style): peer B restarts with a new UDP port while A holds only the stale endpoint; within one retry window after 2 unanswered attempts, an `HsInit` copy arrives at the server and is relayed to B's fresh observed endpoint — session establishes without either side re-registering.
- [x] Server test: changing a member's observed UDP source triggers exactly one `PunchHint` broadcast to same-network members; unchanged repeats trigger none.
- [x] Client applies a received `PunchHint` with the fresh port and its next direct send uses it (existing append + "most recent wins" logic).
- [x] No regression in hole-punching speed: first-attempt behavior is byte-identical to today (dual-copy only kicks in after N=2 failures); FM4 relay-only mode still never sends raw candidates.
- [ ] Live check on the current incident pair: with desktop restarted, `curl http://desktop.default.idnet:<port>` from ubuntu-dev succeeds without restarting either client; `[diag]` shows a "relay via server" HsInit line during recovery. *(manual — needs the deployed hosts)*

## Approach

1. Run `gitnexus impact { target: "SendFrameAsync", direction: "upstream" }` and on the handshake retry method before editing (AGENTS.md gate); record callers/risk in this plan. *(Done 2026-10-13: both CRITICAL — SendFrameAsync has 7 direct callers (`FlushQueueAsync`, `KeepaliveSweepAsync`, `OnData`, `OnHandshakeInit`, `OnPing`, `SendIpPacketAsync`, `StartHandshakeAsync`), 5 modules, 10 processes; StartHandshakeAsync: 2 direct callers + Engine/Droid supervisor flows. Constraint recorded in PROGRESS.md: changes strictly additive behind the N=2 threshold, no signature/behavior change on existing paths.)*
2. MeshNode: add a per-peer counter of consecutive unanswered re-initiations (reset on any authenticated frame from that peer, on `DirectEp` change, or when endpoints list changes). At count ≥ 2, the retry path sends m1 twice — candidate send plus an explicit relay copy to `_opt.ServerUdp` — via one small helper so both share sealing/diagnostics; log line e.g. "udp: HsInit -> <peer>: dual-send (candidate + relay) after N failures".
3. CoordinationServer: where `ObservedUdp` is assigned and actually changes (:716 path), fan out a `PunchHint { FromNodeIdHex, Endpoints = [observed] }` to all same-network members with live control connections — mirror the existing `OnPunchRequest` emission code; dedupe by "changed" so steady-state WhoAmI probes stay silent.
4. Tests per AC (in-memory network harness like the existing connectivity tests); keep both new tests hermetic (no real NAT).

## Risks & Open Questions

- Dual-copy doubles handshake datagrams for a peer that is genuinely offline — bounded by the retry backoff; acceptable, but confirm log volume on flaky links.
- `PunchHint` broadcast turns endpoint churn behind port-preserving-but-rarely-changing NATs into directory traffic; dedupe must compare canonical endpoints (IP+port) to avoid echo storms if a peer's source address oscillates between two mappings.
- Open: should the relay copy also be used for the very first HsInit when `LastRxViaRelay` is unknown and the candidate came from an old join snapshot? Deferred — N=2 keeps normal-path latency untouched; decide after field observation.

## Implementation Result

**Status:** completed · **Date:** 2026-10-13 · **Commit:** c47b411

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Client dual-copy handshake retry (MeshNode) | done | Per-peer `HandshakeRetryFailures` counter; at ≥2 the re-initiated HsInit sends raw candidate + relay copy via shared `SealDatagram`; resets on authenticated frame / DirectEp move / endpoint append. Test hooks: `HandshakeRetryWindow`, `AddTestEndpoint`. FM4 respected (`RawSendTarget == null`). |
| 2 | Server PunchHint fan-out (CoordinationServer) | done | `RecordObserved` emits exactly one same-network `PunchHint{FromNodeIdHex, Endpoints=[observed]}` when the endpoint changes from a previously KNOWN one; first observation rides PeerJoined only. Dedupe = existing in-lock comparison. |
| 3 | Regression tests (stale candidate + restart) | done | StaleEndpointRecoveryTests: blackhole-candidate recovery via relay copy with zero control churn (~0.4 s); full node recreation on a new UDP port resumes traffic, fresh endpoint is most-recent entry. |
| 4 | AC3 coverage: client applies server-emitted PunchHint | done | Spoofed WhoAmI changes B's observed source → A appends the fresh port and kicks an HsInit attempt with zero TUN writes (attribution to the hint handler). Added at orchestrator verification when the split under-covered plan AC3. |

**Changed areas:** `src/IdNet.Core/Mesh/MeshNode.cs` (+~75 lines, additive behind N=2 gate), `src/IdNet.Core/Coordination/CoordinationServer.cs` (RecordObserved fan-out only); new tests: StaleEndpointHandshakeTests, PunchHintFanoutTests, StaleEndpointRecoveryTests; knowledge-base node-agent.md + server/server.md + troubleshooting FM5 updated.
**Verification:** `dotnet test IdNet.Tests`: 890/890 green (baseline was 880); new tests re-run repeatedly without flakes (~0.4–1 s each). Impact gate: SendFrameAsync / StartHandshakeAsync CRITICAL hubs — no signature or pre-threshold behavior changed; RecordObserved HIGH — fan-out strictly additive after the lock.
**Deviations:** (a) PunchHint fires only on change-from-known, not first observation — required to keep 10 existing tests green (join-time hint kicks); restart recovery unaffected since join snapshot + PeerJoined rebroadcast carry the fresh port and dual-copy covers unreachable ones. (b) AC3's "next direct send uses it" is proven at loopback level via most-recent-wins append + immediate handshake kick; non-loopback spoofed sources can't bind in-proc — full NAT fidelity stays with manual check 5.
**Manual checks remaining:** live incident-pair curl (AC5) after deploy; observe dual-send log volume on flaky links (Risk 1).
