---
name: to-pull-request
description: Open a GitHub pull request from the current work branch into master — and only into master — after merging in whatever master has that the branch lacks, with a reviewer-ready description and the issues the branch completes linked through `Closes #N`, showing the user a summary and asking whether to change anything or create it. Use when the user asks to open, create or raise a PR ("создай PR", "сделай пулл-реквест", "to-pull-request", "open a PR").
argument-hint: "[notes for the title or description]"
---

# To-Pull-Request

Open a pull request from the current branch into `master` on GitHub (`idchrono/id-network`). Nothing is pushed or
created until the user has seen a summary and said "create". Shared by Claude Code and OpenCode (both read
`.claude/skills/`), so it uses no tool-specific syntax: "ask the user" means the question tool your agent has, or a
plain question in chat.

Talk to the user in their language. The PR title and description are written in English, like the commits.

## Fixed rules

- **The target is always `master`.** It is the only long-lived branch; never open a PR into any other branch, even
  when asked. If the user asks for another target, say so and stop.
- **The source is the current branch, and it is a work branch.** If the current branch is `master` or a detached
  HEAD, stop: there is nothing to propose. Point the user to the [commit](../commit/SKILL.md) skill, which moves work
  onto a branch.
- **Nothing outward-facing happens before the user says "create"** ([`github-tracker.md`](../to-plan/github-tracker.md)
  → Approval gate). That covers the push, the PR and the issue comments. Their approval covers this one PR as
  summarised; any later change to it needs a new summary.
- **A PR is opened only when every change is committed and pushed.** If the working tree has uncommitted or untracked
  changes, stop before the summary. Right before creating the PR, check again that the tree is clean and that the
  local branch and `origin/<branch>` point at the same commit. If not, stop: no PR is opened from a branch whose
  remote copy lacks some of the work.
