---
type: Domain
title: Domain capture mode (observe-only DNS + bulk rules)
description: Turn on DNS observation with zero exit rules, record every resolved domain for the session, and create exit-rules in one shot from what was captured.
tags: [client, tunnel, dns, gateway]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-28T11:18:06Z }
sources:
  - id: full-tunnel-plan
    resource: plans/features/full-tunnel-app-domain-rules.md
    title: Full tunnel with app and domain rules — observation and capture run in every full-tunnel session
  - id: route-mode-plan
    resource: plans/archive/features/route-mode-selector.md
    title: Archived route mode selector plan — the exit-rules master switch is retired
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Observation wish + onForwardedAnswer recording gated on ConnectParams.RulesApply (Full tunnel, not exit-node, not mesh-only)
  - id: groups-plan
    resource: plans/features/exit-rules-mandatory-groups-collapse.md
    title: Feature plan (mandatory group membership + collapsible UI groups)
  - id: plan
    resource: plans/archive/features/exit-node-domain-capture.md
    title: Feature plan (scope + acceptance criteria)
  - id: policy
    resource: src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs
    title: WantsObservation wish decoupled from rule count
  - id: map
    resource: src/IdNet.Client.Core/Tunnel/IpDomainMap.cs
    title: Capture registry (capped LRU) alongside the TTL'd routing entries
  - id: file
    resource: src/IdNet.Client.Core/Storage/CapturedDomainsFile.cs
    title: captured-domains.json disk mirror for one-shot CLI readers
  - id: log
    resource: src/IdNet.Client.Core/Tunnel/DomainCaptureLog.cs
    title: Debounced (≤1 write/s) registry→file mirroring per session
  - id: patterns
    resource: src/IdNet.Client.Core/Tunnel/DomainRulePatterns.cs
    title: The single rule-pattern generator for captured domains
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/DomainsEndpoints.cs
    title: GET /api/domains + POST /api/domains/clear
  - id: psl
    resource: src/IdNet.Client.Core/Tunnel/PublicSuffixList.cs
    title: Registrable-domain (eTLD+1) family keys from the embedded Public Suffix List
  - id: grouping-plan
    resource: plans/archive/features/captured-domains-grouping.md
    title: Captured-domains grouping feature plan (family rules)
---

# Purpose

Per-domain exit routing ([concept](exit-node-domain-routing.md)) is opt-in per machine, and observation only ran while ≥1 rule existed — so a fresh machine with zero rules observed nothing, and there was no way to know which domains were worth writing rules for. Capture mode closes that loop: it turns on the same DNS-observation plumbing **with zero rules**, records every domain this host resolves during a session (count + first/last seen), and lets you create exit-rules in one shot from what was captured — from the web UI or `exit-rules add-from-capture`.

The whole point is that capture mode expresses **no routing opinion at all**: it installs the observation plumbing while every candidate list stays empty, so the pick path is byte-identical to today's zero-rule behavior. You watch first, then decide what to route.

Capture runs in the **Full tunnel** [route mode](route-modes.md), like the rules: every Full-tunnel session that is not an exit-node session observes when wished. A Mesh only (or exit-node) session never observes or records, whatever `ObserveDns` says. A fresh machine is in Full tunnel with target auto, so turning `ObserveDns` on (with `direct-doh`) is all it takes — everything keeps leaving through the mesh while names are captured. Android cannot capture (no per-destination routing; the controls are disabled with `platform.localExitReason`).

# How it works

It reuses the existing per-domain exit-routing pipeline and adds a *wish* that decouples "run the DNS plumbing" from "have rules":

