---
type: Feature
title: Server web UI Control Center
description: 'The server admin SPA and its public join page: every surface composed from @idnet/ui primitives, no page stylesheet, and a demo mode that reproduces the approved mock state by state.'
tags: [server, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-31T06:41:11+05:00 }
---

# Purpose

The server SPA follows the client SPA's methodology: the
approved Control Center mockup first, then every surface built from `@idnet/ui` primitives. The rules are the
project's: interfaces consist of primitives (each with a Storybook story), a primitive that does not match is
rewritten rather than wrapped, and styles come from primitives and nowhere else — the server's page stylesheet
(`src/IdNet.Server/Web/ui/src/style.css`) is **deleted**, and the two public entries carry no `<style>`.

Behavior, API, wire shapes, routes and the four-tab IA are unchanged: this was a composition change.

# Interface

## Shell and page rhythm

`App.tsx` keeps the shared kit shell — `AppHeader` (product, live indicator, version, logout), `NavBar` (Overview ·
Logs · Access · Maintenance) and `TokenGate` — and renders each tab inside `PageShell`, which owns the page column
(1360 px wide, 820 narrow, 480 card), the padding and the vertical rhythm. No page carries its own width or gap.
The server keeps the gate mounted and only hides it while signed in; the kit `TokenGate` clears its token and 2FA code
fields whenever it is hidden, so a gate revealed again by logout starts empty instead of offering the previous
credential to one click on "Sign in" (a rejected submit keeps the gate visible, so a retry keeps what was typed).
`TokenGate.stories` carries the "revealed after logout" state.

## The four admin tabs

