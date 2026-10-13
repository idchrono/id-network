---
name: commit
description: Commit the current changes with a description in English, automatically archiving plans completed by the commit. Use when the user asks to commit, save changes, or says "commit".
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

7. **Auto-archive completed plans.** After a successful commit, check every file under `plans/<kind>/` (not `plans/archive/`) that this run committed: if its frontmatter says `status: implemented`, archive it per `plans/README.md`. Skip when the result is only partial (`partially-implemented`, or an `## Implementation Result` with failed/blocked tasks) — report why instead. Remaining manual checks do NOT block archiving; note them in the Archive-table row as deployment-time verification (repo precedent). Steps, one commit per plan:

   a. In the plan file set frontmatter `status: completed`, keep `updated:` at today, and insert right after the title heading:
      `## Status: Completed (<YYYY-MM-DD> — <impl-commit>)` where `<impl-commit>` is the implementing commit (the one just created when it carried code changes; otherwise this archive commit).

   b. Stage ALL of it together so git records a rename with content, not a bare 100% move followed by an orphan edit: `git mv plans/<kind>/<slug>.md plans/archive/<kind>/` then re-apply/keep the step-a edits and `git add` both the moved file and `plans/README.md`.

   c. Update `plans/README.md`: remove the item's row from its open table (leave `_None open._` if it becomes empty) and prepend to the Archive table:
      `| [<title>](archive/<kind>/<slug>.md) | <kind> | <YYYY-MM-DD> (<impl-commit>[; remaining manual checks remain as deployment-time verification]) |`.

   d. Commit with a message like `docs(plans): archive <slug>` and confirm the log shows `rename plans/{ => archive}/...` plus no leftover unstaged edit of that file.

## Completion criterion

A new commit exists on HEAD whose message is in English and follows the repo's observed style, it carries no `Co-Authored-By:` or other attribution trailer, and no unintended files were staged. When step 7 triggered: every committed plan with `status: implemented` now lives under `plans/archive/<kind>/` as a git rename carrying its Completed status edit, both README tables match reality, and the archive commit(s) exist — nothing about those plans left unstaged.
