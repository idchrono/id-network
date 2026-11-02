<!-- gitnexus:start -->
# GitNexus — Code Intelligence

This project is indexed by GitNexus as **id-network** (3083 symbols, 8864 relationships, 265 execution flows).

> Index stale? Run `node .gitnexus/run.cjs analyze --index-only` from the project root — it auto-selects an available runner. No `.gitnexus/run.cjs` yet? Bootstrap with `npx`, `bunx`, or `pnpm dlx` — e.g. `bunx gitnexus@latest analyze` (npm 11 npx crash; #1939).

## Always Do

- **MUST run impact before editing.** Use `impact({target: "symbolName", direction: "upstream"})` or `node .gitnexus/run.cjs impact "symbolName" --direction upstream --repo .`; report callers, processes, and risk. Never substitute grep for graph analysis.
- **MUST analyze graph changes before committing.** Use `detect_changes({scope: "all"})` (MCP) or `node .gitnexus/run.cjs detect-changes --scope all --repo .` (CLI fallback). `partial: true` or `truncated: true` is not a clean check — a zero means unseen, not unaffected; re-run it. For regression review: `detect_changes({scope: "compare", base_ref: "master"})` or `node .gitnexus/run.cjs detect-changes --scope compare --base-ref "master" --repo .`.
- MUST warn on HIGH/CRITICAL `risk` pre-edit; never use `riskSharedAxes` to waive a HIGH/CRITICAL `risk` warning. Compare File/symbol: MCP File omits axes; Graph-RAG expands File.
- **MUST treat `risk: UNKNOWN` as unresolved, not as low.** An empty caller set is not evidence the symbol is unused — it can also mean the callers are not resolvable by the index (plain-object property access, dynamic dispatch, cross-language calls). `impact` pairs `UNKNOWN` with a `riskNote` saying so. Confirm with a text search before treating the symbol as safe to change or delete; do not proceed on the strength of a zero.
- **MUST use `query({search_query: "concept"})` for concepts/flows, `context({name: "symbolName"})` for a named symbol, or `impact` for blast radius, on read-only callers, dependencies, imports, or execution flow.** Graph first; text search only for empty/`UNKNOWN`/literals.
- For security review, `explain({target: "fileOrSymbol"})` lists taint findings (source→sink flows; needs `analyze --pdg`).

## Never Do

- NEVER edit a function, class, or method before MCP/CLI impact analysis.
- NEVER ignore HIGH or CRITICAL risk warnings from impact analysis, and never read `UNKNOWN` as an all-clear — it means the walk could not answer, which is the one verdict that requires confirming by other means.
- NEVER rename symbols with find-and-replace — use `rename` which understands the call graph.
- NEVER commit before MCP/CLI graph change analysis.

## Resources

| Resource | Use for |
| --- | --- |
| `gitnexus://repo/id-network/context` | Codebase overview, check index freshness |
| `gitnexus://repo/id-network/clusters` | All functional areas |
| `gitnexus://repo/id-network/processes` | All execution flows |
| `gitnexus://repo/id-network/process/{name}` | Step-by-step execution trace |

## CLI

| Task | Read this skill file |
| --- | --- |
| Understand architecture / "How does X work?" | `.claude/skills/gitnexus-exploring/SKILL.md` |
| Blast radius / "What breaks if I change X?" | `.claude/skills/gitnexus-impact-analysis/SKILL.md` |
| Trace bugs / "Why is X failing?" | `.claude/skills/gitnexus-debugging/SKILL.md` |
| Rename / extract / split / refactor | `.claude/skills/gitnexus-refactoring/SKILL.md` |
| Tools, resources, schema reference | `.claude/skills/gitnexus-guide/SKILL.md` |
| Index, status, clean, wiki CLI commands | `.claude/skills/gitnexus-cli/SKILL.md` |

<!-- gitnexus:end -->

# Temporary files

All AI agents MUST use **`.tmp/`** (repo root) for any temporary or scratch files. Never create temp files elsewhere in the tree. The directory is gitignored; agents should create it on demand if missing.

# Code style

Style is defined in `.editorconfig`: spaces only (no tabs), 4-space indent for C#, braces required on single-line `if`/`while`/`for` bodies (`IDE0011 = error`). The pre-commit hook at `.githooks/pre-commit` runs `dotnet format IdNet.slnx whitespace style` and re-stages fixed files; enable it per clone with `git config core.hooksPath .githooks`.

# Testing

A test is evidence for how the code is meant to be used, never a deliverable of its own. The suite is `tests/IdNet.Tests` (`dotnet test tests/IdNet.Tests -c Release`), plus the web-UI vitest suite under `src/IdNet.Client.Core/Web/ui` and the fixtures in `tests/IdNet.Tests/goldens` and `tests/IdNet.Tests/Vectors`.

- **No tests for the sake of tests.** A test exists only to prove an acceptance criterion or guard a behaviour with real regression risk. No coverage filler, no tests of trivial code (getters, config plumbing, generated stubs), no assertion that merely restates the implementation. Litmus test: if deleting the test could never let a plausible bug ship, don't write it.
- **A test is a use case.** For every behaviour a change introduces or alters, name how that code is meant to be used — now or later: the real entry point, the realistic input (real wire format, config, payload, peer/device behaviour) and the observable outcome. Drive the test through that entry point and cover, as far as the environment allows, every such case. Don't mock away the thing under test, don't reach into private helpers, don't invent a scenario nobody runs.
- **A case that cannot run here is a manual check, not a fake test.** Platform-only paths, real devices and production deploys are listed as manual checks with the reason, never covered by a pretend unit test.

Plans and tasks phrase their acceptance criteria as those use cases, so a test proves a criterion rather than a line count.

# Project knowledge base

All project documentation lives in **`knowledge-base/`** (one file per concept, grouped by purpose into `core/`, `server/`, `clients/`, `features/<feature>/`, `guides/`; `README.md`, `index.md` and `log.md` at the root). It is the only knowledge directory — never create `knowledge/`, `docs/` or any parallel tree, and don't invent new top-level groups without updating the skill. Update it via the `knowledge-base` skill (`.claude/skills/knowledge-base/SKILL.md`); plans that reference docs point at `knowledge-base/<group>/<concept>.md`.

# Work tracking

Features, tasks and bugs are GitHub issues in **`idchrono/id-network`** (private), tracked on the board [Project #1 `id-network`](https://github.com/users/idchrono/projects/1) (user-owned, `owner_type: user`, `project_number: 1`). There is no `plans/` directory — never create one.

- **MUST get the user's OK before any GitHub write.** Show the exact draft / diff / comment / summary and wait for an explicit yes before creating or changing an issue or a PR, before closing an issue the agent started, and before posting comments, adding or dropping labels, moving board `Status` / `Priority`, or pushing a branch. Reads and local commits are not gated. Rule, batching and templates: `.claude/skills/to-plan/github-tracker.md` §Approval gate.
- **Branches follow one scheme** (`.claude/skills/to-plan/github-tracker.md` §Branch naming): `<prefix>/<N>-<slug>` when the branch implements an issue, `<prefix>/<slug>` when it does not; prefix `feature` / `fix` / `refactor` / `docs` / `chore` from the kind label, `feat/` never used, `t3/<id>` only a temporary worktree name. `commit` names new branches by it, `implement` brings the plan's branch to it, `to-pull-request` reports a deviation.
- Kind labels `feature` / `task` / `bug`; label `blocked` = `implement` stopped on a failure or a missing decision (reason in a comment).
- `Status`: Backlog = draft with open decisions · Ready = ready to implement · In progress = `implement` running · In review = finished, awaiting review / commit / PR merge into `master` · Done = issue closed. `Priority`: `P0` · `P1` · `P2`.
- Managed only by the `to-plan` / `implement` / `commit` / `to-pull-request` skills through the **`gh` CLI** (no GitHub MCP server), logged in as `idchrono` with a classic token holding scopes `repo, project, read:org` (`gh auth status`; user env `GH_TOKEN` or `gh auth login`). Bodies are passed with `--body-file .tmp/gh/<name>.md`, never inline.
- Constants, field meanings and `gh` recipes: `.claude/skills/to-plan/github-tracker.md`.