| Tab | Composition |
|---|---|
| Overview | `PageHeader` → `SummaryStrip` of four `SummaryTile`s (devices · mesh · uptime · traffic this month) → host `Panel` (range chips + freshness line in its head, `StatTile`/`Sparkline` grid) → mesh `Panel` (address + copy, plus the exit line: `exit node — on (this host NATs the mesh's internet)` / `awaiting gateway approval in Devices` / `degraded: <reason>`) → **server access** `Panel` (below the mesh card: bind-address field with a `restart required` notice, or the `bind failed` notice `#bind-failed` when this boot could not bind the saved address and fell back to loopback — it replaces the restart notice and names the saved address, the reason and the address serving — trusted-proxies entry list with an env-pin notice, public-IPv4 pin field — the three `GET/PUT /api/settings/*` endpoints) → devices `Panel` (search, an online-first `Switch` and `+ add device` in its head; `Table` body) → device-traffic `Panel` (`Table` with a totals `tfoot`) |
| Logs | `PageHeader` → one full-width `Panel` holding the kit `LogConsole` with `compactTime`, `showCount` and `toolbarActions={<LogManagement mode="toolbar">}` (one toolbar row: search, level chips, line count, a `Switch` for follow, download, `.gz`, clean 7 d) → a second `Panel` with the log-level control (`GET/PUT /api/logs/level`) outside that row |
| Access | `PageHeader` → `SummaryStrip` of live states (2FA only; the child reports its loaded state up) → the 2FA `Panel` (QR enrolment and setup blocks as `Panel inset`, the QR drawn by `QrCode`) → the **transport security** `Panel` (`TlsCard` — the built-in TLS: a serving-status line (`https` / `plain http` badge), the loaded certificate's subject + expiry with the 14-day warn / expired notice, the resolved cert/key paths, the `restart required` notice, the enable `Switch`; `GET/PUT /api/settings/tls`) |
| Maintenance | `PageHeader` ("this server's own updates, the data-directory archives and the disk's debris") → `SummaryStrip` (`maint-server` **server build** — the running stamp, toned by the update state — · `maint-archives` **archives**) → the **Server updates** card (`ServerUpdatePanel` — [server self-update](server-self-update.md); it replaced the downloads panel) → backups `Panel` (a scheduled-backups `Switch` + config rows — including the opt-in **encryption toggle** ("encrypt new archives with a passphrase") and its create-only passphrase field, `backups-passphrase` — create, archives table; the `backup directory unavailable` warn notice `#backups-dir-problem` above the form when `GET /api/backups` carries `directoryProblem` — a configured backup dir that is missing or unmarked) → the temporary-files card |

## Public pages

- `/join/{token}` — `PageShell width="card" layout="center"` + `Panel` + `Stack`; the app deep link is the `LinkButton`
  primitive (a real `<a>`), the other actions are `Button`/`CopyButton`; the three states (live, expired, unknown) share
  the same card.
- The public `/downloads/` page (a release catalog) was removed with the server's downloads; the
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
IDNET_UI_DEMO_BACKUPS=none|unavailable|encrypted  # no archive | the configured backup dir is gone (unmounted disk) — the Backups card shows the "backup directory unavailable" warn notice above its form | the opt-in passphrase encryption is on — the encryption toggle renders seeded on with the create-only passphrase field, the seeded archives carry the sealed .tar.gz.idnetenc shape
IDNET_UI_DEMO_BIND=failed       # server access card bind section: restart (saved 0.0.0.0 under a loopback socket) | failed (saved 192.0.2.1 with bindError, loopback serving, the bind-failed notice); default clean
IDNET_UI_DEMO_SERVERUPDATE=available  # Server updates card: current (default) | available | error | unavailable (the older idnet unit) | updating
IDNET_UI_DEMO_EXIT=pending      # built-in exit line: pending (claim advertised, unapproved) | degraded (NAT failed); default on
IDNET_UI_DEMO_TLS=on            # Access tab transport security card: on (serving https, healthy cert) | expired (a cert that lapsed 2 days ago — the expiry warn renders); default off
```

`demo/` is in the workspace tsconfig, so fixtures are type-checked against `src/types.ts`; `demo-fixtures.test.ts`
asserts the wire shapes, determinism and every switch. The demo is dev-only (`apply: "serve"`, never in `npm run build`
or `npm test`).

## Verification

- `scripts/ui-visual-check-server.mjs` captures the four tabs, the gate and the three join states at 1440 and 390 from
  the demo (the public downloads capture is gone); `UI_SERVER_UPDATE_CONFIRM=1`, run against an
  `IDNET_UI_DEMO_SERVERUPDATE=available` demo, adds `maintenance-server-update-confirm` — the restart confirm the
  **Update** press opens; `UI_TABS=overview UI_SHOT_SUFFIX=bind-failed` against an `IDNET_UI_DEMO_BIND=failed` demo
  captures the server access card's bind-failed notice instead of overwriting the default shots; the captures
  and mock-vs-implementation sheets are written to
  `.tmp/docs/design/155-server-control-center/` — task scratch under the ignored `.tmp/`, never committed.
  A "no visible change" acceptance criterion is checked
  mechanically: `node scripts/ui-visual-check-server.mjs --compare origin/develop` serves the current tree's demo and
  the ref's own demo (throwaway worktree, both clocks frozen — the demo's live values are a function of the seconds
  since the plugin started, so two instances never render the same pixels — and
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
  updating), the Overview bind states — `OverviewBindRestart` and `OverviewBindFailed` (the saved
  address could not be bound, loopback serving, the `bind failed` notice) — the Access built-in TLS states
  `AccessTlsOn` and `AccessTlsExpired` (the transport security card serving https / with an expired certificate), and the backups
  dir-unavailable state `MaintenanceBackupsUnavailable` (the `backup directory unavailable` warn notice above the
  Backups form) and the backups encrypted state `MaintenanceBackupsEncrypted` (the encryption toggle seeded on with
  the create-only passphrase field); the card's own primitive story is `Server/ServerUpdatePanel`.

# Dependencies

- Kit primitives and styles: `packages/ui` (`ui.css` zones, `responsive.css` compact/medium/touch zones) — the only home
  of interface styles.
- Shared shell: `AppHeader`, `NavBar`, `TokenGate` (used by both SPAs, unchanged).
- Server endpoints: the existing `/api/*` contract, unchanged; the demo mirrors it.

# Deviations from the mock

- The devices table carries four row actions (details · traffic · rename · revoke), one more than the mock drew; the page
  column is 1360 px so they fit.
- `revoked (n)` stays the audit disclosure under the table (`#clients-revoked`).
- The Logs toolbar row lives inside `LogConsole` (the client's composition), not in a `Panel` head.
- The shared shell (header, tabs, change-token) is out of scope, as in the client SPA's scope.
