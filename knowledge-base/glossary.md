# idnet Glossary

One canonical **term** per concept, so the same thing is not called one name in one module and another in another.
The rules: concept documents, code comments, specifications and commit messages use the term of the first column,
in the sense of the second, and none of the row's Avoid words — outside code spans and quoted labels (a class,
JSON key, config key or UI string stays quoted exactly as the source writes it, even when it carries an Avoid word;
the Names column records it). A new identifier for an existing concept is built from the term and its established
spelling in that layer — a new synonym is a defect of the change, not a new row. One concept, one term; one term,
one concept — a homonym gets one row per meaning, each with a qualifier in brackets.

**Layer labels** name the places a spelling lives: `Code:` (identifiers, thread names), `Log:` (log lines),
`API:` (a JSON key, query parameter or endpoint), `DB:`, `Config:` (a persisted/config key), `CLI:`,
`UI:` (a user-visible string). `*` stands for any text (`*Portfolio` is every name ending in `Portfolio`).
Legacy spellings stay listed, marked `legacy` with what replaced them.

This is the KB's concept glossary — not the web UIs' `ui/src/glossary.ts` (the SPA's canonical-wording pins, a
separate thing).

## Client runtime and resilience

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang watchdog | The dedicated monitor thread in the shared client host that exits the process on a sustained hang — the live resolver's DNS query counter frozen while thread-pool latency probes fail — logging the reason first, so the service supervisor (procd / systemd) restarts it ([hang-watchdog](features/observability/hang-watchdog.md)). Not the doctor (a diagnosis the operator runs), not an external monitor, and not the test suite's [hang net](guides/testing.md). | Code: `HangWatchdog`, `idnet-hang-watchdog` (the monitor thread); Log: "hang watchdog: the process looks hung — …" | — |

## Test suite

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang net (test suite) | The suite's uniform per-test ceiling: every `[Fact]`/`[Theory]` carries `Timeout = TestTimeouts.DefaultMs` (120 s), and xUnit v3 cancels and fails a test that passes it with `TestTimeoutException` — the outer layer, distinct from the inner outcome waits ([testing](guides/testing.md)). Not the client's hang watchdog (a process monitor). | Code: `TestTimeouts`, `TestTimeouts.DefaultMs`, `Timeout = TestTimeouts.DefaultMs` | timing budget, timeout budget (those name the inner `TimingBudget`/`Wait` layer), per-test tuned literal |
| Source guard | A test that scans the suite's own sources (`TestSourceScanner`) for a defect shape and fails on a violation, paired with planted-violation tests that prove the scan catches the shape — the suite's regression-guard idiom ([testing](guides/testing.md)). Not a product runtime guard (`ShutdownGuard`, the leak guard). | Code: `TestSourceScanner`, `*GuardTests`, `TestProjectBoundaryGuard` | — |
| Meaningfulness rubric | The standard every test is judged against: a real assertion (`Assert.`/`Should`/`.Throws`; a bare `Record.Exception` is not one), no tautology, exercising the product not a mock, no redundant coverage — the assertion-presence half guard-enforced, the judgment half agent-assisted, and a test that asserts through a named helper carries a `// meaningfulness: …` justification ([testing](guides/testing.md)). | Code: `TestMeaningfulnessGuardTests`, `// meaningfulness:` (the `JustificationMarker`) | — |
