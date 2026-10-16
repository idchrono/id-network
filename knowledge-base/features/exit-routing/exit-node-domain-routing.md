---
type: Domain
title: Exit-node domain routing (per-domain exit rules)
description: Steer full-tunnel egress to different gateways by destination domain — user regex rules plus a persisted default, hot-reloaded without reconnect.
tags: [client, tunnel, dns, gateway]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-16T12:00:00Z }
sources:
  - id: system-dns-plan
    resource: plans/features/client-dns-system-mode.md
    title: Feature plan (DNS mode system — one more inert reason)
  - id: plan
    resource: plans/archive/features/exit-node-domain-rules.md
    title: Feature plan (v1 scope + acceptance criteria)
  - id: win-plan
    resource: plans/bugs/windows-exit-rules-dns-observation.md
    title: Bug plan (Windows observation restored — multi-adapter override, DHCP capture, :53 bind chain, inert diagnostics)
  - id: override-plan
    resource: plans/archive/features/rules-override-gateway-pick.md
    title: Rules take precedence over the Connection-page pick
  - id: capture-plan
    resource: plans/archive/features/exit-node-domain-capture.md
    title: Domain capture mode feature plan
  - id: policy
    resource: src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs
    title: Compiled shared policy + candidate ordering
  - id: map
    resource: src/IdNet.Client.Core/Tunnel/IpDomainMap.cs
    title: Per-session IP→domain observation map (TTL-bounded)
  - id: pick
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: PickExitPeer candidate walk + Options.GatewayCandidatesFor hook
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Session wiring, DNS-plumbing desired state, hot-swap re-apply
---

# Purpose

