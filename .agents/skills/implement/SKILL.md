---
name: implement
description: Implement a plan tracked as a GitHub issue on Project #1 (made by to-plan) with subagents dispatched by dependency readiness — provably independent tasks run in parallel up to the runtime's free subagent slots, the rest queue until a slot frees — tracking progress in local markdown and reporting on the issue. Use when the user says "implement", or asks to execute, build or carry out a feature, task or bug plan. Starts only on that explicit user request — never automatically after to-plan.
disable-model-invocation: false
---

# Implement

Turn one plan — a **GitHub issue** in `idchrono/id-network` on Project #1 (the issue body is the plan) — into a **dependency graph of tasks** grouped into **waves**, run each task in its own subagent — the provably independent ones concurrently, as many at once as the runtime has free subagent slots, the rest queued until a slot frees — and record everything in markdown so the user can watch progress live. You are the **orchestrator**: you split, order, dispatch, verify and keep the books — subagents write the code.

Start a run only on the user's explicit request — they invoke this skill or explicitly tell you to implement the plan (e.g. "implement this plan" / "реализовать этот план"). A plan just created or updated by [`to-plan`](../to-plan/SKILL.md) is not such a request; never start implementing on your own.

Constants, Status meanings, the `blocked` label and every `gh` CLI call (command + flags) live in [`github-tracker.md`](../to-plan/github-tracker.md) — use its recipes, don't improvise flags. GitHub writes in this skill run on a **single upfront OK** ([`github-tracker.md`](../to-plan/github-tracker.md) → *Exception — `implement` has one upfront approval*): before dispatching the first task the run shows the start package together with one blanket line stating that the same OK also covers the run's start, failure and result packages. That one answer is the only approval question — after it the run goes to the end, posting each package at its stage without asking again; the user reviews the posted packages on the issue.

## Files

All working files live in a **task folder** under the repo's scratch dir: `.tmp/implement/<N>-<slug>/` (`N` = issue number, `<slug>` = kebab-case issue title).

- `PROGRESS.md` — the to-do list the user watches (template below), grouped by wave. Links every task file and the issue.
- `NN-<task-slug>.md` — one file per task (`01-…`, `02-…`), template below: carries the task's `Wave:`, `Depends on:` and `Writes:` scope.
- `.build.lock` — the run's build/test lock (step 5.3); an empty file every agent of the run shares, created by the first `flock` that takes it.

The task folder is transient: it is deleted at the end of the run (step 8). The issue (body + comments) is the permanent record. Tasks are local files only — never create sub-issues for them. You are the single writer of task **Status** fields and of `PROGRESS.md`; a subagent writes only the **Result** section of its own task file — never the Status line, never another task's file.

Statuses: `todo` (not started — its dependencies may still be running) · `in-progress` · `done` · `failed` · `blocked` (a dependency failed).

**Concurrency = the runtime's free subagent slots, not a fixed `K`.** A wave may hold as many tasks as the graph proves independent — wave width is never capped by this skill. How many run at once the harness decides: dispatch into free slots, and treat its over-cap rejection (`subagent limit reached`) as a **slot signal, not a failure** — the rejected tasks stay `todo` in the ready set and launch the moment a running task reports and frees a slot; never busy-poll a running child, the harness announces completion. Record the observed slot count in `PROGRESS.md` at the first dispatch. A user may still ask for a lower ceiling; a one-slot runtime reproduces the sequential run.

## Process

