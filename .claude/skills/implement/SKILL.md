---
name: implement
description: Implement a plan tracked as a GitHub issue on Project #1 (made by to-plan) task by task with subagents, tracking progress in local markdown and reporting on the issue. Use when the user says "implement", or asks to execute, build or carry out a feature, task or bug plan.
disable-model-invocation: false
---

# Implement

Turn one plan — a **GitHub issue** in `idchrono/id-network` on Project #1 (the issue body is the plan) — into a sequence of tasks, run each task in its own subagent, and record everything in markdown so the user can watch progress live. You are the **orchestrator**: you split, dispatch, verify and keep the books — subagents write the code.

Constants, Status meanings, the `blocked` label and every MCP call (tool + arguments) live in [`github-tracker.md`](../to-plan/github-tracker.md) — use its recipes, don't improvise argument shapes. Every write to GitHub also goes through its **Approval gate**: show the package (comment, label, `Status`, body ticks), ask once, write on the OK.

## Files

All working files live in a **task folder** under the repo's scratch dir: `.tmp/implement/<N>-<slug>/` (`N` = issue number, `<slug>` = kebab-case issue title).

- `PROGRESS.md` — the to-do list the user watches (template below). Links every task file and the issue.
- `NN-<task-slug>.md` — one file per task (`01-…`, `02-…`), template below.

The task folder is transient: it is deleted at the end of the run (step 8). The issue (body + comments) is the permanent record. Tasks are local files only — never create sub-issues for them. You are the single writer of task **Status** fields and of `PROGRESS.md`; a subagent writes only the **Result** section of its own task file.

Statuses: `todo` · `in-progress` · `done` · `failed` · `blocked` (a dependency failed).

## Process

1. **Resolve the plan.** Take the issue number, URL or title from the user; resolve a title with `list_issues` (`search_issues` as a semantic supplement — its index lags). If missing or ambiguous, list the open Ready / In progress items on Project #1 (`list_project_items`) and ask. Read the issue body and all its comments in full (`issue_read` `get` + `get_comments`) — an `## Approach` moved to the first comment and earlier run results live there. If its *Risks & Open Questions* contain an unresolved decision that changes what gets built, ask the user before going on.
   - **Resume:** if `.tmp/implement/<N>-*/` already exists, a previous run was interrupted. Read `PROGRESS.md` and the task files, get onto the branch its `Branch:` line names (step 2), reset any `in-progress` task to `todo` (inspect `git status`/`git diff` for its partial work and note it in the task file), and jump to step 5.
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
        - whether an open PR comes from it (`list_pull_requests` with `head: "idchrono:<branch>"`, `state: "open"`).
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

3. **Split the plan into tasks.** Explore the code the plan names (GitNexus `query`/`context` first, per `CLAUDE.md`) so tasks are grounded in real files and symbols. Rules for a good split:
   - One task = one subagent run that leaves the tree building and its tests green. Prefer vertical slices over layer-by-layer cuts.
   - Split into as many small tasks as dependencies allow — smaller is better than fewer. Each task gets few, simple acceptance criteria, each provable by a single command, test, or observation; if a task accumulates several or compound criteria, split it further.
   - Minimal-diff rule: unless the plan or the task itself is explicitly about refactoring/cleanup, change only what the criterion requires — no incidental renames, reformatting, or restructuring of existing code while passing through it.
   - Order by dependency; record `Depends on` explicitly.
   - Every plan acceptance criterion is covered by at least one task's acceptance criteria; every task criterion is checkable (a command, a test, an observable behaviour, a file state).
   - Tests ship inside the task that changes behaviour, not in a separate trailing task, and follow **Testing Rules** below.
   - Bound what one subagent run must verify: if an acceptance criterion needs long builds (multi-target publishes, full cross-compiles), spell out in the Description/ACs what real coverage suffices (e.g. "two targets for real; document exactly what was skipped") so the agent never hangs waiting on a build it does not need to prove its criteria.
   - If the change alters behaviour documented in `knowledge-base/`, add a final task: "update knowledge-base via the `knowledge-base` skill".
   - Criteria that need a human (manual device checks, production deploys) go in no task — list them as **manual checks** in `PROGRESS.md` and later in the result.
   Write the task files and `PROGRESS.md`. Then mark the start on GitHub as one package ([`github-tracker.md`](../to-plan/github-tracker.md) → Approval gate): show the short issue comment `Implementation started on <branch> — N tasks` with the numbered task list together with the `Status` → `In progress` move (`update_project_item`), and apply both on the user's OK. Show the user the task list with the `PROGRESS.md` path.

4. **Baseline.** Run the project build and test suite once and record the outcome in `PROGRESS.md` (`Baseline:` line), so pre-existing failures are never blamed on a task.

