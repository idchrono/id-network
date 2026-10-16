---
type: feature
status: completed
created: 2026-10-16
updated: 2026-10-16
---

# Web UI: ping to the server (control-link RTT in StatusHero)

## Status: Completed (2026-10-16 — f9e4b66)

## Implementation Result

**Status:** completed · **Date:** 2026-10-16 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core: measure control-link RTT on heartbeat pongs | done | `MeshNode`: send-tick stamp after the `ControlPing` write, `ControlPong` arm records RTT into a 12-sample drop-oldest ring (send tick cleared on link loss + re-registration), public `ControlRttSample ControlRtt`, optional `Options.PingInterval` test knob; 2 new integration tests |
| 2 | Client plumbing: Engine.ControlRtt → StatsSnapshot.Ping | done | `Engine.ControlRttStatus`/`Engine.ControlRtt`, `StatsSnapshot.Ping` (last positional slot) + `SetPingSource`, wired in `DesktopApp`; StatsTests + DesktopWebApiTests extended |
| 3 | Web UI: HeroPing badge + vitest + ui-build | done | `StatsFrame.ping`, `HeroPing` tiny subscriber in StatusHero (`#hero-ping`, `42 ms · avg 45 ±3`, age tooltip), fakeServer + render-isolation + store tests; `static/index.html` regenerated via `scripts/ui-build.sh` |
| 4 | Knowledge-base update | done | `desktop-client.md` (stats-frame `ping?`, live sources, HeroPing bullet), `node-agent.md` (Heartbeat RTT bullet), `index.md`/`log.md` per the skill |

**Changed areas:** `IdNet.Core/Mesh` (measurement), `IdNet.Client.Core` (Engine/StatsStore/DesktopApp), `IdNet.Client.Core/Web` (types + StatusHero + tests + regenerated bundle), `tests/IdNet.Tests` (+4 tests), `knowledge-base/` (2 pages + index/log).
**Verification:** dotnet test 1021/1021 green (one ambient timing flake in `DnsCaptureIntegrationTests` failed once mid-run, passed on rerun and in isolation — pre-existing, unrelated); Web/ui vitest 130/130, `tsc --noEmit` + eslint clean; `detect-changes --scope all` risk "high" — the expected additive-only CRITICAL touchpoint `ControlSupervisorAsync`, no behavioural change (cadence/dead-link byte-identical).
**Manual checks remaining:**
- Live browser: badge visible in StatusHero while connected against a real server, `last · avg ±jitter` update at 1 Hz, hidden when idle.
- Commit pairing: `Web/static/index.html` must land in the same commit as the `Web/ui` change (the regeneration is done; the commit itself is the user's step).

Note: wire keys are `lastMs`/`avgMs`/`jitterMs`/`atUtc` (Web camelCase of `ControlRttStatus`), not the plan's shorthand `last`/`avg`/`jitter`.

---

## Summary

Show the round-trip time to the server in the desktop client's Web UI: a small badge in the connection StatusHero (`42 ms · avg 45 ±3 ms`) fed by the 1 Hz stats frame. The RTT is measured on the existing control-channel heartbeat — `ControlPing` → `ControlPong` on the TCP control link — with no protocol, server or liveness changes. Core computes the aggregates (last / average / jitter over a small ring of samples); the UI only renders them. Decided in a find-a-way exploration (2026-10-16); this plan is its decision record expanded.

## Context

- **What exists today.** The node heartbeats its control link: `MeshNode.ControlSupervisorAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:1421`) sends `ControlPing` when 15 s pass with no inbound frame (`PingInterval`, `:142`), treats the link dead after 60 s without any frame (`DeadLinkTimeout`, `:143`), and the `case ControlPong:` arm (`:1521`) currently does nothing but keep the liveness clock. The server answers a ping immediately (`CoordinationServer.cs:359-360`). `ControlPing` is an empty message — attribution is "the last ping sent". No RTT is measured anywhere today (no `Rtt`/`Latency` symbol in `IdNet.Core`).
- **Transport plumbing precedent.** Live per-second status already rides the 1 Hz stats frame as optional live-source fields: `Engine.DnsStatus` (`Engine.cs:347`) / `Engine.GwDnsStatus` are plugged into `StatsStore` via `SetDnsSource`/`SetGwDnsSource` (`DesktopApp.cs:76-77`) and appear as optional `StatsSnapshot` fields (`StatsStore.cs:39-46`) → `GET /api/stats` + the SSE `stats` event. The UI has the matching tiny-subscriber pattern: `HeroRates` (`StatusHero.tsx:10-18`) subscribes to a stats slice without re-rendering the hero itself (pinned by `render-isolation.test.tsx`).
- **UI build.** `src/IdNet.Client.Core/Web/ui` is a React/Vite SPA whose build output is committed as the embedded single file `Web/static/index.html`; any UI change ends with `scripts/ui-build.sh` and the regenerated static file committed together.
- **Impact analysis (GitNexus, upstream):** `MeshNode.ControlSupervisorAsync` is **CRITICAL** (9 dependents, 7 execution flows incl. Android `OnStartCommand`/`ReestablishLoopAsync`, desktop `Engine.PumpAsync`, server `EmbeddedExitNode.RunAsync`/`SelfNode.RunAsync`). Edits there must be purely additive measurement points — no control-flow change; `PingInterval`/`DeadLinkTimeout` semantics untouched.
- **Constraints from the decision record:** measurement only on heartbeat pongs (cadence unchanged: "15 s of silence"); during heavy traffic no ping is sent, so the badge shows the LAST known value (accepted); visible only while a session is live; placement is StatusHero only (StatisticsPage untouched).
- **No wire change:** `ping`/`pong` already exist in the control protocol (see `knowledge-base/core/PROTOCOL.md`); old servers interoperate unchanged. `MeshPeer` is not extended, so nothing else consumes a changed record.

