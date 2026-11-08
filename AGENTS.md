# Workflow skills

Workflow skills (`commit`, `find-a-way`, `implement`, `knowledge-base`, `to-plan`, `to-pull-request`) are served by the **`dsh-skills-core`** plugin; this repo deliberately carries no copy of them under `.agents/skills/`. The skills read the project facts they need from this file.

# Code style

Style is defined in `.editorconfig`: spaces only (no tabs), 4-space indent for C#, braces required on single-line `if`/`while`/`for` bodies (`IDE0011 = error`). The pre-commit hook at `.githooks/pre-commit` runs `dotnet format IdNet.slnx whitespace style` and re-stages fixed files; enable it per clone with `git config core.hooksPath .githooks`.

# Change risk

Classify the change per `knowledge-base/guides/change-risk.md`. This repo's HIGH-base risk areas: wire/crypto/keys, control-plane state machine, platform integration, auth, persisted/wire shapes. A grep zero is *unknown*, not *unused* — confirm before deleting or re-signing anything. Nothing in this repo may require a code-graph tool again.

# Testing

The suite is `tests/IdNet.Tests` (`dotnet test tests/IdNet.Tests -c Release`), plus the web-UI vitest suite under `src/IdNet.Client.Core/Web/ui` and the fixtures in `tests/IdNet.Tests/goldens` and `tests/IdNet.Tests/Vectors`. The suite binds a fixed test port (7099), so build/test/restore runs of several agents on one tree must be serialized (the `implement` run's build lock).

# Project knowledge base

All project documentation lives in **`knowledge-base/`** — one file per concept, grouped by purpose into `core/`, `server/`, `clients/`, `features/<feature>/`, `guides/`; `README.md`, `index.md` and `log.md` at the root. Never create `knowledge/`, `docs/` or any parallel tree, and don't invent new top-level groups without updating the `knowledge-base` skill. Plans that reference docs point at `knowledge-base/<group>/<concept>.md`.

# Work tracking

Features, tasks and bugs are GitHub issues in **`idchrono/id-network`** (private), tracked on the board [Project #1 `id-network`](https://github.com/users/idchrono/projects/1) (user-owned, `owner_type: user`, `project_number: 1`). There is no `plans/` directory — never create one.

- Managed only by the `to-plan` / `implement` / `commit` / `to-pull-request` skills through the **`gh` CLI** (no GitHub MCP server), logged in as `idchrono` with a classic token holding scopes `repo, project, read:org` (`gh auth status`; user env `GH_TOKEN` or `gh auth login`).
