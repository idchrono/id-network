# 01 — Inbound source-IP anti-spoofing in MeshNode

**Status:** done
**Depends on:** none
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach steps 0 and 1. First re-index GitNexus (`node .gitnexus/run.cjs analyze --index-only`) and run upstream `impact` on `OnData`, `TrafficStats`, `StatsStore` (repo `id-network`); report risk.

- NEW `src/IdNet.Core/Mesh/InboundSourcePolicy.cs`: `enum InboundSourceVerdict { Allow, DropSpoofedOverlay, DropForeignSource, DropUnknownPeer, DropMalformed }` and pure `static InboundSourceVerdict Evaluate(ReadOnlySpan<byte> packet, IPAddress? peerOverlayIp, bool peerIsGateway)` implementing the plan's table exactly (IPv4: src == peer overlay → Allow; other src in 100.64.0.0/10 → DropSpoofedOverlay for everyone incl. gateways; src outside overlay → Allow only for a gateway, else DropForeignSource; no peer overlay IP → DropUnknownPeer; length < 20 / bad IHL → DropMalformed; version 6 → Allow; other versions → DropMalformed). Reuse the existing overlay-space definition (`ExitNode.OverlaySpace` / `PortForwarder.IsOverlaySource`) — no third copy of the CIDR.
- `MeshNode.OnData` (`src/IdNet.Core/Mesh/MeshNode.cs` ~1185-1236): after the keepalive branch, before `AccountExitRx` / `TunPacketReceived` / `_tun.Write`, evaluate; on any Drop → `_stats.DropSpoofedSource()`, throttled Diag (≤ 1 per peer per 30 s, timestamp kept on `Peer`), return.
- `TrafficStats`: append field `DropSpoofedSource` + incrementer. Update `src/IdNet.Client.Core/Storage/StatsStore.cs` and any other consumer of the record (grep `DropUnroutable` across src, incl. Droid and web UI TS types) so old persisted snapshots without the field still load (default 0). Do not add UI rendering unless drop counters are already rendered somewhere — then add it alongside.

## Acceptance Criteria

- [ ] `InboundSourcePolicyTests` (tests/IdNet.Tests) cover every table cell + IPv6 + malformed/IHL cases; green.
- [ ] End-to-end test with in-process nodes: a packet whose inner src is a third node's overlay IP is not delivered and `DropSpoofedSource` == 1 (new test class or in `MeshConnectivityTests`); green. If the in-process harness cannot inject a raw spoofed packet without disproportionate scaffolding, document why and cover the `OnData` wiring through the narrowest seam available.
- [ ] Existing suites green: `MeshConnectivityTests`, `LanSubnetAccessTests`, `MeshAccessControlTests`, `MeshOnlyModeTests`, `MeshStatsTests` (and any exit-node/gateway tests).
- [ ] An old stats snapshot JSON without `DropSpoofedSource` deserializes (test).
- [ ] `dotnet build IdNet.slnx` succeeds with no new warnings; `dotnet format IdNet.slnx whitespace style --verify-no-changes` clean for touched files.

## Result

DONE (uncommitted).

**Impact (step 0).** `.gitnexus/run.cjs` does not exist in this worktree, so the re-index was skipped; impact ran on the
existing MCP index (repo `id-network`): `MeshNode.OnData` MEDIUM (1 direct caller, 71 transitive); `StatsStore` **HIGH**
(18 direct, 51 total — the change is an appended optional field, no signature change); `TrafficStats` LOW/0 callers
= unresolved, confirmed by grep (`new TrafficStats(` only in `TrafficCounters.Snapshot`, `StatsStore.Zero`, `StatsTests.Ts`).

**Changes**
- `src/IdNet.Core/Mesh/InboundSourcePolicy.cs` (new): `InboundSourceVerdict` + pure, allocation-free `Evaluate` implementing the plan table, plus `DescribeSource` for the Diag line.
- `src/IdNet.Core/Protocol/IpPacket.cs`: `IpV4.IsOverlaySpace(ReadOnlySpan<byte>)` overload; the `IPAddress` overload now delegates to it (still one copy of the /10 check, documented against `ExitNode.OverlaySpace`).
- `src/IdNet.Core/Mesh/MeshNode.cs`: `OnData` evaluates the policy after the keepalive branch, before `AccountExitRx`/`TunPacketReceived`/`_tun.Write`; on drop → `_stats.DropSpoofedSource()` + Diag throttled to 1 per peer per 30 s (`Peer.LastSpoofDiagUtc`, `SpoofDiagThrottle`).
- `src/IdNet.Core/Mesh/TrafficStats.cs`: appended `long DropSpoofedSource = 0` + counter/incrementer + snapshot.
- `src/IdNet.Client.Core/Storage/StatsStore.cs`: `StatsDrops` gains appended optional `SpoofedSource = 0`; session/cumulative deltas, clear, and load.
- `src/IdNet.Client.Core/Web/ui/src/pages/StatisticsPage.tsx`, `types.ts`: `spoofedSource` added to the existing "lost (local)" drop sum; `Web/static/index.html` regenerated (`npm ci --offline` from cache + `npm run build`, client UI only).
- Tests: new `InboundSourcePolicyTests` (every table cell, IPv6, truncated, IHL 0/4/15, options header, other versions, empty), new `MeshSourceSpoofingTests` (3 in-process e2e cases: third-node overlay spoof dropped + counter 1 + Diag; non-gateway foreign sources dropped, 3 counted / 1 log line; gateway internet reply delivered but gateway overlay spoof dropped), `StatsTests` (+old-snapshot load, +persisted roundtrip).
- Test fixtures: the synthetic `FakeIpv4`/`FakeTransport` helpers in 11 suites (Integration, MeshConnectivity, MeshStats, MeshAccessControl, StealthInterop, DnsCaptureIntegration, EmbeddedExitNode, LanSubnetAccess, StaleEndpointRecovery, ClientSplitIntegration, TcpTransportNode) took an optional `src` and every delivering call site now passes the sending node's overlay IP.

**Verification**
- `dotnet build IdNet.slnx --no-incremental` → 0 errors, 25 warnings (= baseline).
- `dotnet format IdNet.slnx whitespace --verify-no-changes --include <touched .cs>` and the same with `style` → exit 0 each.
- `dotnet test tests/IdNet.Tests` → 1177 passed, 7 failed: the 6 baseline failures + `DesiredConnectionSupervisorTests.The_Supervisor_Stays_Idle_...`, which fails with a fixed-port bind `SocketException` (access forbidden; Windows reserved ports). It does not touch this code, and which supervisor tests fail changes between runs (a filtered rerun failed a different set).
- Filtered: `InboundSourcePolicyTests|MeshSourceSpoofingTests|StatsTests` green; the named suites (MeshConnectivity, LanSubnetAccess, MeshAccessControl, MeshOnlyMode, MeshStats, EmbeddedExitNode except baseline Up_Path, Integration exit/gateway cases) green in the full run.
- Client UI: `npx vitest run` → 174/174 passed.

**Deviations**
- Plan said existing suites pass "unchanged". Not possible: their synthetic packets carried src `0.0.0.0`, which the specified table must drop (foreign source from a non-gateway; first run: 43 new failures). The helpers now stamp the sender's real overlay IP, as a real TUN does; the test assertions are untouched.
- `StatsStore.Load` now also restores `AccessBlocked` (it was persisted but never reloaded — the same line that restores the new field).
- GitNexus re-index skipped (`.gitnexus/run.cjs` missing); `detect_changes` not run because nothing is committed.
