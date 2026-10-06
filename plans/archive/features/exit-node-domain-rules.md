---
type: feature
status: completed
created: 2026-10-02
completed: 2026-10-02
---

# Per-Domain Exit-Node Routing (Regex Rules + Default)

## Status: Completed (2026-10-02 — 4f3e0b5, 8c2ecbe, e9f0c7b)

## Summary

Let a full-tunnel client route internet traffic through different exit-nodes by destination domain, matched with user-defined regular expressions, plus a persisted "default" exit-node as the fallback. With several gateways in the mesh (e.g. an RU node and a EU node), `*.ru` can leave through the RU node while everything else uses the default. Settings are machine-local (`~/.config/idnet/routing.json`, next to LAN-bypass subnets), hot-reloaded without reconnect, edited from the web UI or CLI. v1 = Linux desktop; no protocol changes and no server changes — this deliberately re-introduces client-side DNS observation that `cf34d97` removed *server-controlled* forwarding of: here it is opt-in per machine (only when at least one regex rule exists) and feeds a local IP→domain map instead of making the mesh a DNS authority.

## Context

- **Data path today.** Every desktop connection is full tunnel; foreign destinations are handed to `PickExitPeer()` in `OnTunPacketAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:365-428`, pick at :444): runtime-preferred → anchored first-advertised → any available. There is no per-destination selection and the client never sees domain names — foreign DNS goes to the system resolver, the local `DnsServer` answers only `*.idnet` and REFUSES everything else (`src/IdNet.Client.Core/Tunnel/Engine.cs:326-351`).
- **Single preferred gateway already exists** (archived plan `client-exit-node-selection.md`, commits f639c64, 83338ba): web UI dropdown → `POST /api/gateway/select` → `Engine.SelectGateway` (`src/IdNet.Client.Core/Tunnel/Engine.cs:154`) → `MeshNode.SetPreferredGateway` (runtime switch + server-side per-client memory only — lost on client or server restart, never persisted locally). `ConnectParams.PreferredExitNodeId` exists but is never populated by `DesktopApp.RequestConnect` (`src/IdNet.Client.Core/App/DesktopApp.cs:278-286`).
- **DNS forwarding was removed 3 days before this plan** (cf34d97 "Remove DNS forwarding from server and clients"): the mesh no longer forwards foreign queries through a server resolver; desktop keeps the zone-only local resolver and never redirects system DNS. This feature must not resurrect that: no `Registered.Dns`/`DnsPolicy` dependency, no server listener — upstreams come from the machine's own `/etc/resolv.conf`, and redirection is installed only while regex rules are active.
- **Ready-made building blocks:**
  - `DnsServer` already supports upstream forwarding (`ForwardMode.Direct/Tunnel/Doh`) with response parsing that yields question name + A records (`src/IdNet.Core/Dns/DnsServer.cs:123-156`, :424-476) — it just needs an observer callback for forwarded answers.
  - `DnsRedirect` (iptables nat chain `IDNETDNS`: REDIRECT host udp/tcp 53 → local resolver port, with `-d <overlay> -j RETURN` loop avoidance) is fully written but only ever *removed* (`src/IdNet.Core/Net/DnsRedirect.cs`; removal already wired into `cleanup-routing` via `NetConfig.CleanupRouting`, `src/IdNet.Core/Net/NetConfig.cs:97-102`).
  - `SocketMarking.TryMark` + the existing fwmark rule (`Rt.PrioMarked`, `MeshNode.SocketMark = 0x4944`) already route idnet's own sockets out the physical NIC in full-tunnel mode — reusable for the resolver's upstream socket.
  - `RoutingSettings` is the machine-local settings file with web API `/api/routing` (`src/IdNet.Client.Core/Storage/RoutingSettings.cs`, `Web/RoutingEndpoints.cs`) but has no hot-reload; `AccessRuleStore` shows the exact pattern to copy: FileSystemWatcher + debounce + atomic tmp+move persist + shared policy object swapped in place so live sessions see edits on the next packet (`src/IdNet.Client.Core/Storage/AccessRuleStore.cs`).