5. **Execute tasks one at a time**, in order, skipping `blocked` ones. For each task:
   1. Set its status to `in-progress` in the task file and `PROGRESS.md`, and take a quick tree snapshot (`git status --short`) so you can attribute partial work if this agent dies mid-write.
   2. Dispatch one subagent (Agent tool, `general-purpose`, foreground) with the **subagent brief** below. Execute strictly one task at a time: never launch more than one subagent in parallel and wait for it to finish before dispatching the next — tasks share one working tree.
   3. **Verify** the subagent's claim yourself: read its Result section, check `git diff --stat` matches the task's scope, and re-run the verification commands it lists. Each acceptance criterion is either demonstrated or it is not. If the agent died mid-write (Result empty/stale while the tree already carries work — compare against your pre-dispatch snapshot), reconcile from the diff: judge what exists on its merits, then finish/fix the bookkeeping yourself rather than re-running completed work blindly.
   4. All criteria demonstrated → status `done`, tick the box in `PROGRESS.md`. Otherwise go to step 6.
   5. Update `PROGRESS.md`'s `Updated:` timestamp after every status change.

6. **Handle a failed task.** If the cause looks fixable (a missed file, a wrong assumption the subagent spelled out), re-dispatch once with the failure report appended to the brief. If it still fails, or the cause is a real blocker (missing decision, design flaw in the plan, environment the agent can't reach):
   - **Silent deaths** (empty result and zero/partial work attributable — infra death, not task design) do NOT count as ordinary failures for re-dispatch purposes: they say nothing about the task. After TWO consecutive silent deaths on one task, stop blind re-dispatching it; instead inspect what survived in the tree + checkpoint log and either implement the remainder yourself (the orchestrator-direct exception — keep it small, verifiable, and record "orchestrator-implemented after N agent deaths" in Result) or ask the user which they prefer.
   - Set the status to `failed` and fill the task file's Result with the reason and what was attempted.
   - Mark every task that depends on it `blocked`.
   - Record it on the issue: show one package (Approval gate) — the label `blocked` (read the current labels first — `labels` replaces the set) and a comment `### Failed: <task title>` with the reason, what was attempted, what remains, and the task's description and acceptance criteria (enough for a later run to resume without the task folder) — and post it on the user's OK.
   - Tell the user in one or two lines, then continue with tasks that don't depend on it.

7. **Write the result to the issue** once every task is `done`, `failed` or `blocked`. Show one package first ([`github-tracker.md`](../to-plan/github-tracker.md) → Approval gate) and apply it on the user's OK:
   - the `## Implementation Result` comment (template below);
   - the *Acceptance Criteria* boxes the run demonstrated, ticked in the issue body (`issue_read` the current body, change `- [ ]` → `- [x]` for those lines only, `issue_write` `update` with the new body; leave the rest unticked);
   - the card: every task done → `In review`, and remove the `blocked` label if an earlier run left it (`labels` replaces the set — read the current labels first); remaining manual checks do not block — list them in the result as deployment-time verification. Any task failed or blocked → the card stays `In progress` with label `blocked`.
   - Committing stays with the user and the [commit](../commit/SKILL.md) skill, and the PR into `master` with the [to-pull-request](../to-pull-request/SKILL.md) skill — both happen after they review the work; the issue closes when that PR is merged.

8. **Clean up.** Delete the task folder `.tmp/implement/<N>-<slug>/`. Report to the user: outcome, issue URL, tasks done/failed/blocked, manual checks left, the card's Status, the branch, and that the changes are uncommitted.

## Testing Rules

A test is evidence for an acceptance criterion or a regression guard — never a deliverable on its own:

- **No tests for the sake of tests.** Write a test only when it proves an acceptance criterion or guards behaviour with real regression risk. No coverage filler, no tests of trivial code (getters, config plumbing, generated stubs), no assertions that just restate the implementation. Litmus test: if deleting the test could never let a plausible bug ship, don't write it.
- **Test real use cases.** Drive the code the way it will actually be used in production: real entry points, realistic inputs (real wire formats, configs, payloads, peer/device behaviour), asserting observable outcomes. Don't mock away the very thing under test, don't exercise private helpers directly, don't invent scenarios nobody runs. When the plan involves a protocol or client/server interaction, reproduce that scenario end-to-end as far as the environment allows; what cannot run here goes to manual checks, not into a pretend unit test.

## Subagent brief

Send this, filled in, as the subagent's prompt:

```text
You are implementing ONE task of a larger plan in the repository at <repo root>, on branch <branch>.

Plan (context only — implement nothing beyond your task): <issue URL>
Your task file: <task file path>
Already done by earlier tasks: <one line per done task, or "nothing">

WORKING-STYLE RULES (violations have killed previous runs of this plan):
- FIRST ACTION before any implementation: open your task file and replace its Result placeholder with a one-line checkpoint ("IN PROGRESS — about to …"). Append a checkpoint line after every milestone so partial progress survives if this session dies. Replace the log with the final Result when done.
- Long commands (builds, publishes): run them as ONE blocking call with an explicit timeout of **20 minutes** and read its output. NEVER sleep-poll your own background job (`sleep N; grep …` loops) — that is how a previous agent burned hundreds of turns. If you truly must detach a process, poll it at most 3 times with growing waits, then either finish without it (documenting so) or report FAILED with what remains.
- Environment probes: test network/toolchain availability ONCE with a short timeout (<10 s). When something an acceptance criterion needs is missing or unreachable, do not retry it in a loop — apply the task's escape clause and document exactly what was skipped and why.
- All other commands (tests, linters, format checks, git operations): use a **10 minute** timeout. If a command exceeds its timeout, treat it as FAILED and report what was attempted.

Then implement:
1. Read CLAUDE.md and follow it: GitNexus impact analysis before editing any symbol; warn about HIGH/CRITICAL risk in your report.
2. Read the plan (issue body and comments) and your task file. Implement exactly the task's Description, matching the surrounding code's style. Keep the diff minimal: touch only what your criteria require and refactor existing code only when the task says to.
3. Make every Acceptance Criterion true and demonstrate each one: build, run the relevant tests, and run any command a criterion names. Where behaviour changes, add tests — but only tests with purpose: each must prove an acceptance criterion or guard a real regression risk (no coverage filler, no tests restating the implementation), and each must drive the code through its real production entry points with realistic inputs, asserting observable outcomes rather than mocking away the thing under test.
4. Replace your checkpoint log with the final Result in YOUR task file only: what changed (files + one line each), the verification commands you ran with their outcome, and any deviation from the description and why. Leave the Status line and every other file under the task folder as they are. Leave the changes uncommitted: do not commit, push, switch branches or create git worktrees.
5. Reply with: VERDICT: DONE or VERDICT: FAILED; one line per acceptance criterion (met / not met + evidence); the exact verification commands to re-run; for FAILED, the root cause and what a retry or the user would need.
```

## Task file template

```markdown
# NN — <Task title>

**Status:** todo
**Depends on:** none | NN, NN
**Plan:** [#N <issue title>](https://github.com/idchrono/id-network/issues/N)

## Description

What to change and why, with the concrete files/symbols involved and any decision from the plan that constrains it.

## Acceptance Criteria

- [ ] Checkable criterion (command, test, observable behaviour)

## Result

_Filled by the subagent (checkpoint lines while working, final Result at the end); failure reason filled by the orchestrator._
```

## PROGRESS.md template

```markdown
# Implementing: <issue title>

**Plan:** [#N](https://github.com/idchrono/id-network/issues/N) · **Branch:** <branch> · **Started:** YYYY-MM-DD HH:MM · **Updated:** YYYY-MM-DD HH:MM
**Baseline:** build ok, tests N/N green (or what failed before the run)

## Tasks

- [x] [01 — <title>](01-<slug>.md) — done
- [ ] [02 — <title>](02-<slug>.md) — in-progress
- [ ] [03 — <title>](03-<slug>.md) — failed: <one-line reason>
- [ ] [04 — <title>](04-<slug>.md) — blocked by 03
- [ ] [05 — <title>](05-<slug>.md) — todo

## Manual checks (not automated)

- <criterion needing a human>, or "None"
```

## Implementation Result template (issue comment)

```markdown
## Implementation Result

**Status:** completed | partial · **Date:** YYYY-MM-DD · **Branch:** <branch> · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | <title> | done | <what changed, one line> |
| 2 | <title> | failed | see below |

**Changed areas:** <projects/modules touched, one line each>
**Verification:** <final build + test outcome, e.g. "dotnet test: 702/702 green">
**Manual checks remaining:** <list, or "None">

### Failed: <task title>

Reason, what was attempted, what remains, plus the task's description and acceptance criteria.
```

## Completion criterion

The work is on the plan's branch (or the one the user chose in step 2), never on `master`, and that branch is named in `PROGRESS.md`, the start comment and the result. Every task ended `done`, `failed` or `blocked`, each `done` task's criteria re-verified by you; the issue carries a final `## Implementation Result` comment that accounts for every task and explains every failure with enough detail to resume; the demonstrated acceptance-criteria boxes are ticked in the issue body; the card is `In review` (all done) or `In progress` with label `blocked` (partial), and `blocked` is gone after a fully green run; the task folder `.tmp/implement/<N>-<slug>/` is deleted; the user has the summary, and the changes are uncommitted. Every GitHub write of the run — the start, failure and result packages — was applied only after the user's OK on the package shown.
