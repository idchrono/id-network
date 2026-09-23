---
type: feature
status: in-progress
created: 2026-09-21
---

# Extended Mode

## Status: In progress (partially implemented — 4720a7a, 2026-09-24)

**Done** (plan 1 + plan 2 scaffolding):
- `ConnMode.Extended` — a third connection mode (`split`/`full`/`extended`) persisted with the selection; web UI radio + extended panel.
- `ConnectParams.ExtendedMode` → `NetConfig.SetupExtendedRouting` on connect (and `TeardownExtendedRouting` on stop): table 200 gets `100.64.0.0/16` + default, local-subnet bypass, an `fwmark 0x4950 → table 200` rule, and the nftables `inet idnet` table with the `idnet_app_pids` / `idnet_domain_ips` sets and their marking chains (`idnet_app_mark` prio 98, `idnet_domain_mark` prio 97).
- `AppRule`/`DomainRule` models + stores (`~/.config/idnet/app-rules.json`, `domain-rules.json`), full CRUD via the web API (`/api/processes`, `/api/app-rules`, `/api/domain-rules`, `/api/dns-cache`) and the web UI (process picker, rule lists with enable/disable/delete, include/exclude domain rules).
- `DomainRuleEngine` (include/exclude matching, zone wildcards) and `DnsInterceptor` (local proxy on 127.0.0.1:1053, TTL-tracked cache) are implemented and unit-testable.

**Remaining** (the two runtime wires):
- Start `ProcessWatcher` on connect in extended mode (scan `/proc`, match rules, `AppRouting.UpdateAppPids`) — today the PID set is never populated, so per-app marking is scaffolding only.
- Start `DnsInterceptor` + `AppRouting.InstallDnsRedirect` on connect (resolve includes via mesh-DNS, excludes via system DNS, populate `idnet_domain_ips` with TTL) — today the domain IP set is never populated and the `IDNET_EXT_DNS` redirect is never installed.
- The `Session.Watcher`/`Session.Interceptor` slots and their teardown already exist in `Engine` — only the instantiation is missing.

Per-app and per-domain mesh routing for IdNet.Desktop. Select specific applications and domain zones to route through the idnet mesh; all other traffic remains untouched. Extends the existing Proxy Mode infrastructure (`SO_MARK`, `Rt.Table`, policy routing).

## Plan 1: Per-Application Rules

### Concept

Use `nftables` to mark traffic of specific processes by executable name/path. Marked traffic is routed into the existing `Rt.Table` (200) via the same mechanism as Proxy Mode.

### Backend

#### 1. Model `AppRule` (`IdNet.Desktop/AppRules.cs`)

```csharp
record AppRule(string Id, string Name, string? ExePath, bool Enabled);
```

Persisted in `~/.config/idnet/app-rules.json` alongside profiles.

#### 2. Class `ProcessWatcher` (`IdNet.Desktop/ProcessWatcher.cs`)

- Reads `/proc/*/comm` and `/proc/*/exe` (readlink)
- Matches against rules by name or full path
- On PID set change, atomically updates nftables set via `nft replace element`
- Runs as a background task while rules exist and tunnel is connected

#### 3. nftables integration (`IdNet.Core/AppRouting.cs`)

- `SetupAppMarking(IReadOnlyList<AppRule> rules)` — creates nftables table `inet idnet`, chain, and dynamic set `@idnet_app_pids`
- Rule: `meta pid @idnet_app_pids meta mark set 0x4950` at priority 98, lookup table 200
- `TeardownAppMarking()` — removes table/chain/set
- `UpdateAppPids(IEnumerable<int> pids)` — atomic set replacement

#### 4. Extend `NetConfig`

- `SetupExtendedRouting(iface, localSubnets)` — base proxy routing + nftables scaffolding
- `TeardownExtendedRouting()` — cleanup nftables + ip rules
- Wire into `Engine.PumpAsync` / `TeardownAsync` gated on `ConnectParams.ExtendedMode`

