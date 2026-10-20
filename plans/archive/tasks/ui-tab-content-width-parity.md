---
type: task
status: completed
created: 2026-10-20
updated: 2026-10-20
---

# Full-Width Tab/Page Content in Both Web UIs

## Status: Completed (2026-10-20 — 7919c27)

## Summary

The server admin web UI renders Devices as a bare `<section>` that fills `main`, while the Backups / Downloads / Logs tabs are wrapped in `.card` — a class sized for modal dialogs (`width: 460px`) — so their content sits in a narrow box on a wide page. The client web UI has the same disease with its own wrapper: all seven pages use `.single { max-width: 900px }`, and only Connection/Firewall already have an explicit override lifting that cap to `1480px`. This task makes content width consistent within each app: server tabs fill `main` like Devices, client pages match the current Connection/Firewall width. Pure CSS + five className edits; no C#, protocol or API changes.

## Context

- Root cause (server): `.card { … width: 460px }` at `src/IdNet.Server/Web/ui/src/style.css:118`. Page-level consumers: `BackupsPage.tsx`, `DownloadsPage.tsx`, `LogsPage.tsx`; dialog-only consumers that must stay narrow: `ModalHost.tsx:25`, `ActionCard.tsx:21`, `AddDeviceFlow.tsx:116` (gate keeps 340px via the more specific `.gate .card { width: 340px }`).
- Root cause (client): `.single { … max-width: 900px; margin: 0 auto }` at `src/IdNet.Client.Core/Web/ui/src/style.css:121`. Consumers are exactly the seven page wrappers (`#page-{connection,dns,routing,firewall,statistics,updates,logs}` in `pages/*Page.tsx`). Precedent already exists: `#page-connection.single.page, #page-firewall.single.page { … max-width: 1480px }` at `style.css:327` ("max-width lifts the old 900px cap so each column is usable").
- Both UIs are Vite single-file bundles built by `scripts/ui-build.sh` into committed static files (`src/IdNet.Server/Web/static/{index,join,downloads}.html`, embedded via `<EmbeddedResource Include="Web\static\**" />`; client: `src/IdNet.Client.Core/Web/static/index.html`). Source and regenerated statics must be committed together or binaries keep shipping the old UI.
- TSX/CSS are outside the GitNexus index (C# only) — no graph impact analysis applies; C# is untouched, so a pre-commit `detect_changes` will show only expected static-bundle diffs.
- Background plans (archived): `server-web-ui-tabs`, `web-ui-dns-updates-pages`, `client-web-navbar`.

## Scope

Included:

- Server UI CSS rules for a full-width page-card variant + compact form fields inside it; className edits in the three server pages (including their loading states).
- Client UI base `.single` cap lifted 900px → 1480px, plus the now-stale comment fix next to the connection/firewall override.

Excluded:

- Modal dialogs (`ModalHost`, `ActionCard`, `AddDeviceFlow`), gate form (340px) and join page — untouched by design; they keep their narrow widths without any code change because the new rule is a modifier class, not a base-class rewrite.
- The redundant-but-harmless `max-width: 1480px` inside the connection/firewall override — left as-is (cleanup deferred).
- Tab button widths in `.tab-bar`, C#, endpoints, tests, and any layout work beyond width parity.

## Acceptance Criteria

- [ ] Server admin UI at desktop widths (≥1280/1440/1920px): Backups, Downloads and Logs content fills the full `main` width — pixel-equal to what Devices shows; card frame (panel bg/border/radius/padding) preserved.
- [ ] Server: tables inside those cards (backups archives, downloads versions) and the logs list span the full width; form fields stay compact (`max-width: 560px`); intro paragraphs capped at `70ch`.
- [x] Server: add-device modal, gate card (340px), join page render exactly as before.
- [ ] Client UI: DNS, Routing, Statistics, Updates and Logs pages render centered with the same max width as Connection/Firewall do today (`1480px`); tables keep their internal `.table-wrap` scrolling — no new horizontal scrollbar at desktop widths.
- [x] `npm test` green in both `src/IdNet.Server/Web/ui` and `src/IdNet.Client.Core/Web/ui`.
- [x] `scripts/ui-build.sh` run after the edits; regenerated statics committed together with sources. Only each app's index bundle imports style.css (join/downloads carry their own inline `<style>`), so exactly two files change: `src/IdNet.Server/Web/static/index.html` and `src/IdNet.Client.Core/Web/static/index.html`; join.html / downloads.html must come out unchanged from the deterministic rebuild.

## Approach

1. **Server CSS** — `src/IdNet.Server/Web/ui/src/style.css`: insert after the `.card …` rule block (after line 124, before `.btns`):
   ```css
   /* page-level card variant for the Backups / Downloads / Logs tabs: fills main like Devices' section */
   .card.page { width: auto; max-width: none; }
   .card.page p { max-width: 70ch; }        /* intro prose stays readable on wide screens — tune in browser pass if needed */
   .card.page .field { max-width: 560px; }  /* form controls stay compact inside the full-width panel */
   ```
   `.card.page` outranks base `.card` by specificity, so no ordering hazard and zero effect on dialog/gate/join cards.
2. **Server TSX** — change `className="card"` → `"card page"` at exactly five sites (loading states included so the width doesn't jump when data arrives): `BackupsPage.tsx:35` + `:38`, `DownloadsPage.tsx:200` + `:203`, `LogsPage.tsx:69`.
3. **Client CSS** — `src/IdNet.Client.Core/Web/ui/src/style.css:121`: `.single { … max-width: 900px; }` → `max-width: 1480px`; update the stale comment at lines ~327–328 (it says "lifts the old 900px cap" — after this edit the base IS 1480 and those rules only add the two-column grid).
4. **Verify** — `npm test` in both ui dirs; run `scripts/ui-build.sh`; confirm the two changed index bundles carry exactly what steps 1–3 edited (server: new CSS rules + `"card page"` class strings; client: lifted `.single` cap) and that join.html / downloads.html are byte-unchanged.
5. **Commit** sources + regenerated static files together, per `ui-build.sh`'s header contract.

Before / after:

```mermaid
flowchart LR
  b1["Backups · Downloads · Logs<br/>.card — width:460px"] -->|"CSS .card.page {width:auto}"| a1[".card page — fills main like Devices<br/>fields ≤560px · prose ≤70ch"]:::changed
  d1[Devices <section> full-width] -. unchanged .-> d2[Devices <section> full-width]
```

```mermaid
flowchart LR
  b2["DNS · Routing · Statistics · Updates · Logs<br/>.single — max-width:900px"] -->|"CSS base cap → 1480px"| a2[".single pages ≤1480px, centered =<br/>current Connection/Firewall width"]:::changed
```

## Alternatives Considered

- **Server Option B** (flip `.card` base to fluid + explicit narrow `modal-card` class on all three dialog consumers) — rejected: wider regression surface across every modal flow for the same visual result.
- **Server Option C** (drop the card wrapper entirely; restructure pages as bare `<section>` like DevicesPage and restyle forms/lists separately) — rejected: M–L effort, biggest visual diff, redesign beyond what was asked.
- **Client Option C2** (`max-width: none` edge-to-edge on all client pages + removing the 1480px precedent override) — rejected by explicit decision: target is exactly the current Connection/Firewall width (1480px), not full bleed.
- **Equal tab-button widths in `.tab-bar`** — superseded initial reading of the request before clarification; the user meant content width, not button width.

## Risks & Open Questions

No blocking open questions — every decision from the find-a-way record is settled above. Review-time tuning items (non-blocking):

- `560px` field cap and `70ch` prose cap are aesthetic values pinned in discussion; confirm they look right during the browser pass at 1280/1440/1920px and adjust if needed.
- The client base `.single` change hits all seven pages simultaneously — audited: only page wrappers consume it (grep), no other selectors depend on ≤900px; connection/firewall overrides stay valid since their explicit `max-width` equals the new base. Risk low, verified in browser pass.
- The join/downloads bundles do NOT share style.css (each entry carries its own inline `<style>`; only index.html imports it) — confirmed during implementation: both came out byte-identical after regeneration. No dead rules anywhere.

## Implementation Result

**Status:** completed · **Date:** 2026-10-20 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Server admin UI full-width cards | done | `.card.page {width:auto; max-width:none}` + `p ≤70ch` / `.field ≤560px` rules in server style.css (pure insertion after the base card block); className `"card"` → `"card page"` at exactly five sites across Backups/Downloads/Logs pages incl. loading states |
| 2 | Client web UI page width cap lift | done | `.single { max-width: 900px }` → `1480px`; stale comment clause above the connection/firewall override updated (the rule itself byte-identical) |
| 3 | Regenerate embedded bundles + final test pass | done | scripts/ui-build.sh exit 0; both index bundles carry exactly the intended delta, join/downloads byte-identical to HEAD; vitest green on orchestrator re-run after rebuild |

**Changed areas:** `src/IdNet.Server/Web/ui` (style.css + BackupsPage/DownloadsPage/LogsPage) and its embedded bundle `Web/static/index.html`; `src/IdNet.Client.Core/Web/ui` (style.css only) and its embedded bundle `Web/static/index.html`. No C# touched.
**Verification:** vitest server-ui 11/11, client-ui 174/174 green on orchestrator re-run after rebuild; character-level diff of both regenerated bundles matches exactly the intended deltas (5× `"card"` → `"card page"` JS literals + three minified `.card.page` CSS rules in the server bundle; single `max-width:900px`→`1480px` declaration change in the client bundle); join.html/downloads.html byte-identical to HEAD. AC "modal/gate/join unchanged" demonstrated by source+bundle input identity (their JSX/CSS and bundles are untouched), not by a browser render — visual confirmation still rides along with the pass below.
**Manual checks remaining:** Browser pass at ≥1280/1440/1920px: (a) server admin UI — Backups/Downloads/Logs fill `main` like Devices, tables + logs list full width, fields compact ≤560px, intro paragraphs readable; add-device modal / gate card / join page unchanged. (b) client web UI — DNS/Routing/Statistics/Updates/Logs centered at the same max width as Connection/Firewall today, no new horizontal scrollbar (.table-wrap scrolls internally), forms usable.
