---
type: task
status: completed
created: 2026-10-26
updated: 2026-10-26
---

# Web UI: mobile & tablet layouts for both SPAs (shared responsive layer)

## Status: Completed (2026-10-26 — 4541cdd)

## Summary

Both React web UIs — the client SPA (`src/IdNet.Client.Core/Web/ui`, also the whole Android app UI inside a WebView since 27b80c1) and the server admin SPA (`src/IdNet.Server/Web/ui`, opened from any phone browser) — were built desktop-only: the page scrolls sideways at phone widths, modals can't be scrolled, tap targets are ~24–30 px and icon buttons explain themselves only through hover `title=`. This task makes both UIs **comfortable on a phone (≥ 400 px) and on a tablet**, without touching the ≥ 1200 px desktop look. find-a-way settled **Option B**: one shared responsive layer in `src/IdNet.WebShared/responsive/` (a `responsive.css` + a `PageMenu` component), consumed by both SPAs exactly like `@shared/logconsole` already is — tables turn into cards through a markup convention, modals become full-screen sheets, navigation collapses into a ☰ menu, touch targets grow on coarse pointers. The Android shell gets edge-to-edge/IME inset handling so the UI never sits under the system bars or the keyboard.

## Context

- **Prior art.** `plans/archive/tasks/client-web-ui-dashboard-redesign.md` excluded mobile explicitly ("desktop-only, no phone breakpoints") and introduced the client tokens (`--s1…--s6`, `--fs-*`, `--r-card`) plus the only media query, `@media (min-width: 1200px)` (two-column grid on Connection/Firewall, sticky `#connect-bar`). `plans/archive/features/android-web-ui-parity.md` put that same SPA into the Android WebView and left "visual pass of seven pages dark+light on the physical screen" as deployment-time verification — this task is where that pass finally gets a layout designed for it.
- **What breaks today at ~360–400 px** (from CSS, `src/IdNet.Client.Core/Web/ui/src/style.css` / `src/IdNet.Server/Web/ui/src/style.css`):
  1. `#navbar` (7 buttons ≈ 570 px wide) and the server `.tab-bar` (5 tabs ≈ 460 px) neither wrap nor scroll → page-level horizontal scroll.
  2. `header` puts title + live status + version string + "change token" on one non-wrapping row.
  3. Fixed minimums: `select { min-width: 220px }`, `.conn-setting { width: max-content }`, `#exit-rules .er-gname { min-width: 220px }`, `.log-filter { width: 220px }`; `.conn-primary` (profile select + big Connect) never wraps.
  4. Tables: all cells `white-space: nowrap`; client tables scroll inside `TableWrap`, so row actions sit off-screen; the server tables have no wrapper at all (`ClientsTable` has **9 columns**).
  5. `.card` (both modal hosts) has no `max-height`/`overflow` → long forms and an open keyboard cut the modal off with no way to scroll.
  6. Buttons ≈ 30 px tall, row-action icons ≈ 24 px; 49 `title=` attributes carry meaning that touch screens never show.
  7. `#log { height: calc(100vh - 210px) }` assumes the desktop header/nav heights.
- **Inventory of touched UI** (GitNexus does not index JSX usage — `impact` on `TableWrap`/`TabBar` returns "not found", on `Modal` 0 callers → treat as UNKNOWN; counts below are from text search):
  - client tables (all via `components/TableWrap.tsx`): `pages/connection/ProfilesTable.tsx`, `pages/FirewallPage.tsx` (Devices, Access rules, Port forwards), `pages/routing/CaptureTable.tsx`, `pages/routing/ExitRulesEditor.tsx`, `pages/StatisticsPage.tsx`;
  - server tables (raw `<table>`): `components/ClientsTable.tsx`, `components/BackupsPage.tsx`, `components/DownloadsPage.tsx`, `src/downloads.tsx` (the public downloads page — it has its own inline `<style>`, see Scope);
  - client `components/Modal.tsx` is used by `Confirm.tsx`, `ImportModal.tsx`, `ProfileModal.tsx`, `FirewallPage.tsx`, `LogsPage.tsx`, `AddRuleModal.tsx`, `NewGroupModal.tsx`; server modals render through `components/ModalHost.tsx` (`#modal-card.card`);
  - navigation: client `NAV` + `<nav id="navbar">` in `App.tsx`; server `TABS` in `components/TabBar.tsx` (state-only, not hash-mirrored), header in `App.tsx`.
