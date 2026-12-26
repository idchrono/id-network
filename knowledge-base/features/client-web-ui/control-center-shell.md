---
type: Feature
title: Client web UI control-center shell
description: 'The shared client SPA shell after #144: four first-level views (#351 retired the Profiles page — the device''s one profile renders as a static ProfileCard on Connection; #352 retired the DNS page — DNS egress is fixed; #358 retired the Local network card — the Traffic page is the rules table only; #361 re-identified the Devices page — id `devices`, a pure peer list, its access-rule and port-forward cards retired), the Connection control-center layout, an always-visible inline Updates panel with the desktop auto-update switch (#183), and the @idnet/ui primitives behind them.'
tags: [client, web-ui, react, storybook, design-system]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-26T17:05:00Z }
sources:
  - id: issue-602
    resource: https://github.com/idchrono/id-network/issues/602
    title: 'ui-visual-check-server --compare always reports a visible change on the join captures — the join page renders location.href, port included, and the two demo instances bind different ephemeral ports'
  - id: issue-567
    resource: https://github.com/idchrono/id-network/issues/567
    title: 'Client UI: demo captures have no baseline — make the "no visible change" criterion mechanically checkable across runs'
  - id: issue-456
    resource: https://github.com/idchrono/id-network/issues/456
    title: 'Client UI: the hero''s leak-guard badge, restore button and LAN-only route follow the error state, not the guard — key them on leakGuard'
  - id: issue-370
    resource: https://github.com/idchrono/id-network/issues/370
    title: 'Traffic rules: raise Linux per-app exit-node slots 8 → 15 and surface the slot limit — advisory band + runtime overflow banner'
  - id: issue-366
    resource: https://github.com/idchrono/id-network/issues/366
    title: 'Traffic rules: text mode — edit the routing table as grouped plain text'
  - id: issue-361
    resource: https://github.com/idchrono/id-network/issues/361
    title: 'Remove per-peer access rules and port forwards end-to-end — the Devices page becomes a pure peer list: the view id renamed firewall → devices (old #/firewall bookmarks land via LEGACY_PAGES), the Access rules + Port forwards cards and the row block/unblock toggle left'
  - id: issue-358
    resource: https://github.com/idchrono/id-network/issues/358
    title: 'Remove the Local network card from the Traffic page — the rules table inherits its next-connect signal'
  - id: issue-352
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: the DNS nav item + DnsPage/DnsCard/DnsSummary are gone (#/dns redirects to #/connection), the Local network card (spec #345) moved to the Traffic page below the rules table'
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
    title: App shell — four NAV items (#351, #352; #361 renamed the Devices item's id to `devices`), hash routing (the #/profiles and #/dns families redirect to Connection, #/firewall lands on Devices), page mounting, token gate
  - id: connection
    resource: src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx
    title: 'Connection composition — hero + primary action, settings left, Profile/Updates right (#352: the DNS summary left with the DNS page)'
  - id: profile-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/ProfileCard.tsx
    title: The device's ONE profile (#351) — static ProfileCard (name, host:port, In use / Next connect / server-key badges) + the #reimport-cfg door; replaces the retired ProfilesPage/ProfileSelect/ProfileModal
  - id: local-network-card-retired
    resource: src/IdNet.Client.Core/Web/ui/src/pages/RoutingPage.tsx
    title: 'Routing page composition — #358 retired the Local network card (spec #345, kept across #352): the page is the policy strip + banner + role-gated rules table, the ONE editor of the `ip → local` rows'
  - id: update-panel
    resource: src/IdNet.Client.Core/Web/ui/src/pages/updates/UpdatePanel.tsx
    title: Always-visible Updates panel (plan #183) — state line + check in every state, Install only while an offer stands
  - id: demo
    resource: src/IdNet.Client.Core/Web/ui/demo/plugin.ts
    title: dev-only fixture backend — /api/* routes and the IDNET_UI_DEMO_* state switches (IDNET_UI_DEMO_UPDATES since plan #183; IDNET_UI_DEMO_SLOTS since #370 — the Traffic rules slot-ceiling states)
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
| Connection | `connection` | `#/connection` | status hero + primary action, the device's ONE profile (static ProfileCard + `Re-import config` — #351), always-visible Updates panel |
| Traffic | `routing` | `#/routing` | the rules table ONLY — nothing below it (#353 retired its sub-tabs — the DNS-observation panel left with the capture surface; [#358](https://github.com/idchrono/id-network/issues/358) retired the **Local network** card, spec #345, that sat here: the LAN-bypass `ip → local` rows are edited in this ONE table); legacy routing sub-bookmarks (`#/routing/capture`, `#/routing/apps`, `#/routing/dns`) fall back to the table |
| Devices | `devices` | `#/devices` | the pure peer list — search + all/online chips + online-first sort, the peers table (name / overlay ip / status, the overlay ip cell copying on click); #361 renamed the view id from `firewall` (old `#/firewall` bookmarks land here via `LEGACY_PAGES`) and retired the Access rules + Port forwards cards and the row block/unblock toggle |
| Diagnostics | `diagnostics` | `#/diagnostics` | Checklist / Route trace (desktops only, [#300](https://github.com/idchrono/id-network/issues/300) — [route trace](../observability/route-trace.md)) / Statistics / Logs / Storage sub-tabs (`#/diagnostics/<sub>`) |

The Traffic id stays `routing` so old deep links keep working; the **Devices** id renamed `firewall` → `devices` with [#361](https://github.com/idchrono/id-network/issues/361) (the page is a pure peer list now — a `FirewallPage` with no firewall would mislead), and the retired `#/firewall` still parses onto it through `store.ts` `LEGACY_PAGES`, like the #351/#352 retired ids. The **DNS** view is retired with [#352](https://github.com/idchrono/id-network/issues/352) (DNS egress is fixed — [client DNS egress](../system-dns/client-dns-modes.md)): `#/dns` redirects to `#/connection`, and `#/updates` and `#/statistics` / `#/logs` keep their retired-bookmark redirects. The **Profiles** view is retired with [#351](https://github.com/idchrono/id-network/issues/351) (one profile per device): `#/profiles` redirects to `#/connection` (the whole `#/profiles/…` family too — `store.ts` `LEGACY_PAGES` plus the shell's Connection fallback for unparsed tails), and the profile renders as the static ProfileCard on Connection.

## Connection layout

- The status hero carries the primary Connect/Disconnect action and the exit target; `Run diagnostics` is a quiet utility next to the traffic route.
- Below the hero, two equal-width columns (stack below 900 px):
  - left: **Connection settings** (routing mode, transport, exit-target configuration);
  - right: **Profile** (the device's ONE profile — the static `ProfileCard` `#profile-card`: name, `host:port`, the In use / Next connect / server-key badges and the `#reimport-cfg` `Re-import config` button, the one door to a new config — #351), **Updates** (always visible since plan [#183](https://github.com/idchrono/id-network/issues/183) — a single state line + one `check` button (`#check-update` → `POST /api/update/check`); `Install` only while an offer stands; closing the panel, the desktop-only **auto-update** `ui/Switch` `#auto-update-switch` — POST `/api/update/settings` then a snapshot re-pull, disabled with a pinned hint while `autoUpdatePinned` stands). The **DNS** summary left with the DNS page (#352 — DNS egress is fixed, there is nothing to summarize).
- The panels all share the same width and do not stretch to the full page. There is no fixed bottom dock.

## Removed UI entry points

These entry points were intentionally removed from the SPA — the APIs/data/CLI remain, except the profile selection/rename/delete routes #351 retired outright and everything #361 retired outright:

- **Access rules** card and **Port forwards** card (Devices page, retired with [#361](https://github.com/idchrono/id-network/issues/361)): the per-peer allow/block rule layer and the mesh → LAN/loopback relay left end to end — the `/api/access-rules` and `/api/port-forwards` areas, the `access-rules` and `port-forwards` CLI commands, the file-backed stores and the engine enforcement went with the cards, and every port to every peer is open now (allow-all, no configurable exceptions); the peers table's row block/unblock toggle left with them (it was implemented as per-peer rules). The page is a pure peer list under the `devices` id (`#/devices`).

- **Profiles** page (`#/profiles`, retired with [#351](https://github.com/idchrono/id-network/issues/351) — one profile per device): the import/rename/delete management cards are gone; import stays as the one entry point (Connection's empty state + the ProfileCard's `Re-import config`), and the selection/rename/delete API routes are retired too (desktop 405 / Android 404). `#/profiles` redirects to `#/connection`.
- **DNS** page (`#/dns`, retired with [#352](https://github.com/idchrono/id-network/issues/352) — DNS egress is FIXED): the mode selector, the forwarder chain editor, the detected-System-DNS row and the Connection card's DNS summary are gone — there is no DNS UI any more, and `GET/PUT /api/routing` no longer carries the `dnsMode`/`dnsProviders`/`systemDns` slots (a PUT naming the first two is ignored without error). The page's **Local network** card (spec #345) moved to the Traffic page with it (#352) and was retired there by [#358](https://github.com/idchrono/id-network/issues/358) — see the next bullet. `#/dns` redirects to `#/connection`.
- **Local network** card (Traffic page, retired with [#358](https://github.com/idchrono/id-network/issues/358)): the focused editor over the routing table's leading `ip → local` rows (the LAN bypass — spec #345, kept across #352) is gone from the page; the LAN bypass itself stays fully functional — the rows are edited in the ONE rules table and via the CLI, and the table's save inherited the card's next-connect signal (a save whose effective `ip → local` row set moved raises reconnect-pending `subnets` — see [routing settings](../exit-routing/routing-settings.md#behavior)). The card's draft wiring is retired with it: the store's `draftDirty` registry, the `draft-dirty` action, `DraftDirtyKey`, `utils.ts` `isAnyRoutingDraftDirty` and the UnsavedDot local-networks branch — `isTrafficDirty` is the shell's dirty predicate alone and the dot names only "traffic rules".
- **Capture** sub-tab and the **DNS observation** panel — retired with [#353](https://github.com/idchrono/id-network/issues/353): the capture surface left end to end (`GET /api/domains` / `POST /api/domains/clear`, the `observeDns` flag, `rules observe` / `rules add-from-capture`, the captured-domains mirror), the Traffic page is the rules table only, and observation rides domain-row presence. The old `#/routing/<sub>` bookmarks (`capture`, `apps`, `dns`, `rules`) still parse and land on the table. (The Capture surface had shipped back as the Routing page's **DNS observation** sub-tab; plan [#283](https://github.com/idchrono/id-network/issues/283) folded the rules themselves into the one ordered routing table, and #353 retired the panel.)
- **Advertised LANs** card — fully removed by [#180](https://github.com/idchrono/id-network/issues/180) together with the feature itself (wire field, API key, routing rules).
- **Top peers by traffic** table on Statistics (the production tree already had none).
- The Connection nav `new` chip; update availability is represented by the inline Updates panel (always visible since plan [#183](https://github.com/idchrono/id-network/issues/183), its state line naming the state and its auto-update switch carrying the opt-in).

The header `change token` button is deliberately kept; a later pass will redesign it.

## Storybook primitives

New in `packages/ui/src/components/` with stories: `Switch`, `SegmentedControl`, `PageHeader`, `InlineNotice`, `OrderedListEditor`, `ResultRow`; `StatTile` gained the `hero` + `sub` variant. Reused kit primitives: `Section`, `SectionHead`, `Card`, `Button`, `Badge`, `Hint`, `EmptyState`, `Table`, `NavBar`, `Sparkline`, `Select`, `Input`, `Checkbox`, `ApplyBadge`, `Modal`, `Toasts`, `LogConsole`, `RowGrid`/`RowsGrid`. Client composites (`ProfileCard`, `ConnectionHero`, `UpdatePanel`, `PolicyStrip`, `RuleGroupList`, `PeerTable`, `DiagnosticLayer`) are page-level; `ProfileCard` has presentational stories (In use / Next connect / No server key — #351). `DnsSummary` left the composite set with the DNS page (#352); the Local network card left the Traffic composites with the page (#358 — `RulesTable`/`RulesEmpty` render `RoutingPage`, the rules table only; #366 added `RulesTextMode`, the same page rendered in text mode; #370 added `RulesSlotBand` / `RulesSlotOverflow` — the Traffic rules panel in its two slot-ceiling states, the draft-time advisory band and the live overflow banner + per-row marker, the demo switching them with `IDNET_UI_DEMO_SLOTS=band|overflow`).

# Dependencies

- `src/IdNet.Client.Core/Web/ui/src/store.ts` — `PageName`, `PAGES`, hash parsing, page routing.
- `src/IdNet.Client.Core/Web/ui/src/App.tsx` — nav, page mounting, token gate, SSE.
- `@idnet/ui` — primitives, themes, Storybook.
- Existing APIs: `/api/profiles`, `/api/routing`, `/api/update`, `/api/diag/*` (the `/api/domains` area left with the capture surface, #353; the `/api/access-rules` and `/api/port-forwards` areas left with the rule layer, #361).

# Examples

- Open Connection, import a config (the empty state's CTA or the ProfileCard's `Re-import config`) — it becomes the device's one profile; `#/profiles` bookmarks land on Connection.
- Open Traffic, add a LAN row in the rules table (`+ ip row` `#add-rule-ip` opens a fresh `local` row in the pinned Direct group), then save with the table's ONE Save (`#save-traffic-rules`) — while connected, a save whose EFFECTIVE `ip → local` row set moved raises the reconnect banner's "local subnets" reason (#358: the kernel carve-out freezes at connect; a reorder among the local rows moves none and stays silent); the draft raises the Traffic nav's unsaved dot ("unsaved traffic rules"). `#/dns` bookmarks land on Connection.
- With an update offer, Connection shows `Update available — v…` with `check` + one `Install`; with no offer the always-visible panel says `Up to date` and offers `check` (plan [#183](https://github.com/idchrono/id-network/issues/183)); on an error state the panel shows the server wording verbatim + `check`; the demo switches states with `IDNET_UI_DEMO_UPDATES=available|up-to-date|error`.
- Traffic shows the ONE rules table and nothing else — no sub-tabs since [#353](https://github.com/idchrono/id-network/issues/353), no Local network card below it since [#358](https://github.com/idchrono/id-network/issues/358); everything below the policy strip stays inside the exit-role gate.

# Verification

- `npm run test --workspace @idnet/client-ui` — 52 files / 423 tests (2026-12-18, after #370 added the slot-capacity panel suite).
- `npm run build --workspace @idnet/client-ui`, `npm run build-storybook`, `scripts/ui-build.sh` and `dotnet test tests/IdNet.Tests -c Release` are the release gates.


# Visual layer (plan #146)

The approved mock is implemented as a client stylesheet, `src/IdNet.Client.Core/Web/ui/src/control-center.css`, imported after `style.css`. It carries the mock's `page-head`, `hero2`, `metrics`, `route`, `card2`/`mini-card`, `segmented`, `policy-strip`, `devices-layout` and diagnostics classes, sourced from the mock's `mock.css`/`app.css` rather than layered ad-hoc rules.

Connection is composed from `ConnectionHero` (state/profile/action, the metric-tile row — Download, Upload, Ping, Overlay IP plus the Exit-ping tile `#hero-exit-ping`, which appears only while an exit RTT is measurable and hides entirely without a sample, plan [exit-node-ping #190](https://github.com/idchrono/id-network/issues/190); the kit `.metrics` grid is `auto-fit` so four or five tiles both stay balanced — chart + legend, route chain, diagnostics utility), `ConnectionSettings` (Leak guard, Transport, Exit node control, apply semantics, machine-wide footer), `ProfileCard` (the device's one profile — #351) and `UpdatePanel`. The old `StatusHero`/`ConnectBar`/`ConnectionCard` composition is no longer rendered, and `DnsSummary` left with the DNS page (#352). The hero's `#toggle` is the ONE primary-action contract since plan [#196](https://github.com/idchrono/id-network/issues/196): the exported `primaryToggle(st, { busy, none, switchName, error })` in `src/utils.ts` decides label/disabled/action — connected `Disconnect` / `Connect with <stored profile name>` (the #351 re-import-mid-session switch — `switchName` is the stored profile's name while the live session belongs to the former config), while a connect attempt is in flight an ACTIVE `Disconnect` aborting it (the same `POST /api/disconnect`; the attempt settles to a plain idle — no error skin, no toast), a disabled `Disconnecting…` while that teardown executes, idle `Retry now`/`Connect` — so a dead "Connecting…" button no longer exists; the abort stays clickable even with zero profiles. The Storybook composite "Connection — connecting (active Disconnect)" and the client demo switch `IDNET_UI_DEMO_CONNECTING=1` (whose disconnect answers 202 and rides `disconnecting…` → guard-lifted `idle`) are the review surface for the state. Since [#456](https://github.com/idchrono/id-network/issues/456) the hero's leak-guard trio keys on `st.leakGuard`, not on the error state: the "Leak guard active" badge shows whenever the guard stands off a live session, the ghost button follows the lost reading and is labelled by what it does ("Disconnect & restore internet" while the guard stands, a plain "Disconnect" on a guard-less host's error), and the route chain's LAN-only node follows the guard — so the blocked idle state reads as a lost connection ("Connection lost", "Retry now") and a guard-less host's exhausted-budget error shows neither badge nor restore promise, with the "Direct internet — not protected by the mesh" route. The composites "Connection — leak guard blocking (idle)" and "Connection — connection lost (no guard)" and the demo switches `IDNET_UI_DEMO_LOST=guard|plain` (the standing block with the host's projected status, resp. the guard-less error frame; an explicit Disconnect lifts `leakGuard` in both, like the host) are the review surface for those two states. The profile card uses the mock card geometry; Traffic has the page head, policy strip and the rules table (no sub-tabs since #353; the Local network card below the table left with #358); Devices is a single `Section` — the paired page-head CTAs and the two-column peer/rules layout left with the Access rules + Port forwards cards (#361), the page is the page head + the peer toolbar + the table. The hero's status line is the server-side `status` string printed **verbatim**, so a state the client already projects needs no SPA change — the leak-guard line, and since [#339](https://github.com/idchrono/id-network/issues/339) the control-link overlay `"control link lost — reconnecting (attempt N)…"` while a live session's control link is down, both reaching the hero through the existing `state` frame (see [desktop-client.md](../../clients/desktop-client.md#control-link-flap-on-the-card-spec-339)).

Visual evidence is regenerated with `node scripts/ui-visual-check.mjs` against the demo into `.tmp/docs/design/146-control-center/` (four views at 1440×1000 and 390×844 — Profiles retired with #351, DNS retired with #352; a fifth opt-in view, `UI_VIEWS=routing-text`, captures the Traffic rules panel in TEXT mode — #366: it seeds the `idnet.client.rulesTextMode` localStorage pick before the app boots) — task scratch under the ignored `.tmp/`, never committed. Since [#567](https://github.com/idchrono/id-network/issues/567) a "no visible change" acceptance criterion is checked **mechanically**, not by eye: `node scripts/ui-visual-check.mjs --compare origin/develop` serves the current tree's demo AND the ref's own demo — a throwaway worktree under `.tmp/ui-compare/`, `npm ci`'d, both with the clock frozen (the demo's live stats are a function of the seconds since the plugin started, so two instances never render the same pixels; the freeze is a runtime preload, no fixture change) and since [#602](https://github.com/idchrono/id-network/issues/602) served **one at a time on ONE port** (the shared machinery's ephemeral port for the current tree's demo is reused by the ref's demo with `--strictPort`, so pages that render `location.href` — the server's join captures — show the same URL on both sides instead of differing on the port digit on every pass) — captures both and pixel-diffs them: exit 0 prints `no visible change: N/N captures identical to <ref>`, exit 1 names every differing capture, exit 2 is a mechanism error (never a UI verdict). The mode ignores `UI_DEMO_URL` and keeps its captures under the run dir; the shared machinery lives in `scripts/ui-compare.mjs` (dependency-free PNG decode of all five filters + pixel diff; `UI_COMPARE_TOLERANCE` relaxes the per-channel delta, `UI_SHOT_OUT` redirects a capture pass), hermetically tested by `scripts/tests/ui-compare.test.sh`. Known deviations: the app header/change token is out of scope, Traffic rule groups keep the existing table editors under the new shell, Devices keeps its table markup, and Diagnostics is captured empty.


# Page primitives (plan #146 follow-up)

The three remaining views (Traffic / Devices / Diagnostics — the DNS view left with #352) are composed from Storybook primitives rather than page-specific mock classes: `Panel` (card head/body/footer), `SettingRow` (label + control + explanation), `SummaryStrip`/`SummaryTile`, `Disclosure`, `Stack`/`Split`, `RuleGroup`, and a fixed-width `Table` mode. Their visual rules live in `packages/ui/src/ui.css`; pages only supply content/ids. Traffic uses `PageHeader`/`SummaryStrip`/`Panel`/`Section` (its rules panel hosts the ONE rules table; the `OrderedListEditor`-based Local network card that shared it left with #358); Devices uses `PageHeader`/`Section`/fixed `Table` (the `Split`/`Stack` pair that wrapped the peer + rules columns left with the Access rules + Port forwards cards, #361); Diagnostics uses `PageHeader`/`SummaryStrip`/`Panel`/`ResultRow`. `PagePrimitives.stories.tsx` covers the new primitives in Storybook.

Traffic's App/Domain rule groups are composed from `RuleGroup`/`RuleMember` (chevron, section switch, title/meta, add, and member rows), not a table. Connection cards use `Panel`/`SettingRow`/`Split`/`Stack`; the retired page-specific `control-center.css` was replaced by a kit-owned `connection.css` for the remaining hero/metric/route visuals.


## Exit-role honesty (plan #181)

The exit-node ROLE (`--exit-node`, see [full tunnel](../exit-routing/full-tunnel.md#the-exit-node-role-is-a-process-fact-181)) is a process fact the SPA must never misrepresent — and the gate is **role-keyed, not OS-keyed**: everything hangs off `exitRoleActive(st)` = `st.exitNode === true` (`src/pages/connection/exitRole.ts`), with the banner text from `exitRoleBanner(st)` (names `--exit-node` and the restart-to-leave path, folds in `st.exitNat = {ok:false, reason}` verbatim).

- **Traffic (`RoutingPage`)** — whole-page honesty via one `<fieldset className="role-gate" disabled={exitRole}>` (`#routing-role-gate` wraps everything below the policy strip — the rules table; the Local network card that joined it since #352 left with #358); entries stay mounted and visible, controls disable natively. One `InlineNotice tone="warn" title="Exit node"` above the gate, rendering null role-off. `style.css` carries the single affordance rule `fieldset.role-gate:disabled { opacity: .72; }` (the house off-level; native `:disabled` styling only dimmed some controls — save buttons stayed bright).
- **Connection** — `ExitNodeSetting` returns null for every part (`picker`, `control`, `status`) under the role, and `ConnectionSettings` drops the whole "Exit node" `SettingRow`; the hero (`ConnectionHero`) renders `<Badge id="chip-mode" tone="accent">EXIT NODE</Badge>` while the role is on and **no mode chip at all** otherwise (idle included — `st.exitNode` is the process flag since #181; the `Full tunnel` half of the chip was retired by plan [#165](https://github.com/idchrono/id-network/issues/165)).
- **Demo** — `IDNET_UI_DEMO_EXITNODE=1` (clean NAT) / `=degraded` (failed NAT with a reason) switch the state frame (`exitNode` + `exitNat`); **Storybook** — `ClientComposites` carries the "Exit role — Connection / Traffic (NAT degraded)" composites (`role` prop + `rolePatch`; the DNS composite left with the page, #352). Captures: the same four views with `UI_SHOT_SUFFIX=exitnode`. Tests: `exit-role-helper/-routing/-connection.test.tsx` (the `exit-role-dns` suite left with the DNS page).