With several gateways in the mesh (e.g. an RU node and a EU node), let one full-tunnel client leave through different exit-nodes by destination domain — `*.ru` out the RU node, everything else out a persisted default. The mesh always has at least one gateway (the server's embedded exit node), and external exit-role clients join as additional candidates — rules steer between the built-in exit and any external one like any other pair. Settings are machine-local ([routing.json](routing-settings.md)), editable from web UI or CLI (`exit-rules …`), and hot-reloaded into live sessions without reconnect.

# Verification indicators

The Routing page shows a live "DNS observation" panel (refreshed on the 1 Hz stats frame, `StatsSnapshot.Dns` ← `Engine.DnsStatus`) so you can see the pipeline actually working:

- **green** — forwarding resolver up AND system DNS redirected through it (`IDNETDNS` chain installed): answers are being captured.
- **amber** — resolver forwards but nothing is sent to it (the redirection step failed) — the half that fails silently; check the log for the install line.
- **amber with the engine's own reason** — `exit-rules inert — <reason>`: ≥1 rule wants observation but nothing observes (`observationInertReason`, the same words the once-per-apply log line quotes — plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md)); see the inert paragraph below.
- **gray** — zone-only mode: observation deliberately off because neither rules nor the observe flag ask for it.

Plus counters (`forwarded / failed / mapped names`, upstreams asked, and `captured domains N` while [capture mode](domain-capture-mode.md) is on), a newest-first ring of the last 10 observations (`domain → ip · Ns ago`) from `IpDomainMap.Recent`/`LiveNameCount`. The smoking-gun check: open a site matching a rule — its name appears in that list within seconds, and traffic for it leaves via the rule's gateway (per-gateway bytes are already visible on the Connection page).

# Master switch

One checkbox (web UI) / `exit-rules enable|disable` (CLI) toggles the whole feature, persisted as top-level `"ExitRulesEnabled"` in routing.json. **Off keeps stored rules/default but ignores them**: the shared policy is emptied (`RuleCount == 0`, no candidates), so both the pick path and DNS observation fall back to legacy behavior with zero engine changes; re-enabling restores exactly what was stored. A missing key reads as ON (pre-toggle files keep working). Editing rules while disabled does NOT activate it — the switch is the only way in.

# How it works

The mesh only ever sees IPs; domains enter through **client-side DNS observation**, which is opt-in per machine:

1. **Pick path (always on).** `MeshNode.PickExitPeer(destinationIp)` walks, in order: gateways of the rules matching that IP's observed domains (file order) → an advertised LAN subnet containing that IP — longest prefix wins ([LAN access through an exit node](lan-subnet-access.md)) → preferred gateway (the Connection-page selection) → policy candidates (rules again, then the default) → anchored/first available gateway. **Matched rules outrank the selection** ([plan](../../../plans/archive/features/rules-override-gateway-pick.md)): the selection is the fallback for traffic no rule matches, exactly like the persisted default. A candidate must be a *currently advertised* exit node; dead gateways fall through to the next candidate, then the default — a rule whose gateway left never blackholes its domains.
2. **Policy.** `ExitRoutingPolicy` holds precompiled regexes (case-insensitive, culture-invariant) in file order plus the default. For one IP mapped from several names (CDN/shared addresses), every matching rule contributes its gateway in file order — first is tried first; the default trails all of them. An empty policy expresses no opinion: routing is byte-identical to pre-feature behavior. Named **rule groups** (`ExitNodeGroup`) are organizational only: a group's `Name` never enters compilation or candidate ordering (the fingerprint ignores it), so grouping/reordering members within their block changes nothing at pick time — the flat file order remains the single source of priority truth.
3. **Observation (while the policy WISHES it).** The wish is `≥1 rule OR observe-flag` under a master switch ON ([domain capture mode](domain-capture-mode.md) added the flag, so zero-rule machines can observe too). When wished, the Engine's local resolver switches from zone-only to a *forwarding* resolver on `127.0.0.1:<port>` asking this host's own captured upstreams (`SystemNameservers.Capture`: /etc/resolv.conf on Linux + macOS; on Windows the deduped UNION of every up DNS-carrying adapter's effective servers — static OR DHCP-assigned, default-route adapter first — IPv4, once per session) through the marked socket; its A answers feed an `IpDomainMap` (TTL-clamped entries, lazy expiry). The platform installs the [IDNETDNS redirection](../system-dns/dns-redirect.md) so system DNS actually flows through it — with a non-loopback escape rule whenever the upstreams are the OS's own stub resolver, or that daemon loops into us and can never reach real DNS. When the wish goes false (last rule removed AND flag off), both come down in place — no reconnect; observe-only sessions additionally record every answer into the capture registry for later bulk rule creation.
    - The receive loop handles queries **concurrently** (bounded at 32) so one slow forward never starves instant local zone answers; each direct-mode forward uses its OWN marked UDP socket, so concurrent forwards can't steal each other's responses off a shared receive queue.
    - On macOS there is no SO_MARK to exclude our own upstream sockets by — the pf rule excludes them by SENDER instead: every forward goes out from the dedicated loopback source `127.0.0.2` (`DnsServer.UpstreamSource`, passed as `upstreamBind`), which apps never use ([pf form](../system-dns/pf-dns-redirect.md)).
    - On Windows an interface's DNS server list has NO per-server port — apps always ask `<server>:53` — so while the adapter-DNS override is live this resolver binds loopback **port 53** instead of its usual one, at the address its bind-fallback chain could actually hold (plain `127.0.0.1:53` → `SO_REUSEADDR` coexistence → a `127.0.0.54..58` marker alias; never `127.0.0.53`, Win11's dnscache stub), and the override points EVERY up DNS-carrying adapter at exactly that address — the Windows DNS Client queries all adapters' lists in parallel, so anything less lets answers race past the map ([win-dns-override](../system-dns/win-dns-override.md)). Windows parity requirements once open (DHCP-assigned upstreams unreadable, hosts without `InterfaceIdx` unmappable, single-adapter override, a squatted :53 killing observation silently) are all met by plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md).
    - Windows risk kept as documentation, not code (plan exclusion): in `gateway` mode the forwarding resolver's upstream `:53` sockets are NOT exempt from the `/1` split (no SO_MARK exists) — those queries ride the core's :53 steering to the selected exit gateway, so observation completes (answers match transaction ids) but resolution then depends on the gateway's DNS service. `direct-doh`, the default, has no UDP upstreams and sidesteps this.
    - **Inert rules say so** (plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md)): when ≥1 rule is active but an apply ends without observation — no upstreams captured (zone-only), a resolver that could not bind, redirection not installed after its retries, or the client DNS mode `system` (reason `DNS mode 'system' — this machine's lookups are not forwarded or observed`: the user switched DNS forwarding off, so observation is forced off by design — plan [client-dns-system-mode](../../../plans/features/client-dns-system-mode.md), [client DNS modes](../system-dns/client-dns-modes.md)) — the Engine logs `exit-rules inert: DNS observation not running (<reason>) — per-domain rules cannot match` once per apply (a retry storm or degrade re-run never duplicates it) and `DnsObservationStatus` carries `ObservationActive` + `ObservationInertReason` through the stats frame / `/api/state` to the amber panel label above. Observe-only capture (zero rules) never warns — zone-only is its intended state. Field playbook: troubleshooting skill FM9.
4. **Hot reload.** The store's file watcher swaps a new policy snapshot into the shared object; the TUN path reads it per packet, and crossing the "rules present" boundary re-applies the live session's DNS plumbing (fingerprint comparison makes equivalent re-saves silent).

# Interface

