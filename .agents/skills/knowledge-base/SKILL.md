---
name: knowledge-base
description: Update and structure project knowledge after code changes. Triggered by the commit skill when code files were modified. Use when the user asks to update docs, refresh knowledge, or says "knowledge-base".
disable-model-invocation: false
---

# Knowledge Base

Maintain the project knowledge base in **`knowledge-base/`** — markdown files with YAML frontmatter (inspired by OKF). Run automatically after commits that change code.

> **`knowledge-base/` is the only knowledge directory.** Never create `knowledge/`, `docs/`, or any other parallel tree. A second directory once split the base in two (2026-10) and had to be merged back by hand. If a path outside `knowledge-base/` looks like the right home for a concept, it is not — put the file in the matching group inside `knowledge-base/`.

## Bundle layout

```
knowledge-base/
  README.md        # project overview + source layout (ground truth for paths)
  index.md         # listing of every concept, one section per group (okf_version frontmatter only)
  log.md           # update history, newest date first
  core/            # mesh engine, crypto, wire protocol (+ PROTOCOL.md normative spec), architecture, security model
  server/          # coordination server, its web API contract, server-only services (SOCKS5/HTTP proxy)
  clients/         # one doc per client platform (Linux, macOS, Windows, Android)
  features/<name>/ # cross-cutting features, one subdirectory per feature
                   #   exit-routing/    route modes, per-domain exit rules, capture mode, local exit, LAN access, routing.json, exit-node NAT
                   #   system-dns/      client DNS modes + per-OS system-DNS redirection
                   #   client-updates/  public downloads endpoint, client self-update
                   #   observability/   log storage + levels, diagnostics ("doctor")
                   #   port-forwarding/ mesh → LAN port forwards (single-doc exception: no closer home)
  guides/          # task-oriented how-tos: deployment, using the mesh
```

- Pick the group by purpose: platform-neutral engine/protocol → `core/`; one binary/platform → `server/` or `clients/`; a feature spanning several components or platforms → `features/<feature>/` (a new feature gets its own subdirectory once it has ≥2 docs, otherwise it joins the closest existing one); user-facing how-to → `guides/`. Don't nest deeper than `features/<feature>/`.
- File names are kebab-case and unique across the whole base, not just their directory (e.g. `dns-redirect.md`, `windows-client.md`) — moving a doc between groups must never create a clash.
- Before creating a concept, check `index.md` and `find knowledge-base -name '*.md'` — prefer extending an existing document over adding a near-duplicate.
- Moving a doc means rewriting every relative link into and out of it (the KB, root `README.md`, code comments that cite `knowledge-base/...`).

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

Plan provenance: when a change comes from a tracked plan, its `sources` entry is `resource: https://github.com/idchrono/id-network/issues/N` with the issue title as `title`, so readers can find what was done and why.

Body uses structural markdown (headings, lists, tables, fenced code blocks). Conventional headings: `# Purpose`, `# Interface`, `# Dependencies`, `# Examples`.

## Cross-linking

All links are relative to the linking file's own directory. Same group: plain file name (`[pf-dns-redirect](pf-dns-redirect.md)`); other group: walk up (`[node-agent](../core/node-agent.md)`, from `features/x/`: `../../clients/windows-client.md`); repo files outside the base: one `../` more than the doc's depth (`core/x.md` → `../../scripts/build.sh`). No bundle-absolute `/…` links. `log.md` and `index.md` sit at the root, so they link `group/concept.md`. Broken links are acceptable for not-yet-documented concepts.

## log.md format

Newest date first; one `## YYYY-MM-DD` heading per day (add to today's heading if it already exists). One bullet per change:

```
* **Addition**: [concept](group/concept.md) — what was added and why (commit `abc1234`).
* **Update**: …
* **Fix**: …
* **Removal**: …
```

Other kinds in use: `Rename`, `Archive`, `Note`. An optional topic in parentheses groups related bullets: `* **Update** (domain capture mode): …`.

## Process

1. Identify changed files: the uncommitted diff (`git diff --name-only HEAD` plus untracked files) when run before a commit, otherwise `git diff --name-only HEAD~1`. If no code files changed (only docs, configs, or `knowledge-base/`), stop.

2. For each changed code file, determine which concepts in `knowledge-base/` are affected by scanning frontmatter `sources` and body references (`grep -rl <TypeOrFile> knowledge-base/`).

3. For new modules/components/APIs without a concept document, create one in the matching group directory (see Bundle layout). Ask the user if the purpose or interface is ambiguous.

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

The commit skill runs this **before** committing, on the uncommitted diff: if any of the files to be committed are code (not purely docs/config/knowledge-base), run this skill's process so the doc updates land in the same commit. The hash is not known yet, so `log.md` entries cite the issue (`#N`) instead of a commit.

## Completion criterion

All code changes being committed (or from the last commit) are reflected in `knowledge-base/`: every new module has a concept, every modified module's concept is current, `log.md` records the changes, `index.md` lists all concepts under their group's section, every relative link resolves, and no knowledge files exist outside `knowledge-base/`.
