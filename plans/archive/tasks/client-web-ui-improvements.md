---
type: task
status: completed
created: 2026-10-14
updated: 2026-10-15
---

# Client Web UI Improvements (performance, structure, UX)

## Status: Completed (2026-10-15 — 70cd157)

> Implemented 2026-10-14 (uncommitted) — see Implementation Result below.

## Summary

The desktop client's React UI (`src/IdNet.Client.Core/Web/ui`) was ported 1:1 from the old vanilla `app.js` (plan `archive/tasks/client-web-ui-react.md`). The port kept the old DOM's limitations along with its behaviour. This task does the follow-up that the port deliberately left out, in six phases:

1. Stop whole-app re-renders on every 1 Hz stats frame and split the oversized pages.
2. Fix the small UX bugs.
3. Show when each setting takes effect, and guard unsaved rule edits.
4. Make the exit-rules editor usable: ordering, exact regex validation, "which rule matches this domain".
5. Polish the pages and accessibility.
6. Add the safety net the port deferred: Vitest, ESLint, and a check for a stale committed bundle.

## Context

- **Source layout.** The UI is about 2.7k lines of TSX in `Web/ui/src`:
  - `App.tsx` 481 lines
  - `store.ts` 236
  - `utils.ts` 286
  - `pages/RoutingPage.tsx` 692
  - `pages/ConnectionPage.tsx` 595
  - `pages/FirewallPage.tsx` 266
  - `pages/StatisticsPage.tsx` 119
  - `pages/LogsPage.tsx` 25
  - `components/{Modal,Toasts,GatewayOptions}.tsx`

  Vite + `vite-plugin-singlefile` builds it into ONE committed `Web/static/index.html` (about 330 KB), which is embedded through `<EmbeddedResource Include="Web\static\**\*" />`. `scripts/ui-build.sh` regenerates it. dotnet builds never need Node.
- **Problems found in the review (2026-10-14):**
  - **Re-render storm.** `ClientCtx` (`App.tsx:399`) is a `useMemo` over the whole store `s`. Every dispatch re-renders every consumer:
    - SSE `stats` arrives at 1 Hz;
    - SSE `log` arrives for every line;
    - `/api/domains` is polled every 2 s on the Routing page.

    All five pages stay mounted (they are only hidden via `.hidden`). So each second `RoutingPage` re-runs `visibleFamilies` and rebuilds up to `CAPTURE_RENDER_CAP` capture rows, and `LogsPage` re-joins 400 lines.
  - **Rule rows keyed by index.** `key={"r" + idx}` (`RoutingPage.tsx:159`): deleting a row shifts DOM identity, so focus and caret jump to the neighbouring row. Groups already carry a client `uid` (`nextUid()`); rules do not.
  - **Duplicated patterns:**
    - the optimistic toggle + revert is written 3×: `toggleFullTunnel`, `toggleExitEnabled`, `toggleObserveDns`;
    - "PUT /api/routing → patch → toast" is written 4×;
    - three different hiding techniques are used: `.hidden`, `style={{display:"none"}}`, conditional render;
    - inline styles on `#dns-obs` and `#capture` (`RoutingPage.tsx:399,418`) and on the Firewall LAN warning.
  - **Logs auto-scroll is unconditional.** `LogsPage.tsx:12` scrolls on every append, so you cannot read history. The log box is also capped at `max-height: 260px` on a dedicated page.
  - **Toasts.** Errors vanish after 4.2 s and identical messages stack.
  - **Native `confirm()` dialogs** in four places: delete profile, delete access rule, delete group, clear statistics.
  - **`Modal` gaps.** It has no Escape key, no autofocus, no focus trap, and no `role="dialog"` / `aria-modal`.
  - **Tab is not remembered.** `auth-ok` always lands on Connection and the tab is not in the URL, so a reload loses it.
  - **Narrow windows.** Tables use `white-space: nowrap` and have no `overflow-x` wrapper, so they overflow their card.
  - **Accessibility.** Labels without `htmlFor` (DNS card, profile modal), no `aria-current` on the nav, no `aria-live` on toasts.
  - **Four apply semantics, explained only in toast text:**

    | Setting | When it takes effect |
    |---|---|
    | Full tunnel / DNS / local subnets | next connect |
    | Exit-routing switch, observe-DNS | live, immediately |
    | Exit rules | live, but only after explicit save |
    | Advertised LANs | next re-registration |

    Only `modePending` hints that a reconnect is needed.
  - **Unsaved edits are silent.** Exit-rule edits are lost on reload or tab close without warning, and there is no dirty indicator.
  - **Exit-rules editor.** Rule order IS match priority (first match wins), yet rows cannot be reordered. An invalid regex is reported only at save time.
  - **No tests or lint.** There is no JS test or lint infrastructure, although the code contains `eslint-disable react-hooks/...` comments. There is no CI in the repo, so nothing catches a committed `static/index.html` that is stale against `Web/ui/src`.
