---
type: Feature
title: Server web UI Control Center
description: 'The server admin SPA and its public join page after #155 (the public downloads page left with #461): every surface composed from @idnet/ui primitives, no page stylesheet, and a demo mode that reproduces the approved mock state by state.'
tags: [server, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-26T17:05:00Z }
sources:
  - id: spec-602
    resource: https://github.com/idchrono/id-network/issues/602
    title: 'ui-visual-check-server --compare always reports a visible change on the join captures — the join page renders location.href, port included, and the two demo instances bind different ephemeral ports'
  - id: spec-567
    resource: https://github.com/idchrono/id-network/issues/567
    title: 'Client UI: demo captures have no baseline — make the "no visible change" criterion mechanically checkable across runs'
  - id: spec-412
    resource: https://github.com/idchrono/id-network/issues/412
    title: 'Server: a corrupt backups.json stops startup; an unmounted backup dir loses its index — quarantine, re-index, report the dir unavailable (the Backups card shows the "backup directory unavailable" warn notice above its form when GET /api/backups carries directoryProblem; demo switch IDNET_UI_DEMO_BACKUPS=unavailable and the MaintenanceBackupsUnavailable composite)'
  - id: spec-409
    resource: https://github.com/idchrono/id-network/issues/409
    title: 'A saved bind address the host cannot bind crash-looped the whole server — the server access card''s bind section shows a `bind failed` notice (`#bind-failed`) in place of the restart notice when GET /api/settings/bind carries `bindError`; demo switch IDNET_UI_DEMO_BIND=failed and the OverviewBindFailed story'
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'GitHub Releases as the only update source — the Maintenance tab trades the downloads panel for the Server updates card (strip: server build · archives), the public /downloads/ page and its demo routes/switches go, IDNET_UI_DEMO_SERVERUPDATE added, Server/Composites renders six surfaces'
  - id: server-update-panel
    resource: src/IdNet.Server/Web/ui/src/components/ServerUpdatePanel.tsx
    title: The Server updates card (spec #461) — state line, last check, check now, Update with a restart confirm, the install-unavailable reason + copyable install command
  - id: spec-386
    resource: https://github.com/idchrono/id-network/issues/386
    title: 'Install by scripts from GitHub Releases: INSTALL.md and static bootstrap scripts, retire the /downloads page install block'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node — the Mesh access card gains one exit line (on / awaiting gateway approval / NAT degraded) and the demo gains IDNET_UI_DEMO_EXIT'
  - id: spec-321
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — item 15: the kept-mounted TokenGate drops the typed token and code once hidden, so logout reveals an empty gate'
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — the overview gains the `server access` card (bind / trusted proxies / public address over /api/settings/*) and the Downloads card leads with the live enable switch + dir and the undeleted warn line"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: plan-155
    resource: https://github.com/idchrono/id-network/issues/155
    title: 'Server web UI: Control Center visual rebuild of the admin SPA and public pages'
  - id: shell
    resource: src/IdNet.Server/Web/ui/src/App.tsx
    title: App shell — kit AppHeader/NavBar/gate, the four tabs inside PageShell
  - id: overview
    resource: src/IdNet.Server/Web/ui/src/components/OverviewPage.tsx
    title: Overview — page head, four-fact summary strip, host/mesh/devices/traffic panels
  - id: access
    resource: src/IdNet.Server/Web/ui/src/components/AccessPage.tsx
    title: Access — live state strip, 2FA panel (QR primitive), proxies panel
  - id: maintenance
    resource: src/IdNet.Server/Web/ui/src/components/MaintenancePage.tsx
    title: Maintenance — server build/archives strip, the Server updates card (#461), backups and temporary-files panels
  - id: demo
    resource: src/IdNet.Server/Web/ui/demo/plugin.ts
    title: dev-only fixture backend — /api/* + the public /join routes, IDNET_UI_DEMO_* state switches
  - id: kit
    resource: packages/ui/src/index.ts
    title: '@idnet/ui — PageShell, PageHeader, Panel, SummaryStrip/SummaryTile, QrCode, LinkButton, CheckList, Table'
  - id: guard
    resource: src/IdNet.Server/Web/ui/src/__tests__/page-style-guard.test.ts
    title: the guard that keeps page stylesheets out
---

# Purpose

[#155](https://github.com/idchrono/id-network/issues/155) applied the client SPA's #146 methodology to the server: the
approved Control Center mockup first, then every surface rebuilt from `@idnet/ui` primitives. The rules are the
project's: interfaces consist of primitives (each with a Storybook story), a primitive that does not match is
rewritten rather than wrapped, and styles come from primitives and nowhere else — the server's page stylesheet
(`src/IdNet.Server/Web/ui/src/style.css`) is **deleted**, and the two public entries carry no `<style>`.

Behavior, API, wire shapes, routes and the four-tab IA are unchanged: this was a composition change.

# Interface

## Shell and page rhythm

`App.tsx` keeps the shared kit shell — `AppHeader` (product, live indicator, version, logout), `NavBar` (Overview ·
Logs · Access · Maintenance) and `TokenGate` — and renders each tab inside `PageShell`, which owns the page column
(1360 px wide, 820 narrow, 480 card), the padding and the vertical rhythm. No page carries its own width or gap.
The server keeps the gate mounted and only hides it while signed in; since spec
[#321](https://github.com/idchrono/id-network/issues/321) item 15 the kit `TokenGate` clears its token and 2FA code
fields whenever it is hidden, so a gate revealed again by logout starts empty instead of offering the previous
credential to one click on "Sign in" (a rejected submit keeps the gate visible, so a retry keeps what was typed).
`TokenGate.stories` carries the "revealed after logout" state.

## The four admin tabs

| Tab | Composition |
|---|---|
| Overview | `PageHeader` → `SummaryStrip` of four `SummaryTile`s (devices · mesh · uptime · traffic this month) → host `Panel` (range chips + freshness line in its head, `StatTile`/`Sparkline` grid) → mesh `Panel` (address + copy, plus the #334 exit line: `exit node — on (this host NATs the mesh's internet)` / `awaiting gateway approval in Devices` / `degraded: <reason>`) → **server access** `Panel` (#236, below the mesh card: bind-address field with a `restart required` notice, or the `bind failed` notice `#bind-failed` (#409) when this boot could not bind the saved address and fell back to loopback — it replaces the restart notice and names the saved address, the reason and the address serving — trusted-proxies entry list with an env-pin notice, public-IPv4 pin field — the three `GET/PUT /api/settings/*` endpoints) → devices `Panel` (search, an online-first `Switch` and `+ add device` in its head; `Table` body) → device-traffic `Panel` (`Table` with a totals `tfoot`) |
| Logs | `PageHeader` → one full-width `Panel` holding the kit `LogConsole` with `compactTime`, `showCount` and `toolbarActions={<LogManagement mode="toolbar">}` (one toolbar row: search, level chips, line count, a `Switch` for follow, download, `.gz`, clean 7 d) → a second `Panel` with the log-level control (`GET/PUT /api/logs/level`) outside that row |
| Access | `PageHeader` → `SummaryStrip` of live states (2FA only; the child reports its loaded state up) → the 2FA `Panel` (QR enrolment and setup blocks as `Panel inset`, the QR drawn by `QrCode`) |
| Maintenance | `PageHeader` ("this server's own updates, the data-directory archives and the disk's debris") → `SummaryStrip` (`maint-server` **server build** — the running stamp, toned by the update state — · `maint-archives` **archives**) → the **Server updates** card (`ServerUpdatePanel`, spec [#461](https://github.com/idchrono/id-network/issues/461) — [server self-update](server-self-update.md); it replaced the downloads panel) → backups `Panel` (a scheduled-backups `Switch` + config rows, create, archives table; the `backup directory unavailable` warn notice `#backups-dir-problem` above the form when `GET /api/backups` carries `directoryProblem` — a configured backup dir that is missing or unmarked, #412) → the temporary-files card (#237 S4) |

## Public pages

- `/join/{token}` — `PageShell width="card" layout="center"` + `Panel` + `Stack`; the app deep link is the `LinkButton`
  primitive (a real `<a>`), the other actions are `Button`/`CopyButton`; the three states (live, expired, unknown) share
  the same card.
- The public `/downloads/` page (a release catalog since #386) was removed with the server's downloads by #461; the
  join page's not-installed fallback links `INSTALL.md` on GitHub instead.
- Both entries (the admin SPA and the join page; `ui-build.sh` emits `{index,join}.html`) import only the kit
  stylesheets (`themes.css`, `ui.css`, `responsive.css`); Vite's single-file plugin inlines them, so each page stays one
  self-contained file.

## Demo mode

`npm run dev:demo --workspace @idnet/server-ui` starts Vite with `IDNET_UI_DEMO=1`; `demo/plugin.ts` answers `/api/*`
from `demo/fixtures.ts` and serves the public join routes too (`/join/{token}` + `/status`). Sign in with the token `demo` (the server SPA has no `?token=` boot path; the capture
script seeds `localStorage`). Fixtures are deterministic (fixed seed, timestamps relative to start) and the mock's state
matrix is switchable:

```bash
IDNET_UI_DEMO_DEVICES=none      # no device has joined yet
IDNET_UI_DEMO_SECURITY=pending  # unconfirmed 2FA setup (QR); =on enables it
IDNET_UI_DEMO_LOGS=none         # empty log file
IDNET_UI_DEMO_BACKUPS=none|unavailable  # no archive | the configured backup dir is gone (unmounted disk) — the Backups card shows the "backup directory unavailable" warn notice above its form (#412)
IDNET_UI_DEMO_BIND=failed       # server access card bind section: restart (saved 0.0.0.0 under a loopback socket) | failed (saved 192.0.2.1 with bindError, loopback serving, the bind-failed notice; #409); default clean
IDNET_UI_DEMO_SERVERUPDATE=available  # Server updates card: current (default) | available | error | unavailable (the pre-#461 idnet unit) | updating
IDNET_UI_DEMO_EXIT=pending      # built-in exit line: pending (claim advertised, unapproved) | degraded (NAT failed); default on
```

`demo/` is in the workspace tsconfig, so fixtures are type-checked against `src/types.ts`; `demo-fixtures.test.ts`
asserts the wire shapes, determinism and every switch. The demo is dev-only (`apply: "serve"`, never in `npm run build`
or `npm test`).

## Verification

- `scripts/ui-visual-check-server.mjs` captures the four tabs, the gate and the three join states at 1440 and 390 from
  the demo (the public downloads capture left with #461); `UI_SERVER_UPDATE_CONFIRM=1`, run against an
  `IDNET_UI_DEMO_SERVERUPDATE=available` demo, adds `maintenance-server-update-confirm` — the restart confirm the
  **Update** press opens; `UI_TABS=overview UI_SHOT_SUFFIX=bind-failed` against an `IDNET_UI_DEMO_BIND=failed` demo
  captures the server access card's bind-failed notice instead of overwriting the default shots (#409); the captures
  and mock-vs-implementation sheets are written to
  `.tmp/docs/design/155-server-control-center/` — task scratch under the ignored `.tmp/`, never committed.
  Since [#567](https://github.com/idchrono/id-network/issues/567) a "no visible change" acceptance criterion is checked
  mechanically: `node scripts/ui-visual-check-server.mjs --compare origin/develop` serves the current tree's demo and
  the ref's own demo (throwaway worktree, both clocks frozen — the demo's live values are a function of the seconds
  since the plugin started, so two instances never render the same pixels — and since [#602](https://github.com/idchrono/id-network/issues/602)
  served **one at a time on ONE port**: the public join page renders `location.href`, port included, so two concurrent
  instances on two ephemeral ports made the two join captures differ on every pass and a UI-neutral tree could never
  exit 0; the current tree's demo binds an ephemeral port, is captured, stops, and the ref's demo takes that same port
  with `--strictPort` — the rendered URL is byte-identical on both sides and a genuine join-page change still fails the
  diff, nothing is masked), captures both and pixel-diffs them — exit 0
  `no visible change: N/N captures identical to <ref>`, exit 1 names every differing capture, exit 2 a mechanism error.
  The mode ignores `UI_DEMO_URL`, keeps its captures under `.tmp/ui-compare/<run>/`, and shares its machinery with the
  client twin in `scripts/ui-compare.mjs` (hermetic harness `scripts/tests/ui-compare.test.sh`).
- `page-style-guard.test.ts` fails if `style.css` returns, if the entry imports a non-kit stylesheet, if a public entry
  gains `<style>`, if a page imports its own CSS, or if a retired legacy class appears in a `className`.
- `Server/Composites` in Storybook renders the six surfaces (Overview, Logs, Access, Maintenance, TokenGate, Join) from
  the same fixtures (`storybook/demoApi.ts`), plus the Maintenance server-update states (available, error, unavailable,
  updating), the Overview bind states — `OverviewBindRestart` and, since #409, `OverviewBindFailed` (the saved
  address could not be bound, loopback serving, the `bind failed` notice) — and, since #412, the backups
  dir-unavailable state `MaintenanceBackupsUnavailable` (the `backup directory unavailable` warn notice above the
  Backups form); the card's own primitive story is `Server/ServerUpdatePanel`.

# Dependencies

- Kit primitives and styles: `packages/ui` (`ui.css` zones, `responsive.css` compact/medium/touch zones) — the only home
  of interface styles.
- Shared shell: `AppHeader`, `NavBar`, `TokenGate` (used by both SPAs, unchanged by #155).
- Server endpoints: the existing `/api/*` contract, unchanged; the demo mirrors it.

# Deviations from the mock

- The devices table carries four row actions (details · traffic · rename · revoke), one more than the mock drew; the page
  column is 1360 px so they fit.
- `revoked (n)` stays the audit disclosure under the table (`#clients-revoked`).
- The Logs toolbar row lives inside `LogConsole` (the client's composition), not in a `Panel` head.
- The shared shell (header, tabs, change-token) is out of scope, as in #146.
