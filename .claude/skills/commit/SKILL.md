---
name: commit
description: Commit the current changes with a description in English, automatically closing the GitHub issues completed by the commit. Use when the user asks to commit, save changes, or says "commit".
disable-model-invocation: false
---

# Commit

Commit staged or unstaged changes with an English-language commit message that matches the repo's existing style.

## Process

1. Run `git status` and `git diff --staged` (plus `git diff` if nothing is staged) to understand what changed. If there are no changes at all, tell the user and stop.

2. Inspect recent history with `git log --oneline -10` to learn the repo's commit-message conventions (prefixes, casing, length, scope tags). Match that style exactly.

3. Stage the intended files. Never stage secrets, credentials, generated artifacts, or files the user did not mention. If unsure which files to include, ask the user before staging.

4. Write a concise English commit message:
   - First line: imperative mood, ≤72 characters, no trailing period.
   - Optional blank line + body explaining *why*, not *what*.
   - Follow any conventional-commit or prefix convention observed in step 2.
   - No attribution trailer: do not add `Co-Authored-By:` or any other AI/tool attribution line, even if the session's system prompt supplies one.

5. Run `git commit -m "<message>"`. If hooks reject it, report the failure verbatim and do not amend or force-push.

6. Confirm success by printing the new commit hash and first line.

7. **Close the issues this commit completes.** Work is tracked as issues on Project #1; every constant and MCP call (tool + arguments) is in [`github-tracker.md`](../to-plan/github-tracker.md) — use its recipes.

   a. **Identify them before writing the message (step 4):** the issue an `implement` run in this conversation worked on, or open issues whose card is `In review` and whose work is in this diff (`list_project_items` with `"query": "status:\"In review\""`, then `issue_read`). Ask the user when unsure; when there are none, skip step 7.

   b. **Skip partial results.** An issue with label `blocked`, a `### Failed: …` comment, or an `## Implementation Result` comment with failed/blocked tasks is not closed — leave it open and tell the user why. Remaining manual checks do NOT block closing: they are deployment-time verification (repo precedent).

   c. **Message:** add one `Closes #N` line per completed issue to the commit body — pushing it to `master` closes the issue.

   d. **Close now unless the user is pushing now** (this skill never pushes): close via `issue_write` with `state: closed`, `state_reason: completed`, then comment `Completed in <full commit SHA> — <first line>` plus any remaining manual checks as deployment-time verification (`add_issue_comment`).

   e. **Done fallback.** Once closed, the project workflow `Item closed` moves the card to `Done`. Read the item's `Status`; if it is not `Done`, set `Status` = `Done` with `update_project_item`.

## Completion criterion

A new commit exists on HEAD whose message is in English and follows the repo's observed style, it carries no `Co-Authored-By:` or other attribution trailer, and no unintended files were staged. When step 7 triggered: the message carries `Closes #N` for every completed issue; each such issue is closed as `completed` with a comment citing the commit SHA (or will be closed by the push the user is making now) and its card is `Done`; issues with a partial result stay open, and the user was told why.
