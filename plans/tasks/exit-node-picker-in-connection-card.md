---
type: task
status: implemented
created: 2026-10-27
updated: 2026-10-27
---

# Connection page: move the Exit Node picker into the Connection card, under Transport

> Implemented 2026-10-27 (uncommitted) — see Implementation Result below.

## Summary

The Full-tunnel target picker ("Exit Node", `#gateway-select`) lives in its own `#gateway-panel` card next to the Connection card. It is a
connection setting (Full tunnel's "unmatched traffic goes to"), so it belongs with the other machine-wide settings. Move it into the
Connection card as a third stacked `.conn-settings` line directly under "Transport". The separate card goes away; behaviour (persist
`ExitNodes.Default`, live select while a Full-tunnel session runs, Android "applies at the next connect") does not change.

## Context

- `src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx` renders `StatusHero`, `ConnectBar`, a `section.card-block` with
  `ConnectionCard` + `ProfilesTable`, and then `<ExitNodePanel />` as a sibling card.
- `pages/connection/ConnectionCard.tsx` renders the `.conn-settings` block with two `label.conn-setting` lines: Routing mode
  (`#route-mode` + `#route-mode-desc` / `#route-mode-pending`) and Transport (`#transport-select`), each with an `ApplyBadge`.
- `pages/connection/ExitNodePanel.tsx` is `section.card-block#gateway-panel`: a `.net-head` with the "Exit Node" h2 and the
  `label[for=gateway-select]` "Unmatched traffic goes to", the `#gateway-select` (auto / gateways / offline stored node / "this device
  (direct)"), `#gateway-status`, `#gateway-local-hint` (Android), `#gateways-empty`, and a collapsed `Hint`. In Mesh only it renders
  nothing but the dim `MESH_ONLY_HINT`.
- `style.css`: at ≥1200px `#page-connection` is a two-column grid; `#page-connection > #gateway-panel { grid-column: 2; }` pins the
  panel to column 2 — after the move column 2 would be empty. `.conn-row` is commented as "still used by the Exit Node panel".
- `ConnectionCard` re-renders at 1 Hz for the DNS-mode line; `ExitNodePanel` subscribes to `st` (state frame). The two must stay separate
  components so neither drags the other into its renders (render-isolation convention).
- Tests touching the panel: `__tests__/route-mode.test.tsx` ("exit-node target picker" block — label text, options, status, mesh test
  asserting `#gateway-panel` is null), `__tests__/page-polish.test.tsx` ("connection card rows" — the `.conn-settings` membership check,
  `#gateway-status` text), `__tests__/hash-a11y.test.tsx` (`#gateway-select` labelled).
- Docs: `knowledge-base/clients/desktop-client.md` (Connection page paragraph ~l.291, the "only `#gateway-panel` is pinned to column 2"
  line ~l.302), `knowledge-base/features/exit-routing/route-modes.md` (target picker bullet ~l.300), `mesh-only-mode.md` (~l.125),
  `knowledge-base/clients/android-client.md` (~l.155, "the SPA's Exit Node panel").
- The same SPA is embedded in the Android shell, so the phone layout is affected too.

## Scope

Included:
- The picker and everything that belongs to it (`#gateway-status`, `#gateway-local-hint`, `#gateways-empty`, the "how it works" `Hint`)
  move into the Connection card's `.conn-settings`, right under the Transport line.
- The `#gateway-panel` card, its `.net-head` and the "Exit Node" h2 are removed; the wide-screen grid no longer reserves column 2 for it.
- Tests, the regenerated `Web/static/index.html` bundle, and the knowledge-base pages above.

Excluded:
- Any change to target semantics, `/api/routing` / `/api/gateway/select`, the option list, toasts, or the StatusHero exit line.
- The Routing page (its read-only "unmatched traffic →" mirror stays as is).
- The server Web UI.

## Acceptance Criteria

- [x] In Full tunnel the Connection card shows three stacked setting lines in order: Routing mode, Transport, Exit node; there is no
      separate Exit Node card on the page.
- [x] The Exit node line is a `label.conn-setting` (visible text "Exit node") wrapping `#gateway-select`, a direct child line of
      `.conn-settings`, laid out like Transport; `#gateway-status`, `#gateway-local-hint` (Android), `#gateways-empty` and the
      "how it works" hint follow it inside the card.
- [x] Picking a target behaves exactly as before (PUT `exitNodes.default`, live `POST /api/gateway/select` in a connected Full-tunnel
      session, "applies at the next connect" toast otherwise / on Android boundary crossings); existing route-mode tests for the picker
      pass with only selector/label adjustments.
- [ ] Mesh only: no Exit node line and no `#gateway-select`; `MESH_ONLY_HINT` shows in its place under Transport; the stored target is
      untouched and reappears when switching back to Full tunnel.
- [x] The 1 Hz DNS-mode line does not re-render the picker and state frames do not re-render the rest of the card (picker stays its own
      component with its own store subscription).
- [x] ≥1200px: the Connection card is not squeezed into one half of an otherwise empty two-column grid; no `#gateway-panel` CSS remains.
- [ ] < 600px (incl. the Android shell): the Exit node line wraps like the other `.conn-setting` lines, no horizontal overflow.
- [x] `hash-a11y` sweep: `#gateway-select` has an accessible name; no unlabelled controls.
- [x] `npm test` and the UI type-check pass; `Web/static/index.html` regenerated via `scripts/ui-build.sh`.
- [x] knowledge-base pages describe the picker as a Connection-card setting line under Transport (no "Exit Node panel"/`#gateway-panel`).

## Approach

1. **Impact first** (CLAUDE.md): `impact` on `ExitNodePanel`, `ConnectionCard`, `ConnectionPage` (upstream); report risk.
2. **Rename the component** with GitNexus `rename`: `ExitNodePanel` → `ExitNodeSetting`, file `pages/connection/ExitNodePanel.tsx` →
   `pages/connection/ExitNodeSetting.tsx` (`git mv`). Keep all ids (`#gateway-select`, `#gateway-status`, `#gateway-local-hint`,
   `#gateways-empty`) so tests and docs anchors survive.
3. **Reshape its markup** — drop the `section.card-block#gateway-panel`, the `.net-head` and the h2. Full tunnel renders a fragment:
   - `<label htmlFor="gateway-select" className="conn-setting" title="Full tunnel: where traffic goes that no selected app or domain rule claims">Exit node{" "}<select id="gateway-select" …>…</select></label>`
     (drop the now-redundant `aria-label`/`title` "Unmatched traffic goes to" on the select — the wrapping label names it; keep
     "unmatched traffic goes to" wording in the tooltip). No `ApplyBadge`: the pick is live in a connected Full-tunnel session but
     next-connect on Android boundary crossings, so a single glyph would lie; the status line + toasts already say which.
   - then `#gateway-status`, `#gateway-local-hint`, `#gateways-empty` as `p.dim` hint lines (same classes as `#route-mode-desc`), and
     the `Hint`.
   - Mesh only: `<p className="dim hint">{MESH_ONLY_HINT}</p>` (unchanged text).
   Update the file header comment to say it is a Connection-card setting line.
4. **Mount it in ConnectionCard** — render `<ExitNodeSetting />` as the last child of `.conn-settings`, after the Transport label.
   Update ConnectionCard's header comment ("three stacked labelled setting lines … Routing mode, Transport, Exit node").
5. **ConnectionPage** — remove the `<ExitNodePanel />` sibling, its import and its comment; update the page header comment
   (no exit-node card in column 2).
6. **style.css** — delete `#page-connection > #gateway-panel { grid-column: 2; }`; take `#page-connection.single.page` out of the
   two-column grid selector (Firewall keeps it) so the hero, connect bar and the Connection card stack in one centred column; keep the
   `#status-hero` / `#connect-bar` rules (sticky still works in the flex column). Fix the `.conn-row` comment or remove `.conn-row`
   if nothing uses it anymore (grep first). Check the `.conn-setting { width: max-content }` line still looks right with the long
   gateway labels; the < 600px override already wraps.
7. **Tests** (red first, then green):
   - `page-polish.test.tsx` "connection card rows": add `#gateway-select` to the `.conn-settings` membership loop and assert the line
     order `#route-mode`, `#transport-select`, `#gateway-select`.
   - `route-mode.test.tsx` "exit-node target picker": label text → `"Exit node"` (`label[for="gateway-select"]`); assert no
     `#gateway-panel` / no `.card-block` around the picker other than the Connection card; mesh test asserts `#gateway-select` is null
     and `MESH_ONLY_HINT` is inside `.conn-settings`.
   - `render-isolation.test.tsx`: add a case — a stats tick (DNS line) does not re-render `ExitNodeSetting`, a state frame does not
     re-render `ProfilesTable`/the card head (wrap the module like the existing ones).
   - `hash-a11y.test.tsx`: unchanged, must stay green.
8. **Bundle** — `scripts/ui-build.sh` to regenerate `src/IdNet.Client.Core/Web/static/index.html`; check the demo (`npm run dev:demo`)
   at 400 / 768 / 1280 / 1920 px, dark + light.
9. **Docs** via the `knowledge-base` skill: desktop-client.md (Connection paragraph, grid line), route-modes.md (target picker bullet),
   mesh-only-mode.md, android-client.md; `log.md` entry.
10. `detect_changes` before committing.

Before / after (Full tunnel):

```mermaid
flowchart TB
  subgraph Before
    H1[StatusHero] --> B1[ConnectBar]
    B1 --> C1["Connection card<br/>Routing mode · Transport · DNS line · Profiles"]
    B1 --> E1["Exit Node card (#gateway-panel, column 2)<br/>Unmatched traffic goes to [select] · status · hint"]
  end
  subgraph After
    H2[StatusHero] --> B2[ConnectBar]
    B2 --> C2["Connection card<br/>Routing mode · Transport · Exit node [select]<br/>status · hints · DNS line · Profiles"]
  end
```

## Alternatives Considered

- **Keep `ExitNodePanel`'s logic inline in `ConnectionCard`** — rejected: the card re-renders at 1 Hz for the DNS line and the picker
  subscribes to the state frame; merging them breaks render isolation and grows the card's subscription.
- **Keep the two-column grid and make the Connection card span both columns** — viable, but with nothing left for column 2 the grid has
  no purpose on this page; dropping Connection from the grid selector is simpler and keeps one rule set.
- **Show the line disabled in Mesh only instead of hiding it** — rejected to keep today's semantics (the picker is not rendered in Mesh
  only) and the existing mesh-only hint behaviour.
- **Add an ApplyBadge to the Exit node line** — rejected: its apply timing depends on session/host (live vs. next connect on Android),
  a fixed glyph would be wrong in one of the cases.

## Risks & Open Questions

- Visible label: "Exit node" (matches the user's wording and the sentence case of "Routing mode"/"Transport"); the old
  "Unmatched traffic goes to" survives only in the tooltip and the `#gateway-status` line. Revisit if that reads too terse.
- Mesh only shows `MESH_ONLY_HINT` right under `#route-mode-desc`, which already says "mesh only — …"; two similar dim lines. Acceptable
  for parity; could drop the hint later if it looks redundant.
- Dropping `#page-connection` from the wide grid changes the desktop layout (one centred column up to 1480 px); confirm visually that
  the profiles table and setting lines don't look over-stretched — fall back to "card spans both columns" if they do.
- Android on-device pass (same SPA in the WebView) is deployment-time verification.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Exit node line inside the Connection card | done | `ExitNodePanel.tsx` → `ExitNodeSetting.tsx` (`git mv`, renamed by hand — GitNexus `rename` dry run missed the definition); the `#gateway-panel` card became a `label.conn-setting` "Exit node" line under Transport, mounted `memo()`'d in `ConnectionCard` so the 1 Hz DNS line never re-renders it; status/hint lines + Hint follow it; Mesh only shows `MESH_ONLY_HINT` in its place; tests in `route-mode`, `page-polish`, `render-isolation` (+3 cases) |
| 2 | Wide-screen layout cleanup + regenerate the bundle | done | `style.css`: ≥1200px grid now Firewall only (Connection is one centred column), `#gateway-panel`/`#status-hero` grid rules and the unused `.conn-row` removed, `#connect-bar` keeps sticky; `Web/static/index.html` regenerated, server bundles unchanged |
| 3 | Update knowledge-base | done | desktop-client, route-modes, mesh-only-mode, android-client, node-agent describe the "Exit node" line under Transport and the single-column Connection layout; two `log.md` entries |

**Changed areas:** `src/IdNet.Client.Core/Web/ui/src` (Connection page components, `style.css`, tests), `src/IdNet.Client.Core/Web/static/index.html` (regenerated bundle), `knowledge-base/` (5 pages + log).
**Verification:** client UI `npx vitest run` 284/284 green (baseline 281 + 3 new), `npx tsc --noEmit -p .` clean, `npm run lint` clean, `bash scripts/ui-build.sh` ok; `grep gateway-panel|ExitNodePanel|conn-row` in `Web/ui/src` empty.
**Manual checks remaining:**
- Browser pass via `npm run dev:demo` at 400 / 768 / 1280 / 1920 px, dark + light: three setting lines with the picker under Transport, the single-column Connection layout not over-stretched at 1920 px, no horizontal overflow at phone width.
- Mesh only → Full tunnel round trip in the browser: the stored target reappears in the picker.
- Android on-device pass (same SPA in the WebView): the Exit node line wraps at phone width, "this device (direct)" hint visible.
