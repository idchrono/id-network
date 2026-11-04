---
name: to-plan
description: Create or update a feature, task, or bug plan as a GitHub issue on Project #1 (idchrono/id-network). Use when the user wants to plan work, create a plan, describe a feature, report a bug, edit an existing plan, or says "plan", "to-plan", "create a task", "update plan". Creates the plan only — never starts implementing it.
disable-model-invocation: false
---

# To-Plan

Create or update a structured plan as a **GitHub issue** in `idchrono/id-network`, tracked on Project #1 `id-network`. The issue body is the plan; the kind is a label; the board's `Status` / `Priority` fields say where it stands. Before creating anything new, always check for existing issues that overlap.

Constants, Status/Priority meanings, the plan-as-issue format and every `gh` CLI call (command + flags) live in [`github-tracker.md`](github-tracker.md) — use its recipes, don't improvise flags. Every write to GitHub also goes through its **Approval gate**: show the draft or the field diff, then write only after an explicit OK.

## Planning only — never implementation

This skill stops at the plan. Creating or updating a plan is not a licence to start it: no code edits, no branches, no scaffolding for the planned work, nothing beyond the issue and its board card. Implementation begins only when the user invokes the [`implement`](../implement/SKILL.md) skill or explicitly tells you to implement this plan (e.g. "implement this plan" / "реализовать этот план") — never on its own and never automatically after this skill finishes.

## Input from find-a-way

When the conversation contains a `find-a-way` exploration, its latest **decision record** plus the discussion behind it is the primary input, and the plan must be **detailed**:

- Take Kind from the record (step 2) and treat its decisions as settled — step 6 asks only about gaps the record leaves.
- *Approach* describes the chosen option as ordered, concrete steps naming the files, symbols, protocol/config changes and tests from the discussion, plus the before/after diagrams (Mermaid, copied or refined).
- Fill *Alternatives Considered* with every rejected option and the reason it lost.
- *Risks & Open Questions* carries the record's open and deferred items.

Done when someone who missed the conversation could implement the plan without re-asking any settled question.

## Process

1. Classify the intent: **create** (new work) or **update** (modify existing). If the user mentions editing, changing, or updating a specific item (or gives an issue number/URL), treat as update. Otherwise treat as create.

2. Classify the work type: **feature**, **task**, or **bug** (= the kind label). If ambiguous, ask.

3. Overlap scan: `gh issue list` (open, plus recently closed when relevant) and the Project #1 board items (`gh project item-list`), with `gh issue list --search` as a keyword supplement — its index lags, so it never replaces the list. Compare against the user's description looking for duplicates, overlaps, or conflicts.

4. **If updating**: identify the target issue. If multiple candidates match, list them (number, title, link) and ask the user to pick one. Read it with `gh issue view`, confirm with the user "Did you mean #N `<title>`?", then show the `Issue update diff` (including `Status` / `Priority` when they move) and apply the requested changes with `gh issue edit` (only the changed fields) only after the user's OK. If the change resolves or adds open decisions, or the user changes urgency, adjust `Status` / `Priority` with `gh project item-edit` (Backlog/Ready rule in step 8). Skip to step 10.

5. **If creating and a similar/conflicting issue exists**: present the match(es) with number, title, link and summary. Ask whether to update the existing issue instead, merge into it, or proceed with a new one. If update, go to step 4. If merge, fold the content into the existing issue's body (step 4 path). If new, continue below.

6. Ask clarifying questions until you have enough to fill every section of the template. Ask only what is genuinely missing. Group questions into a single message, and always include the proposed **Priority** (`P0` / `P1` / `P2`, with a one-line reason) for the user to confirm or change.

7. **Show the draft and ask.** Fill every section of the template, then show the `Issue draft` ([`github-tracker.md`](github-tracker.md) → Approval gate) — title, kind label, `Status` (Backlog/Ready rule below), the `Priority` confirmed in step 6 and the full body verbatim — and ask one question: create it, or change something? Apply what the user asks and show the draft again; write only on an explicit yes after the latest draft. The draft covers the create, the board add and the `Status` / `Priority` writes as one package.

8. Create the plan:
   - `gh issue create`: title = plan title, body (via `--body-file`) = the template below filled in (every section; `N/A` only when truly not applicable), `--label <kind>`.
   - `gh project item-add` to put the issue on Project #1.
   - `gh project item-edit` twice: `Status` = **Backlog** if *Risks & Open Questions* still hold an unresolved decision, otherwise **Ready**; `Priority` = the value confirmed in step 6.

9. Body size: if the body would exceed **65 536** chars, post `## Approach` as the first comment and replace the section in the body with `## Approach` + a link to that comment (see `github-tracker.md`). Logs and evidence go in `<details>` comments, never in the body. That first comment is shown with the draft in step 7 and posted on the same OK.

10. Report the issue URL (`https://github.com/idchrono/id-network/issues/N`) with its label, Status and Priority, and summarize what was created or updated in one sentence.

## Template

The issue title is the plan title; the body starts at *Summary*. No YAML frontmatter — kind is the label, status is the project `Status`, dates are the issue's own metadata.

```markdown
## Summary

One paragraph describing what this is about and why it matters.

## Context

Background information, links to related code or issues, constraints.

## Scope

What is included and explicitly excluded.

## Acceptance Criteria

- [ ] A use case of the changed code, written as the real entry point, the input and the observable outcome
- [ ] Another case

## Approach

High-level steps or design decisions. Leave empty if unknown.

## Alternatives Considered

Rejected options and why they lost. `N/A` when no alternatives were weighed.

## Risks & Open Questions

Anything unresolved that could block progress.
```

The `## Acceptance Criteria` entries are use cases of the code — the real entry point, the input and the observable
outcome — so each one can be proved by a single test, per [`AGENTS.md`](../../../AGENTS.md) §Testing.

## Completion criterion

For creates: an issue exists in `idchrono/id-network` with every template section filled and the kind label, it is on Project #1 with `Status` (Backlog/Ready per the rule) and the user-confirmed `Priority`, no duplicate or conflicting issue was missed, and its URL was reported. For updates: the target issue's body reflects the requested changes and its `Status` / `Priority` are still consistent with it. Neither happened before the user's OK on the latest shown draft — `Issue draft` for creates, `Issue update diff` for updates. And in both cases no implementation of the plan has started: the run ends at the reported issue and waits for the user to invoke `implement` or explicitly say to implement the plan.