1. **The wish.** `ExitRoutingPolicy` gains a `WantsObservation` flag independent of rule count, carried in its fingerprint (so flipping only the flag fires `Changed`). The effective observation state is: a Full-tunnel, non-exit-node session (`ConnectParams.RulesApply`) AND (≥1 APPLIED rule OR observe-flag), where "applied" means the rule's group resolves and is switched on, and the Domain rules section switch is on — legacy ungrouped rows, rules of a switched-off group and every rule while `DomainRulesEnabled` is `false` do not count ([mandatory group membership](exit-node-domain-routing.md), [switches](exit-node-domain-routing.md#switches-section-and-group)); with Domain rules off the wish comes from the observe-flag alone. The DNS observation sub-tab's rule count likewise counts only the effectively applied SAVED rules. The former `ExitRulesEnabled` master switch no longer suppresses anything: it was retired in favour of the route mode (plan traffic-rules-switches brought a section switch back under the new `DomainRulesEnabled` key), and the policy, including the wish, is always compiled.
2. **Plumbing.** When the wish is true, the observation is whatever the session's DNS mode gives: only a `direct-doh` session has a resolver that observes — its DoH answers feed the map ([client DNS modes](../system-dns/client-dns-modes.md)); a `system` session stays zone-only and reports the inert reason instead; exit-node and mesh-only sessions never wish observation at all, and their resolver's `onForwardedAnswer` hook records nothing. The former gateway-mode forwarding resolver (which observed the host's captured upstreams) is gone — capture is **DoH-fed only**. The log line says "capture for rule creation (no rules active)".
3. **The registry.** Each resolver answer feeds the existing `IpDomainMap`, which now also keeps a **capped LRU capture registry** (`CapturedDomains()`: domain, count, first/last seen UTC) alongside its TTL-bounded routing entries. The two are independent: TTL expiry and `ClearCapture()` never touch each other — the registry is *history for rule creation*, not a steering input. Cap defaults to 10k unique names; eviction is by oldest last-seen so chatty resolvers can't grow it unbounded.
4. **The disk mirror.** Each session mirrors its round to `~/.config/idnet/captured-domains.json` (mode 0600, atomic tmp+move) via a debounced writer (≤1 write/s while resolving; immediate on clear/teardown). A fresh connect starts a FRESH round — the previous file is cleared before anything resolves. This exists so one-shot CLI readers (`add-from-capture`) can read the list without a live web session.
5. **Families.** Every captured name also gets a *family key* — its registrable domain (eTLD+1) from `PublicSuffixList.Registrable`, an embedded snapshot of publicsuffix.org's list (`src/IdNet.Client.Core/Tunnel/public_suffix_list.dat`: exact / `*.x` wildcard / `!a.x` exception rules, IDN rules matched in punycode, private section included so `foo.github.io` is its own family). `mail.google.com` and `www.google.com` share `google.com`; `mail.bbc.co.uk` keys to `bbc.co.uk`, never `co.uk` — that is why it is the real list and not "last two labels", whose family rule would route a whole TLD. A name with no label above its suffix (an apex suffix, a single label) is its own family. If the resource is missing or yields no rules, the list runs in fallback mode (last two labels, logged once) — grouping degrades, capture never breaks. Refreshing the snapshot = overwrite the `.dat` with https://publicsuffix.org/list/public_suffix_list.dat and rebuild; a stale snapshot can only mis-key names under newly added multi-part suffixes, visible in the UI before any click ([plan](../../../plans/archive/features/captured-domains-grouping.md)).
6. **Bulk rule creation.** `RoutingSettings.AddExitRules(gateway, patterns, groupName)` appends N rules for one gateway in a single validated write: it validates ALL patterns first (one bad regex rejects the whole batch — nothing half-persisted), skips patterns already present verbatim (idempotent re-run = no-op success), and mints ids like every other add. `groupName` is REQUIRED and must name an EXISTING group (case-insensitive) — every created rule carries that membership ref; there is no group-less bulk add. The pattern generator is ONE function (`DomainRulePatterns.For`) shared by UI, file, and rules so they can never disagree: `(?:^|\.)<escaped-domain>$` — the domain itself plus any subdomain at any depth, never a parent or sibling (the classic unanchored-regex footgun).

# Interface

- **Config**: `~/.config/idnet/routing.json` gains top-level `"ObserveDns": bool`. Missing key reads as OFF and is omitted from the file when off (`WhenWritingNull`) — pre-feature files keep their exact old shape.
- **CLI** (same store, hot-reloaded):
  - `exit-rules observe on|off` — flip capture mode; enabling prints a privacy note with the mirror path. It takes effect only while the route mode is `full` (`route-mode full`).
  - `exit-rules add-from-capture <nodeId> --group <name> [--all | --domain a,b]` — read the disk mirror and bulk-create rules for `<nodeId>` from every captured domain (`--all`) or a named subset; `--group` is REQUIRED and must name an existing group (missing → usage error, exit 2). Exactly one selector required; an empty capture list is a reported no-op (non-zero exit).
- **Web UI**: Routing page → Capture sub-tab (card head "Captured domains"). The observe toggle and the capture-add controls are enabled in Full tunnel; in Mesh only they are disabled with the dim `MESH_ONLY_HINT`, and on a host without per-destination routing (Android) with "domain rules are not available on <platform> — <reason>; …" (`routingInertHint`). Then comes a live table of captured domains grouped into **families** — a header row per registrable domain (checkbox, bold key, `×N` members, summed count, earliest first-seen / newest last-seen) with its member rows indented beneath; families ordered newest-first by their most recently seen member, members in server order. The filter matches a family key (→ the whole family) or any member name (→ just those members under their header); select-all toggles the visible FAMILY headers only, member boxes stay fine-grained picks. A checked family adds ONE rule `groupSuggestedPattern` = `(?:^|\.)<family>$` covering the entire subdomain tree (including names not captured yet); a checked member adds its narrow `suggestedPattern` exactly as before grouping, unless its family is checked too (then it counts as already covered). Skip-if-pattern-exists idempotency, one save, and on success the added families and all their members uncheck. Selection lives in two maps (`captureSelected` per name, `captureGroupSelected` per family) so ~2 s poll re-renders keep both. There is also a TARGET `<select>` — one of the EXISTING exit-node rule groups ONLY (no raw-gateway option, no "(no group)": every created rule carries a membership ref, so gateway-targeted adds no longer exist) — and "Add rules for selected". Group-targeted adds land as members of the picked group (inheriting its gateway); with zero groups the add button is disabled/toasts `create a group first`. It polls `GET /api/domains` (~every 2 s) only while that Capture sub-tab is visible (the store's routing-sub field gates the poll); saving goes through the EXISTING single PUT path (`/api/routing`) — no new save endpoint. The 1 Hz stats frame carries `capturedDomainCount` so the badge updates without a list fetch. Families and members whose exact suggested pattern is already a rule in the working set carry a "ruled" badge; a `#capture-sort` selector (last seen ↓ default, or count ↓, remembered in `localStorage`) orders both families and members.
- **API**: `GET /api/domains` → `{ domains: [{ domain, count, firstSeenUtc, lastSeenUtc, suggestedPattern, domainGroup, groupSuggestedPattern }] }` — `domainGroup` is the family key and `groupSuggestedPattern = DomainRulePatterns.For(domainGroup)`, both server-side through the shared helpers so the UI shows exactly what lands in routing.json (grouping itself is the UI's job; the disk mirror format is unchanged and the CLI's `add-from-capture` keeps per-name semantics); `POST /api/domains/clear` empties live registry + file mirror without reconnect.

# Dependencies & scope

- Built entirely on [per-domain exit routing](exit-node-domain-routing.md): same resolver, same pick path — capture mode only adds the wish flag and the history side-channel. No protocol or server changes; gateways are still ordinary advertised exit nodes.
- **Requires direct-doh**: observation is fed by the DoH resolver's answers, so a machine whose DNS mode is `system` captures nothing (rules and the observe flag stay inert with the dedicated reason) — switching the mode needs a save + reconnect ([client DNS modes](../system-dns/client-dns-modes.md)).
- The gateway value in created rules may be the `local` sentinel like any other rule ([local exit node](local-exit-node.md)).
- `PublicSuffixListTests` pin the family keys (the list's own test vectors, multi-part TLDs, wildcard/exception rules, missing/corrupt-resource fallback) and the `/api/domains` item projection. Engine-level integration tests (`DnsCaptureIntegrationTests`) cover install/teardown, the zero-kernel-changes guard (flag off + no rules ⇒ zone-only, redirection never called), mid-session hot flips without reconnect, and gateway-selection invariance.
