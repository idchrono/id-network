# GitHub tracker reference

Shared constants and MCP recipes for the skills that track work in GitHub (`to-plan`, `implement`, `commit`, `to-pull-request`, `find-a-way`, `knowledge-base`). Change a recipe here, not in the skills.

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
| Close | `issue_write` | `{R, "method": "update", "issue_number": N, "state": "closed", "state_reason": "completed"}` (`not_planned` for abandoned/throwaway; `duplicate` + `duplicate_of`) |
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
