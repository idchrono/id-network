---
type: task
status: completed
created: 2026-10-24
updated: 2026-10-24
---

# Firewall page: Devices block full width, Access rules / Port forwards unchanged

## Status: Completed (2026-10-24 — 3d32064)

## Summary

On the client web UI's Firewall tab (≥1200px), widen the **Devices** card so it spans the whole content row, while **Access rules** and **Port forwards** keep exactly their current half-container widths. Yesterday's attempt (`a7d98fa`) edited only `style.css` but never rebuilt the embedded UI bundle, so users still see the old layout; this plan finishes that change properly and makes it actually ship.

## Context

- Layout source: `src/IdNet.Client.Core/Web/ui/src/style.css`, inside `@media (min-width: 1200px)` (~lines 326–333). The Firewall page grid is `#page-firewall.single.page { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); … max-width: 1480px }`.
- Page markup: `src/IdNet.Client.Core/Web/ui/src/pages/FirewallPage.tsx` — three `.card-block` sections in order: Devices, Access rules, Port forwards. No TSX changes needed.
- Current rendered layout at ≥1200px: `[Devices | Access rules]` first row, `Port forwards` second row left — all three cards ~half container width (~720px).
- Broken intermediate state already committed: `a7d98fa "widen Devices block on Firewall page at ≥1200px"` added
  `#page-firewall.single.page > .card-block:first-child { grid-column: span 2; min-width: 65%; max-width: 70vw; }`
  — the `min/max-width` pair acts as a stretch-cap hack and leaves dead space on wide screens.
- Shipping mechanism: the client serves the UI from the committed single-file bundle `src/IdNet.Client.Core/Web/static/index.html` (embedded via csproj `EmbeddedResource`, served by `Web/EmbeddedUi.cs`). The bundle does **not** contain the `a7d98fa` rule — that is why the fix never appeared. Regeneration path: `scripts/ui-build.sh` (npm ci + vite build for both web UIs); dotnet builds never run Node, so committing the regenerated static file is mandatory.

## Scope

Included:
- Replace the `a7d98fa` rule in `style.css` with a clean full-row span for the Devices card.
- Rebuild and commit `src/IdNet.Client.Core/Web/static/index.html`.

Excluded:
- No changes to `FirewallPage.tsx`, other pages, or the server web UI.
- Layout below 1200px unchanged (single centred column).
- Widths of Access rules / Port forwards cards unchanged (still one half-container track each).

## Acceptance Criteria

- [ ] At ≥1200px the Devices card spans the full content row (up to the 1480px container), no right-side dead gap caused by `max-width: 70vw`. *(rule verified in CSS + bundle; final visual confirmation left as manual browser pass)*
- [ ] Access rules and Port forwards render at their current width (one grid track ≈ half container) side by side under Devices. *(auto-placement semantics verified; final visual confirmation left as manual browser pass)*
- [x] Below 1200px nothing changes (single stacked column). — diff touches only rules inside the `@media (min-width: 1200px)` block.
- [x] The committed `src/IdNet.Client.Core/Web/static/index.html` contains the new rule (grep it) — i.e. the served binary will show the change. — grep shows `#page-firewall.single.page>.card-block:first-child{grid-column:1 / -1}`, zero occurrences of `70vw`.
- [x] Existing client UI tests (`npm test` in `Web/ui`) still pass; dotnet build unaffected. — 174/174 green post-change; no C#/csproj touched.

## Approach

1. In `src/IdNet.Client.Core/Web/ui/src/style.css`, inside the existing `@media (min-width: 1200px)` block, replace

   ```css
   #page-firewall.single.page > .card-block:first-child { grid-column: span 2; min-width: 65%; max-width: 70vw; }
   ```

   with a clean full-row span and update the adjacent comment:

   ```css
   /* Devices takes the whole first row; Access rules + Port forwards share the second row at their natural half widths */
   #page-firewall.single.page > .card-block:first-child { grid-column: 1 / -1; }
   ```

   Auto-placement then puts Access rules and Port forwards into columns 1–2 of the next row, each exactly one track wide as today.

   Before → after:

   ```mermaid
   flowchart TB
     subgraph now["Before"]
       direction LR
       D1["Devices (½)"] --- A1["Access rules (½)"]
       F1["Port forwards (½)"] --- E1["empty"]
     end
     subgraph after["After"]
       direction LR
       D2["Devices — full row (changed)"]
       A2["Access rules (½, unchanged)"] --- F2["Port forwards (½, unchanged)"]
     end
   ```

2. Regenerate the embedded bundle: `scripts/ui-build.sh` (or `npm run build` in `src/IdNet.Client.Core/Web/ui`). Verify with e.g. `grep 'grid-column:1/-1' src/IdNet.Client.Core/Web/static/index.html`.
3. Run `npm test` in `src/IdNet.Client.Core/Web/ui`; sanity-check a dotnet build embeds the refreshed file.
4. Commit `style.css` + regenerated `static/index.html` together (single logical change; matches the repo convention stated in `scripts/ui-build.sh`).

## Alternatives Considered

- **Option B — wide left column, fixed-width right column** (Devices tall on the left; Access over Forwards stacked on the right at today's width): restores the arrangement described in old code comments, but "wider" would only materialise on very large monitors (total width bounded by the window), requires custom tracks for all three cards and careful handling of intermediate widths — medium effort/risk vs S/low for Option A. Rejected in find-a-way; user chose A.
- **Keep `a7d98fa` as-is and just rebuild**: rejected — the `min-width: 65%; max-width: 70vw` cap leaves an inconsistent dead gap (~30% of viewport) to the right of Devices on wide screens instead of using the row.

## Risks & Open Questions

- Risk: none material — pure CSS inside an existing media query; worst case is visual, revertable in one commit.
- Manual verification (deployment-time): browser pass of the Firewall tab at ~1200 / 1440 / 1920px confirming Devices full-row and unchanged half-width side-by-side Access rules + Port forwards.
- Open questions: none.

## Implementation Result

**Status:** completed · **Date:** 2026-10-24 · **Commit:** 3d32064

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Full-row Devices rule + rebuilt embedded bundle | done | `style.css`: replaced the `a7d98fa` rule with `grid-column: 1 / -1` (+ updated comment); regenerated `Web/static/index.html` via `scripts/ui-build.sh`; client UI tests green |
| 2 | Update knowledge-base layout note | done | `knowledge-base/clients/desktop-client.md` ≥1200px paragraph now describes Devices spanning the full first row on Firewall, Access rules + Port forwards sharing the second row |

**Changed areas:** `src/IdNet.Client.Core/Web/ui/src/style.css` (one rule inside the existing media block) · `src/IdNet.Client.Core/Web/static/index.html` (rebuilt single-file bundle; also normalized the HTML wrapper lines from CRLF to LF — the committed artifact had mixed line endings, new vite output is pure LF; content diff beyond that is only the style line) · `knowledge-base/clients/desktop-client.md` (layout sentence).
**Verification:** orchestrator re-checks: CSS diff matches plan exactly; bundle contains `#page-firewall.single.page>.card-block:first-child{grid-column:1 / -1}` and zero `70vw`; `npm test` in `Web/ui` → 174/174 passed; server static artifacts rebuilt byte-identical (untouched); change scope limited to the three files above.
**Manual checks remaining:** browser pass of the client Firewall tab at ~1200 / 1440 / 1920px — Devices spans the full row with no right-side dead gap; Access rules and Port forwards side by side under it at half-container width each; below 1200px still a single stacked column.

