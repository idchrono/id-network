---
type: Feature
title: Client web UI control-center shell
description: 'The shared client SPA shell after #144: five first-level views (#351 retired the Profiles page — the device''s one profile renders as a static ProfileCard on Connection), the Connection control-center layout, a dedicated DNS page, an always-visible inline Updates panel with the desktop auto-update switch (#183), and the @idnet/ui primitives behind them.'
tags: [client, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-12T16:43:00+05:00 }
sources:
  - id: issue-351
    resource: https://github.com/idchrono/id-network/issues/351
    title: 'Client: one profile per device — the Profiles page and the profile pick/rename/delete management are retired; Connection''s profile row is the static ProfileCard with its Re-import door; #/profiles redirects to #/connection'
  - id: issue-165
    resource: https://github.com/idchrono/id-network/issues/165
    title: 'Client web UI: retire the "full tunnel" mode wording left by the routing-mode removal'
  - id: issue-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics — the Route trace sub-tab (desktops only), the kit RoutePath primitive, demo switch IDNET_UI_DEMO_TRACE'
  - id: issue-196
    resource: https://github.com/idchrono/id-network/issues/196
    title: 'Abort a live connect: the hero #toggle is an active Disconnect while Connecting (primaryToggle contract, connecting story + demo switch)'
  - id: issue-190
    resource: https://github.com/idchrono/id-network/issues/190
    title: 'Live exit-node ping: ICMP RTT probe in MeshNode + a second hero tile next to the server ping'
  - id: issue-181
    resource: https://github.com/idchrono/id-network/issues/181
    title: 'Linux exit-node role, honest UI: exitRole helper + demo switch, whole-page disabled gates on Traffic/DNS with the role banner, hidden exit-target picker, EXIT NODE hero chip in every state, DnsSummary forced-system; role-gate dim in style.css; Storybook exit-role composites'
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: plan-183
    resource: https://github.com/idchrono/id-network/issues/183
    title: 'Client web UI: Updates panel always visible — "Up to date", check and auto-update switch'
  - id: plan-146
    resource: https://github.com/idchrono/id-network/issues/146
    title: 'Client web UI: visually rebuild the six views from the mockup, Connection first'
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA from the Connection Control Center mockup with Storybook primitives'
  - id: shell
    resource: src/IdNet.Client.Core/Web/ui/src/App.tsx
    title: App shell — five NAV items (#351), hash routing (the #/profiles family redirects to Connection), page mounting, token gate
  - id: connection
    resource: src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx
    title: Connection composition — hero + primary action, settings left, Profile/DNS/Updates right
  - id: profile-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ProfileCard.tsx
    title: The device's ONE profile (#351) — static ProfileCard (name, host:port, In use / Next connect / server-key badges) + the #reimport-cfg door; replaces the retired ProfilesPage/ProfileSelect/ProfileModal
  - id: dns
    resource: src/IdNet.Client.Core/Web/ui/src/pages/DnsPage.tsx
    title: DNS page — mode, ordered forwarder chain, discard/save
  - id: update-panel
    resource: src/IdNet.Client.Core/Web/ui/src/pages/updates/UpdatePanel.tsx
    title: Always-visible Updates panel (plan #183) — state line + check in every state, Install only while an offer stands
  - id: demo
    resource: src/IdNet.Client.Core/Web/ui/demo/plugin.ts
    title: dev-only fixture backend — /api/* routes and the IDNET_UI_DEMO_* state switches (IDNET_UI_DEMO_UPDATES since plan #183)
  - id: kit
    resource: packages/ui/src/index.ts
    title: '@idnet/ui — Switch, SegmentedControl, PageHeader, InlineNotice, OrderedListEditor, ResultRow, hero StatTile'
---

# Purpose

The client SPA is one React app shared by Linux, macOS, Windows and the Android WebView. Plan [#144](https://github.com/idchrono/id-network/issues/144) rebuilt its shell around the approved “Connection Control Center” mockup and extracted the reusable pieces into `@idnet/ui` with Storybook stories. Wire, API, stored-shape and platform behavior are unchanged.

# Interface

## Views and routes

| Nav label | `PageName` | Hash | Notes |
|---|---|---|---|
| Connection | `connection` | `#/connection` | status hero + primary action, the device's ONE profile (static ProfileCard + `Re-import config` — #351), DNS summary, always-visible Updates panel |
| DNS | `dns` | `#/dns` | mode, detected System DNS row + add (`system`, plan [#167](https://github.com/idchrono/id-network/issues/167)), ordered forwarder chain, discard/save — plus the **Local network** card below it (spec [#345](https://github.com/idchrono/id-network/issues/345)): a focused editor over the table's leading `ip → local` rows (the LAN bypass) with its own save/discard inside the panel; the page header's save stays DNS-only |
| Traffic | `routing` | `#/routing` | Traffic rules + DNS observation; the legacy `#/routing/capture` falls back to rules |
| Devices | `firewall` | `#/firewall` | peer table, access rules, port forwards |
| Diagnostics | `diagnostics` | `#/diagnostics` | Checklist / Route trace (desktops only, [#300](https://github.com/idchrono/id-network/issues/300) — [route trace](../observability/route-trace.md)) / Statistics / Logs / Storage sub-tabs (`#/diagnostics/<sub>`) |

The Traffic and Devices ids stay `routing` / `firewall` so old deep links keep working. `#/dns` is a real page again; `#/updates` and `#/statistics` / `#/logs` keep their retired-bookmark redirects. The **Profiles** view is retired with [#351](https://github.com/idchrono/id-network/issues/351) (one profile per device): `#/profiles` redirects to `#/connection` (the whole `#/profiles/…` family too — `store.ts` `LEGACY_PAGES` plus the shell's Connection fallback for unparsed tails), and the profile renders as the static ProfileCard on Connection.

## Connection layout

- The status hero carries the primary Connect/Disconnect action and the exit target; `Run diagnostics` is a quiet utility next to the traffic route.
- Below the hero, two equal-width columns (stack below 900 px):
  - left: **Connection settings** (routing mode, transport, exit-target configuration);
  - right: **Profile** (the device's ONE profile — the static `ProfileCard` `#profile-card`: name, `host:port`, the In use / Next connect / server-key badges and the `#reimport-cfg` `Re-import config` button, the one door to a new config — #351), **DNS** summary (`Manage DNS →`), **Updates** (always visible since plan [#183](https://github.com/idchrono/id-network/issues/183) — a single state line + one `check` button (`#check-update` → `POST /api/update/check`); `Install` only while an offer stands; closing the panel, the desktop-only **auto-update** `ui/Switch` `#auto-update-switch` — POST `/api/update/settings` then a snapshot re-pull, disabled with a pinned hint while `autoUpdatePinned` stands).
- The four panels all share the same width and do not stretch to the full page. There is no fixed bottom dock.

## Removed UI entry points

These entry points were intentionally removed from the SPA — the APIs/data/CLI remain, except the profile selection/rename/delete routes #351 retired outright:

- **Profiles** page (`#/profiles`, retired with [#351](https://github.com/idchrono/id-network/issues/351) — one profile per device): the import/rename/delete management cards are gone; import stays as the one entry point (Connection's empty state + the ProfileCard's `Re-import config`), and the selection/rename/delete API routes are retired too (desktop 405 / Android 404). `#/profiles` redirects to `#/connection`.
- **Capture** sub-tab (`#/routing/capture` now opens Traffic rules); /api/domains` and `rules add-from-capture` remain. (The Capture surface shipped back as the Routing page's **DNS observation** sub-tab; plan [#283](https://github.com/idchrono/id-network/issues/283) folded the rules themselves into the one ordered routing table.)
- **Advertised LANs** card — fully removed by [#180](https://github.com/idchrono/id-network/issues/180) together with the feature itself (wire field, API key, routing rules).
- **Top peers by traffic** table on Statistics (the production tree already had none).
- The Connection nav `new` chip; update availability is represented by the inline Updates panel (always visible since plan [#183](https://github.com/idchrono/id-network/issues/183), its state line naming the state and its auto-update switch carrying the opt-in).

The header `change token` button is deliberately kept; a later pass will redesign it.

## Storybook primitives

New in `packages/ui/src/components/` with stories: `Switch`, `SegmentedControl`, `PageHeader`, `InlineNotice`, `OrderedListEditor`, `ResultRow`; `StatTile` gained the `hero` + `sub` variant. Reused kit primitives: `Section`, `SectionHead`, `Card`, `Button`, `Badge`, `Hint`, `EmptyState`, `Table`, `NavBar`, `Sparkline`, `Select`, `Input`, `Checkbox`, `ApplyBadge`, `Modal`, `Toasts`, `LogConsole`, `RowGrid`/`RowsGrid`. Client composites (`ProfileCard`, `ConnectionHero`, `DnsSummary`, `UpdatePanel`, `PolicyStrip`, `RuleGroupList`, `PeerTable`, `DiagnosticLayer`) are page-level; `ProfileCard` has presentational stories (In use / Next connect / No server key — #351).

# Dependencies

- `src/IdNet.Client.Core/Web/ui/src/store.ts` — `PageName`, `PAGES`, hash parsing, page routing.
- `src/IdNet.Client.Core/Web/ui/src/App.tsx` — nav, page mounting, token gate, SSE.
- `@idnet/ui` — primitives, themes, Storybook.
- Existing APIs: `/api/profiles`, `/api/routing`, `/api/update`, `/api/domains`, `/api/access-rules`, `/api/port-forwards`, `/api/diag/*`.

# Examples

- Open Connection, import a config (the empty state's CTA or the ProfileCard's `Re-import config`) — it becomes the device's one profile; `#/profiles` bookmarks land on Connection.
- Open `#/dns`, reorder the forwarder chain, discard, then save; the Connection DNS summary reflects the stored mode.
- With an update offer, Connection shows `Update available — v…` with `check` + one `Install`; with no offer the always-visible panel says `Up to date` and offers `check` (plan [#183](https://github.com/idchrono/id-network/issues/183)); on an error state the panel shows the server wording verbatim + `check`; the demo switches states with `IDNET_UI_DEMO_UPDATES=available|up-to-date|error`.
- Traffic shows only `Traffic rules` and `DNS observation`; the Local subnets card remains below.

# Verification

- `npm run test --workspace @idnet/client-ui` — 58 files / 410 tests (2026-12-12).
- `npm run build --workspace @idnet/client-ui`, `npm run build-storybook`, `scripts/ui-build.sh` and `dotnet test tests/IdNet.Tests -c Release` are the release gates.


# Visual layer (plan #146)

The approved mock is implemented as a client stylesheet, `src/IdNet.Client.Core/Web/ui/src/control-center.css`, imported after `style.css`. It carries the mock's `page-head`, `hero2`, `metrics`, `route`, `card2`/`mini-card`, `segmented`, `policy-strip`, `devices-layout` and diagnostics classes, sourced from the mock's `mock.css`/`app.css` rather than layered ad-hoc rules.

Connection is composed from `ConnectionHero` (state/profile/action, the metric-tile row — Download, Upload, Ping, Overlay IP plus the Exit-ping tile `#hero-exit-ping`, which appears only while an exit RTT is measurable and hides entirely without a sample, plan [exit-node-ping #190](https://github.com/idchrono/id-network/issues/190); the kit `.metrics` grid is `auto-fit` so four or five tiles both stay balanced — chart + legend, route chain, diagnostics utility), `ConnectionSettings` (Transport, Exit node control, apply semantics, machine-wide footer), `ProfileCard` (the device's one profile — #351), `DnsSummary` and `UpdatePanel`. The old `StatusHero`/`ConnectBar`/`ConnectionCard` composition is no longer rendered. The hero's `#toggle` is the ONE primary-action contract since plan [#196](https://github.com/idchrono/id-network/issues/196): the exported `primaryToggle(st, { busy, none, switchName, error })` in `src/utils.ts` decides label/disabled/action — connected `Disconnect` / `Connect with <stored profile name>` (the #351 re-import-mid-session switch — `switchName` is the stored profile's name while the live session belongs to the former config), while a connect attempt is in flight an ACTIVE `Disconnect` aborting it (the same `POST /api/disconnect`; the attempt settles to a plain idle — no error skin, no toast), a disabled `Disconnecting…` while that teardown executes, idle `Retry now`/`Connect` — so a dead "Connecting…" button no longer exists; the abort stays clickable even with zero profiles. The Storybook composite "Connection — connecting (active Disconnect)" and the client demo switch `IDNET_UI_DEMO_CONNECTING=1` (whose disconnect answers 202 and rides `disconnecting…` → guard-lifted `idle`) are the review surface for the state. The profile card and the DNS summary use the mock card/chain geometry; Traffic has the page head, policy strip, sub-tabs and Local subnets; Devices keeps the paired page-head CTAs and two-column peer/rules layout. The hero's status line is the server-side `status` string printed **verbatim**, so a state the client already projects needs no SPA change — the leak-guard line, and since [#339](https://github.com/idchrono/id-network/issues/339) the control-link overlay `"control link lost — reconnecting (attempt N)…"` while a live session's control link is down, both reaching the hero through the existing `state` frame (see [desktop-client.md](../../clients/desktop-client.md#control-link-flap-on-the-card-spec-339)).

Visual evidence is regenerated with `node scripts/ui-visual-check.mjs` against the demo into `.tmp/docs/design/146-control-center/` (five views at 1440×1000 and 390×844 — the Profiles view is retired with #351) — task scratch under the ignored `.tmp/`, never committed. Known deviations: the app header/change token is out of scope, Traffic rule groups keep the existing table editors under the new shell, Devices keeps its table markup, and Diagnostics is captured empty.


# Page primitives (plan #146 follow-up)

The four remaining views are composed from Storybook primitives rather than page-specific mock classes: `Panel` (card head/body/footer), `SettingRow` (label + control + explanation), `SummaryStrip`/`SummaryTile`, `Disclosure`, `Stack`/`Split`, `RuleGroup`, and a fixed-width `Table` mode. Their visual rules live in `packages/ui/src/ui.css`; pages only supply content/ids. DNS uses `PageHeader`/`Panel`/`SettingRow`/`OrderedListEditor`/`InlineNotice`/`Disclosure`/`GridToolbar`; Traffic uses `PageHeader`/`SummaryStrip`/`Panel`/`Section`; Devices uses `PageHeader`/`Split`/`Stack`/`Section`/fixed `Table`; Diagnostics uses `PageHeader`/`SummaryStrip`/`Panel`/`ResultRow`. `PagePrimitives.stories.tsx` covers the new primitives in Storybook.

Traffic's App/Domain rule groups are composed from `RuleGroup`/`RuleMember` (chevron, section switch, title/meta, add, and member rows), not a table. Connection cards use `Panel`/`SettingRow`/`Split`/`Stack`; the retired page-specific `control-center.css` was replaced by a kit-owned `connection.css` for the remaining hero/metric/route visuals.


## Exit-role honesty (plan #181)

The exit-node ROLE (`--exit-node`, see [full tunnel](../exit-routing/full-tunnel.md#the-exit-node-role-is-a-process-fact-181)) is a process fact the SPA must never misrepresent — and the gate is **role-keyed, not OS-keyed**: everything hangs off `exitRoleActive(st)` = `st.exitNode === true` (`src/pages/connection/exitRole.ts`), with the banner text from `exitRoleBanner(st)` (names `--exit-node` and the restart-to-leave path, folds in `st.exitNat = {ok:false, reason}` verbatim).

- **Traffic (`RoutingPage`) and DNS (`DnsPage`)** — whole-page honesty via one `<fieldset className="role-gate" disabled={exitRole}>` each (`#routing-role-gate` wraps everything below the policy strip, `#dns-role-gate` even wraps the PageHeader actions); entries stay mounted and visible, controls disable natively (sub-tab buttons included). One `InlineNotice tone="warn" title="Exit node"` above each gate, rendering null role-off. `style.css` carries the single affordance rule `fieldset.role-gate:disabled { opacity: .72; }` (the house off-level; native `:disabled` styling only dimmed some controls — save buttons stayed bright).
- **Connection** — `ExitNodeSetting` returns null for every part (`picker`, `control`, `status`) under the role, and `ConnectionSettings` drops the whole "Exit node" `SettingRow`; the hero (`ConnectionHero`) renders `<Badge id="chip-mode" tone="accent">EXIT NODE</Badge>` while the role is on and **no mode chip at all** otherwise (idle included — `st.exitNode` is the process flag since #181; the `Full tunnel` half of the chip was retired by plan [#165](https://github.com/idchrono/id-network/issues/165)). `DnsSummary` reports the forced system mode ("System resolver — no forwarding" + the exit-role note) regardless of the stored `dnsMode`.
- **Demo** — `IDNET_UI_DEMO_EXITNODE=1` (clean NAT) / `=degraded` (failed NAT with a reason) switch the state frame (`exitNode` + `exitNat`); **Storybook** — `ClientComposites` gained "Exit role — Connection / Traffic (NAT degraded) / DNS" composites (`role` prop + `rolePatch`). Captures: the same five views with `UI_SHOT_SUFFIX=exitnode`. Tests: `exit-role-helper/-routing/-dns/-connection.test.tsx`.
