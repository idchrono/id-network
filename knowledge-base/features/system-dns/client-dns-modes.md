---
type: Domain
title: 'Client DNS egress (fixed: forwarding through this device''s resolver)'
description: 'DNS egress is FIXED (#352): every non-exit session runs `dns-forwarding` whose chain is the `system` alias alone — foreign names are forwarded through this machine''s own detected DNS servers, detected and configured at connect on the #167 alias mechanism, and the platform''s system-DNS redirection is armed for the session. The user-facing mode choice, the DNS page and the routing.json `DnsMode`/`DnsProviders` keys are retired (stored values are ignored, the next save drops them); `system` survives only as an engine-internal state — the exit-node role''s force and the degrade target. The zone-only resolver is always up; DNS observation counts only a resolved name behind a PROVEN redirect.'
tags: [client, dns, doh, linux, macos, windows, android, openwrt]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-24T14:26:36Z }
sources:
  - id: spec-435
    resource: https://github.com/idchrono/id-network/issues/435
    title: 'DNS: DoH responses are buffered without a size cap — limit the body to one DNS message (65 535 bytes)'
  - id: doh-tests
    resource: tests/IdNet.Tests/DohClientTests.cs
    title: DohClientTests — the RFC 8484 request shape + wire round-trip, retry/timeout policy, error-only stats, the oversized-response cap (#435) and the UpdateUrl hot-swap, against a scripted in-memory handler
  - id: spec-434
    resource: https://github.com/idchrono/id-network/issues/434
    title: 'DNS resolver socket: the Windows `SIO_UDP_CONNRESET` tuning passed a code that is not that control code (`0x98000018` is `_WSAIOW(IOC_VENDOR, 24)`), so Windows refused it and the empty catch hid it — `0x9800000C` with a 4-byte `FALSE`, applied right after bind to the unconnected listening socket, one diag line when the tuning is refused'
  - id: spec-495
    resource: https://github.com/idchrono/id-network/issues/495
    title: 'OpenWrt: the DNS redirect proof probes `.invalid`, which dnsmasq answers locally under default `boguspriv` — probe the `.idnet` zone and retry across the dnsmasq restart'
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt): the dnsmasq upstream chain (UCI snapshot/restore) + WAN resolver detection (resolv.conf.auto / ubus, never dnsmasq''s loopback), proof through dnsmasq, LAN queries observed'
  - id: sysdns-openwrt
    resource: src/IdNet.Client.OpenWrt/OpenWrtSystemDns.cs
    title: OpenWrt detection — /tmp/resolv.conf.auto nameserver lines (%zone stripped, grammar-filtered), ubus network.interface.wan dns-server fallback, 5 s cache, never throws
  - id: openwrt-dns
    resource: src/IdNet.Client.OpenWrt/OpenWrtDns.cs
    title: OpenWrtDns — the dnsmasq upstream install/restore command builders + the openwrt-dns.json snapshot (noresolv + server list)
  - id: issue-358-local-network-card-retirement
    resource: https://github.com/idchrono/id-network/issues/358
    title: 'Remove the Local network card from the Traffic page — the rules table inherits its next-connect signal'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: the mode choice leaves the persisted shape, the forwarder build always expands the system alias, redirection is always armed for a forwarding session, the DNS page/nav item is gone and the LAN-bypass editor moves to the Traffic page'
  - id: spec-321-dns
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — items 6–8: .idnet zone match on a label boundary, the response parser skips the authority section and pointer-compressed owner names, TunDnsResponder shares DnsServer''s 32-query in-flight bound (DnsInFlightLimiter)'
  - id: dns-inflight-limiter
    resource: src/IdNet.Core/Dns/DnsInFlightLimiter.cs
    title: DnsInFlightLimiter — the 32-slot in-flight bound DnsServer's receive loop and TunDnsResponder.Consume share; over the bound a query is dropped and counted, never queued
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the macOS enforcement/proof contract: loopback:53 bind ladder, the active service DNS override, the system-resolver proof, restore from dns-override.json, and the pf rdr retirement'
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — ObservationActive requires a proven redirect (DnsRedirectProven), the inert-reason layer words, and the loopback self-test (kept for the kernel-translation platforms)'
  - id: issue-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics — DnsServer.ResolveAsync (the in-process twin of a UDP query over the shared AnswerAsync path, observation included) + DnsForwarder.ForwardTracedAsync (answering entry, cache flag)'
  - id: dns-resolution
    resource: src/IdNet.Core/Dns/DnsResolution.cs
    title: DnsResolution — Resolver (mesh-directory | forwarder | none), AnsweredBy, FromCache, Addresses, Error (#300)
  - id: issue-221-doh-private-only
    resource: https://github.com/idchrono/id-network/issues/221
    title: 'DNS forwarding: restrict plain-http DoH entries to private addresses (IpPrivacy table, grammar + load-filter Warn, shared 400 wording, UI mirror)'
  - id: core-ipprivacy
    resource: src/IdNet.Core/Net/IpPrivacy.cs
    title: 'The one plain-http private-destination table (#221, shared with #220)'
  - id: issue-134-drop-migration
    resource: https://github.com/idchrono/id-network/issues/134
    title: Remove the one-time dns-forwarding rename migration from routing.json
  - id: issue-167-system-dns
    resource: https://github.com/idchrono/id-network/issues/167
    title: 'System DNS as a live forwarder entry: the `system` chain alias + connect-time expansion, IClientPlatform.DetectSystemDns on every OS — since #352 the alias IS the whole chain'
  - id: issue-160-dns-observation
    resource: https://github.com/idchrono/id-network/issues/160
    title: 'Android: DNS observation feeding IpDomainMap — TunDnsResponder gains onForwardedAnswer, AnnounceConnect carries the sink, the record gate reads the wish live'
  - id: plan-144
    resource: https://github.com/idchrono/id-network/issues/144
    title: 'Client web UI: rebuild the SPA with Storybook primitives'
  - id: plan-137-degrade-announce
    resource: https://github.com/idchrono/id-network/issues/137
    title: 'Android: degrade to system DNS leaves carrier + responder baked — foreign names SERVFAIL when all DoH providers die (effective DNS shape announced)'
  - id: plan-135-dns-forwarding
    resource: https://github.com/idchrono/id-network/issues/135
    title: 'DNS forwarding: mixed DoH + plain DNS forwarder list with a one-time rename migration'
  - id: plan-131-dns-forwarder
    resource: https://github.com/idchrono/id-network/issues/131
    title: 'Client resolver: DNS response cache + ordered multi-provider DoH failover via DnsForwarder'
  - id: plan-102-ui-copy-dedupe
    resource: https://github.com/idchrono/id-network/issues/102
    title: 'Client web UI: repeated section hints, double card titles and duplicated name columns (dedupe pass)'
  - id: plan-state-to-action
    resource: https://github.com/idchrono/id-network/issues/72
    title: 'Client UX 2/4: from state to action — doctor entry, actionable errors, empty states, inline validation'
  - id: plan-import-only-profiles
    resource: https://github.com/idchrono/id-network/issues/20
    title: 'Clients: import-only profiles'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Connect-time entry-aware pre-resolution (plain entries skip DNS entirely), EnsureLocalDns mode matrix, DegradeToSystem, per-provider re-pin loop (plain entries skipped), DnsStatus (DnsProviders/DnsPinned, cache/stale/forward counters), announce of the EFFECTIVE mode + survivor pins (#137)
  - id: mode
    resource: src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs
    title: ClientDnsMode enum + wire names (ClientDnsModes) — DnsForwarding | System, Default = DnsForwarding since #352 (DNS egress is fixed; the constant only feeds the tolerant parses); System stays as the engine-internal state the exit role forces and a failing session degrades to
  - id: routes
    resource: src/IdNet.Client.Core/Tunnel/DohProviderRoutes.cs
    title: Provider route owner (direct host routes per provider, per-provider state file, CleanupLeftovers)
  - id: forwarder
    resource: src/IdNet.Core/Dns/DnsForwarder.cs
    title: The shared resolver pipeline (plan dns-doh-failover-cache) — TTL cache + single-flight + ordered provider failover + per-provider breaker + serve-stale
  - id: doh
    resource: src/IdNet.Core/Dns/DohClient.cs
    title: Pinned-endpoint seam, protectSocket (Android), UpdatePinnedAddresses, ResolveAddressesAsync (re-pin over DoH); the response buffer capped at one DNS message (MaxDnsMessageBytes 65 535, #435)
  - id: dnsserver
    resource: src/IdNet.Core/Dns/DnsServer.cs
    title: ForwardMode.Doh without upstreams = SERVFAIL (no plaintext fallback); ForwardMode.Direct = zone-only; Counters carry cache/stale hits
  - id: bind
    resource: src/IdNet.Core/Net/WinResolverBind.cs
    title: Windows :53 bind-fallback chain (plain → SO_REUSEADDR → marker alias)
  - id: providers
    resource: src/IdNet.Core/Dns/DohProviders.cs
    title: DoH preset table (cloudflare / google / adguard / https URL) + DefaultProviders chain — the machinery the fixed chain no longer points at (kept in Core by #352's implementation default; no UI door leads to it)
  - id: grammar
    resource: src/IdNet.Core/Dns/DnsForwarderGrammar.cs
    title: The one entry grammar — preset | the `system` alias (#167) | https URL | IPv4[:port] (TryParseEntry, plain-first read, loopback/any refused, Error() is the single 400 wording shared by settings/API/UI) — kept in Core for the forwarder engine (#352 removed no UI door to it)
  - id: plainclient
    resource: src/IdNet.Core/Dns/PlainDnsClient.cs
    title: Plain UDP/TCP forwarder transport (retries, timeout, TC→TCP, SO_MARK/protect seams, source-port bind seam — tests only since #341; SourceRangeWidth 16) — the transport the fixed chain's detected servers ride
  - id: routing
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: 'RoutingSettings — DNS egress is FIXED (#352): DnsMode/DnsProviders are read-only projections (DnsForwarding / ["system"]) for the connect params and the diagnostics; the persisted keys left the file shape (a load that still finds them logs ONE Warn naming the drop, the next save writes them away)'
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: 'GET/PUT /api/routing — the dnsMode/dnsProviders/systemDns keys are GONE (#352): GET emits no DNS slots, PUT ignores dnsMode/dnsProviders without error; the retired dohProvider/dohProviders keys are still refused BY NAME'
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: SPA utils — the DNS-mode helpers (dnsModeLineView, validateDnsEntry/dnsEntryTransport) left with the DNS page (#352); the routing-draft + reconnect-reason helpers stay
  - id: tunresponder
    resource: src/IdNet.Core/Dns/TunDnsResponder.cs
    title: TunDnsResponder/TunIp — Android's in-tunnel DNS responder (zone from the peer list, DnsForwarder over protected sockets, per-provider pin map — entry hosts only, plain entries never guard names, no UDP fallback)
  - id: droid
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: Android DNS baking at Establish from the engine-announced effective mode + survivor pins (#137 — the platform pre-resolves nothing itself), loopback ladder + TunDnsResponder(carrierAddress:) for loopback-rejecting devices; DetectSystemDns via ConnectivityManager LinkProperties (public since API 21 — every supported Android 8+, #167/#321)
  - id: platform-seam
    resource: src/IdNet.Client.Core/Platform/IClientPlatform.cs
    title: DetectSystemDns() DIM (default [] — an unknown platform refuses by absence; never throws) + the SystemDnsServer(Address, Source) record — bare grammar-valid IPv4 text, loopback/any/IPv6 never survive (#167)
  - id: sysdns-linux
    resource: src/IdNet.Client.Linux/LinuxSystemDns.cs
    title: Linux detection — resolvectl dns first (2 s), /etc/resolv.conf nameserver fallback (%zone stripped), 5 s cache; source labels where the answer came from
  - id: sysdns-macos
    resource: src/IdNet.Client.Mac/MacSystemDns.cs
    title: macOS detection — scutil --dns resolver blocks (nameserver[..] + if_index link label), 5 s cache
  - id: sysdns-windows
    resource: src/IdNet.Client.Windows/WindowsSystemDns.cs
    title: Windows detection — UP non-loopback adapters' DnsAddresses via NetworkInformation (per-NIC failure tolerated, no cache — no process spawn)
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Pinning, no-fallback, provider routes, exclusion, engine mode matrix, degrade-to-system, multi-provider failover/drop/degrade, per-provider re-pin, the #167 alias cluster — and since #352 the FIXED chain's positive shape (sole `system` alias + detection forwards through the detected servers); settings store covered by RoutingSettingsTests
  - id: issue-171-resilient-resolver
    resource: https://github.com/idchrono/id-network/issues/171
    title: 'Intermittent total DNS silence during a session — an unexpected socket error (Windows ICMP port-unreachable → SocketException 10054) killed the resolver receive loop unobserved; the loop now survives every exception with a throttled debug line + ReceiveErrors counter, and on Windows the resolver socket carries SIO_UDP_CONNRESET off (the control code itself corrected by #434)'
---

# Purpose

Every full-tunnel session (Linux, macOS, Windows, Android, OpenWrt) runs a resolver that answers `*.idnet` from the mesh
directory. What happens to every OTHER name is **FIXED** (#352): the session forwards foreign names out **this
machine's own connection through this device's detected DNS servers** — the `system` chain alias alone, expanded at
connect (#167's mechanism) — and the platform's system-DNS redirection (Linux
[IDNETDNS nat chain](dns-redirect.md), macOS [active-service DNS override](pf-dns-redirect.md), Windows
[adapter-DNS override](win-dns-override.md), OpenWrt the [dnsmasq upstream chain](../../clients/openwrt-client.md#dns-chain-openwrtdns--openwrtsystemdns)) is **always armed** for a forwarding session, so the machine's own
lookups reach that resolver. There is nothing to configure and nothing to pick: the mode and the chain left the
persisted shape entirely, so no stale config can resurrect the old behaviour.

The ENGINE still knows two states — the table below is the mode matrix, and only the first is the one a session
connects with:

| engine state | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `dns-forwarding` — **the fixed state**: every non-exit session connects with it (#352) | `ForwardMode.Doh` over the **DnsForwarder** — the chain is the `system` alias ALONE, expanded at connect into the detected plain :53 servers, **no plaintext fallback** | redirected (always armed) | out this machine's own connection — plain UDP/TCP :53 to the detected servers, first entry that answers wins | this machine's IP (at the detected servers) |
| `system` — an **engine-internal state only**: the exit-node role's force and the degrade target, never a choice | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |

An exit-node session never full-tunnels itself: the engine forces its effective mode to `system` (Engine.cs — a
process fact that stays), so zone-only resolver, no redirection, no provider pre-resolution or pin at connect, no
re-pin loop (`DnsStatus.DnsMode` reports it as such). No protocol or server changes — DNS egress is purely
client-side machine state. Android carries the same fixed shape in its `routing.json` settings
([Android client](../../clients/android-client.md#dns-fixed-egress)), answered by the in-tunnel
[TunDnsResponder](#android-the-fixed-egress-through-tundnsresponder).

**The user-facing choice is retired.** #352 removed the DNS page/nav item, the mode selector and the forwarder
chain editor from the SPA; `routing.json` no longer carries `DnsMode`/`DnsProviders` (a load that still finds the
keys IGNORES the values, applies the fixed behaviour and logs ONE `AppLog.Warn` naming the drop — a stored custom
chain is lost permanently, the log is the record; the next save writes the keys away, the [#5](https://github.com/idchrono/id-network/issues/5)
one-shot shape self-heal); `GET/PUT /api/routing` no longer carries the slots (a PUT naming `dnsMode`/`dnsProviders`
is ignored WITHOUT error — AC 6). `RoutingSettings.DnsMode`/`DnsProviders` survive as FIXED read-only projections
(`ClientDnsMode.DnsForwarding` / `["system"]`) — the connect params and the diagnostics read "what is configured"
and there is exactly one answer. The forwarder engine (`DnsForwarder`, the preset table, the entry grammar) stays
in `IdNet.Core` — it keeps serving the system chain, and the grammar's preset/URL/plain-entry machinery is kept by
the implementation default with no UI door pointing at it.

**Removed modes (history).** The former `tunnel-doh` (DoH through the tunnel) and `gateway` (system DNS steered to a
Dns-capable exit node) are gone along with all of their machinery — the exit-node DoH serving stack, the directory DNS
capability bit, the `DnsPolicy` push and the :53 steering rule ([wire protocol](../../core/wire-protocol.md)). A stored
removed name reads as the fixed default (the tolerant parse) and is rewritten on the next save; the strict API rejects it
([settings](#settings--api)).

**Renamed mode (history).** Plan dns-forwarding ([#135](https://github.com/idchrono/id-network/issues/135)) renamed
`direct-doh` → `dns-forwarding` and the `dohProviders` list → `dnsProviders`. The retired names have no readers any
more — [#134](https://github.com/idchrono/id-network/issues/134) deleted the one-time load migration, so a
`routing.json` still carrying them falls under the general rule for retired shapes: the unknown mode reads as the
default, the unknown list key as never-set, and the next save drops both
([#5](https://github.com/idchrono/id-network/issues/5)). The strict API still refuses the `dohProvider`/`dohProviders`
keys **by name** so old callers learn the names died.

**The `system` alias IS the chain.** Plan system-dns ([#167](https://github.com/idchrono/id-network/issues/167))
admitted one more chain entry: the literal `system` — not an address but *the DNS servers this machine's OS uses
right now*, expanded **at connect** so it keeps the apply-at-next-connect semantics (every connect re-detects; a live
session never re-follows). #352 made that alias the WHOLE chain: the stored shape is gone, the fixed chain is
`["system"]`, and the engine expands it into the detected plain :53 servers before the connect's provider setup (a
once-per-connect lazy snapshot). Detection never fabricates an entry: the grammar itself is the filter, so loopback
stubs (a systemd-resolved/ICS `127.x`), `0.0.0.0` and IPv6 never survive anywhere — they are at most absent, and the
zero-survivors case degrades the session to `system` (below). The read-only `systemDns` GET key that DISPLAYED the
detected servers left with the DNS page (#352) — detection now lives at the engine edge only.

# Settings & API

- **DNS egress is not a persisted setting any more** (#352) — `routing.json` carries no `DnsMode`/`DnsProviders`
  keys. `RoutingSettings` answers them as fixed projections (`DnsMode => ClientDnsMode.DnsForwarding`,
  `DnsProviders => ["system"]`) for the connect params and the diagnostics; a load that still FINDS the stored keys
  ignores the values (a stored `"system"` or a custom chain both read as the fixed behaviour) and logs ONE
  `AppLog.Warn` — `routing.json: the retired DNS egress keys (DnsMode/DnsProviders) were ignored — DNS forwarding
  through this device's resolver is now fixed; the next save drops the keys from the file` — while the save passes
  nulls so the keys never come back (the one-shot shape self-heal, next to the #283 retired keys
  ([store](../exit-routing/routing-settings.md))). `profiles.json` carries no DNS keys either: any `DnsMode`/
  `DohProvider` key found there is ignored on load and dropped on the next save.
- **Forwarder machinery kept in Core** — `DohProviders` (the preset table cloudflare/google/adguard +
  `DefaultProviders`), `DnsForwarderGrammar` (preset | `system` alias | https URL | private http URL |
  `IPv4[:port]`; `Error(entry)` is the single rejection wording) and the `DnsForwarder` pipeline all stay — the
  fixed chain's `system` alias parses through the same grammar and expands through the same connect path. The UI
  mirror of the grammar (`validateDnsEntry`) left with the DNS page (#352); nothing in the SPA accepts a forwarder
  entry any more.
- **Wire names** — `ClientDnsModes.DnsForwarding` (`"dns-forwarding"`) / `System` (`"system"`);
  `ClientDnsModes.Default` is `DnsForwarding` since #352 (the constant only feeds the tolerant parses that read a
  never-set or removed stored name); `TryParse` (strict) / `ParseOrDefault` (tolerant) / `ToWire()` stay for the
  engine's internal reads and the stats frame.
- **API** — `GET /api/routing` emits NO DNS slots any more (the `dnsMode`/`dnsProviders`/`systemDns` keys are gone
  — there is no stored choice to mirror and no UI display left for the detected servers). `PUT /api/routing`
  **ignores `dnsMode`/`dnsProviders` without error** (an old UI or script sending them changes nothing; the fixed
  behaviour needs no input — AC 6). The retired singular/plural DoH keys keep answering BY NAME as before
  (`dohProvider is retired — send dnsProviders instead …`, likewise `dohProviders`) — a deliberate deviation from
  ignore-unknown-keys so old clients learn the names died. Profiles never carry them: `PUT /api/profiles/{id}`
  accepts only `name` (plan #20 — any other key is a 400) and there is no create route.
- **Engine input** — `ConnectParams.DnsMode` / `DohProviders` (`IReadOnlyList<string>?` — the engine-internal slot
  kept its name). `DesktopApp.RequestConnect` passes `Routing.DnsMode`/`Routing.DnsProviders` — the fixed
  projections — so EVERY non-exit connect asks for `dns-forwarding` with the system-only chain; the slot's
  `System` default stays for callers that never choose (none do for DNS since #352).
- **Applied at connect time** — detection + redirection happen at every connect; there is no setting to save and
  nothing to reconnect for. A live session never re-follows a network change (the next connect re-detects).

# Lifecycle

1. **Pre-resolve every DoH entry at connect** (`Engine.ConnectCore`, before the TUN exists; only in
   `dns-forwarding` — which is now every non-exit session): the list is parsed entry-by-entry with
   `DnsForwarderGrammar.TryParseEntry`. **Plain entries resolve nothing** — the address IS the endpoint (dedup by
   `(address, port)`; the log says the entry "goes out directly"). A DoH entry's host is resolved with plain system
   DNS — IPv4 only, bounded by `ProviderResolveTimeout` (5 s per entry); a dead one drops with a warn (its absence
   never fails the connect). **The `system` alias expands here** (#167, now the whole chain): the first time the
   loop reaches the `System`-kind entry the engine calls `_platform.DetectSystemDns()` ONCE and keeps that snapshot
   for the connect; each detected server becomes a plain :53 provider in the alias's place (dedup by endpoint,
   first-wins), and the survivors are ordinary plain entries from then on — no re-pin, no routes, and Android's
   `AnnounceConnect` bake simply sees them. Nothing detected → the alias drops with a warn naming the cause; the
   rest of the chain lives, and a chain whose ONLY entry was the alias (the fixed chain — detection answering
   nothing) lands in the zero-survivors degrade below. The fixed chain has no DoH entries in practice, so the
   pre-resolve pass has nothing to resolve — the mechanism stays for the engine's internal states.
2. **Provider routes** (`DohProviderRoutes`, created in `PumpAsync` after routing setup and BEFORE the
   `LocalExitRouter`, so its exclusion set is live from the router's first apply) — direct-only: a host route per
   pinned IP of **every DoH provider** out the physical interface (`AddDirectRoute`) — a plain entry needs no route
   (its address is a direct one; it joins the leak-guard allow list instead, see
   [leak guard](../exit-routing/leak-guard.md)). The FIXED chain's detected servers are plain entries, so no
   provider routes are created for them in practice — the machinery stays for the engine's internal DoH states. On
   Linux no route — the DoH socket carries `SO_MARK` 0x4944 and the fwmark rule sends it to the main table
   (`Engine.SocketMarkEscapes`). Pinned IPs are excluded from `LocalExitRouter`'s per-IP sets for the whole session;
   the applied set is mirrored per provider to `doh-provider-routes.json`; `cleanup-routing` on every platform calls
   `DohProviderRoutes.CleanupLeftovers`.
3. **Resolver + redirection** (`EnsureLocalDns`; the forwarder kind waits for `DnsRoutingReady`):
   - The DoH resolver is built with no upstreams; foreign names go through the shared **`DnsForwarder`**
     (`src/IdNet.Core/Dns/DnsForwarder.cs`), which owns the whole egress pipeline (see below) — with no forwarder
     attached (legacy seams) `DnsServer.ForwardQueryAsync` has nothing to fall back to and SERVFAILs, never
     plaintext :53.
   - Redirection is **always armed for a forwarding session** — since #352 every non-exit session IS one, so the
     redirect is simply always installed (it used to be the mode's opt-in): Linux
     [IDNETDNS chain](dns-redirect.md), Windows [adapter-DNS override](win-dns-override.md), macOS the **active
     network service's DNS override** ([macOS override](pf-dns-redirect.md)) — the resolver binds loopback:53 there
     (a service's DNS list has no port), the previous servers are snapshotted and restored, and the install is
     proven through the OS resolver instead of the kernel. On Windows the resolver binds loopback:53 whenever the
     override is wanted (adapter DNS has no port) — at the address `WinResolverBind`'s fallback chain could actually
     hold (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias, never the dnscache stub's `127.0.0.53`), and the
     override points the adapters at exactly that address. On macOS the address comes from `MacResolverBind`'s ladder
     (`127.0.0.1`, else `127.0.0.2..127.0.0.9`; `127.0.0.53` is mDNSResponder's own stub and never a candidate), and
     `SetupDnsRedirectWithPlainEscape` means the same thing as `SetupDnsRedirect`: the plain-forwarder source-port
     escape existed only for pf's `rdr`, and macOS installs no `rdr` any more (#322). On OpenWrt (#380) dnsmasq
     holds `:53` for the LAN, so the resolver binds the engine's alternate loopback pick and dnsmasq's UCI upstream
     (`dhcp.@dnsmasq[0]` `noresolv=1` + `server=<addr>#<port>`) points EVERY query at it — the original upstreams
     snapshotted to `openwrt-dns.json` and restored on teardown/failure/`cleanup-routing`, re-applied when the WAN
     resolvers move ([OpenWrt client](../../clients/openwrt-client.md#dns-chain-openwrtdns--openwrtsystemdns)).
     NEVER for an exit-node session
     or a `system`-state session — their resolver is forced zone-only and the host keeps its own DNS untouched.
   - **The install is proved, not assumed** (#312, macOS revised by #322). On Linux/Windows the platform can read its
     redirect back (the nat chain, the adapter lists) and Android answers on the tunnel fd — those mark it proven at
     install. On macOS and OpenWrt — system-resolver redirects (`DnsRedirectUsesSystemResolver = true`) — the proof
     goes through the path that matters:
     `Engine.ProveSystemDnsRedirect` resolves fresh `idnet-probe-<16 hex>.idnet` names (inside the session resolver's
     own zone, which every forwarding resolver must forward — `.invalid` is answered locally by OpenWrt's stock dnsmasq
     under `boguspriv`, #495) through `Dns.GetHostAddressesAsync` (mDNSResponder / dnsmasq, not this process's socket)
     and requires the session resolver's `DnsServer.Counters.Queries` to rise within 2 s; NXDOMAIN, REFUSED and a
     forwarded answer all count. Each fresh name gets a 250 ms attempt window (`SystemDnsProbeAttemptWindow`), and a new
     one is re-issued until the budget expires, so a transient restart window (dnsmasq not listening yet) cannot fail
     the proof. A miss across the whole budget means the override was installed and the OS still answered elsewhere, so
     the previous servers are restored **at once** — no install retry — and the session degrades with the layer word
     `system DNS does not reach the session resolver (…)`.
     #312's loopback self-test (a fresh query from an ephemeral port to `127.0.0.53:53` counted by the resolver within
     ~1 s) survives behind its `LoopbackProbeSender` seam as the behaviour test; no production adapter takes that path
     today.
   - **Failed redirection installs are retried**: a failed `SetupDnsRedirect` is NOT converged state — it retries in
     place with a short backoff (3 attempts × 2 s), then again on every later policy change, without rebuilding an
     already-healthy resolver; one transient kernel or tool fault at session start cannot leave system DNS
     unredirected for the whole session. A **proof miss** is not retried at the install level: on macOS the override
     was installed and the OS answered elsewhere, so one attempt is the verdict (only the fresh probe queries re-issue
     within the 2 s proof budget). A resolver that cannot bind (on macOS: `MacResolverBind`
     exhausts all nine loopback aliases — `loopback :53 is taken on every alias`, and nothing is pointed anywhere),
     or whose redirection still fails after those retries, flips THIS session to `system` (`DegradeToSystem`) — the
     provider routes are disposed, their IPs handed back to the local-exit router, and the matrix re-runs once
     (`EnsureLocalDns` loops at most two passes). Reconnect to retry forwarding.
4. **Observation composes** ([exit routing](../exit-routing/exit-node-domain-routing.md)): the DoH resolver's `onForwardedAnswer` feeds `s.Domains`
   whenever the policy wishes observation — ≥1 enabled `domain` row
   (`RoutePolicy.ObservesDns` since [#283](https://github.com/idchrono/id-network/issues/283); [#353](https://github.com/idchrono/id-network/issues/353) retired the observe flag that could wish with zero rows, so the [capture mode](../exit-routing/domain-capture-mode.md) feature is gone) — in a Full-tunnel
   (non-exit-node) session (`RulesApply`), read live, so flipping rows needs no rebuild and no second
   resolver. Since #160 Android's in-tunnel responder feeds THE SAME map — its answers reach it through the sink
   carried by `AnnounceConnect`. Observation is **forwarder-fed only** on every platform; since #352 every
   non-exit session HAS a forwarding resolver (the fixed state), so observation needs no mode flip to start — only
   the wish.
5. **Re-pin** every `DohRepinInterval` (30 min), **per DoH provider** (plain entries hold their endpoint — the loop
   skips them): the FIXED chain's entries are plain (the detected servers), so the loop has nothing to re-pin in
   practice — the mechanism stays for the engine's internal DoH states. For a DoH entry: the provider's own hostname
   is resolved **over DoH through its current pin** (`DohClient.ResolveAddressesAsync`) — never through system DNS,
   which points at us; a dead own-dial falls back to asking **through another provider's client**; a provider whose
   re-pin gets no answer keeps its last-good pins. A new set moves routes first, then
   `DnsForwarder.UpdatePinnedAddresses` + `DohClient.UpdatePinnedAddresses` rebuild the pooled handler. An engine
   auto-reconnect tears the redirection down first, so it re-pins from a clean system resolver at step 1.
6. **`system`** short-circuits every step above — since #352 that state is reached only two ways: the exit-node
   role's connect-time force, and a degrade. `ClientDnsModes.IsForwarding()` is false, so no pre-resolution or pin
   (step 1), no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so
   the resolver is zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system
   DNS untouched (mode system)"). `DegradeToSystem` returns early — nothing in the mode can fail into a degrade. The
   connect log line says `dns system`.
7. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed (macOS: every
   service the override recorded restored from `dns-override.json`, which is then deleted), provider routes disposed
   — all before the local-exit routes and the global routing flush. An exit-node session never redirects at all: the
   engine forces its effective mode to `system`.

# The forwarder pipeline (DnsForwarder)

One class, shared by the desktop `DnsServer` and Android's `TunDnsResponder` (plan dns-doh-failover-cache). Per query:
parse → **fresh cache hit** (A answers only) → **single-flight join** (concurrent queries for one name share one
upstream exchange, each waiter gets its own id patched back) → the **ordered entry loop**: dial entry i on its own
transport — a `DnsForwarder.Provider` carries either a DoH url (+pins) or a plain `IPEndPoint` (#135); the default
transport factory builds a `DohClient` for urls and a `PlainDnsClient` for endpoints (`DohClientFactory` seam: plain
slots are built by the forwarder itself, the seam only shapes DoH). On failure its per-entry **breaker** counts
(2 failures → open, cooling 30 s, doubling per open up to a 300 s cap, half-open probe; one throttled
`doh-breaker-open:{entry}` log line per opening, `doh-breaker-close:{entry}` on recovery; skipping a cooled entry
logs nothing) → store the answer with its TTL. A successful failover words one throttled `doh-failover:{entry}` line
("answered by … after N earlier provider(s) failed"). Exhaustion: **serve-stale** — an expired cached answer within
`clamp(ttl, 30, 1800)` s of grace is served with TTL rendered 3 (no event, counters show it); else one aggregated
`AllProvidersFailed` event (every entry + reason) → SERVFAIL. Cache: LRU 2048 entries, TTL capped at 3600 s,
NXDOMAIN cached 30 s; pins refresh live (`UpdatePinnedAddresses`, DoH entries only). Counters ride the stats frame:
`cacheHits`, `staleHits` and per-entry `providerForwards` (order-aligned with `dnsProviders`). Never a plaintext :53
fallback — a PLAIN entry IS plaintext to a configured server, never a silent fallback to it. Since #352 the fixed
chain's entries are exactly the detected servers' plain endpoints: the failover loop runs over the machine's own
resolvers, and the whole chain failing (detection answered nothing → degrade; or every detected server refuses) is
the SERVFAIL/degrade path below.

**Provenance** ([#300](https://github.com/idchrono/id-network/issues/300), the [route trace](../observability/route-trace.md)).
`ForwardTracedAsync(query)` (internal) is the pipeline itself. It answers `(Answer, AnsweredBy, FromCache)`, where
`AnsweredBy` is the list entry (`Provider.Entry`) that answered. A cache hit carries the entry that filled the cache,
which every `CacheEntry` now stores. A stale serve after a total failure is also `FromCache` and carries its filler.
An exhausted list answers null, and a single-flight joiner inherits the leader's provenance. `ForwardAsync` is
`ForwardTracedAsync` with the provenance dropped, so there is still one path and the public `byte[]` API is unchanged.

**`DnsServer.ResolveAsync(name, ct)`** is the in-process twin of a UDP query. It builds an A query and runs it through
`AnswerAsync`, the query path the UDP handler itself now calls. That path counts the query, answers `*.idnet` from the
directory, forwards everything else (feeding `onForwardedAnswer` on success, so the IP→domain observation records it
exactly as for a browser's lookup) or REFUSES a foreign name when zone-only. The answer is a `DnsResolution(Resolver,
AnsweredBy, FromCache, Addresses, Error)`:
- `Resolver` is `mesh-directory`, `forwarder` or `none`. `none` means a zone-only resolver, and the caller resolves through the OS instead.
- `Addresses` are the A records in wire order.
- `Error` names SERVFAIL ("every forwarder entry failed", or "the resolver is stopping"), NXDOMAIN, REFUSED, an unparsable answer or an unqueryable name.

**Zone boundary, response parsing and the in-flight bound** (spec [#321](https://github.com/idchrono/id-network/issues/321)
items 6–8), the same for the desktop `DnsServer` and Android's `TunDnsResponder`:
- **The `.idnet` zone match is on a label boundary** (`DnsServer.IsInZone`, shared by both): the bare `idnet` apex or a
  name ending in `.idnet`, case-insensitive. `foo.rapidnet` and `corpidnet` are foreign names — forwarded, or REFUSED
  by a zone-only resolver — instead of getting a local NXDOMAIN.
- **The upstream response parser walks the whole message** (`TryParseResponse`): after the answers it skips the
  authority section (`nscount` — an SOA, NS records) and then the additional section (glue, EDNS OPT), and owner names
  in those records may be labels followed by a compression pointer, the root name or a pointer chain (followed under
  the same hop guard as answer names). A well-formed answer therefore parses instead of becoming a failover and finally
  SERVFAIL; a truncated record, a dangling or cyclic pointer, or a reserved label type is still rejected.
- **At most 32 queries are answered at once** (`DnsInFlightLimiter.DefaultMax`). The desktop receive loop always had this
  bound; Android's `TunDnsResponder.Consume` now shares it — a query over the bound is still consumed (it never belongs to
  the mesh) but dropped unanswered and counted in `TunDnsResponder.DroppedQueries`, with one throttled
  `dns-inflight-cap` log line. A random-subdomain storm from a local app no longer starts one task and one DoH request
  per name; the querier's stub resolver retries.

Cancelling abandons the wait, but the forward runs to completion and still fills the cache. `Engine.ResolveAsync`
reaches the live session's resolver, and is null while idle.

# Android: the fixed egress through TunDnsResponder

Android has no desktop-style redirect — its forwarding is answered inside the tunnel
([Android client](../../clients/android-client.md)):

- The fixed shape comes from the SAME shared `RoutingSettings`/`DesktopApp` stack: the phone's `routing.json` carries
  no DNS keys any more (#352 — a stored `dnsMode`/`dnsProviders` is ignored on load and dropped by the next save),
  and every non-exit connect announces `dns-forwarding` with the system-only chain. The per-device forwarder list the
  old DNS page edited is gone with it.
- `dns-forwarding`: the DNS shape is the ENGINE's, not the platform's (plan [#137](https://github.com/idchrono/id-network/issues/137)):
  the engine expands the `system` alias into the detected servers before the tunnel exists (plain entries need
  nothing — their parsed endpoint IS the provider) and `AnnounceConnect` carries the **effective** mode + the
  survivors **with their connect-time pins** (`IReadOnlyList<DnsForwarder.Provider>`); `Establish` bakes exactly that
  and resolves nothing itself. A session whose chain ALL fails pre-resolution is announced `system` — no
  `AddDnsServer`, no carrier, no responder (the pre-#137 platform-side second policy parked dead hosts on EMPTY pin
  sets, so a fully dead chain still baked a carrier + zone-only responder and every foreign name SERVFAILed); a
  forwarding announce with an empty list — a shape the engine never sends — warns and likewise behaves like system.
  The phone's resolver is pointed INTO the tunnel and a `TunDnsResponder`
  (`src/IdNet.Core/Dns/TunDnsResponder.cs`, with the `TunIp` IPv4/UDP codec) consumes the device's DNS packets off the
  tunnel fd: `<device>.<network>.idnet` from the live member directory, a provider host from its pre-resolved pin set
  (recursion guard; the pin map never holds plain entries — an endpoint is not a host to guard), and foreign names
  over the `DnsForwarder`'s transports — since #352 that is the plain UDP clients over the DETECTED servers — on
  **protected sockets** (`VpnService.protect` — direct egress outside the tunnel), chain order and breaker included.
  **No plain-UDP fallback** — the whole chain failing answers SERVFAIL, the same posture as the desktop resolver.
  Since plan [#160](https://github.com/idchrono/id-network/issues/160) the responder carries an `onForwardedAnswer`
  hook (Establish passes the sink announced by the engine): every forwarded NOERROR answer feeds the session's
  `IpDomainMap`, letting DNS-observation consumers (the [routing table](../exit-routing/routing-settings.md)'s domain
  rows) see phone traffic — while those rows themselves stay not-applied on Android.
- **The carrier ladder**: rung 1 is the canonical `AddDnsServer("127.0.0.1")`; some devices (proven on Samsung One UI)
  reject loopback tunnel DNS servers outright from `VpnService.check`, so the platform falls back to carrying the resolver
  on an UNOWNED address inside the overlay subnet (queries then arrive as ordinary routed packets; our own interface IP
  would be delivered in-kernel and never reach the fd). Core supports this via `TunIp.TryParseDnsQuery(…, alsoAcceptDestination)`
  + `TunDnsResponder(carrierAddress:)` — claim queries aimed at the carrier and reply FROM that exact address.
- `system` (the degrade/exit-node state): no `AddDnsServer`, no responder — the phone's resolvers stay exactly as they
  are and their :53 rides the tunnel as ordinary traffic.
- **Detecting the phone's own servers** (#167, now THE chain's input): `DetectSystemDns` asks `ConnectivityManager` for
  the active network's `LinkProperties.DnsServers` — public since API 21, so every supported Android (8+, minSdk 26)
  answers; #321 lowered the former API 31 gate, which had emptied the list on Android 8–11. An empty list now means no
  active network or no servers, and the connect degrades to `system` with its warn (the DNS page's "could not detect"
  notice left with the page, #352). Labeled by transport (Wi-Fi/Cellular). The `system` alias itself needs nothing
  platform-specific — the engine expands it to plain survivors before `AnnounceConnect`, so the bake is the ordinary
  plain-entry path.
- Android never steers: the former `SteerDns` option and the :53 steering rule are gone from Core.

# Interface (new / changed members)

| type | member | notes |
|---|---|---|
| `ClientDnsMode` / `ClientDnsModes` | `DnsForwarding` \| `System`; `Default = DnsForwarding` (#352), `IsForwarding` | `Default` flipped with #352 (DNS egress is fixed — the constant only feeds the tolerant parses of a never-set/removed stored name); `System` stays as the engine-internal state: the exit role's force and the degrade target. `IsForwarding` = dns-forwarding only — every "a forwarding mode" branch in the Engine (pinning, routes, re-pin, degrade, `DnsStatus` entries/pins) uses it, so `System` can never fall into one |
| `RoutingSettings` | `DnsMode` / `DnsProviders` (fixed projections, #352) | `DnsMode => ClientDnsMode.DnsForwarding`, `DnsProviders => ["system"]` — read-only, for the connect params and the diagnostics; the persisted keys are gone (load ignores them with ONE Warn naming the drop, save never writes them) |
| `DohClient` (Core) | ctor `protectSocket`, `pinnedAddresses` (optional) | pinned → `ConnectCallback` uses the pin for the URL's host and the handler sets `UseProxy = false`; Android passes `protectSocket` for direct egress (desktop Linux uses SO_MARK via `useSocketMark`) |
| | `PinnedAddresses`, `Host`, `UpdatePinnedAddresses(list)` | empty list ignored (keep the last good pin); same set keeps the warm pool |
| | `UpdateUrl(url)`, `ResolveAddressesAsync(host, ct)` | a host change drops the pin (the caller re-pins); A records over DoH, null on failure / no A |
| `DohClient` (Core) | response buffer cap — one DNS message, `MaxDnsMessageBytes` 65 535 (#435) | both `HttpClient`s `BuildClient` builds — the injected-handler one and the pooled `SocketsHttpHandler` one, hot-swaps included — carry `MaxResponseContentBufferSize = MaxDnsMessageBytes`: one DoH response carries one DNS message (RFC 8484) and a DNS message never exceeds 65 535 bytes (RFC 1035 §4.2.2's 16-bit length prefix), so an oversized body fails inside `SendAsync` as an ordinary provider failure — `DoH request failed: …`, recorded in `Stats` and counted by the forwarder's breaker — instead of being buffered whole (before #435 the bound was `HttpClient`'s default `int.MaxValue`, up to ~2 GB per in-flight query). Since #352 no shipped configuration builds a `DohClient` — the fixed chain is plain — so this hardens the retained Core machinery; the doctor's `doh-reachability` probe reads response headers only and stays untouched |
| `DohProviderRoutes` | `SetPins(IReadOnlyList<(Url, Pins)>)`, `Apply`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | direct host routes only, grouped by owning provider (a re-pin moves only its owner's routes); `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `DnsForwarder` (Core) | ctor `(providers, diag, transportFactory?, …)`, `ForwardAsync(byte[])`, `ProviderClient(url)`, `UpdatePinnedAddresses(url, pins)`, `Stats`/`CacheHits`/`StaleHits`/`ProviderForwards`, `event AllProvidersFailed` | the whole egress pipeline (cache → single-flight → ordered failover → breaker → serve-stale); constants: cooldown 30 s doubling to 300 s, 2 failures to open, LRU 2048, TTL cap 3600 s, negative 30 s, stale grace `clamp(ttl,30,1800)` |
| `DnsForwarder.Provider` | `(Entry, Pins?, Endpoint?)`, `IsPlain` | mixed list (#135): a `Provider` is a DoH url (+pins) or a plain `IPEndPoint`; the `transportFactory` seam gets the same `Provider` and shapes `DohClient`/`PlainDnsClient` per kind — the DEFAULT builds both itself. Since #352 the fixed chain's providers are exactly the detected servers' plain endpoints |
| `IClientPlatform` | `AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null, Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)` | plan #137: `p.DnsMode` is the EFFECTIVE (post-degrade) mode and the payload is the engine's survivor list with its connect-time pins (null in system mode) — the ONE source of the DNS shape a one-shot platform bakes; platforms never pre-resolve. Plan #160: the third parameter is the session's DNS-observation sink (question name, A-record IPs, TTL) — a platform answering outside the engine's resolver (Android on the tunnel fd) forwards its forwarded answers there; the engine gates recording on the live combined wish. Desktops keep the default no-op (Linux overrides only for its app-groups note, ignores both payloads) |
| `DnsForwarderGrammar` (Core) | `TryParseEntry(text, out kind, out plainEndpoint?)`, `Error(entry)`, `IsEntry(text)`, `KindOf(text)` | the one entry grammar (preset \| `system` alias \| https URL \| `IPv4[:port]`; `DnsEntryKind { DoH, Plain, System }`) — kept in Core (#352 removed no UI door to it); `Error` is THE rejection wording shared by the API's historical 400s |
| `IClientPlatform` | `DetectSystemDns()` → `IReadOnlyList<SystemDnsServer>`; `SystemDnsServer(string Address, string Source)` | plan #167: this machine's currently-used DNS servers — DIM default `[]` (an unknown platform refuses by absence), NEVER throws, and every survivor is grammar-valid plain IPv4 text (loopback/any/IPv6 can never pass). Linux: `resolvectl dns` then resolv.conf (5 s cache); macOS: the `dns-override.json` snapshot while it yields recorded servers (the live answer would be the override itself), else `scutil --dns` (5 s cache) with the override's `127.0.0.1..9` markers filtered; Windows: UP non-loopback adapters' DnsAddresses; Android: LinkProperties DNS (public since API 21 — every supported Android 8+, #321); OpenWrt: `/tmp/resolv.conf.auto` (netifd's WAN-side resolvers) then the `dns-server` arrays of `ubus call network.interface.wan status` (5 s cache; NEVER dnsmasq's loopback — that would loop the chain, #380). Since #352 its ONLY production consumer is the Engine's connect-time alias expansion (the fixed chain's input) and the doctor's `doh-reachability` — the display-only `systemDns` GET key left with the DNS page |
| `PlainDnsClient` (Core) | ctor `(endpoint, timeout?, retries?, useSocketMark?, diag?, protectSocket?, sourcePortRange?)`, `ResolveAsync`, `Stats` | plain UDP/TCP transport (#135): 512-byte exchange, TC bit → immediate TCP retry, one socket per attempt; the `sourcePortRange` bind seam (`SourceRangeWidth = 16`) is TEST-ONLY since #341 — the old macOS default bound every dial inside 53500..53515 (the pf `rdr` loop escape, #135), but #322 retired that redirect and the dead 16-port window only made concurrent dials collide (`EADDRINUSE` → breaker churn); the default (`DefaultSourcePortRange`, pinned by tests) is null, so plain sockets use ephemeral source ports like every other platform. Since #352 this is the transport the FIXED chain's detected servers ride |
| `DnsServer` (Core) | `Counters` (7-tuple ending `CacheHits`, `StaleHits`, `ReceiveErrors`) | cache hits never counted as forwards; 0 outside a DoH session; `ReceiveErrors` = receive-loop exceptions swallowed since process start (#171) |
| `DnsServer` (Core) | receive-loop resilience + `SIO_UDP_CONNRESET` off on the listening socket (#171; the control code and the failure logging corrected by #434) | every exception except cancellation no longer kills the `ReceiveLoopAsync` task — it counts, logs a throttled `dns: resolver receive error: … (loop continues, #N in a row)` **debug** line through the resolver's diag sink (the engine wires that sink to `AppLog.Debug`), pauses 50 ms once faults repeat, and the next datagram resets; success at cancellation still breaks the loop cleanly. Before this a Windows ICMP port-unreachable answering the resolver's socket surfaced as an unobserved `SocketException(10054)` and the resolver went silent for the whole session (the #171 field symptom). Additionally on Windows the **unconnected listening socket** is tuned **right after the bind** with `IOControl(SioUdpConnReset, [0, 0, 0, 0], null)` — `SioUdpConnReset` (`internal const int`, pinned by `DnsServerTests.Sio_Udp_ConnReset_Is_The_Windows_Control_Code`) is `0x9800000C`, `_WSAIOW(IOC_VENDOR, 12)` = `IOC_IN (0x80000000)` + `IOC_VENDOR (0x18000000)` + `12`, with a 4-byte BOOL `FALSE` input; .NET exposes no enum member for it and never disabled it itself, so the socket ignores ICMP port-unreachables instead of raising 10054 on its next receive). A refused tuning writes ONE line through the ctor's diag sink — `dns: could not disable SIO_UDP_CONNRESET on the resolver socket: … — receive faults stay possible` — and the bind still never fails because of tuning; the #171 loop resilience stays the safety net, not the mechanism (#434: the pre-fix `0x98000018` is `_WSAIOW(IOC_VENDOR, 24)`, a different code — Windows rejected the call and the empty catch swallowed it, so the tuning never applied and every late reply to a closed stub port still cost a `ReceiveErrors` count) |
| `DnsServer` (Core) | ctor `socketTuner: Action<Socket>? = null`; `ReceiveSeam` (internal) | test seams: the tuner receives the bound `Socket` in both construction shapes (plain/reuseAddress) — the #434 Windows behaviour test captures it that way to prove the tuning's effect; the seam overrides one receive call (throw/continue) to prove loop resilience without a real ICMP peer |
| `LocalExitRouter` | ctor `excluded` predicate | pinned provider IPs stay out of the router's per-IP sets for the whole session |
| `DnsServer` (Core) | `ResolveAsync(name, ct)` → `DnsResolution` (#300) | the UDP handler's own path (`AnswerAsync`: count → zone → forwarder + observation, or REFUSED when zone-only) run in-process for the route trace, with the answering source, forwarder entry and cache flag |
| `DnsForwarder` (Core) | `ForwardTracedAsync(byte[])` (internal, #300) | the forward pipeline with its provenance `(Answer, AnsweredBy, FromCache)`; `ForwardAsync` is this path with the provenance dropped |
| `DnsServer` (Core) | `ForwardMode { Direct, Doh }` | `Doh` forwards foreign names over the attached forwarder (no survivors = SERVFAIL); `Direct` (the default) answers the zone only and REFUSES everything else. The forwarding/`Tunnel` kinds and the plain-upstream path are gone (the enum name `Doh` outlives the transport) |
| `TunDnsResponder` (Core) | `Consume(byte[] ipPacket)`, `DroppedQueries` | Android's tunnel-fd DNS answering (zone + pinned host + protected DoH; true = consumed), bounded to 32 in-flight answers like `DnsServer` — the drops are counted (#321) |
| `TunDnsResponder` (Core) | ctor `onForwardedAnswer: Action<string, IReadOnlyList<IPAddress>, int>? = null` | plan #160: forwarded NOERROR A answers (name, IPs, longest A TTL — the desktop `DnsServer` hook's semantics; zone/pinned/SERVFAIL answers never fire it, observer faults are swallowed) go to the session's observation sink; the engine gates recording on the live wish |
| `Engine` | `DnsObservationStatus.DnsMode` / `DnsProviders` / `DnsPinned` (per entry, aligned) / `DoH` / `CacheHits` / `StaleHits` / `ProviderForwards` | effective mode (`"dns-forwarding"` | `"system"` — a degraded or exit-role session reports `system`, empty list); the frame's entry list carries the entry texts (a plain entry's "pin" is its own address — since #352 the fixed chain's entries ARE the detected servers' addresses); `Mode` stays `"doh"` or `"zone-only"`; the counter tail is the 1 Hz stats frame's |
| `Engine` | `DnsObservationStatus.ReceiveErrors` / `BindAddress` (#171) | resolver health tail: receive-loop failures since process start + the socket's actual bind address (a Windows marker alias like `127.0.0.54` when :53 is taken elsewhere); wire keys `receiveErrors`/`bindAddress` in the frame's `dns` object — typed and reported (diagnostic report, `DnsStatus`), deliberately not rendered in the SPA |
| `IClientPlatform` | `DnsRedirectUsesSystemResolver` (DIM, default `false`) | #322: whether `SetupDnsRedirect` points THIS machine's own resolver at the loopback resolver (macOS: the active network service's DNS list) instead of translating in the kernel. True ⇒ the resolver binds loopback:53 at the platform's ladder pick and the install is proved through the OS resolver (`Engine.ProveSystemDnsRedirect`); false keeps every other platform's own proof |
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health: whether resolved names are actually reaching the routing table — a DoH resolver behind a redirect that was not **proven** counts as not observing (macOS's proof is a fresh name through the system resolver, #322; Linux/Windows/Android are proven by the install itself) — and, when the wish wants them but nothing observes, the reason the once-per-apply `routing rules inert: …` log line quoted (Routing page's amber label) |
| `Engine` (internal test seams) | `ProviderHostResolver(url, ct)`, `DohClientFactory(url, pins, diag)`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath`, `LoopbackProbeSender`, `SystemDnsProbeSender` | production keeps the defaults; the forwarder's `transportFactory` adapter feeds the seam DoH URLs but builds plain transports itself. `LoopbackProbeSender(stub, name, ct)` (#312) scripts the loopback self-test — a delivered query proves the wiring, a swallowed one is the inert case — and its presence arms that proof on any host, so no test dials the machine's stub. `SystemDnsProbeSender(name, ct)` (#322) scripts the system-resolver proof the same way: a sender aimed at the session resolver proves the wiring, one that drops the name is the inert case; since #495 the proof sends fresh `.idnet` names and re-issues one per 250 ms attempt window until the 2 s budget, so a sender can drop an early query and prove the redirect on a later fresh name |
| `TunDnsResponder` (Core) | ctor `providerPins: IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>` | per-provider pre-resolved pins (empty set → SERVFAIL for that provider's host; a non-A query for a pinned host answers NODATA) |

# Status / UI

The 1 Hz stats frame's `dns` object still carries the live-session facts (`dnsMode` — the EFFECTIVE mode, `"system"`
for a degraded or exit-role session; `dnsProviders`/`dnsPinned` — the entry texts and their pins, empty when not
forwarding; `doH` error stats, `cacheHits`/`staleHits`/`providerForwards`, the #171 health tail and the
observation flags). What the SPA renders of it changed with #352: the DNS page, the mode selector, the forwarder
chain editor, the detected-System-DNS row and the Connection card's DNS line (`dnsModeLineView` — the DoH warning)
are ALL GONE — there is no DNS UI any more, and the shell is four views (Connection · Traffic · Devices ·
Diagnostics; `#/dns` redirects to `#/connection`). The mode/chain words survive only where they are live-session
facts the operator did not choose: the route trace's session block and the diagnostic report (the doctor's
`doh-reachability` probes the FIXED chain — the detected servers — and `system-dns-path` proves the redirect;
[diagnostics](../observability/diagnostics-doctor.md), [route trace](../observability/route-trace.md)). The
LAN-bypass editor the DNS page carried (spec [#345](https://github.com/idchrono/id-network/issues/345)) moved to the
Traffic page with #352 and was retired there by [#358](https://github.com/idchrono/id-network/issues/358): the Traffic
page is the rules table only, and its `ip → local` rows (the LAN bypass) are edited in that ONE table — whose save
inherited the card's next-connect `subnets` signal ([control-center-shell](../client-web-ui/control-center-shell.md), [routing settings](../exit-routing/routing-settings.md)).

# Observation contract (#312, macOS proof revised by #322)

`DnsObservationStatus.ObservationActive` is the honest answer to "can a `domain` row match ordinary app traffic": it requires `RulesApply` (a full-tunnel, non-exit-node session), a DoH resolver (`DnsKind != ZoneOnly`), a redirect that is **installed** (`DnsRedirectInstalled`) **and proven** (`DnsRedirectProven`). The third flag is #312's: the kernel storing a rule proves neither that it translates nor that a lookup reaches us (the reporting host passed all of that while every domain row was inert), so each platform must prove its own redirect. Platforms that can read their redirect back — the Linux nat chain, the Windows adapter lists — and Android's in-tunnel responder (no redirect to install) mark it proven at install; **macOS is proved through the system resolver** (#322, see below). `ObservationActive` is false for an exit-node session by construction: `RulesApply` is false there (the engine also forces its effective DNS mode to `system`), so nothing needs observing and no inert reason is recorded.

A forwarding session on macOS enforces the redirect the way macOS actually obeys it (#322): `IClientPlatform.DnsRedirectUsesSystemResolver` is true, so the resolver binds the first free loopback alias at **:53** (`MacResolverBind`: `127.0.0.1`, then `127.0.0.2`..`127.0.0.9`; `127.0.0.53` is mDNSResponder's stub and excluded), and `MacDnsOverride` points the ACTIVE network service's DNS list at that exact address — snapshotting the previous servers to `dns-override.json` before the first write and restoring them on teardown, on a failed apply and by `cleanup-routing`. The install is proven by `Engine.ProveSystemDnsRedirect`: fresh `idnet-probe-<16 hex>.idnet` queries (the resolver's own zone, forwarded by every forwarding resolver; #495) resolved through `Dns.GetHostAddressesAsync` must raise `DnsServer.Counters.Queries` within 2 s, each fresh name getting a 250 ms attempt window before the next is issued. A failed install (a refusing `networksetup`, a failed snapshot) is retried up to 3 times; a **proof miss** is not — the previous servers go back at once and the session degrades. The chain's `system` entry is expanded from the real servers before the override (and `MacPlatform.DetectSystemDns` serves the recorded snapshot while the override is live), so it can never resolve into the resolver it expands. Full mechanism: [macOS override](pf-dns-redirect.md).

On failure the session **degrades to `system`** — `DegradeToSystem` flips the session's mode and the re-run removes the redirect (`redirectInstalled: false`), while `Session.DnsRedirectFailure` keeps the failing layer, which becomes the frame's reason. The reason is never the bare mode:

- `the system DNS redirection is not proven: <layer word>` — a forwarding session whose redirect could not be proven. On macOS the layer word is `system DNS does not reach the session resolver (…)`; a test that drives #312's loopback self-test through `LoopbackProbeSender` keeps that proof's own text.
- `DNS mode 'system' — this machine's lookups are not forwarded or observed` — an engine-internal state's reason since #352: a session whose effective mode is `system` WITHOUT a recorded redirect failure. No user-reachable path lands there any more (every non-exit session connects forwarding; a degrade names its failing layer instead; an exit-node session records no reason at all) — the wording stays pinned because the engine's matrix still carries the state and the tests drive it directly.
- A resolver that could not bind or a zone-only session keeps its own reason (on macOS the bind ladder's `loopback :53 is taken on every alias — tried: …` reaches the degrade line; Windows keeps its bind chain, upstream capture empty).

`ObservationInertReason` is null when observation is live or when no rule asked for it (a table with zero enabled domain rows stays silent). It reaches the 1 Hz stats frame's `dns.observationActive` / `dns.observationInertReason`, the once-per-apply `routing rules inert: DNS observation not running (<reason>) — per-domain rows cannot match` warn line, and — since #353 retired the Routing page's amber panel — the doctor's `system-dns-path` verdict and the Route trace's observation facts, which print the layer words. The route trace reads the same two fields, and the doctor's `system-dns-path` reads them on a session that still reports `dns-forwarding` — a session already degraded to `system` is skipped there and surfaced by `doh-reachability`, with the layer word riding `observationInertReason` ([diagnostics](../observability/diagnostics-doctor.md), [route trace](../observability/route-trace.md)).

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root; forwarder internals in
`DnsForwarderTests`): strict/tolerant mode parsing (removed names read as the default), shared preset table, SERVFAIL
without upstreams, pinned connect to an unresolvable host over real sockets, re-pin semantics (incl. two-provider
re-pin with cross-provider fallback and dead-provider pin freeze), provider-route add/remove/retry/crash cleanup (per
provider), local-exit exclusion, multi-provider failover / dead-at-connect drop / all-dead degrade to `system`,
mixed-list plain entries (no DNS lookup at connect, never re-pinned, address stays a direct route exclusion) — and
the retired renamed keys' end state (an old-shape file reads as never-set, is left byte-intact on load and dropped by
the next save; #134), and the engine matrix (dns-forwarding with host routes, Linux direct without routes, system =
no redirect and no pre-resolution, degrade to system on pre-resolution and on redirect failure, observation fed by DoH
answers, re-pin over DoH moving routes, and `system`: no pin/routes/redirect + zone-only, the dedicated inert reason
with rules, never degrades), the #167 alias cluster (grammar acceptance + the Error-text pin, engine expansion /
endpoint dedupe / drop-with-warn beside live entries / sole-alias degrade / once-per-connect detection / plain chains
never asking), and since #352 the FIXED chain's positive shape — a sole `system` alias with detection forwards through
the detected servers (`Sole_System_Alias_With_Detection_Forwards_Through_The_Detected_Servers`) — and #312's proof
matrix — a swallowed loopback self-test degrades with `loopback redirect inert (self-test not seen)` on the frame,
`ObservationActive: false`, the redirect taken back out and exactly one `routing rules inert` line; a delivered one
keeps observation active with no reason; a platform-reported layer failure reaches the reason verbatim — and #322's
macOS matrix: a system-override session binds the ladder's pick and points the override at the same address, a
scripted system-resolver sender the resolver counts proves it on the first try (the probe name is a fresh
`idnet-probe-<16 hex>.idnet`, never `.invalid` — #495), a sender that drops the first query and answers a later fresh
probe proves the redirect within the 2 s budget (all names distinct and in `.idnet`), a probe the resolver never sees
restores the previous servers at once and degrades with `system DNS does not reach the session resolver` on the frame
after re-issuing more than one fresh `.idnet` probe across the budget,
the `system` entry expands from the real servers and never contains the override address, a held `127.0.0.1:<port>`
moves the resolver and the system DNS to the next alias, and an exhausted ladder changes no DNS and degrades with its
own reason (`MacDnsOverrideTests`, `MacResolverBindTests` and `MacPlatformTests` cover the override's pure surface, the
state file, re-apply and `cleanup-routing`). The settings surface lives in `RoutingSettingsTests` (the fixed
projections, the retired keys ignored on load + dropped by the next save with the drop-log line, the rules/transport/
direct keys' own shapes) plus the `/api/routing` contract in `DesktopWebApiTests` (GET emits no DNS slots; a PUT
naming `dnsMode`/`dnsProviders` is ignored without error; the retired-name 400s); Android's responder in
`TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL, pinned-host recursion guard, pin map). The
resolver socket's Windows tuning is pinned in `DnsServerTests` — `Sio_Udp_ConnReset_Is_The_Windows_Control_Code` (the
constant `0x9800000C` on every runner), `Windows_Resolver_Socket_Ignores_Icmp_Port_Unreachable` (Windows-gated: the
tuned socket's receive times out instead of raising `ConnectionReset` after one datagram to a loopback port with no
listener) and `Windows_Tuning_Failure_Is_Diagnosed_And_Never_Fails_The_Bind` (Windows-gated: a refused tuning — the
`IOControl` throwing — leaves one line through the ctor's diag sink and never fails the bind; #434). The per-OS
parsers & filters + the DIM default (`SystemDnsDetectionTests`), the doctor's alias probes (`DiagChecksDnsTests`)
and the per-platform redirect tests stay. Still manual (spec #352's acceptance): a live
end-to-end connect on a real machine — the OS-level redirection armed + detected-server forwarding in the wild per
platform (engine tests + the demo cover the mechanism and the UI; a real device proves the armed redirection); plus the
earlier manual checks — WAN
captures per platform, `cleanup-routing` after a killed client, Windows busy :53 on a live ICS/dnscache host (the bind
chain itself is automated on faked probes/exec in `WinDnsOverrideTests`), on-device Android tunnel, and macOS's
deployment check — after connect `networksetup -getdnsservers <active service>` answers the bound loopback address, a
fresh `dscacheutil` name appears in `dns.recent`, a saved `domain → gateway` row steers the flow, and after disconnect
the previous servers are back (#322); #167's real-host `DetectSystemDns` spot checks (systemd-resolved stub hosts,
macOS multiple resolvers, Windows multi-NIC, an Android 12+ phone and an Android 8–11 one).

# Caveats

- **Entry outage** = the chain fails over; the whole chain down = stale cache within grace, else SERVFAIL for foreign
  names until recovery (zone answers unaffected) — no *automatic* fallback to the next transport on a whim: the list IS
  the policy, and the resolver never dials a server nobody configured (the plaintext-:53-to-the-OS prohibition is
  untouched; a plain entry is plaintext to the machine's OWN detected resolver by design since #352 — the fixed chain
  dials exactly those addresses, never a silent fallback to an OS resolver mid-session).
- **Bootstrap**: system DNS broken or undetectable at connect → the session degrades to `system`, whose lookups are
  the OS resolvers' own (ordinary tunnel traffic) — never a dead end. Since #352 this is the ONLY way a connected
  session ends up without forwarding, and it names itself (the frame's `dnsMode: "system"` + the degrade log line).
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address) —
  machinery the fixed chain's plain entries do not use.
- macOS redirection is the **active network service's DNS override** ([macOS override](pf-dns-redirect.md), #322):
  while a forwarding session runs — since #352 every non-exit session — the session resolver holds loopback **:53**
  (`127.0.0.1`, else `127.0.0.2`..`127.0.0.9`; `127.0.0.53` is mDNSResponder's stub and excluded) and the active
  service's server list points at it, snapshot first to `dns-override.json` and restored on teardown, on a failed
  apply and by `cleanup-routing`. Only the active service is touched (a per-interface resolver or another VPN's scoped
  settings are left alone), and the install is **proved** through the OS's own resolver — fresh
  `idnet-probe-<16 hex>.idnet` names resolved by `Dns.GetHostAddressesAsync` (each with a 250 ms attempt window,
  re-issued across the 2 s budget) must be counted by the session resolver — so "works on any host" is a claim the
  install demonstrates; a miss across the budget restores the previous servers at once and degrades to `system` with
  `system DNS does not reach the session resolver` on the frame. All nine loopback
  aliases held means no DNS is changed (the resolver cannot exist where the service would point). The
  plain-forwarder source-port escape died with pf's `rdr` (#322): a plain entry dials its configured address directly
  and is not affected by the OS resolver override at all. The old pf form — and its pre-#295 syntax-error history — is
  retired history in [the same page](pf-dns-redirect.md#the-retired-pf-form-history). Browser-internal DoH
  (Chrome/Firefox) bypasses any OS-level redirect and is not interceptable client-side — it is a known limitation, not
  a redirect fault; a crash can leave the service pointed at the dead resolver until `cleanup-routing` restores it,
  which is why the snapshot is written before the first change and that drain runs on macOS again
  ([#319](https://github.com/idchrono/id-network/issues/319)).
- Windows: a busy loopback:53 runs the bind-fallback chain (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias);
  only when EVERY step fails does a forwarding session degrade to `system`. The override covers every UP DNS-carrying
  adapter ([win-dns-override](win-dns-override.md)).
- **The `system` chain is live state** (#167, now the whole chain): it means "this machine's DNS **at connect time**"
  — a network change (Wi-Fi ↔ cellular, DHCP renewal) moves what the next connect dials, never the current session;
  a connect whose detection cannot answer degrades to `system` (warn) rather than dial a stale address; the alias is
  never resolved into stored state anywhere — routing.json and the wire keep the literal (and since #352 routing.json
  keeps no DNS keys at all).
- **A degraded/exit-role `system` session's trade-offs** (the engine-internal state): `*.idnet` names do not resolve
  system-wide (no split-DNS / NRPT / `/etc/resolver/idnet`) — reach peers by overlay IP; domain rows go inert with
  the dedicated reason `DNS mode 'system' — this machine's lookups are not forwarded or observed` (once-per-apply
  `routing rules inert: …` line, `ObservationInertReason`, the doctor's `system-dns-path` verdict (the Routing page's
  amber label left with #353; a table with zero domain rows stays silent); lookups are the OS resolvers' plaintext :53 — encrypted to the exit node inside the
  tunnel in TUN-default, but in the clear from there (or from this machine in LOCAL-default). Since #352 no
  user-reachable path picks this state — it arrives only by the exit role's force or a degrade — and an exit-node
  session records no inert reason at all (no rule applies to its own traffic).
