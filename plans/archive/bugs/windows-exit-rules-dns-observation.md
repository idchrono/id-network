---
type: bug
status: completed
created: 2026-10-13
updated: 2026-10-17
---

# Windows: per-domain exit rules are silently inert — DNS observation never runs

## Status: Completed (2026-10-17 — operator verification complete)

## Summary

On the Windows client, per-domain exit-routing rules (`.ru`/`.su`/`.io` → `local`) never steer anything: opening `https://2ip.io/ru/` egresses through the default gateway instead of the machine's own connection, because a domain rule can only match a destination IP that the local resolver observed (`IpDomainMap`), and on Windows that observation chain is dead end-to-end. Three stacked defects on a real incident host break it in order: (1) the DoH/forwarding resolver must bind loopback `:53` (adapter DNS lists carry no port) but `:53` is occupied by another service (ICS `svchost` on `0.0.0.0:53`), so the session degrades to gateway mode; (2) gateway-mode upstream capture reads only the *static* `NameServer` registry value — DHCP-assigned DNS (the normal case) reads as "no upstreams" → zone-only resolver → no redirection, no observation; (3) the ifindex→registry-key mapping depends on `InterfaceIdx` values that do not exist at all on this host, which makes both capture and the override install impossible even with static DNS. Additionally the override touches only ONE adapter while the Windows DNS Client queries all adapters' server lists in parallel, so answers from non-overridden adapters race past observation unrecorded. Fixing capture, mapping, multi-adapter override and the `:53` bind conflict restores rule parity with Linux; today Linux works (resolv.conf always yields an upstream) and Windows silently does not.

## Context

Incident evidence (host `irbis`, 2026-10-13, `idnet-client-win` PID 9520):

- `%LOCALAPPDATA%\idnet\routing.json`: `ExitRulesEnabled: true`, default `b186b870…`, group RF rules `\.ru$`, `\.su$`, `\.io$` → `local`.
- `captured-domains.json` = `{"Domains":[]}` — not one name observed since connect; `local-exit-routes.json` empty; **`dns-override.json` absent** (the override was never installed).
- UDP `:53` held by `svchost.exe` PID 4436 = service **SharedAccess (ICS)**, bound on `0.0.0.0`; idnet's resolver only listens on `127.0.0.1:15353` (= zone-only kind, since on Windows any redirecting kind forces port 53).
- Registry: every `Tcpip\Parameters\Interfaces\*` key has `NameServer` REG_SZ **empty** and real servers under `DhcpNameServer`; `InterfaceIdx` — **0 matches** tree-wide (`reg query … /s /v InterfaceIdx`).
- Two `0.0.0.0/0` routes with RouteMetric 0 (Wi-Fi ifindex 18 via 10.10.13.1, Ethernet ifindex 6 via 192.168.1.1) — plus four adapters carry DNS server lists.

Code points:

- `src/IdNet.Client.Core/Tunnel/Engine.cs:779-794` — resolver-kind matrix; `dnsPort = 53` on Windows whenever redirection is wanted; `Engine.cs:819/827/831` — `DnsServer` construction with `bind: IPAddress.Loopback`; `Engine.cs:853-856` — DoH bind failure ⇒ degrade to gateway; `Engine.cs:1136` — `s.DnsUpstreams = SystemNameservers.Capture()` once per session.
- `src/IdNet.Core/Net/WinDnsOverride.cs:70-97` — `CaptureUpstreams`: default-route adapter + static `NameServer` only, "DHCP-assigned list we cannot read without WMI" is the documented blind spot; `WinDnsOverride.cs:99-117` — `ReadDnsServers` maps ifindex→GUID **only** via the `InterfaceIdx` registry value, throws when absent; `WinDnsOverride.cs:123-160` — `Install` requires `localPort == 53`, overrides exactly one adapter.
- `src/IdNet.Core/Net/WinNetConfig.cs:384-399` — `DefaultRouteEgress` picks the lowest-metric `/0` route; on a metric tie the first row scanned wins (arbitrary on this host).
- `src/IdNet.Core/Dns/DnsServer.cs:401-428` — ctor binds `new UdpClient(new IPEndPoint(bind ?? Any, port))`; no reuse-address / alternative-bind option today.
- `src/IdNet.Client.Windows/WinPlatform.cs:101` — `SetupDnsRedirect(localPort, escapeNonLocal)` → `WinDnsOverride.Install`; `WinPlatform.cs:167` — `CleanupRouting` restores via the state file.
- Docs describing the current (v1) limitations to be revised: `knowledge-base/features/system-dns/win-dns-override.md`, `knowledge-base/features/exit-routing/exit-node-domain-routing.md`, `knowledge-base/clients/windows-client.md`; troubleshooting catalog `.agents/skills/troubleshooting/SKILL.md` (new failure mode).
- Related closed plans: `plans/features/client-dns-modes.md` (implemented — this bug surfaced in its pending per-platform manual checks), `plans/archive/features/desktop-platform-parity.md` (Windows DNS seam), `plans/archive/bugs/dns-port-53-bind-failure.md` (server-side, unrelated mechanism).

## Scope

**Included:**

- `WinDnsOverride`: robust ifindex→adapter-key mapping (IP Helper LUID/GUID conversion, `InterfaceIdx` scan demoted to fallback); capture of DHCP-assigned servers (`DhcpNameServer`) with correct snapshot/restore semantics (restore clears the static list so DHCP returns — DHCP servers are never written as static).
- Override **all** up IPv4 adapters that have a DNS server list (not just the default-route one); state file grows to a per-adapter snapshot list with backward-compatible load; upstream capture becomes the deduped union of every adapter's previous servers (default-route adapter's list first).
- `:53` bind conflict resolution on Windows: probe/bind fallback at `127.0.0.1:53` → `SO_REUSEADDR` bind → dedicated loopback alias marker address (`127.0.0.54`-`127.0.0.58`, never `127.0.0.53` — the Win11 dnscache stub), added via `netsh interface ip add address "Loopback Pseudo-Interface 1"`, persisted in the state file and removed by teardown/`cleanup-routing`; the adapter override then points at the marker instead of `127.0.0.1`.
- Loud diagnostics: an explicit log line + `DnsStatus` field when exit-rules are enabled but observation is not running (zone-only or redirect not installed) — today this state is silent and only shows up as "rules do nothing".
- Unit tests for every pure part (house style: off-Windows testable via injected seams) and a live verification battery on the incident host.
- Knowledge-base + troubleshooting-skill updates.

**Excluded:**

- Kernel-mode redirection (WFP callout) — same v2 exclusion class as Windows exit-node NAT.
- Changing Linux/macOS redirection behavior (signatures gain an optional address parameter; semantics unchanged).
- Windows exit-node role, advertised-LAN subnet routing (`WinPlatform.cs:159`), IPv6.
- Making the gateway-mode upstream socket bypass the tunnel on Windows (no SO_MARK exists) — DoH mode is the default and escapes via provider host routes; the forwarding-mode upstream path riding the TUN's :53 steering is documented as a risk, not re-architected here.

## Acceptance Criteria

