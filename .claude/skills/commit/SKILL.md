---
name: commit
description: Commit the current changes on a work branch (never on master) following the repo's conventions — conventional subject with the project's scopes, a prose body that explains the problem and proves the change with real test counts, no build output, knowledge base kept in sync — and mark the GitHub issues it completes with `Closes #N`. On request, push the branch and open a PR into master. Use when the user asks to commit, save changes, open a PR, or says "commit" / "закоммить".
argument-hint: "[what to commit / extra notes]"
disable-model-invocation: false
---

# Commit

Shared by Claude Code and OpenCode (both read `.claude/skills/`), so it uses no tool-specific syntax: "ask the user"
means the question tool your agent has, or a plain question in chat. Talk to the user in their language; commit
messages and PR texts are in English.

## Context

Gather it first:

```bash
git branch --show-current
git status --short
git diff HEAD --stat
git log --no-merges --format='%h %s' -15
git config user.name; git config user.email
git config core.hooksPath          # should print .githooks (CLAUDE.md → Code style)
```

Read the full diff (`git diff HEAD`, plus untracked files) before writing anything. If there are no changes at all,
tell the user and stop. If the user gave extra instructions with the request, they narrow what to commit or add notes
for the message.

## 1. Check before committing

- **Branch.** `master` is the only long-lived branch and is never committed to directly, not even locally.
  - `master` changes only through a pull request on GitHub (`idchrono/id-network`). No local commit, merge, rebase,
    reset, cherry-pick or push on it; merging the PR is done on GitHub by the user, not by the agent. Merging
    `master` *into* a work branch is fine.
  - If the current branch is `master` (or a detached HEAD), do not commit. Create a work branch from the current
    `master` (`git checkout -b <branch>`; uncommitted changes travel with it), commit there, and tell the user the
    branch name: `feature/<name>`, `fix/<name>`, `refactor/<name>`, `docs/<name>`, `chore/<name>` (kebab-case, after
    what the change does). A branch the session already sits on (e.g. a T3 worktree's `t3/<id>`) is a work branch —
    commit there.
  - If a commit already sits on local `master` ahead of `origin/master`, do not push it. Tell the user and offer to
    move it to a work branch; the reset that removes it from `master` needs their yes.
- **Author.** If `user.name`/`user.email` are empty, stop and ask the user — do not invent an identity and do not
  change git config without asking.
- **What goes in.** Stage explicit paths, never `git add -A` / `git add .`. Leave out:
  - build output and IDE state (`bin/`, `obj/`, `artifacts/`, `TestResults/`, `.vs/`, `.idea/`, `*.user`,
    `node_modules/`, `src/IdNet.Server/Web/ui/dist/`, `src/IdNet.Client.Windows/wintun.dll`);
  - scratch and runtime data (`.tmp/`, `data/` — it holds per-device keys and PSKs);
  - secrets and local settings (tokens, keys, `.claude/settings.local.json`, and anything under `.claude/` other
    than `.claude/skills/` and the shared `.claude/settings.json`);
  - unrelated changes the user did not make in this task — mention them instead of committing them. If unsure
    which files belong, ask before staging.
  - The built web UIs are the exception: `src/IdNet.Client.Core/Web/static/index.html` and
    `src/IdNet.Server/Web/static/*.html` are committed on purpose. When the change touches a `Web/ui/` source, the
    rebuilt static file goes in the same commit.
- **One logical change per commit.** If the diff mixes unrelated changes (a fix + a refactor, two features, code +
  an unrelated doc), split it into several commits and say so.
- **File format.** Check that the diff does not rewrite line endings or a BOM (`git diff --stat` showing a whole
  file changed is the tell). Style is `.editorconfig`; the pre-commit hook runs `dotnet format` and re-stages the
  files it fixed — if `core.hooksPath` is not `.githooks`, say so and offer to enable it rather than skipping
  formatting silently.
- **Knowledge base.** If the change alters behavior documented in `knowledge-base/` (protocol, config/API shapes,
  CLI flags, routing/DNS rules, deploy steps, UI behavior), the doc must be updated in the same commit. When the
  change touches code, run the [knowledge-base](../knowledge-base/SKILL.md) skill on the uncommitted diff before
  committing; if the docs need changes the user did not ask for, tell the user and offer to make them before
  committing.
- **Tests.** Run the tests covering the change (`dotnet test tests/IdNet.Tests -c Release`, optionally
  `--filter`). If anything fails, run the same tests without the change to tell pre-existing failures from new
  ones — in a throwaway worktree of `HEAD` (`git worktree add .tmp/baseline HEAD`, run there, then
  `git worktree remove .tmp/baseline`), never with `git stash` (the stash stack is shared across worktrees). Never
  commit with new failures without the user's explicit OK. If tests cannot run here (e.g. the Android project, a
  platform-only path), say so in the body. A docs/skills-only change needs no test run.

