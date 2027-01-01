---
type: Feature
title: Client web UI control-center shell
description: 'The shared client SPA shell: four first-level views (Connection, Traffic, Devices, Diagnostics) — Connection carries the device''s one profile (static ProfileCard) and an always-visible inline Updates panel with the desktop auto-update switch, Traffic is the rules table only, Devices (id `devices`) is a pure peer list, and Diagnostics holds the Checklist / Route trace / Statistics / Logs / Storage sub-tabs; the Connection control-center layout and the @idnet/ui primitives behind them.'
tags: [client, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/deepseek-flash, at: 2027-01-01T21:06:25+05:00 }
---

# Purpose

The client SPA is one React app shared by Linux, macOS, Windows and the Android WebView. Its shell follows the approved "Connection Control Center" design, and the reusable pieces live in `@idnet/ui` with Storybook stories. Wire, API, stored-shape and platform behavior are outside this view layer.

# Interface

## Views and routes

| Nav label | `PageName` | Hash | Notes |
|---|---|---|---|
| Connection | `connection` | `#/connection` | status hero + primary action, the device's ONE profile (static ProfileCard + `Re-import config`), always-visible Updates panel |
| Traffic | `routing` | `#/routing` | the rules table ONLY — nothing below it (no sub-tabs; the LAN-bypass `ip → local` rows are edited in this ONE table); stored routing sub-bookmarks (`#/routing/capture`, `#/routing/apps`, `#/routing/dns`) fall back to the table |
| Devices | `devices` | `#/devices` | the pure peer list — search + all/online chips + online-first sort, the peers table (name / overlay ip / status, the overlay ip cell copying on click); the view id is `devices`; `#/firewall` bookmarks land here via `LEGACY_PAGES`; the view has no access-rules or port-forward cards and no row block/unblock toggle |
| Diagnostics | `diagnostics` | `#/diagnostics` | Checklist / Route trace (desktops only — [route trace](../observability/route-trace.md)) / Statistics / Logs / Storage sub-tabs (`#/diagnostics/<sub>`) |