- **Adjacent open plan:** `plans/features/exit-node-lan-access.md` adds *subnet*-based destination-aware exit selection at the same `OnTunPacketAsync` site. Both plans must agree on precedence (proposed: runtime preference → domain rules → advertised subnets → default/auto); coordinate when that plan lands, see Risks.

## Scope

**Included (v1):**
- Settings model in `routing.json`: an `exitNodes` block — persisted **default exit-node** (`nodeIdHex | null`) and an ordered list of regex rules `{id, pattern, gateway}`; first matching rule wins, default is the fallback when no rule matches. Regexes validated (compiled) at save time with a clear error on failure.
- Hot-reload: `routing.json` watched like `access-rules.json`; edits apply to the live session without reconnect (shared compiled policy object swapped in place).
- **Phase 1 — default exit-node:** applied per connect/reconnect from settings; runtime UI selection (`/api/gateway/select`) still overrides it for the session and clearing returns to rules/default. `ActiveGatewayNodeId` / web UI status reflect what is actually being used (policy-aware, not just anchor/auto).
- **Phase 2 — domain routing:** local resolver becomes a forwarding resolver when ≥1 rule exists: upstreams captured from `/etc/resolv.conf` at session start, forwarded answers recorded in an IP→domain map with TTL expiry; `IDNETDNS` nat redirection installed on Linux so the machine's DNS flows through it (marked upstream socket escapes both the redirect and the full-tunnel table).
- Core hook: one optional delegate on `MeshNode.Options` (`Func<IPAddress, IReadOnlyList<string>?>? GatewayCandidatesFor`) consulted in `OnTunPacketAsync`; resolution order = runtime preference → first *alive* candidate from policy (rules in file order, then default) → existing anchor/first-available tail. No opinion (null/empty/no match) ⇒ behavior byte-identical to today.
- Web UI: routing page gains an "Exit nodes" section — default select + rules table (pattern input, gateway dropdown fed by `/api/gateways`), saved through the extended `PUT /api/routing`.
- CLI: `idnet-client-linux exit-rules list | add <nodeId> --pattern '…' [--before ruleId] | remove <ruleId>` and `exit-rules default set|clear`, editing the same file (hot-reloaded by a running instance), mirroring the `access-rules` command shape.
- Tests: unit (settings round-trip + validation, IP→domain map TTL/multi-domain/sweep, policy candidate ordering & dead-gateway fall-through, DnsServer observer, `DnsRedirect.InstallCommands` mark-exclusion placement) and integration on the existing two-node mesh fixture (mapped domain's traffic reaches the rule's gateway; unmatched goes to default; dead rule-gateway falls through).

**Excluded:**
- macOS / Windows DNS interception (their redirect mechanisms — pf / WFP — are v2; settings + Core hook land shared so only the platform layer is missing there). Android out of scope.
- A device running as an exit-node itself (`--exit-node`): it does not full-tunnel its own traffic, so domain routing does not apply to its local flows (documented, no code).
- Routing DNS queries themselves per-domain (chicken-and-egg: the IP is unknown before resolution) — foreign DNS always egresses via the marked direct path; see Risks.
- SNI/Host-based proxy mode ("variant B") — separate future plan if wanted.
- Server-side rule storage/push, IPv6 (overlay plane is IPv4-only), per-rule statistics beyond existing exit traffic counters.

## Acceptance Criteria

Phase 1:
- [ ] `routing.json` with only `exitNodes.default` set routes all internet traffic through that node after connect and after auto-reconnect; file survives restarts; invalid regex / empty gateway rejected at save (web UI + CLI) with a clear message.
- [ ] Selecting another gateway in the web UI dropdown overrides the default for the session without reconnect; clearing the selection returns to rules/default behavior. `/api/state` `activeGateway` and the status line show the policy-resolved node, not just anchor/auto.
- [ ] Default points at an offline/unknown node → traffic falls back exactly as today (anchor / first available); no error spam.

