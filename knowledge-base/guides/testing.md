---
type: Guide
title: Testing the suite — load invariance, hang net, meaningfulness, seeded fuzz and gate-run attribution
description: 'How the ten per-product test projects stay honest under load and on time: xUnit v3 executables on the VSTest path, the uniform per-test hang net over the inner TimingBudget/Wait outcome waits, the load-invariance contract every timing-sensitive test carries (the storm''s thread-pool stall class, kernel UDP tail-drops, process-wide statics), the collection lanes and load harnesses that prove it, the meaningfulness rubric, the source guards, the test-support seams and their gate tests, the seeded fuzz harness over the wire-facing parsers, the documented flake classes and the gate-run attribution handling.'
tags: [testing, xunit, load-invariance, flakiness, fuzzing, quality, guide]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2027-01-02T01:01:32+05:00 }
---

# Testing the suite

## Purpose

The .NET suite is ten per-product test projects under `tests/` — one per product project — sharing one baseline
(`tests/Directory.Build.props`) and the shared test sources of [tests/Testing](../../tests/Testing/),
Compile-linked into the projects that use them (plain sources, never a helper assembly). This guide is the
suite's contract: the two timeout layers, the [meaningfulness rubric](../glossary.md) every test is judged
against, the source guards that keep both from regressing, the [seeded fuzz harness](#the-seeded-fuzz-harness)
that fuzzes the wire-facing parsers, and the load-invariance contract — the expectation
every timing-sensitive test carries under parallel load, the collection lanes that serialize the process-wide
statics, the load harnesses that prove the contract under contention, the flake classes a transient failure is
attributed to, and the gate-run attribution handling that keeps a future run from re-litigating a settled cause.
Classify a change to the suite before editing: [change risk](change-risk.md).

## Framework: xUnit v3 on the VSTest path

- `xunit.v3` (4.0.4) with the matching `xunit.runner.visualstudio` adapter (4.0.2 — the adapter pairs with the
  framework's 4.0.x line). Test projects are executables (`OutputType=Exe`): the v3 runner drives the test
  assembly, and its per-test timeout cancellation needs the runner's own execution model.
- `IsTestingPlatformApplication=false` keeps the suite on the VSTest path — `dotnet test`, TRX and coverlet,
  and the CI matrix (`dotnet test tests/<Project>.Tests -c Release`, one job per project, fanned into the
  `verify` aggregator).
- The build carries `NoWarn` for three v3 analyzer advisories:
  xUnit1051 (tests calling product methods that take a `CancellationToken` without forwarding
  `TestContext.Current.CancellationToken`), xUnit1069 (every Timeout-stamped test that does not reference the
  same token — the stamp is mechanical, and the timeout fires and fails the test with or without the
  reference), and xUnit1031 (the bounded `Task.WaitAll` timeouts of the torn-read concurrency test,
  deliberate). The suppressions keep the build's warning output at the baseline; the token forwarding they
  point at is not done by the stamp.

## Two timeout layers

The suite bounds a test's time at two layers, and the two do not conflict:

| Layer | Mechanism | Shape |
|---|---|---|
| Inner — outcome waits | `TimingBudget` + `Wait` | every ceiling is a ratio of a product interval (a mirrored constant naming the product member it mirrors) plus the measured `LoadFloor` slack — and, where the window spans two thread-pool-driven events, the measured `StallClass`; `Wait.UntilAsync` polls an outcome to its ceiling, `Wait.SettleAsync` holds one across a window |
| Outer — hang net | `TestTimeouts.DefaultMs` stamped as `Timeout` on every `[Fact]`/`[Theory]` | one uniform ceiling, 120 s; on expiry xUnit v3 cancels the test and fails it with `TestTimeoutException` — sync and async alike, parallel-safe |

### The hang net

`TestTimeouts.DefaultMs = 120_000` is the suite's single hang-detection ceiling — not a wait ceiling: a hung
test fails fast with `TestTimeoutException` (~2 min) instead of stalling its CI job to the 30-minute cap. The
rules:

- Every `[Fact]`/`[Theory]` carries `Timeout = TestTimeouts.DefaultMs`; the ceiling is uniform by design.
- A legitimately longer test gets a *named* `TestTimeouts` policy constant, never an ad-hoc literal —
  `Timeout = 5000` is a violation and `TestTimeoutGuardTests` fails on it.
- 120 s is ~2.85× the slowest observed test (~42 s), so it cannot cause false failures;
  re-measure only if the suite's slowest legitimate test grows, sanity-checked against the measured durations
  ([load-verify.sh](../../scripts/tests/load-verify.sh) and the TRX records).

The stamped shape:

```csharp
[Fact(Timeout = TestTimeouts.DefaultMs)]
public void A_Loud_Webhook_Without_Auth_Is_Rejected() { /* test body */ }

[Theory(Timeout = TestTimeouts.DefaultMs)]
[InlineData(1)]
public void Malformed_Frame_Is_Dropped(int kind) { /* test body */ }
```

### The inner outcome waits

`TimingBudget` is the wait policy every timing test rides, and `Wait` the one wait helper all timing tests use:
a ceiling says WHAT it is a multiple of — a ratio of a product interval (the mirrored constants: the control
heartbeat's 15 s ping interval, the 20 s keepalive interval, the 8 s handshake retry window, the server's 30 s
first-frame bound, the 45 s presence timeout and the control redial ladder's 1 s series start) plus measured
slack, and the slack is two numbers tuned by measurement instead of per test: `LoadFloor` (2 s — the worst-case
runner stall scripts/tests/load-verify.sh reports under busy-loop load) and `StallClass` (26 s — the top of the
observed 16–26 s thread-pool stall class a full-suite run's storm imposes, the slack a wall-clock window
spanning two thread-pool-driven events carries). `Wait.UntilAsync` polls an outcome to its ceiling,
`Wait.SettleAsync` holds one across a window (failing fast the moment it breaks), and the typed `UntilAsync<T>`
waits for a produced value; the condition is the outcome ("the relay is ready", "the member is gone"), and the
budget only bounds how long a real defect may take to surface. The two slack numbers stay apart on purpose:
raising `LoadFloor` is not unconditionally safe — a `SettleAsync` window that a product/test TTL bounds from
above breaks once the floor pushes the window past that TTL — so `StallClass` rides only the budgets that span
stalled continuations. Today they are the redial pacing family — `RedialGap(rung)`, the ceiling a wall-clock
gap between two failed redial attempts carries (the rung × the 1 s step + the stall class + the floor), and
`RedialSeries(attempts)`, the span of a series of failed attempts: the sum of those gaps, each wait carrying
the shape of `RedialGap`, so the wait outlasts every gap it lets through — and the general shape
`BeatWithStall(beats)`: beats × the 20 ms sampling beat + the stall class + the floor, the ceiling a wall-clock
window spanning stalled thread-pool continuations carries, its beat part `Beat`'s generic fallback (the product
work the window waits for), the stall class the slack a full-suite storm imposes on the continuations bracketing
it. A timing flake is fixed at its cause (a call-site budget, a liveness knob, a collection lane), never by
raising the floor.

A budget's margin carries the storm's measured stall class, and a test's cancellation token outlasts every wait
below it — a loaded box must not cancel a test mid-chain. The wait stays outcome-based in all of it: a fixed
delay decides when the test looks, and an outcome decides whether it passed. `TimingGuardTests` bans the two
flake shapes the suite carries — a fixed-amount `Thread.Sleep`/`Task.Delay(<literal>)` sitting right before an
assertion, and a literal amount inside a sampling loop; a documented "margin beat" comment on a `Task.Delay`'s
own line or the line above is the only whitelist. The hang net does not replace this layer: the inner waits keep
the timing families honest under load, the hang net only catches a test that never finishes at all.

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

## Collection lanes

The process-wide statics are serialized by named xUnit collections, and the lane a class rides is pinned by a
structural guard (`EngineSessionCollectionTests` recomputes each class's lane from its static-state signals):

- **`engine-shared`** — every class that touches a process-wide client static: the AppLog surface (ring
  reads/counts, the level switch, the unobserved-task hook the host installs), the `ConfigPaths` override, the
  shared `Console`, the Windows ACL / `ServiceRuntime` seams. xUnit allows one collection per class, and these
  states are transitively connected, so the lane holds the whole connected component. **It also holds the journal
  EMITTERS** — see the emission rule below.
- **`engine-session`** — the engine-only lane: classes that run a real Engine/DesktopApp session but share no
  process-wide static **and whose engine emits no line a shared-lane reader orders**.
- **no collection** — a class that neither shares a static nor runs a session.

Three rules keep the lanes honest: a collection NAME with no other members does not serialize anything (a lane
member left behind in a collection name no other class uses runs in parallel with the very swappers it was meant to serialize), a
class that swaps a static it does not own belongs in the lane that serializes the swappers, and **a class whose
engine WRITES lines another class's test asserts on belongs in the lane that serializes the reader** — the
guard's static-state signals see USE, not EMISSION, so an emitter left in `engine-session` runs in parallel with
a reader and, under load, its lines land inside the reader's window and break its ordering claim. The named set
is `EngineSessionCollectionTests.LinkJournalEmitters` (the classes whose engine emits the control-link journal
lines — "control link lost (…) / control reconnect attempt #N failed — … / control link restored after …" — into
the shared AppLog ring, the exact lines `ReconnectFailureJournalTests` orders by first-match over the ring); each
rides `engine-shared` serialized with those readers, and the guard refuses a named emitter in `engine-session`.
A NEW emitter still needs naming there until emission becomes a detectable signal. When a test asserts
on a process-wide surface the lane cannot fully quiet, the assertion is made storm-proof at the diff: a T0
capture (`AppLog.Last()` before the wait, OR'd into the ring diff) against ring rolls, a marker-filtered spin
(our line, not any line) against foreign hook faults, a stderr-mirror filter against foreign Info lines, and a
log/journal search scoped to a baseline taken AT the event (match any attempt number — the outage's own scope).

## The meaningfulness rubric

Every test must actually assert something. The rubric's four categories:

1. **no-real-assertion** — the body asserts nothing: no `Assert.` call, no `Should` assertion, no `.Throws`
   expectation. A bare `Record.Exception` with no assertion on its result is not an assertion.
2. **tautology** — the test asserts what the code under test cannot but do, or restates its own setup.
3. **tests-mocks-not-product** — the test exercises a fake's or mock's behaviour instead of the product's.
4. **redundant coverage** — the same behaviour is already pinned elsewhere; the test adds churn, not signal.

Enforcement splits in two halves:

- The mechanical half (assertion presence) is guard-enforced: `TestMeaningfulnessGuardTests` fails on any test
  body without an assertion token. A test that asserts through a named helper instead carries a
  `// meaningfulness: …` justification comment on its attribute or signature line — the guard's whitelist; the
  comment names the helper that does the asserting.
- The judgment half (tautology, mock-not-product, redundancy) stays agent-assisted triage against the rubric —
  the guard cannot see it, and a human or agent reads the body.

No test is removed or weakened without a recorded reason — file, rubric category, rationale — and coverage of
real behaviour is preserved.

## Source guards

The suite's regression idiom: a **source guard** is a test that scans the suite's own sources for a defect shape
and fails on a violation. Each guard is paired with **planted-violation tests** — the defect shape assembled at
runtime as a string, so the guard's own file stays clean — pinning that the scan actually catches the shape.
Guards ride `TestSourceScanner` (`EnumerateTestSources`, `RepositoryRoot`, `StripComments`, `CommentOf`, and
`StripCommentsAndStrings` — one walk that strips comments *and* blanks string/char contents, parsing
interpolation holes through, so a fixture's braces or an `"Assert."` inside a string cannot skew the scan) and
are Compile-linked into every test project, so each assembly's run re-verifies the whole tree:

| Guard | Defect shape it fails on |
|---|---|
| `TimingGuardTests` | a fixed-amount delay before an assertion, or a literal amount inside a sampling loop |
| `TestPortsGuardTests` | constructing `DesktopApp`/`Engine` outside the ephemeral-port fixture helper |
| `TestProjectBoundaryGuard` | a test project referencing anything but its own product project, or `IdNet.Core`'s internals visible to any test project but its own pair |
| `TestTimeoutGuardTests` | a `[Fact]`/`[Theory]` without the hang net's policy timeout, or with an ad-hoc literal |
| `TestMeaningfulnessGuardTests` | a test body without an assertion and without a `// meaningfulness:` justification |

Writing a new guard: scan with `TestSourceScanner`, fail with the violation list in the assertion message, and
plant the violation in a companion test — a guard without its planted test is a scan nobody proved.

## Test support seams

Ownership puts a test where the code lives, but a few claims cannot relocate without weakening: the subject is
another project's code (an Engine-shaped fixture, an embedded server node), and the assertion needs an internal
hook of `IdNet.Core` that has no public observable. Those claims ride a **test-support seam**
([glossary](../glossary.md)) — a narrow PUBLIC guarded entry in the product assembly, one seam class per hook
group: `UpdateTestSupport` (the update feed's two hooks), `DohTestSupport` (DohClient's handler-injected ctor,
the Engine DNS-egress tests' injection point), `MeshNodeTestSupport` (the heartbeat/fragment reads),
`CoordinationServerTestSupport` (the accepted-connection count) and `PfAnchorTestSupport` (the pf temp-dir
read). The contract, in every seam:

- The internal hook stays internal; the public surface gains exactly the guarded entry, and the entry's body
  does only what the hook does — a factory wrapping the internal ctor, a pure read, a counting wrap.
- Every entry refuses, before its body runs, any caller whose first stack frame outside the seam class is not
  a `*.Tests` assembly — so the seam cannot become a runtime hole: a product assembly wiring it in fails loudly
  instead of silently standing a handler in for the provider or overriding a trust anchor.
- A test that wants the real behaviour rides the product's own public seams (a factory parameter, a public
  ctor), never the test-support class.

The refusal path is gate-tested (`TestSupportSeamGateTests` — a Reflection.Emit assembly deliberately not named
`*.Tests` calls every entry, and the gate throws before the body touches any argument), and the grant set the
seams replaced is pinned in both directions by `TestProjectBoundaryGuard`: `IdNet.Core`'s
`InternalsVisibleTo` set is exactly `{IdNet.Core.Tests}` — a re-grant, a new grant or a removal is a visible
red test rather than a silent csproj edit.

## The seeded fuzz harness

The wire-facing parsers take untrusted bytes, so the suite carries a seeded, in-repo fuzz harness over them —
`FuzzHarness` in [tests/Testing](../../tests/Testing/), Compile-linked together with its committed seed corpus
and per-target contracts (`FuzzWireTargets`) into `IdNet.Core.Tests` on the shared-sources pattern. No libFuzzer,
no new dependency: the seeded engine covers the input space a fuzzer would, and every failure stays an ordinary
xUnit test.

**Determinism first.** The committed seed plus the case index fully determine each mutant (a seeded `Random` —
never wall-clock, never thread-id), so a failure reproduces exactly from the seed alone — no run log, no corpus
file, no environment. `The_Sweep_Is_Deterministic_From_The_Committed_Seeds` pins it over the whole target set.

**The engine.** One case rotates through five mutation strategies (`MutationKind`): bit flips, truncations,
extensions, replacements and field swaps. Seeds up to 16 bytes get the exhaustive BitFlip and Truncate families
— every bit position flipped, every truncation length 0..n — so the default budget covers the whole bit-flip
and truncation space of a small seed; every other strategy, and every strategy over longer seeds, gets one
seeded random mutant per case.

**The contract per target.** Each entry point declares the exception set its contract permits; any other exception
type — or an invariant the target's own assertions break (`FuzzInvariantViolation`: `Wire.TryParse` surfacing an
undefined `UdpType`, the allocation-free `IpV4.TryFlow` allocating) — is a crash. The six targets
(`FuzzWireTargets`):

| Target | Entry points | Contract |
|---|---|---|
| wire | `Wire.TryParse` | never throws; never surfaces an undefined `UdpType` |
| control-framing | `ControlFraming.ReadAsync` / `.Deserialize` | `InvalidDataException` (the bad-length refusal) only; `Deserialize` never throws |
| data-link-framing | `DataLinkFraming.ReadAsync` / `.ReadOpeningAsync` / `.WriteAsync` | `InvalidDataException` on read, `ArgumentOutOfRangeException` on the write length gate; `ReadOpeningAsync` never throws |
| ipv4 | `UdpOverIpv4.TryParse` / `IpV4.TryFlow` | never throw; `TryFlow` stays allocation-free |
| dns | `DnsWire.TryParseQuery` / `.TryParseResponse` | never throw — a malformed datagram is a false return |
| handshake | `Handshake.Respond` / `.Complete` | `CryptographicFailure` only (the forged-input contract) |

The seeds are valid samples drawn from the existing goldens and vectors and the product's own builders — the
handshake from `HandshakeVectors`' house golden identity, the control frames from the message shapes
`ControlFrameGoldenTests` pins, the wire, DNS and UDP packets from `Wire.Encode`, `DnsWire.Build*` and
`UdpOverIpv4.Build` — while the data-link frames and the IPv4 flow packets are built by the test-side helpers in
`FuzzWireTargets`, which replicate those wire shapes rather than call a product builder — so every sweep starts
from real traffic shapes, not synthetic ones.

**Hangs and minimization.** Every case rides a `TimingBudget`-shaped per-case budget (100 poll beats plus the
load floor), and the hang verdict is outcome-based rather than wall-clock: a probe whose delegate started and
never finished is a hang-crash, while a probe the storm's pool starvation queued — never started within the
budget — is given the measured stall class plus the load floor to start and answer before a stall may read as a
hang, with the suite's 120 s [hang net](#the-hang-net) as the outer backstop. A crash minimizes — ddmin-shaped
remove/zero passes under a probe cap — and the failing test carries the minimized input; `Reproduce` re-runs it
to prove the minimal byte string is a repro, not a maybe. `Sweep` and `Reproduce` both take an optional
per-case budget override — unset, every wait rides the production `PerCaseBudget`, unchanged. The hang-shape
self-test rides a short one (200 ms), so the end-to-end Sweep→Minimize→`Reproduce` pin costs 836 ms instead of
a multi-second wait per hang probe; the short budget stays storm-safe because the stall-class grace rides the
harness rather than the call site.

**The case-count knob.** The default is 64 cases per target — small enough that the whole sweep family stays well
inside the suite gate (all 27 fuzz tests measured ~1 s at the default; the project's full run 1750/1750 in 1m41s
against the ~2 min/project gate). `IDNET_FUZZ_CASES` scales the per-target count for a deeper extended sweep,
deliberately out of the default gate (3000 cases measured 5 s); unset or unparseable falls back to the default —
a typo never crashes the suite.

**The suite around it** (`WireParserFuzzTests`, 27 tests): the six per-target mutation sweeps; two round-trip
theories (envelope and control framing — encode → parse → re-encode byte-identical over random valid samples); a
parser-totality theory over six crafted junk shapes through every entry point under its own contract at once — the
never-throwing ones plus the handshake's `CryptographicFailure`-only `Respond`/`Complete`; the DNS
label-bounds test (crafted names — an over-length label, a 200-label bomb, an embedded NUL, a compression-pointer
cycle, a lying ancount — never explode allocation or outstay the parse deadline, and parsed names and answers stay
bounded); and the self-tests that prove the guard guards: the planted-violation idiom (the [Source
guards](#source-guards) pairing) in both shapes — a planted `InvalidOperationException` parser goes red, a planted
hanging parser trips the hang branch — plus the shrink step in both crash shapes (the exception crash minimizes
to the 3-byte `DE AD 00` repro, re-confirmed by `Reproduce`; the hang crash rides the budget seam through the
full Sweep→Minimize→`Reproduce` chain, minimizing to its 1-byte trigger and re-hanging under the same budget),
the vacuous-run refusals (a target without a committed seed, or without a check, is a setup error — the harness
never runs vacuously) and the knob policy.

## The load harnesses

Two harnesses prove the contract under contention; neither is hermetic and neither is part of `run-all.sh` —
they run the real suite under real load, so CI invokes them only where a load-determinism gate is wanted.

**`scripts/tests/load-verify.sh`** burns CPU with N busy-loop spinners (default one per core, matching and
exceeding the gate's share of an 8-core runner) and runs the timing families repeatedly, failing if any run
flakes:

```bash
bash scripts/tests/load-verify.sh [runs] [busy-loops]   # defaults: 5 runs, one burner per core
```

Environment overrides: `LOAD_VERIFY_RUNS`, `LOAD_VERIFY_BUSY`, `LOAD_VERIFY_FILTER` (the `dotnet test
--filter`; defaults to the six rebuilt timing families — HeartbeatClock, BackupService, ControlLinkLossOverlay,
DesiredConnectionSupervisor, EngineConnectFailure, MeshLiveness) and `LOAD_VERIFY_PROJECTS` (the space-separated
test projects; defaults to the three those families live in — a flake outside them is verified by naming its
project). It prints PASS/FAIL per run and exits non-zero when any run fails.

**`scripts/tests/storm-verify.sh`** is the storm-shaped repro harness for the load-sensitive soaks (the
relayed-load repeated-rekey no-loss witness among them): the loss needs the full-suite storm shape — many
parallel test classes competing for one process's thread pool AND host CPU contention — which a busy-loop-only
repro does not reach. It builds the configured test project once, burns CPU with N busy-loop spinners (default
one per core) and runs the WHOLE project per iteration (default 3 runs — the no-loss acceptance is three
consecutive runs), so the soaks ride the same in-process parallelism they fail under in a full-suite run.
Per-run output lands under `.tmp/storm-verify/` (scratch, never committed); overrides: `STORM_VERIFY_RUNS`,
`STORM_VERIFY_BUSY`, `STORM_VERIFY_PROJECT`, `STORM_VERIFY_FILTER`. A failing run's tail carries both sides'
diag lines, so the losing stage is named from the per-stage drop counters alone (the client's `stats:` heartbeat
and the server's `data-link:` diag line — [incident-log-analysis](incident-log-analysis.md)).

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
weakened to make a run green; `LoadFloor` stays at its measured 2 s and `StallClass` at the measured 26 s top of
the storm's stall class (flakes are fixed at their cause); and transient attribution is interim handling, not an
end state — the end state is load-invariance, the gate green without attribution.

### Documented classes

| Class | How it presents | Fix shape |
|---|---|---|
| Storm-stalled thread-pool continuation | The product timer/continuation a wait polls (rekey ok, close wait, register-timeout conversion, redial ladder, heartbeat/cadence loop, drain continuation, an unattended multi-stage pipeline of pure thread-pool stages) stalls in the 16–26 s class and holds the outcome past a tight budget; the cts fires mid-chain and the failure reads as a timeout/OCE, not the assertion. A one-shot output read catches a pre-delivery state because the storm stalled the delivery continuation between two output lines — the failure reads as the missing line, not a timeout. A per-attempt window narrower than the storm's delivery latency consumes the outcome in the NEXT attempt (index mismatch) and silently drops it. The same narrow per-attempt window can cut a stalled real exchange mid-chain instead: the walk falls through to the next provider, whose healthy outcome wins the assertion, so the failure reads as an answer-content mismatch, not a timeout — while the product's own transition stays correct (test timing, not a product race). A per-case budget narrower than the stall class misreads the storm's pool starvation as a hang in a harness's own classification: a probe the storm queued and never started outstays the budget, the starvation reads as a hang, and the minimize step riding that verdict shrinks the repro to an empty byte string — the failure reads as a minimized-input mismatch, not a hang. | Budgets carry the stall class with margin; the cts outlasts every wait; waits stay outcome-based; per-attempt windows wider than the delivery-latency class; a marker accepted from ANY attempt (a marker surfacing IS the claim). Sequential work whose server-side span would sum storm-stalled latencies runs concurrently (`Task.WhenAll`). |
| Process-wide statics across parallel classes | Foreign lines leak into an AppLog-ring diff window or the stderr mirror; the 500-line ring rolls a line out before the wait's first poll; a concurrent `ConfigPaths` override swap races a state-file read (`DirectoryNotFoundException`); an unobserved-task spin ends on a foreign fault. | The `engine-shared` lane serializes every class touching the static; T0 `AppLog.Last()` capture OR'd into the ring diff; marker-filtered spin; stderr-mirror filter; search scoped to a baseline taken AT the event. |
| Ephemeral-port reserve→bind race | The OS-assigned port is taken between the TCP reservation and the UDP bind (or an `HttpListener` bind): "Address already in use" under parallel sockets. | Bounded re-reservation retry (a fresh port per collision, capped so a genuinely exhausted range cannot loop); the original error shape still surfaces after the bound. |
| Kernel UDP tail-drop | Both directions share the server's one UDP socket buffer (~213 KB ≈ 130 datagrams); a loaded run starves the read loops and the kernel silently tail-drops the excess inside tolerance; open-loop pacing pushes into a ~3-frame buffer; a quiet-wall-clock drain misses late frames behind a lagging writer. The server's rekey admission budget (sized for the production 5-min cadence) refuses a deliberate fast-cadence rekey. | Closed-loop pacing riding the relayed counter; lag tolerance sized to the kernel buffer (worst-case pile-up < buffer); exhaustive drain (no wall-clock quiet assumption); the `floodGuard` fixture seam sizes the admission budget to the test's cadence (every assertion stands; the budget has its own dedicated tests). |
| Post-outcome counter increment | The counter increments AFTER the observable outcome (the relay count after the loopback delivery; the frame counter after the send's await), so a one-shot read catches the stale pre-increment value. | Outcome-based wait for the counter's increment (`>=` the expected value), then the exact-value assertion; the baseline read scoped to before the first increment lands. |
| Sync assert races a kicked async probe | A synchronous one-shot assert catches an async probe's post-outcome value fired by the immediately preceding call: the probe completes and moves the state before the synchronous read runs, so the assert reads the post-outcome value where it assumed the pre-outcome one. The inverse of the post-outcome counter increment — that class reads the stale pre-increment value after the outcome; this one reads the pre-outcome state the outcome has already passed. | Gate the async operation until the synchronous read runs — a controllable fake/handler holding the answer back on a signal the test releases — or drop the race and observe the transition outcome-based (wait for the post-outcome state, then assert). |
| Wall-clock window assuming on-time pacing | A presence/keepalive window, a cadence window, a deadline ε or a wall-clock growth window assumes the product's pacing runs on time; a storm-starved loop misses a tick inside the window, work riding inside the measured gaps inflates under storm and flattens a differential between two gap-pair sums, or an honest stall outlasts the reaper/presence knob and the server legitimately evicts or stales the honest member. | Windows widened to the stall class with the defect catches kept (the reaper still sweeps, the ping-stop still evicts, the deadline still fires); a separate hard backstop (a longer wait/timeout) remains the regression detector, so a raised bound is a near-deadline sanity check, not the detector — unless the widened window is itself the shape's detector (a growth differential a constant-gap pacer still fails), in which case it stays the detector and the defect catches ride as separate guards; a fixed wall-time assumption becomes a wait-for-outcome (the second row, the completed handshake). |
| Wall-clock day-boundary straddle | A fixture stamps a seeded row with a wall-clock-derived timestamp (`now − offset`) and the surface it asserts on windows from a day computed at request time (`DateTime.UtcNow.Date`): inside a UTC day's first `offset` seconds — or when midnight straddles between seed and query — the stamp falls on the previous day and the window legitimately excludes the row, so the assertion fails as a missing row with the product healthy, and re-runs outside that window pass. Not the on-time-pacing class — that one is the product's pacing inside a window; this is the fixture's own day arithmetic crossing a day boundary. The class's first instance: the logs-API dedup test's `now − 30 s` store seed against the default log view's request-time day window. | Stamp forward from the seeded day's start, never behind that day's start (the forward-stamp discipline — it keeps the fixture inside the request-time window; a `now − offset` stamp falls behind the day's start and lands on the previous day inside the day's first `offset` seconds); where seed→query can straddle midnight, re-run the seed+query sequence once against the new day — self-healing, and a once-logged line whose merge carries no window filter still appears exactly once after the day moves — and fail fast on a missing row with the day still held (a real regression, not a straddle). The residual straddle inside one pass spans the seed write plus the HTTP round-trip (millisecond-scale) and self-heals: it triggers the re-run, never a false failure. |
| Product-side drop channel | The product honestly drops frames under storm (a transient data-link-down window that drops-and-counts by design, or contention-stalled delivery): the absolute no-loss claim fails with the control plane healthy to the end, and busy-loop repro is negative (storm-specific). | Reported with instrumentation evidence; NOT fixed test-side — no honest test-side hardening preserves an absolute claim against a product drop channel. The member stays attributed as pre-existing. |

## Running

```bash
dotnet test tests/IdNet.Core.Tests -c Release   # one project
dotnet test IdNet.slnx -c Release               # the whole suite
IDNET_FUZZ_CASES=3000 dotnet test tests/IdNet.Core.Tests --filter WireParserFuzzTests   # the extended fuzz sweep (out of the gate)
bash scripts/tests/load-verify.sh               # the timing families under busy-loop load
bash scripts/tests/storm-verify.sh              # the whole project under storm load (busy-loop burners + full-suite parallelism)
```

The CI matrix runs one job per test project, fanned into the `verify` aggregator.