- Config: `~/.config/idnet/routing.json` → top-level `"ExitRulesEnabled": bool`, `"ObserveDns": bool` (capture mode; missing = off) + `"ExitNodes": { "Default": "<nodeIdHex>", "Groups": [{ "Name", "Gateway" }], "Rules": [{ "Id", "Pattern", "Gateway", "Group"? }] }`.
- CLI: `idnet-client-linux exit-rules list | add <nodeId> --pattern '…' [--before ruleId] | remove <ruleId|pattern>` and `exit-rules default set <nodeId>|clear`, plus the master switch `enable|disable` (same file, hot-reloaded). Capture mode adds `observe on|off` and `add-from-capture <nodeId> [--all|--domain a,b]` ([concept](domain-capture-mode.md)).
- Web UI: Routing page → "Exit nodes" section — a checkbox for the master switch (applies immediately on its own), a READ-ONLY default field that mirrors the exit-node picked on the Connection page (stored when you save; not independently editable there), and rule rows whose gateway is a `<select>` over device names like the Connection panel. Rules can be organized into **named groups**: group header rows (name + one gateway pick) interleave with their member rows in canonical order ([G1][G2]…[ungrouped last], so table top-to-bottom equals match priority); "New group" opens a modal, deleting a group demotes its members to ungrouped keeping each rule's effective gateway (no cascade delete), and grouped members inherit the header's pick on save. ↑/↓ buttons reorder rules inside their block and whole groups (the layout stays canonical); the editor posts the unsaved working set to the dry-run `POST /api/routing/check` (debounced ~300 ms) to outline rows with a bad pattern inline and, for the "test domain" field, show which rule/gateway would win plus the candidate list — nothing persisted, Save stays the authority. Unsaved edits are tracked against the last loaded/saved snapshot: highlighted Save, a confirmed discard, a `•` on the Routing nav button and a `beforeunload` guard; badges mark the working set `on save · live` and the master switch `live` ([desktop-client SPA](../../clients/desktop-client.md#spa-architecture-webuisrc)). Below it, the "Domain capture" section: observe toggle + live captured-domains table, grouped into registrable-domain families (one checked family = ONE parent-domain rule covering its whole subdomain tree; member rows still add narrow per-name rules), whose bulk add-selected can target either a raw gateway or one of the groups ([concept](domain-capture-mode.md)). `/api/routing` GET/PUT carries `exitRulesEnabled`, an optional `observeDns`, and an optional `exitNodes { default, groups?, rules? }` block — every slot tri-state PER KEY (absent = keep stored; present replaces/clears), so a pre-groups client's plain rules save cannot wipe groups. The PUT body is parsed as a raw JSON tree precisely because POCO binding collapses "key absent" with explicit null in .NET 10, and the store merges under its lock validating the merged result — one bad slot 400s with nothing half-saved.
- Core hooks: `MeshNode.Options.RuleGatewaysFor = Func<IPAddress?, IReadOnlyList<string>>?` (`ExitRoutingPolicy.MatchingRuleGateways` — matched rules only, never the default; consulted ABOVE the Connection-page pick) and `MeshNode.Options.GatewayCandidatesFor = Func<IPAddress?, IReadOnlyList<string>?>?` (rules + default, consulted BELOW it; null IP ⇒ candidates for unmapped traffic = the default). The Connection-page pick (`SetPreferredGateway`) therefore replaces the default for unmatched traffic only. Null `RuleGatewaysFor` (Android, no policy wired) keeps the legacy order where the pick beats everything.

# Dependencies & scope

- A **mesh-only** session ([mesh-only mode](mesh-only-mode.md) — the Connection page's "Full tunnel" checkbox off) ignores this feature ENTIRELY, exactly like an exit-node session ignores it for its own flows: the stored default, rules, groups and the observation wish never apply (no carve-in routes, resolver zone-only, no redirection), and the Routing page's rules/groups/observation controls disable while the setting is off — values kept, not applied.
- The DNS redirection is on **all three desktop platforms** (plan [desktop-platform-parity](../../../plans/archive/features/desktop-platform-parity.md)): Linux via the iptables IDNETDNS chain ([dns-redirect](../system-dns/dns-redirect.md)), macOS via a marker block in /etc/pf.conf — stub-resolver hosts only, the macOS norm: mDNSResponder at 127.0.0.53 ([pf form](../system-dns/pf-dns-redirect.md)) — and Windows by pointing EVERY up DNS-carrying adapter's server list at the resolver's actual loopback address (documented powershell cmdlet, :53 bind-fallback chain with a 127.0.0.5x marker alias) with exact per-adapter snapshot/restore + state-file crash recovery, no kernel-mode code ([win-dns-override](../system-dns/win-dns-override.md)). A platform that cannot redirect refuses by name (`SetupDnsRedirect` throws) — its persisted *default* still applies, and settings/UI/CLI are shared across all three platforms.
- No protocol or server changes: gateways are ordinary advertised exit nodes.
- The gateway value may also be the `local` sentinel — "this machine's own internet" as an exit destination; its per-destination kernel routing is a separate feature built on this one's map + policy ([local exit node](local-exit-node.md)).
