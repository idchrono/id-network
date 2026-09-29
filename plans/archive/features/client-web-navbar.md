---
type: feature
status: completed
created: 2026-09-26
completed: 2026-09-26 (d8cce2a)
---

# Client Web UI: NavBar + Page Split (Connection / Routing / Firewall / Logs)

## Status: Completed (2026-09-26 — d8cce2a; full suite 424/424 green, code review clean on both axes)

**Done**: nav bar with the four pages exactly as scoped (default Connection on load and after token entry); App Rules removed from the web surface incl. `/api/processes`, SSE frame and `DesktopApp` CRUD/event; domain/access rule paths byte-for-byte untouched; extended-mode runtime + on-disk store kept (`Engine.cs:372` loads rules straight from disk). One deliberate deviation from Approach step 4: `ProcessWatcher.ListRunningProcesses()` (and its test) was kept as a tested helper even though the `/api/processes` route that consumed it is gone.

## Summary

Restructure the IdNet.Client embedded web UI from a single long scroll into four pages behind a new navigation bar, and remove "App Rules" ("Route specific applications through the mesh") from the UI together with all code that exists solely to serve it. The current `main.single` column (`src/IdNet.Client/Web/static/index.html`) stacks six card blocks — Connection, Exit Node, Extended Mode (App Rules + Domain Rules + DNS Cache), Statistics, Devices (peers + Access rules), Log — and everything renders on one page with no navigation. After this change: **Connection** = Connection card + Exit Node panel + Statistics; **Routing** = what remains of the old "Extended Mode" section after App Rules removal (Domain Rules + DNS Cache); **Firewall** = current Devices card unchanged; **Logs** = Log section. Domain rules and access rules stay untouched, as required.

## Context

- Current UI: `src/IdNet.Client/Web/static/index.html` (single scroll), `app.js` (~820 lines of vanilla JS, no build step — same conventions as the server admin UI), `style.css`.
  - `#extended-panel` is shown only while `state.mode === "extended"` (`renderExtendedPanel()`, app.js:137); `#gateway-panel` shows when connected and gateways exist (app.js:283).
- App Rules dependency chain (all of it exists solely for the web surface):
  - UI block in index.html:74–84; JS: `state.appRules`, `renderAppRules()`/`refreshAppRules()`, SSE `"app-rules"` listener, "select application" modal + table click handlers (app.js:508–514, 648, 724–766).
  - REST: GET/POST `/api/app-rules`, PUT/DELETE `/api/app-rules/{id}` and the `AppRuleBody` record (`ClientWebServer.cs`:255–278); SSE frame emission via `o.App.AppRulesChanged` (369–370, unsub 393).
  - Helper endpoint GET `/api/processes` — consumed only by the app-rule modal (app.js:728; `ClientWebServer.cs`:251–253).
  - `DesktopApp`: `_appRules`, ctor param `appRulesPath`, `GetAppRules/AddAppRule/ToggleAppRule/DeleteAppRule`, event `AppRulesChanged` (`DesktopApp.cs`:12, 17, 30, 63, 309–352).
- **Kept (runtime)**: `AppRules.cs` (model + JSON store), and the extended-mode runtime in `Engine.cs` — it loads enabled rules straight from disk at connect (`Engine.cs`:372) and drives `ProcessWatcher`/cgroup marking, independent of `DesktopApp._appRules`. Per-app routing keeps working for on-disk rules; only its web management goes away.
- Tests: `tests/IdNet.Tests/ExtendedModeTests.cs` — AppRuleStore round-trip tests (349–375) stay with the store; the whole "DesktopApp.AppRulesChanged event" section (~408–511) is removed with the CRUD/event.
- Related history: archived plans `extended-mode.md`, `client-exit-node-selection.md` built the current sections.

## Scope

**In scope:**
- New NavBar (Connection / Routing / Firewall / Logs) + four-page layout in index.html/app.js/style.css; default page = Connection.
- Removal of App Rules from the web surface: UI block, all supporting JS, `/api/app-rules` endpoints, `/api/processes`, SSE `app-rules` frame, and the now-dead `DesktopApp` CRUD + `AppRulesChanged` event (incl. ctor param `appRulesPath`).
- Test updates in `ExtendedModeTests.cs`.

