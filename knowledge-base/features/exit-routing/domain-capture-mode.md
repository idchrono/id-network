---
type: Domain
title: Domain capture mode (observe-only DNS + bulk rules)
description: Turn on DNS observation with zero domain rows, record every resolved domain for the session, and create routing-table rows in one shot from what was captured.
tags: [client, tunnel, dns, gateway]
status: deprecated
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-13T03:36:10Z }
sources:
  - id: issue-353-remove-capture
    resource: https://github.com/idchrono/id-network/issues/353
    title: 'Client: remove DNS observation/capture — observeDns flag, domains API, capture CLI (the capture feature this doc describes is retired; observation now rides domain-row presence only)'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — every non-exit session has a forwarding resolver, so observation needs no mode flip to start'
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: spec-283
    resource: https://github.com/idchrono/id-network/issues/283
    title: 'One ordered rule table — capture adds enabled domain rows for the picked exit node; the observation wish is the observe flag OR one enabled domain row'
  - id: plan-dl-bridge
    resource: https://github.com/idchrono/id-network/issues/99
    title: 'Android: log download and export do nothing — WebView has no download/blob bridge — #capture-export is bridge-first: native mode hands the TSV to transport.ts downloadBlob (dl-* bridge + SAF save), browsers run the verbatim anchor path'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Observation wish + onForwardedAnswer recording gated on ConnectParams.RulesApply (Full tunnel, not exit-node)
  - id: policy
    resource: src/IdNet.Core/Mesh/RoutePolicy.cs
    title: ObservesDns wish — the observe flag OR any enabled domain row; decoupled from rule presence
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
    resource: src/IdNet.Client.Core/Web/Api/DomainsApi.cs
    title: GET /api/domains + POST /api/domains/clear
  - id: psl
    resource: src/IdNet.Client.Core/Tunnel/PublicSuffixList.cs
    title: Registrable-domain (eTLD+1) family keys from the embedded Public Suffix List
  - id: plan-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/71
    title: 'Client UX 1/4: eliminate silent-state traps (Capture save, import burn, hero profile, deep link, bare start, cleanup-routing, update badge)'
  - id: spec-321-dead-capture-ui
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Minor findings sweep item 21 — the capture table unmounted since plan #144 (CaptureTable, its add-only save addSelectedToRules + rules-add-saved, the capture selection slices and family helpers) removed from the SPA; GET /api/domains stays for the CLI'
---