#### 5. API endpoints (`ClientWebServer.cs`)

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/processes` | List running processes `{pid, name, exePath, cmdline}` |
| GET | `/api/app-rules` | Current app rules |
| POST | `/api/app-rules` | Add rule |
| PUT | `/api/app-rules/{id}` | Toggle enabled/disabled |
| DELETE | `/api/app-rules/{id}` | Remove rule |

#### 6. Engine integration

- `ConnectParams` gains `bool ExtendedMode`
- On connect: `NetConfig.SetupExtendedRouting()` + start `ProcessWatcher`
- On disconnect: stop watcher + `NetConfig.TeardownExtendedRouting()`

### Frontend (`app.js`, `index.html`)

- New radio button "extended" in connection mode selector
- "App Rules" panel with "Select App" button
- Modal: searchable process list from `/api/processes`, checkboxes, "Add selected"
- Active rules list with enable/disable toggle and delete
- SSE event `app-rules` for live updates

---

## Plan 2: Domain & Zone Rules

### Concept

DNS-based routing: intercept DNS queries, resolve matching domains through mesh-DNS, dynamically add resolved IPs to an nftables set for routing. Zone rules (`.example.com`) use wildcard matching.

### Backend

#### 1. Model `DomainRule` (`IdNet.Desktop/DomainRules.cs`)

```csharp
record DomainRule(string Id, string Pattern, DomainRuleType Type, bool Enabled);
enum DomainRuleType { Include, Exclude }
```

- `Pattern`: `"example.com"` (exact) or `".example.com"` (zone = all subdomains)
- Persisted in `~/.config/idnet/domain-rules.json`

#### 2. Class `DomainRuleEngine` (`IdNet.Desktop/DomainRuleEngine.cs`)

- Sorted rule list: exclude first, then include by specificity
- `Match(string domain) -> (bool shouldRoute, string matchedPattern)`
- `.example.com` matches `sub.example.com`, `a.b.example.com`
- `example.com` matches only `example.com` (no subdomains)

#### 3. Class `DnsInterceptor` (`IdNet.Desktop/DnsInterceptor.cs`)

- Local DNS proxy on `127.0.0.1:<port>` (e.g. 1053)
- Intercepts DNS from marked processes (via iptables REDIRECT of port 53)
- Logic per query:
  1. Check rules: exclude takes priority over include
  2. Include match → resolve via mesh-DNS (marked socket to profile DNS servers)
  3. Exclude or no match → resolve via system DNS
  4. Return answer to client + add IP to nftables set `@idnet_domain_ips`
- A records only (mesh is IPv4-only)

#### 4. nftables domain IP set

- Set `@idnet_domain_ips` type `ipv4_addr` with `interval` flag for CIDR aggregation
- Rule: `ip daddr @idnet_domain_ips meta mark set 0x4950` (priority below app-pid rule)
- TTL-based eviction: each IP stored with DNS TTL, background task expires stale entries

#### 5. API endpoints

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/domain-rules` | Current domain rules |
| POST | `/api/domain-rules` | Add rule `{pattern, type}` |
| PUT | `/api/domain-rules/{id}` | Toggle / type change |
| DELETE | `/api/domain-rules/{id}` | Remove rule |
| GET | `/api/dns-cache` | Resolved IPs (debug) |

#### 6. Engine integration

- On connect in Extended Mode: start `DnsInterceptor` + configure redirect rules
- On disconnect: stop interceptor + remove redirect + flush domain IP set

### Frontend

- "Domain Rules" section in Extended Mode panel
- Two sub-lists: Include Zones/Domains and Exclude Zones/Domains
- Add form: pattern input + type dropdown (include/exclude) + "apply to subdomains" checkbox (auto-prefix `.`)
- Visual zone tree, conflict highlighting (exclude inside include)
- Live DNS cache viewer

---

## Implementation Order

| Phase | Scope | Dependencies |
|-------|-------|--------------|
| 1 | `AppRule` model + storage + API | None |
| 2 | `ProcessWatcher` + nftables app-pid set | Phase 1 |
| 3 | `NetConfig.SetupExtendedRouting` + Engine integration | Phase 2 |
| 4 | Frontend: process selector + app rules panel | Phase 3 |
| 5 | `DomainRule` model + `DomainRuleEngine` | None |
| 6 | `DnsInterceptor` + nftables domain-ip set | Phase 5 |
| 7 | DNS redirect for marked processes | Phase 2 + 6 |
| 8 | Frontend: domain rules panel + DNS cache viewer | Phase 7 |

Phases 1–4 and 5–6 can proceed in parallel. Phase 7 merges both tracks.