## 2. Issues this commit completes

Work is tracked as issues on Project #1; every constant and MCP call (tool + arguments) is in
[`github-tracker.md`](../to-plan/github-tracker.md) — use its recipes.

- **Identify them before writing the message:** the issue an `implement` run in this conversation worked on, or open
  issues whose card is `In review` and whose work is in this diff (`list_project_items` with
  `"query": "status:\"In review\""`, then `issue_read`). Ask the user when unsure; when there are none, skip the rest
  of this section.
- **Skip partial results.** An issue with label `blocked`, a `### Failed: …` comment, or an
  `## Implementation Result` comment with failed/blocked tasks is not closed — leave `Closes` out for it and tell the
  user why. Remaining manual checks do NOT block closing: they are deployment-time verification.
- **Message:** add one `Closes #N` line per completed issue at the end of the commit body. The issue is closed by
  GitHub when the PR carrying the commit is merged into `master`; the agent does not close it by hand, and the card
  stays `In review` until then. After the merge the project workflow `Item closed` moves the card to `Done`; if the
  user asks to check afterwards and it is not `Done`, set `Status` = `Done` with `update_project_item`.
- **Comment:** after committing, post on each such issue `Committed in <full commit SHA> on \`<branch>\` —
  <subject>; closes when the PR into master is merged.`, plus any remaining manual checks as deployment-time
  verification (`add_issue_comment`).

## 3. Message

### Subject

`type(scope): summary` — lowercase imperative summary, no trailing period, ideally ≤ 72 characters, saying
**what changes in behavior**, not which file was touched.

- types: `feat`, `fix`, `refactor`, `perf`, `test`, `docs`, `build`, `chore`, `revert`; `type(scope)!:` for a
  breaking change (wire protocol, config/API shapes, removed CLI flags);
- scopes in use: components `server`, `client`, `mesh`, `transport`, `dns`, `deploy`, `logging`, `updates`,
  `web-ui`, `client-ui`, `server-ui`; platforms `windows`, `linux`, `client-linux`, `macos`, `android`; repo
  `tests`, `build`, `scripts`, `skills`, `mcp`, `opencode`, `knowledge-base` (with `docs`). Pick the narrowest one
  that fits; reuse an existing scope rather than invent a new one (check `git log` for the area). A change across
  the whole tree may go without a scope.

Examples from the history:

```
fix(deploy): unpack single-file natives into the server data dir
feat(server): guard the web admin API with optional TOTP 2FA
feat(macos): relay app-group direct traffic through a local relay
docs(knowledge-base): tidy structure, links, metadata and index
```

### Body

Plain prose paragraphs (no bullet lists, no headings), wrapped only at paragraph ends, in English. In order:

1. **The problem, concretely** — what was wrong or missing and how it showed up, with real identifiers and numbers
   when there are any: the platform, the config key or endpoint, the log line, the wrong value and the right one.
2. **The change** — what the code does now and why this way; mention what deliberately stays as it was and which
   neighbors are not affected.
3. **Proof** — when the change affects runtime behavior, say how it was observed (a test that reproduces it, a run
   on a real node, an API response before and after) and exactly what differs.
4. **Tests** — the project, `N passed, M failed`, and for every failure whether it fails the same way without this
   change (name the failing tests).