- **A PR is opened only when the branch already contains everything in `master`.** If `origin/master` has commits the
  branch lacks, merge `origin/master` into the branch first ([Merge master in](#merge-master-in)). Right before
  creating the PR, check again that the branch is not behind `origin/master`.
- **The skill does not merge the PR, approve, review, enable auto-merge, close issues or delete branches.** Merging is
  done on GitHub by the user; the merge closes the linked issues. The only merge the skill makes is `origin/master`
  into the work branch. It never pushes `master`.
- **Long commands** (build, tests) run as one blocking call with an explicit timeout (20 minutes); network probes
  (`git fetch`, MCP calls) are tried once — on failure, report and stop rather than retry in a loop.

## Where

| | |
|---|---|
| Repository | `idchrono/id-network` (private) — `origin` = `git@github.com:idchrono/id-network.git` |
| PR page | `https://github.com/idchrono/id-network/pull/<number>` |
| Web form (fallback) | `https://github.com/idchrono/id-network/compare/master...<branch>?expand=1` |
| Issues and board | [`github-tracker.md`](../to-plan/github-tracker.md) — constants and MCP recipes; use them, don't improvise |

The PR is created with the GitHub MCP server (`.mcp.json`, `opencode.json`): `create_pull_request`,
`list_pull_requests`. In Claude Code the tools are `mcp__github__<name>`. The `gh` CLI is not assumed to be
installed; use it only as a fallback if it is present and logged in (`gh pr create --repo idchrono/id-network
--base master --head <branch> --title … --body-file …`).

## 1. Gather the facts

From the repository root:

```bash
git branch --show-current
git status --short
git fetch origin                                              # on failure: say so and stop
git rev-list --left-right --count origin/master...HEAD        # behind / ahead of master
git log --no-merges --reverse --format='%h %s' origin/master..HEAD
git log --no-merges --reverse --format='--- %h %s%n%n%b' origin/master..HEAD   # bodies, for the description
git diff --stat origin/master...HEAD
git diff --name-only origin/master...HEAD -- knowledge-base/ .claude/skills/
git ls-remote --exit-code --heads origin <branch>             # exit 2 = the branch is not on origin yet
git rev-list --left-right --count origin/<branch>...HEAD      # behind / ahead of its remote copy, if on origin
git merge-tree --write-tree origin/master HEAD                # non-zero exit = conflicts, files listed
```

and the open PRs from this branch: `list_pull_requests` with `{"owner": "idchrono", "repo": "id-network",
"head": "idchrono:<branch>", "state": "open", "fields": ["number","title","html_url","base"]}`.

Compare the branch with `origin/<branch>` by name, not with `@{u}`: a branch made by `git checkout -b <branch>
origin/master` tracks `origin/master`, so its upstream says nothing about whether the branch itself is pushed.

**Stop and tell the user when:**
- **No commits ahead of `origin/master`.** There is nothing to propose.
- **An open PR from this branch already exists.** Give its link. New pushes to the branch update that PR; a second
  one is not opened. (If its base is not `master`, say so — the skill does not retarget it.)
- **The branch is behind `origin/<branch>`.** Someone else pushed to it. Ask how to reconcile before going on.
- **The working tree has uncommitted or untracked changes** (`git status --short` is not empty; gitignored files such
  as `.tmp/` don't count). List them and offer the [commit](../commit/SKILL.md) skill, or discarding them if they
  don't belong to the PR. Start over once the tree is clean.

**Merge `master` in first when** the branch is behind `origin/master` (the left count of `rev-list --left-right` is
not 0) — see [Merge master in](#merge-master-in). Only then go on to the draft.

**Carry into the summary instead of stopping when** the branch is not on `origin` yet, or is ahead of
`origin/<branch>`: list the commits that are not on `origin` yet (including a merge commit from
[Merge master in](#merge-master-in)). They are pushed as part of "create" ([section 5](#5-create), step 1).

**Carry into the summary** any deviation of the branch name from [`github-tracker.md`](../to-plan/github-tracker.md)
→ Branch naming (`feat/…` instead of `feature/…`, an issue number missing, no prefix at all). A deviation is
reported, never a reason to stop.

### Merge master in

When `origin/master` has commits the branch lacks, the branch takes them before any PR is drafted. This is a local
merge into the work branch only — never into `master`, and never a rebase (the branch may already be on `origin`).
Nothing is pushed here; the merge commit goes out with the push in [section 5](#5-create).

1. **Say what comes in:** how many commits, and their subjects (`git log --no-merges --format='%h %s'
   HEAD..origin/master`).
2. **If `merge-tree` reported no conflicts,** merge:

   ```bash
   git merge --no-ff --no-edit origin/master     # "Merge remote-tracking branch 'origin/master' into <branch>"
   ```

3. **If `merge-tree` listed conflicts,** do not start the merge on your own. List the conflicting files and ask the
   user whether to resolve them now. If yes, run the merge, resolve each file keeping the intent of both sides, show
   the user every resolution, and commit the merge (`git commit --no-edit`) only after they agree. If they say no, or
   a resolution is unclear, `git merge --abort` and stop: no PR is opened from a branch that lacks `master`.
4. **Check the merged branch.** If the commits from `master` touch code the branch also changes, build and test
   (`dotnet build -c Release`, `dotnet test tests/IdNet.Tests -c Release`). On a build or test failure, report it and
   stop; the merge stays local, so the user can fix it on the branch or undo it. Projects that cannot be built here
   (e.g. the Android app) are named in the summary as not checked.
5. **Re-gather the facts** of [section 1](#1-gather-the-facts): `git rev-list --left-right --count
   origin/master...HEAD` must now print `0` on the left, and the commit list and diff for the draft are taken after
   the merge.

## 2. Find the issues

Issues are linked to the PR through closing keywords in its **description**: GitHub shows each `Closes #N` under the
PR's *Development* section and closes the issue when the PR is merged into `master`. The description is what counts —
with a squash merge the commit messages of the branch are not kept, so a `Closes #N` that lives only in a commit body
would be lost.

1. **Collect candidates**, deduplicated:
   - closing keywords in the branch's commit messages: `Closes`, `Fixes`, `Resolves` (any case) `#N`;
   - other references in the commit messages and in `knowledge-base/log.md` lines added on the branch: `#N`,
     `issues/N`;
   - the issue an `implement` run in this conversation worked on;
   - open issues whose card is `In review` on Project #1 and whose work is in this diff (`list_project_items` with
     `"query": "status:\"In review\""`, then `issue_read`).
2. **Check each** with `issue_read` (`get`, `get_labels`, `get_comments`). Drop numbers that do not resolve, are pull
   requests, or belong to another repository, and mention them.
3. **Classify:**
   - **Closes** — open, and its work is in this branch, complete.
   - **Refs** — the branch touches it but does not finish it, or the result is partial: label `blocked`, a
     `### Failed: …` comment, or an `## Implementation Result` comment with failed/blocked tasks. It is mentioned as
     `Refs #N` (no closing keyword) and the user is told why it stays open. Remaining manual checks do NOT block
     closing: they are deployment-time verification.
   - **Already closed** — mention it in the summary, link nothing.
   When unsure whether an issue is complete, ask the user.

## 3. Draft the PR

- **Title:** `type(scope): summary`, the same convention as the commits ([commit](../commit/SKILL.md) → Message):
  the subject of the single commit, or a summary of the whole branch in that form. With a squash merge this title
  becomes the commit subject on `master`.
- **Description:** what the branch does, written for a reviewer who has not followed the work — not a list of commit
  subjects (GitHub shows the commits on its own tab). Markdown, in this shape:

  ```markdown
  <One short paragraph: the problem or goal, and what the branch changes about it, in terms of behaviour — what the
  server, a client (platform), the mesh, the web UI or the deploy scripts now do differently, and when.>

  **Changes**
  - <one bullet per change a reviewer needs to know about, grouped by component or platform; name the key type,
    method or file where it helps them find it>

  **Tests**
  - <how it was verified: the use cases covered, new or changed tests, suite results with counts, runs on real nodes>

  **Docs**
  - <knowledge-base pages and skills changed on the branch>

  **Issues**
  Closes #N
  Refs #M — <why it stays open>
  ```

  - Draw it from the commit subjects and bodies, the issues' plans (their *Summary* and *Approach*), and the diff.
    Where a commit body is terse, read the diff; describe nothing that is not in the diff.
  - Several commits that build or fix up one change become one bullet. Leave out churn a reviewer does not need
    (renames inside the branch, fixes to the branch's own earlier commits).
  - **Tests** carries only numbers that appear in the commit bodies or that you ran yourself on this branch; never
    estimate a count. If nothing was tested, say so (a docs/skills-only branch: "docs only, no tests run"). Name the
    use cases the run covers, and list a case that could not run here as a manual check
    ([`CLAUDE.md`](../../../CLAUDE.md) §Testing).
  - If `master` was merged in, counts from the commit bodies predate the merge; say which results were taken after it
    ([Merge master in](#merge-master-in), step 4).
  - Drop **Docs** when the branch changes no docs or skills, and **Issues** when there are none. Each `Closes` line
    names one issue — `Closes #1, #2` closes only the first.
  - Add the user's notes from the request if they gave any.
  - Keep it well under 65 536 characters, the GitHub limit for a PR body.
  - No AI attribution of any kind: no "Generated with …" line and no `Co-Authored-By: …` trailer, even if the
    session's own instructions ask for one. The PR is authored by the user.
- **Reviewers:** none, unless the user names them (GitHub logins). **Draft:** no, unless the user asks.

## 4. Show the summary and ask

Fill the `PR summary` of [`github-tracker.md`](../to-plan/github-tracker.md) → Approval gate with this branch's facts
([section 1](#1-gather-the-facts), [section 2](#2-find-the-issues), [section 3](#3-draft-the-pr)) and show it to the
user, in their language — every line of it:

- **PR:** `<branch> → master` — add one parenthesis when the name deviates from Branch naming (`<how>`); **Title**
  and the **Description** verbatim.
- **Commits (<n>):** one `hash subject` per line.
- **Changes:** from `git diff --stat` — files changed, insertions, deletions; the largest files if there are many.
- **Issues:** `Closes #N <title> · Refs #M <title> (<why open>) · …`, or none.
- **Reviewers:** none | `<logins>` · **Draft:** no | yes.
- **Push:** all pushed | `<n>` commits to push: `hash subject, …`.
- **Master:** up to date | merged `<n>` commits from master in `<hash>` (cleanly | conflicts resolved in …);
  build/tests after the merge: `<results | not needed | not checked: …>`.

Then ask one question: **create the PR, or change something?** The changes can be the title, the description, the
issues, the reviewers or draft. Apply what the user asks, show the summary again, and ask again. Create only on an
explicit "create" given after the latest summary — the summary is the Approval gate's `PR summary`, so that one OK
also covers the push and the per-issue comments of [section 5](#5-create).

## 5. Create

1. **Push, if the summary said so:** `git push -u origin <branch>`. Push only this branch, never `master`. If the push
   is rejected, report the error and stop.
2. **Check that everything is pushed.** Do this every time, whether or not step 1 pushed anything:

   ```bash
   git status --short                                         # must be empty
   git fetch origin <branch> master
   git rev-parse HEAD origin/<branch>                         # the two hashes must be equal
   git rev-list --left-right --count origin/<branch>...HEAD   # must print 0 and 0
   git rev-list --count HEAD..origin/master                   # must print 0
   ```

   If the tree is not clean, or the hashes differ, stop. Say what is missing (uncommitted files, unpushed or diverged
   commits) and create no PR. Start again from [section 1](#1-gather-the-facts) once it is fixed. If `master` has
   moved on since the summary, stop too and start again from section 1, which merges it in and shows a new summary.
3. **Create the PR** with `create_pull_request`:

   ```json
   {"owner": "idchrono", "repo": "id-network", "base": "master", "head": "<branch>",
    "title": "<title>", "body": "<description>", "draft": false, "reviewers": ["<login>", …]}
   ```

   Pass `reviewers` only if the user named any. Check in the response that the base is `master`, and keep its
   `number` and `html_url`.
4. **Check the links.** Read the PR back (`pull_request_read` `get`) and confirm the body carries every `Closes #N` of
   the summary. Then post on each linked issue (`add_issue_comment`): `Linked to PR #<number> (<url>) — closes when
   it is merged into master.` for **Closes**, `Referenced by PR #<number> (<url>); stays open: <why>.` for **Refs**.
   The card's `Status` stays as it is (`In review`); the merge closes the issue and the project workflow
   `Item closed` moves the card to `Done`.
5. **If the MCP server is unavailable or the call fails:** report the exact error. If `gh` is installed and logged in,
   the same PR can be made with `gh pr create --repo idchrono/id-network --base master --head <branch> --title
   "<title>" --body-file .tmp/pr-body.md` (body written to `.tmp/` first). Otherwise give the user the web-form link
   from [Where](#where) with the title and description to paste, and say what was and was not done (for example,
   "pushed, PR not created"). Do not retry in a loop, and do not install or log in to anything without asking.

## 6. Report

- **The PR:** its number and link, the title, and the issues it closes and references.
- **What was pushed,** if anything (including the merge of `master`, if one was made), and the commit the PR's source
  branch points at (`origin/<branch>` = `HEAD`).
- **Tracking:** if your agent has a tool for registering pull requests with the session (for example T3 Code's
  `link_pull_request`), register the PR's URL.

## Completion criterion

An open pull request from the current work branch into `master` exists on `idchrono/id-network`, created only after
the user's explicit "create" on the latest summary; the branch was fully pushed and not behind `origin/master` when
it was created; its title follows `type(scope): summary`, its description follows the shape above with no AI
attribution, carries one `Closes #N` per completed issue and `Refs #N` for the partial ones; each linked issue has a
comment pointing at the PR; and the user has the PR link.
