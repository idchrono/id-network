---
type: Guide
title: Testing the suite — load invariance, timing machinery and gate-run attribution
description: 'The suite''s load contract: every timing-sensitive test passes under parallel load — the TimingBudget/Wait outcome waits and their measured load floor, the TimingGuard source guard, the engine-shared/engine-session collection lanes over the process-wide statics, load-verify.sh as the busy-loop load harness, the documented flake classes, and the gate-run attribution handling for a transient full-suite failure.'
tags: [testing, load-invariance, flakiness, guide]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-29T17:55:29+05:00 }
---

# Testing the suite

## Purpose

The .NET suite is ten per-product test projects under `tests/` — one per product project — sharing one baseline
(`tests/Directory.Build.props`) and the shared test sources of [tests/Testing](../../tests/Testing/),
Compile-linked into the projects that use them (plain sources, never a helper assembly). This guide is the
suite's load contract: the load-invariance expectation every timing-sensitive test carries, the outcome machinery
behind it, the collection lanes that serialize the process-wide statics, the load harness that proves the
contract under contention, the flake classes a transient failure is attributed to, and the gate-run attribution
handling that keeps a future run from re-litigating a settled cause. Classify a change to the suite before
editing: [change risk](change-risk.md).

## The load-invariance expectation

The gate is `dotnet test IdNet.slnx -c Release` — the whole suite, all ten projects, collections running in
parallel up to the host's core count. The parallelism is host-adaptive (there is no compile-time cap; the cap
tracks the host, and a low-inotify host is bounded via `xunit.runner.json`'s `maxParallelThreads` if one ever
joins the fleet) — what makes an uncapped run safe is the suite's load tolerance, not a ceiling. The expectation
the gate encodes: **every timing-sensitive test passes under parallel load.** A member that passes only in
isolation is a defect of the suite, not of the host: the full-suite run is the loaded regime the suite must
survive, and a rotating failure set erodes the gate to noise and hides real regressions.

Under that regime a full-suite storm is measurable, and three facts shape every timing assertion:

- **Thread-pool stalls.** The product's own timers and continuations — rekey admission and its ok, connection
  close waits, register-timeout conversions, redial ladders, heartbeat and cadence loops, drain continuations —
  ride the runner's thread pool. A storm stalls a continuation in the observed stall class (16–26 s), so any
  budget tighter than the stall class misreads a stall as a failure: a timeout, an `OperationCanceledException`
  firing mid-chain, or an accepted outcome read as a refusal.
- **Kernel UDP tail-drops.** UDP has no flow control: both directions' member→server datagrams share the
  server's one UDP socket buffer (measured 212992 B ≈ 130 near-MTU datagrams). A loaded run starves the read
  loops for even a second and the kernel drops the excess silently — the losses land inside a loose tolerance
  and no pacing checkpoint ever sees them.
- **Process-wide statics.** The AppLog ring (500 lines, plus its stderr mirror of Info+ lines), the shared
  `Console`, the `ConfigPaths` override and the unobserved-task hook are process-wide: parallel classes leak
  lines into each other's diff windows, roll a line out before a wait's first poll, or race an override swap
  against a read.

## The timing machinery

### Outcome waits — `TimingBudget` + `Wait`

