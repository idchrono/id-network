---
name: commit
description: Commit the current changes on a work branch (never on master) following the repo's conventions — conventional subject with the project's scopes, a prose body that explains the problem and proves the change with real test counts, no build output, knowledge base kept in sync — and mark the GitHub issues it completes with `Closes #N`. Use when the user asks to commit, save changes, or says "commit" / "закоммить".
argument-hint: "[what to commit / extra notes]"
disable-model-invocation: false
---

# Commit

Shared by the repo agents — DeepSeek Harness and other AGENTS.md-standard tools read `.agents/skills/` — so it uses no tool-specific syntax: "ask the user"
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
git config core.hooksPath          # should print .githooks (AGENTS.md → Code style)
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
    branch name — named by [`github-tracker.md`](../to-plan/github-tracker.md) → Branch naming: `<prefix>/<N>-<slug>`
    when the commit finishes an issue, otherwise `<prefix>/<slug>`, kebab-case after what the change does. A branch
    the session already sits on (e.g. a T3 worktree's `t3/<id>`) is a work branch — commit there.
  - If a commit already sits on local `master` ahead of `origin/master`, do not push it. Tell the user and offer to
    move it to a work branch; the reset that removes it from `master` needs their yes.
- **Author.** If `user.name`/`user.email` are empty, stop and ask the user — do not invent an identity and do not
  change git config without asking.
- **What goes in.** Stage explicit paths, never `git add -A` / `git add .`. Leave out:
  - build output and IDE state (`bin/`, `obj/`, `artifacts/`, `TestResults/`, `.vs/`, `.idea/`, `*.user`,
    `node_modules/`, `src/IdNet.Server/Web/ui/dist/`, `src/IdNet.Client.Windows/wintun.dll`);
  - scratch and runtime data (`.tmp/`, `data/` — it holds per-device keys and PSKs);
  - secrets and local settings (tokens, keys, `.agents/settings.local.json`, and anything under `.agents/` other
    than `.agents/skills/` and the shared `.agents/settings.json`);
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
- **Risk.** Classify the diff per [`change-risk`](../../../knowledge-base/guides/change-risk.md) (AGENTS.md §Change risk): ripgrep the blast radius of each changed public or shared symbol, check test protection; a HIGH change is stated in the report and named in the body, not buried.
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
  platform-only path), say so in the body. A docs/skills-only change needs no test run. What a change must test is
  the rule in [`AGENTS.md`](../../../AGENTS.md) §Testing; this section only covers running the suite.

## 2. Issues this commit completes

Work is tracked as issues on Project #1; every constant and `gh` CLI call (command + flags) is in
[`github-tracker.md`](../to-plan/github-tracker.md) — use its recipes.

- **Identify them before writing the message:** the issue an `implement` run in this conversation worked on, or open
  issues whose card is `In review` and whose work is in this diff (`gh project item-list` with
  `--query 'status:"In review"'`, then `gh issue view`). Ask the user when unsure; when there are none, skip the rest
  of this section.
- **Skip partial results.** An issue with label `blocked`, a `### Failed: …` comment, or an
  `## Implementation Result` comment with failed/blocked tasks is not closed — leave `Closes` out for it and tell the
  user why. Remaining manual checks do NOT block closing: they are deployment-time verification.
- **Message:** add one `Closes #N` line per completed issue at the end of the commit body. The issue is closed by
  GitHub when the PR carrying the commit is merged into `master`; the agent does not close it by hand, and the card
  stays `In review` until then. After the merge the project workflow `Item closed` moves the card to `Done`; if the
  user asks to check afterwards and it is not `Done`, set `Status` = `Done` with `gh project item-edit`.
- **Comment:** after committing, show the comment(s) you will post on each such issue — `Committed in <full commit SHA> on \`<branch>\` —
  <subject>; closes when the PR into master is merged.`, plus any remaining manual checks as deployment-time
  verification — and post them with `gh issue comment` only after the user's OK
  ([`github-tracker.md`](../to-plan/github-tracker.md) → Approval gate). The `Closes #N` lines themselves are
  local — the issue closes on the PR merge, not on the commit — but state them in the commit summary so the user
  sees what is about to close.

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
   change (name the failing tests); name the use cases of the changed code the run covers.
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

Do not push or open a PR unless the user asks. When asked, use the [to-pull-request](../to-pull-request/SKILL.md)
skill: it pushes only the work branch, merges `origin/master` in if needed, links the completed issues with
`Closes #N` in the PR description and opens the PR into `master` on GitHub after the user has approved a summary.
Never push `master`.

## Report

Briefly: the commit hash and subject, the branch (and that it was created, if so), what was left uncommitted and
why, the test result, the issues marked `Closes` and those left open with the reason, and anything you flagged
(knowledge base, split commits, pre-existing failures, hooks not enabled). After a PR: its number, link, and what was
pushed.

## Completion criterion

A new commit exists on a work branch — never on `master` — whose message is in English, follows the `type(scope):`
convention with a prose body, carries no `Co-Authored-By:` or other attribution trailer, and contains only intended
files; docs affected by the change are updated in the same commit. Every completed issue has a `Closes #N` line and a
comment citing the commit SHA, posted only after the user's OK on what it says; issues with a partial result carry no
`Closes` and the user was told why. When a PR was requested, it was opened through the to-pull-request skill.
