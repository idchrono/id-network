# Temporary files

All AI agents MUST use **`.tmp/`** (repo root) for any temporary or scratch files. Never create temp files elsewhere in the tree. The directory is gitignored; agents should create it on demand if missing.

# Code style

Style is defined in `.editorconfig`: spaces only (no tabs), 4-space indent for C#, braces required on single-line `if`/`while`/`for` bodies (`IDE0011 = error`). The pre-commit hook at `.githooks/pre-commit` runs `dotnet format IdNet.slnx whitespace style` and re-stages fixed files; enable it per clone with `git config core.hooksPath .githooks`.

# Change risk

Before editing a symbol and before committing a diff, classify the change per `knowledge-base/guides/change-risk.md`: risk area (wire/crypto/keys, control-plane state machine, platform integration, auth, persisted/wire shapes = HIGH base), blast radius measured by ripgrep over callers plus string usages, test protection, git churn. State MEDIUM/HIGH out loud before proceeding; a grep zero is *unknown*, not *unused* — confirm before deleting or re-signing anything. Nothing in this repo may require a code-graph tool again.

# Testing

A test is evidence for how the code is meant to be used, never a deliverable of its own. The suite is `tests/IdNet.Tests` (`dotnet test tests/IdNet.Tests -c Release`), plus the web-UI vitest suite under `src/IdNet.Client.Core/Web/ui` and the fixtures in `tests/IdNet.Tests/goldens` and `tests/IdNet.Tests/Vectors`.

- **No tests for the sake of tests.** A test exists only to prove an acceptance criterion or guard a behaviour with real regression risk. No coverage filler, no tests of trivial code (getters, config plumbing, generated stubs), no assertion that merely restates the implementation. Litmus test: if deleting the test could never let a plausible bug ship, don't write it.
- **A test is a use case.** For every behaviour a change introduces or alters, name how that code is meant to be used — now or later: the real entry point, the realistic input (real wire format, config, payload, peer/device behaviour) and the observable outcome. Drive the test through that entry point and cover, as far as the environment allows, every such case. Don't mock away the thing under test, don't reach into private helpers, don't invent a scenario nobody runs.
- **A case that cannot run here is a manual check, not a fake test.** Platform-only paths, real devices and production deploys are listed as manual checks with the reason, never covered by a pretend unit test.

Plans and tasks phrase their acceptance criteria as those use cases, so a test proves a criterion rather than a line count.

# Project knowledge base

All project documentation lives in **`knowledge-base/`** (one file per concept, grouped by purpose into `core/`, `server/`, `clients/`, `features/<feature>/`, `guides/`; `README.md`, `index.md` and `log.md` at the root). It is the only knowledge directory — never create `knowledge/`, `docs/` or any parallel tree, and don't invent new top-level groups without updating the skill. Update it via the `knowledge-base` skill (`.agents/skills/knowledge-base/SKILL.md`); plans that reference docs point at `knowledge-base/<group>/<concept>.md`.

# Work tracking

Features, tasks and bugs are GitHub issues in **`idchrono/id-network`** (private), tracked on the board [Project #1 `id-network`](https://github.com/users/idchrono/projects/1) (user-owned, `owner_type: user`, `project_number: 1`). There is no `plans/` directory — never create one.

- **MUST get the user's OK before any GitHub write.** Show the exact draft / diff / comment / summary and wait for an explicit yes before creating or changing an issue or a PR, before closing an issue the agent started, and before posting comments, adding or dropping labels, moving board `Status` / `Priority`, or pushing a branch. Reads and local commits are not gated. The one exception is an `implement` run: it asks a **single upfront OK** before dispatching its first task — the start package shown together with one blanket line stating the same OK covers the run's start, failure and result packages (issue comments, the `blocked` label, board `Status`, acceptance-criteria ticks) — and after that one answer posts all three as it goes and finishes unattended; the user reviews the packages on the issue afterwards. Rule, batching and templates: `.agents/skills/to-plan/github-tracker.md` §Approval gate.
- **Branches follow one scheme** (`.agents/skills/to-plan/github-tracker.md` §Branch naming): `<prefix>/<N>-<slug>` when the branch implements an issue, `<prefix>/<slug>` when it does not; prefix `feature` / `fix` / `refactor` / `docs` / `chore` from the kind label, `feat/` never used, `t3/<id>` only a temporary worktree name. `commit` names new branches by it, `implement` brings the plan's branch to it, `to-pull-request` reports a deviation.
- Kind labels `feature` / `task` / `bug`; label `blocked` = `implement` stopped on a failure or a missing decision (reason in a comment).
- `Status`: Backlog = draft with open decisions · Ready = ready to implement · In progress = `implement` running · In review = finished, awaiting review / commit / PR merge into `master` · Done = issue closed. `Priority`: `P0` · `P1` · `P2`.
- Managed only by the `to-plan` / `implement` / `commit` / `to-pull-request` skills through the **`gh` CLI** (no GitHub MCP server), logged in as `idchrono` with a classic token holding scopes `repo, project, read:org` (`gh auth status`; user env `GH_TOKEN` or `gh auth login`). Bodies are passed with `--body-file .tmp/gh/<name>.md`, never inline.
- Constants, field meanings and `gh` recipes: `.agents/skills/to-plan/github-tracker.md`.

# Subagent dispatch

The harness never balances subagents across LLM providers on its own — a child without an explicit route inherits the parent's, so every child piles onto one provider. This rule is the single source for every dispatch of subagents by any agent of this repo — a one-off `subagent` call, any skill run (including [implement](.agents/skills/implement/SKILL.md)), `agent()` calls in a workflow script:

- **Discover, never hardcode.** Before the session's first children, list the subagent LLM routes the runtime offers (`list_subagent_models`) and route children by the ids discovery returns; the set differs per machine and session.
- **Route by the exact model id from the provider lookup.** The no-arg `list_subagent_models` prints `provider-id — provider name`, and that *name* is display text — it can differ from the model id (seen: name `128-qwen38-flash-next`, model id `128-qwen3.8-flash-next`). The `provider`/`model` pair for a delegation call comes only from the same call made **with `provider` set**, which lists that provider's exact model ids. A name copied from the no-arg list fails the session route allow-list with `child LLM route "…" is not allowed for this Session` — that is a wrong id, not policy: retry with the exact pair before invoking the degradation rule.
- **Explicit route on every dispatch call.** Every child MUST be started with the exact `provider`/`model` pair passed in the delegation call itself — omitting the pair is a dispatch defect, not "the default": it silently inherits the parent's route and piles the whole run onto one provider while nothing fails. Writing a route into `PROGRESS.md` / a dispatch log is valid ONLY when that exact pair was actually sent in the call — a recorded intent is not a route, and a run whose log names routes the calls never carried must re-dispatch, not re-log. With N providers running, no N+1-th concurrent child on a route already taken: when the runtime has exactly two providers, at most one child per provider runs at a time.
- **Spread.** Children starting together go to *different* providers; successive dispatches rotate through the providers round-robin rather than piling onto one. A running child keeps the route it started on.
- **Slots are finite.** A session caps active children — an over-cap dispatch fails with `subagent limit reached`. Queue the remaining zones and dispatch into freed slots on the completion notices; don't busy-poll agent status, and never interrupt a running child to squeeze another in.
- **Forks are exempt.** A forked child inherits the parent's route for context reuse and cannot be re-routed; use a fresh child when spreading matters.
- **Degradation is stated once.** If the runtime offers a single provider or rejects a *correct* per-child route (verified per the exact-id rule), say so once and continue with the defaults — never re-probe the rejected route per dispatch.
