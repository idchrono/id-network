---
name: knowledge-base
description: Update and structure project knowledge after code changes. Triggered by the commit skill when code files were modified. Use when the user asks to update docs, refresh knowledge, or says "knowledge-base".
disable-model-invocation: false
---

# Knowledge Base

Maintain the project knowledge base in **`knowledge-base/`** — markdown files with YAML frontmatter (inspired by OKF). Run automatically after commits that change code.

> **`knowledge-base/` is the only knowledge directory.** Never create `knowledge/`, `docs/`, or any other parallel tree, and never add subdirectories inside `knowledge-base/`. A second directory once split the base in two (2026-10) and had to be merged back by hand. If a path outside `knowledge-base/` looks like the right home for a concept, it is not — put the file in `knowledge-base/`.

## Bundle layout

```
knowledge-base/
  README.md        # project overview + source layout (ground truth for paths)
  index.md         # categorized listing of every concept (okf_version frontmatter only)
  log.md           # update history, newest date first
  PROTOCOL.md      # normative wire spec
  <concept>.md     # one file per concept, flat — no subdirectories
```

- File names are kebab-case and unique across the whole directory (e.g. `dns-redirect.md`, `windows-client.md`).
- Before creating a concept, check `index.md` and `ls knowledge-base/` — prefer extending an existing document over adding a near-duplicate.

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

Link other concepts with plain relative file names (`[dns-redirect](dns-redirect.md)`); link repo files outside the base with `../` (`../scripts/build.sh`, `../plans/features/x.md`). No bundle-absolute `/…` links. Broken links are acceptable for not-yet-documented concepts.

## log.md format

Newest date first; one `## YYYY-MM-DD` heading per day (add to today's heading if it already exists). One bullet per change:

```
* **Addition**: [concept](concept.md) — what was added and why (commit `abc1234`).
* **Update**: …
* **Fix**: …
* **Removal**: …
```

Other kinds in use: `Rename`, `Archive`, `Note`. An optional topic in parentheses groups related bullets: `* **Update** (domain capture mode): …`.

## Process

1. Run `git diff --name-only HEAD~1` to identify changed files. If no code files changed (only docs, configs, or `knowledge-base/`), stop.

2. For each changed code file, determine which concepts in `knowledge-base/` are affected by scanning frontmatter `sources` and body references (`grep -rl <TypeOrFile> knowledge-base/`).

3. For new modules/components/APIs without a concept document, create one directly in `knowledge-base/`. Ask the user if the purpose or interface is ambiguous.

4. Update affected concept documents:
   - Revise body to reflect current code state.
   - Update `generated.at` timestamp and `generated.by` actor.
   - Add changed code files to `sources` if not already present.
   - Set `status: deprecated` for removed concepts.
   - If the source layout changed, update the tree in `knowledge-base/README.md`.

5. Add entries to `knowledge-base/log.md` for each created/updated/deprecated concept, under today's date.

6. Add new concepts to the matching section of `knowledge-base/index.md` (remove deleted ones).

7. Verify nothing landed outside the base: `git status --short` must show no new `knowledge/` (or other docs) directory. Then stage the changes in `knowledge-base/` and tell the user what was updated.

## Trigger from commit skill

After a successful commit, check if any staged files are code (not purely docs/config/knowledge-base). If so, run this skill's process before returning to the user.

## Completion criterion

All code changes from the last commit are reflected in `knowledge-base/`: every new module has a concept, every modified module's concept is current, `log.md` records the changes, `index.md` lists all concepts, and no knowledge files exist outside `knowledge-base/`.
