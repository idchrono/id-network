---
type: Domain
title: Exit-node domain routing (per-domain gateway choice)
description: 'Domain rows in the one ordered routing table steer full-tunnel egress to different exit nodes by destination domain, decided after app rows and before the unmatched-traffic default; hot-reloaded, fed by DNS observation.'
tags: [client, tunnel, dns, gateway]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-25T03:55:03Z }
sources:
  - id: spec-446
    resource: https://github.com/idchrono/id-network/issues/446
    title: 'Client: a DNS answer recorded while the sweeper drops the same IP is lost — Record re-checks the live list, removal is value-conditional'
  - id: issue-368-traffic-rules-bands
    resource: https://github.com/idchrono/id-network/issues/368
    title: 'Traffic rules: group exit-node and block rows into labeled bands, like Direct'
  - id: issue-366-text-mode
    resource: https://github.com/idchrono/id-network/issues/366
    title: 'Traffic rules: text mode — edit the routing table as grouped plain text'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — every non-exit session has a forwarding resolver with an always-armed redirect; the system-mode inert reason is engine-internal now'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: "Server: restore the always-on embedded exit node — the server's built-in exit can be a domain row's gateway once approved, alongside external exit-role clients"
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the macOS observation path that feeds these rows, proven through the system resolver and restored after the session'
  - id: spec-283
    resource: https://github.com/idchrono/id-network/issues/283
    title: 'Routing policy: one ordered rule table — domain/app/ip rows, first match wins, replaces per-gateway sections, off-switches and the filter'
  - id: spec-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: "macOS DNS redirection moved off /etc/pf.conf into a runtime anchor (retired for observation by #322) — documented here because this page names the per-platform redirect"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
  - id: policy
    resource: src/IdNet.Core/Mesh/RoutePolicy.cs
    title: The shared compiled table — Matches/Effective/Plan/Set, the query kinds, ObservesDns, the fingerprint
  - id: pick
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: The ONE pick walk fed by Options.RouteFor (row decisions, then the Default)
  - id: map
    resource: src/IdNet.Client.Core/Tunnel/IpDomainMap.cs
    title: Per-session IP→domain observation map (TTL-bounded; #446 — Record writes only into the list still mapped for the IP, empty-list removal is value-conditional on the inspected list)
  - id: ui-editor
    resource: src/IdNet.Client.Core/Web/ui/src/pages/routing/TrafficRulesPanel.tsx
    title: The one ordered table editor — rows in labeled bands (the pinned Direct band, one band per contiguous exit-node run, a Block band — #368), the Default picker, the check box, the table|text toggle with its text-mode editor (#366)
  - id: routing-api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing (rules wholesale replace + default tri-state) + POST /api/routing/check
  - id: cli
    resource: src/IdNet.Client.Core/Cli/RulesCommand.cs
    title: the rules CLI
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Session wiring, DNS-plumbing desired state, hot-swap re-apply
  - id: plan-74-dedupe-hints
    resource: https://github.com/idchrono/id-network/issues/74
    title: "Glossary sweep, one page-level inert banner, all-draft unsaved guard, capture export, Statistics sparkline dedup"
---

# Purpose

With several gateways in the mesh (e.g. an RU node and a EU node), let one client leave through different exit-nodes by destination domain — `*.ru` out the RU node, everything else out a persisted target. The gateways are external exit-role clients and, since [#334](https://github.com/idchrono/id-network/issues/334), the server's built-in exit once its `server` record is approved (with no gateway effective, row-matched traffic finds no node and falls to the leak guard) — rows steer between the available exits like any pair. Settings are machine-local ([routing.json](routing-settings.md)), editable from the web UI table or the `rules` CLI, and hot-reloaded into live sessions without reconnect.

Since plan [one-routing-table #283](https://github.com/idchrono/id-network/issues/283) this is not a separate feature surface but the `domain` rows of **the one ordered routing table** — the same table also carries `app` rows (per-app egress) and `ip` rows (CIDR-local or CIDR-block), the LAN bypass, the refusals the internet filter used to be, and the `Default` for unmatched traffic. This page keeps the concept (how a domain reaches a chosen gateway) and the DNS-observation engine underneath it; the per-gateway sections, their switches and the separate app tables are retired history.

Rows apply inside the **Full tunnel** [connection shape](full-tunnel.md) — the only one a desktop client connects with: every session that is not an exit-node session applies the table, DNS observation and — where the platform routes per destination — the [local exit](local-exit-node.md) router. In the [rule order](full-tunnel.md#the-rule-order-in-full-tunnel) the table IS the order: rows top-to-bottom, first enabled match wins, with app rows deciding by flow identity before domain/ip rows decide by destination; traffic no row claims goes to the `Default` — missing = auto (the first available exit-node, TUN-default), a node id = TUN-default via that node, `local` = this device's own internet (LOCAL-default), `block` = refuse.

# Verification indicators

The DNS-observation panel left with the capture surface ([#353](https://github.com/idchrono/id-network/issues/353)) — the pipeline's truth now lives in the 1 Hz stats frame (`StatsSnapshot.Dns` ← `Engine.DnsStatus`), the doctor's `system-dns-path` check ([diagnostics](../observability/diagnostics-doctor.md)) and the Route trace's observation facts ([route trace](../observability/route-trace.md)):

- **`observationActive: true`** — forwarding resolver up AND system DNS redirected through it (`IDNETDNS` chain installed, the install-time proof seen): answers are being observed.
- **`observationActive: false` with an `ObservationInertReason`** — `routing rules inert — <reason>`: the table wants observation but nothing observes (the same words the once-per-apply log line quotes); see the inert paragraph below. The doctor fails with it, the trace adds its problem.
- **zone-only** — no enabled domain row asks for observation: deliberately off, no reason recorded, the doctor skips.

The frame also carries the counters (`forwarded / failed / mapped names`, and `capturedDomainCount` — the observed-name count #353 kept on the wire while retiring the list surface) and, from `IpDomainMap.Recent`/`LiveNameCount`, the newest-first ring of the last observations (`domain → ip`). The smoking-gun check is unchanged in spirit: open a site a domain row claims — its name shows up in the map's ring / the Route trace's `observedDomains` within seconds, and the table's own **test box** answers `row #N → <gateway>` for it; per-gateway bytes are visible on the Connection page.

# Turning it on and off: the session shape

Every desktop connection is full tunnel, so the table needs no mode switch to apply — the engine's per-session `RulesApply` gate (`!ExitNode`) is true in every non-exit-node session, at the next connect. An exit-node session is the only one that ignores the stored table and default: the gate is false there, so the MeshNode gets no `RouteFor` hook, nothing is observed, and no local-exit router runs ([full tunnel](full-tunnel.md#engine-gating)).

> **Per-row switches, not section switches.** A row applies unless its own `Enabled` flag is off — kept, listed, editable, simply not compiled. There is no section or gateway switch anymore ([routing.json](routing-settings.md)).

# How it works

The mesh carries only IPs; domains enter through **client-side DNS observation**, which rides the table itself — one enabled `domain` row IS the wish (#353 retired the observe flag that used to opt in with zero rows):

1. **Pick path (the row steps exist only in a Full-tunnel, non-exit-node session).** `MeshNode.PickExitPeer(destinationIp, flow)` runs ONE walk fed by `Options.RouteFor` — a `RouteQuery` (destination IP, the flow's app id where the host can name one, the IP's observed domains) answered by `RoutePolicy` with row decisions in table order, then the `Default` decision. A `gateway` decision must name a *currently advertised* exit node; an offline or unknown node falls through to the next decision, so a row whose gateway left never blackholes its traffic. `local` is "this device" — the TUN path leaves via the platform, the kernel half is the leading local run ([local exit node](local-exit-node.md)); `block` refuses the flow. App identity enters the same walk: the query carries the flow's app (Linux cgroup v2 by the SNAT source-port slot, Android 10+ owner-uid; mesh-space and DNS-packet flows never carry one), and app rows precede domain rows in the table by the operator's order — the order IS the precedence. Name-resolution traffic sets `RouteQuery.IsNameResolution` so domain rows (which need observations) never steer the resolver itself.
2. **Policy.** `RoutePolicy` holds the compiled rows (case-insensitive, culture-invariant regexes for domains) in file order plus the `Default`. `Matches(query)` answers only rows (first match first; an IP mapped from several CDN names contributes every claimed row in order); `Effective(query)` appends the Default decision (row-less, `RowIndex` null) — the pick walk uses it, the kernel prefix uses `Plan()` (leading local run + observation wish + fingerprint), the UI check endpoint uses both. An empty policy with no default expresses no opinion: routing is byte-identical to pre-feature behavior. Rejected rows never reach the compiled snapshot (writes validate; loads drop bad rows with one Warn).
3. **Observation (while the policy WISHES it, in a Full-tunnel session only).** The wish is `RoutePolicy.ObservesDns` = ≥1 enabled `domain` row (#353 retired the observe flag that could wish with zero rows — the [domain capture mode](domain-capture-mode.md) feature is gone; the policy keeps the parameter, the store simply never passes a second wish), and the session must satisfy `RulesApply` (exit-node sessions never observe, `DnsStatus.ObservationActive` stays false). When wished, observation comes from the local resolver's forwarder answers (either transport, plan [#135](https://github.com/idchrono/id-network/issues/135)): since [#352](https://github.com/idchrono/id-network/issues/352) every non-exit session HAS a forwarding resolver (DNS egress is fixed — [client DNS egress](../system-dns/client-dns-modes.md); `DnsServer.ForwardMode.Doh` — its A answers feed an `IpDomainMap`, TTL-clamped entries, lazy expiry), and the platform installs the [redirection](../system-dns/dns-redirect.md) — always armed for a forwarding session — so system DNS actually flows through it (on Android there is no redirect to install — since [#160](https://github.com/idchrono/id-network/issues/160) its in-tunnel `TunDnsResponder` feeds the same map). The redirect must also be **proven**, not merely installed (#312): macOS proves it with a fresh name resolved through the OS's own resolver at install (#322 — the resolver holds loopback:53 and the active network service's DNS points at it), and an unproven redirect degrades the session — nothing is observed. An engine-internal `system` session (the exit-role force, a degrade target — since #352 no user-reachable path picks it) is forced zone-only — nothing is observed; an exit-node session records **no** inert reason (no rule applies to its own traffic), which is why the doctor skips its `system-dns-path` check instead of calling it inert. Observation is **forwarder-fed only**. When the wish goes false (last enabled domain row removed), the redirection comes down in place — no reconnect.
    - The DoH resolver's forward path is unchanged: queries are handled concurrently (bounded at 32) so a slow provider never starves instant local zone answers, and there is no plain-UDP fallback — a provider outage is SERVFAIL for foreign names while zone answers keep flowing.
    - On Windows an interface's DNS server list has NO per-server port — apps always ask `<server>:53` — so while the adapter-DNS override is live this resolver binds loopback **port 53**, at the address its bind-fallback chain could actually hold (plain `127.0.0.1:53` → `SO_REUSEADDR` coexistence → a `127.0.0.54..58` marker alias; never `127.0.0.53`, Win11's dnscache stub), and the override points EVERY up DNS-carrying adapter at exactly that address — the Windows DNS Client queries all adapters' lists in parallel, so anything less lets answers race past the map ([win-dns-override](../system-dns/win-dns-override.md)).
    - **Inert rows say so**: when the table is active but an apply ends without observation — a resolver that could not bind, redirection not installed after its retries, a redirection the install-time proof never confirmed (the reason then reads `the system DNS redirection is not proven: <layer>`), or an engine-internal `system` session (reason `DNS mode 'system' — this machine's lookups are not forwarded or observed` — since [#352](https://github.com/idchrono/id-network/issues/352) no user-reachable path lands there: every non-exit session connects forwarding, a degrade names its failing layer instead, an exit-node session records no reason; the wording stays pinned because the engine's matrix still carries the state and the tests drive it directly) — the Engine logs `routing rules inert: DNS observation not running (<reason>) — per-domain rows cannot match` once per apply and `DnsObservationStatus` carries `ObservationActive` + `ObservationInertReason` through the stats frame / `/api/state` to the doctor's `system-dns-path` verdict and the Route trace's observation facts. A table with no enabled domain row never warns — zone-only is its intended state.
4. **Hot reload.** The store's file watcher swaps the rows into the shared `RoutePolicy` (`Set`, fingerprint no-op inside); the TUN path reads it per packet, and crossing the "observation wished" boundary re-applies the live session's DNS plumbing (fingerprint comparison makes equivalent re-saves silent). `RoutePolicy.Changed` drives the re-apply; a session without `RulesApply` (an exit-node one) never subscribes.

**The observation map never loses an answer to a race (#446).** The map's two removers — the 60 s `Sweep()` and `LiveIps()`, which the [local exit](local-exit-node.md) router runs after every DNS answer — drop an IP whose list went empty, under that list's lock; short-TTL CDN names re-resolve right at expiry, when their list is about to empty. `Record` therefore re-checks under the list's lock that its list is still the one mapped for the IP (fetching the mapped list again when a remover dropped it in between), and a removal drops only the exact empty list the caller inspected — value-conditional, never whatever happens to be mapped at that moment. The guarantee the verification indicators above already assume: every observed answer steers for its (clamped) TTL, even when the name re-resolves at the very moment its list is dropped. Pinned by `IpDomainMapTests.Record_Racing_A_Sweep_Of_The_Same_Ip_Keeps_The_New_Name`, `.Record_Racing_LiveIps_Of_The_Same_Ip_Keeps_The_New_Name` and `.A_Remover_Of_The_Older_List_Never_Removes_The_Newer_List_Mapped_For_The_Same_Ip` (the first two fail on the pre-#446 code, where the answer lands in the list the remover just dropped).

# Interface

- Config: `~/.config/idnet/routing.json` → `"Rules": [{ "Id", "Kind": "app|domain|ip", "Match", "Action": "gateway|local|block", "NodeId?", "Enabled"? }]` + `"Default"` — the whole shape and its laws in [routing settings](routing-settings.md). The old `"ExitNodes"` / `"DomainRulesEnabled"` containers and the `"ObserveDns"` flag (#353) are retired keys.
- CLI: `idnet-client-linux rules list | add <app|domain|ip> <match> <local|block|gateway[:node]> [--before ruleId] | move <ruleId> up|down|before <targetId> | enable|disable|remove <ruleId> | default <nodeId>|local|block|clear | test [--app id] [--domain name] [--ip addr]` (~/.config/idnet/routing.json, hot-reloaded; rows apply in every full-tunnel session, which is every non-exit-node connection). `list` prints the table with a `→` verdict per row and the Default line; `test` runs the same dry run as the web UI ([routing settings](routing-settings.md#behavior)).
- Web UI: Routing page (bare `#/routing` — no sub-tabs since #353) — ONE table (`TrafficRulesPanel`), rows in match order rendered as labeled bands (#368) — the pinned **Direct** band for the leading `local` rows, one band per contiguous exit-node run (titled with the node's name, its id's short form while offline/unknown, "Exit node" while none is picked) and a **Block** band — display-only: `sectionize` derives the bands at render time and the flat order stays the match priority — per-row kind/match/action/node/editors, move + delete actions (the move pair crosses band boundaries — only the whole-table ends and the Direct boundary block it), a per-row enabled switch, the toolbar (the table|text toggle `#rules-mode` leads it — #366; in table mode the `+ app row` / `+ domain row` / `+ ip row` buttons and the Default picker, in text mode a textarea with per-line errors edits the same table as grouped plain text — [routing settings](routing-settings.md)), the test box (`row #N → …`), and one Save / discard bar. The dry run paints per-row `rule #N` errors as advisories without blocking Save. A platform refusal (e.g. `app → block` where flows carry no app identity) answers 400 and is shown on the row.
- Core hooks: `MeshNode.Options.RouteFor = Func<RouteQuery, IReadOnlyList<RouteDecision>>?` — ONE hook, handed over only in `RulesApply` sessions (full tunnel, not exit-node); Engine wires it to the shared `RoutePolicy.Matches` + Default. Null (exit-node sessions) keeps the plain selection order. The Connection-page pick writes the table `Default` and is FROZEN at connect as the session's target (#347 — `Session.ConnectTarget`, replayed to the node tail's `RouteDefault`; the runtime `SetPreferredGateway` override is gone) ([full tunnel](full-tunnel.md#engine-gating)).

# Dependencies & scope

- An exit-node session ignores this feature for its own flows: the stored default, rows and the observation wish never apply there — no carve-in routes and no observation — and it keeps its resolver zone-only with no redirection. The Routing page keeps every control enabled there too (its inert state is the Android-only `#routing-inert` case).
- Android cannot apply domain or ip rows (VpnService bakes routes at `Establish()`, so `LocalExitUnsupported` is set): the Routing page stays editable and the `#routing-inert` banner says those rows are kept, not applied, while app rows still steer the tunnel. Its Full tunnel applies the app half — tunnel membership by app rows and, on Android 10+, each app row's own node ([full tunnel](full-tunnel.md#per-platform)). DNS *observation* itself exists on Android since [#160](https://github.com/idchrono/id-network/issues/160) (the on-fd responder feeds the `IpDomainMap`) — what remains impossible is this ROUTING half: a domain row cannot steer a phone's traffic to a chosen gateway without the per-destination routing a baked VpnService interface cannot offer.
- The DNS redirection is on **all three desktop platforms** (plan desktop-platform-parity): Linux via the iptables IDNETDNS chain ([dns-redirect](../system-dns/dns-redirect.md)), macOS by pointing the ACTIVE network service's DNS at the session resolver bound on loopback:53 — snapshot/restore of the previous servers in `dns-override.json`, re-applied on network changes, proven through the system resolver ([macOS override](../system-dns/pf-dns-redirect.md); the pf `rdr` it replaced is retired) — and Windows by pointing EVERY up DNS-carrying adapter's server list at the resolver's actual loopback address (documented powershell cmdlet, :53 bind-fallback chain with a 127.0.0.5x marker alias) with exact per-adapter snapshot/restore + state-file crash recovery, no kernel-mode code ([win-dns-override](../system-dns/win-dns-override.md)). A platform that cannot redirect refuses by name (`SetupDnsRedirect` throws) — its persisted *default* still applies, and settings/UI/CLI are shared across all three platforms.
- No protocol or server changes: gateways are ordinary advertised exit nodes.
- The `local` sentinel — "this machine's own internet" — is an action on any row, not a gateway; its per-destination kernel routing is a separate feature built on this one's map + policy ([local exit node](local-exit-node.md)).
