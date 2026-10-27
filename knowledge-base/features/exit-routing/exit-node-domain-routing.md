---
type: Domain
title: Exit-node domain routing (per-domain exit rules)
description: Per-domain exit rules applied inside the Full tunnel route mode — steer egress to different gateways by destination domain with user regex rules, after the selected apps and before the unmatched-traffic target (missing = auto); hot-reloaded without reconnect.
tags: [client, tunnel, dns, gateway]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-27T09:32:50Z }
sources:
  - id: full-tunnel-plan
    resource: plans/features/full-tunnel-app-domain-rules.md
    title: Full tunnel with app and domain rules — rules apply in every full-tunnel session, after the selected apps; missing default = auto
  - id: route-mode-plan
    resource: plans/archive/features/route-mode-selector.md
    title: Archived route mode selector plan — the exit-rules master switch is retired
  - id: route-mode-cli
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules enable|disable retired (exit 2, points to route-mode full), list banner only in mesh
  - id: groups-plan
    resource: plans/features/exit-rules-mandatory-groups-collapse.md
    title: Feature plan (mandatory group membership + collapsible UI groups)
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

With several gateways in the mesh (e.g. an RU node and a EU node), let one client leave through different exit-nodes by destination domain — `*.ru` out the RU node, everything else out a persisted target. The mesh always has at least one gateway (the server's embedded exit node), and external exit-role clients join as additional candidates — rules steer between the built-in exit and any external one like any other pair. Settings are machine-local ([routing.json](routing-settings.md)), editable from web UI or CLI (`exit-rules …`), and hot-reloaded into live sessions without reconnect.

The rules apply inside the **Full tunnel** [route mode](route-modes.md) (`RouteMode` absent = `full`): every Full-tunnel session that is not an exit-node session applies rules, DNS observation, capture and — where the platform routes per destination — the [local exit](local-exit-node.md) router. Mesh only keeps every rule, group and the default stored but ignores them. In the [rule order](route-modes.md#the-rule-order-in-full-tunnel) the rules come second: a selected app (Routing → Apps) beats them and always enters the tunnel; traffic that neither an app nor a rule claims goes to the target `ExitNodes.Default` — missing = auto (the first available exit-node, TUN-default), a node id = TUN-default via that node, `local` = this device's own internet (LOCAL-default).

# Verification indicators

Routing's DNS observation sub-tab shows a live "DNS observation" panel (refreshed on the 1 Hz stats frame, `StatsSnapshot.Dns` ← `Engine.DnsStatus`) so you can see the pipeline actually working:

- **green** — forwarding resolver up AND system DNS redirected through it (`IDNETDNS` chain installed): answers are being captured.
- **amber** — resolver forwards but nothing is sent to it (the redirection step failed) — the half that fails silently; check the log for the install line.
- **amber with the engine's own reason** — `exit-rules inert — <reason>`: ≥1 rule wants observation but nothing observes (`observationInertReason`, the same words the once-per-apply log line quotes — plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md)); see the inert paragraph below.
- **gray** — zone-only mode: observation deliberately off because neither rules nor the observe flag ask for it.

Plus counters (`forwarded / failed / mapped names` — forwarded = successful DoH forwards, and `captured domains N` while [capture mode](domain-capture-mode.md) is on), a newest-first ring of the last 10 observations (`domain → ip · Ns ago`) from `IpDomainMap.Recent`/`LiveNameCount`. The smoking-gun check: open a site matching a rule — its name appears in that list within seconds, and traffic for it leaves via the rule's gateway (per-gateway bytes are already visible on the Connection page).

# Turning it on and off: the route mode

The route mode is the only switch. Rules apply in **Full tunnel** (the Connection page's "Routing mode" select, or
`route-mode full` on the CLI), at the next connect. **Mesh only** keeps the stored rules and default but ignores them: the
engine's per-session `RulesApply` gate (`Full && !ExitNode && !MeshOnly`) is false there, so the MeshNode gets no rule
hooks, nothing is observed, and no local-exit router runs ([route modes](route-modes.md#engine-gating)). An exit-node
session ignores them too. Plan route-mode-selector had a separate mode for the rules; plan full-tunnel-app-domain-rules
removed it, and a stored `domains` value now reads as mesh only.

> **Replaced: the master switch.** Earlier builds had a separate master switch: a checkbox on the Routing page,
> `exit-rules enable|disable` on the CLI, and the top-level `"ExitRulesEnabled"` key. Off emptied the shared policy. Plan
> route-mode-selector retired it:
> - the checkbox is gone;
> - `exit-rules enable|disable` exits 2 with `error: the exit-rules switch was replaced by route modes — use 'route-mode full' (rules apply in full tunnel)`;
> - the policy is always compiled;
> - `ExitRulesEnabled` is still read and written verbatim, and read by nothing (it is no longer a route-mode inference input).

# How it works

The mesh only ever sees IPs; domains enter through **client-side DNS observation**, which is opt-in per machine:

1. **Pick path (the rule steps exist only in a Full-tunnel, non-exit-node session; other sessions get no rule hooks).** `MeshNode.PickExitPeer(destinationIp)` walks, in order: gateways of the rules matching that IP's observed domains (file order) → an advertised LAN subnet containing that IP — longest prefix wins ([LAN access through an exit node](lan-subnet-access.md)) → preferred gateway (the Connection-page selection) → policy candidates (rules again, then the default) → anchored/first available gateway. **Matched rules outrank the selection** ([plan](../../../plans/archive/features/rules-override-gateway-pick.md)): the selection is the fallback for traffic no rule matches, exactly like the persisted default. A candidate must be a *currently advertised* exit node; dead gateways fall through to the next candidate, then the default — a rule whose gateway left never blackholes its domains.
2. **Policy.** `ExitRoutingPolicy` holds precompiled regexes (case-insensitive, culture-invariant) in file order plus the default. For one IP mapped from several names (CDN/shared addresses), every matching rule contributes its gateway in file order — first is tried first; the default trails all of them. An empty policy expresses no opinion: routing is byte-identical to pre-feature behavior. Named **rule groups** (`ExitNodeGroup`) remain organizational for PRIORITY — a group's `Name` never enters compilation or candidate ordering (the fingerprint ignores it), so grouping/reordering members within their block changes nothing at pick time — the flat file order remains the single source of priority truth — but membership is now MANDATORY: `ApplyPolicyLocked` compiles only rules whose `Group` resolves against the store's groups (case-insensitive HashSet) into the live policy; legacy ungrouped rows from pre-mandatory-group files stay persisted in routing.json and are listed, but are NEVER applied.
3. **Observation (while the policy WISHES it, in a Full-tunnel session only).** The wish is `≥1 APPLIED rule OR observe-flag` ([domain capture mode](domain-capture-mode.md) added the flag, so zero-rule machines can observe too), and the session must satisfy `RulesApply` (mesh-only and exit-node sessions never observe, and `DnsStatus.ObservationActive` stays false for them) — a file holding ONLY legacy ungrouped rows starts no DNS observation, because ungrouped rows never reach the applied policy. When wished, observation comes from the local resolver's DoH answers: only a session in the `direct-doh` [client DNS mode](../system-dns/client-dns-modes.md) has a forwarding resolver (`DnsServer.ForwardMode.Doh` — its A answers feed an `IpDomainMap`, TTL-clamped entries, lazy expiry), and the platform installs the [redirection](../system-dns/dns-redirect.md) so system DNS actually flows through it. A `system` (or exit-node/mesh-only) session is forced zone-only — nothing is observed. The former gateway-mode forwarding resolver over this host's captured upstreams (`SystemNameservers.Capture`, the marked-socket/upstream-bind machinery, the macOS `127.0.0.2` sender exclusion) is gone: observation is **DoH-fed only**. When the wish goes false (last rule removed AND flag off), the redirection comes down in place — no reconnect; observe-only sessions additionally record every answer into the capture registry for later bulk rule creation.
    - The DoH resolver's forward path is unchanged: queries are handled concurrently (bounded at 32) so a slow provider never starves instant local zone answers, and there is no plain-UDP fallback — a provider outage is SERVFAIL for foreign names while zone answers keep flowing.
    - On Windows an interface's DNS server list has NO per-server port — apps always ask `<server>:53` — so while the adapter-DNS override is live this resolver binds loopback **port 53**, at the address its bind-fallback chain could actually hold (plain `127.0.0.1:53` → `SO_REUSEADDR` coexistence → a `127.0.0.54..58` marker alias; never `127.0.0.53`, Win11's dnscache stub), and the override points EVERY up DNS-carrying adapter at exactly that address — the Windows DNS Client queries all adapters' lists in parallel, so anything less lets answers race past the map ([win-dns-override](../system-dns/win-dns-override.md)). Windows parity requirements once open (DHCP-assigned DNS unreadable, hosts without `InterfaceIdx` unmappable, single-adapter override, a squatted :53 killing observation silently) are all met by plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md).
    - **Inert rules say so** (plan [windows-exit-rules-dns-observation](../../../plans/bugs/windows-exit-rules-dns-observation.md)): when ≥1 rule is active but an apply ends without observation — a resolver that could not bind, redirection not installed after its retries, or the client DNS mode `system` (reason `DNS mode 'system' — this machine's lookups are not forwarded or observed`: the user switched DNS forwarding off, so observation is forced off by design — plan [client-dns-system-mode](../../../plans/features/client-dns-system-mode.md), [client DNS modes](../system-dns/client-dns-modes.md)) — the Engine logs `exit-rules inert: DNS observation not running (<reason>) — per-domain rules cannot match` once per apply (a retry storm or degrade re-run never duplicates it) and `DnsObservationStatus` carries `ObservationActive` + `ObservationInertReason` through the stats frame / `/api/state` to the amber panel label above. Observe-only capture (zero rules) never warns — zone-only is its intended state. Field playbook: troubleshooting skill FM9.
4. **Hot reload.** The store's file watcher swaps a new policy snapshot into the shared object; the TUN path reads it per packet, and crossing the "rules present" boundary re-applies the live session's DNS plumbing (fingerprint comparison makes equivalent re-saves silent). `OnExitRoutingChanged` is a no-op for a session without `RulesApply` (mesh-only, exit-node).

# Interface

- Config: `~/.config/idnet/routing.json` → top-level `"RouteMode"` (absent = `full`, the [route mode](route-modes.md) that applies all of this; `"mesh"` ignores it), `"ObserveDns": bool` (capture mode; missing = off) + `"ExitNodes": { "Default": "<nodeIdHex>|local", "Groups": [{ "Name", "Gateway" }], "Rules": [{ "Id", "Pattern", "Gateway", "Group"? }] }`. The legacy `"ExitRulesEnabled": bool` is kept verbatim but no longer gates anything.
- CLI: `idnet-client-linux route-mode full` turns the feature on (next connect); `idnet-client-linux exit-rules list | add <nodeId> --pattern '…' --group <name> [--before ruleId] | remove <ruleId|pattern>` and `exit-rules default set <nodeId>|local|clear` edit it (same file, hot-reloaded). `list` prints `(not applied — route mode is mesh; …)` only in mesh; the retired `enable|disable` exits 2 pointing at `route-mode full`. `exit-rules default set <nodeId>|local` / `clear` sets the Full-tunnel target (clear = auto). `--group` is REQUIRED on every add path — `add` and `add-from-capture <nodeId> --group <name> [--all|--domain a,b]` ([concept](domain-capture-mode.md)) — and must name an EXISTING group: a missing flag fails with `error: --group <name> is required — rules without a group are not applied, and it must name an existing group` (exit code 2). `list` gained a GROUP column; legacy ungrouped rows from pre-mandatory-group files show as `(ungrouped — not applied)`.
- Web UI: Routing page → Rules sub-tab (the "Exit nodes" card). There is no master-switch checkbox any more: every rule, group, observation and capture control is enabled in Full tunnel and disabled with a dim hint in Mesh only (`MESH_ONLY_HINT`) or on a host without per-destination routing (Android: "domain rules are not available on <platform> — <reason>; rules are kept, not applied"). A READ-ONLY field, "unmatched traffic →", mirrors the Full-tunnel target (auto | <node> | this device (direct); "auto" when unset). The target is picked AND stored by the Connection page's target picker (`PUT /api/routing {exitNodes:{default}}` plus a live select while connected); the Routing page's Save never writes it. The Rules hint notes that selected apps (the Routing → Apps sub-tab) beat the rules. Then come rule rows whose gateway is a `<select>` over device names like the Connection panel. Rules can be organized into **named groups**: group header rows (name + one gateway pick) interleave with their member rows in canonical order ([G1][G2]…, so table top-to-bottom equals match priority) — and every member row is HIDDEN by default: all groups start COLLAPSED, clicking a group header toggles expand/collapse, and the collapse state is deliberately NOT persisted (it resets on reload/unmount). Rules ALWAYS live in a group: there is no ungrouped tail section; "+ add rule" opens a modal that requires picking an EXISTING group and entering a pattern — the rule inherits the group's gateway (no gateway pick of its own); "New group" opens a modal, and deleting a group now deletes its member rules together with the group (no demotion to ungrouped). ↑/↓ buttons reorder rules inside their block and whole groups (the layout stays canonical); the editor posts the unsaved working set to the dry-run `POST /api/routing/check` (debounced ~300 ms) to outline rows with a bad pattern inline and, for the "test domain" field, show which rule/gateway would win plus the candidate list — nothing persisted, Save stays the authority. Unsaved edits are tracked against the last loaded/saved snapshot: highlighted Save, a confirmed discard, a `•` on the Routing nav button and a `beforeunload` guard; badges mark the working set `on save · live` ([desktop-client SPA](../../clients/desktop-client.md#spa-architecture-webuisrc)). The Capture sub-tab holds the domain-capture surface: observe toggle + live captured-domains table, grouped into registrable-domain families (one checked family = ONE parent-domain rule covering its whole subdomain tree; member rows still add narrow per-name rules), whose bulk add-selected targets one of the EXISTING groups ONLY (no raw-gateway option — every rule carries a membership ref, so a capture add lands as a member of the picked group; with zero groups the add button is disabled/toasts `create a group first`) ([concept](domain-capture-mode.md)). `/api/routing` GET/PUT carries `routeMode`, the legacy `exitRulesEnabled` (stored verbatim, no effect; the SPA no longer sends it), an optional `observeDns`, and an optional `exitNodes { default, groups?, rules? }` block — every slot tri-state PER KEY (absent = keep stored; present replaces/clears), so a pre-groups client's plain rules save cannot wipe groups. The PUT body is parsed as a raw JSON tree precisely because POCO binding collapses "key absent" with explicit null in .NET 10, and the store merges under its lock validating the merged result — one bad slot 400s with nothing half-saved.
- Core hooks: `MeshNode.Options.RuleGatewaysFor = Func<IPAddress?, IReadOnlyList<string>>?` (`ExitRoutingPolicy.MatchingRuleGateways` — matched rules only, never the default; consulted ABOVE the Connection-page pick) and `MeshNode.Options.GatewayCandidatesFor = Func<IPAddress?, IReadOnlyList<string>?>?` (rules + default, consulted BELOW it; null IP ⇒ candidates for unmapped traffic = the default). The Connection-page pick (`SetPreferredGateway`) therefore replaces the default for unmatched traffic only. Both hooks are handed to the node in every `RulesApply` session (Full tunnel, not exit-node, not mesh-only). Null hooks (exit-node sessions) keep the legacy order where the pick beats everything. Selected-app traffic that enters the tunnel walks the same `PickExitPeer` order; a `local` gateway id simply falls through to the next candidate.

# Dependencies & scope

- A [mesh-only](mesh-only-mode.md) session (the "Mesh only" route mode) ignores this feature ENTIRELY, exactly like an exit-node session ignores it for its own flows. The stored default, rules, groups and the observation wish never apply there: no carve-in routes and no observation, and a mesh-only session additionally keeps its resolver zone-only with no redirection. The Routing page's rules/groups/observation controls are disabled in Mesh only; the values are kept, not applied.
- Android cannot apply domain rules (VpnService bakes routes at `Establish()`, so `LocalExitUnsupported` is set): the Routing page's rule controls are disabled there with that reason. Its Full tunnel applies only the app half of the order — target "this device" restricts the VPN to the selected apps ([route modes](route-modes.md#per-platform)).
- The DNS redirection is on **all three desktop platforms** (plan [desktop-platform-parity](../../../plans/archive/features/desktop-platform-parity.md)): Linux via the iptables IDNETDNS chain ([dns-redirect](../system-dns/dns-redirect.md)), macOS via a marker block in /etc/pf.conf — stub-resolver hosts only, the macOS norm: mDNSResponder at 127.0.0.53 ([pf form](../system-dns/pf-dns-redirect.md)) — and Windows by pointing EVERY up DNS-carrying adapter's server list at the resolver's actual loopback address (documented powershell cmdlet, :53 bind-fallback chain with a 127.0.0.5x marker alias) with exact per-adapter snapshot/restore + state-file crash recovery, no kernel-mode code ([win-dns-override](../system-dns/win-dns-override.md)). A platform that cannot redirect refuses by name (`SetupDnsRedirect` throws) — its persisted *default* still applies, and settings/UI/CLI are shared across all three platforms.
- No protocol or server changes: gateways are ordinary advertised exit nodes.
- The gateway value may also be the `local` sentinel — "this machine's own internet" as an exit destination; its per-destination kernel routing is a separate feature built on this one's map + policy ([local exit node](local-exit-node.md)).
