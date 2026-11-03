---
name: find-a-way
description: Explore ways to do something before planning it — propose options with pros/cons, a recommendation, what changes, and before/after diagrams. Use when the user says "find-a-way", "how could we…", "what are the options", or wants to weigh approaches to a feature, task or bug before writing a plan.
disable-model-invocation: false
---

# Find a Way

The user describes what they want; you lay out the realistic **options** for getting there, help them choose, and keep a **decision record** that the `to-plan` skill later turns into a plan. This skill is read-only: it explores code, docs and GitHub issues, and changes none of them — the output is the conversation itself.

## Process

1. **Restate the goal** in one or two sentences, and classify it as feature, task or bug. If the goal itself is unclear, ask before exploring.

2. **Ground it in the codebase.** Find where the goal touches the system — search and read the flows, named symbols and the call sites of what an option would change. Read the relevant `knowledge-base/` pages and check for overlap or conflict with tracked work: `gh issue list` over the open issues of `idchrono/id-network`, with `gh issue list --search` as a keyword supplement (and, when useful, the Project #1 board items) — recipes in [`github-tracker.md`](../to-plan/github-tracker.md); mention any match up front by issue link. Done when you can name the concrete files, symbols, protocols and configs each option would touch.

3. **Ask what only the user knows.** Collect the questions whose answers change which options exist or which one wins (constraints, compatibility with old builds, platforms in scope, acceptable effort, UX expectations). Ask them in one grouped message, each with a short "why it matters", and wait for answers. Anything the code or docs answer, look up instead of asking. Skip this step when nothing is missing.

4. **Present the options** — usually 2–4, each a genuinely different design (not one design at three sizes). Include the minimal or reuse-what-exists option when one is credible. For each option, use the option template below.

5. **Compare and recommend.** A compact table (option × effort, risk, compatibility, maintenance, and any goal-specific axis), then a clear recommendation with the deciding reasons, and the conditions under which you would pick a different option.

6. **Discuss until settled.** Answer follow-ups, dig into code when a question needs it, revise or merge options, add new ones the user suggests. After each round where something was decided, show the updated **decision record** (template below).

7. **Hand off.** When the user has chosen an option and every open question in the decision record is either resolved or explicitly deferred, print the final decision record and tell the user they can run `to-plan` to turn it into a plan.

## Option template

```markdown
### Option A — <short name>

<How it works, in 2–5 sentences.>

**What changes**
- `<path/File.cs>` — `<Symbol>`: <what changes and why>
- Protocol / config / UI / deploy: <changes, or "none">
- Compatibility: <old clients/servers, migration, persisted data>

**Before / After**
<diagrams — see below>

**Pros**
- …

**Cons**
- …

**Effort / risk:** <S/M/L> / <low/medium/high> — <one line; cite the change-risk classification (`knowledge-base/guides/change-risk.md`) for the touched symbols>
```

## Diagrams

Show before/after whenever an option changes structure or behaviour: component wiring, a message or packet flow, a state machine, a data shape. Use Mermaid (`flowchart`, `sequenceDiagram`, `stateDiagram-v2`) — it renders in the UI and survives copy into the plan. Keep each diagram small (under ~12 nodes) and draw the "before" and "after" with the same node names so the difference is visible at a glance; highlight what is new or changed (e.g. `classDef changed stroke-width:3px` or a `NEW:` label). Skip diagrams for an option only when its change is a local tweak with no structural effect, and say so in one line.

## Decision record

```markdown
## Decision record — <goal>

- **Kind:** feature | task | bug
- **Goal:** <one sentence>
- **Chosen option:** <name> — <why, in one line>
- **Decisions:** <each settled nuance, one line each>
- **Rejected options:** <name — why, one line each>
- **Constraints:** <compatibility, platforms, out of scope>
- **Open questions:** <unresolved or explicitly deferred items, or "none">
```

`to-plan` relies on this record being complete: every decision the discussion reached appears here, including ones that came up mid-conversation.
