---
type: feature
status: completed
created: 2026-10-19
updated: 2026-10-19
---

# Exit rules: collapsible groups + mandatory group membership

## Status: Completed (2026-10-19 — 2d38f36)

## Summary

On the Routing tab's rules editor, rules belonging to a group are hidden by default and expand on clicking the group header ("+ pattern" / collapse toggle). Group membership becomes mandatory everywhere: the Web UI can no longer create an ungrouped rule, the CLI requires `--group <name>`, and the server engine stops applying ungrouped rules (they stay in the file untouched but inert).

## Context

- Editor: `src/IdNet.Client.Core/Web/ui/src/pages/routing/ExitRulesEditor.tsx` renders group header rows (`GroupHeaderRow.tsx`) immediately followed by their member rows; an "ungrouped tail" section exists at the bottom.
- Store: `src/IdNet.Client.Core/Web/ui/src/store.ts` — `add-exit-rule` (ungrouped prefill, line ~246), `add-rules`, `delete-group` (demotes members to ungrouped).
- Wire/mapping: `src/IdNet.Client.Core/Web/ui/src/utils.ts` — `wireExitNodes` (line 141), `canonicalizeExitRules` (line 108), `appendRulesToGroups` (line 119), `routingCheckBody` (line ~172).
- Capture section: `src/IdNet.Client.Core/Web/ui/src/pages/routing/CaptureTable.tsx` — target-group select has a `"(no group)"` option (line ~219) plus a separate gateway picker for ungrouped targets; `App.tsx` `addSelectedToRules` (line ~185) supports `groupName: ""`.
- Server: `src/IdNet.Client.Core/Storage/RoutingSettings.cs` — `ExitNodeRule.Group` nullable (line 25), `Validate` (line 595) treats membership as optional, `AddExitRule` (line 363), `AddExitRules` (line 394), `ApplyPolicyLocked` (line 223) feeds all stored rules to `ExitRoutingPolicy`.
- Engine: `src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs` — compiles every rule regardless of `Group`; rule matching ignores group refs.
- CLI: `src/IdNet.Client.Core/Cli/ExitRulesCommand.cs` — `exit-rules add` and `add-from-capture` create ungrouped rules.
- Tests: `src/IdNet.Client.Core/Web/ui/src/__tests__/store.test.ts`, `exit-rules.test.tsx`; `tests/IdNet.Tests/RoutingSettingsTests.cs`, `ExitRoutingTests.cs`.
- Related knowledge: `knowledge-base/features/exit-routing/routing-settings.md`, `exit-node-domain-routing.md`.

Decision record (from find-a-way): UI-only collapse + group-mandatory was chosen first, but the user escalated to **Option B — full-stack enforcement**, with legacy ungrouped rules **ignored (variant c)**, CLI `--group` mandatory, capture section group-only.

## Scope

**Included:**
- Collapse/expand of group member rows in the Web editor (click on group header), non-persisted state.
- Web UI: rules can only be created inside an existing group (modal: group + pattern); ungrouped tail removed from the editor; "(no group)" removed from the capture target picker.
- Server: `Validate` rejects rules without a group on every write path; the engine filters ungrouped rules out when compiling the policy (legacy file rules stay stored but inert).
- CLI: `exit-rules add` and `add-from-capture` require `--group <name>`.

**Excluded:**
- No data migration: ungrouped rules are neither moved nor deleted from the file.
- No new CLI `group` management commands beyond making existing add paths group-ful (group create/rename/delete stays CLI-less, as today).
- Protocol/REST shape of `PUT /api/routing` unchanged beyond the validation effect.

## Acceptance Criteria

- [x] Group member rows are hidden until the group header is clicked; state is not persisted across reloads.
- [x] "add rule" flow in the Web UI requires choosing an existing group and entering a pattern; gateway is inherited from the group.
- [x] The editor shows no ungrouped tail section; existing ungrouped rules from the file are not displayed and are excluded from the dry-run check and the save wire.
- [x] Capture section: no "(no group)" option — the target is always an existing group (its gateway applies).
- [x] Server `Validate` rejects any write containing a rule with an empty/unresolvable group (web PUT, CLI add, bulk add).
- [x] The engine does not apply ungrouped rules: `ExitRoutingPolicy` compiled from stored settings excludes them; DNS observation follows only grouped rules.
- [x] `exit-rules add <nodeId> --pattern …` without `--group` fails with usage; `--group` must name an existing group.
- [x] `exit-rules add-from-capture` requires `--group` too.
- [x] `exit-rules list` marks (or omits) ungrouped rules clearly (decision during implementation: show with an explicit "(ungrouped — not applied)" marker).
- [x] Store/utils unit tests and C# tests updated and green.

## Approach

Ordered steps:

1. **Server — mandatory group in validation** (`RoutingSettings.cs`):
   - `Validate` (line 595): replace the "membership optional" branch with a mandatory one — an empty `Group` becomes `rule #N: the group is required (no rule exists without a group)`; unknown-group check stays.
   - `AddExitRule` / `AddExitRules` gain a `string groupName` parameter (validated non-empty; resolved case-insensitively against stored groups in `Validate`); the constructed rules carry `Group = groupName`.
   - `MergeExitBlock`'s `cleanRef` stays (it trims), but validation now fires on the merged list, so a PUT without groups-or-refs is rejected, not normalized.

2. **Server — engine ignores ungrouped rules** (variant c):
   - In `ApplyPolicyLocked` (line 223) filter the rules handed to `Policy.Set`: keep only rules whose `Group` resolves against `_exitGroups`. Ungrouped rows remain in `_exitRules` (persisted, visible to `exit-rules list`), just inert.
   - Count only applied (grouped) rules for the `RuleCount > 0` observation condition.
   - Note: the filter needs the group-name set at apply time; do it in `ApplyPolicyLocked` where `_exitGroups` is in scope.

3. **CLI** (`ExitRulesCommand.cs`):
   - `add`: require `--group <name>`; pass it into `AddExitRule`. Usage line updated.
   - `add-from-capture`: require `--group <name>`; pass into `AddExitRules`.
   - `list`: add a `GROUP` column; rules with null group show `(ungrouped — not applied)`.

4. **Web UI — collapse** (`ExitRulesEditor.tsx`, `GroupHeaderRow.tsx`):
   - Local `useState<Set<string>>` of collapsed group uids (or one `collapsed: Record<uid, boolean>`); default = all collapsed (hidden). Toggle on clicking the group header row's chevron (new chevron icon in `GroupHeaderRow`); no persistence, resets on reload.
   - `ruleRows` builder skips member rows of collapsed groups (headers always render).

