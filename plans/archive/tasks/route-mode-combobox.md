---
type: task
status: completed
created: 2026-10-27
updated: 2026-10-27
---

# Routing mode: a combobox instead of radio buttons

## Status: Completed (2026-10-27 — c4d5246)

## Summary

The Connection page's "Routing mode" selector (plan [route-mode-selector](../archive/features/route-mode-selector.md))
is a four-segment radio group: Full tunnel / App split / Domain routing / Mesh only. Replace it with one native
`<select id="route-mode">`, built like the Transport selector right below it. Add a visible line under it with the
description of the chosen mode. Behaviour, API and storage stay exactly as they are. Only the control changes, so the
card is more compact and reads the same as the neighbouring setting. On phones (Android WebView) the system picker
replaces four radios that wrap on narrow screens.

## Context

- The selector lives in `src/IdNet.Client.Core/Web/ui/src/pages/connection/ConnectionCard.tsx`, the JSX block
  `#route-mode` at lines ~90–115. The web UI is shared by the desktop clients (Windows/Linux/macOS, browser) and the
  Android WebView shell.
- Pattern to copy, in the same file: the Transport line,
  `<label htmlFor="transport-select" className="conn-setting" title=…>Transport <select id="transport-select">…</select> <ApplyBadge kind="next-connect" /></label>`.
- A disabled option that stays visible already exists as a precedent: `LocalExitOption` in
  `src/IdNet.Client.Core/Web/ui/src/components/GatewayOptions.tsx` keeps the unsupported pick in the list, disabled,
  with its reason in `title`.
- Helpers the selector uses stay unchanged (`src/IdNet.Client.Core/Web/ui/src/utils.ts`): `ROUTE_MODES`,
  `routeModeUnavailable`, `routeModeLabel`, `routeModePending`, `nextConnectRouteMode`. The component's `MODE_WORDS` map
  and `setRouteMode` (optimistic `routing-patch`, `PUT /api/routing { routeMode }`, revert + toast on failure) also stay.
- GitNexus impact (upstream) on `ConnectionCard`: risk LOW. It is rendered only by `pages/ConnectionPage.tsx`.
- The built UI is the committed single-file bundle `src/IdNet.Client.Core/Web/static/index.html`. `npm run build` in
  `src/IdNet.Client.Core/Web/ui` regenerates it, and it is embedded into the client binaries.
- Docs describing the radio group: `knowledge-base/features/exit-routing/route-modes.md` (Interface section, ~lines
  212–214) and `knowledge-base/clients/android-client.md` (~lines 109 and 156, "Its segment is disabled").

## Scope

Included:
- The Routing mode control in `ConnectionCard.tsx`, changed from a radio group to a native `<select>`, plus a new
  description line `#route-mode-desc`.
- Updates to the affected vitest tests.
- A rebuilt `Web/static/index.html`.
- `knowledge-base` updates for the changed interface.

Excluded:
- Backend, `RoutingApi`, CLI `route-mode`, `routing.json`, the protocol. None of them change.
- The Transport selector, the Exit Node panel, AppsCard and the Routing page. Their gating by route mode is unchanged.
- A custom (non-native) dropdown component.
- New CSS. The existing `.conn-setting` / `.dim.hint` classes are used.

## Acceptance Criteria

- [x] The Connection card shows a "Routing mode" line: label text, a native `<select id="route-mode">`, then the
      `next-connect` ApplyBadge, laid out like the Transport line (`label.conn-setting` inside `.conn-settings`).
- [x] The select has four options with values `full`, `apps`, `domains`, `mesh` and texts "Full tunnel", "App split",
      "Domain routing", "Mesh only", in that order. `select.value` equals the stored route mode.
- [x] A mode this host cannot run (`routeModeUnavailable` ≠ null) is a **disabled** option (still listed). Its `title`
      is "`<label>` is not available here — `<why>`". `#route-mode-unavailable` still lists every unavailable mode's
      reason in visible text (spans `#route-mode-why-<mode>`), with "— connects run as full tunnel" after the stored one.
- [x] A stored but unavailable mode (e.g. `domains` on a host with `localExit: false`) still shows as the selected value.
- [x] A new visible line `#route-mode-desc` (`dim hint`) under the line shows `MODE_WORDS[<stored mode>]`. It updates
      when the selection changes, and reverts with the selection when the PUT fails.
- [x] The select's `aria-describedby` points to `route-mode-desc`, plus `route-mode-unavailable` and
      `route-mode-pending` when those lines are rendered.