The Traffic id stays `routing` so deep links keep working; the **Devices** id is `devices` (the page is a pure peer list), and `#/firewall` parses onto it through `store.ts` `LEGACY_PAGES`, like the Profiles/DNS ids. There is no **DNS** view (DNS egress is fixed — [client DNS egress](../system-dns/client-dns-modes.md)): `#/dns` redirects to `#/connection`, and `#/updates`, `#/statistics` and `#/logs` keep their bookmark redirects. There is no **Profiles** view (one profile per device): `#/profiles` redirects to `#/connection` (the whole `#/profiles/…` family too — `store.ts` `LEGACY_PAGES` plus the shell's Connection fallback for unparsed tails), and the profile renders as the static ProfileCard on Connection.

## Connection layout

- The status hero carries the primary Connect/Disconnect action and the exit target; `Run diagnostics` is a quiet utility next to the traffic route.
- Below the hero, two equal-width columns (stack below 900 px):
  - left: **Connection settings** (routing mode, transport, exit-target configuration);
  - right: **Profile** (the device's ONE profile — the static `ProfileCard` `#profile-card`: name, `host:port`, the In use / Next connect / server-key badges and the `#reimport-cfg` `Re-import config` button, the one door to a new config), **Updates** (always visible — a single state line + one `check` button (`#check-update` → `POST /api/update/check`); `Install` only while an offer stands; closing the panel, the desktop-only **auto-update** `ui/Switch` `#auto-update-switch` — POST `/api/update/settings` then a snapshot re-pull, disabled with a pinned hint while `autoUpdatePinned` stands). There is no DNS summary.
- The panels all share the same width and do not stretch to the full page. There is no fixed bottom dock.

## Storybook primitives

In `packages/ui/src/components/` with stories: `Switch`, `SegmentedControl`, `PageHeader`, `InlineNotice`, `OrderedListEditor`, `ResultRow`; `StatTile` has the `hero` + `sub` variant. Reused kit primitives: `Section`, `SectionHead`, `Card`, `Button`, `Badge`, `Hint`, `EmptyState`, `Table`, `NavBar`, `Sparkline`, `Select`, `Input`, `Checkbox`, `ApplyBadge`, `Modal`, `Toasts`, `LogConsole`, `RowGrid`/`RowsGrid`. Client composites (`ProfileCard`, `ConnectionHero`, `UpdatePanel`, `PolicyStrip`, `RuleGroupList`, `PeerTable`, `DiagnosticLayer`) are page-level; `ProfileCard` has presentational stories (In use / Next connect / No server key). The composite set has no DNS summary or Local network card (`RulesTable`/`RulesEmpty` render `RoutingPage`, the rules table only; `RulesTextMode` renders the same page in text mode; `RulesSlotBand` / `RulesSlotOverflow` are the Traffic rules panel in its two slot-ceiling states — the draft-time advisory band and the live overflow banner + per-row marker, the demo switching them with `IDNET_UI_DEMO_SLOTS=band|overflow`; `RulesAppRowsInert` is the same panel under the inert-app-rows posture — a macOS-shaped host, the "this device" default and an enabled app row carrying the `#routing-app-inert` hint line, the demo switching it with `IDNET_UI_DEMO_APPROWS=on`; the hint only renders on a host whose platform answers `appLocal:false`, so pair it with `IDNET_UI_DEMO_PLATFORM=macos` to see the `#routing-app-inert` line — on the default linux host the switch reshapes the table only, with no hint line).

# Dependencies

- `src/IdNet.Client.Core/Web/ui/src/store.ts` — `PageName`, `PAGES`, hash parsing, page routing.
- `src/IdNet.Client.Core/Web/ui/src/App.tsx` — nav, page mounting, token gate, SSE.
- `@idnet/ui` — primitives, themes, Storybook.
- Existing APIs: `/api/profiles`, `/api/routing`, `/api/update`, `/api/diag/*` (there are no `/api/domains`, `/api/access-rules` or `/api/port-forwards` areas).

# Examples

- Open Connection, import a config (the empty state's CTA or the ProfileCard's `Re-import config`) — it becomes the device's one profile; `#/profiles` bookmarks land on Connection.
- Open Traffic, add a LAN row in the rules table (`+ ip row` `#add-rule-ip` opens a fresh `local` row in the pinned Direct group), then save with the table's ONE Save (`#save-traffic-rules`) — while connected, a save whose EFFECTIVE `ip → local` row set moved raises the reconnect banner's "local subnets" reason (the kernel carve-out freezes at connect; a reorder among the local rows moves none and stays silent); the draft raises the Traffic nav's unsaved dot ("unsaved traffic rules"). `#/dns` bookmarks land on Connection.
- With an update offer, Connection shows `Update available — v…` with `check` + one `Install`; with no offer the always-visible panel says `Up to date` and offers `check`; on an error state the panel shows the server wording verbatim + `check`; the demo switches states with `IDNET_UI_DEMO_UPDATES=available|up-to-date|error`.
- Traffic shows the ONE rules table and nothing else — no sub-tabs, no Local network card below it; everything below the policy strip stays inside the exit-role gate.

# Verification

- `npm run test --workspace @idnet/client-ui` — 52 files / 423 tests (the slot-capacity panel suite included).
- `npm run build --workspace @idnet/client-ui`, `npm run build-storybook`, `scripts/ui-build.sh` and `dotnet test IdNet.slnx -c Release` are the release gates.


# Visual layer

The approved mock is implemented as a kit-owned stylesheet, `packages/ui/src/connection.css`, imported after `style.css`. It carries the mock's `page-head`, `hero2`, `metrics`, `route`, `card2`/`mini-card`, `segmented`, `policy-strip`, `devices-layout` and diagnostics classes, sourced from the mock's `mock.css`/`app.css` rather than layered ad-hoc rules.

Connection is composed from `ConnectionHero` (state/profile/action, the metric-tile row — Download, Upload, Ping, Overlay IP plus the Exit-ping tile `#hero-exit-ping`, which appears only while an exit RTT is measurable and hides entirely without a sample; the kit `.metrics` grid is `auto-fit` so four or five tiles both stay balanced — chart + legend, route chain, diagnostics utility), `ConnectionSettings` (Leak guard, Transport, Exit node control, apply semantics, machine-wide footer), `ProfileCard` (the device's one profile) and `UpdatePanel`. The composition renders no `StatusHero`/`ConnectBar`/`ConnectionCard` and no DNS summary. The hero's `#toggle` is the ONE primary-action contract: the exported `primaryToggle(st, { busy, none, switchName, error })` in `src/utils.ts` decides label/disabled/action — connected `Disconnect` / `Connect with <stored profile name>` (the re-import-mid-session switch — `switchName` is the stored profile's name while the live session belongs to the former config), while a connect attempt is in flight an ACTIVE `Disconnect` aborting it (the same `POST /api/disconnect`; the attempt settles to a plain idle — no error skin, no toast), a disabled `Disconnecting…` while that teardown executes, idle `Retry now`/`Connect` — so the button is never a dead "Connecting…"; the abort stays clickable even with zero profiles. The Storybook composite "Connection — connecting (active Disconnect)" and the client demo switch `IDNET_UI_DEMO_CONNECTING=1` (whose disconnect answers 202 and rides `disconnecting…` → guard-lifted `idle`) are the review surface for the state. Since the hero's leak-guard trio keys on `st.leakGuard`, not on the error state: the "Leak guard active" badge shows whenever the guard stands off a live session, the ghost button follows the lost reading and is labelled by what it does ("Disconnect & restore internet" while the guard stands, a plain "Disconnect" on a guard-less host's error), and the route chain's LAN-only node follows the guard — so the blocked idle state reads as a lost connection ("Connection lost", "Retry now") and a guard-less host's exhausted-budget error shows neither badge nor restore promise, with the "Direct internet — not protected by the mesh" route. The composites "Connection — leak guard blocking (idle)" and "Connection — connection lost (no guard)" and the demo switches `IDNET_UI_DEMO_LOST=guard|plain` (the standing block with the host's projected status, resp. the guard-less error frame; an explicit Disconnect lifts `leakGuard` in both, like the host) are the review surface for those two states. The profile card uses the mock card geometry; Traffic has the page head, policy strip and the rules table (no sub-tabs, no Local network card below the table); Devices is a single `Section` — the page head + the peer toolbar + the table, with no paired page-head CTAs and no two-column peer/rules layout. The hero's status line is the server-side `status` string printed **verbatim**, so a state the client already projects needs no SPA change — the leak-guard line, and the control-link overlay `"control link lost — reconnecting (attempt N)…"` while a live session's control link is down, both reaching the hero through the existing `state` frame (see [desktop-client.md](../../clients/desktop-client.md#control-link-flap-on-the-card)).

Visual evidence is regenerated with `node scripts/ui-visual-check.mjs` against the demo into `.tmp/docs/design/146-control-center/` (four views at 1440×1000 and 390×844; a fifth opt-in view, `UI_VIEWS=routing-text`, captures the Traffic rules panel in TEXT mode — it seeds the `idnet.client.rulesTextMode` localStorage pick before the app boots) — task scratch under the ignored `.tmp/`, never committed. A "no visible change" acceptance criterion is checked **mechanically**, not by eye: `node scripts/ui-visual-check.mjs --compare origin/develop` serves the current tree's demo AND the ref's own demo — a throwaway worktree under `.tmp/ui-compare/`, `npm ci`'d, both with the clock frozen (the demo's live stats are a function of the seconds since the plugin started, so two instances never render the same pixels; the freeze is a runtime preload, no fixture change) and served **one at a time on ONE port** (the shared machinery's ephemeral port for the current tree's demo is reused by the ref's demo with `--strictPort`, so pages that render `location.href` — the server's join captures — show the same URL on both sides instead of differing on the port digit on every pass) — captures both and pixel-diffs them: exit 0 prints `no visible change: N/N captures identical to <ref>`, exit 1 names every differing capture, exit 2 is a mechanism error (never a UI verdict). The mode ignores `UI_DEMO_URL` and keeps its captures under the run dir; the shared machinery lives in `scripts/ui-compare.mjs` (dependency-free PNG decode of all five filters + pixel diff; `UI_COMPARE_TOLERANCE` relaxes the per-channel delta, `UI_SHOT_OUT` redirects a capture pass), hermetically tested by `scripts/tests/ui-compare.test.sh`. Known deviations: the app header/change token is out of scope, Traffic rule groups keep the existing table editors under the new shell, Devices keeps its table markup, and Diagnostics is captured empty.


# Page primitives

The three other views (Traffic / Devices / Diagnostics) are composed from Storybook primitives rather than page-specific mock classes: `Panel` (card head/body/footer), `SettingRow` (label + control + explanation), `SummaryStrip`/`SummaryTile`, `Disclosure`, `Stack`/`Split`, `RuleGroup`, and a fixed-width `Table` mode. Their visual rules live in `packages/ui/src/ui.css`; pages only supply content/ids. Traffic uses `PageHeader`/`SummaryStrip`/`Panel`/`Section` (its rules panel hosts the ONE rules table); Devices uses `PageHeader`/`Section`/fixed `Table`; Diagnostics uses `PageHeader`/`SummaryStrip`/`Panel`/`ResultRow`. `PagePrimitives.stories.tsx` covers the primitives in Storybook.

Traffic's App/Domain rule groups are composed from `RuleGroup`/`RuleMember` (chevron, section switch, title/meta, add, and member rows), not a table. Connection cards use `Panel`/`SettingRow`/`Split`/`Stack`; a kit-owned `connection.css` carries the remaining hero/metric/route visuals.


## Exit-role honesty

The exit-node ROLE (`--exit-node`, see [full tunnel](../exit-routing/full-tunnel.md#the-exit-node-role-is-a-process-fact)) is a process fact the SPA must never misrepresent — and the gate is **role-keyed, not OS-keyed**: everything hangs off `exitRoleActive(st)` = `st.exitNode === true` (`src/pages/connection/exitRole.ts`), with the banner text from `exitRoleBanner(st)` (names `--exit-node` and the restart-to-leave path, folds in `st.exitNat = {ok:false, reason}` verbatim).

- **Traffic (`RoutingPage`)** — whole-page honesty via one `<fieldset className="role-gate" disabled={exitRole}>` (`#routing-role-gate` wraps everything below the policy strip — the rules table); entries stay mounted and visible, controls disable natively. One `InlineNotice tone="warn" title="Exit node"` above the gate, rendering null role-off. `style.css` carries the single affordance rule `fieldset.role-gate:disabled { opacity: .72; }` (the house off-level; native `:disabled` styling only dimmed some controls — save buttons stayed bright).
- **Connection** — `ExitNodeSetting` returns null for every part (`picker`, `control`, `status`) under the role, and `ConnectionSettings` drops the whole "Exit node" `SettingRow`; the hero (`ConnectionHero`) renders `<Badge id="chip-mode" tone="accent">EXIT NODE</Badge>` while the role is on and **no mode chip at all** otherwise (idle included — `st.exitNode` is the process flag; the mode chip has no `Full tunnel` half).
- **Demo** — `IDNET_UI_DEMO_EXITNODE=1` (clean NAT) / `=degraded` (failed NAT with a reason) switch the state frame (`exitNode` + `exitNat`); **Storybook** — `ClientComposites` carries the "Exit role — Connection / Traffic (NAT degraded)" composites (`role` prop + `rolePatch`). Captures: the same four views with `UI_SHOT_SUFFIX=exitnode`. Tests: `exit-role-helper/-routing/-connection.test.tsx`.