Every timing wait rides one policy ([tests/Testing](../../tests/Testing/)): `TimingBudget` says WHAT a ceiling
is a multiple of — a ratio of a product interval (the mirrored constants: the control heartbeat's 15 s ping
interval, the 20 s keepalive interval, the 8 s handshake retry window, the server's 30 s first-frame bound and
45 s presence timeout) plus the `LoadFloor` slack — and `Wait` is the one wait helper: `UntilAsync` polls an
outcome to its ceiling, `SettleAsync` holds one across a window (failing fast the moment it breaks), and the
typed `UntilAsync<T>` waits for a produced value. The condition is the outcome ("the relay is ready", "the
member is gone"); the budget only bounds how long a real defect may take to surface. `LoadFloor` is the one
number tuned by measurement (the stalls [load-verify.sh](../../scripts/tests/load-verify.sh) reports under
busy-loop load); it stays at 2 s because the widen is not unconditionally safe — a `SettleAsync` window that a
product/test TTL bounds from above breaks once the floor pushes the window past that TTL — so a timing flake is
fixed at its cause (a call-site budget, a liveness knob, a collection lane), never by raising the floor.

A budget's margin carries the storm's measured stall class, and a test's cancellation token outlasts every wait
below it — a loaded box must not cancel a test mid-chain. The wait stays outcome-based in all of it: a fixed
delay decides when the test looks, and an outcome decides whether it passed.

### The source guard — `TimingGuardTests`

The suite's regression guard over the rebuild: `TimingGuardTests` scans the whole `tests/` tree (via
`TestSourceScanner`) and fails on the two shapes that produced the load-induced flakes — a fixed-amount
`Thread.Sleep`/`Task.Delay(<literal>)` sitting right before an assertion, and a literal amount inside a sampling
loop. A `Task.Delay` that is a documented "margin beat" (a justification comment carrying the phrase on the
delay's own line or the line above) is the only whitelist. The guard is paired with planted-violation tests —
the defect shapes assembled at runtime as strings — pinning that the scan actually catches them.

### Collection lanes

The process-wide statics are serialized by named xUnit collections, and the lane a class rides is pinned by a
structural guard (`EngineSessionCollectionTests` recomputes each class's lane from its static-state signals):

- **`engine-shared`** — every class that touches a process-wide client static: the AppLog surface (ring
  reads/counts, the level switch, the unobserved-task hook the host installs), the `ConfigPaths` override, the
  shared `Console`, the Windows ACL / `ServiceRuntime` seams. xUnit allows one collection per class, and these
  states are transitively connected, so the lane holds the whole connected component.
- **`engine-session`** — the engine-only lane: classes that run a real Engine/DesktopApp session but share no
  process-wide static.
- **no collection** — a class that neither shares a static nor runs a session.

Two rules keep the lanes honest: a collection NAME with no other members does not serialize anything (a lane
member left behind in a retired name runs in parallel with the very swappers it was meant to serialize), and a
class that swaps a static it does not own belongs in the lane that serializes the swappers. When a test asserts
on a process-wide surface the lane cannot fully quiet, the assertion is made storm-proof at the diff: a T0
capture (`AppLog.Last()` before the wait, OR'd into the ring diff) against ring rolls, a marker-filtered spin
(our line, not any line) against foreign hook faults, a stderr-mirror filter against foreign Info lines, and a
log/journal search scoped to a baseline taken AT the event (match any attempt number — the outage's own scope).

## The load harness — `scripts/tests/load-verify.sh`

The harness that proves the contract under contention: it burns CPU with N busy-loop spinners (default one per
core, matching and exceeding the gate's share of an 8-core runner) and runs the timing families repeatedly,
failing if any run flakes. It is NOT hermetic and NOT part of `run-all.sh` — it runs the real suite under real
load, so CI invokes it only where a load-determinism gate is wanted.

```bash
bash scripts/tests/load-verify.sh [runs] [busy-loops]   # defaults: 5 runs, one burner per core
```

Environment overrides: `LOAD_VERIFY_RUNS`, `LOAD_VERIFY_BUSY`, `LOAD_VERIFY_FILTER` (the `dotnet test
--filter`; defaults to the six rebuilt timing families — HeartbeatClock, BackupService, ControlLinkLossOverlay,
DesiredConnectionSupervisor, EngineConnectFailure, MeshLiveness) and `LOAD_VERIFY_PROJECTS` (the space-separated
test projects; defaults to the three those families live in — a flake outside them is verified by naming its
project). It prints PASS/FAIL per run and exits non-zero when any run fails.

## Flake classes and gate-run attribution

A full-suite run can still surface a transient member — the tail is longer than any one pass exhausts. The
handling keeps those transients attributed instead of load-bearing: reproduce, attribute to a class, harden in
the class's shape, and never re-litigate a settled cause.

### Attribution workflow

1. A full-suite run fails on a timing-sensitive member → re-run the member in isolation (and its project).
2. It fails in isolation too → a real defect, not a load flake: attribute and fix it as one. The load handling
   does not apply.
3. It passes in isolation → load-induced. Reproduce under controlled load when the mechanism is not obvious
   (`LOAD_VERIFY_FILTER`/`LOAD_VERIFY_PROJECTS` naming the member).
4. Attribute the member to a root-cause class below. A member matching a documented class is attributed to that
   class and hardened in the class's fix shape — a settled class is not re-litigated.
5. A member outside every documented class → attribute it anew (mechanism, evidence, fix shape), and if its
   mechanism is new, add the class here so the next run recognizes it.
6. A class whose mechanism is product-side (a drop channel) → report it with instrumentation evidence; do not
   fix it test-side. The member stays attributed as pre-existing.
7. The gate is green at three consecutive fully-green `dotnet test IdNet.slnx -c Release` runs. A documented
   product-side member that breaks a streak is recorded as attributed-pre-existing, not silently dropped and
   not fixed test-side.

The settled decisions the handling protects: the gate command stays the whole-suite parallel run (it is not
serialized and its parallelism is not reduced — that masks load sensitivity instead of fixing it); the suite
keeps its test set (no test is removed, skipped or quarantined — that hides regressions); no assertion is
weakened to make a run green; `LoadFloor` stays at its measured 2 s (flakes are fixed at their cause); and
transient attribution is interim handling, not an end state — the end state is load-invariance, the gate green
without attribution.

### Documented classes

| Class | How it presents | Fix shape |
|---|---|---|
| Storm-stalled thread-pool continuation | The product timer/continuation a wait polls (rekey ok, close wait, register-timeout conversion, redial ladder, heartbeat/cadence loop, drain continuation) stalls in the 16–26 s class and holds the outcome past a tight budget; the cts fires mid-chain and the failure reads as a timeout/OCE, not the assertion. A per-attempt window narrower than the storm's delivery latency consumes the outcome in the NEXT attempt (index mismatch) and silently drops it. | Budgets carry the stall class with margin; the cts outlasts every wait; waits stay outcome-based; per-attempt windows wider than the delivery-latency class; a marker accepted from ANY attempt (a marker surfacing IS the claim). Sequential work whose server-side span would sum storm-stalled latencies runs concurrently (`Task.WhenAll`). |
| Process-wide statics across parallel classes | Foreign lines leak into an AppLog-ring diff window or the stderr mirror; the 500-line ring rolls a line out before the wait's first poll; a concurrent `ConfigPaths` override swap races a state-file read (`DirectoryNotFoundException`); an unobserved-task spin ends on a foreign fault. | The `engine-shared` lane serializes every class touching the static; T0 `AppLog.Last()` capture OR'd into the ring diff; marker-filtered spin; stderr-mirror filter; search scoped to a baseline taken AT the event. |
| Ephemeral-port reserve→bind race | The OS-assigned port is taken between the TCP reservation and the UDP bind (or an `HttpListener` bind): "Address already in use" under parallel sockets. | Bounded re-reservation retry (a fresh port per collision, capped so a genuinely exhausted range cannot loop); the original error shape still surfaces after the bound. |
| Kernel UDP tail-drop | Both directions share the server's one UDP socket buffer (~213 KB ≈ 130 datagrams); a loaded run starves the read loops and the kernel silently tail-drops the excess inside tolerance; open-loop pacing pushes into a ~3-frame buffer; a quiet-wall-clock drain misses late frames behind a lagging writer. The server's rekey admission budget (sized for the production 5-min cadence) refuses a deliberate fast-cadence rekey. | Closed-loop pacing riding the relayed counter; lag tolerance sized to the kernel buffer (worst-case pile-up < buffer); exhaustive drain (no wall-clock quiet assumption); the `floodGuard` fixture seam sizes the admission budget to the test's cadence (every assertion stands; the budget has its own dedicated tests). |
| Post-outcome counter increment | The counter increments AFTER the observable outcome (the relay count after the loopback delivery; the frame counter after the send's await), so a one-shot read catches the stale pre-increment value. | Outcome-based wait for the counter's increment (`>=` the expected value), then the exact-value assertion; the baseline read scoped to before the first increment lands. |
| Wall-clock window assuming on-time pacing | A presence/keepalive window, a cadence window or a deadline ε assumes the product's pacing runs on time; a storm-starved loop misses a tick inside the window, or an honest stall outlasts the reaper/presence knob and the server legitimately evicts or stales the honest member. | Windows widened to the stall class with the defect catches kept (the reaper still sweeps, the ping-stop still evicts, the deadline still fires); a separate hard backstop (a longer wait/timeout) remains the regression detector, so a raised bound is a near-deadline sanity check, not the detector; a fixed wall-time assumption becomes a wait-for-outcome (the second row, the completed handshake). |
| Product-side drop channel | The product honestly drops frames under storm (a transient data-link-down window that drops-and-counts by design, or contention-stalled delivery): the absolute no-loss claim fails with the control plane healthy to the end, and busy-loop repro is negative (storm-specific). | Reported with instrumentation evidence; NOT fixed test-side — no honest test-side hardening preserves an absolute claim against a product drop channel. The member stays attributed as pre-existing. |

## Running

```bash
dotnet test tests/IdNet.Core.Tests -c Release   # one project
dotnet test IdNet.slnx -c Release               # the whole suite
bash scripts/tests/load-verify.sh               # the timing families under busy-loop load
```

The CI matrix is unchanged: one job per test project, fanned into the `verify` aggregator.