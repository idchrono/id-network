---
type: Domain
title: Client DNS modes (dns-forwarding / system)
description: 'The machine-wide client DNS choice: `system` (default, OS resolvers untouched) or `dns-forwarding` (forwarder list — DoH presets/URLs and plain IPv4[:port] servers — out the machine''s own connection through an ordered chain with cache + failover, failures degrade to `system`); the zone-only resolver is always up. DNS observation counts only a resolved name behind a PROVEN redirect — a kernel translation or, on macOS, a fresh name through the operating system''s own resolver at install — so an unproven one degrades with the failing layer named.'
tags: [client, dns, doh, linux, macos, windows, android]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-11-25T17:10:00+05:00 }
sources:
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
    title: 'System DNS as a live forwarder entry: the `system` chain alias + connect-time expansion, IClientPlatform.DetectSystemDns on every OS, the read-only systemDns key on GET /api/routing, the DNS page detected row'
  - id: issue-160-dns-observation
    resource: https://github.com/idchrono/id-network/issues/160
    title: 'Android: DNS observation feeding IpDomainMap — TunDnsResponder gains onForwardedAnswer, AnnounceConnect carries the sink, the record gate reads the combined wish live'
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
    title: ClientDnsMode enum + wire names (ClientDnsModes) — DnsForwarding | System, Default = System; the enum knows only the new names (the direct-doh migration alias was deleted by #134)
  - id: routes
    resource: src/IdNet.Client.Core/Tunnel/DohProviderRoutes.cs
    title: Provider route owner (direct host routes per provider, per-provider state file, CleanupLeftovers)
  - id: forwarder
    resource: src/IdNet.Core/Dns/DnsForwarder.cs
    title: The shared resolver pipeline (plan dns-doh-failover-cache) — TTL cache + single-flight + ordered provider failover + per-provider breaker + serve-stale
  - id: doh
    resource: src/IdNet.Core/Dns/DohClient.cs
    title: Pinned-endpoint seam, protectSocket (Android), UpdatePinnedAddresses, ResolveAddressesAsync (re-pin over DoH)
  - id: dnsserver
    resource: src/IdNet.Core/Dns/DnsServer.cs
    title: ForwardMode.Doh without upstreams = SERVFAIL (no plaintext fallback); ForwardMode.Direct = zone-only; Counters carry cache/stale hits
  - id: bind
    resource: src/IdNet.Core/Net/WinResolverBind.cs
    title: Windows :53 bind-fallback chain (plain → SO_REUSEADDR → marker alias)
  - id: providers
    resource: src/IdNet.Core/Dns/DohProviders.cs
    title: DoH preset table (cloudflare / google / adguard / https URL) + DefaultProviders chain (the class kept its name — the presets are DoH; the LIST around it is mixed)
  - id: grammar
    resource: src/IdNet.Core/Dns/DnsForwarderGrammar.cs
    title: The one entry grammar — preset | the `system` alias (#167) | https URL | IPv4[:port] (TryParseEntry, plain-first read, loopback/any refused, Error() is the single 400 wording shared by settings/API/UI)
  - id: plainclient
    resource: src/IdNet.Core/Dns/PlainDnsClient.cs
    title: Plain UDP/TCP forwarder transport (retries, timeout, TC→TCP, SO_MARK/protect seams, source-port bind seam — tests only since #341; SourceRangeWidth 16)
  - id: routing
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RoutingSettings.DnsMode / DnsProviders (ordered mixed list), SetDns (unknown stored values read as system; retired entries reject the write BY NAME); stored retired dns-forwarding names read as never-set — the one-time load migration was deleted by #134
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: dnsMode / dnsProviders slots on GET/PUT /api/routing (strict PUT, removed names 400, the retired dohProviders list and dohProvider scalar refused by name); GET also emits the display-only systemDns array (#167)
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/dns/DnsCard.tsx
    title: DNS page's card (own nav tab since plan web-ui-dns-updates-pages) — mode selector (2 items, system marked default, no visible Field label since plan #102 — the subtitle states the choice once), ordered forwarder multi-select shown for dns-forwarding only (add presets/custom entry — free URL or IPv4[:port] field, remove, ↑/↓, a DoH/DNS transport chip per row)
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: 'dnsModeLineView — the Connection card''s dns line: the DoH warning only (null without errors; plan #102 dropped the mode/provider words and the 60 s highlight) + validateDnsEntry/dnsEntryTransport — the UI mirror of DnsForwarderGrammar (plan dns-forwarding #135), rejection string verbatim'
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
  - id: ui-dns-page
    resource: src/IdNet.Client.Core/Web/ui/src/pages/DnsPage.tsx
    title: The DNS page — detected System DNS row (#dns-system-row / #dns-system-add) above the chain with the once-per-chain add, an honest notice when detection answers nothing, the `system — this machine's DNS` preset option (#167)
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Pinning, no-fallback, provider routes, exclusion, engine mode matrix, degrade-to-system, multi-provider failover/drop/degrade, per-provider re-pin (settings store covered by RoutingSettingsTests)
  - id: issue-171-resilient-resolver
    resource: https://github.com/idchrono/id-network/issues/171
    title: 'Intermittent total DNS silence during a session — an unexpected socket error (Windows ICMP port-unreachable → SocketException 10054) killed the resolver receive loop unobserved; the loop now survives every exception with a throttled warn + ReceiveErrors counter, and SIO_UDP_CONNRESET is disabled at bind on Windows'
---

# Purpose

Every full-tunnel desktop session (Linux, macOS, Windows) runs a loopback resolver that answers `*.idnet` from the mesh
> **#144 UI:** the DNS settings live on their own **DNS** page (`#/dns`, `DnsPage.tsx`): mode, ordered chain, discard/save. Connection shows only a compact `DnsSummary` (mode, chain, DoH warning) with `Manage DNS →`. The description below of a DNS card on Connection is historical.

directory. The machine-wide **DNS mode** — one choice for every profile, configured on the web UI's dedicated **DNS** page (plan web-ui-dns-updates-pages) — decides
what happens to every other name, and whether system DNS is redirected through that resolver at all:

| mode | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `system` **(default)** | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |
| `dns-forwarding` | `ForwardMode.Doh` over the **DnsForwarder** — an ordered **mixed forwarder list** (DoH presets/URLs, plain `IPv4[:port]` servers and the live `system` alias — each entry dialing on its own transport), **no plaintext fallback** | redirected (always) | out this machine's own connection — DoH over 443 or plain UDP/TCP :port, first entry that answers wins | this machine's IP (at every forwarder it dials) |

`system` is the deliberate default (plan dns-two-mode-unification reversed the earlier DoH default): don't
touch system DNS unless the user opted into forwarding. The trade-off is accepted and stated in the UI: `*.idnet` names do not
resolve system-wide in `system` mode — reach peers by overlay IP (a desktop's loopback resolver still answers if you
query it directly), and per-domain exit rules go inert (nothing is observed). An exit-node session never full-tunnels
itself: zone-only resolver, no redirection — the stored mode is ignored: effective `system`
(reported as such by `DnsStatus.DnsMode`), no provider pre-resolution or pin at connect, no re-pin loop. No protocol or server
changes — the choice is purely client-side machine state. Android carries the same two modes in its `routing.json`
settings ([Android client](../../clients/android-client.md#dns-two-modes-dns-forwarding--system)), answered by
the in-tunnel [TunDnsResponder](#android-the-same-two-modes-through-tundnsresponder) in `dns-forwarding` mode.

**Removed modes.** The former `tunnel-doh` (DoH through the tunnel) and `gateway` (system DNS steered to a
Dns-capable exit node) are gone along with all of their machinery — the exit-node DoH serving stack, the directory DNS
capability bit, the `DnsPolicy` push and the :53 steering rule ([wire protocol](../../core/wire-protocol.md)). A stored
removed name reads as `system` (the tolerant parse) and is rewritten on the next save; the strict API rejects it
([settings](#settings--api)).

**Renamed mode.** Plan dns-forwarding ([#135](https://github.com/idchrono/id-network/issues/135)) renamed
`direct-doh` → `dns-forwarding` and the `dohProviders` list → `dnsProviders`; nothing else about the mode changed.
The retired names have no readers any more — [#134](https://github.com/idchrono/id-network/issues/134) deleted the
one-time load migration, so a `routing.json` still carrying them falls under the general rule for retired shapes:
the unknown mode reads as `system`, the unknown list key as never-set, and the next save drops both
([#5](https://github.com/idchrono/id-network/issues/5)). The strict API and `SetDns` still refuse them **by name**
so old callers learn the names died; the wire, API and enum know only the new names.

**`system` alias entry.** Plan system-dns ([#167](https://github.com/idchrono/id-network/issues/167)) admits one more
chain entry: the literal `system` — not an address but *the DNS servers this machine's OS uses right now*, expanded
**at connect** so it keeps the chain's apply-at-next-connect semantics (every connect re-detects; a live session never
re-follows). The stored and wire value is the alias itself — detection lives at two edges only: the engine expands it
into the detected plain :53 servers before the connect's provider setup (a once-per-connect lazy snapshot, taken only
when the chain references it), and the DNS page *shows* what would be expanded through GET /api/routing's read-only
`systemDns` key. Detection never fabricates an entry: the grammar itself is the filter, so loopback stubs (a
systemd-resolved/ICS `127.x`), `0.0.0.0` and IPv6 never survive anywhere — the user sees them at most as absent, and
in the honest "could not detect" copy, never as a dial target.

# Settings & API

- **Routing settings, not profile fields** — `RoutingSettings.DnsMode` (`"dns-forwarding"` | `"system"`; missing or
  unknown — the retired `"direct-doh"` included, its migration was deleted by
  [#134](https://github.com/idchrono/id-network/issues/134) — reads as
  `system`, so a removed name such as a stored `"tunnel-doh"`/`"gateway"` reads as `system` until the next save rewrites
  it) and `RoutingSettings.DnsProviders` — an **ordered chain of mixed forwarder entries** (each a preset `cloudflare` |
  `google` | `adguard`, the live `system` alias (#167), an `https://` URL, or a plain `IPv4[:port]` server — see the
  grammar below; never-set reads as
  `DohProviders.DefaultProviders` = `cloudflare, google, adguard`;
  an empty list is legal — nothing survives connect → the session degrades; only meaningful in `dns-forwarding` — `system`
  keeps whatever is stored), stored as the
  `DnsMode`/`DnsProviders` (JSON array) keys of `~/.config/idnet/routing.json` — plan dns-doh-failover-cache retired
  the single `DohProvider` scalar key (no migration; an old file's scalar reads as the default chain, [#5](https://github.com/idchrono/id-network/issues/5));
  plan dns-forwarding ([#135](https://github.com/idchrono/id-network/issues/135)) renamed the list key to
  `DnsProviders`; the stored `dohProviders` array that survived in old files is an unknown key read as never-set,
  dropped by the next save ([#5](https://github.com/idchrono/id-network/issues/5) —
  [#134](https://github.com/idchrono/id-network/issues/134) deleted the one-time migration that used to rewrite it)
  ([store](../exit-routing/routing-settings.md)). DNS egress shapes every connection this device makes and has no
  server-side meaning, so it lives with the LAN-bypass subnets, not in a saved *server* configuration. Never-set keys
  are omitted from the file. `profiles.json` carries no DNS keys: any `DnsMode`/`DohProvider` key found there is ignored
  on load and dropped on the next save.
- **Preset table** — `DohProviders.Resolve(urlOrPreset)` (AdGuard = the *unfiltered* endpoint), `DefaultProviders`
  (the never-configured chain) and `DefaultPreset`; the Android picker and the desktop DNS page's card share
  it, so both accept the same values. Per-entry state (pins, breaker, routes) is keyed by the stored entry string.
- **Entry grammar** — `DnsForwarderGrammar` (#135) is the ONE parser for a list entry: `TryParseEntry` reads plain
  first (`IPv4[:port]` — strict dotted quad, port defaults to 53, loopback and `0.0.0.0` refused, no abbreviated
  forms — plain entries reach ANY address, the #135 feature), then a preset name — `system` parses to its own
  `DnsEntryKind.System` (#167) — then an absolute https URL, and an absolute **http** URL only when its host is a
  **private** destination (#221: `IpPrivacy.IsPrivateHost` — loopback 127/8 & `::1`, RFC1918, link-local 169.254/16,
  CGNAT 100.64/10 incl. the mesh overlay, or the literal name `localhost`; hostnames never resolve, never trusted);
  `Error(entry)` is the single rejection wording
  (`unknown DNS forwarder '<x>' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)`)
  quoted verbatim by `SetDns`, the API 400 and the UI's `validateDnsEntry`. `IsNonPrivateHttpEntry` names the one
  rejected class that pre-#221 grammars accepted (well-formed http URL + non-private host) so the routing.json load
  filter can warn on it instead of dropping silently. Plain entries resolve **nothing** at
  connect — the address is the endpoint; DoH entries keep the pre-resolve/pin/re-pin life below; `system` expands to
  plain servers at connect (Lifecycle step 1) and has no static `ResolveEntry` meaning (null — nothing dialable is
  stored).
- **Wire names** — `ClientDnsModes.DnsForwarding` (`"dns-forwarding"`) / `System` (`"system"`); `TryParse` (strict, the
  API validation — anything else is null, retired names included), `ParseOrDefault` (tolerant, stored files — removed
  names read as the default), `ToWire()`.
- **API** — `GET/PUT /api/routing` carry the `dnsMode` + `dnsProviders` slots: present sets, absent keeps; GET always
  emits `dnsProviders` as an array, in order. A removed or unknown mode is a 400 (`unknown DNS mode '<name>' — use
  dns-forwarding or system`); the list is strict — a non-array is `dnsProviders must be an array of DNS server addresses, provider names or https URLs`, a non-string item names its index, an out-of-grammar entry is the `SetDns`
  message naming it, and validation completes before anything is written. The **retired** names are refused **by
  name**: `dohProviders` (`dohProviders is retired — send dnsProviders, an ordered array of DNS server addresses, provider names or https URLs`),
  `dohProvider` likewise, and the
  `direct-doh` mode string — a deliberate deviation from ignore-unknown-keys so old clients learn the names died
  (the refusal lives only on the wire; the stored file just reads the retired names as never-set). Profiles never carry them: `PUT /api/profiles/{id}` accepts only `name`
  (plan #20 — any other key is a 400) and there is no create route. **GET additionally emits `systemDns`** (#167) —
  `[{address, source}]`, the platform's answer from `DetectSystemDns()` at that moment (always present; `[]` means
  could not detect; per-OS caches make repeat GETs cheap). A DISPLAY-ONLY mirror: nothing stores it, PUT never reads
  the key (present or absent — it cannot set, clear or 400 anything), and the alias itself travels inside
  `dnsProviders` like any other entry.
- **Engine input** — `ConnectParams.DnsMode` / `DohProviders` (`IReadOnlyList<string>?` — the engine-internal slot kept
  its name, the entries are mixed). `ConnectParams.DnsMode`
  defaults to `System` — callers that never choose keep the system's DNS untouched; `DesktopApp.RequestConnect` passes
  `Routing.DnsMode`/`Routing.DnsProviders`.
- **Applied at connect time** — no mid-session hot-swap; save on the web UI's **DNS** page and reconnect.

# Lifecycle

1. **Pre-resolve every DoH entry at connect** (`Engine.ConnectCore`, before the TUN exists; only in `dns-forwarding`):
   the list is parsed entry-by-entry with `DnsForwarderGrammar.TryParseEntry`. **Plain entries resolve nothing** — the
   address IS the endpoint (dedup by `(address, port)`; the log says the entry "goes out directly"). A DoH entry's host
   is resolved with plain system DNS — IPv4 only (an IPv6 address would bypass both the
   tunnel and the IPv4 host routes), bounded by `ProviderResolveTimeout` (5 s per entry). A provider whose host is
   dead at connect is **dropped from the session** (warn naming it; its absence never fails the connect); duplicate
   entries collapse; entries matching neither grammar drop with a warn (the message quotes `DnsForwarderGrammar.Error`).
   **The `system` alias expands here** (#167): the first time the loop reaches a `System`-kind entry (lazy — and only
   if the chain references it at all) the engine calls `_platform.DetectSystemDns()` ONCE and keeps that snapshot for
   the connect; each detected server becomes a plain :53 provider in the alias's place (dedup by endpoint against
   entries already accepted, the same first-wins rule), and the survivors are ordinary plain entries from then on —
   no re-pin, no routes, and Android's `AnnounceConnect` bake simply sees them. Nothing detected → the alias drops
   with a warn naming the cause; the rest of the chain lives, and a chain whose ONLY entry was the alias lands in the
   zero-survivors degrade above.
   **Zero survivors** → the session runs `system` with a loud log
   line (names keep resolving as ordinary tunnel traffic); the connect itself never fails on it.
2. **Provider routes** (`DohProviderRoutes`, created in `PumpAsync` after routing setup and BEFORE the `LocalExitRouter`,
   so its exclusion set is live from the router's first apply) — direct-only now: on macOS/Windows a host route per
   pinned IP of **every DoH provider** out the physical interface (`AddDirectRoute`) — a plain entry needs no route
   (its address is a direct one; it joins the leak-guard allow list instead, see [leak guard](../exit-routing/leak-guard.md)), grouped by owning provider so a
   re-pin moves only its owner's routes (`SetPins` takes the whole ordered `(url, pins)` list), in either base. On Linux no route — the DoH socket carries
   `SO_MARK` 0x4944 and the fwmark rule sends it to the main table (`Engine.SocketMarkEscapes`); the helper is not
   created there. The into-tunnel route kind (the former tunnel-doh path) is gone. Pinned IPs are excluded from
   `LocalExitRouter`'s per-IP sets for the whole session (independent of the base), so the two owners never add or
   remove the same route (Windows deletes host routes by destination alone). The applied set is mirrored per provider to
   `doh-provider-routes.json` (`Providers: [{Url, Direct: […]}]`; deleted when empty; `CleanupLeftovers` also clears
   and deletes a file still carrying the retired single-provider shape); `cleanup-routing` on every platform calls
   `DohProviderRoutes.CleanupLeftovers`. A failed add stays out of the applied set and is retried on the next re-pin or
   base switch.
3. **Resolver + redirection** (`EnsureLocalDns`; the forwarder kind waits for `DnsRoutingReady`):
   - The DoH resolver is built with no upstreams; foreign names go through the shared **`DnsForwarder`**
     (`src/IdNet.Core/Dns/DnsForwarder.cs`), which owns the whole egress pipeline (see below) — with no forwarder
     attached (legacy seams) `DnsServer.ForwardQueryAsync` has nothing to fall back to and SERVFAILs,
     never plaintext :53.
   - Redirection (dns-forwarding only): Linux [IDNETDNS chain](dns-redirect.md), Windows
     [adapter-DNS override](win-dns-override.md), macOS the **active network service's DNS override**
     ([macOS override](pf-dns-redirect.md)) — the resolver binds loopback:53 there (a service's DNS list has no port), the
     previous servers are snapshotted and restored, and the install is proven through the OS resolver instead of the
     kernel. On Windows the resolver binds loopback:53 whenever the
     override is wanted (adapter DNS has no port) — at the address `WinResolverBind`'s fallback chain could actually
     hold (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias, never the dnscache stub's `127.0.0.53`), and the
     override points the adapters at exactly that address. On macOS the address comes from
     `MacResolverBind`'s ladder (`127.0.0.1`, else `127.0.0.2..127.0.0.9`; `127.0.0.53` is mDNSResponder's own stub and
     never a candidate), and `SetupDnsRedirectWithPlainEscape` means the same thing as `SetupDnsRedirect`: the
     plain-forwarder source-port escape existed only for pf's `rdr`, and macOS installs no `rdr` any more (#322).
   - **The install is proved, not assumed** (#312, macOS revised by #322). On Linux/Windows the platform can read its
     redirect back (the nat chain, the adapter lists) and Android answers on the tunnel fd — those mark it proven at
     install. On macOS — a system-resolver override — the proof goes through the path that matters:
     `Engine.ProveSystemDnsRedirect` resolves one fresh `idnet-probe-<16 hex>.invalid` through
     `Dns.GetHostAddressesAsync` (mDNSResponder, not this process's socket) and requires the session resolver's
     `DnsServer.Counters.Queries` to rise within 2 s; NXDOMAIN, REFUSED and a forwarded answer all count. A miss means the
     override was installed and the OS still answered elsewhere, so the previous servers are restored **at once** — no
     retry — and the session degrades with the layer word `system DNS does not reach the session resolver (…)`. #312's
     loopback self-test (a fresh query from an ephemeral port to `127.0.0.53:53` counted by the resolver within ~1 s)
     survives behind its `LoopbackProbeSender` seam as the behaviour test; no production adapter takes that path today.
   - **Failed redirection installs are retried**: a failed `SetupDnsRedirect` is NOT converged state — it retries in place
     with a short backoff (3 attempts × 2 s), then again on every later policy change, without rebuilding an
     already-healthy resolver; one transient kernel or tool fault at session start cannot leave system DNS unredirected
     for the whole session. A **proof miss** is not retried: on macOS the override was installed and the OS answered
     elsewhere, so one attempt is the verdict. A resolver that cannot bind (on macOS: `MacResolverBind` exhausts all nine
     loopback aliases — `loopback :53 is taken on every alias`, and nothing is pointed anywhere), or whose redirection
     still fails after those retries, flips THIS
     session to `system` (`DegradeToSystem`) — the provider routes are disposed, their IPs handed back to the local-exit
     router, and the matrix re-runs once (`EnsureLocalDns` loops at most two passes). Reconnect to retry dns-forwarding.
4. **Observation composes** ([exit routing](../exit-routing/exit-node-domain-routing.md),
   [capture mode](../exit-routing/domain-capture-mode.md)): the DoH resolver's `onForwardedAnswer` feeds `s.Domains`
   whenever the policy wishes observation — the routing table's wish, the observe flag OR an enabled domain row
   (`RoutePolicy.ObservesDns` since [#283](https://github.com/idchrono/id-network/issues/283); before it, the exit-rules wish OR the internet filter's) — in a Full-tunnel (non-exit-node)
   session (`RulesApply` — since plan full-tunnel-app-domain-rules EVERY full-tunnel session applies it; the RECORD gate
   has read the combined wish live since #160, fixing the wish-only-armed-the-resolver gap where answers were
   thrown away) — read live, so flipping
   rows/capture needs no rebuild and no second resolver.
   Since #160 Android's in-tunnel responder feeds THE SAME map — its answers reach it through the sink carried by
   `AnnounceConnect` (the phone resolves on the tunnel fd, so the desktop-shaped loopback resolver observes nothing there
   by construction). Observation is **forwarder-fed only** now on every platform: the former gateway-mode forwarding resolver (and its captured upstreams) is gone,
   so observing what this machine resolves requires `dns-forwarding` (either transport feeds the answer the same way).
5. **Re-pin** every `DohRepinInterval` (30 min), **per DoH provider** (plain entries hold their endpoint — the loop
   skips them): the provider's own hostname is resolved **over DoH
   through its current pin** (`DohClient.ResolveAddressesAsync`) — never through system DNS, which points at us. A dead
   own-dial falls back to asking **through another provider's client** (the log names the helper); a provider whose re-pin
   gets no answer keeps its last-good pins. A new set moves routes first (stale
   out → `LocalExitRouter.Apply()` releases its own routes for the new IPs → ours in), then
   `DnsForwarder.UpdatePinnedAddresses` + `DohClient.UpdatePinnedAddresses` rebuild the pooled handler, so no connection
   ever goes to an unrouted address. An engine auto-reconnect tears the redirection down first, so it re-pins from a clean
   system resolver at step 1.
6. **`system`** short-circuits every step above: `ClientDnsModes.IsDoh()` is false (kept as the "a forwarding mode"
   predicate), so no pre-resolution or pin (step 1),
   no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so the resolver is
   zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system DNS untouched (mode
   system)"). `DegradeToSystem` returns early — nothing in the mode can fail into a degrade. The connect log line says
   `dns system`.
7. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed (macOS: every service the
   override recorded restored from `dns-override.json`, which is then deleted), provider routes disposed —
   all before the local-exit routes and the global routing flush. An exit-node session never redirects at all: the engine
   forces its effective mode to `system`.

# The forwarder pipeline (DnsForwarder)

One class, shared by the desktop `DnsServer` and Android's `TunDnsResponder` (plan dns-doh-failover-cache). Per query:
parse → **fresh cache hit** (A answers only) → **single-flight join** (concurrent queries for one name share one
upstream exchange, each waiter gets its own id patched back) → the **ordered entry loop**: dial entry i on its own
transport — a `DnsForwarder.Provider` carries either a DoH url (+pins) or a plain `IPEndPoint` (#135); the default
transport factory builds a `DohClient` for urls and a `PlainDnsClient` for endpoints (`DohClientFactory` seam: plain
slots are built by the forwarder itself, the seam only shapes DoH). On
failure its per-entry **breaker** counts (2 failures → open, cooling 30 s, doubling per open up to a 300 s cap,
half-open probe; one throttled `doh-breaker-open:{entry}` log line per opening, `doh-breaker-close:{entry}` on recovery;
skipping a cooled entry logs nothing) → store the answer with its TTL. A successful failover words one throttled
`doh-failover:{entry}` line ("answered by … after N earlier provider(s) failed"). Exhaustion: **serve-stale** — an expired
cached answer within `clamp(ttl, 30, 1800)` s of grace is served with TTL rendered 3 (no event, counters show it); else
one aggregated `AllProvidersFailed` event (every entry + reason) → SERVFAIL. Cache: LRU 2048 entries, TTL capped at
3600 s, NXDOMAIN cached 30 s; pins refresh live (`UpdatePinnedAddresses`, DoH entries only). Counters ride the stats
frame: `cacheHits`,
`staleHits` and per-entry `providerForwards` (order-aligned with `dnsProviders`). Never a plaintext :53 fallback —
a PLAIN entry IS plaintext to a configured server the user chose, never a silent fallback to it.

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
  in those records may be labels followed by a compression pointer, the root name or a pointer chain (followed under the
  same hop guard as answer names). A well-formed answer therefore parses instead of becoming a failover and finally
  SERVFAIL; a truncated record, a dangling or cyclic pointer, or a reserved label type is still rejected.
- **At most 32 queries are answered at once** (`DnsInFlightLimiter.DefaultMax`). The desktop receive loop always had this
  bound; Android's `TunDnsResponder.Consume` now shares it — a query over the bound is still consumed (it never belongs to
  the mesh) but dropped unanswered and counted in `TunDnsResponder.DroppedQueries`, with one throttled
  `dns-inflight-cap` log line. A random-subdomain storm from a local app no longer starts one task and one DoH request
  per name; the querier's stub resolver retries.

Cancelling abandons the wait, but the forward runs to completion and still fills the cache. `Engine.ResolveAsync`
reaches the live session's resolver, and is null while idle.

# Android: the same two modes through TunDnsResponder

Android has no desktop-style redirect — its `dns-forwarding` is answered inside the tunnel
([Android client](../../clients/android-client.md)):

- The per-device choice lives in `routing.json` (`dnsMode` = `"dns-forwarding"` | `"system"`, default `system`; the
  retired `"direct-doh"` reads as `system` like anything unknown — its load migration was deleted by #134; a stored
  `"gateway"` or anything else likewise reads as `system`), with
  the ordered mixed forwarder list (`dnsProviders`, same grammar) — edited on the SPA DNS page like desktops.
- `dns-forwarding`: the DNS shape is the ENGINE's, not the platform's (plan [#137](https://github.com/idchrono/id-network/issues/137)):
  the engine pre-resolves every configured DoH entry's host over the ordinary network before the tunnel exists (plain
  entries need nothing — their parsed endpoint IS the provider) and `AnnounceConnect` carries the **effective** mode +
  the survivors **with their connect-time pins** (`IReadOnlyList<DnsForwarder.Provider>`); `Establish` bakes exactly
  that and resolves nothing itself. A session whose DoH hosts ALL fail pre-resolution is announced `system` — no
  `AddDnsServer`, no carrier, no responder, exactly like a user-picked system (the pre-#137 platform-side second
  policy parked dead hosts on EMPTY pin sets, so a fully dead chain still baked a carrier + zone-only responder and
  every foreign name SERVFAILed); a forwarding announce with an empty list — a shape the engine never sends — warns
  and likewise behaves like system. The phone's resolver is pointed INTO the tunnel and a `TunDnsResponder`
  (`src/IdNet.Core/Dns/TunDnsResponder.cs`, with the `TunIp` IPv4/UDP codec) consumes the device's DNS packets off the
  tunnel fd: `<device>.<network>.idnet` from the live member directory, a provider host from its
  pre-resolved pin set (recursion guard; the pin map never holds plain entries — an endpoint is not a host to guard),
  and foreign names over the `DnsForwarder`'s transports — DoH clients and plain UDP clients alike — on
  **protected sockets** (`VpnService.protect` — direct egress outside the tunnel), chain order and breaker included.
  **No plain-UDP fallback** — the whole chain failing answers SERVFAIL, the same posture as the desktop resolver.
  Since plan [#160](https://github.com/idchrono/id-network/issues/160) the responder carries an `onForwardedAnswer` hook
  (Establish passes the sink announced by the engine): every forwarded NOERROR answer feeds the session's `IpDomainMap`,
  letting DNS-observation consumers (the [routing table](../exit-routing/routing-settings.md)'s domain rows) see phone traffic — while those rows themselves stay not-applied on Android.
- **The carrier ladder**: rung 1 is the canonical `AddDnsServer("127.0.0.1")`; some devices (proven on Samsung One UI)
  reject loopback tunnel DNS servers outright from `VpnService.check`, so the platform falls back to carrying the resolver
  on an UNOWNED address inside the overlay subnet (queries then arrive as ordinary routed packets; our own interface IP
  would be delivered in-kernel and never reach the fd). Core supports this via `TunIp.TryParseDnsQuery(…, alsoAcceptDestination)`
  + `TunDnsResponder(carrierAddress:)` — claim queries aimed at the carrier and reply FROM that exact address.
- `system`: no `AddDnsServer`, no responder — the phone's resolvers stay exactly as they are and their :53 rides the
  tunnel as ordinary traffic.
- **Detecting the phone's own servers** (#167): `DetectSystemDns` asks `ConnectivityManager` for the active network's
  `LinkProperties.DnsServers` — public since API 21, so every supported Android (8+, minSdk 26) answers; #321 lowered
  the former API 31 gate, which had emptied the list on Android 8–11. An empty list now means no active network or no
  servers, and the DNS page's "Could not detect this machine's DNS servers" notice covers it. Labeled by transport (Wi-Fi/Cellular). The `system`
  alias itself needs nothing platform-specific — the engine expands it to plain survivors before `AnnounceConnect`,
  so the bake is the ordinary plain-entry path.
- Android never steers: the former `SteerDns` option and the :53 steering rule are gone from Core.

# Interface (new / changed members)

| type | member | notes |
|---|---|---|
| `ClientDnsModes` | `Default = System`, `IsDoh(this ClientDnsMode)` | `IsDoh` = dns-forwarding only — every "a forwarding mode" branch in the Engine (pinning, routes, re-pin, degrade, `DnsStatus` entries/pins) uses it, so `System` can never fall into one |
| `DohClient` (Core) | ctor `protectSocket`, `pinnedAddresses` (optional) | pinned → `ConnectCallback` uses the pin for the URL's host and the handler sets `UseProxy = false`; Android passes `protectSocket` for direct egress (desktop Linux uses SO_MARK via `useSocketMark`) |
| | `PinnedAddresses`, `Host`, `UpdatePinnedAddresses(list)` | empty list ignored (keep the last good pin); same set keeps the warm pool |
| | `UpdateUrl(url)`, `ResolveAddressesAsync(host, ct)` | a host change drops the pin (the caller re-pins); A records over DoH, null on failure / no A |
| `DohProviderRoutes` | `SetPins(IReadOnlyList<(Url, Pins)>)`, `Apply`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | direct host routes only, grouped by owning provider (a re-pin moves only its owner's routes); `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `DnsForwarder` (Core) | ctor `(providers, diag, transportFactory?, …)`, `ForwardAsync(byte[])`, `ProviderClient(url)`, `UpdatePinnedAddresses(url, pins)`, `Stats`/`CacheHits`/`StaleHits`/`ProviderForwards`, `event AllProvidersFailed`, `ProviderUrls` | the whole egress pipeline (cache → single-flight → ordered failover → breaker → serve-stale); constants: cooldown 30 s doubling to 300 s, 2 failures to open, LRU 2048, TTL cap 3600 s, negative 30 s, stale grace `clamp(ttl,30,1800)` |
| `DnsForwarder.Provider` | `(Entry, Pins?, Endpoint?)`, `IsPlain` | mixed list (#135): a `Provider` is a DoH url (+pins) or a plain `IPEndPoint`; the `transportFactory` seam gets the same `Provider` and shapes `DohClient`/`PlainDnsClient` per kind — the DEFAULT builds both itself |
| `IClientPlatform` | `AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null, Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)` | plan #137: `p.DnsMode` is the EFFECTIVE (post-degrade) mode and the payload is the engine's survivor list with its connect-time pins (null in system mode) — the ONE source of the DNS shape a one-shot platform bakes; platforms never pre-resolve. Plan #160: the third parameter is the session's DNS-observation sink (question name, A-record IPs, TTL) — a platform answering outside the engine's resolver (Android on the tunnel fd) forwards its forwarded answers there; the engine gates recording on the live combined wish. Desktops keep the default no-op (Linux overrides only for its app-groups note, ignores both payloads) |
| `DnsForwarderGrammar` (Core) | `TryParseEntry(text, out kind, out plainEndpoint?)`, `Error(entry)`, `IsEntry(text)`, `KindOf(text)` | the one entry grammar (preset \| `system` alias \| https URL \| `IPv4[:port]`; `DnsEntryKind { DoH, Plain, System }`); `Error` is THE rejection wording shared by `SetDns`, the API and the UI (`validateDnsEntry` mirrors it verbatim) |
| `IClientPlatform` | `DetectSystemDns()` → `IReadOnlyList<SystemDnsServer>`; `SystemDnsServer(string Address, string Source)` | plan #167: this machine's currently-used DNS servers — DIM default `[]` (an unknown platform refuses by absence), NEVER throws, and every survivor is grammar-valid plain IPv4 text (loopback/any/IPv6 can never pass). Linux: `resolvectl dns` then resolv.conf (5 s cache); macOS: the `dns-override.json` snapshot while it yields recorded servers (the live answer would be the override itself), else `scutil --dns` (5 s cache) with the override's `127.0.0.1..9` markers filtered; Windows: UP non-loopback adapters' DnsAddresses; Android: LinkProperties DNS (public since API 21 — every supported Android 8+, #321). Consumed by the Engine's connect-time alias expansion, the doctor's `doh-reachability` (probes the detected :53s for the alias entry) and the `systemDns` GET key |
| `PlainDnsClient` (Core) | ctor `(endpoint, timeout?, retries?, useSocketMark?, diag?, protectSocket?, sourcePortRange?)`, `ResolveAsync`, `Stats` | plain UDP/TCP transport (#135): 512-byte exchange, TC bit → immediate TCP retry, one socket per attempt; the `sourcePortRange` bind seam (`SourceRangeWidth = 16`) is TEST-ONLY since #341 — the old macOS default bound every dial inside 53500..53515 (the pf `rdr` loop escape, #135), but #322 retired that redirect and the dead 16-port window only made concurrent dials collide (`EADDRINUSE` → breaker churn); the default (`DefaultSourcePortRange`, pinned by tests) is null, so plain sockets use ephemeral source ports like every other platform |
| `DnsServer` (Core) | `Counters` (7-tuple ending `CacheHits`, `StaleHits`, `ReceiveErrors`) | cache hits never counted as forwards; 0 outside a DoH session; `ReceiveErrors` = receive-loop exceptions swallowed since process start (#171) |
| `DnsServer` (Core) | receive-loop resilience + `SIO_UDP_CONNRESET` off at bind (#171) | every exception except cancellation no longer kills the `ReceiveLoopAsync` task — it counts, logs a throttled `dns: resolver receive error: … (loop continues, #N in a row)` warn, pauses 50 ms once faults repeat, and the next datagram resets; success at cancellation still breaks the loop cleanly. Before this a Windows ICMP port-unreachable answering the resolver's connected UDP socket surfaced as an unobserved `SocketException(10054)` and the resolver went silent for the whole session (the #171 field symptom). Additionally on Windows the socket is tuned at bind with `IOControl(unchecked((IOControlCode)0x98000018), [0])` — `SIO_UDP_CONNRESET` off, the behaviour .NET never disabled itself and exposes no enum member for — so connected UDP sockets stop raising 10054 in the first place; the tuner runs before bind, failures are swallowed like everything else on this path |
| `DnsServer` (Core) | ctor `socketTuner: Action<Socket>? = null`; `ReceiveSeam` (internal) | test seams: the tuner receives the bound `Socket` in both construction shapes (plain/reuseAddress); the seam overrides one receive call (throw/continue) to prove loop resilience without a real ICMP peer |
| `LocalExitRouter` | ctor `excluded` predicate | pinned provider IPs stay out of the router's per-IP sets for the whole session |
| `DnsServer` (Core) | `ResolveAsync(name, ct)` → `DnsResolution` (#300) | the UDP handler's own path (`AnswerAsync`: count → zone → forwarder + observation, or REFUSED when zone-only) run in-process for the route trace, with the answering source, forwarder entry and cache flag |
| `DnsForwarder` (Core) | `ForwardTracedAsync(byte[])` (internal, #300) | the forward pipeline with its provenance `(Answer, AnsweredBy, FromCache)`; `ForwardAsync` is this path with the provenance dropped |
| `DnsServer` (Core) | `ForwardMode { Direct, Doh }` | `Doh` forwards foreign names over the attached forwarder (no survivors = SERVFAIL); `Direct` (the default) answers the zone only and REFUSES everything else. The forwarding/`Tunnel` kinds and the plain-upstream path are gone (the enum name `Doh` outlives the transport) |
| `TunDnsResponder` (Core) | `Consume(byte[] ipPacket)`, `DroppedQueries` | Android's tunnel-fd DNS answering (zone + pinned host + protected DoH; true = consumed), bounded to 32 in-flight answers like `DnsServer` — the drops are counted (#321) |
| `TunDnsResponder` (Core) | ctor `onForwardedAnswer: Action<string, IReadOnlyList<IPAddress>, int>? = null` | plan #160: forwarded NOERROR A answers (name, IPs, longest A TTL — the desktop `DnsServer` hook's semantics; zone/pinned/SERVFAIL answers never fire it, observer faults are swallowed) go to the session's observation sink; the engine gates recording on the live wish |
| `Engine` | `DnsObservationStatus.DnsMode` / `DnsProviders` / `DnsPinned` (per entry, aligned) / `DoH` / `CacheHits` / `StaleHits` / `ProviderForwards` | effective mode (`"dns-forwarding"` | `"system"` — a degraded session reports `system`, empty list); the frame's entry list carries the stored text (a plain entry's "pin" is its own address); `Mode` stays `"doh"` or `"zone-only"`; the counter tail is the 1 Hz stats frame's |
| `Engine` | `DnsObservationStatus.ReceiveErrors` / `BindAddress` (#171) | resolver health tail: receive-loop failures since process start + the socket's actual bind address (a Windows marker alias like `127.0.0.54` when :53 is taken elsewhere); wire keys `receiveErrors`/`bindAddress` in the frame's `dns` object — typed and reported (diagnostic report, `DnsStatus`), deliberately not rendered in the SPA |
| `IClientPlatform` | `DnsRedirectUsesSystemResolver` (DIM, default `false`) | #322: whether `SetupDnsRedirect` points THIS machine's own resolver at the loopback resolver (macOS: the active network service's DNS list) instead of translating in the kernel. True ⇒ the resolver binds loopback:53 at the platform's ladder pick and the install is proved through the OS resolver (`Engine.ProveSystemDnsRedirect`); false keeps every other platform's own proof |
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health: whether resolved names are actually reaching the routing table — a DoH resolver behind a redirect that was not **proven** counts as not observing (macOS's proof is a fresh name through the system resolver, #322; Linux/Windows/Android are proven by the install itself) — and, when the wish wants them but nothing observes, the reason the once-per-apply `routing rules inert: …` log line quoted (Routing page's amber label) |
| `Engine` (internal test seams) | `ProviderHostResolver(url, ct)`, `DohClientFactory(url, pins, diag)`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath`, `LoopbackProbeSender`, `SystemDnsProbeSender` | production keeps the defaults; the forwarder's `transportFactory` adapter feeds the seam DoH URLs but builds plain transports itself. `LoopbackProbeSender(stub, name, ct)` (#312) scripts the loopback self-test — a delivered query proves the wiring, a swallowed one is the inert case — and its presence arms that proof on any host, so no test dials the machine's stub. `SystemDnsProbeSender(name, ct)` (#322) scripts the system-resolver proof the same way: a sender aimed at the session resolver proves the wiring, one that drops the name is the inert case |
| `TunDnsResponder` (Core) | ctor `providerPins: IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>` | per-provider pre-resolved pins (empty set → SERVFAIL for that provider's host; a non-A query for a pinned host answers NODATA) |

# Status / UI

The 1 Hz stats frame's `dns` object carries the fields above (`doH` = error-only DoH stats: count, last time, last
message). The Connection card shows a `dns:` line ONLY as the DoH warning — `dns: N DoH error(s), last: <msg>` in warn
colour, printed whenever the resolver reported errors (count > 0; no recency gate since plan
[#102](https://github.com/idchrono/id-network/issues/102), which retired the old effective-mode/provider/pins/port line
and the one-minute highlight — the DNS tab owns the mode words); the dedicated **DNS** page's card holds the mode selector and the **ordered forwarder multi-select** (rows with
↑/↓/remove + a **DoH/DNS transport chip** per row — presets/URLs ride DoH, numeric entries ride plain DNS — plus an add
row: preset picker or a free custom entry field (https URL or `IPv4[:port]`), duplicates refused — shown for `dns-forwarding` only) — one machine-wide choice for every profile, stated once in the card's own subtitle ("DNS for foreign
names while connected — one machine-wide choice for every profile (*.idnet always resolves from the mesh)") — plan #102 dropped the `#dns-mode`
Field label twin (the select keeps `aria-label="DNS for foreign names"`); the add row's custom entry is validated client-side (plan #72, per entry since plan dns-doh-failover-cache): `validateDnsEntry` (the `DnsForwarderGrammar` mirror, plan #135) flags anything outside the grammar with the server's 400 wording verbatim ("unknown DNS forwarder '<x>' — use cloudflare, google, adguard, system, an https URL (http only for a LAN/private address) or an IPv4 address (optionally with :port)") under the field (`#dns-provider-url-error`, `input-error` + `aria-invalid`) and disables both `#dns-provider-add` and `#save-dns` until fixed; an empty entry just means "nothing to add"; `#save-dns` PUTs `dnsProviders` in the visible row order and the dirty dot is order-sensitive; an empty chain renders an in-card warning (a dns-forwarding session would fall back to system DNS at connect). Above the chain sits the **detected System DNS row** (#167): `System DNS — <address> · <source>` per detected server (`#dns-system-row`) with ONE add button (`#dns-system-add`) that appends the `system` literal to the draft chain — disabled and reading "added" while the chain carries it (the preset once-per-chain rule); when detection answers nothing an info notice replaces the row ("Could not detect this machine's DNS servers — a saved `system` entry expands when a network provides them") with no button, and a PUT never carries `systemDns` back. The preset picker lists `system — this machine's DNS` beside the DoH presets; a `system` chain row's transport chip reads **DNS** (`dnsEntryTransport`'s alias rule — it expands to plain servers). The selector offers exactly two
items: "Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide) (default)" and "Forward DNS through
this device's resolver — list below". The frame also carries the chain (`dnsProviders` — live entry texts (DoH URLs and plain addresses alike), empty when degraded; `dnsPinned` — per-entry pin lists, aligned; a plain entry's pin list is its own address) and the forwarder counters (`cacheHits`, `staleHits`, `providerForwards` — per entry, same order).
A `system` session reports `dnsMode: "system"`, `dnsProviders: []`, `dnsPinned: []` —
and the Connection card prints no dns line for it at all (`dnsModeLineView` returns null without DoH errors). The Routing page's observation panel understands the `doh` resolver.

# Observation contract (#312, macOS proof revised by #322)

`DnsObservationStatus.ObservationActive` is the honest answer to "can a `domain` row match ordinary app traffic": it requires `RulesApply` (a full-tunnel, non-exit-node session), a DoH resolver (`DnsKind != ZoneOnly`), a redirect that is **installed** (`DnsRedirectInstalled`) **and proven** (`DnsRedirectProven`). The third flag is #312's: the kernel storing a rule proves neither that it translates nor that a lookup reaches us (the reporting host passed all of that while every domain row was inert), so each platform must prove its own redirect. Platforms that can read their redirect back — the Linux nat chain, the Windows adapter lists — and Android's in-tunnel responder (no redirect to install) mark it proven at install; **macOS is proved through the system resolver** (#322, see below). `ObservationActive` is false for an exit-node session by construction: `RulesApply` is false there (the engine also forces its effective DNS mode to `system`), so nothing needs observing and no inert reason is recorded.

A `dns-forwarding` session on macOS enforces the redirect the way macOS actually obeys it (#322): `IClientPlatform.DnsRedirectUsesSystemResolver` is true, so the resolver binds the first free loopback alias at **:53** (`MacResolverBind`: `127.0.0.1`, then `127.0.0.2`..`127.0.0.9`; `127.0.0.53` is mDNSResponder's stub and excluded), and `MacDnsOverride` points the ACTIVE network service's DNS list at that exact address — snapshotting the previous servers to `dns-override.json` before the first write and restoring them on teardown, on a failed apply and by `cleanup-routing`. The install is proven by `Engine.ProveSystemDnsRedirect`: one fresh `idnet-probe-<16 hex>.invalid` resolved through `Dns.GetHostAddressesAsync` must raise `DnsServer.Counters.Queries` within 2 s. A failed install (a refusing `networksetup`, a failed snapshot) is retried up to 3 times; a **proof miss** is not — the previous servers go back at once and the session degrades. The chain's `system` entry is expanded from the real servers before the override (and `MacPlatform.DetectSystemDns` serves the recorded snapshot while the override is live), so it can never resolve into the resolver it expands. Full mechanism: [macOS override](pf-dns-redirect.md).

On failure the session **degrades to `system`** — `DegradeToSystem` flips the session's mode and the re-run removes the redirect (`redirectInstalled: false`), while `Session.DnsRedirectFailure` keeps the failing layer, which becomes the frame's reason. The reason is never the bare mode:

- `DNS mode 'system' — this machine's lookups are not forwarded or observed` — the user chose `system`; nothing is forwarded by design.
- `the system DNS redirection is not proven: <layer word>` — a `dns-forwarding` session whose redirect could not be proven. On macOS the layer word is `system DNS does not reach the session resolver (…)`; a test that drives #312's loopback self-test through `LoopbackProbeSender` keeps that proof's own text.
- A resolver that could not bind or a zone-only session keeps its own reason (on macOS the bind ladder's `loopback :53 is taken on every alias — tried: …` reaches the degrade line; Windows keeps its bind chain, upstream capture empty).

`ObservationInertReason` is null when observation is live or when no rule asked for it (observe-only capture with zero domain rows stays silent). It reaches the 1 Hz stats frame's `dns.observationActive` / `dns.observationInertReason`, the once-per-apply `routing rules inert: DNS observation not running (<reason>) — per-domain rows cannot match` warn line, and the Routing page's amber panel, which prints the layer words with no layout change. The route trace reads the same two fields, and the doctor's `system-dns-path` reads them on a session that still reports `dns-forwarding` — a session already degraded to `system` is skipped there (the deliberate system-mode posture) and surfaced by `doh-reachability`, with the layer word riding `observationInertReason` ([diagnostics](../observability/diagnostics-doctor.md), [route trace](../observability/route-trace.md)).

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root; forwarder internals in
`DnsForwarderTests`): strict/tolerant mode parsing
(removed names read as the default), shared preset table, SERVFAIL without upstreams, pinned connect to an
unresolvable host over real sockets, re-pin semantics (incl. two-provider re-pin with cross-provider fallback and
dead-provider pin freeze), provider-route add/remove/retry/crash cleanup (per provider), local-exit
exclusion, multi-provider failover / dead-at-connect drop / all-dead degrade to `system`, mixed-list plain entries
(no DNS lookup at connect, never re-pinned, address stays a direct route exclusion) — and the retired renamed keys'
end state (an old-shape file reads as never-set, is left byte-intact on load and dropped by the next save; #134), and the engine matrix (dns-forwarding with host routes, Linux direct without routes, system = no redirect and no
pre-resolution, degrade to system on pre-resolution and on redirect failure, observation fed by DoH answers, re-pin over
DoH moving routes, and `system`: no pin/routes/redirect + zone-only, the dedicated inert reason with rules, never
degrades), and #312's proof matrix — a swallowed loopback self-test degrades with `loopback redirect inert (self-test
not seen)` on the frame, `ObservationActive: false`, the redirect taken back out and exactly one `routing rules inert`
line; a delivered one keeps observation active with no reason; a platform-reported layer failure reaches the reason
verbatim — and #322's macOS matrix: a system-override session binds the ladder's pick and points the override at the same
address, a scripted system-resolver sender the resolver counts proves it on the first try, a probe the resolver never
sees restores the previous servers at once and degrades with `system DNS does not reach the session resolver` on the
frame, the `system` entry expands from the real servers and never contains the override address, a held
`127.0.0.1:<port>` moves the resolver and the system DNS to the next alias, and an exhausted ladder changes no DNS and
degrades with its own reason (`MacDnsOverrideTests`, `MacResolverBindTests` and `MacPlatformTests` cover the override's
pure surface, the state file, re-apply and `cleanup-routing`). The settings surface lives in `RoutingSettingsTests` (default chain, `SetDns` validation/merge incl. removed-name
rejection and per-entry provider garbage, list file shape, retired scalar key ignored) plus the `/api/routing` slot
roundtrip, the strict `dnsProviders` 400s and the retired-name 400s in `DesktopWebApiTests`; Android's responder in
`TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL,
pinned-host recursion guard, pin map). The `system` alias (#167): grammar acceptance + the Error-text pin
(`DnsForwarderGrammarTests`, `RoutingSettingsTests` wording pins), engine expansion / endpoint dedupe / drop-with-warn
beside live entries / sole-alias degrade / once-per-connect detection / plain chains never asking
(`ClientDnsModesTests`), the per-OS parsers & filters + the DIM default (`SystemDnsDetectionTests`), the doctor's
alias probes (`DiagChecksDnsTests`), the GET `systemDns` mirror + the never-reads-it PUT (`DesktopWebApiTests`), and
the UI (client-ui vitest: grammar/transport mirror, store mapping, `dns-system-row.test.tsx` for row/add/notice).
Still manual (plan acceptance criteria): WAN captures per platform, `cleanup-routing`
after a killed client, Windows busy :53 on a live ICS/dnscache host (the bind chain itself is automated on faked
probes/exec in `WinDnsOverrideTests`), on-device Android tunnel + DoH, and macOS's deployment check — after connect
`networksetup -getdnsservers <active service>` answers the bound loopback address, a fresh `dscacheutil` name appears in
`dns.recent`, a saved `domain → gateway` row steers the flow, and after disconnect the previous servers are back (#322);
#167 adds real-host `DetectSystemDns` spot checks (systemd-resolved
stub hosts, macOS multiple resolvers, Windows multi-NIC, an Android 12+ phone and an Android 8–11 one — #321's manual check: API 26–30 with Wi-Fi DNS set lists it in `GET /api/routing` `systemDns`).

# Caveats

- **Entry outage** = the chain fails over; the whole chain down = stale cache within grace, else SERVFAIL for foreign
  names until recovery (zone answers unaffected) — no *automatic* fallback to the next transport on a whim: the list IS
  the policy, and the resolver never dials a server nobody configured (the plaintext-:53-to-the-OS prohibition is
  untouched; a plain entry is plaintext to a user-chosen address by design, #135).
- **Bootstrap**: system DNS broken at connect → the session degrades to `system`, whose lookups are the OS resolvers'
  own (ordinary tunnel traffic) — never a dead end.
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address).
- macOS redirection is the **active network service's DNS override** ([macOS override](pf-dns-redirect.md), #322): while
  a `dns-forwarding` session runs, the session resolver holds loopback **:53** (`127.0.0.1`, else `127.0.0.2`..`127.0.0.9`;
  `127.0.0.53` is mDNSResponder's stub and excluded) and the active service's server list points at it, snapshot first to
  `dns-override.json` and restored on teardown, on a failed apply and by `cleanup-routing`. Only the active service is
  touched (a per-interface resolver or another VPN's scoped settings are left alone), and the install is **proved** through
  the OS's own resolver — a fresh `idnet-probe-<16 hex>.invalid` resolved by `Dns.GetHostAddressesAsync` must be counted by
  the session resolver within 2 s — so "works on any host" is a claim the install demonstrates; a miss restores the
  previous servers at once and degrades to `system` with `system DNS does not reach the session resolver` on the frame.
  All nine loopback aliases held means no DNS is changed (the resolver cannot exist where the service would point). The
  plain-forwarder source-port escape died with pf's `rdr` (#322): a plain entry dials its configured address directly and
  is not affected by the OS resolver override at all. The old pf form — and its pre-#295 syntax-error history — is
  retired history in [the same page](pf-dns-redirect.md#the-retired-pf-form-history). Browser-internal DoH
  (Chrome/Firefox) bypasses any OS-level redirect and is not interceptable client-side — it is a known limitation, not a
  redirect fault; a crash can leave the service pointed at the dead resolver until `cleanup-routing` restores it, which is
  why the snapshot is written before the first change and that drain runs on macOS again
  ([#319](https://github.com/idchrono/id-network/issues/319)).
- Windows: a busy loopback:53 runs the bind-fallback chain (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias);
  only when EVERY step fails does a DoH session degrade to `system`. The override covers every UP DNS-carrying adapter
  ([win-dns-override](win-dns-override.md)).
- **`system` alias is live state** (#167): it means "this machine's DNS **at connect time**" — a network change
  (Wi-Fi ↔ cellular, DHCP renewal) moves what the next connect dials, never the current session; a connect whose
  detection cannot answer drops the alias (warn) rather than dial a stale address; the alias is never resolved into
  stored state anywhere — routing.json and the wire keep the literal.
- **`system` trade-offs** (accepted by the plan): `*.idnet` names do not resolve system-wide (no split-DNS / NRPT /
  `/etc/resolver/idnet`) — reach peers by overlay IP; domain rows go inert with the dedicated reason
  `DNS mode 'system' — this machine's lookups are not forwarded or observed` (once-per-apply `routing rules inert: …` line,
  `ObservationInertReason`, the Routing page's amber label; observe-only capture with zero domain rows stays silent); lookups
  are the OS resolvers' plaintext :53 — encrypted to the exit node inside the tunnel in TUN-default, but in the clear
  from there (or from this machine in LOCAL-default).