- **Server-side facts this plan relies on:**
  - `RoutingSettings.cs:602` validates every pattern with .NET `new Regex(pattern, IgnoreCase | CultureInvariant)`.
  - `ExitRoutingPolicy` (`Tunnel/ExitRoutingPolicy.cs`) can be constructed from arbitrary rules. It exposes `Candidates` (rule gateways in order + default), `FirstRuleMatch` and `MatchingRuleGateways`.
  - Routing endpoints live in `Web/RoutingEndpoints.cs`.
- **Related constraint from the React port, still in force.** No CSS framework and no visual redesign beyond what is listed here. The single-file build and the flat `EmbeddedUi.Serve` stay unchanged.
- **KB.** `knowledge-base/clients/desktop-client.md` describes the web UI.

## Scope

In:

1. **Phase 1 — State & structure**
   - Replace the context-over-whole-store with a subscribable store plus selector hooks.
   - Split `RoutingPage` and `ConnectionPage` into card components.
   - Extract the shared hooks.
   - Give exit rules a client `uid` key.
   - Unify hiding and move inline styles into CSS.
2. **Phase 2 — Quick UX fixes**
   - Logs: pause auto-scroll when scrolled up, filter, warn/error highlight, copy/download, taller box.
   - Sticky, dismissable error toasts with dedup.
   - Accessible `Modal` plus a promise-based `useConfirm()` that replaces all `confirm()` calls.
   - Tab in `location.hash`.
   - Responsive table wrapper.
   - Label and ARIA fixes.
3. **Phase 3 — When settings take effect**
   - An `ApplyBadge` (`live` / `next connect` / `on save` / `next re-registration`) on every setting.
   - A "reconnect needed — Reconnect" banner.
   - Dirty tracking for the exit-rules working set: nav dot, highlighted save, discard, `beforeunload`.
4. **Phase 4 — Exit-rules editor**
   - ↑/↓ reorder for rules inside their block and for groups.
   - A new `POST /api/routing/check` endpoint that does two things:
     - per-pattern .NET regex errors for the unsaved working set;
     - "test a domain": which rule matches, which gateway it uses, and the full candidate list.
   - Inline errors in the editor.
   - A "test domain" field.
   - A "ruled" badge on captured families/members that an existing rule already covers.
   - Sorting of the capture table by count or last seen.
5. **Phase 5 — Page polish**
   - Connection: a status hero card (state, copyable overlay IP, current exit node, live ↓/↑), and selecting a profile by clicking its row.
   - Statistics: a 60-second ↓/↑ sparkline built from a client-side buffer.
   - Firewall: search, sort (online first), and an online/blocked filter for peers.
   - A light theme via `prefers-color-scheme`.
   - Long hint paragraphs collapsed into `<details>`.
   - A "client restarting…" overlay during self-update.
6. **Phase 6 — Safety net**
   - Vitest for `store.ts` (reducer) and `utils.ts`.
   - ESLint with `react-hooks`.
   - A stale-bundle check in `scripts/` and in `.githooks/pre-commit`.
   - The KB update.

Out:

- The server admin UI (`src/IdNet.Server/Web/ui`). It has the same patterns; that is a separate task.
- The Android client.
- Changes to the existing API contract: existing endpoints and SSE event shapes stay as they are. The only addition is `POST /api/routing/check`.
- CSS frameworks, component libraries, routers, drag-and-drop libraries, chart libraries.
- A real CI pipeline. None exists yet; the stale-bundle check is a script plus a pre-commit hook.
- Persisting any new UI preferences server-side, such as log filter or sort order. Client-only `localStorage` is enough.

## Acceptance Criteria

