---
name: knowledge-base
description: Update and structure project knowledge after code changes. Triggered by the commit skill when code files were modified. Use when the user asks to update docs, refresh knowledge, or says "knowledge-base".
disable-model-invocation: false
---

# Knowledge Base

Maintain a structured knowledge base in `knowledge/` using markdown files with YAML frontmatter (inspired by OKF). Run automatically after commits that change code.

## Bundle layout

```
knowledge/
  index.md
  log.md
  <concept>.md
  <subdir>/
    index.md
    <concept>.md
```

- `index.md`: directory listing for navigation, no frontmatter except optional `okf_version` at root.
- `log.md`: chronological update history, newest first, grouped by date (`YYYY-MM-DD`).
- All other `.md` files are concept documents.

## Concept document format

Every concept is a markdown file with YAML frontmatter:

```yaml
---
type: <Type>                  # required: Module, API, Component, Config, Domain, etc.
title: <display name>         # recommended
description: <one-liner>      # recommended
tags: [tag1, tag2]            # optional
status: stable                # draft | stable | deprecated (default: stable)
generated: { by: agent/<model>, at: <ISO 8601> }
sources:                      # optional provenance
  - id: <key>
    resource: <path or URL>
    title: <label>
---
```

Body uses structural markdown (headings, lists, tables, fenced code blocks). Conventional headings: `# Purpose`, `# Interface`, `# Dependencies`, `# Examples`.

## Cross-linking

Link concepts with bundle-relative paths starting with `/` or standard relative paths. Broken links are acceptable for not-yet-documented concepts.

## Process

1. Run `git diff --name-only HEAD~1` to identify changed files. If no code files changed (only docs, configs, or knowledge/), stop.

2. For each changed code file, determine which existing concepts in `knowledge/` are affected by scanning frontmatter `sources` and body references.

3. For new modules/components/APIs without a concept document, create one under the appropriate subdirectory. Ask the user if the purpose or interface is ambiguous.

4. Update affected concept documents:
   - Revise body to reflect current code state.
   - Update `generated.at` timestamp and `generated.by` actor.
   - Add changed code files to `sources` if not already present.
   - Set `status: deprecated` for removed concepts.

5. Update `knowledge/log.md` with entries for each created/updated/deprecated concept, grouped under today's date.

6. Update any affected `index.md` files to include new or removed concepts.

7. Stage all changes in `knowledge/` and inform the user what was updated.

## Trigger from commit skill

After a successful commit, check if any staged files are code (not purely docs/config/knowledge). If so, run this skill's process before returning to the user.

## Completion criterion

All code changes from the last commit are reflected in `knowledge/`: every new module has a concept, every modified module's concept is current, `log.md` records the changes, and `index.md` files list all concepts.