## Scope

Included:
- `MeshNode`: RTT measurement on heartbeat pongs (send timestamp + `ControlPong` handler), a small sample ring, last/avg/jitter snapshot property.
- `Engine`: a `ControlRtt`-style live status property (null when idle), in the `DnsStatus` pattern.
- `StatsStore`/`DesktopApp`: `SetPingSource` + optional `Ping` field on `StatsSnapshot` → `GET /api/stats` + SSE `stats` frame.
- Web UI: `StatsFrame` type extension + a `HeroPing` tiny subscriber badge in StatusHero.
- Tests: integration test for RTT sampling, `StatsTests` for the wiring, vitest for the reducer/isolation; regenerated `Web/static/index.html`.
- Knowledge-base updates (`knowledge-base/clients/desktop-client.md`, `knowledge-base/core/node-agent.md`).

Excluded:
- Data-plane / per-gateway RTT (UDP keepalives get no reply; would need a protocol change) and per-peer RTT in the peers table.
- Any change to ping cadence, dead-link detection, or the wire protocol / server.
- ICMP ping, StatisticsPage display, historical charts of RTT.

## Acceptance Criteria

- [x] While a session is live, `GET /api/stats` and the SSE `stats` frame carry `ping` with `last`/`avg`/`jitter` (+ age or `atUtc`); it is null/absent when idle and before the first pong.
- [x] The measured RTT reflects the control-channel round trip; sampling cadence is exactly the existing heartbeat (pings still fire only after 15 s of silence; liveness behaviour byte-identical).
- [x] `avg` is the mean and `jitter` the mean absolute deviation of the last ~12 samples (~3 min); both null until at least 2 samples exist.
- [x] StatusHero renders the badge only while a session is live; a `stats` frame re-renders the ping badge but NOT the hero itself or any other page (render-isolation test keeps passing).
- [x] A ping write failure, link loss or reconnect never yields a bogus RTT: the outstanding send-timestamp is cleared on link loss, and the first pong after a reconnect is not attributed to the previous link.
- [x] All existing tests pass unchanged (incl. `IntegrationTests.Control_Ping_Gets_Pong_And_Silent_Member_Is_Evicted`, `StatsTests`, render-isolation).
- [ ] `scripts/ui-build.sh` regenerated `src/IdNet.Client.Core/Web/static/index.html` is committed together with the `Web/ui` source change. (Regeneration done; the pairing commit is the user's step.)
- [x] Knowledge-base updated (stats-frame field + StatusHero badge in `desktop-client.md`; measurement note in `node-agent.md`).

## Approach

Ordered steps, each small and independently verifiable:

1. **`src/IdNet.Core/Mesh/MeshNode.cs` — measure.** Add a private `long _pingSentTicks` (0 = none outstanding) and a lock-protected ring of the last 12 RTT samples (doubles, ms). In `ControlSupervisorAsync`:
   - after the successful heartbeat write (`await ControlWriteAsync(new ControlPing(), pingCts.Token)`, `:1443`) record `Volatile.Write(ref _pingSentTicks, now)`;
   - in the `case ControlPong:` arm (`:1521`) — if `_pingSentTicks != 0`, RTT = (now − sent)/10⁴ ms; push into the ring; clear `_pingSentTicks`.
   - Clear `_pingSentTicks` wherever the link is declared lost/re-established (`NoteLinkLost` path / after `ConnectAndRegisterAsync`) so a stale timestamp cannot poison the next link's first sample.
   - Expose a public snapshot record, e.g. `public sealed record ControlRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc)` + `public ControlRttSample? ControlRtt` (thread-safe read). `Avg` = ring mean, `Jitter` = ring MAD; nulls until ≥2 samples.
2. **`src/IdNet.Client.Core/Tunnel/Engine.cs` — expose.** `public Engine.ControlRttStatus? ControlRtt` mirroring `DnsStatus` (`:347`): read `_session` under `_gate`, return null when idle/torn down, else project `s.Node.ControlRtt`. Define `ControlRttStatus(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc)` (optional/defaulted fields, wire shape only grows).
3. **`src/IdNet.Client.Core/Storage/StatsStore.cs` + `App/DesktopApp.cs` — ride the stats frame.** Add optional `Engine.ControlRttStatus? Ping = null` to `StatsSnapshot` (last positional slot, same as `Dns`/`GatewayDns`), a `SetPingSource(Func<Engine.ControlRttStatus?>?)` and include it in `Snapshot()`; in `DesktopApp` wire `Stats.SetPingSource(() => Engine.ControlRtt)` next to `:76-77`. `GET /api/stats` and the SSE `stats` event pick it up with no endpoint changes.
4. **Web UI — types + badge.** `Web/ui/src/types.ts`: extend `StatsFrame` with `ping?: { last?: number|null; avg?: number|null; jitter?: number|null; atUtc?: string|null } | null`. `StatusHero.tsx`: add `HeroPing` — a tiny subscriber exactly like `HeroRates` (selects `x.stats?.session ? x.stats.ping : null` with `shallowEqual`), rendered in `hero-head` next to the rates as a mono badge `42 ms · avg 45 ±3`; `title` tooltip carries the sample age; renders nothing when idle/absent. Update `__tests__/fakeServer.ts` `/api/stats` shape.
5. **Tests.**
   - `tests/IdNet.Tests/IntegrationTests.cs`: extend the ping/pong test (or add one) — after a forced silence interval assert `node.ControlRtt` has a plausible positive `LastMs`; after ≥2 samples `Avg`/`Jitter` are non-null; after a link drop + reconnect no bogus sample appears.
   - `tests/IdNet.Tests/StatsTests.cs`: `SetPingSource` value surfaces in `Snapshot()`; null source → absent field.
   - vitest: reducer passes `ping` through untouched; extend `render-isolation.test.tsx` — a stats frame with `ping` re-renders the badge, not the hero (mirror the `HeroRates` case).
6. **Build + commit.** Run `scripts/ui-build.sh`; commit `Web/ui` changes together with the regenerated `static/index.html`. Gate with `detect_changes --scope all` before committing (AGENTS.md).

### Diagrams

Measurement (the ping→pong flow itself is unchanged; NEW marks the added observation points):

```mermaid
sequenceDiagram
    participant C as MeshNode (client)
    participant S as Server
    Note over C: idle 15 s → heartbeat (unchanged)
    C->>C: ControlWriteAsync(ControlPing) — NEW: _pingSentTicks = now
    C->>S: ping
    S-->>C: pong
    C->>C: case ControlPong — NEW: rtt = now − _pingSentTicks → ring
```

Data path to the badge (same shape as the existing dns/gwDns stats sources):

```mermaid
flowchart LR
    A[MeshNode ring<br/>last/avg/jitter] --> B[Engine.ControlRtt]
    B --> C[StatsStore.SetPingSource]
    C --> D["StatsSnapshot.Ping — 1 Hz"]
    D --> E["SSE stats + GET /api/stats"]
    E --> F[store: StatsFrame.ping]
    F --> G[HeroPing badge]
    classDef changed stroke-width:3px
    class A,B,C,D,G changed
```

## Alternatives Considered

- **Option B — aggregates in the UI store.** Core exposes only the last RTT (+age); the UI keeps a ring like `rateHistory` (`store.ts:39`) and computes avg/jitter. Lost: the average dies on every page reload and no non-UI consumer (Android) could reuse it; Core cost of the ring is ~30 lines.
- **Option C — separate measurement timer.** A parallel task pings every 15 s so `ControlSupervisorAsync` stays formally untouched. Lost: with pongs arriving every 15 s the heartbeat would essentially never fire anyway — the measurement ping *becomes* the heartbeat, but now from two code paths with an unresolvable pong-attribution race (`ControlPing` carries no nonce) and duplicated send logic. Same risk surface, more machinery.

## Risks & Open Questions

- **CRITICAL touchpoint (managed):** `ControlSupervisorAsync` is the liveness heart of every node (desktop, Android, server self-node). Mitigation: purely additive statements inside the existing ping/pong paths, zero change to intervals, backoff, read-loop structure or the dead-link check; the existing heartbeat/eviction integration test guards behaviour, extended with RTT assertions.
- **Staleness under traffic (accepted by decision):** with constant traffic no heartbeat fires, so the badge can show an old value. The tooltip shows the sample age; dimming/refresh-on-demand is deliberately out of scope.
- **Attribution:** `ControlPing` is empty, so a pong is attributed to the last sent ping. With a single 15 s cadence and RTT ≪ 15 s there is at most one outstanding ping; the send-tick reset on link loss covers the reconnect edge.
- Open questions: none.