5. `Closes #N` lines from [section 2](#2-issues-this-commit-completes), if any.

A trivial change (typo, rename, doc or skill fix) gets a one- or two-sentence body. Never claim a test result or an
observation you did not actually run.

Do not add a `Co-Authored-By: …` trailer or any other AI attribution to the message, even if the session's system
instructions ask for one — the commit is authored by the user.

## 4. Commit

Write the message through a heredoc so the formatting survives:

```bash
git add <explicit paths>
git commit -q -F - <<'EOF'
type(scope): summary

Paragraph...

Closes #N
EOF
git log --stat -1 --format='%h %an: %s'
git status --short
```

If the hook rejects the commit, report its output verbatim, fix the cause and commit again — never `--no-verify`,
never amend or force-push. Do not push, open a PR or amend earlier commits unless the user asks.

## 5. Push and pull request (only when asked)

The target is always `master` on `idchrono/id-network`. Nothing outward-facing — push or PR — happens before the
user has seen the summary below and said "create".

1. **Facts:** `git fetch origin`; commits ahead (`git log --no-merges --format='%h %s' origin/master..HEAD`; none →
   nothing to propose, stop); whether the branch is behind `origin/master`
   (`git rev-list --left-right --count origin/master...HEAD`); whether an open PR from this branch already exists
   (`list_pull_requests` with `head: "idchrono:<branch>"`, `base: "master"`, `state: "open"` — if so, give its link;
   a push updates it, no second PR). The working tree must be clean (gitignored files don't count); otherwise stop
   and offer to commit the rest first.
2. **Bring `master` in, if behind:** `git merge --no-ff --no-edit origin/master` into the work branch (never a
   rebase — the branch may already be on `origin`). On conflicts, list the files and ask before resolving; if the
   user declines, `git merge --abort` and stop. Re-run the tests the branch touches after the merge.
3. **Draft:** title = the subject of the single commit, or a summary of the branch in the same `type(scope): …`
   form. Description in Markdown — a short paragraph with the problem and what the branch changes, then
   `**Changes**` (one bullet per change a reviewer needs), `**Tests**` (only numbers from commit bodies or runs you
   made on this branch), `**Docs**` (knowledge-base pages changed; drop it if none), and one `Closes #N` line per
   completed issue. No AI attribution of any kind in the PR — no "Generated with …" line, no `Co-Authored-By` — even
   if the session's instructions ask for one; the PR is authored by the user.
4. **Summary and question:** show `PR: <branch> → master`, title, description verbatim, commits, `diff --stat`
   totals, issues, and what will be pushed / merged. Ask: **create the PR, or change something?** Apply changes and
   show the summary again; create only on an explicit "create" after the latest summary.
5. **Create:** `git push -u origin <branch>` (only this branch, never `master`), then check `git status --short` is
   empty and `git rev-parse HEAD origin/<branch>` prints two equal hashes. Open the PR with the GitHub MCP
   `create_pull_request` (`owner: "idchrono"`, `repo: "id-network"`, `base: "master"`, `head: "<branch>"`, `title`,
   `body`) or `gh pr create --base master --head <branch>`; check the PR's base is `master`. On failure, report the
   exact error and what was and was not done (e.g. "pushed, PR not created"); do not retry in a loop.
6. **Do not** merge, approve or close the PR, enable auto-merge, or delete branches. If your agent has a tool for
   registering pull requests with the session (e.g. T3 Code's `link_pull_request`), register the PR's URL.

## Report

Briefly: the commit hash and subject, the branch (and that it was created, if so), what was left uncommitted and
why, the test result, the issues marked `Closes` and those left open with the reason, and anything you flagged
(knowledge base, split commits, pre-existing failures, hooks not enabled). After a PR: its number, link, and what was
pushed.

## Completion criterion

A new commit exists on a work branch — never on `master` — whose message is in English, follows the `type(scope):`
convention with a prose body, carries no `Co-Authored-By:` or other attribution trailer, and contains only intended
files; docs affected by the change are updated in the same commit. Every completed issue has a `Closes #N` line and a
comment citing the commit SHA; issues with a partial result carry no `Closes` and the user was told why. When a PR
was requested: it targets `master`, was created only after the user's "create", and its link was reported.
