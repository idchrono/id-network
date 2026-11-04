# GitHub tracker reference

Shared constants and `gh` CLI recipes for the skills that track work in GitHub (`to-plan`, `implement`, `commit`, `to-pull-request`, `find-a-way`, `knowledge-base`). Change a recipe here, not in the skills. Every skill that writes to GitHub also obeys the **[Approval gate](#approval-gate)** below — it lives here, not in the skills — and every skill that creates or names a branch follows **[Branch naming](#branch-naming)**.

## Approval gate

**No GitHub write happens without the user's explicit OK on what will be sent.** Show the exact payload — draft, field diff, comment or summary — ask **one** question, and write only on a "yes". The rule holds even when the user's own message asked for the action. Approval covers exactly what was shown; any later change to it needs a new show.

**Gated:** issue create / update (title, body — including ticking acceptance-criteria boxes — labels, close / reopen), issue comments, board add / `Status` / `Priority` / remove, PR create / update (title, description, reviewers, draft), and `git push` of a work branch.

**Not gated:** reads (`gh issue list` / `view`, `gh pr list` / `view`, `gh project item-list` / `field-list` / `view`), local git operations (a commit is not a GitHub write), and merging a PR (done by the user in GitHub).

**Closing.** A close the agent starts (`gh issue close`) is gated. A close that happens because the PR carrying `Closes #N` is merged into `master` is not the agent's doing and needs no separate confirmation — but the `Closes #N` set is shown in the `PR summary`, since it is part of the PR body.

**Batching.** One show and one question per stage, not per call: when a stage touches several fields, or posts a comment together with a board move, it presents them as one package and the single answer covers it. `to-pull-request` gates once, on the `PR summary`, which also covers the push and the per-issue comments.

**Exception — `implement` has one upfront approval.** `implement` asks a single approval question: before dispatching its first task it shows the start package (issue comment + `Status` → `In progress`) together with one blanket line stating that the same OK also covers the run's failure package (label `blocked` + one `### Failed:` comment per failed task; a wave can fail several at once and they travel as one package) and result package (`## Implementation Result` + acceptance-criteria boxes + `Status`). After that one OK it asks nothing further — each package is posted itself as its stage is reached, and the user reviews the posted packages on the issue. No OK means no run start. Everything else, in every skill, stays gated per stage.

The question is asked in the user's language; the content shown (issue bodies, PR texts, commit messages) stays English.

### What to show

| Operation | Show | Then ask |
|---|---|---|
| Create issue (`to-plan`) | `Issue draft` | create it, or change something? |
| Update issue / labels (`to-plan`) | `Issue update diff`, incl. `Status` / `Priority` when they move | apply it, or change something? |
| Close / reopen issue | `Close` | close it like this, or change something? |
| Comment | the comment body, verbatim | as part of its package |
| Board `Status` / `Priority` / add / remove | old → new | as part of its package |
| Create / update PR (`to-pull-request`) | `PR summary` | create the PR, or change something? |
| Push a branch | the branch and the commits to push | covered by the `PR summary` |

### `Issue draft`

```text
Title: <plan title>
Kind: feature | task | bug · Status: Backlog | Ready · Priority: P0 | P1 | P2
Body:
  <the full issue body, verbatim>
```

### `Issue update diff`

```text
#N <current title> — <link>
Title: <unchanged | old → new>
Labels: <unchanged | old set → new set>
Status: <unchanged | old → new> · Priority: <unchanged | old → new>
Body: <the changed sections as before → after, or the whole new body when most of it changes>
```

### `Close`

```text
#N <title> — <link>
state_reason: completed | not_planned | duplicate
Why: <one line — what makes it complete, or why it is abandoned>
Also: <labels / board changes going with it, or none>
```

### `PR summary`

```text
PR: <branch> → master
Title: <title>
Description:
  <description, verbatim>
Commits (<n>): <hash subject, one per line>
Changes: <files changed, insertions, deletions — from diff --stat; the largest files if many>
Issues: Closes #N <title> · Refs #M <title> (<why open>) · …, or none
Reviewers: none | <logins> · Draft: no | yes
Push: all pushed | <n> commits to push: <hash subject, …>
Master: up to date | merged <n> commits from master in <hash> (cleanly | conflicts resolved in …); build/tests after the merge: <results | not needed | not checked: …>
```

## Branch naming

**One scheme, wherever a branch is born** — `commit` §1 names a new branch by it, `implement` step 2 brings the plan's branch to it, `to-pull-request` §1 reports a deviation.

| Situation | Name |
|---|---|
| The branch implements an issue | `<prefix>/<N>-<slug>` — `N` is that issue's number |
| There is no issue | `<prefix>/<slug>` |

- **`<prefix>`** comes from the issue's kind label: `feature/` (feature), `fix/` (bug), `refactor/` (task); with no issue, `docs/` or `chore/` by what the change does. **`feat/` is never used**: the branch prefix is `feature/`, even though the commit type is `feat`.
- **`<slug>`** is kebab-case, a few words, after what the change does — no issue number inside it and no `implement-issue-` filler.
- **`t3/<id>`** is a temporary T3 worktree name, not a plan branch. Once the plan is known, `implement` asks the user what to do — rename the branch to the scheme, create the plan's branch from `origin/master`, or continue on the current one — and the answer is recorded in `PROGRESS.md`, the start comment and the result.

Follow the scheme: `feature/17-per-client-keys`, `refactor/15-relay-only-data-plane`, `docs/github-action-approval-rules`. Not: `feat/implement-issue-26` (a prefix outside the set, with the issue number buried in the slug instead of the name).

## Constants

| What | Value |
|---|---|
| Repo | `idchrono/id-network` (private) — `gh … --repo idchrono/id-network` |
| Board | Project #1 `id-network`, user-owned — `gh project … 1 --owner idchrono` — <https://github.com/users/idchrono/projects/1> |
| Issue URL | `https://github.com/idchrono/id-network/issues/N` |
| Kind labels | `feature` · `task` · `bug` (Issue Types are org-only — not available here; never set an issue type) |
| State label | `blocked` — at least one `implement` task failed, or the run stopped on a missing decision; the reason is in a comment. Run-level: the other waves keep running and finish normally |

## Project fields

Only `Status` and `Priority` are used; leave every other project field (`Size`, `Estimate`, dates, …) empty.

| Status | Meaning |
|---|---|
| Backlog | Draft — *Risks & Open Questions* still hold unresolved decisions |
| Ready | Ready to implement |
| In progress | `implement` running — a wave plan may have several tasks running at once. A partial result stays here with label `blocked` + a reason comment per failed task |
| In review | `implement` finished; awaiting the user's review, the commit on a work branch and the merge of its PR into `master` |
| Done | Issue closed — by the `Closes #N` in a commit when its PR is merged into `master`; set by the project workflow `Item closed` (if it is off, set `Done` yourself) |

`Priority`: `P0` · `P1` · `P2` — proposed by `to-plan`, confirmed with the user.

## Plan-as-issue format

- Title = plan title. Body = the `to-plan` template sections (Summary … Risks & Open Questions) **without** YAML frontmatter: kind → label, status → project `Status`, dates → issue metadata.
- Body limit is **65 536 chars**. If the body would exceed it, post `## Approach` as the first comment and replace the section in the body with `## Approach` + a link to that comment.
- Logs / evidence: one comment per file, inline — never attachments (`gh --attach` takes only images and video; screenshots may be attached with it):

  ````markdown
  <details><summary>crash-2026-10-26T0503.txt</summary>

  ```text
  …log…
  ```

  </details>
  ````

  A log over the limit is split across comments named `NAME (part 1/3)`, `NAME (part 2/3)`, … Link evidence from the body by comment URL.

## Recipes

Every GitHub call goes through the **`gh` CLI** — no MCP server. `R` below stands for `--repo idchrono/id-network`; `P` for `1 --owner idchrono` (the board's number and owner); `U` for the issue URL `https://github.com/idchrono/id-network/issues/N`. Always pass `R` (it works from any worktree and never guesses the repo from a remote). Keep output small with `--json <fields>` / `--jq`. A `\|` inside the tables is only Markdown escaping — type a plain `|`.

**Bodies always go through a file.** Write every issue body, comment and PR description to `.tmp/gh/<name>.md` with the file-writing tool, then pass `--body-file .tmp/gh/<name>.md`. Never inline a body with `--body "…"`: Markdown backticks, quotes and `$` break in PowerShell and Bash alike.

### Issues

| Operation | Command |
|---|---|
| Overlap / duplicate search | `gh issue list R --state open --json number,title,labels -L 500` (`--state all` to include closed) — deterministic, the primary check; then read the candidates |
| Keyword search (supplement) | `gh issue list R --state all --search "<keywords>" --json number,title,state -L 20` — GitHub search syntax; its index lags, so a fresh issue may be missing: never rely on it alone |
| Read issue | `gh issue view N R --json number,title,state,stateReason,labels,body,url,projectItems` (`projectItems` gives the board `Status`) |
| Read comments | `gh issue view N R --json comments --jq '.comments[] \| {author: .author.login, createdAt, url, body}'` — all comments, paged by `gh` |
| Create issue | `gh issue create R --title "<title>" --body-file .tmp/gh/issue.md --label feature` → prints the issue URL (the number is its last segment) |
| Update title / body | `gh issue edit N R --title "<title>"` / `--body-file .tmp/gh/issue-N.md` (send only what changes). To tick boxes: `gh issue view N R --json body --jq .body > .tmp/gh/issue-N.md`, change `- [ ]` → `- [x]` on those lines only, then `--body-file` |
| Add / remove label | `gh issue edit N R --add-label blocked` / `--remove-label blocked` — touches only that label, the rest of the set stays |
| Comment | `gh issue comment N R --body-file .tmp/gh/comment.md` → prints the comment URL (use it to link evidence) |
| Close | `gh issue close N R --reason completed` (`--reason "not planned"` for abandoned/throwaway; `--reason duplicate --duplicate-of M`) — gated: show the `Close` block first (Approval gate) |
| Reopen | `gh issue reopen N R` — gated like a close |

### Board (Project #1)

| Operation | Command |
|---|---|
| Add to board | `gh project item-add P --url U --format json --jq .id` → the item id `PVTI_…`. Idempotent: on an issue already on the board it returns the existing item |
| Set Status / Priority | `gh project item-edit P --url U --field Status --value "In progress"` — one field per call (`--field Priority --value P1` is a second call). Field and option are resolved **by name**; the item must be on the board (add it first) |
| Clear a field | `gh project item-edit --project-id <PVT_…> --id <PVTI_…> --field-id <PVTSSF_…> --clear` — IDs looked up by name with *List fields* and *List board items* |
| Read an item's fields | `gh project item-list P --format json -L 500 --jq '.items[] \| select(.content.number == N and .content.type == "Issue") \| {id, status, priority}'` |
| List board items | `gh project item-list P --format json -L 500 --jq '.items[] \| {id, number: .content.number, type: .content.type, title, status, priority}'` — optional `--query 'status:"In review"'` (project filter syntax; also `-status:Done`, `label:bug`, `is:issue`) |
| List fields + options | `gh project field-list P --format json` (project id: `gh project view P --format json --jq .id`) |
| Remove from board | `gh project item-delete P --id <PVTI_…>` |

**Field and option IDs are never hardcoded.** Use the name form (`--field` / `--value`) everywhere it is accepted; only `--clear` needs IDs, and those are looked up by name at the time of the call.

### Pull requests

| Operation | Command |
|---|---|
| Open PRs from a branch | `gh pr list R --head <branch> --state open --json number,title,url,baseRefName` |
| Create PR | `gh pr create R --base master --head <branch> --title "<title>" --body-file .tmp/gh/pr-body.md` (+ `--reviewer a,b` only when named, `--draft` only when asked) → prints the PR URL. Push the branch yourself first; with `--head` given, `gh` neither pushes nor prompts |
| Read PR back | `gh pr view <n> R --json number,url,baseRefName,headRefName,body,closingIssuesReferences --jq '{number, url, base: .baseRefName, closes: [.closingIssuesReferences[].number]}'` — `closes` is what GitHub actually linked from the `Closes #N` lines |
| Update title / description | `gh pr edit <n> R --title "<title>"` / `--body-file .tmp/gh/pr-body.md` — gated like a create |

## Setup and caveats

- **`gh` is required**, checked on 2.103.3 (the board recipes need `gh project item-edit --url/--field/--value`; an older `gh` lacks them — `gh upgrade` or reinstall, after asking the user).
- **Auth:** `gh auth status` must show the account `idchrono` with token scopes `repo, project, read:org`. Either `gh auth login` (then `gh auth refresh -s project,read:org` for the board), or a classic PAT with those scopes in user env `GH_TOKEN` (fine-grained PATs cannot write user-owned projects). Never log in, refresh scopes or change tokens without asking the user — those steps are interactive and theirs.
- **Failures:** a non-zero exit is reported with `gh`'s exact message and not retried in a loop. `GraphQL: Could not resolve to an Issue` = wrong number (or it is a PR); `missing required scopes [project]` = the token lacks `project` (see Auth); `could not find item` on `item-edit` = the issue is not on the board yet (`item-add` first).
- **Encoding:** `.tmp/gh/*.md` files are UTF-8 without BOM (the file-writing tool's default; PowerShell 7 `>` too). A BOM would end up as the first character of the body.