- **Shared-code precedent.** `src/IdNet.WebShared/logconsole/LogConsole.tsx` imports its own `LogConsole.css`; both SPAs resolve `@shared` through `vite.config.ts` (`resolve.alias`) and `tsconfig.json` (`paths`, the shared folder is in `include`). No new build plumbing is needed.
- **Token drift.** The server stylesheet has no light theme and none of `--s*`, `--fs-*`, `--r-card`, `--backdrop`, `--on-accent`; shared CSS can only rely on variables both apps define, so the server is aligned first.
- **Android shell.** `src/IdNet.Client.Droid/MainActivity.cs` does `SetContentView(_web)` with no inset handling; the project targets `net10.0-android` with no explicit `targetSdk` (→ the workload default, API 36), so Android 15+ enforces edge-to-edge: the WebView draws under the status/navigation bars and `adjustResize` no longer lifts content above the IME. WebView's `TextZoom` follows the system font scale, which shrinks the effective CSS width.
- **Test coupling.** Client tests find navigation via `querySelector('[data-page="…"]')` (first match) and `#navbar button` (`hash-a11y.test.tsx:73` asserts the exact button list); server tests via `.tab-bar .tab` (`fakeServer.ts:184`, `logs-modal.test.tsx:71`, `proxy-page.test.tsx:37`). The new menu must not add duplicate matches for those selectors.
- **Open bug in the same area.** `plans/bugs/android-webview-interceptor-jni-sigabrt.md` (shipping blocker): native SIGABRT in the WebView request interceptor, reproduced during idle UI churn. On-device verification here may hit it; it is not caused or fixed by this task.
- **Build.** Single-file builds (`vite-plugin-singlefile`) emit the committed `Web/static/*.html`; regenerate with `scripts/ui-build.sh`; `EmbeddedUi` serving stays as is.
- **KB.** `knowledge-base/clients/desktop-client.md` (web UI sections), `knowledge-base/clients/android-client.md`, `knowledge-base/server/server.md`, `knowledge-base/guides/android-test-device.md` (adb recipes used for verification).

## Scope

Included:
- Client SPA: all seven pages + shell, every modal, toasts, reconnect banner, restart overlay, token gate.
- Server admin SPA (`index.html` entry): shell, five tabs, modals (`ModalHost`), add-device/QR flow, toasts, token gate.
- New shared layer `src/IdNet.WebShared/responsive/` (`responsive.css`, `PageMenu.tsx`, tests).
- Server token alignment + light theme (`prefers-color-scheme: light`), mirroring the client palette.
- Android shell inset handling (system bars, display cutout, IME) and verified robustness at enlarged system font scale.
- Dev-only demo mode (`npm run dev:demo`) in both `ui/` packages for deterministic visual verification.