- [x] Picking an option sends exactly one `PUT /api/routing { routeMode }` and updates the selection optimistically. It
      toasts "<mode words>; applies at the next connect" (plus the empty-App-split note when relevant). A rejected PUT
      reverts the selection and toasts the server's reason.
- [x] `#route-mode-pending` ("this session runs X — Y applies at the next connect") and the reconnect banner's
      "(routing mode)" reason behave as before.
- [x] The old markup is gone: no `role="radiogroup"`, no `#route-mode-label`, no `#route-mode-full|apps|domains|mesh`,
      no `input[name="route-mode"]`.
- [x] `npm test` and `npm run build` pass in `src/IdNet.Client.Core/Web/ui`. The rebuilt `Web/static/index.html` is
      committed.
- [x] `knowledge-base` route-modes and android-client pages describe a select with disabled options and a description
      line, not a radio group or segments.

## Approach

1. **Tests first (RED).** Update the tests to the new contract:
   - `src/IdNet.Client.Core/Web/ui/src/__tests__/route-mode.test.tsx`:
     - Replace the `radio()` helper with a `sel(c)` helper (`#route-mode` as `HTMLSelectElement`) and an
       `opt(c, mode)` helper (`#route-mode option[value=mode]`).
     - "renders four labelled radios…" becomes "renders a labelled select…": check `tagName === "SELECT"`, the option
       values and texts, `select.value` === stored mode, every option enabled on a capable host, the badge inside
       `sel(c).closest("label")`, and no `[role="radiogroup"]` and no `#route-mode-full`.
     - New assertion: `#route-mode-desc` text equals the stored mode's words (e.g. "domain routing — only domains
       matched…"), and `aria-describedby` contains `route-mode-desc`.
     - Disabled cases: `opt(c, "apps").disabled`, `opt(c, "domains").disabled`, the reason in `opt(...).title`, and the
       `#route-mode-why-*` text as before. Drop the per-radio `aria-describedby` checks. Instead, the select's
       `aria-describedby` contains `route-mode-unavailable`.
     - Picks: `fireEvent.change(sel(c), { target: { value: "mesh" } })` instead of `fireEvent.click(radio(...))`.
       Check `sel(c).value` optimistic/reverted and `#route-mode-desc` following/reverting.
     - "switching the selector to App split" (AppsCard block): use `change` instead of `click`.
   - `src/IdNet.Client.Core/Web/ui/src/__tests__/page-polish.test.tsx` (~318–323): use `#route-mode` instead of
     `#route-mode-full` in the loop. The unique-ids check stays as is.
   - `src/IdNet.Client.Core/Web/ui/src/__tests__/apply-semantics.test.tsx`:
     - ~180: `badgesIn(c.querySelector("#route-mode")!.closest("label"))`.
     - ~213: `fireEvent.change(#route-mode, { target: { value: "mesh" } })` instead of clicking `#route-mode-mesh`.
   - Run `npm test`. The changed tests fail against the radio markup.
2. **Implement (GREEN)** in `ConnectionCard.tsx`:
   - Replace the `div#route-mode[role=radiogroup]` block with
     `<label htmlFor="route-mode" className="conn-setting" title="machine-wide, stored in routing.json — applies at the next connect">Routing mode{" "}<select id="route-mode" value={s.routeMode} aria-describedby={…} onChange={(e) => void setRouteMode(e.target.value as RouteMode)}>…</select>{" "}<ApplyBadge kind="next-connect" /></label>`.
   - Options: `ROUTE_MODES.map(({ mode, label }) => <option key={mode} value={mode} disabled={!!why} title={why ? \`${label} is not available here — ${why}\` : MODE_WORDS[mode]}>{label}</option>)`.
     Reuse the `unavailable` list, or compute `why` per option as now.
   - Directly after the label, add `<p id="route-mode-desc" className="dim hint">{MODE_WORDS[s.routeMode]}</p>`. Then
     the existing `#route-mode-unavailable` and `#route-mode-pending` paragraphs, unchanged.
   - `aria-describedby` = `["route-mode-desc", unavailable.length > 0 && "route-mode-unavailable", s.pending && s.liveMode && "route-mode-pending"].filter(Boolean).join(" ")`.
   - Update the file header comment and the block comment (it now says "four native radios…") to describe the select
     and the description line.
3. **Refactor / verify.** Run `npm test` and `npm run build` in `src/IdNet.Client.Core/Web/ui`. Then do a quick
   browser pass via `npm run dev:demo`: the select, the disabled options on a host fixture without local exit, the
   description line, and the phone width (≤ the `style.css` mobile breakpoint).