5. **Web UI — group mandatory, no ungrouped tail** (`ExitRulesEditor.tsx`, `store.ts`, `utils.ts`):
   - Remove the ungrouped-tail rendering (the `for (; i < exitRules.length; i++)` loop, line ~139) — file-borne ungrouped rules are simply not shown (server keeps them but they don't apply).
   - Replace the `"+ add rule"` button: opens a new modal (extend/reuse `NewGroupModal.tsx` style) — pick group (existing groups only) + pattern input; dispatches a new action `add-rule-in-group { groupUid, pattern }` that mints uid, inherits the group's gateway, and appends via `appendRulesToGroups`.
   - `store.ts`: remove/repurpose `add-exit-rule` (keep the action name only if tests demand; simplest: replace with `add-rule-in-group`). `delete-group` no longer demotes members to ungrouped — deleting a group with members must be blocked in the UI (confirm dialog already warns; now it deletes members with the group or requires removing them first — implementation choice: delete members with the group, since ungrouped is no longer a valid state).

6. **Web UI — wire/check drop ungrouped** (`utils.ts`):
   - `wireExitNodes`: filter out rules with no resolvable group (they'd be rejected by the new server validation anyway — belt and braces for a clean UX).
   - `canonicalizeExitRules`: ungrouped rules no longer rank to a tail — keep them at their position or drop from display; simplest: keep `canonicalizeExitRules` as-is for save-order correctness but the editor filters ungrouped before rendering; `routingCheckBody` uses the same filtered list.

7. **Capture section** (`CaptureTable.tsx`, `App.tsx`):
   - Remove the `"(no group)"` option and the conditional gateway picker (a group implies its gateway).
   - `addSelectedToRules`: `groupName` always resolves to a group; the empty-string branch and the "pick a gateway" toast path go away; guard: no groups → toast "create a group first".

8. **Tests**:
   - `store.test.ts`: add-rule-in-group, delete-group deletes members, no ungrouped path.
   - `exit-rules.test.tsx`: collapse toggle hides/shows member rows; add-rule modal requires group; capture picker has no "(no group)".
   - `RoutingSettingsTests.cs`: validation rejects empty group; `AddExitRule`/`AddExitRules` with group persist; policy excludes ungrouped legacy rules.
   - `ExitRoutingTests.cs`: engine behavior with mixed grouped/ungrouped stored rules.

### Before / After

```mermaid
flowchart TB
    subgraph BEFORE["Before"]
        T1[Rules table] --> H1[Group header]
        T1 --> R1[member rows - always visible]
        T1 --> U1[ungrouped tail - editable]
        A1["+ add rule"] --> U1
        C1["capture target: (no group) | group"]
        CLI1["exit-rules add (no group needed)"]
    end
    subgraph AFTER["After"]
        T2[Rules table] --> H2["Group header (click to expand)"]
        H2 --> R2["member rows - hidden by default"]
        A2["+ add rule → modal: group + pattern"] --> R2
        C2["capture target: group only"]
        CLI2["exit-rules add --group REQUIRED"]
        L2["ungrouped file rules: stored, inert, hidden"]
    end
```

## Alternatives Considered

- **Option A — UI-only enforcement** (server stays permissive, ungrouped rules still work when written by CLI/hand-edit): lost because the user chose full-stack consistency; UI-only leaves two sources of truth about whether ungrouped rules apply.
- **Option C — server auto-normalizes ungrouped rules into a synthetic "(default)" group on load**: lost — magic data mutation the user never asked for; the file would silently gain a group.
- **Server rejects/requires migration (variant b)**: lost — user picked variant (c): keep legacy rules in the file but stop applying them; no destructive migration, no data loss.
- **Persisting collapse state** (localStorage/session): rejected by user — state resets each visit.

## Risks & Open Questions

- **Legacy behavior change (accepted by user):** ungrouped rules that previously applied stop applying after upgrade — this is the point of the change, but it is a silent behavior change for files edited by hand; mitigation: `exit-rules list` marks them "(ungrouped — not applied)", and the UI hint can mention it.
- **`delete-group` semantics with mandatory groups:** members can no longer be "demoted to ungrouped" — the plan deletes members with the group; if the user prefers a block-until-empty rule, it is a one-line change at implementation review.
- **`first matching rule wins` ordering with inert rules:** ungrouped rules stay in the file between groups; when the engine filters them out, the match priority of the remaining (grouped) rules is unchanged — verify this in tests.
- **Open (minor):** default collapse state = all collapsed (assumed; confirm at implementation start). — RESOLVED: all collapsed implemented (task 03).

## Implementation Result

**Status:** completed · **Date:** 2026-10-19 · **Commit:** uncommitted (worktree t3-89e0280d)

| Task | Result |
| --- | --- |
| 01 — C# side | done — `Validate` requires a non-empty, resolvable group on every rule (`rule #N: the group is required (rules without a group are not applied)`); `AddExitRule`/`AddExitRules` take a mandatory `groupName`; `ApplyPolicyLocked` compiles only group-resolvable rules and observation follows the applied count; CLI `--group` required for `add`/`add-from-capture`, `list` gains a GROUP column with "(ungrouped — not applied)". |
| 02 — Web store/utils | done — new `add-rule-in-group` action (group uid + pattern, gateway inherited); `delete-group` deletes member rules (no demotion); `wireExitNodes`/check body drop rules whose group doesn't resolve; `groupRefResolves` util; `useRoutingCheck` maps check errors over the filtered uid list. |
| 03 — Web editor/capture UI | done — collapse toggle (all groups start collapsed, click header to expand, never persisted); ungrouped tail removed; `AddRuleModal` (existing group + pattern, replaces the old "+ add rule"); capture target = existing groups only; legacy `add-exit-rule` action fully removed; `Web/static/index.html` regenerated. |
| 04 — Knowledge base | done — `routing-settings.md`, `exit-node-domain-routing.md`, `domain-capture-mode.md`, `local-exit-node.md` updated to the mandatory-group semantics; `log.md` entry added under 2026-10-19. |

**Changed areas:** `RoutingSettings.cs`, `ExitRulesCommand.cs`, web store/utils (`store.ts`, `utils.ts`, `useRoutingCheck.ts`, `client.tsx`), routing editor + capture UI (`ExitRulesEditor.tsx`, `GroupHeaderRow.tsx`, `AddRuleModal.tsx` (new), `CaptureTable.tsx`, `App.tsx`), embedded static bundle, C# tests (`RoutingSettingsTests.cs`, `DesktopWebApiTests.cs`), UI tests (`store.test.ts`, `utils.test.ts`, `exit-rules.test.tsx` + touched suites), knowledge-base (5 files).

**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet test IdNet.slnx --nologo -v q` 1068/1068 green (+4 new); UI `npx tsc --noEmit` clean; `npx vitest run` 154/154 green (+6 new); `grep -r "add-exit-rule" src` → no matches. One pre-existing flake (`UpdateAnnouncementWiringTests`, DownloadsState 500 ms FS-watcher debounce) did not reproduce on re-run and is independent of this change (verified against a clean-HEAD control build).

**Manual checks remaining (needs a running client):**
- Live browser pass: Routing tab → groups collapsed by default, header click expands; "+ add rule" modal requires group + pattern; capture picker has no "(no group)".
- CLI smoke on a sandboxed profile: `exit-rules add <node> --pattern 'x' --group G` works only with an existing group; without `--group` prints usage and exits 2; `list` shows the GROUP column with "(ungrouped — not applied)" for legacy rows.
- Upgrade-path check: a routing.json containing ungrouped rules loads fine, those rules are inert (no match), grouped ones still apply.