Excluded:
- Any change to `/api/*`, SSE frames, store semantics, C# server/client code (except `MainActivity.cs` insets) or `EmbeddedUi`.
- `join.html` and the public `downloads.html` — already phone-friendly self-contained pages with their own inline styles.
- The ≥ 1200 px layout (must stay pixel-equivalent to today apart from the server's new token values, which keep the same colours in the dark theme).
- Native-feel redesign (bottom tab bar, per-entity mobile components, separate JS render paths) — Option C, rejected.
- New runtime dependencies; Playwright/screenshot-regression tooling.
- Fixing the JNI SIGABRT bug.

## Acceptance Criteria

- [x] At 400 px, 768 px and 1280 px, in dark and light, no page or tab of either SPA has page-level horizontal scroll (`document.documentElement.scrollWidth <= innerWidth`) and no element's right edge exceeds the viewport except inside intentional inner scrollers (log views).
- [x] At ≥ 1200 px both SPAs look and behave as before (client two-column grid + sticky top Connect unchanged; server dark palette unchanged).
- [x] Compact (< 600 px): every `table.rt` renders as a card list — each cell labelled by its column name, row actions visible as icon + text label inside the card; group/family header rows of Exit rules and Capture render as section headers.
- [x] Medium (600–1199 px): tables stay tables with compact padding; short cards (Statistics tiles, DNS/Updates cards) flow two per row where they fit; top tabs remain.
- [x] Compact navigation: a sticky header shows ☰ + current page name + live state; ☰ opens the page list (current page marked), closes on item tap / outside tap / Escape / page change; `UnsavedDot` is shown on the Routing item and on ☰ while another page is open; the version string and "change token" live in the menu footer; the medium/wide `#navbar` / `.tab-bar` are hidden only by CSS.
- [x] Modals: never taller than the viewport (own scroll) at any width; full-screen sheet with the button row pinned to the bottom in compact.
- [x] Client Connection page in compact: profile select + Connect are a bar pinned to the bottom of the viewport; toasts stack above it, full width.
- [ ] On `pointer: coarse`, buttons, inputs, selects, chips and menu items are ≥ 40 px tall (primary actions 44 px) and form controls use 16 px text.
- [x] Server SPA follows the OS light/dark preference with the same tokens as the client.
- [ ] Android (API 35+ emulator or phone): no content under the status/navigation bars or display cutout in portrait and landscape; a focused input in a modal stays visible above the keyboard; at `font_scale 1.3` no page has horizontal scroll at the device's default density.
- [x] Unit tests (vitest) cover: `PageMenu` behaviour + a11y; every `td` in every `table.rt` of both SPAs has a non-empty `data-label` equal to its column header; every icon-only button has a `.btn-label` or `aria-label`. `npm test`, `npm run lint` and `npm run build` pass in both `ui/` packages; existing tests pass unmodified except where markup intentionally changed.
- [x] `scripts/ui-build.sh` regenerated and committed `Web/static/*.html` for both SPAs; knowledge-base pages updated.

## Approach

Breakpoint model (one definition, in `responsive.css`): **compact** `max-width: 599.98px` (target ≥ 400 px), **medium** `600px–1199.98px`, **wide** `≥ 1200px` (existing rules, untouched). Touch sizing keys off `@media (pointer: coarse)` independently of width. TDD per repo rules: each step lands its failing test first where the behaviour is testable in jsdom; pure-layout CSS is verified by phase 5.

```mermaid
flowchart LR
  subgraph Before
    C1[client style.css<br/>wide ≥1200 only] --> CA[client SPA]
    S1[server style.css<br/>own tokens, dark only, no breakpoints] --> SA[server SPA]
    LC[WebShared logconsole] --> CA & SA
    N0[#navbar / .tab-bar — all widths] --> CA & SA
  end
```

```mermaid
flowchart LR
  subgraph After
    C1[client style.css<br/>page-specific rules only] --> CA[client SPA]
    S1[server style.css<br/>NEW: aligned tokens + light]:::changed --> SA[server SPA]
    LC[WebShared logconsole] --> CA & SA
    R[NEW: WebShared responsive.css<br/>breakpoints · table.rt · sheet modals · coarse]:::changed --> CA & SA
    PM[NEW: WebShared PageMenu<br/>compact ☰ navigation]:::changed --> CA & SA
    N0[#navbar / .tab-bar<br/>medium + wide only]:::changed --> CA & SA
  end
  classDef changed stroke-width:3px
```

### Phase 0 — Foundations

1. **Demo mode (dev-only).** In each `ui/` add `npm run dev:demo`: `vite --mode demo` with a small Vite plugin (in `vite.config.ts`, active only when `mode === "demo"`) that answers `/api/*` and the event stream from fixtures. Client fixtures reuse/extend `src/__tests__/fakeServer.ts` data; server fixtures extend `src/__tests__/fakeServer.ts` of the server UI. Fixtures are deliberately awkward: long profile/peer/domain names, 25+ peers, 3 exit-rule groups with 10+ rules, captured-domain families, 30 server clients across all 9 columns, revoked rows, long log. The demo plugin and fixtures must not enter the production bundle (verify `static/*.html` size/contents unchanged by phase 0 alone). Native-mode bridge is not emulated — demo runs the desktop transport with a fixed token.
2. **Server token alignment.** In `src/IdNet.Server/Web/ui/src/style.css` add the client's scheme-independent tokens (`--s1…--s6`, `--fs-sm/md/lg/xl`, `--r-card`) and colour tokens it lacks (`--backdrop`, `--shadow`, `--on-accent`, `--on-err`, `--err-dim`, `--warn-dim`), plus a `@media (prefers-color-scheme: light)` block with the client's light values and `color-scheme`. Replace the server's literal colours (`#08130d`, `rgba(5, 8, 11, .7)`, `#fff` QR background stays white on purpose) with tokens. Dark values stay identical → no visual change in dark.
3. **Shared layer skeleton.** Create `src/IdNet.WebShared/responsive/responsive.css` (empty sections with the breakpoint comment contract) and import it once from each SPA entry (`src/IdNet.Client.Core/Web/ui/src/main.tsx`, `src/IdNet.Server/Web/ui/src/index.tsx`) **before** the app's own `style.css`, so page-specific rules still win on equal specificity. Contract comment: the shared file only targets convention classes (`.rt`, `.btn-label`, `.page-menu*`, `.card`, `.modal-backdrop`, `.btns`, `#toasts`, `header`, `.single`/`main`) and only CSS variables both apps define.

### Phase 1 — Shared responsive rules (`responsive.css`)

4. **Global compact fixes:** `select`/`input` lose fixed minimums in compact (`min-width: 0; max-width: 100%`); `.conn-setting`, `.er-gname`, `.log-filter`, `#exit-test-domain` get compact overrides in the client `style.css` (page-specific, not shared); flex rows that hold controls (`.conn-primary`, `.peer-bar`, `.capture-bar`, `.btns`, `.mesh-url-row`, `.update-row`) wrap; page padding `var(--s3)`; `.single`/`main` gap tightened.
5. **Card tables (`table.rt`):** in compact — `thead` visually hidden (kept for a11y), `table/tbody/tr/td` → block, each `tr` a bordered card (`--panel`, `--r-card`, `--s3` padding), each `td` a label/value row with `td::before { content: attr(data-label) }` (dim, `--fs-sm`), cells allowed to wrap (`white-space: normal; overflow-wrap: anywhere` for mono values), `td.row-actions` becomes a right-aligned action row at the card bottom where `.btn-label` text is shown. Empty `data-label` cells (pure action/checkbox cells) render without the label. Rows marked `.rt-section` (exit-rule group headers, capture families) render as section headers, not cards. Explicit ARIA (`role="table|rowgroup|row|columnheader|cell"`) is added in markup (step 9) because `display:block` drops table semantics in Chromium/WebKit. Medium: tables stay tables, cell padding `var(--s1) var(--s2)`.
6. **Modals:** at all widths `.card` inside `.modal-backdrop` gets `max-height: calc(100dvh - 2*var(--s4))` (`100vh` fallback) + `overflow-y: auto`; the client incident modal keeps its own width rule. Compact: backdrop aligns to the top, `.card` becomes a full-screen sheet (`width: 100vw; max-width: none; height: 100dvh; border-radius: 0`) and its `.btns` row is `position: sticky; bottom: 0` on `--panel` with a top hairline.
7. **Touch sizing (`pointer: coarse`):** `button`, `input`, `select`, `button.chip`, `.subtabs button`, menu items → `min-height: 40px`; `button.primary`, `button.big`, `#toggle` → 44 px; row-action buttons min 40×40; `input, select, textarea { font-size: 16px }`; `details.hint summary` gets padding to a 40 px row.
8. **Medium layout:** `.stats-grid` stays auto-fit; client DNS/Updates/Statistics `.single` pages may flow short cards two per row (`grid-template-columns: repeat(auto-fit, minmax(280px, 1fr))` on the pages that hold only short cards — decided per page during implementation, Connection/Firewall keep one column below 1200 px); server `main` padding `var(--s4)`.

### Phase 2 — Markup convention in both SPAs

9. **Tables:** add `className="rt"` + ARIA roles, `data-label="<column header text>"` on every `<td>` (empty string for unlabeled action/checkbox columns), `.rt-section` on group/family header rows, in: client `ProfilesTable.tsx`, `FirewallPage.tsx` (3 tables), `CaptureTable.tsx`, `ExitRulesEditor.tsx` + `GroupHeaderRow.tsx`, `StatisticsPage.tsx`; server `ClientsTable.tsx`, `BackupsPage.tsx`, `DownloadsPage.tsx`. Server tables get the same `TableWrap`-style `.table-wrap` overflow box for medium widths (a local wrapper div; the client `TableWrap` component stays client-side). Keep every existing id/class so current tests keep matching.
10. **Icon buttons:** every icon-only button (row actions, copy buttons, chips with icons) gets `<span className="btn-label">text</span>` next to the SVG; `.btn-label` is visually hidden (sr-only) by default and shown in compact card action rows. Where a button already has an `aria-label`, the label text equals it.
11. **Convention test (RED first):** `src/IdNet.WebShared/responsive/__tests__/` cannot render app pages, so each SPA gets `src/__tests__/responsive-conventions.test.tsx`: render the app with `fakeServer` data, open each page/tab, assert (a) every `table.rt td` has a `data-label` attribute equal to the header text of its column (or empty for action columns), (b) every `button` whose text content is empty has a non-empty `.btn-label` or `aria-label`. This is the guard that keeps future columns/buttons mobile-ready.

### Phase 3 — Compact navigation (`PageMenu`)

12. **`src/IdNet.WebShared/responsive/PageMenu.tsx`** (+ its CSS section in `responsive.css`). Props: `items: { id: string; label: string; badge?: ReactNode }[]`, `current: string`, `onSelect(id)`, `footer?: ReactNode`, `dirty?: boolean` (shows the dot on ☰). Renders `<button class="page-menu-toggle" aria-expanded aria-controls="page-menu">☰ <span>{current label}</span>{dirty dot}</button>`; when open, a full-width panel under the header (`role` none — a `<nav aria-label="pages">` with `<ul>` of `<button data-menu-page={id} aria-current={id===current?"page":undefined}>`), a backdrop, and the footer block. Items are rendered **only while open**. Closes on item select, backdrop tap, Escape, and whenever `current` changes (covers hashchange/Back in the client). Focus: on open → the current item; on close → the toggle. No history entry is pushed. Unit tests first (`src/IdNet.WebShared/responsive/__tests__/PageMenu.test.tsx`, run from either SPA's vitest — add the shared test glob to one package's `test.include`, mirroring how `logconsole` tests run): open/close paths, `onSelect` call, `aria-expanded`/`aria-current`, focus return, dirty dot on toggle and item badge, no `[data-page]` / `.tab` elements produced.
13. **Client wiring (`App.tsx`):** render `<PageMenu>` inside `header` (left), fed from `NAV`, `current = s.page`, `onSelect = page => d({type:"page", page})`, Routing item `badge = <UnsavedDot/>`, `dirty` from the same store slice `UnsavedDot` reads, `footer` = the version string (`#ver` moves here in compact; the header copy stays for medium/wide) + "change token" (browser mode only). CSS: compact hides `#navbar`, `#ver`, `#logout` in the header and shows `.page-menu-toggle`; `header` becomes `position: sticky; top: 0; z-index` below modals (40). Existing `[data-page]` and `#navbar button` selectors keep matching only the real navbar.
14. **Server wiring:** `TabBar.tsx` keeps rendering `.tab-bar .tab`; `App.tsx` renders `<PageMenu>` in `header` fed from an exported `TABS`, `current = store.activeTab`, `onSelect = setTab`, footer = "change token". Compact hides `.tab-bar` and `#logout` in the header.
15. **Client Connect bar in compact:** `#connect-bar` → `position: sticky; bottom: 0` (with `env(safe-area-inset-bottom)` padding), full width, panel background + top hairline; `#profile-select` flexes, `#toggle` keeps its width. Wide keeps today's sticky top. `#toasts` in compact: `left/right: var(--s3)`, `bottom` above the connect bar height on the Connection page (`body:has(#page-connection:not(.hidden)) #toasts`), `max-width: none`.
16. **Logs height:** client `#log` and the shared log console list use `100dvh` with a compact header/nav offset (header only, nav is in the menu) instead of the desktop 210 px constant.

### Phase 4 — Android shell insets

17. **`MainActivity.cs`:** wrap or keep the WebView as content view and apply `WindowInsetsCompat` (`systemBars | displayCutout | ime`) as **padding on the WebView's parent** via `ViewCompat.SetOnApplyWindowInsetsListener`, so the page lays out inside the safe area and shrinks above the keyboard (Android 15+ ignores `adjustResize` under edge-to-edge). Status/navigation bar icon contrast follows the UI theme (`WindowInsetsControllerCompat.AppearanceLightStatusBars/NavigationBars` from the current night mode); bar background = the window background matching `--bg`/`--panel` of the active scheme. Check whether `AndroidX.Core` is already referenced (it is required by `ViewCompat`); if not, use the framework `View.SetOnApplyWindowInsetsListener` + `WindowInsets.Type` APIs (API 30+) with a pre-30 fallback (`SystemWindowInset*`) — no new package for this alone.
18. **TextZoom:** keep honouring the system font scale (accessibility); no `TextZoom` override. Robustness comes from phases 1–3; verify at `font_scale 1.3` (phase 5).
19. **CSS side:** `responsive.css` uses `env(safe-area-inset-*)` only as additive padding on the sticky header/connect bar (it evaluates to 0 where not provided); no `viewport-fit=cover` change in `index.html`.

### Phase 5 — Verification & docs

20. **Automated (a):** `npm test && npm run lint && npm run build` in both `ui/` packages (includes steps 11–12 tests).
21. **Overflow scan in a real browser (b):** run each `npm run dev:demo`, open it in the T3 browser preview, for widths 400 / 768 / 1280 (`preview_resize`) × dark / light (`preview_set_appearance`) visit every page/tab (client via `#/…` hashes incl. Routing and Logs sub-tabs; server by clicking tabs/menu) and run one `preview_evaluate` script that reports `scrollWidth > innerWidth` and the list of elements whose `getBoundingClientRect().right > innerWidth + 1` outside elements with `overflow-x: auto|scroll`. Also open each main modal (profile, import, add rule, new group, access rule, port forward, confirm, incident window; server add-device/QR, backups/download dialogs) at 400 px. Result recorded in the plan's Implementation Result as a page × width × theme table.
22. **Screenshots (c):** same pass captures screenshots (all pages + main modals, 3 widths × 2 themes) for the user's visual sign-off.
23. **Android (d):** per `knowledge-base/guides/android-test-device.md` on an API 35+ emulator (and the physical phone when available): build/install the APK, walk all seven pages + main modals in portrait and landscape; `adb shell cmd uimode night yes|no`; `adb shell settings put system font_scale 1.3` (restore to 1.0 after); vary CSS width with `adb shell wm density <dpi>` to hit ~400 px and `wm density reset`; focus an input in a modal to check the IME inset; screenshots via `adb exec-out screencap -p`. Note any interceptor SIGABRT occurrences against the open bug instead of treating them as regressions of this task.
24. **Ship:** `scripts/ui-build.sh`, commit regenerated `src/IdNet.Client.Core/Web/static/index.html` and `src/IdNet.Server/Web/static/index.html` (other static pages must be byte-identical); update `knowledge-base/clients/desktop-client.md` (web UI layout zones, ☰ menu, card tables, demo mode), `knowledge-base/clients/android-client.md` (insets/edge-to-edge, font scale), `knowledge-base/server/server.md` (light theme, compact layout) via the knowledge-base skill at commit time.

## Alternatives Considered

- **Option A — per-app media queries (CSS only, duplicated in both `style.css`):** same UX for less upfront work, but ~100–150 lines duplicated across two stylesheets that have already drifted (server lacks light theme and tokens); every future mobile fix would need doing twice. Lost on maintenance.
- **Option C — JS-driven compact views (`useBreakpoint`, `<CardList>` per entity, bottom tab bar + "More" sheet):** best native feel and true list semantics, but two render paths for 9 tables (every column change done twice), a larger test surface and more risk around always-mounted pages holding drafts; deeper than the chosen "comfortable on a phone" level. Can still be applied locally on top of B if a specific card table reads badly.
- **Navigation N1 — horizontally scrollable tab strip (sticky, scroll-snap, active tab scrolled into view):** cheapest and keeps all pages one tap away; rejected by the user in favour of the ☰ menu.
- **Navigation N2 — bottom bar with 4 tabs + "More":** thumb-friendly, but hides 3 of 7 client pages, occupies the bottom where the sticky Connect bar goes, needs a sheet component and diverges between 5-tab server and 7-tab client.
- **Version string moved to Updates/Downloads pages in compact:** superseded by the menu footer, which keeps it one tap away without touching page content.
- **Playwright screenshot regression:** automates (b)/(c) but adds browser downloads and baseline upkeep in a repo with no CI; not worth it now.
- **Real client/server on the test mesh as the visual-check data source:** realistic but non-deterministic and costly to set up; the dev-only demo mode is used for the layout loop, the real device pass covers realism.

## Risks & Open Questions

- **Exact medium-zone page layouts** (which pages get two short-card columns) are decided during step 8 against the demo data; constraint: Connection/Firewall stay one column below 1200 px.
- **CSS card tables lose native table semantics** in Chromium/WebKit; mitigated by explicit ARIA roles (step 9) — verify with the accessibility tree in the preview pass.
- **Shared CSS ordering/specificity:** `responsive.css` is imported before each app's `style.css`; app rules with higher specificity (ids like `#exit-rules .er-gname`) need their own compact overrides in the app stylesheet — the convention is "shared = generic, app = id-specific".
- **`AndroidX.Core` availability** for `ViewCompat` in the Droid project is unverified; the framework-API fallback in step 17 avoids adding a dependency.
- **Android interceptor SIGABRT** (`plans/bugs/android-webview-interceptor-jni-sigabrt.md`) may interrupt the on-device pass; record occurrences there.
- **Demo-mode leakage:** the mock plugin must be gated on `mode === "demo"`; phase-0 check that production `static/*.html` is unchanged guards it.
- **Accepted defaults (confirmed implicitly at find-a-way hand-off):** the ☰ menu pushes no history entry (Back navigates pages and closes the menu as a side effect); version + "change token" live in the menu footer in compact.

## Implementation Result

**Status:** completed · **Date:** 2026-10-26 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Dev-only demo mode for both SPAs | done | `npm run dev:demo` in both `ui/` packages: `demo/dev.mjs` sets `IDNET_UI_DEMO=1` and runs Vite; `demo/plugin.ts` + `demo/fixtures.ts` serve `/api/*` + SSE from awkward fixtures (28 peers, 30 server clients…), token `demo`; `vite.config.ts` imports the plugin only when gated, production bundles unchanged, no new deps. |
| 2 | Server SPA: align tokens + light theme | done | Server `style.css` gained the client's `--s*`/`--fs-*`/`--r-card` and colour tokens plus a `prefers-color-scheme: light` block; the two literal colours became tokens (QR stays `#fff`); dark values identical. |
| 3 | Shared responsive.css | done | `src/IdNet.WebShared/responsive/responsive.css` (header contract: zones, `:root`-lift cascade rule, shared vars only), imported first by both entries; compact control/row fixes, modal max-height + compact full-screen sheet with sticky `.btns`, `pointer: coarse` sizing (40/44 px, 16 px inputs), medium table padding; client id-specific compact block; `dvh` log heights. No medium page qualified for two card columns (each is a single card). |
| 4 | Card tables, icon-button labels, convention tests | done | 9 tables carry `rt` + ARIA roles + `td[data-label]` (+ `tr.rt-section` for exit-rule groups / capture families); icon buttons got sr-only `.btn-label` shown in compact card action rows; server tables wrapped in `.table-wrap`; `responsive-conventions.test.tsx` in both packages (RED 4/4 client, 2/4 server → GREEN). Profile rows keep `role="button"` (clickable row). |
| 5 | Shared PageMenu (☰) + compact header | done | `src/IdNet.WebShared/responsive/PageMenu.tsx` (items only while open, `data-menu-page`, closes on select/backdrop/Escape/page change, focus management, dirty dot) wired into both headers; compact header sticky, navbar/tab-bar/version/logout hidden there; footer = version + change token (client) / change token (server). Panel is `position: absolute` under the sticky header. Tests: client 12, server 1 (wiring). |
| 6 | Client compact: Connect bar bottom, toasts above | done | `#connect-bar` `position: fixed` at the bottom in compact (sticky-bottom cannot pin an element that sits near the page top), `--connect-bar-h: 60px`, `#page-connection` bottom padding; toasts full-width, lifted above the bar while Connection is visible; wide/medium rules untouched. |
| 7 | Android shell: edge-to-edge insets | done (not compiled) | `MainActivity.cs`: WebView inside a `FrameLayout` padded by systemBars \| displayCutout \| ime insets (API 30+ `GetInsets`, pre-30 `SystemWindowInset*`), consumed; scheme-matched background (`#101418`/`#f4f6f8`), bar icon appearance (+ pre-35 bar colours), re-applied in `OnConfigurationChanged` (uiMode is handled). No packages added. Escape clause: no android workload on this host (NETSDK1147) — API members listed for review; `dotnet format whitespace` clean. |
| 8 | Browser verification pass + fixes | done | Overflow scan at 400/768/1280 × dark/light over 10 client routes + 5 server tabs, 9 client + 3 server modals at 400 px, ☰ menu, 1280 computed-style regression — all clean after 3 fixes: `:where(button):has(> .btn-label) { position: relative }` (sr-only labels escaped their scrollers — a wide-layout regression from task 4), server `main` track `minmax(0, 1fr)` (pre-existing Logs/Downloads stretch), server compact modal inner `.card` flattened. No screenshots (preview capture timed out on background tabs); viewport sized via same-origin iframes because `preview_resize` had no effect. |
| 9 | Regenerate bundles + knowledge-base | done | `scripts/ui-build.sh` regenerated both `index.html` bundles (client stray `\r` artifact normalised; `join.html`/`downloads.html` identical to HEAD; no demo code inside); KB updated: `clients/desktop-client.md` (Responsive layout section, dev:demo), `clients/android-client.md` (insets/bars/font scale), `server/server.md` (theme, compact layout), `README.md`, `index.md`, `log.md`. |

**Changed areas:**
- `src/IdNet.WebShared/responsive/` — new shared layer (`responsive.css`, `PageMenu.tsx`).
- `src/IdNet.Client.Core/Web/ui` — `App.tsx` (☰ wiring), `main.tsx`, `style.css` (compact block, Connect bar), 6 table components, `vite.config.ts` + `package.json` + `demo/`, 2 new test files; regenerated `Web/static/index.html`.
- `src/IdNet.Server/Web/ui` — `style.css` (tokens, light theme, compact/coarse blocks, `main` track), `App.tsx`, `TabBar.tsx` (exported `TABS`), 3 table components, `index.tsx`, `vite.config.ts` + `package.json` + `demo/`, 2 new test files; regenerated `Web/static/index.html`.
- `src/IdNet.Client.Droid/MainActivity.cs` — inset/bar handling.
- `knowledge-base/` — 6 pages.

**Verification:** client UI `npm test` 235/235 (was 219), `npm run lint` clean, `npm run build` ok; server UI `npm test` 44/44 (was 39), `npm run build` ok (no lint script). Browser overflow matrix clean (task 8). Droid project not compiled on this host.

**Manual checks remaining:**
- Build `src/IdNet.Client.Droid` with the android workload — must be zero warnings; the least certain binding is `IWindowInsetsController.SetSystemBarsAppearance` (called with `(int)`-cast `WindowInsetsControllerAppearance` values).
- Android on-device pass (API 35+ emulator or phone): seven pages + main modals portrait/landscape, dark/light (`adb shell cmd uimode night yes|no`), `font_scale 1.3`, `wm density` ≈ 400 px CSS width, IME over a modal input, no content under system bars/cutout, bar icon contrast in both schemes.
- Touch sizing (`pointer: coarse`) — not emulable in the desktop preview; check on the device pass (and the server admin UI in a phone browser, incl. iOS Safari no-zoom on input focus).
- Visual sign-off of the layouts by the user (no screenshots were captured): `npm run dev:demo` in either `ui/`, open at 400/768/1280 px in both themes.
