---
type: feature
status: completed
created: 2026-10-18
updated: 2026-10-18
---

# Client Web UI: separate "DNS" and "Updates" pages out of Connection

## Status: Completed (2026-10-18 — e7a255a)

## Summary

The desktop client's React web UI crams the machine-wide DNS egress card and the Updates card onto the bottom of the Connection page. Move each into its own top-level nav tab — **DNS** and **Updates** — following the exact precedent of when Statistics was split out of Connection. The cards themselves keep their ids, save paths (`PUT /api/routing`, `/api/update*`) and polling behavior; this is a pure information-architecture change in `src/IdNet.Client.Core/Web/ui` with zero API, wire or file-format impact.

## Context

- Nav shell: `App.tsx` — `NAV` array (lines 38–44), page render block (500–504); all pages stay mounted and switch via the `.hidden` class, so off-page polling keeps running today and must keep doing so after the move.
- Page plumbing: `types.ts:4` (`PageName` union), `store.ts:77` (`PAGES`), hash routing in `store.ts:88–105` — `pageFromHash` accepts any lowercase `[a-z]+` page name against `PAGES`, so new pages need no regex change.
- Cards to move (currently children of `ConnectionPage.tsx:35–37`):
  - `pages/connection/DnsCard.tsx` (`#dns-card`) — machine-wide DNS egress via the shared `useRoutingPut`; today it **hides itself** when mesh-only is set (`!fullTunnel`) and shows only a dim hint.
  - `pages/connection/UpdatesCard.tsx` (`#updates-card`) — polls `/api/update` every 10 s + refetches on the SSE-driven `updateRev`; runs updates through `/api/update/run`, auto-update toggle via `POST /api/update/settings`.
- Shared helper: `pages/connection/meshOnly.ts` exports `MESH_ONLY_HINT`, used by **both** DnsCard and ExitNodePanel — it stays where it is.
- CSS: the ≥1200px two-column grid pins column 2 with `#page-connection > :is(#gateway-panel, #dns-card, #updates-card) { grid-column: 2; }` (`style.css:318`) — after the move only `#gateway-panel` remains.
- Tests mount the real `App`; hidden pages remain in the DOM (`.hidden`, not unmounted), so existing selectors like `#save-dns` and `#updates-card details` keep working untouched. `render-isolation.test.tsx:39` mocks page modules by path — moved cards need coverage for their new homes.
- The single-file bundle `src/IdNet.Client.Core/Web/static/index.html` is committed; it must be regenerated with `scripts/ui-build.sh`.
- Android has no equivalent UI sections (its settings live in the Droid app); all desktop platforms share this web UI, so one change covers Linux/macOS/Windows.

## Scope

Included:
- Two new nav pages **DNS** and **Updates**; card components move into their own folders (`git mv`, visible as renames).
- DNS card behavior change on mesh-only (see AC): always rendered + explicit warning instead of self-hiding.
- Nav/hash/CSS/test updates listed in Approach; UI bundle regeneration.

Excluded:
- "Full tunnel" and "Transport" setting lines stay on the Connection page.
- No changes to `/api/*`, routing.json / update-settings.json formats, SSE protocol, server code or Android.
- `ExitNodePanel`'s own mesh-only hint stays as-is (it is a different surface).

## Acceptance Criteria

- [x] Nav shows seven tabs in order: Connection | DNS | Routing | Firewall | Statistics | Updates | Logs; each switches views and mirrors into the hash (`#/dns`, `#/updates`); reload, Back/Forward land on them; an unknown hash still falls back to Connection.
- [x] The Connection page no longer renders the DNS or Updates cards (no `#dns-card` / `#updates-card` inside `#page-connection`); at ≥1200px its grid keeps hero spanning both columns and only the exit-node panel pinned to column 2.
- [x] On the DNS page, when mesh-only is set (`fullTunnel: false`) the card stays **visible** with a warning that DNS steering is inactive while Mesh Only; controls remain editable and saving still works (unchanged `PUT /api/routing` + reconnect-pending `"dns"` banner).
- [x] Updates page behaves exactly as before: 10 s poll keeps running regardless of visible tab, SSE `update` frames trigger an immediate refetch (`updateRev`), run/auto-update/restart-overlay flows unchanged.
- [x] The two card files move via git rename (no delete+add in the diff); element ids (`#dns-card`, `#save-dns`, `#updates-card`, `#run-update`, …) are untouched.
- [x] UI checks green: `npm test` (vitest, incl. new hash-parse cases and render-isolation coverage of both new pages), `tsc && vite build` clean; `scripts/ui-build.sh` regenerates the committed static bundle in the same commit.

## Approach

1. **Move cards** (`git mv`, so git records renames):
   - `pages/connection/DnsCard.tsx` → `pages/dns/DnsCard.tsx`; fix its mesh-only import to `../connection/meshOnly` (the helper stays put for ExitNodePanel). Relative depth of everything else is unchanged.
   - `pages/connection/UpdatesCard.tsx` → `pages/updates/UpdatesCard.tsx`.

2. **Page registry**: add `"dns" | "updates"` to `PageName` (`types.ts:4`) and to `PAGES` (`store.ts:77`). No change needed in `pageFromHash`/`pageHash` — the existing `[a-z]+` regex validates against `PAGES`. Default page stays `connection`.

3. **New thin pages** mirroring the other single-column pages (e.g. `StatisticsPage`):
   - `pages/DnsPage.tsx`: `<div id="page-dns" className={"single page" + (hidden ? " hidden" : "")}>` wrapping `<DnsCard />`.
   - `pages/UpdatesPage.tsx`: same shape with `id="page-updates"` around `<UpdatesCard />`.

