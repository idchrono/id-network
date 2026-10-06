---
type: feature
status: completed
created: 2026-10-05
completed: 2026-10-06
---

# Captured Domains Grouping (Per-Domain Rules Cover All Subdomains)

## Status: Completed (2026-10-06 — d669148; full suite 680/680 green on Linux, verified same day)

## Summary

The "Captured domains" panel lists every captured name flat, and each selected row becomes one narrow rule (`(?:^|\.)name$`). This feature groups the list by registrable domain — `mail.google.com` + `www.google.com` collapse under a `google.com` family header — so checking ONE family adds a single parent-domain rule that covers all of its subdomains at once. That turns "curate 40 CDN/telemetry subdomain rows" into one click per real site. Web UI only; the CLI's `add-from-capture` keeps today's per-name semantics in v1. Resolves the open question deferred to v2 by plan exit-node-domain-capture ("auto-suggest collapsing *.x families").

## Context

- **What exists.** Capture mode is implemented (plan exit-node-domain-capture, commit f26f671): a per-session registry in `IpDomainMap` (count + first/last-seen, 10k LRU), disk mirror `~/.config/idnet/captured-domains.json`, and web API `GET /api/domains` returning the flat list with each item's `suggestedPattern` from the ONE shared generator `DomainRulePatterns.For(name)` = `(?:^|\.)name$` (matches the name and its subdomains, never a parent).
- **The UI today.** Routing page → "Captured domains" section (`#capture`, index.html:141): filterable checkbox table (~2 s polling), target picker (rule group or raw gateway), "add selected to rules" appending one rule per checked row into the existing editor and saving through `PUT /api/routing` (app.js ~966-1092).
- **The pain.** One app run resolves hundreds of subdomains under a handful of registrable domains; adding them individually is exactly what the capture plan's Risks section predicted would hurt.
- **Why PSL, not last-two-labels.** The group key must be the REGISTRABLE domain (eTLD+1). Last-two-labels alone groups `mail.bbc.co.uk` under `co.uk`, and a family rule for that key (`(?:^|\.)co\.uk$`) would route an entire TLD through the exit node on one click. The Public Suffix List is embedded as a resource in IdNet.Client.Core; if it is missing/corrupt we fall back to last-two-labels (never crash, never block capture).
- **Why nothing else moves.** A family rule is just an ordinary pattern produced by the SAME `DomainRulePatterns` generator applied to the group key — routing.json shape, rule semantics, precedence and hot-reload are untouched; no protocol/server changes.

## Scope

**Included (v1):**
- PSL in core: embedded resource with a snapshot of publicsuffix.org's list + a small parser for exact entries, wildcard (`*.x`) entries and exception rules (`!www.x`); API `Registrable(name)` → eTLD+1, or the name itself when it has no label above the suffix (apex stays apex; single-label names group under themselves). Fallback mode = last two labels on any load failure.
- Web API: `GET /api/domains` items gain `domainGroup` (the registrable key) and `groupSuggestedPattern = DomainRulePatterns.For(domainGroup)` — computed server-side by the shared helpers so what the UI shows is exactly what lands in routing.json, same invariant as today's `suggestedPattern`. No other endpoint changes; disk mirror format unchanged.
- Web UI: the capture table renders families — a group header row per registrable domain (checkbox + bold key + aggregate member count) with its member rows indented beneath it (existing columns); groups ordered newest-first by their most-recently-seen member, members keep server order inside. The filter matches family keys OR any member; select-all checks all visible FAMILY headers only — individual member checkboxes remain for fine-grained picks. "add selected to rules" with checked families adds ONE rule per family (pattern = `groupSuggestedPattern`) into the chosen target through the existing path: skip-if-pattern-exists idempotency, single save via `PUT /api/routing`, members of added families uncheck on success, toast reports how many domain rules were added/skipped.
- Hint text under the table updated to explain family rules (one click = whole subdomain tree) vs member rows (narrow per-name rule).

**Excluded:**
- CLI changes — `exit-rules add-from-capture` keeps `--all | --domain a,b` with today's per-name semantics.
- Rewriting, merging or deduping already-saved rules: adding a family never touches existing routing.json content; coexisting narrow + broad patterns stay legal (table order = match priority as always).
- PSL auto-update from the network — embedded snapshot only; staleness degrades to occasional mis-grouping.
- Server-side grouping/storage, Android client, confirmation dialogs for family adds.

## Acceptance Criteria

