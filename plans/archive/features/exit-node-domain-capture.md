---
type: feature
status: completed
created: 2026-10-04
completed: 2026-10-05
---

# Domain Capture Mode (Observe-Only DNS + Bulk Rules from Captured Domains)

## Status: Completed (2026-10-05 — f26f671)

## Summary

Tooling for the iterative workflow "connect → run an app whose traffic is restricted → see which domains it requested → create exit-node rules for them → retest, repeat". It extends the already-implemented per-domain routing (plan `exit-node-domain-rules`) with three things: an **observe-only mode** that turns on DNS observation while zero rules exist (solving the chicken-and-egg), a **full session capture registry** of every unique domain resolved — with counts and first/last-seen timestamps, persisted to disk — replacing today's 10-entry display ring as the working surface, and **one-shot bulk rule creation** from that list via web UI (checkboxes → "add rules for gateway X") and CLI (`exit-rules add-from-capture`). No protocol or server changes; the TUN pick path is untouched.

## Context

- **What exists today.** The forwarding local resolver + system-DNS redirection (`IDNETDNS` on Linux, pf on macOS, adapter override on Windows) install only while `RuleCount > 0` (Engine.cs:426). Resolver answers feed the per-session `IpDomainMap`, whose display surface is a ring of the last **10** observations (`RecentLimit`) — no dedup, counts, or timestamps. That status rides the 1 Hz stats frame (`DnsObservationStatus`, Engine.cs:196) and renders in the routing page's `#dns-obs` box (app.js:506). Rules are added one at a time via CLI `exit-rules add <node> --pattern '…'` or the web UI rules table; both hot-reload through `RoutingSettings`' FileSystemWatcher (~150 ms) which swaps the shared compiled `ExitRoutingPolicy`, whose `Changed` event already re-applies the DNS plumbing mid-session without reconnect (Engine.cs:141-148).
- **The gap.** Observation requires ≥1 rule, but rules are created FROM observed domains — so a fresh machine cannot start capturing. And even with a placeholder rule in place, there is no full list of what an app resolved during its run and no way to turn that list into rules in one action.
- **Why the pick path stays untouched.** With zero rules `ExitRoutingPolicy.Candidates()` returns empty for every destination (no default either), so routing falls through to today's anchor/auto-pick byte-for-byte. This plan changes only WHEN the observation plumbing installs, plus display/persistence surfaces — no rule semantics, precedence, or packet-path code moves.
- **Housekeeping note.** `plans/features/exit-node-domain-rules.md` is implemented in code but still listed as open (status draft); this plan builds on it and does not modify its scope. Archiving that file is separate housekeeping.

## Scope

**Included (v1):**
- Observe flag: `observeDns` key in `routing.json` (missing = off, legacy files untouched), CLI `exit-rules observe on|off`, web UI toggle next to the DNS-observation box. Effective observation = master switch enabled AND (`RuleCount > 0` OR observe). Master `disable` still means no observation at all — existing semantics preserved.
- The compiled policy snapshot carries a derived `WantsObservation`; it joins the fingerprint so flipping only the flag fires `Changed` and re-applies plumbing hot, like rule edits do today.
- Capture registry in `IpDomainMap`: every unique domain resolved this session with query count + first/last-seen UTC; capped at 10k entries (LRU by last-seen); `Clear()`; cleared when a new observing session starts so each connect is a fresh capture round. Deliberately NOT TTL-expired — it is history for the user, separate from the routing IP→domain entries which keep their existing TTL behavior.
- Persistence: running instance writes `~/.config/idnet/captured-domains.json` (0600, atomic tmp+move, debounced ≤1 write/s) so one-shot CLI invocations and external scripts can read it; cleared with the registry on session start / Clear action.
- Web API: `GET /api/domains` → `{ domains: [{ domain, count, firstSeenUtc, lastSeenUtc, suggestedPattern }] }`; `POST /api/domains/clear`. Stats frame gains `capturedDomainCount` (badge without fetching the list).
- Pattern generator — one C# helper used by both API and CLI: for captured name `d`, pattern `(?:^|\.)(Regex.Escape(d))$` — matches `d` itself and any subdomain of it, never a parent. Unit-tested incl. subdomain/parent cases.
- Web UI (routing page, under the existing `#dns-obs` box): capture toggle; filterable table with checkboxes (domain / count / first seen / last seen); gateway dropdown fed by `/api/gateways`; "Add selected to rules" appends rows into the EXISTING rules editor and saves through the existing `PUT /api/routing` path — no new save endpoint. Polls `GET /api/domains` every ~2 s while visible; count badge from stats otherwise.
- CLI: `exit-rules observe on|off`; `exit-rules add-from-capture <nodeId> [--all | --domain a,b]` reads the capture file, computes each domain's suggested pattern with the shared helper, skips domains whose exact pattern already exists as a rule (idempotent re-run), appends the rest in ONE validate+persist call (new bulk method on `RoutingSettings`, mirroring `SetExitNodes`).
- Tests: unit + integration per Acceptance Criteria; full suite green on Linux.