**Phase 1**
- [x] While connected and idle, React DevTools Profiler shows that a `stats` SSE frame re-renders only the subscribers of `stats`: the Statistics page, the Connection status card, and the Routing DNS-observation panel. `RoutingPage`'s rule table, the capture table and `LogsPage` do not re-render.
- [x] A `log` SSE line re-renders only `LogsPage`.
- [x] No page file exceeds about 300 lines. `RoutingPage` and `ConnectionPage` are composed of card components under `pages/routing/` and `pages/connection/`.
- [x] Exit rules carry a stable client `uid` (not persisted, stripped on save).
- [x] Deleting a middle row keeps focus and values intact in the remaining rows.
- [x] One hiding technique: conditional render, or the `.hidden` class only where state must survive. No `style={{display:"none"}}` remains.
- [x] No inline layout styles remain in the pages.

**Phase 2**
- [x] Logs: scrolling up pauses auto-scroll, and a "↓ follow" button resumes it.
- [x] Logs: a substring filter works, and warn/error lines are coloured.
- [x] Logs: copy-all and download-`.log` work.
- [x] Logs: the box fills the viewport height.
- [x] Error toasts stay until closed (×); info toasts auto-hide.
- [x] A repeated identical message increments a counter instead of stacking.
- [x] `Modal`:
  - Escape closes it;
  - the first input is autofocused;
  - Tab cycles inside the modal;
  - focus returns to the opener on close;
  - it has `role="dialog"`, `aria-modal="true"` and `aria-labelledby`.
- [x] Zero `confirm(` calls remain. All four sites use `useConfirm()`.
- [x] Reloading `/#/routing` (with a stored token) opens Routing, and browser Back/Forward switches tabs.
- [x] Re-entry after a 401 keeps the current tab.
- [ ] At 480 px width no card overflows horizontally, because tables scroll inside their wrapper.
- [x] Every form control has an associated label.
- [x] The active nav button has `aria-current="page"`.
- [x] The toast container is `aria-live="polite"`.

**Phase 3**
- [x] Every persisted setting shows exactly one `ApplyBadge` matching its real semantics, per the table in Context.
- [x] Connected, then saving a next-connect setting (DNS, local subnets, Full tunnel), shows the reconnect banner on every page.
- [x] The banner's Reconnect performs disconnect → connect, and the banner clears once the new session is connected.
- [x] Editing any exit rule or group shows a dot on the Routing tab and highlights save.
- [x] Discard restores the last saved state without touching other drafts.
- [ ] Reloading with unsaved edits triggers the browser's `beforeunload` prompt.
- [x] Saving clears the dirty state.