4. **Bundle.** Commit the regenerated `src/IdNet.Client.Core/Web/static/index.html`.
5. **Docs** via the `knowledge-base` skill: `knowledge-base/features/exit-routing/route-modes.md` (Interface: `#route-mode` is a
   `<select>`, disabled options with reasons, `#route-mode-desc`) and `knowledge-base/clients/android-client.md` (~109,
   ~156: "option" instead of "segment"). Add a `knowledge-base/log.md` entry.

Before / after:

```mermaid
flowchart LR
  subgraph Before
    L1["span#route-mode-label"] --- RG["div#route-mode role=radiogroup"]
    RG --> R1["radio full"] & R2["radio apps"] & R3["radio domains"] & R4["radio mesh"]
    RG --> B1[ApplyBadge]
    RG -.-> H1["p#route-mode-unavailable / #route-mode-pending"]
  end
  subgraph After
    L2["label.conn-setting 'Routing mode'"] --> S["NEW: select#route-mode"]
    S --> O1["option full"] & O2["option apps (disabled if unsupported)"] & O3["option domains (disabled if unsupported)"] & O4["option mesh"]
    L2 --> B2[ApplyBadge]
    S -.aria-describedby.-> D["NEW: p#route-mode-desc"]
    S -.aria-describedby.-> H2["p#route-mode-unavailable / #route-mode-pending"]
  end
  classDef changed stroke-width:3px
  class S,O1,O2,O3,O4,D changed
```

## Alternatives Considered

- **Custom ARIA combobox (button + listbox popup) with each mode's description and reason inside the list.** Rejected.
  It would be the first hand-rolled dropdown in the SPA (`components/` has none), with its own keyboard, focus,
  click-outside, positioning and WebView risks. It would also look different from the Transport select beside it. The
  visible `#route-mode-desc` line covers its main benefit at a fraction of the cost.
- **Hide unavailable modes instead of disabling them.** Rejected. A stored but unavailable mode (e.g. a hand-edited
  `domains` on Windows) would have no matching option, so the select would show the wrong value. Disabled options keep
  it truthful and match `LocalExitOption`.
- **Select id `#route-mode-select` (mirroring `#transport-select`).** Rejected in favour of keeping `#route-mode` on the
  select itself. The id the card and tests already know survives.

## Risks & Open Questions

- Native `<option title>` tooltips do not show in the open dropdown on Chromium/Windows or in Android WebView. This is
  accepted: reasons stay visible in `#route-mode-unavailable`, and the chosen mode's description is in
  `#route-mode-desc`.
- Android: the rebuilt bundle should be checked on a device or emulator (system picker, disabled entries greyed).
  Without that, the check is deferred to deployment-time verification, like the other Android UI items.
- No open questions.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Routing mode select + description line in ConnectionCard (tests, bundle) | done | `ConnectionCard.tsx`: the radio group was replaced by `label.conn-setting` > `select#route-mode` (disabled options with reasons) + `ApplyBadge`, a new `#route-mode-desc` line, and a composed `aria-describedby`. Tests in `route-mode`, `page-polish` and `apply-semantics` were rewritten test-first (RED: 9 failing), including a new stored-but-unavailable case. `Web/static/index.html` was rebuilt. |
| 2 | Update knowledge-base for the Routing mode select | done | `route-modes.md` Interface section rewritten (select, disabled options, `#route-mode-desc`, `aria-describedby`). The remaining "segment"/radio wording for this control was fixed in android-client, desktop-client, mesh-only-mode, exit-node-domain-routing, local-exit-node, mesh-access and index. `log.md` has a 2026-10-27 entry. |

**Changed areas:** Web UI `pages/connection/ConnectionCard.tsx` and 3 test files; the embedded bundle `Web/static/index.html`; 9 `knowledge-base` pages. Backend, API, CLI and storage are untouched.
**Verification:** web UI `npm test` 270/270 green (baseline 269/269); `npm run build` (tsc + vite) ok; `grep -rn "route-mode-full\|route-mode-mesh\|radiogroup" src/IdNet.Client.Core/Web/ui/src` returns nothing; the knowledge-base grep only hits the 2026-10-26 history entries in `log.md`.
**Manual checks remaining:**
- Browser pass (`npm run dev:demo`): select, disabled options on a host without local exit, `#route-mode-desc`, phone width.
- Android device/emulator: the system picker for the select, Domain routing greyed out.