1. **Resolve the plan.** Take the issue number, URL or title from the user; resolve a title with `gh issue list` (`gh issue list --search` as a keyword supplement — its index lags). If missing or ambiguous, list the open Ready / In progress items on Project #1 (`gh project item-list`) and ask. Read the issue body and all its comments in full (`gh issue view` with `body` and `comments`) — an `## Approach` moved to the first comment and earlier run results live there. If its *Risks & Open Questions* contain an unresolved decision that changes what gets built, ask the user before going on.
   - **Resume:** if `.tmp/implement/<N>-*/` already exists, a previous run was interrupted. Read `PROGRESS.md` and the task files, get onto the branch its `Branch:` line names (step 2), reset any `in-progress` task to `todo`, inspect `git status`/`git diff` against the `Writes:` scopes of that task **and of every task that was running with it** — concurrent tasks share the tree as a unit — note the surviving partial work in each task file, and jump to step 5.
   - **Re-run after a partial result:** if the issue already has an `## Implementation Result` comment (or `### Failed: …` comments) with failed or blocked tasks, continue on the branch the earlier run named (its `Implementation started` comment or the result's `Branch:`) and split only the remaining work (step 3) — the failed-task descriptions there are your input.

2. **Get onto the work branch.** Never work on `master`: it changes only through pull requests (see the [commit](../commit/SKILL.md) skill). All work happens in the current checkout — never create a worktree for it, and never switch branches silently.
   - **The plan's branch name:** from [`github-tracker.md`](../to-plan/github-tracker.md) → Branch naming — `<prefix>/<N>-<slug>` (`N` is the issue number, `<slug>` as for the task folder, shortened to a few words), the prefix taken from the issue's kind label (`feature` → `feature/`, `bug` → `fix/`, `task` → `refactor/`, `docs/` or `chore/` by what the plan changes); `feat/` is never used. A resumed or re-run plan uses the branch its earlier run named, not a new name.
   - **Already on it:** go on.
   - **On `master` (or a detached HEAD):** `git fetch origin`; if the plan's branch exists locally, check it out; if only on `origin`, `git checkout -b <branch> --track origin/<branch>`; otherwise create it from the current `origin/master` (`git checkout -b <branch> origin/master`). Uncommitted changes travel with the checkout — if they are unrelated to this plan, ask before switching.
   - **On any other branch** (e.g. a T3 worktree's `t3/<id>`, or another plan's branch): check how current the branches are, then ask — the rename and create answers both take the plan's name from Branch naming, and a `t3/<id>` name is never the plan's name, only a temporary one the run may keep if the user says so.
     1. `git fetch origin` (short timeout; on failure say so and compare with the local `master`).
     2. For the current branch, and for the plan's branch if it exists locally or on `origin`, collect:
        - whether it is already merged into `origin/master` (`git merge-base --is-ancestor <branch> origin/master`);
        - commits behind and ahead of `origin/master` (`git rev-list --left-right --count origin/master...<branch>`);
        - its last commit (`git log -1 --format='%h %ad %s' --date=short <branch>`);
        - whether it is on `origin` and behind or ahead of its remote copy (`git rev-list --left-right --count origin/<branch>...<branch>`);
        - whether an open PR comes from it (`gh pr list --head <branch> --state open`).
     3. Note the uncommitted changes (`git status --short`), and whether they belong to this plan or are unrelated.
     4. Show the user these facts in a few lines, then ask one question — what to do:
        - **Continue on the current branch.** The run records it as the plan's branch.
        - **Rename the current branch to the plan's name** (`git branch -m <plan branch>`). Offer this only if no branch of that name exists locally; if one exists on `origin`, say the rename would diverge from it. If the current branch is already on `origin` or has an open PR, say the remote branch and the PR keep the old name.
        - **Create the plan's branch from `origin/master` and continue there** (`git checkout -b <plan branch> origin/master`). Uncommitted changes travel with the checkout. If the plan's branch already exists, offer to check it out instead.
     5. Put a recommendation first, from the facts:
        - current branch has no commits of its own ahead of `origin/master` (e.g. a fresh `t3/<id>` worktree branch) → rename;
        - current branch already merged into `master`, or carries another plan's or unrelated work → create the plan's branch;
        - current branch carries this plan's earlier work → continue or rename;
        - otherwise → create the plan's branch.
   - If the tree carries unrelated uncommitted changes, ask the user before switching.
   - Record the branch: the `Branch:` line of `PROGRESS.md`, the `Implementation started` comment and the Implementation Result all name it, so a later run and the reviewer know where the work is.

3. **Split the plan into a dependency graph.** Explore the code the plan names (search and read the real files and symbols) so tasks are grounded in it. The graph comes first, the task files second:
   - **Every task carries a scope and a place in the graph:** `Writes:` (the files/globs it may touch — `unknown` when you cannot scope it), `Depends on:` (the tasks it needs), `Wave:` (its topological level). All three are decided when you write the task, in one sitting: unlike `Writes:`, `Depends on:` is never `unknown` — a dependency that surfaces during dispatch or at a join is a split bug, re-cut the graph, don't patch the task file.
   - **A dependency is a proof, not a feeling.** B depends on A when B's acceptance criteria cannot be demonstrated on the tree without A's diff. Three causes: (a) A introduces the symbol/API B uses; (b) B implements a decision only A settles; (c) the same file. (a) and (b) are edges of the graph; **(c) is not an edge — same-file work is never parallel**, it is a serialization constraint (see the seam rule below).
   - **Waves.** Wave 1 holds the tasks with no dependencies; wave *n* holds the tasks whose dependencies all sit in earlier waves. A serialization constraint (same file, serial-only work) bumps a task to a later wave too — record it in the ledger, never leave it silent. Readiness decides what runs next — never the file order, never a wave barrier.
   - **Independence test** — for every pair of tasks in one wave all three must hold: (1) their `Writes:` sets are disjoint (expand globs to real files); (2) each task's criteria are provable on the wave's starting tree plus only its own diff — a criterion that needs a sibling's diff is an edge you missed; (3) no single-writer resource sits in both scopes: `IdNet.slnx`, any `.csproj`, `Directory.Packages.props`, DI registrations / registries / dispatch tables, one test file, test class or `[Collection]`, `src/IdNet.Client.Core/Web/static/**` and `src/IdNet.Server/Web/static/**` (generated by `scripts/ui-build.sh`, committed), `knowledge-base/index.md`, `knowledge-base/log.md`.
   - **The independence ledger — the test is real only when written down.** Before any task file, `PROGRESS.md` gets a `### Dependency ledger` with one row per graph edge `NN → MM — <the proof>`, one row per same-wave pair `NN ⟂ MM — <the claim: expanded globs disjoint · criterion provable on the wave's starting tree plus only its own diff · no single-writer resource in both scopes>`, and one row per serialization constraint `NN ⇢ MM — <the shared file or resource>` (a wave bump, not an edge). The join re-verifies against the ledger; an unwritten claim was never tested.
   - **When the test fails, re-cut — don't hope.** Split by file ownership. When two tasks genuinely need one file, add a **seam task** that owns it (interface, registry entry, DI hook, project file, config shape) and make the rest depend on it — that is what turns a chain into a wide wave.
   - **Serial-only work** — a task that runs alone: while it is in flight, nothing else dispatches — the churn hotspots `Engine.cs`, `MeshNode.cs`, `Server/Program.cs`, `DesktopApp.cs` ([change-risk](../../../knowledge-base/guides/change-risk.md) §4), any task that writes `Web/static`, any task with `Writes: unknown`, and a HIGH-risk task whose surface is unprotected.
   - **A cycle is a split bug:** merge the cycle into one task or break it with a seam task.
   - **Aim the cut at the widest waves and the shortest critical path**, and record both: `Wave 1: 01, 03 · Wave 2: 02, 04, 05 · critical path: 01 → 04 → 05`.
   - **Draw the graph** in `PROGRESS.md` as a small Mermaid `flowchart LR` — nodes are task numbers, solid arrows the `Depends on:` edges, dotted arrows the serialization bumps — so width, chains and the critical path are visible at a glance.
   - **Serial is a fallback, not a failure.** When a wave genuinely cannot be made disjoint (one file, one registry, one test class), say so in `PROGRESS.md` and dispatch its tasks one at a time; the cut stays recorded as waves, and the next wave may be parallel again.
   - **A pure chain is a split bug even when it passes the rules above.** A graph of more than two tasks whose every wave is width 1 never fills even two slots — the commonest split failure. Before declaring the run serial, re-cut it with seam tasks until some wave widens, noting each attempt and why it failed in the ledger; fall back to serial only when a wider cut is proven impossible (one file, one registry, one test class), and say which.
   - **Task numbers are stable across runs:** a resumed or re-run plan keeps the numbers of the surviving task files and gives new tasks the next free numbers, so a `Depends on:` line never points at different work than it did in the earlier run.
   - **One task = one subagent run that proves its own acceptance criteria.** The tree as a whole is green at the **quiet points** (step 5.5), not after every task — while tasks run, waves overlapping and all, it is expected to be unsettled.
   - Prefer vertical slices over layer-by-layer cuts. Split into as many small tasks as dependencies allow — smaller is better than fewer, except that a split putting two tasks into one file is worse than one bigger task.
   - Each task gets few, simple acceptance criteria, each provable by a single command, test, or observation; if a task accumulates several or compound criteria, split it further.
   - Minimal-diff rule: unless the plan or the task itself is explicitly about refactoring/cleanup, change only what the criterion requires — no incidental renames, reformatting, or restructuring of existing code while passing through it.
   - Every plan acceptance criterion is covered by at least one task's acceptance criteria; every task criterion is checkable (a command, a test, an observable behaviour, a file state).
   - Tests ship inside the task that changes behaviour, not in a separate trailing task, and follow the rule in [`AGENTS.md`](../../../AGENTS.md) §Testing. Two tasks of one wave never edit one test file — split by test file or serialize them.
   - A task that changes behaviour names the use cases of the code it touches — real entry point, realistic input, observable outcome — and covers each with a test or a manual check carrying the reason it cannot run here.
   - Bound what one subagent run must verify: if an acceptance criterion needs long builds (multi-target publishes, full cross-compiles), spell out in the Description/ACs what real coverage suffices (e.g. "two targets for real; document exactly what was skipped") so the agent never hangs waiting on a build it does not need to prove its criteria.
   - If the change alters behaviour documented in `knowledge-base/`, add a final task: "update knowledge-base via the `knowledge-base` skill" — it is the **last wave**, a single writer, and its `Writes:` covers `knowledge-base/**`.
   - Criteria that need a human (manual device checks, production deploys) go in no task — list them as **manual checks** in `PROGRESS.md` and later in the result.
   Write the task files and `PROGRESS.md`. Then show the start on GitHub as one package — the run's **only** approval question: the short issue comment `Implementation started on <branch> — N tasks in M waves (slots: <s>)` with the task list **grouped by wave**, the `Status` → `In progress` move (`gh project item-edit`), and one blanket line stating that this same OK also covers the run's failure and result packages, which will then be posted without further questions. Apply both on that one OK and ask nothing further about GitHub writes for the rest of the run. Show the user the wave plan with the `PROGRESS.md` path.

4. **Baseline.** Run the project build and test suite once (under the run's build lock) and record the outcome in `PROGRESS.md` (`Baseline:` line), so pre-existing failures are never blamed on a task. This baseline is what the first ready set launches against; every quiet point (step 5.5) re-baselines, because the tree changes as tasks land.

5. **Execute the graph by readiness.** Waves are the recorded plan, not the unit of execution: a task is dispatched the moment its own `Depends on:` are all `done` — an idle slot never waits for a wave barrier to close. Loop until every task is settled:
   1. **Ready set.** Recompute after every dispatch and every report: the `todo` tasks whose dependencies are all `done`, ordered by wave then number; `blocked` tasks are skipped, and a serial-only task is ready only when nothing else runs. When a slot stands free, set the chosen tasks `in-progress` in their task files and in `PROGRESS.md`, and record the dispatch state (`git status --short` plus `git rev-parse HEAD`) so partial work and scope violations can be attributed later.
   2. **Dispatch.** Send one subagent per task with the **subagent brief** below (Agent tool, `general-purpose`) — issue as many of the ready tasks as there are free slots in one message so they run concurrently. If the harness rejects a dispatch as over-cap (`subagent limit reached`), that task simply stays `todo` and is re-dispatched when a slot frees — queue, don't cap. Launch concurrently **only** tasks whose `Writes:` the ledger proved disjoint: never two touching `Web/static`, never a `Writes: unknown` beside another, never anything beside a serial-only task. If the runtime has only one free slot (or cannot run subagents concurrently), dispatch the ready set one task at a time in the recorded order — the graph, the scopes, the lock and the reporting stay exactly as they are.
      - **Spread the load across providers** per [`AGENTS.md`](../../../AGENTS.md) §Subagent dispatch — and record the discovered route set in `PROGRESS.md` before the first dispatch, noting a rejected per-child route once in the dispatch log.
   3. **Build lock.** The run's agents share one working tree, one `obj/`/`bin/` tree and one fixed test port (7099), so **every** build, test, restore, publish or `npm` command — theirs and yours (step 4 and 5.5 included) — runs under the run's lock: `flock .tmp/implement/<N>-<slug>/.build.lock -c "<command>"`, one command at a time. Where `flock` does not exist (Windows, macOS), the run serializes its builds and tests — one task runs its build commands at a time (others may still run and edit in parallel).
   4. **Task join.** Verify a task as soon as it reports — do not wait for its running siblings: read its Result, check its diff against its declared `Writes:` (`git diff --stat -- <its Writes: paths>`; `git diff --name-only` may list nothing outside the union of the scopes of the closed and in-flight tasks — a path outside them all is a **scope violation** to resolve before any status is set), and re-run the verification commands its criteria name. A criterion that passes only thanks to a running sibling's diff is a false green: re-cut or re-order, never record it. A join that contradicts the ledger — an edge, a pair claim or a scope that the rows got wrong — is a bad row: fix the ledger and re-cut the affected waves before re-dispatching.
   5. **Close a task, keep the tree honest.** Set the reported task `done` / `failed` / `blocked` (its dependents `blocked` — step 6), tick `PROGRESS.md`, and fill the free slot from the ready set immediately — do not hold it for the wave. At each **quiet point** — nothing running — re-baseline (build + suite, under the lock) so whatever starts next runs from a known state. A wave is green when all its tasks closed `done` and the first quiet point after them was clean.
   6. Update `PROGRESS.md`'s `Updated:` timestamp after every status change.

6. **Handle a failed task.** If the cause looks fixable (a missed file, a wrong assumption the subagent spelled out), re-dispatch once with the failure report appended to the brief. If it still fails, or the cause is a real blocker (missing decision, design flaw in the plan, environment the agent can't reach):
   - **Silent deaths** (empty result and zero/partial work attributable — infra death, not task design) do NOT count as ordinary failures for re-dispatch purposes: they say nothing about the task. After TWO consecutive silent deaths on one task, stop blind re-dispatching it; instead inspect what survived in the tree + checkpoint log and either implement the remainder yourself (the orchestrator-direct exception — keep it small, verifiable, and record "orchestrator-implemented after N agent deaths" in Result) or ask the user which they prefer.
   - Set the status to `failed` and fill the task file's Result with the reason and what was attempted.
   - Mark every task that depends on it `blocked`.
   - **Running siblings** keep their work: they were independent by construction — verify them normally at their own joins. Only if the failure leaves the tree unusable (a scope violation you cannot attribute, a broken build with no owner) pause dispatching new tasks, let the running ones report, isolate the failing task's edits and decide per task.
   - **Other branches keep moving:** the scheduler dispatches whatever the failure left ready — a failure in one branch of the graph never stops the others.
   - Record it on the issue as one package — the label `blocked` (`gh issue edit --add-label blocked`) together with one comment `### Failed: <task title>` per failed task (a single package may carry several), each with the reason, what was attempted, what remains, and the task's description and acceptance criteria (enough for a later run to resume without the task folder) — posted directly, covered by the run's upfront OK.
   - Tell the user in one or two lines, then continue with tasks that don't depend on it.

7. **Write the result to the issue** once every task is `done`, `failed` or `blocked`. Apply one package directly — covered by the run's upfront OK:
   - the `## Implementation Result` comment (template below) — waves named, so a partial-parallel run is legible;
   - the *Acceptance Criteria* boxes the run demonstrated, ticked in the issue body (read the current body with `gh issue view`, change `- [ ]` → `- [x]` for those lines only, write it back with `gh issue edit --body-file`; leave the rest unticked);
   - the card: every task done → `In review`, and remove the `blocked` label if an earlier run left it (`gh issue edit --remove-label blocked`); remaining manual checks do not block — list them in the result as deployment-time verification. Any task failed or blocked → the card stays `In progress` with label `blocked`.
   - Committing stays with the user and the [commit](../commit/SKILL.md) skill, and the PR into `master` with the [to-pull-request](../to-pull-request/SKILL.md) skill — both happen after they review the work; the issue closes when that PR is merged.

8. **Clean up.** Delete the task folder `.tmp/implement/<N>-<slug>/`. Report to the user: outcome, issue URL, tasks done/failed/blocked, waves and the critical path, manual checks left, the card's Status, the branch, and that the changes are uncommitted.

## Testing Rules

The repo-wide rule — no tests for the sake of tests, and every test a real use case of the code it exercises — lives
in [`AGENTS.md`](../../../AGENTS.md) §Testing. Read it before writing any test; this skill does not restate it.

## Subagent brief

Send this, filled in, as the subagent's prompt:

```text
You are implementing ONE task of a larger plan in the repository at <repo root>, on branch <branch>.

Plan (context only — implement nothing beyond your task): <issue URL>
Your task file: <task file path>
Your write scope: <the task's Writes: value> — touch nothing outside it.
Running beside you right now: <NN — <its Writes: value>, one per line | nobody>
Already done by earlier tasks: <one line per done task, or "nothing">

WORKING-STYLE RULES (violations have killed previous runs of this plan):
- FIRST ACTION before any implementation: open your task file and replace its Result placeholder with a one-line checkpoint ("IN PROGRESS — about to …"). Append a checkpoint line after every milestone so partial progress survives if this session dies. Replace the log with the final Result when done. Never write the Status line, another task's file, or PROGRESS.md — the orchestrator owns those.
- Shared tree: other agents are editing this same checkout right now. Touch only the paths in your write scope. If you must edit something outside it, stop and report that in your Result instead of editing it.
- Build lock: this run's agents share one obj/bin tree and one fixed test port, so EVERY build, test, restore, publish or npm command runs under the run lock — `flock <lock path> -c "<command>"` — hold it for that one command and wait for it otherwise. Never run such a command unlocked.
- Long commands (builds, publishes): run them as ONE blocking call with an explicit timeout of **20 minutes** and read its output. NEVER sleep-poll your own background job (`sleep N; grep …` loops) — that is how a previous agent burned hundreds of turns. If you truly must detach a process, poll it at most 3 times with growing waits, then either finish without it (documenting so) or report FAILED with what remains.
- Environment probes: test network/toolchain availability ONCE with a short timeout (<10 s). When something an acceptance criterion needs is missing or unreachable, do not retry it in a loop — apply the task's escape clause and document exactly what was skipped and why.
- All other commands (tests, linters, format checks, git operations): use a **10 minute** timeout. If a command exceeds its timeout, treat it as FAILED and report what was attempted.

Then implement:
1. Read AGENTS.md and follow it: before editing a symbol, classify the change per `knowledge-base/guides/change-risk.md` (risk area, ripgrep blast radius, test protection, churn); state MEDIUM/HIGH in your report with the callers named.
2. Read the plan (issue body and comments) and your task file. Implement exactly the task's Description, matching the surrounding code's style. Keep the diff minimal: touch only what your criteria require and refactor existing code only when the task says to.
3. Make every Acceptance Criterion true and demonstrate each one: build, run the relevant tests, and run any command a criterion names. Where behaviour changes, add tests that follow the rule in AGENTS.md §Testing — no tests for the sake of tests, and each test a real use case of the code through its production entry point with realistic inputs and an observable outcome; a case that cannot run here goes into your Result as a manual check with the reason.
4. Replace your checkpoint log with the final Result in YOUR task file only: what changed (files + one line each), the verification commands you ran with their outcome, and any deviation from the description and why. Leave the Status line and every other file under the task folder as they are. Leave the changes uncommitted: do not commit, push, switch branches or create git worktrees.
5. Reply with: VERDICT: DONE or VERDICT: FAILED; one line per acceptance criterion (met / not met + evidence); the exact verification commands to re-run; every file you touched and anything that fell outside your write scope; for FAILED, the root cause and what a retry or the user would need.
```

## Task file template

```markdown
# NN — <Task title>

**Status:** todo
**Wave:** N · **Depends on:** none | NN, NN
**Writes:** <files/globs this task may touch> | unknown
**Plan:** [#N <issue title>](https://github.com/idchrono/id-network/issues/N)

## Description

What to change and why, with the concrete files/symbols involved and any decision from the plan that constrains it.

## Acceptance Criteria

- [ ] Checkable criterion (command, test, observable behaviour)

## Result

_Filled by the subagent (checkpoint lines while working, final Result at the end); failure reason filled by the orchestrator._
```

## PROGRESS.md template

````markdown
# Implementing: <issue title>

**Plan:** [#N](https://github.com/idchrono/id-network/issues/N) · **Branch:** <branch> · **Started:** YYYY-MM-DD HH:MM · **Updated:** YYYY-MM-DD HH:MM
**Baseline:** build ok, tests N/N green (or what failed before the run)
**Waves:** 1: 01, 03 · 2: 02, 04, 05 · 3: 06 · **Critical path:** 01 → 04 → 05 → 06 · **Slots:** <s observed at first dispatch> (queue beyond them)

### Graph

```mermaid
flowchart LR
  01 --> 04
  03 --> 04
  04 --> 05
  05 --> 06
```

### Dependency ledger

- `01 → 04` — edge: <the proof — symbol/API, settled decision or shared file>
- `01 ⟂ 03` — pair independent: <expanded globs disjoint · criteria provable without the sibling · no single-writer resource in both>
- `NN ⇢ MM` — serialized, not an edge: <shared file/resource that pushed the later wave>
- <why a wave serializes (its tasks go one at a time), when the wider re-cut failed — one line>

## Tasks

### Wave 1
- [x] [01 — <title>](01-<slug>.md) — done · ran with 03
- [x] [03 — <title>](03-<slug>.md) — done

### Wave 2
- [ ] [02 — <title>](02-<slug>.md) — in-progress · ran with 04
- [ ] [04 — <title>](04-<slug>.md) — failed: <one-line reason>
- [ ] [05 — <title>](05-<slug>.md) — blocked by 04
- [ ] [06 — <title>](06-<slug>.md) — todo (waiting on 05)

## Manual checks (not automated)

- <criterion needing a human> — deferred from task NN, or "None"
````

## Implementation Result template (issue comment)

```markdown
## Implementation Result

**Status:** completed | partial · **Date:** YYYY-MM-DD · **Branch:** <branch> · **Commit:** uncommitted
**Concurrency:** runtime slots <s> · peak <k> subagents at once

| Wave | # | Task | Status | Summary |
|------|---|------|--------|---------|
| 1 | 1 | <title> | done | <what changed, one line> |
| 2 | 2 | <title> | failed | see below |

**Changed areas:** <projects/modules touched, one line each>
**Verification:** <final build + test outcome, e.g. "dotnet test: 702/702 green">
**Manual checks remaining:** <list, or "None">

### Failed: <task title>

Reason, what was attempted, what remains, plus the task's description and acceptance criteria.
```

## Completion criterion

The work is on the plan's branch (or the one the user chose in step 2), never on `master`, and that branch is named in `PROGRESS.md`, the start comment and the result. Every task ended `done`, `failed` or `blocked`, each `done` task's criteria re-verified by you on the joined tree at its task join, and every set of tasks that ran together had pairwise-disjoint `Writes:` scopes with every pair claim backed by a `PROGRESS.md` ledger row, and no surviving scope violation. The issue carries a final `## Implementation Result` comment that accounts for every task and every wave and explains every failure with enough detail to resume; the demonstrated acceptance-criteria boxes are ticked in the issue body; the card is `In review` (all done) or `In progress` with label `blocked` (partial), and `blocked` is gone after a fully green run; the task folder `.tmp/implement/<N>-<slug>/` is deleted; the user has the summary, and the changes are uncommitted. Every GitHub write of the run was covered by the single upfront OK asked with the start package before the first dispatch; the failure and result packages were then posted at their stages without a further question, and each package is listed in the final summary the user gets.