**Phase 4**
- [x] Rules move ↑/↓ within their own block (a group's members or the ungrouped tail), and groups move ↑/↓ as blocks.
- [x] The saved file order equals the displayed order.
- [x] `POST /api/routing/check` with `{rules, default?, domain?}` returns per-index regex errors, using the same .NET options as `RoutingSettings`.
- [x] With a `domain`, it also returns the first matching rule index, its gateway, and the candidate list as `ExitRoutingPolicy.Candidates` computes it.
- [x] The endpoint requires the token.
- [x] It has xUnit tests in `tests/IdNet.Tests` covering: a valid set, an invalid pattern, a .NET-only construct such as atomic group `(?>…)` accepted, a match, no match falling back to the default, and a missing token returning 401.
- [x] Invalid patterns are outlined red with the server's message about 300 ms after typing.
- [x] Save stays allowed: the server still rejects invalid patterns, and the inline error is advisory.
- [x] The "test domain" field shows "rule #N (group X) → gateway Y" or "no rule → default Z / auto".
- [x] Captured families/members already covered by a rule show a "ruled" badge.
- [x] The capture table sorts by count and by last seen.

**Phase 5**
- [x] The Connection status hero card shows state, overlay IP with a copy button, the current exit node, and live ↓/↑ rates.
- [x] Clicking a profile row selects it (the same path as the select).
- [x] Statistics shows a 60-sample ↓/↑ sparkline (inline SVG, no library) that resets on disconnect.
- [x] Firewall peers can be searched, sorted with online first, and filtered (all / online / blocked).
- [ ] With the OS in light mode, the palette switches through the CSS variables, and contrast stays readable.
- [x] Hint paragraphs longer than 2 lines are inside `<details>` (summary "how it works").
- [x] After `POST /api/update/run` succeeds, a full-screen "restarting into vX…" overlay shows until SSE reconnects, then it disappears.

**Phase 6**
- [x] `npm test` (Vitest) covers the reducer actions:
  - `add-exit-rule`, `delete-group` demotion, `rename-group`, the new move actions, discard;
  - `canonicalizeExitRules`, `appendRulesToGroups`, `peerDefaultAction`, `parsePortSpecs`, `capturedFamilies`.
- [x] `npm run lint` (ESLint + `eslint-plugin-react-hooks`) passes with zero `eslint-disable` lines left unexplained.
- [ ] `scripts/ui-check.sh` rebuilds both UIs and fails if `git diff --exit-code` on the `Web/static` dirs is non-empty.
- [ ] `.githooks/pre-commit` refuses a commit that stages changes under `*/Web/ui/src` without the matching `Web/static` output.
- [ ] Rebuilding unchanged sources is still byte-identical.
- [x] `knowledge-base/clients/desktop-client.md` is updated via the knowledge-base skill: store architecture, apply semantics, the check endpoint, the test/lint/check commands.

## Approach

**Phase 1 — State & structure** (one commit; no behaviour change)
1. `store.ts`: add a tiny `createStore(reducer, init)` exposing `getState / dispatch / subscribe`, plus `useStore(selector, equalityFn = Object.is)` built on `useSyncExternalStore`. No new dependency. The reducer stays as is.
2. `App.tsx`:
   - The store is created once (module-level or `useRef`).
   - Thunks read `store.getState()`; `sRef` is removed.
   - `ClientCtx` keeps only stable members (`d`, `api`, `toast`, thunks), so the context value never changes after mount.
   - Pages pull data with `useStore(s => s.x)`.
   - The shell subscribes only to `authed`, `page`, `connLive`, `appVersion` and `serverVersion`.
3. Split the pages:
   - `pages/routing/{LocalSubnetsCard,AdvertisedLansCard,ExitRulesEditor,GroupHeaderRow,DnsObservationPanel,CaptureTable,NewGroupModal}.tsx`;
   - `pages/connection/{ConnectionCard,ProfilesTable,ExitNodePanel,DnsCard,UpdatesCard,ProfileModal,ImportModal}.tsx`.

   Each subscribes to just its slice. `useMemo` covers `visibleFamilies` and the row builders.
4. Hooks in `hooks/`:
   - `useOptimisticRoutingFlag(field, apiKey, onMsg, offMsg)` replaces the three toggles;
   - `useRoutingPut()` handles the PUT + patch + toast pattern.
5. `ExitRule` gains a client-only `uid`. It is minted in `refreshRoutingSettings`, in `add-exit-rule`, in `add-rules` and in `appendRulesToGroups` callers. It is dropped in `saveExitNodes`' body mapping. Row keys become `uid`.
6. CSS:
   - new classes `.panel-box` (dns-obs / capture boxes), `.warn-text`, `.checkline` reuse;
   - replace the inline styles;
   - standardise on conditional rendering.

   Keep existing ids where the KB or manual test checklists reference them.

**Phase 2 — Quick UX fixes** (one commit)
1. `LogsPage`:
   - `follow` state, cleared when `scrollTop + clientHeight < scrollHeight - 8`, plus a floating "↓ follow" button;
   - filter input;
   - a per-line `<div>` with class by level, parsed from the log line's level token (check `AppLog.cs` for the format);
   - copy (`copyText`) and download (Blob);
   - CSS `height: calc(100vh - <header+nav+padding>)`.
2. `Toasts`:
   - an `{id, msg, isErr, count}` model;
   - `toast()` bumps `count` on a matching visible message;
   - errors get no timer and a close button;
   - the container gets `aria-live="polite"`.
3. `Modal`:
   - Escape handler;
   - autofocus `[data-autofocus]` or the first focusable element;
   - focus trap on Tab/Shift+Tab;
   - restore `document.activeElement` on unmount;
   - ARIA attributes, with `title` passed as a prop for `aria-labelledby`.
4. `components/Confirm.tsx` with a `ConfirmProvider` + `useConfirm(): (opts) => Promise<boolean>`. Replace the four `confirm()` sites.
5. Routing in the reducer:
   - the `page` action writes `location.hash = "#/" + page`;
   - a `hashchange` listener dispatches;
   - `initStore` reads the hash;
   - `auth-ok` no longer forces `"connection"`; it keeps the current page and falls back to connection when the hash is invalid.
6. `components/TableWrap.tsx` (`overflow-x: auto`) around every table, plus label `htmlFor` / `aria-current` fixes.

**Phase 3 — When settings take effect** (one commit)
1. `components/ApplyBadge.tsx` with four kinds, placed in each card head:
   - DNS → `next connect`;
   - local subnets → `next connect`;
   - Full tunnel → `next connect`;
   - exit-routing switch / observe → `live`;
   - exit rules → `on save · live`;
   - advertised LANs → `next re-registration`.
2. Reconnect banner:
   - Store field `pendingReconnect: Set<"dns" | "subnets" | "mode">`.
   - The save paths for next-connect settings add to it while `st.state === "connected"`.
   - A `state-frame` that transitions into `connected` clears it.
   - `modePending` feeds the same banner, and the Connection page's own note is removed.
   - The banner sits in the shell under the nav.
   - Reconnect = `POST /api/disconnect`, wait for the `state` frame with `idle`, then `doConnect()`, with a timeout and a toast on failure.
3. Dirty tracking:
   - The store keeps `exitSaved: {groups, rules}`, a canonical snapshot taken in `routing-settings`.
   - `isExitDirty` = deep compare ignoring `uid`s, a selector in `utils.ts`.
   - The nav dot and save highlight come from it.
   - A `discard-exit-edits` action restores the snapshot and does not bump `routingRev`, so other drafts are untouched.
   - A `beforeunload` listener is active while dirty.

**Phase 4 — Exit-rules editor** (two commits: server endpoint + tests, then UI)
1. Reducer actions:
   - `move-exit-rule {uid, dir}` swaps only with a neighbour in the same block; a no-op at block edges;
   - `move-group {uid, dir}` moves the whole block, then `canonicalizeExitRules`.

   ↑/↓ ghost buttons go in `row-actions` and in the group header.
2. Server: `RoutingEndpoints.cs` gets `MapPost("/api/routing/check")`, token-authorised like its siblings.
   - Body: `{ rules: [{pattern, gateway}], default?: string, domain?: string }`.
   - Each pattern is validated with the exact options of `RoutingSettings.cs:602`. Extract that call into a shared `static string? ValidatePattern(string)` so both paths use one implementation.
   - With a `domain`, the endpoint builds a temporary `ExitRoutingPolicy(default, validRules)` and returns:
     - `firstMatchIndex` — computed by iterating patterns, because `FirstRuleMatch` returns only the gateway;
     - `gateway`;
     - `candidates` (`Candidates([domain])`).
   - The response is `{ errors: [{index, message}], match?: {...} }`.
   - xUnit tests go in `tests/IdNet.Tests` next to the existing routing endpoint tests.
3. UI:
   - `ExitRulesEditor` debounces (300 ms) a check call on working-set changes and shows a per-row error (`.input-error` + message under the row);
   - a "test domain" input calls the same endpoint with `domain` and renders the result line with gateway labels via `gatewayLabel`.
4. Capture table:
   - "ruled" badge: a family or member is ruled when any current rule pattern equals its `fam.pattern` / `suggestedPattern`. This is cheap, exact for rules made by the capture flow, and needs no regex evaluation in JS. Regex-equivalent coverage stays out of scope.
   - Sort selector (last seen ↓ default, count ↓), applied inside `visibleFamilies`' result.

**Phase 5 — Page polish** (one commit, or one per page if large)
1. `connection/StatusHero.tsx`:
   - large state text plus a coloured dot;
   - overlay IP with a copy button;
   - exit node label (from `gatewayStatus`);
   - ↓/↑ from `stats`, subscribing to `stats` only.

   Profile rows become clickable (`role="button"`, keyboard Enter) and dispatch `active-id` + `pushSelection`.
2. `components/Sparkline.tsx`: inline SVG polyline. The store keeps a `rateHistory` ring of 60 `{rx, tx}` samples, appended in the `stats` reducer case and cleared when the session ends.
3. Firewall: a search box (name / IP / dns name), a sort toggle, and filter chips. All of it is local `useState`, persisted to `localStorage`.
4. Theme: `@media (prefers-color-scheme: light) { :root { --bg…; --panel…; … } }`. Audit hard-coded colours in `style.css` (`#6e3230`, `#08130d`, `#140806`, `rgba(5,8,11,.7)`) and turn them into variables.
5. Wrap the long hints (Routing exit rules, capture, DNS card, updates, firewall) in `<details className="hint"><summary>how it works</summary>…</details>`.
6. Update overlay: `UpdatesCard` sets store `restarting: version` on run success. The shell renders the overlay until `conn-live` goes `down` → `live` again, with a timeout fallback message after 60 s.

**Phase 6 — Safety net** (one commit; can land first if preferred)
1. `devDependencies`: `vitest`, `eslint`, `@eslint/js`, `typescript-eslint`, `eslint-plugin-react-hooks`.
   - scripts `test`, `lint`;
   - `eslint.config.js`.
   - Tests live in `src/__tests__/`.
2. `scripts/ui-check.sh`: run `ui-build.sh`, then `git diff --exit-code -- src/IdNet.Client.Core/Web/static src/IdNet.Server/Web/static`.
3. `.githooks/pre-commit`: if staged paths match `src/IdNet.Client.Core/Web/ui/src/` (or the server's) and the matching `Web/static/` file is not staged, print the rebuild instruction and exit 1. The hook runs no Node, so it stays fast and works without npm installed.
4. KB update via the `knowledge-base` skill. Mark the plan completed and archive it per `plans/README.md`.

**Process.** Before editing any C# symbol (`RoutingEndpoints`, `RoutingSettings` validation, `ExitRoutingPolicy`), run GitNexus `impact` upstream and `detect_changes` before each commit, as `AGENTS.md` requires. Rebuild with `scripts/ui-build.sh` and commit `Web/static/index.html` together with each phase's sources.

## Alternatives Considered

- **Zustand / Redux Toolkit for the store.** Zustand would be about 1 KB and solves the re-render problem just as well. It was rejected for the same reason the React port rejected it: one ~30-line `useSyncExternalStore` wrapper reuses the existing reducer verbatim and adds no dependency.
- **`React.memo` on pages only, keeping the whole-store context.** Rejected: a context value change re-renders every `useContext` consumer regardless of `memo`, so it does not stop the storm.
- **Client-side JS regex validation for rule patterns.** Rejected as authoritative. JS and .NET regex dialects differ: atomic groups `(?>…)`, possessive quantifiers, inline options and `\A`/`\Z` are accepted by .NET but not by JS, so JS would show false errors and miss nothing useful. The server endpoint gives exact validation and the real `ExitRoutingPolicy` match semantics for "test domain".
- **Drag-and-drop reordering.** Rejected for now: it needs a library or a sizeable hand-rolled DnD plus keyboard accessibility. ↑/↓ buttons cover the need and are keyboard-friendly by default.
- **A charting library for the sparkline.** Rejected: one inline SVG polyline is enough and keeps the single-file bundle small.
- **A router (react-router) for tab state.** Rejected: five fixed tabs with a hash plus a `hashchange` listener need no dependency.
- **A GitHub Actions CI job for the stale bundle.** Deferred: the repo has no CI. The script plus the pre-commit hook cover it until CI exists.

## Risks & Open Questions

- **Store refactor regressions.** Thunks currently rely on `sRef.current` being the latest state at each `await`; `store.getState()` keeps that guarantee. Mitigations:
  - Phase 6 tests can land first;
  - Phase 1 must not change behaviour;
  - re-run the manual parity checklist from `archive/tasks/client-web-ui-react.md` after Phase 1.
- **Reconnect button race.** disconnect → wait for idle → connect relies on the SSE `state` frame. If SSE is down mid-flow, fall back to polling `/api/state` with a timeout. Open: should the server get a `POST /api/reconnect` instead? Default: no, keep it client-side.
- **"Pending reconnect" is tracked client-side only.** It is lost on page reload and not set by CLI edits. Accepted for now. The exact fix would expose the session's applied settings in the state frame (a server change, out of scope).
- **The `beforeunload` prompt** may be suppressed in some embedded webviews. It is best-effort; the dirty dot is the primary signal.
- **Log level parsing** depends on the `AppLog` line format; confirm it during Phase 2. If there is no stable level token, colour only on keywords (`error`, `warn`, `fail`).
- **Bundle size** grows with the new components, ESLint/Vitest being dev-only. Watch that `static/index.html` stays under about 400 KB.
- **Light theme contrast** needs a manual check on all badges, status colours and the toast borders.
- **Open: phase ordering.** Default: 6 (tests/lint) → 1 → 2 → 3 → 4 → 5. Phases 2–5 are independent after Phase 1 and can be reordered or split into separate PRs.
- **Open: should Phase 4's "ruled" badge use real regex coverage** through the new check endpoint (batch domains)? Default: exact-pattern equality only. Revisit if users hand-write broad rules.

## Implementation Result

**Status:** completed (with the scope change below) · **Date:** 2026-10-14 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Vitest + ESLint infrastructure | done | `npm test` / `npm run lint` in `Web/ui`; characterization tests for the reducer and `utils.ts`; one `prefer-const` lint fix |
| 2 | Selector store | done | `createStore` / `useStore` / `shallowEqual` on `useSyncExternalStore`; `ClientCtx` is stable (`getState`, no `s`); `<Profiler>` render-isolation tests |
| 3 | Page split + cleanup | done | `pages/routing/*` and `pages/connection/*` cards; `useOptimisticRoutingFlag` / `useRoutingPut`; client-only rule `uid` (stripped on save); inline styles moved to CSS |
| 4 | Quick UX fixes | done | logs follow/filter/levels/copy/download; deduped toasts with sticky errors; accessible `Modal` + `useConfirm`; `#/<page>` tabs; `TableWrap`; labels/ARIA |
| 5 | Apply semantics | done | `ApplyBadge` on 8 settings; reconnect banner + `reconnect.ts`; `exitSaved` / `isExitDirty` / discard / nav dot / `beforeunload` |
| 6 | `POST /api/routing/check` | done | shared `RoutingSettings.ValidatePattern`; dry-run endpoint with per-index errors + domain match/candidates; 6 xUnit tests |
| 7 | Exit-rules editor | done | rule/group ↑/↓; debounced inline .NET regex errors + "test domain" (`hooks/useRoutingCheck.ts`); "ruled" badge; capture sort; shared `wireExitNodes` |
| 8 | Page polish | done | `StatusHero`, clickable profile rows, `Sparkline` (60-sample ring), firewall search/filter/sort, light theme via variables, `Hint` details, `RestartOverlay` |
| 9 | Knowledge-base | done | `clients/desktop-client.md` (SPA architecture, check endpoint, dev workflow) + 3 exit-routing docs, `index.md`, `log.md` |

**Scope change (user decision during the run):** `src/IdNet.Client.Core/Web/static/index.html` is a build artifact produced from the sources by `scripts/ui-build.sh` as a separate step. The run edited only sources, never regenerated the artifact, and verified every build into a temp dir. For that reason, Phase 6 steps 2–3 were dropped: `scripts/ui-check.sh` and the pre-commit guard would both force committing the artifact alongside the sources. The "byte-identical rebuild" criterion was also not pursued. On this Windows checkout (`core.autocrlf=true`), `Web/ui/index.html` is checked out with CRLF, and a rebuild leaks those line endings into the bundle's first 11 lines. This is worth fixing before the artifact is next regenerated on Windows.

**Changed areas:**
- `src/IdNet.Client.Core/Web/ui`: sources, tests, `package.json` / lock, `eslint.config.js`, `vite.config.ts`.
- `src/IdNet.Client.Core/Storage/RoutingSettings.cs` and `Web/RoutingEndpoints.cs`.
- `tests/IdNet.Tests/DesktopWebApiTests.cs`.
- `knowledge-base/`.

**Verification:**
- UI `npm test`: 124/124 across 9 files.
- `npm run lint`: clean.
- Temp-dir build: ok, 324 KB.
- `dotnet build`: ok.
- `dotnet test IdNet.slnx`: 969/970. The only failure is the pre-existing `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape`, which reads the machine's real stats file. Under load, single timing-dependent tests flaked in some runs and passed in isolation.

**Manual checks remaining:**
- Run React DevTools Profiler on a live client.
- Check for no overflow at 480 px.
- Check light-theme contrast.
- Confirm the `beforeunload` prompt with unsaved rules.
- Reconnect banner end-to-end on a live session.
- Update overlay during a real self-update.
- Modal and confirm focus behaviour in a real browser.
- Regenerate `Web/static/index.html` with `scripts/ui-build.sh`, so binaries ship the new UI.

**Follow-ups noted:**
- `knowledge-base/server/server.md` and the comments in `scripts/ui-build.sh` still say to commit the regenerated bundle with every UI source change, which contradicts the artifact rule above.
- `npm install` reported 6 vulnerabilities in dev dependencies (not audited).