Phase 2:
- [ ] With ≥1 rule saved, connecting installs `IDNETDNS` redirection and a forwarding local resolver; disconnecting and `cleanup-routing` remove it again (`iptables -t nat -S IDNETDNS` empty afterwards). No rules ⇒ zero kernel changes vs today (no chain installed).
- [ ] The machine's normal DNS keeps working while connected: foreign names resolve through the captured upstreams, `*.idnet` still answered from the live directory; resolver's own upstream queries do not loop into themselves (mark exclusion verified in a test of `InstallCommands`).
- [ ] End-to-end on the two-gateway fixture: rule `(example\.ru)$ → gw2`, default gw1 — a TUN packet to an IP previously resolved for `a.example.ru` is delivered through gw2, one for `b.other.com` (or unmapped) through gw1; asserted at the gateways' TUN sides.
- [ ] Rule's gateway offline → its domains fall through to the next matching rule, then default/auto (integration test).
- [ ] Editing rules in a running instance (file edit or CLI) changes routing within ~200 ms without reconnect; corrupt file keeps last good policy.
- [ ] One IP mapped from several domains: first matching rule by file order wins across all its names (unit + integration).
- [ ] Full test suite green on Linux (`dotnet test`), no regressions in existing DNS/routing tests.

## Approach

1. **Settings model** — `src/IdNet.Client.Core/Storage/RoutingSettings.cs`: extend the file shape with `ExitNodes { Default?: string, Rules: [{ Id, Pattern, Gateway }] }`; keep backward compatibility (missing key = empty policy; existing files untouched). Add a FileSystemWatcher + debounce exactly like `AccessRuleStore` and expose one shared compiled object `ExitRoutingPolicy` (`src/IdNet.Client.Core/Tunnel/`, new file): precompiled `Regex[]` in file order, `Default`; method `IReadOnlyList<string> Candidates(IReadOnlyCollection<string>? domains)` → matching rules' gateways in order + default last (deduped), or empty. Save path validates every pattern via `new Regex(pattern, IgnoreCase | CultureInvariant)` and rejects unknown/empty gateway ids; atomic tmp+move persist as today.
2. **Core hook** — `src/IdNet.Core/Mesh/MeshNode.cs`: add `Func<IPAddress, IReadOnlyList<string>?>? GatewayCandidatesFor` to `Options`; extract the pick into one method used by both paths: runtime preference (alive) → first alive gateway among policy candidates for the dst IP → anchored/first available. `OnTunPacketAsync` calls it with the destination; `ActiveGatewayNodeId` / `FireGatewaySelectionChanged` call it without a domain context so UI state matches reality. Null delegate or empty result ⇒ today's behavior unchanged (old binaries, no-rules machines).
3. **Engine wiring** — `src/IdNet.Client.Core/Tunnel/Engine.cs`: build the candidates closure from `RoutingSettings.Policy` + the session's IP→domain map; pass it in `MeshNode.Options`; apply default at connect via the same policy (do NOT seed `_preferredGatewayNodeId`, so runtime UI selection stays a distinct override); auto-reconnect already reuses captured params — extend capture to include the live policy reference.
4. **IP→domain map** — new `src/IdNet.Client.Core/Tunnel/IpDomainMap.cs`: thread-safe IP → list of (domain, expiry) entries; `Record(name, ips[], ttl)` from resolver answers (TTL clamped to a sane floor/cap), lazy + periodic sweep, `DomainsFor(ip)` returns all live names. Owned per session, disposed on teardown.
5. **Forwarding resolver** — `src/IdNet.Core/Dns/DnsServer.cs`: optional observer param `Action<string name, IReadOnlyList<IPAddress> ips, int ttl>? OnForwardedAnswer`, invoked after a successful forward when the response parses with A answers (zone/NXDOMAIN/SERVFAIL never fire it). Engine's `EnsureLocalDns` builds zone-only as today **unless** the policy has ≥1 rule: then upstreams = nameservers captured from `/etc/resolv.conf` at session start, `ForwardMode.Direct`, `socketMark = MeshNode.SocketMark`, observer → map.
6. **Linux platform layer** — `src/IdNet.Client.Linux/LinuxPlatform.cs`: new members `SetupDnsRedirect(int port)` / `TeardownDnsRedirect()` calling the existing `DnsRedirect.Install`/`Remove`; extend `DnsRedirect.InstallCommands` (`src/IdNet.Core/Net/DnsRedirect.cs:41-47`) with `-m mark --mark 0x4944/0xffffffff -j RETURN` as the first chain rule so the marked upstream socket escapes redirection (pure list — covered by a unit test). Engine order at session start: full-tunnel routes → capture resolv.conf → build forwarding resolver → install redirect; teardown in reverse. `IClientPlatform` gains the two members with no-op/refuse-by-name defaults for other platforms (`NoClientPlatform`, Mac/Win refuse until v2 implements them — same convention as `ExitNodeUnsupported`).
7. **Web API + UI** — extend `/api/routing` GET (add `exitNodes`) and PUT body `{ localSubnets?, exitNodes? }` in `src/IdNet.Client.Core/Web/RoutingEndpoints.cs`; routing page (`Web/static/app.js`, `index.html`) gains the "Exit nodes" section: default select + rules table with pattern input and gateway dropdown from `/api/gateways`, save button, inline validation errors.
8. **CLI** — new `src/IdNet.Client.Core/Cli/ExitRulesCommand.cs` wired in `ClientHost.RunAsync` next to `access-rules`; edits the shared file directly (running instance hot-reloads it); usage text updated in each platform's `Program.cs`.
9. **Tests** — extend `tests/IdNet.Tests`: `RoutingSettingsTests` (round-trip, validation, legacy-file compat), new `IpDomainMapTests`, policy ordering tests, DnsServer observer test alongside existing `DnsServerTests`, `InstallCommands` mark-exclusion assertion, and a two-gateway integration case in the style of `MeshConnectivityTests`/`IntegrationTests`.