> **Retired (#353).** The capture feature this document describes is gone end to end: the `observeDns` flag (routing.json + `PUT /api/routing`), the `GET /api/domains` / `POST /api/domains/clear` API, the captured-domains disk mirror, and the `rules observe` / `rules add-from-capture` CLI left with it, together with the Traffic page's DNS-observation sub-tab. Decision-11 semantics are the only behaviour now: observation runs while ≥1 **enabled `domain` row** exists — there is no observe-only mode. What survives is the observation plumbing itself (`IpDomainMap`, `Engine.DnsObservationStatus`, the doctor's `system-dns-path`, the RouteTrace `ObservedDomains` facts). Current behaviour lives in [routing settings](routing-settings.md) (the persisted shape) and [exit-node domain routing](exit-node-domain-routing.md) (the observation concept). The text below is historical.

# Purpose

Per-domain exit routing ([concept](exit-node-domain-routing.md)) is opt-in per machine, and observation only ran while ≥1 rule existed — so a fresh machine with zero rules observed nothing, and there was no way to know which domains were worth writing rules for. Capture mode closes that loop: it turns on the same DNS-observation plumbing **with zero rules**, records every domain this host resolves during a session (count + first/last seen), and lets you create routing rows in one shot from what was captured — from the web UI or `rules add-from-capture`.

The whole point is that capture mode expresses **no routing opinion at all**: it installs the observation plumbing while every candidate list stays empty, so the pick path is byte-identical to today's zero-rule behavior. You watch first, then decide what to route.

Capture runs in the **Full tunnel** [connection shape](full-tunnel.md), like the rows: every Full-tunnel session that is not an exit-node session observes when wished. An exit-node session never observes or records, whatever `ObserveDns` says. A fresh machine connects full tunnel with target auto, so turning `ObserveDns` on (with `dns-forwarding`) is all it takes — everything keeps leaving through the mesh while names are captured. On Android the observe switch and the capture-add controls stay disabled (domain rows are kept, not applied there — the `#routing-inert` banner); since [#160](https://github.com/idchrono/id-network/issues/160) the phone's on-fd responder feeds the same underlying map.

# How it works

It reuses the existing per-domain exit-routing pipeline and adds a *wish* that decouples "run the DNS plumbing" from "have rules":

1. **The wish.** `RoutePolicy.ObservesDns` — the `ObserveDns` flag OR at least one ENABLED `domain` row — is carried in the policy fingerprint (so flipping only the flag fires `Changed`). The effective observation state is: a Full-tunnel, non-exit-node session (`ConnectParams.RulesApply`) AND that wish. Disabled domain rows and a plain observe flag behave exactly the old section switches did — kept, listed, simply not counting. The DNS observation sub-tab's row count likewise counts only ENABLED SAVED domain rows. The policy, including the wish, is always compiled; the session decides per session whether it applies (an exit-node one ignores it).
2. **Plumbing.** When the wish is true, the observation is whatever the session's DNS shape gives: since [#352](https://github.com/idchrono/id-network/issues/352) every non-exit session HAS a forwarding resolver (DNS egress is fixed), so its forwarder answers (the fixed chain's plain entries over the detected servers — either transport feeds the map the same way) feed the map ([client DNS egress](../system-dns/client-dns-modes.md)); observation needs no mode flip to start — only the wish. An engine-internal `system` session (the exit-role force, a degrade target) stays zone-only and reports the inert reason instead, and a forwarding session whose redirect the install-time proof never confirmed (macOS, #312) degrades to `system` and reports that failing layer as its inert reason; exit-node sessions never wish observation at all, and their resolver's `onForwardedAnswer` hook records nothing. The former gateway-mode forwarding resolver (which observed the host's captured upstreams) is gone — capture is **forwarder-fed only**. The log line says "capture for rule creation (no rules active)".
3. **The registry.** Each resolver answer feeds the existing `IpDomainMap`, which now also keeps a **capped LRU capture registry** (`CapturedDomains()`: domain, count, first/last seen UTC) alongside its TTL-bounded routing entries. The two are independent: TTL expiry and `ClearCapture()` never touch each other — the registry is *history for rule creation*, not a steering input. Cap defaults to 10k unique names; eviction is by oldest last-seen so chatty resolvers can't grow it unbounded.
4. **The disk mirror.** Each session mirrors its round to `~/.config/idnet/captured-domains.json` (mode 0600, atomic tmp+move) via a debounced writer (≤1 write/s while resolving; immediate on clear/teardown). A fresh connect starts a FRESH round — the previous file is cleared before anything resolves. This exists so one-shot CLI readers (`add-from-capture`) can read the list without a live web session.
5. **Families.** Every captured name also gets a *family key* — its registrable domain (eTLD+1) from `PublicSuffixList.Registrable`, an embedded snapshot of publicsuffix.org's list (`src/IdNet.Client.Core/Tunnel/public_suffix_list.dat`: exact / `*.x` wildcard / `!a.x` exception rules, IDN rules matched in punycode, private section included so `foo.github.io` is its own family). `mail.google.com` and `www.google.com` share `google.com`; `mail.bbc.co.uk` keys to `bbc.co.uk`, never `co.uk` — that is why it is the real list and not "last two labels", whose family rule would route a whole TLD. A name with no label above its suffix (an apex suffix, a single label) is its own family. If the resource is missing or yields no rules, the list runs in fallback mode (last two labels, logged once) — grouping degrades, capture never breaks. Refreshing the snapshot = overwrite the `.dat` with https://publicsuffix.org/list/public_suffix_list.dat and rebuild; a stale snapshot can only mis-key names under newly added multi-part suffixes, visible in `GET /api/domains`'s `domainGroup` before any row is written.
6. **Bulk row creation.** The picked captured name becomes an enabled `domain → gateway` row for the chosen exit node, appended after the flow rows' end in ONE validated whole-table write — the same `MergeRules` path every save runs (one bad regex rejects the whole batch; already-present patterns are skipped, so re-running is a no-op success; ids are minted like every other add). Disabled rows and ordering laws apply exactly as in the interactive editor ([routing settings](routing-settings.md)). The pattern generator is ONE function (`DomainRulePatterns.For`) shared by UI, file, and rules so they can never disagree: `(?:^|\.)<escaped-domain>$` — the domain itself plus any subdomain at any depth, never a parent or sibling (the classic unanchored-regex footgun).

# Interface

- **Config**: `~/.config/idnet/routing.json` gains top-level `"ObserveDns": bool`. Missing key reads as OFF and is omitted from the file when off (`WhenWritingNull`).
- **CLI** (same store, hot-reloaded):
  - `rules observe on|off` — flip capture mode; enabling prints a privacy note with the mirror path. It takes effect in every full-tunnel (non-exit-node) session.
  - `rules add-from-capture <nodeId|local> [--all | --domain a,b]` — read the disk mirror and append enabled domain rows sending through `<nodeId|local>` from every captured domain (`--all`) or a named subset. Exactly one selector required; an empty capture list is a reported no-op (non-zero exit).
> **UI:** `GET /api/domains` (with its family keys) and `rules add-from-capture` ship; the SPA's family table and export left with plan #144 and their dead code with spec #321 item 21 — the Traffic page's **DNS observation** sub-tab keeps the observe switch and the live observation panel (see Web UI below).

- **Web UI**: since plan [#144](https://github.com/idchrono/id-network/issues/144) the client SPA has **no capture table** — the rebuilt Traffic page kept only the Traffic rules and DNS observation sub-tabs, and the unmounted capture surface (family table, target picker, "add selected to the table" add-only save, `#capture-export`) was deleted with spec [#321](https://github.com/idchrono/id-network/issues/321) item 21. What stays in the SPA: the Traffic rules toolbar's **Observe DNS** switch (`#routing-observe-dns`, the `observeDns` flag; disabled with the page-level `#routing-inert` banner on a host without per-destination routing), and the DNS observation panel, which renders the 1 Hz stats frame's `capturedDomainCount` and the last few observed names. Turning captured names into routing rows is the CLI's `rules add-from-capture` (it reads the disk mirror); the live list itself is `GET /api/domains` below.
- **API**: `GET /api/domains` → `{ domains: [{ domain, count, firstSeenUtc, lastSeenUtc, suggestedPattern, domainGroup, groupSuggestedPattern }] }` — `domainGroup` is the family key and `groupSuggestedPattern = DomainRulePatterns.For(domainGroup)`, both server-side through the shared helpers so the UI shows exactly what lands in routing.json as a domain row's `match` (grouping itself is the UI's job; the disk mirror format is unchanged and the CLI's `add-from-capture` keeps per-name semantics); `POST /api/domains/clear` empties live registry + file mirror without reconnect.

# Dependencies & scope

- Built entirely on [per-domain exit routing](exit-node-domain-routing.md): same resolver, same pick path — capture mode only adds the wish flag and the history side-channel. No protocol or server changes; gateways are still ordinary advertised exit nodes.
- **Requires a forwarding session**: observation is fed by the forwarding resolver's answers — since [#352](https://github.com/idchrono/id-network/issues/352) every non-exit session IS one (DNS egress is fixed), so there is no mode to switch and nothing to reconnect for; only an engine-internal `system` session (a degrade, the exit-role force) captures nothing, and a degraded session reports its failing layer as the inert reason ([client DNS egress](../system-dns/client-dns-modes.md)).
- A created row sends through the picked exit node; making it leave "this device" is a later edit that moves it into the Direct band ([local exit node](local-exit-node.md)).
- `PublicSuffixListTests` pin the family keys (the list's own test vectors, multi-part TLDs, wildcard/exception rules, missing/corrupt-resource fallback) and the `/api/domains` item projection. Engine-level integration tests (`DnsCaptureIntegrationTests`) cover install/teardown, the zero-kernel-changes guard (flag off + no rules ⇒ zone-only, redirection never called), mid-session hot flips without reconnect, and gateway-selection invariance.