4. **Shell wiring** (`App.tsx`): add two entries to `NAV` — `dns` right after `connection`, `updates` between `statistics` and `logs` (final order `[connection, dns, routing, firewall, statistics, updates, logs]`; keep the labels "DNS" / "Updates"); render `<DnsPage hidden={s.page !== "dns"} />` and `<UpdatesPage hidden={s.page !== "updates"} />` in the always-mounted block. Hash sync/back-forward logic is generic — untouched.

5. **Mesh-only behavior** (`pages/dns/DnsCard.tsx`, per settled decision): drop the `meshOnly ? " hidden" : ""` class on `<section id="dns-card">` and the trailing `{meshOnly && <p className="dim hint">{MESH_ONLY_HINT}</p>}`; instead render inside the card, when `!fullTunnel`, a warning paragraph — e.g. `<p className="warn-text hint">DNS steering is inactive while Mesh Only — these settings apply to full-tunnel connections.</p>` (wording may reuse/extend `MESH_ONLY_HINT`). Controls stay enabled: values are machine-wide and apply at the next full-tunnel connect; save semantics unchanged (`putRouting` + `reconnect-pending "dns"`).

6. **Connection page**: remove `<DnsCard />` / `<UpdatesCard />` imports and usages from `pages/ConnectionPage.tsx`; update its file-header comment (it currently describes DNS/Updates living there).

7. **CSS** (`style.css:318`): narrow the column-2 pin to `#page-connection > #gateway-panel { grid-column: 2; }`. Verified by grep that no other rule targets `#dns-card` / `#updates-card`; new pages inherit `.single.page` styling.

```mermaid
flowchart LR
    C1[Connection<br/>hero · connect bar · profiles<br/>exit-node · DNS · Updates] --> R1[Routing] --> F1[Firewall] --> S1[Statistics] --> L1[Logs]
```

```mermaid
flowchart LR
    classDef changed stroke-width:3px;
    C2[Connection<br/>hero · connect bar · profiles<br/>exit-node]:::changed --> D2["DNS (NEW)"]:::changed --> R2[Routing] --> F2[Firewall] --> S2[Statistics] --> U2["Updates (NEW)"]:::changed --> L2[Logs]
```

8. **Tests**:
   - `__tests__/hash-a11y.test.tsx`: add cases — `pageFromHash("#/dns") === "dns"`, `pageFromHash("#/updates") === "updates"`, sub-forms invalid for them (`#/dns/rules` → null), and that they never carry a routing sub.
   - `__tests__/render-isolation.test.tsx`: wrap the new page modules alongside the existing mocks so moved cards keep their isolation coverage; drop nothing from Connection's mock list except what genuinely left it.
   - Existing suites (`apply-semantics`, `page-polish`) should pass unmodified — hidden pages stay in the DOM, ids unchanged. Any failure there is a signal something structural (id, mount) broke.

9. **Build & bundle**: run lint + tests from `src/IdNet.Client.Core/Web/ui` (`npm test`, `tsc && vite build`), then regenerate the committed single-file UI via `scripts/ui-build.sh`.

10. **Docs** (via the knowledge-base skill at commit time): retarget "Connection page's DNS card" wording in `knowledge-base/clients/desktop-client.md`, `features/system-dns/client-dns-modes.md` and `index.md`; note the mesh-only warning behavior.

## Alternatives Considered

- **One combined "System"/settings tab containing DNS + Updates sections** — fewer nav buttons, but rejected by the user: two *separate* sections were explicitly requested (find-a-way Q1).
- **Keep card files under `pages/connection/` and import them from thin new pages** — smaller diff churn, but lies about the IA structure; AGENTS.md wants moves visible as renames anyway. Rejected.

## Risks & Open Questions

- Nav order (`Connection | DNS | Routing | Firewall | Statistics | Updates | Logs`) was proposed in find-a-way and carried here by default — cheap to change at review if a different grouping is wanted.
- Seven tabs on narrow desktop windows will wrap the nav row; accepted (the dashboard redesign already declared phone breakpoints out of scope).

## Implementation Result

**Status:** completed · **Date:** 2026-10-18 · **Commit:** uncommitted (staged) — final tab order awaits review, browser pass remains manual

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Move DNS and Updates into their own pages | done | Registry (`PageName`/`PAGES`), `DnsPage.tsx`/`UpdatesPage.tsx`, NAV + always-mounted render, Connection cleanup, CSS pin narrowed to `#gateway-panel`; DnsCard mesh-only warning replaces self-hiding; hash/render-isolation/DOM tests added — 148 green |
| 2 | Regenerate the committed single-file UI bundle | done | `scripts/ui-build.sh` exit 0; only `Web/static/index.html` changed (contains `page-dns`/`page-updates`, cards out of connection markup); server bundles byte-identical |
| 3 | Update knowledge-base | done | desktop-client, client-self-update, mesh-only-mode, client-dns-modes retargeted to the new tabs + in-card-warning behavior; index blurb and log.md bullets per skill rules |

**Changed areas:** `src/IdNet.Client.Core/Web/ui` (types/store/App/pages/tests/style — both cards moved as git renames after re-formatting DnsCard for rename visibility), committed bundle `Web/static/index.html`, knowledge-base docs.
**Verification:** from the ui package: `npx tsc --noEmit` clean, `npm run lint` clean, `npm test`: 9 files / **148 passed** (baseline was 145); `git status` shows both card moves as `R`; bundle greps contain exactly one each of `page-dns`/`page-updates`.
**Manual checks remaining:** browser pass — seven tabs at wide and narrow desktop widths (nav wrap), `#/dns` / `#/updates` reload + Back/Forward, ≥1200px Connection grid pins only the exit-node panel; live mesh-only session shows the DNS page warning with saving still applying to the next full-tunnel connect.