## Risks & Open Questions

- **Re-introducing DNS redirection after cf34d97.** That commit removed *server-controlled* mesh-wide forwarding; this feature is opt-in per machine (chain installed only while ≥1 rule exists), local-only, and touches no protocol/server surface. If the owner wants zero system-DNS interference ever, phase 2 can ship behind an explicit `exitNodes.observeDns: true` flag instead of "rules present" — decide before implementation; default in this plan is rules-present-implies-on (fewer toggles to explain).
- **DNS egress semantics change while connected.** Today foreign DNS rides the full tunnel and resolves from whichever gateway's uplink. With phase 2 active, marked direct upstream sockets resolve from *this machine's* uplink — domain names become visible locally (inherent to any client-side split-by-domain; same as clash TUN mode). Alternative: `ForwardMode.Tunnel` via the default gateway keeps DNS inside the mesh but couples resolution availability to that node and adds a hop. v1 = direct+mark (simpler, policy-independent); tunnel mode noted as follow-up if privacy of queries matters more than simplicity.
- **Apps bypassing local DNS** — built-in DoH (Chrome), hardcoded IPs: their flows never enter the map and fall back to default/auto. Documented limitation; variant B (SNI proxy) is the future mitigation, out of scope here.
- **Shared/CDN IPs.** One IP can carry several domains; all mapped names are evaluated against rules in file order — first match wins. Last-resolved-name staleness bounded by TTL expiry. No fix needed beyond documentation + tests.
- **resolv.conf churn** (NetworkManager/systemd-resolved): upstreams captured once per session start; mid-session changes apply on next reconnect. Loopback stub resolvers (`127.0.0.53`) work as marked upstream targets — no special-casing, but covered by a test note.
- **Code-site collision with `exit-node-lan-access.md`.** Both plans hook destination-aware selection in `OnTunPacketAsync`. Proposed precedence: runtime preference → domain rules → advertised subnets → default/auto. Whichever plan lands second must adapt to the shared resolution method from step 2; flag at review of that plan.
- **ReDoS / pathological patterns.** User-local only (their own machine), but cap pattern length (~512 chars) and compile with `Timeout`-safe options where available; invalid = rejected at save, so nothing unvalidated ever reaches the packet path.