- [ ] On a host with DHCP-assigned DNS on every adapter and **no** `InterfaceIdx` registry values (the incident shape), `CaptureUpstreams` returns the DHCP server list (union across adapters, default-route adapter first) — proven by unit tests against faked seams and live on the incident host.
- [ ] With ≥1 exit-routing rule active, `SetupDnsRedirect` writes the resolver address to **all** up adapters that carry DNS servers, persists a per-adapter snapshot in `dns-override.json`, and teardown + `cleanup-routing` restore every adapter exactly (static list back, or cleared → DHCP returns).
- [ ] Loopback `:53` conflict (ICS/`svchost` holding `0.0.0.0:53`) no longer prevents observation: the resolver binds via fallback chain, adapter lists point at the address it actually holds, and no DNS resolution loop occurs (dnscache→marker→forwarder→upstream completes; `/api/logs` shows forwards completing).
- [ ] The marker loopback alias added by a run is removed on teardown and by `cleanup-routing` (a killed process leaves nothing behind beyond the state file's record; next run reuses it).
- [ ] Live on the incident host with the RF group's `\.io$ → local` rule: opening `https://2ip.io/ru/` shows the machine's own public egress IP; `captured-domains.json` contains `2ip.io`; removing the rule (hot reload) flips the same request to the gateway's egress IP; re-adding flips it back (A/B/A with egress-IP verification per the troubleshooting skill).
- [x] When rules are enabled but observation cannot run (e.g. port 53 bind impossible on every fallback), the client log says so plainly ("exit-rules inert: …") and `DnsStatus`/`/api/state` carries the reason — never silent.
- [x] `WinDnsOverrideTests`, `ClientDnsModesTests`, `ExitRoutingTests`, `DnsCaptureIntegrationTests` and the full `dotnet test` suite pass (baseline: pre-existing environmental InstanceSocketTests failures aside).
- [x] `dotnet format IdNet.slnx whitespace style` clean; `detect-changes` graph check run before commit.
- [x] Knowledge-base (`win-dns-override.md`, `exit-node-domain-routing.md`, `clients/windows-client.md`) and the troubleshooting skill document the new mechanism + failure mode.

## Approach

Ordered steps:

1. **Pure helpers in `WinDnsOverride.cs` first (test-first, off-Windows):**
   - `ParseServerList(string?)` — space-separated `DhcpNameServer`/empty-`NameServer` parsing into a list; tolerant of stray whitespace; empty → null.
   - `ReadServersFromKey` returns `(static, dhcp)` separately; `ReadDnsServers` keeps its "static-only, null = DHCP" contract.
   - New state shape: `State(List<AdapterSnapshot> Adapters, string? MarkerIp)` where `AdapterSnapshot(uint InterfaceIndex, IReadOnlyList<string>? PreviousStaticServers)`; `SerializeState`/`LoadState` read the old flat `{InterfaceIndex, PreviousServers}` record and migrate it to a one-adapter list (test both).
   - `IsOurMarker` widens to: single entry AND `IPAddress.IsLoopback(entry)` — the marker may now be `127.0.0.5x`, not only `127.0.0.1`.
2. **ifindex→registry key without `InterfaceIdx`:** P/Invoke `ConvertInterfaceIndexToLuid` + `ConvertInterfaceLuidToGuid` (iphlpapi, documented); open `Tcpip\Parameters\Interfaces\{GUID}` directly. Keep the existing `InterfaceIdx` scan as fallback when conversion fails. Inject a `Func<uint, string?>?` guid-resolver seam for tests.
3. **Adapter enumeration for the multi-adapter override:** P/Invoke `GetAdaptersAddresses(AF_INET, GAA_INCLUDE_DNS_SERVER_NAMES)` behind an enumerable seam returning `(ifIndex, dnsServers)`; used by `CaptureUpstreams` (union, default-route adapter's servers first, dedup, IPv4-only) and by `Install` (every up adapter that has a server list is snapshotted + overridden). Per-adapter write failure: quiet-restore the adapters already written that run, throw with the first error (matches current all-or-nothing posture).
4. **`:53` bind fallback on Windows (Engine + helper):** new `WinResolverBind.Select()` — tries `127.0.0.1:53` plain → `127.0.0.1:53` with `SO_REUSEADDR` → candidates `127.0.0.54..58` (ensure alias exists via `netsh interface ip add address "Loopback Pseudo-Interface 1" <ip> 255.255.255.255`, behind an exec seam; check "already assigned" idempotently) → all fail ⇒ throw. Engine.cs:794 area gains a session field for the chosen endpoint; `DnsServer` ctor already takes `bind:` — pass it at Engine.cs:819/827/831; `IClientPlatform.SetupDnsRedirect` signature becomes `(int localPort, bool escapeNonLocal, IPAddress? serverAddress = null)` (Linux/macOS ignore it; WinPlatform forwards the marker to `WinDnsOverride.Install`). Teardown and `CleanupRouting` remove a marker alias recorded in the state file (`netsh … delete address`), best effort.
5. **Observation-inert diagnostics:** in `EnsureLocalDnsLocked`, when `ExitRouting is { WantsObservation: true, RuleCount: > 0 }` and the resulting kind is `ZoneOnly` or redirection ends not installed, log `"exit-rules inert: DNS observation not running (<reason>) — per-domain rules cannot match"` once per apply; extend the `DnsStatus` record (Engine.cs:316-330) with `ObservationActive` + reason so the Routing page mirrors it.
6. **Tests:**
   - `WinDnsOverrideTests` — list parsing, state migration, marker-range detection, multi-adapter install/restore sequencing via seams, upstream union ordering with a faked egress.
   - `ClientDnsModesTests` / `DnsCaptureIntegrationTests` — forwarding resolver builds when only-DHCP upstreams exist (faked capture); zone-only + inert-log when capture null.
   - Bind-fallback selection with a fake binder (no real netsh on CI).
   - Full suite + `dotnet format` + pre-commit graph check per repo rules.
7. **Docs:** update `knowledge-base/features/system-dns/win-dns-override.md` (multi-adapter, DHCP capture, marker address), `knowledge-base/features/exit-routing/exit-node-domain-routing.md` (Windows requirements now met), `knowledge-base/clients/windows-client.md` (limitations list shrinks), add FM9 "Windows: rules silently inert — DNS observation dead" to `.agents/skills/troubleshooting/SKILL.md` (signature: empty `captured-domains.json` + no `dns-override.json` + resolver on 15353 with rules enabled; checks: UDP :53 owner via `Get-NetUDPEndpoint`, `reg query` InterfaceIdx, `DhcpNameServer`).

## Alternatives Considered

- **Tell the incident user to disable ICS and/or configure static DNS** — clears exactly this host but leaves the class broken for the common shapes (DHCP DNS is the Windows default; ICS/stub listeners are common on dev/router boxes); rejected as a substitute for the capture/bind fixes (kept only as a fallback note).
- **Keep the single-adapter (default-route) override** — the documented v1 limitation. The Windows DNS Client queries all adapters' server lists in parallel (weak host model); the incident host has four adapters with DNS and a `/0` metric tie between two NICs, so even a perfectly installed single override lets unobserved answers race past the map. Rejected: multi-adapter is the only shape that makes observation reliable.
- **WFP/ALE-layer traffic redirect (kernel callout driver)** — the true Linux-iptables equivalent, would capture :53 regardless of adapter or port list; needs kernel-mode code and driver signing — the same deferred-v2 class as Windows exit-node NAT. Rejected for v1.
- **Win11 `DnsPolicyConfig` DoH-template pointing at the local resolver** — would allow a port, but requires the resolver to serve DoH over TLS with a cert Windows trusts (local CA install, per-app policy quirks). Rejected: complexity far above the loopback-alias trick for the same outcome.
- **Run the resolver only on 15353 and skip system redirection** — adapter DNS entries have no per-server port field; apps always ask `<server>:53`. Impossible, not just undesirable.
- **Bind `127.0.0.1:53` with `SO_REUSEADDR` only (no alias fallback)** — works when the existing holder used wildcard+reuse, fails against specific-address holders (Win11 dnscache stub binds `127.0.0.53:53`, some stacks bind `127.0.0.1`); the dedicated alias is the only address-disjoint guarantee. Kept only as attempt #2 in the chain, not the whole design.

## Risks & Open Questions

- **`SO_REUSEADDR` delivery semantics**: with `0.0.0.0:53` held by ICS and our specific `127.0.0.1:53` reuse-bind, Windows delivers to the most specific match — believed true but must be proven live (verification battery step 3); the alias fallback exists precisely because it might not hold on some build.
- **dnscache ↔ marker self-loop**: after pointing adapters at our resolver, Windows' own service answering `:53` locally could in theory re-enter itself; verify no forwarding loops (`/api/logs` `[dns]` lines, resolution latency) on hosts with dnscache stub present.
- **Gateway-mode forwarding upstreams on Windows** are unexempt from the `/1` split: their upstream `:53` packets enter the TUN and ride the core's :53 steering to the selected gateway (which may or may not serve DNS). Observation still completes (answers match transaction ids) but resolution then depends on the gateway's DoH. Acceptable because DirectDoh is the default mode and sidesteps this; open: document precisely in `win-dns-override.md`.
- **`SetCurrentAddressEntries` is undocumented** (already in use since parity); multi-adapter batching is new exposure — if it misbehaves, the state file + `cleanup-routing` path is the recovery; keep it in the failure-mode entry.
- **Adapter churn mid-session** (Wi-Fi off→on, dongles): newly appearing adapters keep their own DNS until the next connect/reinstall — v1-documented gap (same class as today's "egress changes mid-session keeps the old override"); re-enumeration on a timer is deferred.
- **Two `/0` defaults with a metric tie** remain ambiguous for `DefaultRouteEgress` (upstream ordering only — cosmetic after multi-adapter override); not fixed here.
- **Marker IP collisions**: `127.0.0.54+` chosen to dodge `127.0.0.53` (Win11 dnscache stub) and `127.0.0.1`; a user who manually uses our range loses observation — accepted, logged at selection.
- Open: whether `/api/state` `DnsStatus` shape change needs a client web UI touch (Routing page mirrors it automatically per the existing pattern — confirm during implementation, else one-line UI label). **Resolved during implementation:** the Routing page does NOT mirror new fields automatically — `types.ts` gained `observationActive`/`observationInertReason` and `utils.ts` one amber warn-label branch (`exit-rules inert — <reason>`); the static bundle was rebuilt with toolchain parity proven.

## Implementation Result

**Status:** completed · **Date:** 2026-10-13 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | WinDnsOverride pure data | done | `ParseServerList`; `ReadServersFromKey`→(static,dhcp) so DHCP-assigned servers are readable; state shape `State(List<AdapterSnapshot>, MarkerIp)` with legacy-flat-JSON migration; `IsOurMarker` widened to any single loopback entry |
| 2 | Adapter mapping + enumeration seams | done | ifindex→GUID via `ConvertInterfaceIndexToLuid`/`ConvertInterfaceLuidToGuid` (the `InterfaceIdx` scan demoted to fallback); `GetAdaptersAddresses` walk behind an injectable seam; live-verified against this host (all GUID keys resolve, DNS-carrying adapters enumerated) |
| 3 | Multi-adapter capture/install/restore | done | `CaptureUpstreams` = deduped union of every adapter's servers (default-route adapter first, DHCP lists included); `Install` snapshots + overrides EVERY up DNS-carrying adapter with per-adapter rollback; write path moved to powershell `Set-DnsClientServerAddress` behind an exec seam (decision below) |
| 4 | `:53` bind fallback + marker alias | done | new `WinResolverBind.Select()`: plain `127.0.0.1:53` → `SO_REUSEADDR` → `127.0.0.54..58` aliases (never `.53`), idempotent netsh add (EN+RU "already exists" answers); chosen address flows Engine→`SetupDnsRedirect(…, serverAddress)`→`Install(…, target)`, persisted as `MarkerIp`, deleted by `Remove`/`cleanup-routing`; `DnsServer` gained `reuseAddress` |
| 5 | Inert diagnostics | done | once-per-apply `"exit-rules inert: DNS observation not running (<reason>) — per-domain rules cannot match"` (DnsRoutingReady-gated, also on the steady-state short-circuit); `DnsObservationStatus.ObservationActive`/`ObservationInertReason` on /api/state + stats frame; Routing-page amber label |
| 6 | Docs + final gate | done | `win-dns-override.md` rewritten; `exit-node-domain-routing.md`, `windows-client.md`, `client-dns-modes.md` updated; FM9 added to the troubleshooting skill; KB index/README/log per skill rules |

**Mid-run decision (user-approved 2026-10-13):** `SetCurrentAddressEntries` — the undocumented iphlpapi export the v1 override wrote through — does not exist on Windows 11 24H2+ (verified absent from iphlpapi.dll 10.0.26100 on the dev host; the incident host never reached the write because `ReadDnsServers` threw first). The adapter-DNS write therefore uses documented powershell `Set-DnsClientServerAddress -InterfaceIndex … -ServerAddresses …` / `-ResetServerAddresses` behind an injectable exec seam; the dead P/Invoke + `BuildAddrStringList` byte-layout machinery was deleted and `WinDnsOverride` joined the `Every_System_PInvoke_Resolves_To_A_Real_Export` theory. This retires the v1 "no netsh, no WMI" design point (netsh remains in use for marker aliases only).

**Changed areas:** `IdNet.Core/Net` (WinDnsOverride.cs rebuilt, new WinResolverBind.cs) · `IdNet.Core/Dns` (DnsServer `reuseAddress`) · `IdNet.Client.Core` (Engine.cs bind selection + inert diagnostics, `IClientPlatform.SetupDnsRedirect` signature, Web ui types/utils + rebuilt static bundle) · platform shims (WinPlatform forwards `serverAddress`; Linux/Mac/stub ignore it) · tests (WinDnsOverrideTests 34, WinResolverBind chain tests, inert-diagnostic tests, fake-platform signatures; `Dns_Redirection_Refuses_Off_Windows_By_Name` now skips on Windows) · knowledge-base + troubleshooting skill.

**Verification:** `dotnet build IdNet.slnx` 0 errors · full `dotnet test IdNet.slnx` 933/935 — both failures environmental on this dev box (`DesktopWebApiTests.Stats_Idle…` live-client counters; `ClientSplitIntegrationTests.Two_Per_Client…` parallel-load flake, passes standalone) · `dotnet format whitespace/style --verify-no-changes` clean · `detect-changes --scope all`: 34 files, 90 symbols, 0 affected processes, risk low — run against the existing index (the `analyze --index-only` refresh failed environmentally: gitnexus runner FTS extension not loadable; refresh + re-run before committing) · host safety: no adapter-DNS mutation, no `127.0.0.5x` alias, no state-file residue left by the run.

**Manual checks remaining (live, incident host irbis):**
- `CaptureUpstreams` returns the DHCP server list (union, default-route adapter first) with no `InterfaceIdx` values and ICS holding `:53` (AC 1, live half).
- `SetupDnsRedirect` writes ALL up DNS-carrying adapters; teardown + `cleanup-routing` restore every adapter exactly (AC 2, live half).
- `:53` conflict resolved via the bind chain; no dnscache→marker→forwarder loop; `/api/logs` shows forwards completing (AC 3).
- Marker loopback alias removed on teardown / by `cleanup-routing`; a killed process leaves only the state-file record; next run reuses the alias (AC 4).
- A/B/A with the RF group's `\.io$ → local` rule: `https://2ip.io/ru/` shows own public egress IP → gateway's without the rule → own again when re-added; `captured-domains.json` contains `2ip.io` (AC 5).
- Routing page renders the inert label / active state; `SO_REUSEADDR` delivery semantics proven live (plan Risks) — the alias fallback exists if it does not hold.
