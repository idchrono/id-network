---
name: commit
description: Commit the current changes with a description in English. Use when the user asks to commit, save changes, or says "commit".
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

## Completion criterion

A new commit exists on HEAD whose message is in English and follows the repo's observed style, it carries no `Co-Authored-By:` or other attribution trailer, and no unintended files were staged.
