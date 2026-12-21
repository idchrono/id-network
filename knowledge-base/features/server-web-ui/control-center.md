---
type: Feature
title: Server web UI Control Center
description: 'The server admin SPA and the two public pages after #155: every surface composed from @idnet/ui primitives, no page stylesheet, and a demo mode that reproduces the approved mock state by state.'
tags: [server, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-12-21T14:12:00+05:00 }
sources:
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
    title: Maintenance — release/archive strip, downloads and backups panels
  - id: demo
    resource: src/IdNet.Server/Web/ui/demo/plugin.ts
    title: dev-only fixture backend — /api/* + the public /join and /downloads routes, IDNET_UI_DEMO_* state switches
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
| Overview | `PageHeader` → `SummaryStrip` of four `SummaryTile`s (devices · mesh · uptime · traffic this month) → host `Panel` (range chips + freshness line in its head, `StatTile`/`Sparkline` grid) → mesh `Panel` (address + copy, plus the #334 exit line: `exit node — on (this host NATs the mesh's internet)` / `awaiting gateway approval in Devices` / `degraded: <reason>`) → **server access** `Panel` (#236, below the mesh card: bind-address field with a `restart required` notice, trusted-proxies entry list with an env-pin notice, public-IPv4 pin field — the three `GET/PUT /api/settings/*` endpoints) → devices `Panel` (search, an online-first `Switch` and `+ add device` in its head; `Table` body) → device-traffic `Panel` (`Table` with a totals `tfoot`) |
| Logs | `PageHeader` → one full-width `Panel` holding the kit `LogConsole` with `compactTime`, `showCount` and `toolbarActions={<LogManagement mode="toolbar">}` (one toolbar row: search, level chips, line count, a `Switch` for follow, download, `.gz`, clean 7 d) → a second `Panel` with the log-level control (`GET/PUT /api/logs/level`) outside that row |
| Access | `PageHeader` → `SummaryStrip` of live states (2FA only; the child reports its loaded state up) → the 2FA `Panel` (QR enrolment and setup blocks as `Panel inset`, the QR drawn by `QrCode`) |
| Maintenance | `PageHeader` → `SummaryStrip` (releases · latest · archives · download endpoint) → downloads `Panel` (live enable switch + dir field (#236) first in both states, `#dl-undeleted` warn line above it when the prune reported undeletable paths, upload, versions table, staging leftovers, update source — the separate public-link row was removed by request after the mock approval) → backups `Panel` (a scheduled-backups `Switch` + config rows, create, archives table) |

## Public pages

- `/join/{token}` — `PageShell width="card" layout="center"` + `Panel` + `Stack`; the app deep link is the `LinkButton`
  primitive (a real `<a>`), the other actions are `Button`/`CopyButton`; the three states (live, expired, unknown) share
  the same card.
- `/downloads/` — `PageShell width="narrow"` + `PageHeader` + one `Panel` per release (artifact `Table`, `ShaCell`) and a
  `Disclosure` for the older versions; empty and unreachable states use `EmptyState`/a retry `Button`. Spec #386 made
  the page a **release catalog only**: the install/update panel, its copyable commands, the https-only hint, the
  `?demo-https=1` demo escape and the `PublicDownloadsInstall` Storybook story are removed — `downloads-public.test.tsx`
  guards that no install panel, id or `install*.sh` command text renders in any state (`downloads-install` is gone from
  the visual-check capture list).
- Both entries import only the kit stylesheets (`themes.css`, `ui.css`, `responsive.css`); Vite's single-file plugin
  inlines them, so each page stays one self-contained file.

## Demo mode

`npm run dev:demo --workspace @idnet/server-ui` starts Vite with `IDNET_UI_DEMO=1`; `demo/plugin.ts` answers `/api/*`
from `demo/fixtures.ts` and serves the public routes too (`/join/{token}` + `/status`, `/downloads/` and
`/downloads/manifest.json`). Sign in with the token `demo` (the server SPA has no `?token=` boot path; the capture
script seeds `localStorage`). Fixtures are deterministic (fixed seed, timestamps relative to start) and the mock's state
matrix is switchable:

```bash
IDNET_UI_DEMO_DEVICES=none      # no device has joined yet
IDNET_UI_DEMO_SECURITY=pending  # unconfirmed 2FA setup (QR); =on enables it
IDNET_UI_DEMO_LOGS=none         # empty log file
IDNET_UI_DEMO_RELEASES=none     # nothing published (admin + public downloads)
IDNET_UI_DEMO_BACKUPS=none      # no archive
IDNET_UI_DEMO_PINNED=1          # the pinned update source
IDNET_UI_DEMO_EXIT=pending      # built-in exit line: pending (claim advertised, unapproved) | degraded (NAT failed); default on
```

`demo/` is in the workspace tsconfig, so fixtures are type-checked against `src/types.ts`; `demo-fixtures.test.ts`
asserts the wire shapes, determinism and every switch. The demo is dev-only (`apply: "serve"`, never in `npm run build`
or `npm test`).

## Verification

- `scripts/ui-visual-check-server.mjs` captures the four tabs, the gate, the three join states and the public downloads
  page at 1440 and 390 from the demo; the captures and mock-vs-implementation sheets are written to
  `.tmp/docs/design/155-server-control-center/` — task scratch under the ignored `.tmp/`, never committed.
- `page-style-guard.test.ts` fails if `style.css` returns, if the entry imports a non-kit stylesheet, if a public entry
  gains `<style>`, if a page imports its own CSS, or if a retired legacy class appears in a `className`.
- `Server/Composites` in Storybook renders the seven surfaces from the same fixtures (`storybook/demoApi.ts`).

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
