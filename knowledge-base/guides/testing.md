---
type: Guide
title: Testing the suite — hang net, meaningfulness rubric and source guards
description: 'How the ten per-product test projects stay honest: xUnit v3 executables kept on the VSTest path, the uniform per-test hang net (TestTimeouts.DefaultMs) over the inner TimingBudget/Wait outcome waits, the meaningfulness rubric with its assertion guard and justification marker, and the source-guard idiom (planted-violation tests over TestSourceScanner).'
tags: [testing, xunit, quality, guide]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-29T22:25:00+05:00 }
---

# Testing the suite

## Purpose

The .NET suite is ten per-product test projects under `tests/` — one per product project — sharing one baseline
(`tests/Directory.Build.props`) and the shared test sources of [tests/Testing](../../tests/Testing/),
Compile-linked into the projects that use them (plain sources, never a helper assembly). This guide is the
suite's contract: the two timeout layers, the [meaningfulness rubric](../glossary.md) every test is judged
against, and the source guards that keep both from regressing. Classify a change to the suite before editing:
[change risk](change-risk.md).

## Framework: xUnit v3 on the VSTest path

- `xunit.v3` (4.0.4) with the matching `xunit.runner.visualstudio` adapter (4.0.2 — the adapter pairs with the
  framework's 4.0.x line). Test projects are executables (`OutputType=Exe`): the v3 runner drives the test
  assembly, and its per-test timeout cancellation needs the runner's own execution model.
- `IsTestingPlatformApplication=false` keeps the suite on the VSTest path — `dotnet test`, TRX and coverlet,
  and the CI matrix (`dotnet test tests/<Project>.Tests -c Release`, one job per project, fanned into the
  `verify` aggregator) are unchanged.
- The build carries `NoWarn` for three v3 analyzer advisories the mechanical migration must not rewrite:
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
| Inner — outcome waits | `TimingBudget` + `Wait` | every ceiling is a ratio of a product interval (a mirrored constant naming the product member it mirrors) plus the measured `LoadFloor` slack; `Wait.UntilAsync` polls an outcome to its ceiling, `Wait.SettleAsync` holds one across a window |
| Outer — hang net | `TestTimeouts.DefaultMs` stamped as `Timeout` on every `[Fact]`/`[Theory]` | one uniform ceiling, 120 s; on expiry xUnit v3 cancels the test and fails it with `TestTimeoutException` — sync and async alike, parallel-safe |

### The hang net

`TestTimeouts.DefaultMs = 120_000` is the suite's single hang-detection ceiling — not a wait ceiling: a hung
test fails fast with `TestTimeoutException` (~2 min) instead of stalling its CI job to the 30-minute cap. The
rules:

- Every `[Fact]`/`[Theory]` carries `Timeout = TestTimeouts.DefaultMs`; the ceiling is uniform by design.
- A legitimately longer test gets a *named* `TestTimeouts` policy constant, never an ad-hoc literal —
  `Timeout = 5000` is a violation and `TestTimeoutGuardTests` fails on it.
- 120 s is ~2.85× the slowest observed test (~42 s, measured post-migration), so it cannot cause false failures;
  re-measure only if the suite's slowest legitimate test grows, sanity-checked against the measured durations
  ([load-verify.sh](../../scripts/tests/load-verify.sh) and the TRX records).

The stamped shape:

```csharp
[Fact(Timeout = TestTimeouts.DefaultMs)]
public void A_Loud_Webhook_Without_Auth_Is_Rejected() { /* body unchanged */ }

[Theory(Timeout = TestTimeouts.DefaultMs)]
[InlineData(1)]
public void Malformed_Frame_Is_Dropped(int kind) { /* body unchanged */ }
```

### The inner outcome waits

`TimingBudget` is the wait policy every timing test rides, and `Wait` the one wait helper all timing tests use:
a ceiling says WHAT it is a multiple of (a production cadence the test mirrors) plus the floor, and the floor is
the one number tuned by measurement instead of per test. `TimingGuardTests` bans the two flake shapes the suite
carries: a fixed-amount `Thread.Sleep`/`Task.Delay(<literal>)` sitting right before an assertion, and a literal
amount inside a sampling loop — a wait must decide when the test looks by the outcome, not the clock. A
documented "margin beat" comment on a `Task.Delay`'s own line or the line above is the only whitelist. The hang
net does not replace this layer: the inner waits keep the timing families honest under load, the hang net only
catches a test that never finishes at all.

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
| `TestProjectBoundaryGuard` | a test project referencing anything but its own product project |
| `TestTimeoutGuardTests` | a `[Fact]`/`[Theory]` without the hang net's policy timeout, or with an ad-hoc literal |
| `TestMeaningfulnessGuardTests` | a test body without an assertion and without a `// meaningfulness:` justification |

Writing a new guard: scan with `TestSourceScanner`, fail with the violation list in the assertion message, and
plant the violation in a companion test — a guard without its planted test is a scan nobody proved.

## Running

```bash
dotnet test tests/IdNet.Core.Tests -c Release   # one project
dotnet test IdNet.slnx -c Release               # the whole suite
bash scripts/tests/load-verify.sh               # the timing families under busy-loop load
bash scripts/tests/storm-verify.sh              # the whole project under storm load (busy-loop burners + full-suite parallelism)
```

`storm-verify.sh` is the storm-shaped repro harness for the load-sensitive soaks (the relayed-load repeated-rekey
no-loss witness among them): the loss needs the full-suite storm shape — many
parallel test classes competing for one process's thread pool AND host CPU contention — which a busy-loop-only repro
does not reach. The harness builds the
configured test project once, burns CPU with N busy-loop spinners (default one per core) and runs the WHOLE project
per iteration (default 3 runs — the no-loss acceptance is three consecutive runs), so the soaks ride the same
in-process parallelism they fail under in a full-suite run. Per-run output lands under `.tmp/storm-verify/`
(scratch, never committed); overrides: `STORM_VERIFY_RUNS`, `STORM_VERIFY_BUSY`, `STORM_VERIFY_PROJECT`,
`STORM_VERIFY_FILTER`. A failing run's tail carries both sides' diag lines, so the losing stage is named from the
per-stage drop counters alone (the client's `stats:` heartbeat and the server's `data-link:` diag line —
[incident-log-analysis](incident-log-analysis.md)).

The CI matrix is unchanged: one job per test project, fanned into the `verify` aggregator.