- [x] `Registrable` unit tests: `mail.google.com → google.com`; apex stays (`google.com → google.com`); multi-part TLDs (`a.b.co.uk → b.co.uk`, `bbc.co.uk → bbc.co.uk`); single-label names group under themselves; wildcard and exception entries honored per PSL semantics (test vectors from the list's own examples). With the embedded resource removed/corrupt, fallback returns last-two-labels without throwing.
- [x] `GET /api/domains` returns `domainGroup` + `groupSuggestedPattern` for every item, consistent with `DomainRulePatterns` (same generator as today's per-name pattern).
- [x] UI: a round capturing `mail.google.com`, `www.google.com`, `api.example.co.uk` renders two families (`google.com` ×2 members; `example.co.uk` ×1) newest-first; filtering by "mail" still shows the google family via member match.
- [x] Checking only the `google.com` header + a target → save adds exactly ONE rule `(?:^|\.)google\.com$` through `PUT /api/routing`, hot-applied without reconnect (traffic for any captured *.google.com name now leaves via that node); its members uncheck afterwards; re-adding toasts "already have a rule" and changes nothing.
- [x] Checking individual member rows still adds the narrow per-name rules exactly as before this change (regression guard).
- [x] A family whose `groupSuggestedPattern` already exists among current rules is skipped on add with today's toast semantics; no duplicate patterns ever land in routing.json.
- [x] Full test suite green on Linux (`dotnet test` — 2026-10-06: 680/680 passed, 0 failed), no regressions in DNS/routing/capture tests.

## Approach

1. **PSL** — new `src/IdNet.Client.Core/Tunnel/PublicSuffixList.cs` + embedded resource `src/IdNet.Client.Core/Tunnel/public_suffix_list.dat` (snapshot of publicsuffix.org's list; needs its own `<EmbeddedResource ... LogicalName="IdNet.Client.Tunnel.public_suffix_list.dat" />` in IdNet.Client.Core.csproj — the existing item only embeds `Web\static\**`): parse exact/wildcard/exception entries into a lookup (IDN rules converted to punycode — captured names arrive in that form); `Registrable(name)` walks labels from the right and takes the longest matching rule, an exception rule (`!a.x`) winning and dropping its leftmost label, no match = the implicit `*` rule (the TLD); eTLD+1 = one label above the suffix; fewer labels than that → name itself. Lazy-load once, thread-safe; any load failure switches to fallback mode (last two labels).
2. **API** — `DomainsEndpoints.cs` GET /api/domains projection gains `domainGroup = PublicSuffixList.Registrable(d.Domain)` and `groupSuggestedPattern = DomainRulePatterns.For(domainGroup)`. No other endpoint or file-format changes.
3. **UI** — app.js: bucket `state.capturedDomains` by `d.domainGroup`; render a header row (checkbox keyed on the group, distinct from member keys in `captureSelected` so poll re-renders preserve both selections) + indented member rows; select-all toggles visible family headers only; the `#capture-add` handler appends ONE rule per checked family via the existing `appendRuleToGroup` path with skip-if-exists over current patterns, then unchecks all members of added families and saves once through `saveExitNodes()` as today. style.css: header-row styling (the UI's CSS lives there, next to the rule-group header rows — not in index.html); index.html: updated hint paragraph.
4. **Tests** — tests/IdNet.Tests: new PublicSuffixList unit suite (cases above incl. fallback mode); extend the capture API/integration coverage for the two new response fields; save path itself is unchanged so no new persistence tests beyond field presence.
5. **Docs** — after implementation, update `knowledge-base/features/exit-routing/domain-capture-mode.md` (grouping surface + family-rule semantics) and the capture section of `knowledge-base/features/exit-routing/exit-node-domain-routing.md`, per repo convention.

## Risks & Open Questions

- **PSL snapshot maintenance.** The embedded list goes stale; for names under newly added multi-part suffixes the group key can be over-broad (e.g. `com.xx` instead of `b.com.xx`) until a re-snapshot — bounded by one TLD and visible in the UI before any click, unlike last-two-labels which is wrong on every such name today. Mitigation: fallback mode for load failure + a note documenting how to refresh the embedded resource.
- **Family-rule breadth is intentional but powerful.** One click routes an entire registrable-domain tree through the exit node; the hint text must say so explicitly. No confirmation dialog in v1 — consistent with today's row-adds being immediate and reversible (delete the rule).
- **Select-all semantics shift subtly** from "all rows" to "all visible families"; member-level picks remain available, documented in the UI hint.
- **Coordination.** None new: touches only the capture display/API surface plus rule creation through the existing save path; rules-override-gateway-pick and local-exit-node precedence are untouched (a family pattern is just another ordered regex).
