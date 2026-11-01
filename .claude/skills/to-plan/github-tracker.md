# GitHub tracker reference

Shared constants and MCP recipes for the skills that track work in GitHub (`to-plan`, `implement`, `commit`, `to-pull-request`, `find-a-way`, `knowledge-base`). Change a recipe here, not in the skills. Every skill that writes to GitHub also obeys the **[Approval gate](#approval-gate)** below — it lives here, not in the skills — and every skill that creates or names a branch follows **[Branch naming](#branch-naming)**.

## Approval gate

**No GitHub write happens without the user's explicit OK on what will be sent.** Show the exact payload — draft, field diff, comment or summary — ask **one** question, and write only on a "yes". The rule holds even when the user's own message asked for the action. Approval covers exactly what was shown; any later change to it needs a new show.

**Gated:** issue create / update (title, body — including ticking acceptance-criteria boxes — labels, close / reopen), issue comments, board add / `Status` / `Priority` / remove, PR create / update (title, description, reviewers, draft), and `git push` of a work branch.

**Not gated:** reads (`list_*`, `issue_read`, every `projects_*` reader), local git operations (a commit is not a GitHub write), and merging a PR (done by the user in GitHub).

**Closing.** A close the agent starts (`issue_write` `state: "closed"`) is gated. A close that happens because the PR carrying `Closes #N` is merged into `master` is not the agent's doing and needs no separate confirmation — but the `Closes #N` set is shown in the `PR summary`, since it is part of the PR body.

**Batching.** One show and one question per stage, not per call: when a stage touches several fields, or posts a comment together with a board move, it presents them as one package and the single answer covers it. `implement` therefore gates three times — the start package (comment + `Status`), a failure package (label `blocked` + `### Failed` comment), and the result package (`## Implementation Result` + acceptance-criteria boxes + `Status`) — while `to-pull-request` gates once, on the `PR summary`, which also covers the push and the per-issue comments.

The question is asked in the user's language; the content shown (issue bodies, PR texts, commit messages) stays English.

### What to show

| Operation | Show | Then ask |
|---|---|---|
| Create issue (`to-plan`) | `Issue draft` | create it, or change something? |
| Update issue / labels (`to-plan`, `implement`) | `Issue update diff`, incl. `Status` / `Priority` when they move | apply it, or change something? |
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
| Repo | `idchrono/id-network` (private) — `owner: "idchrono"`, `repo: "id-network"` |
| Board | Project #1 `id-network` — `owner: "idchrono"`, `owner_type: "user"`, `project_number: 1` — <https://github.com/users/idchrono/projects/1> |
| Issue URL | `https://github.com/idchrono/id-network/issues/N` |
| Kind labels | `feature` · `task` · `bug` (Issue Types are org-only — not available here; never pass `type`) |
| State label | `blocked` — implement stopped on a failure or a missing decision; the reason is in a comment |

## Project fields

Only `Status` and `Priority` are used; leave every other project field (`Size`, `Estimate`, dates, …) empty.

| Status | Meaning |
|---|---|
| Backlog | Draft — *Risks & Open Questions* still hold unresolved decisions |
| Ready | Ready to implement |
| In progress | `implement` running. A partial result stays here with label `blocked` + a reason comment |
| In review | `implement` finished; awaiting the user's review, the commit on a work branch and the merge of its PR into `master` |
| Done | Issue closed — by the `Closes #N` in a commit when its PR is merged into `master`; set by the project workflow `Item closed` (if it is off, set `Done` yourself) |

`Priority`: `P0` · `P1` · `P2` — proposed by `to-plan`, confirmed with the user.

## Plan-as-issue format

- Title = plan title. Body = the `to-plan` template sections (Summary … Risks & Open Questions) **without** YAML frontmatter: kind → label, status → project `Status`, dates → issue metadata.
- Body limit is **65 536 chars**. If the body would exceed it, post `## Approach` as the first comment and replace the section in the body with `## Approach` + a link to that comment.
- Logs / evidence: one comment per file, never attachments (the API cannot upload files):

  ````markdown
  <details><summary>crash-2026-10-26T0503.txt</summary>

  ```text
  …log…
  ```

  </details>
  ````

  A log over the limit is split across comments named `NAME (part 1/3)`, `NAME (part 2/3)`, … Link evidence from the body by comment URL.

## Recipes

Tool names are the GitHub MCP server's (`mcp__github__<name>` in Claude Code). `R` below stands for `"owner": "idchrono", "repo": "id-network"`; `P` for `"owner": "idchrono", "owner_type": "user", "project_number": 1`.

| Operation | Tool | Arguments |
|---|---|---|
| Overlap / duplicate search | `list_issues` | `{R, "state": "OPEN", "fields": ["number","title","labels"], "perPage": 100}` (page with `after` = `pageInfo.endCursor`; drop `state` to include closed) — deterministic, the primary check; then `issue_read` the candidates |
| Semantic search (supplement) | `search_issues` | `{R, "query": "<natural-language keywords>", "fields": ["number","title","state"], "perPage": 10}` — natural language only (no `repo:`/`is:` qualifiers; owner/repo are separate arguments). Its index lags: a fresh issue may be missing, so never rely on it alone |
| Read issue | `issue_read` | `{R, "method": "get", "issue_number": N}` |
| Read comments | `issue_read` | `{R, "method": "get_comments", "issue_number": N, "perPage": 100}` |
| Read labels | `issue_read` | `{R, "method": "get_labels", "issue_number": N}` |
| Create issue | `issue_write` | `{R, "method": "create", "title": "…", "body": "…", "labels": ["feature"]}` → returns the number and URL |
| Update title / body | `issue_write` | `{R, "method": "update", "issue_number": N, "body": "…"}` (send only the fields that change) |
| Add / remove label | `issue_write` | `{R, "method": "update", "issue_number": N, "labels": [<full new set>]}` — `labels` **replaces** the set: read the current labels first, then add/drop `blocked` |
| Comment | `add_issue_comment` | `{R, "issue_number": N, "body": "…"}` |
| Close | `issue_write` | `{R, "method": "update", "issue_number": N, "state": "closed", "state_reason": "completed"}` (`not_planned` for abandoned/throwaway; `duplicate` + `duplicate_of`) — gated: show the `Close` block first (Approval gate) |
| Add to board | `projects_write` | `{P, "method": "add_project_item", "item_type": "issue", "item_owner": "idchrono", "item_repo": "id-network", "issue_number": N}` → returns the numeric `item_id` (every `item_id` argument is that number; the `PVTI_…` string in `id` is rejected) |
| Set Status / Priority | `projects_write` | `{P, "method": "update_project_item", "item_owner": "idchrono", "item_repo": "id-network", "issue_number": N, "updated_field": {"name": "Status", "value": "In progress"}}` — or `"item_id": <id>` instead of the three `item_*`/`issue_number` keys |
| Read an item's fields | `projects_get` | `{P, "method": "get_project_item", "item_id": <id>, "field_names": ["Status","Priority"]}` |
| List board items | `projects_list` | `{P, "method": "list_project_items", "field_names": ["Status","Priority"], "perPage": 50}` — optional `"query": "status:Ready"` (project filter syntax); page with `after` = `pageInfo.nextCursor` |
| List fields + options | `projects_list` | `{P, "method": "list_project_fields"}` |
| Remove from board | `projects_write` | `{P, "method": "delete_project_item", "item_id": <id>}` |

**Field and option IDs are never hardcoded.** The name form `updated_field: {"name": "Status", "value": "<option name>"}` lets the server resolve both. If it is rejected, use the ID form `{"id": <field id>, "value": "<option id>"}` with IDs looked up **by name** in `list_project_fields` (field `name` → `id`; option `name.raw` → `id`). Find an issue's numeric item id as `id` in `list_project_items` (or `item_id` in the `add_project_item` response). `null` as `value` clears a field.

## Setup and caveats

- Project tools exist only when the client sends header `X-MCP-Toolsets: context,repos,issues,pull_requests,users,projects` (`.mcp.json`, `opencode.json`). Restart the client after changing it.
- Token: classic PAT in user env `GITHUB_PAT` with scopes `repo, project, read:org` (fine-grained PATs cannot write user-owned projects).
- The `projects_*` toolset is **experimental** upstream. When a call fails on its shape (unknown method or argument, validation error), re-read the tool's live input schema (`tools/list`) and adapt — then fix this file.
