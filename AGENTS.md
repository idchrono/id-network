# Workflow skills

Workflow skills (`commit`, `find-a-way`, `implement`, `knowledge-base`, `to-plan`, `to-pull-request`) are served by the **`dsh-skills-core`** plugin; this repo deliberately carries no copy of them under `.agents/skills/`. The skills read the project facts they need from this file.

# Code style

Style is defined in `.editorconfig`: spaces only (no tabs), 4-space indent for C#, braces required on single-line `if`/`while`/`for` bodies (`IDE0011 = error`). The pre-commit hook at `.githooks/pre-commit` runs two separate `dotnet format` passes — `dotnet format IdNet.slnx whitespace` and then `dotnet format IdNet.slnx style` — and re-stages the files it fixed. A commit with a partially staged `.cs` or build/style file is refused — stage the whole file or move the unstaged part aside (never with `git stash`). Enable it per clone with `git config core.hooksPath .githooks`.

# Change risk

Classify the change per `knowledge-base/guides/change-risk.md`. This repo's HIGH-base risk areas: wire/crypto/keys, control-plane state machine, platform integration, auth, persisted/wire shapes. A grep zero is *unknown*, not *unused* — confirm before deleting or re-signing anything. Nothing in this repo may require a code-graph tool again.

# Testing