**Excluded:**
- SNI/MITM capture for apps that bypass local DNS (built-in DoH, hardcoded IPs) — they remain invisible to any resolver-based observation; inherited limitation of the domain-rules plan, future variant B/C territory.
- Server-side storage/push of captures or rules, Android client, per-rule hit statistics beyond existing exit traffic counters.
- Any change to rule evaluation order/semantics, `OnTunPacketAsync` selection precedence, or `LocalExitRouter` behavior (zero-rule policy yields empty candidates exactly as today).
- Auto-grouping captured subdomains into parent-domain rules (e.g. collapsing 40 `*.cdn.example.com` names) — v1 shows them individually with counts; user picks what they want.

## Acceptance Criteria

- [ ] With zero rules, `exit-rules observe on` + connect installs the forwarding resolver AND system-DNS redirection: `DnsStatus` reports mode=forwarding and redirectInstalled=true (Linux: `iptables -t nat -S IDNETDNS` non-empty); routing behavior is byte-identical to today's auto-pick — integration fixture asserts gateway selection for unmapped IPs does not change.
- [ ] Toggling observe off/on mid-session removes/reinstalls the redirection within ~200 ms without reconnect (chain empty afterwards on Linux). `exit-rules disable` stops observation even with the flag set; re-enabling restores it per rules/flag state.
- [ ] No rules + observe off ⇒ zero kernel changes vs today (regression guard, same assertion style as the domain-rules plan's teardown check).
- [ ] While observing, every unique name the machine resolves appears in `GET /api/domains` and in `captured-domains.json` with count ≥ 1 and sane first/last-seen timestamps; "Clear" (UI or CLI) empties both live without reconnect. A new connect starts a fresh capture round.
- [ ] Web UI: selecting N domains + gateway, saving adds exactly N rules through the existing path; each generated pattern matches its own domain and subdomains but not the parent (unit test); hot reload applies them within ~200 ms — traffic for those names now leaves via the chosen node on a live session.
- [ ] `exit-rules add-from-capture <nodeId> --all` creates one rule per captured domain, skips domains already covered by an identical suggested-pattern rule, and is idempotent when run twice; running instance picks it up without reconnect.
- [ ] The capture registry stays bounded (10k LRU) under a chatty resolver and never affects routing: with active rules present, IP→domain TTL expiry still steers traffic exactly as before the change.
- [ ] Full test suite green on Linux (`dotnet test`), no regressions in existing DNS/routing tests.

## Approach

1. **Settings** — `src/IdNet.Client.Core/Storage/RoutingSettings.cs`: add `_observeDns bool?` (null = never set → off) to the file shape with `WhenWritingNull` so pre-feature files keep their exact shape; expose `ObserveDns` + `SetObserveDns(bool)` persisting and re-applying like every other mutation. Add a bulk `AddExitRules(gateway, patterns[])` (validate-all-then-one-persist) for the CLI's capture import.
2. **Policy** — `src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs`: snapshot gains `bool WantsObservation`; `Set(...)` takes it as a third argument; fingerprint includes it so flag-only flips fire `Changed`. `ApplyPolicyLocked` computes `_exitEnabled && (_exitRules.Count > 0 || _observeDns ?? false)`.
3. **Engine** — `src/IdNet.Client.Core/Tunnel/Engine.cs:426`: condition becomes `ExitRouting is { WantsObservation: true }`; log lines distinguish "observing for capture (no rules)" from routing mode. No other wiring needed — `OnExitRoutingChanged` already re-applies plumbing on any policy swap, and teardown/cleanup-routing removal paths are unchanged.
4. **Capture registry** — `src/IdNet.Client.Core/Tunnel/IpDomainMap.cs`: new per-domain record (count, firstSeenUtc, lastSeenUtc) in a concurrent structure updated from the existing `Record()` call site; 10k LRU cap by last-seen; `Clear()` and an ordered snapshot accessor. The Recent ring stays as-is for backward compatibility of the stats frame shape.
5. **Persistence** — running instance (Engine/DesktopApp, where the session's map is owned) writes `ConfigPaths.File("captured-domains.json")` debounced on registry change + final flush at teardown; same atomic tmp+move/0600 convention as routing.json; cleared when a session starts observing.
6. **Pattern helper** — small static in IdNet.Client.Core (e.g. `DomainRulePatterns.For(name)` → `(?:^|\.)` + `Regex.Escape(name)` + `$`); shared by the API response and CLI import so UI, file, and rules can never disagree; unit tests for exact/subdomain/parent/nested cases.
7. **Web** — new `src/IdNet.Client.Core/Web/DomainsEndpoints.cs`: GET /api/domains (reads active session's map + suggested patterns), POST /api/domains/clear; extend `DnsObservationStatus` with `CapturedDomainCount`; register alongside the existing endpoints.
8. **UI** — `Web/static/app.js` + `index.html`, routing page under `#dns-obs`: toggle (saved via extended `PUT /api/routing` body, one new optional field), table with filter input + checkboxes + select-all, gateway dropdown from `/api/gateways`, "Add selected to rules" inserting rows into the existing rules state and reusing its save handler (~app.js:802); ~2 s polling while visible.
9. **CLI** — `src/IdNet.Client.Core/Cli/ExitRulesCommand.cs`: new subcommands per Scope; usage string updated in each platform's Program.cs like today's commands.
10. **Tests** — extend `tests/IdNet.Tests`: RoutingSettings round-trip + legacy compat for the flag and bulk add; policy fingerprint matrix (enabled/disabled × rules 0/>0 × flag); capture registry dedup/count/cap/clear thread-safety; pattern generator cases; EnsureLocalDns install/remove with zero rules under observe on/off (incl. "no kernel changes" guard); two-node integration: connect with observe + zero rules → DnsStatus forwarding+redirect, captured list non-empty after a resolution, gateway pick unchanged for unmapped IPs.

## Risks & Open Questions

- **Capture-list noise.** A single app run can resolve hundreds of unique CDN/telemetry subdomains; the user must still curate. Mitigations in scope: counts column (high-frequency names stand out), filter box, 10k cap. Open question for v2: auto-suggest collapsing `*.x` families into one parent rule — deliberately not in v1.
- **Windows observe-only semantics.** With zero rules the adapter DNS override still points system DNS at loopback and queries are forwarded back to the captured upstreams — same behavior as today's rule mode, but now reachable without any rule. Acceptable (resolution outcome identical) but must be documented; teardown on disconnect/cleanup-routing already removes it.
- **Privacy of the capture file.** `captured-domains.json` records every name resolved while observing. It is machine-local only (0600, never sent anywhere), cleared per session and via Clear — document this in the UI/CLI output when observe turns on. Open question: auto-expire observe mode after N minutes? v1 = manual toggle only.
- **Coordination with open plans.** `exit-node-lan-access` and `local-exit-node` both hook destination-aware selection; this plan touches neither (zero-rule policy yields empty candidates, pick path byte-identical), so no new precedence questions arise — the coordination already tracked on the domain-rules README row is unaffected.
- **Stale sibling plan.** The implemented-but-unarchived `exit-node-domain-rules.md` remains in features/; keep this plan's Context note accurate if that file gets archived meanwhile (link target moves to archive/).
