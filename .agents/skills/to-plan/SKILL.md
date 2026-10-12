---
name: to-plan
description: Create or update a feature, task, or bug plan. Use when the user wants to plan work, create a plan, describe a feature, report a bug, edit an existing plan, or says "plan", "to-plan", "create a task", "update plan".
disable-model-invocation: false
---

# To-Plan

Create or update a structured plan in `plans/`. Before creating anything new, always check for existing plans that overlap.

## Input from find-a-way

When the conversation contains a `find-a-way` exploration, its latest **decision record** plus the discussion behind it is the primary input, and the plan must be **detailed**:

- Take Kind from the record (step 2) and treat its decisions as settled — step 6 asks only about gaps the record leaves.
- *Approach* describes the chosen option as ordered, concrete steps naming the files, symbols, protocol/config changes and tests from the discussion, plus the before/after diagrams (Mermaid, copied or refined).
- Fill *Alternatives Considered* with every rejected option and the reason it lost.
- *Risks & Open Questions* carries the record's open and deferred items.

Done when someone who missed the conversation could implement the plan without re-asking any settled question.

## Process

1. Classify the intent: **create** (new work) or **update** (modify existing). If the user mentions editing, changing, or updating a specific item, treat as update. Otherwise treat as create.

2. Classify the work type: **feature**, **task**, or **bug**. If ambiguous, ask.

3. Scan all open plans in `plans/features/`, `plans/tasks/`, `plans/bugs/` and `plans/README.md` tables. Compare against the user's description looking for duplicates, overlaps, or conflicts.

4. **If updating**: identify the target plan. If multiple candidates match, list them and ask the user to pick one. Read the file, confirm with the user "Did you mean `<title>`?", then apply the requested changes. Update `plans/README.md` row if Summary or Blockers changed. Skip to step 8.

5. **If creating and a similar/conflicting plan exists**: present the match(es) to the user with title, path, and summary. Ask whether to update the existing plan instead, merge into it, or proceed with a new one. If the user chooses update, go to step 4. If merge, combine content into the existing plan and update README. If new, continue below.

6. Ask clarifying questions until you have enough to fill every required field of the template. Ask only what is genuinely missing. Group questions into a single message.

7. Generate a slug (lowercase, hyphens). Write the plan to `plans/<kind>/<slug>.md`. Fill every field; write `N/A` only when truly not applicable.

8. Update `plans/README.md`: add or update the row in the matching table (Features / Tasks / Bugs) with Name (linked), Description (one-line from Summary), and Blockers (from Risks & Open Questions, or "None").

9. Confirm the file path and summarize what was created or updated in one sentence.

## Template

```markdown
---
type: feature | task | bug
status: draft
created: YYYY-MM-DD
---

# <Title>

## Summary

One paragraph describing what this is about and why it matters.

## Context

Background information, links to related code or issues, constraints.

## Scope

What is included and explicitly excluded.

## Acceptance Criteria

- [ ] Criterion 1
- [ ] Criterion 2

## Approach

High-level steps or design decisions. Leave empty if unknown.

## Alternatives Considered

Rejected options and why they lost. `N/A` when no alternatives were weighed.

## Risks & Open Questions

Anything unresolved that could block progress.
```

## Completion criterion

For creates: a file exists at `plans/<kind>/<slug>.md` with all sections filled, no duplicate or conflicting plan was missed, and `plans/README.md` has a matching row. For updates: the target plan reflects the requested changes and `plans/README.md` is consistent.