The suite is `tests/IdNet.Tests` (`dotnet test tests/IdNet.Tests -c Release`), plus the two web-UI vitest suites (`npm run test --workspace @idnet/client-ui` and `--workspace @idnet/server-ui`), `npm run lint --workspace @idnet/client-ui` (client-ui's eslint gate, #559 — server-ui has no lint script), the hermetic script harnesses (`bash scripts/tests/run-all.sh` — Linux bash or WSL; `pwsh -File scripts/tests/github-install.test.ps1` on Windows), `shellcheck --severity=warning` over every tracked shell script (`.githooks/pre-commit`, `install/*.sh`, `scripts/*.sh`, `scripts/tests/*.sh` — the server-rendered templates under `src/IdNet.Server/Web/installers/` are not valid shell until rendered, so they are out of scope) and the fixtures in `tests/IdNet.Tests/goldens` and `tests/IdNet.Tests/Vectors`. CI (`.github/workflows/ci.yml`) runs all of them on every PR and every push to `develop`; its `verify` job is the one pass/fail verdict over all of them, and the repository ruleset requires it for every merge into `develop` and `master` (keep the job name: the ruleset matches the check by it). The .NET SDK is pinned by `global.json` (the newest installed 10.0.x). Tests request OS-assigned ephemeral ports (0) and read the actual bound port from the live object, so test processes may run concurrently across worktrees; only build/test/restore runs of several agents on one tree still serialize on shared build outputs (the `implement` run's build lock). Tests that persist state put their files in a self-created owned subdirectory of the temp root (`TestTempDir`, #504): the state stores chmod the directory that holds their file, so a file directly under the temp root would aim that chmod at the root itself — denied when the root is owned by someone else. The suite passes with `TMPDIR` unset as well as pinned; CI keeps pinning `TMPDIR=${RUNNER_TEMP}` as a belt-and-braces.

# Releases

A release is a tag `YYYY.MM.DD.HHMM` (UTC) with **no `v` prefix**: `.github/workflows/release.yml` starts for tags that begin with a digit, and also for `v`-prefixed ones — admitted only so the tag-shape guard can refuse them with a red run instead of silence — and refuses any other shape, because clients compare the stamp ordinally. Releases are cut only from `master`: a tag on a commit of `master`'s first-parent chain publishes the stable release — `releases/latest`, which the install bootstraps and the clients' official update feed read; a tag on `develop` — or any other commit — is refused without publishing. A red run publishes nothing: re-run it on the same tag (no new tag); a refused `v…` tag is deleted (`git push --delete origin <tag>`) and the bare tag pushed. The release's pull requests wait for CI: the ruleset merges a PR into `develop` or `master` — the `develop` → `master` release PR and the `master` → `develop` sync PR included — only once `verify` passed on its head commit, so wait for the run (~6 min; repository auto-merge is off) instead of merging the moment the PR opens. The full mechanics are in [`knowledge-base/guides/deploy-run.md`](knowledge-base/guides/deploy-run.md#release-via-github-actions-the-official-client-update-feed-spec-378).

# Web UI demo mode

Both SPAs (and the server's public join page) have a **dev-only fixture backend** — the review surface for every UI change, for a human and for an agent. `npm run dev:demo --workspace …` sets `IDNET_UI_DEMO=1`, the Vite plugin answers `/api/*` from `demo/fixtures.ts` (the server demo also serves `/join/{token}` + `/status`), and `npm run build` / `npm test` never load it. Install once at the repo root with `npm ci` (Node 20+; one lockfile covers both workspaces).

| app | command | sign-in | state switches |
|---|---|---|---|
| client | `npm run dev:demo --workspace @idnet/client-ui -- --port 5201 --strictPort` → <http://localhost:5201/> | `?token=demo` | `IDNET_UI_DEMO_PLATFORM=android9`, `IDNET_UI_DEMO_PROFILES=none`, `IDNET_UI_DEMO_EXITNODE=1|degraded`, `IDNET_UI_DEMO_AUTOUPDATE=on|off|pinned`, `IDNET_UI_DEMO_LEAKGUARD=on|off`, `IDNET_UI_DEMO_LOST=guard|plain`, `IDNET_UI_DEMO_TEMP=none`, `IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable`, `IDNET_UI_DEMO_RESET=ok|leftovers`, `IDNET_UI_DEMO_BOOT=unavailable` |
| server | `npm run dev:demo --workspace @idnet/server-ui -- --port 5202 --strictPort` → <http://localhost:5202/> | type the token `demo` into the gate (no `?token=` boot path) | `IDNET_UI_DEMO_DEVICES=none`, `IDNET_UI_DEMO_SECURITY=off\|pending\|on`, `IDNET_UI_DEMO_LOGS=none`, `IDNET_UI_DEMO_BACKUPS=none\|unavailable`, `IDNET_UI_DEMO_BIND=restart\|failed`, `IDNET_UI_DEMO_TRUST=env`, `IDNET_UI_DEMO_EXIT=on\|pending\|degraded`, `IDNET_UI_DEMO_TEMP=none`, `IDNET_UI_DEMO_SERVERUPDATE=current\|available\|error\|unavailable\|updating` |

Rules for an agent doing UI work:

- A UI change is checked **in the demo**, at 1440 and 390 px, in the states the mock/approval covers — never reported as done from reading the code. The demo is deterministic (fixed seed, timestamps relative to start), so screenshots are comparable.
- Every visual claim comes with captures regenerated from the running demo: `node scripts/ui-visual-check.mjs` (client → `.tmp/docs/design/146-control-center/`) or `node scripts/ui-visual-check-server.mjs` (server → `.tmp/docs/design/155-server-control-center/`). The captures are task scratch under `.tmp/` — never committed.
- Every interface is a **Storybook primitive**: `npm run storybook` (port 6006) — add or update the primitive's story, and the page composite under the app's `storybook/` folder (`Server/Composites` renders the six server surfaces from the same fixtures). Page-specific stylesheets are not allowed; the server's `page-style-guard.test.ts` fails if one returns.
- After any Web UI change, regenerate the committed single-file bundles with `scripts/ui-build.sh`, which keeps `src/IdNet.Server/Web/static/favicon.ico` in place itself.

# Project knowledge base

All project documentation lives in **`knowledge-base/`** — one file per concept, grouped by purpose into `core/`, `server/`, `clients/`, `features/<feature>/`, `guides/`; `README.md`, `index.md` and `log.md` at the root. Never create `knowledge/`, `docs/` or any parallel tree, and don't invent new top-level groups without updating the `knowledge-base` skill. Plans that reference docs point at `knowledge-base/<group>/<concept>.md`.

`knowledge-base/log.md` carries `merge=union` in `.gitattributes`, so concurrent branches that add entries under the same day heading merge locally with both entries kept — never resolve a `knowledge-base/log.md` conflict by hand. GitHub's server-side merge ignores `.gitattributes` merge drivers, so when a PR shows `CONFLICTING` after `develop` moved, run `git merge origin/develop` locally (it resolves cleanly), push the branch, and wait for `verify`.

# Work tracking

Features, tasks and bugs are GitHub issues in **`idchrono/id-network`** (public), tracked on the board [Project #1 `id-network`](https://github.com/users/idchrono/projects/1) (user-owned, `owner_type: user`, `project_number: 1`). There is no `plans/` directory — never create one.

- Managed only by the `to-plan` / `implement` / `commit` / `to-pull-request` skills through the **`gh` CLI** (no GitHub MCP server), logged in as `idchrono` with a classic token holding scopes `repo, project, read:org` (`gh auth status`; user env `GH_TOKEN` or `gh auth login`).