**Out of scope:**
- Domain rules and access rules — code paths unchanged per requirement.
- Extended-mode runtime (`Engine`, `ProcessWatcher`, `AppRouting`) and the on-disk app-rules store — kept so existing `~/.config/idnet/app-rules.json` keeps applying in extended mode.
- CLI (no app-rules subcommand exists today; none added), IdNet.Droid UI, server web UI, protocol/routing changes.

## Acceptance Criteria

- [ ] NavBar with four items — Connection, Routing, Firewall, Logs — under the existing header; active item highlighted; switching is instant (show/hide, no reload, SSE stays connected); default page on load and after token entry is Connection.
- [ ] **Connection** page contains the current "Connection" card, the Exit Node panel (visibility logic unchanged: shown when connected with gateways), and the Statistics card — behavior identical to today.
- [ ] **Routing** page shows Domain Rules + DNS Cache exactly as they work now (CRUD modals, 5 s cache polling guarded by extended+connected); no "Extended Mode" section heading remains; the `extended` radio in the Connection card stays as-is.
- [ ] **Firewall** page contains the current Devices card unchanged: peers table with per-peer actions and Access rules CRUD + 10 s polling.
- [ ] **Logs** page shows the live log; SSE log lines keep appending while other pages are active.
- [ ] App Rules fully gone from the web surface: no UI block, no `/api/app-rules` or `/api/processes` routes, no `app-rules` SSE frame, no `DesktopApp` CRUD/`AppRulesChanged`; build and full test suite green after updating `ExtendedModeTests.cs`.
- [ ] Domain rules and access rules behave exactly as before (no code changes to their paths).

## Approach

1. **index.html** — replace the single `main.single` column with a nav bar + four `<section class="page">` containers; move existing card blocks into pages verbatim, keeping every element id stable (`#profiles`, `#toggle`, `#gateway-select`, `#domain-rules`, `#dns-cache`, `#peers`, `#access-rules`, `#log`, …). Delete the App Rules block (h3 + net-head with "select app" button + table + empty hint) from what becomes Routing.
2. **app.js** — add a small page switcher (nav items toggle `.hidden` on pages, default `connection`). Replace `renderExtendedPanel()`'s display gating: the Routing page is always visible; domain-rule editing works at any time and DNS-cache polling already self-guards (`state.mode === "extended" && state.st.state !== "idle"`). Delete all App Rules JS listed in Context.
3. **style.css** — nav bar styling consistent with the existing header/card look (horizontal tabs, fits the 900 px `main.single` width); each page reuses the current card-block stacking.
4. **ClientWebServer.cs** — remove `/api/app-rules` routes + `AppRuleBody`, the SSE `app-rules` wiring (`onAppRules` subscribe/unsubscribe), and `/api/processes`.
5. **DesktopApp.cs** — remove `_appRules`, ctor param `appRulesPath`, the four CRUD methods, and event `AppRulesChanged`; update call sites/tests accordingly (Engine reads rules from disk directly, so runtime is unaffected).
6. **Tests** — drop the AppRulesChanged section of `ExtendedModeTests.cs`; keep store round-trip tests; run full suite + manual pass over all four pages in a browser against a running client.

## Risks & Open Questions

- Ordering with open task [rename-client-projects](../tasks/rename-client-projects.md) (`IdNet.Client` → `IdNet.LinuxClient`, extraction of `IdNet.Client.Core`): if it lands first, the file paths above shift — no functional conflict; implement against whichever layout exists at execution time.
- After this change app rules are manageable only by hand-editing `~/.config/idnet/app-rules.json` (no CLI subcommand). Accepted per decision; re-exposing management later is cheap since store + runtime stay.
- Routing page shows empty/inactive states when not connected in extended mode — consistent with today's hidden-panel behavior, acceptable.
