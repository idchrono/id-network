---
type: Domain
title: Client DNS modes (direct-doh / system)
description: 'The machine-wide client DNS choice: `system` (default, OS resolvers untouched) or `direct-doh` (DoH out the machine''s own connection through an ordered provider chain with cache + failover, failures degrade to `system`); the zone-only resolver is always up.'
tags: [client, dns, doh, linux, macos, windows, android]
status: stable
generated: { by: agent/128-qwen3.8-flash-next, at: 2026-11-11T16:45:00+05:00 }
sources:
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
    title: Connect-time per-provider pre-resolution, EnsureLocalDns mode matrix, DegradeToSystem, per-provider re-pin loop, DnsStatus (providers, pins, cache/stale/forward counters)
  - id: mode
    resource: src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs
    title: ClientDnsMode enum + wire names (ClientDnsModes) — DirectDoh | System, Default = System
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
    title: DoH provider preset table (cloudflare / google / adguard / https URL) + DefaultProviders chain
  - id: routing
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RoutingSettings.DnsMode / DohProviders (ordered list), SetDns (unknown stored values read as system; bad provider entries reject the write)
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: dnsMode / dohProviders slots on GET/PUT /api/routing (strict PUT, removed names 400, the retired dohProvider scalar refused by name)
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/dns/DnsCard.tsx
    title: DNS page's card (own nav tab since plan web-ui-dns-updates-pages) — mode selector (2 items, system marked default, no visible Field label since plan #102 — the subtitle states the choice once), ordered provider multi-select shown for direct-doh only (add presets/custom URL, remove, ↑/↓); under mesh-only it stays visible with an in-card warning instead of hiding
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: 'dnsModeLineView — the Connection card''s dns line: the DoH warning only (null without errors; plan #102 dropped the mode/provider words and the 60 s highlight)'
  - id: tunresponder
    resource: src/IdNet.Core/Dns/TunDnsResponder.cs
    title: TunDnsResponder/TunIp — Android's in-tunnel DNS responder (zone from the peer list, DnsForwarder over protected sockets, per-provider pin map, no UDP fallback)
  - id: droid
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: Android DNS baking at Establish — per-provider host pre-resolution, loopback ladder + TunDnsResponder(carrierAddress:) for loopback-rejecting devices
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Pinning, no-fallback, provider routes, exclusion, engine mode matrix, degrade-to-system, multi-provider failover/drop/degrade, per-provider re-pin (settings store covered by RoutingSettingsTests)
---

# Purpose

Every full-tunnel desktop session (Linux, macOS, Windows) runs a loopback resolver that answers `*.idnet` from the mesh
directory. The machine-wide **DNS mode** — one choice for every profile, configured on the web UI's dedicated **DNS** page (plan web-ui-dns-updates-pages) — decides
what happens to every other name, and whether system DNS is redirected through that resolver at all:

| mode | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `system` **(default)** | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |
| `direct-doh` | `ForwardMode.Doh` over the **DnsForwarder** — an ordered provider chain, **no plain upstreams** | redirected (always) | DoH out this machine's own connection, first provider that answers wins | this machine's IP (at every provider it dials) |

`system` is the deliberate default (plan dns-two-mode-unification reversed the earlier `direct-doh` default): don't
touch system DNS unless the user opted into DoH. The trade-off is accepted and stated in the UI: `*.idnet` names do not
resolve system-wide in `system` mode — reach peers by overlay IP (a desktop's loopback resolver still answers if you
query it directly), and per-domain exit rules go inert (nothing is observed). An exit-node session never full-tunnels
itself: zone-only resolver, no redirection — the stored mode is ignored. A **mesh-only** session
([mesh-only mode](../exit-routing/mesh-only-mode.md) — the "Mesh only" [route mode](../exit-routing/route-modes.md), an unknown stored route mode read as mesh, or the Android Full-tunnel session with target "this device" and no app selected) forces the
exact same shape regardless of the stored mode: effective `system` (reported as such by `DnsStatus.DnsMode`), no
provider pre-resolution or pin at connect, no re-pin loop, zone-only resolver, no redirection. No protocol or server
changes — the choice is purely client-side machine state. Android carries the same two modes in its `routing.json`
settings ([Android client](../../clients/android-client.md#dns-two-modes-direct-doh--system)), answered by
the in-tunnel [TunDnsResponder](#android-the-same-two-modes-through-tundnsresponder) in `direct-doh` mode.

**Removed modes.** The former `tunnel-doh` (DoH through the tunnel) and `gateway` (system DNS steered to a
Dns-capable exit node) are gone along with all of their machinery — the exit-node DoH serving stack, the directory DNS
capability bit, the `DnsPolicy` push and the :53 steering rule ([wire protocol](../../core/wire-protocol.md)). A stored
removed name reads as `system` (the tolerant parse) and is rewritten on the next save; the strict API rejects it
([settings](#settings--api)).

# Settings & API

- **Routing settings, not profile fields** — `RoutingSettings.DnsMode` (`"direct-doh"` | `"system"`; missing/unknown →
  `system`, so a removed name such as a stored `"tunnel-doh"`/`"gateway"` reads as `system` until the next save rewrites
  it) and `RoutingSettings.DohProviders` — an **ordered chain** of providers (each preset `cloudflare` | `google` |
  `adguard` or an http(s) URL; never-set reads as `DohProviders.DefaultProviders` = `cloudflare, google, adguard`;
  an empty list is legal — nothing survives connect → the session degrades; only meaningful in `direct-doh` — `system`
  keeps whatever is stored), stored as the
  `DnsMode`/`DohProviders` (JSON array) keys of `~/.config/idnet/routing.json` — plan dns-doh-failover-cache retired
  the single `DohProvider` scalar key: no migration, an old file's scalar is ignored and reads as the default chain ([#5](https://github.com/idchrono/id-network/issues/5))
  ([store](../exit-routing/routing-settings.md)). DNS egress shapes every connection this device makes and has no
  server-side meaning, so it lives with the LAN-bypass subnets, not in a saved *server* configuration. Never-set keys
  are omitted from the file. `profiles.json` carries no DNS keys: any `DnsMode`/`DohProvider` key found there is ignored
  on load and dropped on the next save.
- **Provider table** — `DohProviders.Resolve(urlOrPreset)` (AdGuard = the *unfiltered* endpoint), `DefaultProviders`
  (the never-configured chain) and `DefaultPreset`; the Android provider picker and the desktop DNS page's card share
  it, so both accept the same values. Per-provider state (pins, breaker, routes) is keyed by the stored entry string.
- **Wire names** — `ClientDnsModes.DirectDoh` / `System` (`"system"`); `TryParse` (strict, the API validation —
  anything else is null), `ParseOrDefault` (tolerant, stored files — removed names read as the default), `ToWire()`.
- **API** — `GET/PUT /api/routing` carry the `dnsMode` + `dohProviders` slots: present sets, absent keeps; GET always
  emits `dohProviders` as an array, in order. A removed or unknown mode is a 400 (`unknown DNS mode '<name>' — use
  direct-doh or system`); the list is strict — a non-array is `dohProviders must be an array of provider names or https
  URLs`, a non-string item names its index, an unresolvable entry is the `SetDns` message naming it, and validation
  completes before anything is written. The **retired** `dohProvider` scalar key, present at all, is refused by name
  (`dohProvider is retired — send dohProviders, an ordered array of provider names or https URLs`) — a deliberate
  deviation from ignore-unknown-keys so old clients learn the key died. Profiles never carry them: `PUT /api/profiles/{id}` accepts only `name`
  (plan #20 — any other key is a 400) and there is no create route.
- **Engine input** — `ConnectParams.DnsMode` / `DohProviders` (`IReadOnlyList<string>?`). `ConnectParams.DnsMode`
  defaults to `System` — callers that never choose keep the system's DNS untouched; `DesktopApp.RequestConnect` passes
  `Routing.DnsMode`/`Routing.DohProviders`.
- **Applied at connect time** — no mid-session hot-swap; save on the web UI's **DNS** page and reconnect. Under mesh-only ([mesh-only mode](../exit-routing/mesh-only-mode.md)) the card stays editable but steering is off until a full-tunnel connect.

# Lifecycle

1. **Pre-resolve every provider at connect** (`Engine.ConnectCore`, before the TUN exists; only in `direct-doh`): each
   configured chain entry's host is resolved with plain system DNS — IPv4 only (an IPv6 address would bypass both the
   tunnel and the IPv4 host routes), bounded by `ProviderResolveTimeout` (5 s per provider). A provider whose host is
   dead at connect is **dropped from the session** (warn naming it; its absence never fails the connect); duplicate
   entries collapse; garbage entries drop with a warn. **Zero survivors** → the session runs `system` with a loud log
   line (names keep resolving as ordinary tunnel traffic); the connect itself never fails on it.
2. **Provider routes** (`DohProviderRoutes`, created in `PumpAsync` after routing setup and BEFORE the `LocalExitRouter`,
   so its exclusion set is live from the router's first apply) — direct-only now: on macOS/Windows a host route per
   pinned IP of **every provider** out the physical interface (`AddDirectRoute`), grouped by owning provider so a
   re-pin moves only its owner's routes (`SetPins` takes the whole ordered `(url, pins)` list), in either base. On Linux no route — the DoH socket carries
   `SO_MARK` 0x4944 and the fwmark rule sends it to the main table (`Engine.SocketMarkEscapes`); the helper is not
   created there. The into-tunnel route kind (the former tunnel-doh path) is gone. Pinned IPs are excluded from
   `LocalExitRouter`'s per-IP sets for the whole session (independent of the base), so the two owners never add or
   remove the same route (Windows deletes host routes by destination alone). The applied set is mirrored per provider to
   `doh-provider-routes.json` (`Providers: [{Url, Direct: […]}]`; deleted when empty; `CleanupLeftovers` also clears
   and deletes a file still carrying the retired single-provider shape); `cleanup-routing` on every platform calls
   `DohProviderRoutes.CleanupLeftovers`. A failed add stays out of the applied set and is retried on the next re-pin or
   base switch.
3. **Resolver + redirection** (`EnsureLocalDns`; the DoH kind waits for `DnsRoutingReady`):
   - The DoH resolver is built with no upstreams; foreign names go through the shared **`DnsForwarder`**
     (`src/IdNet.Core/Dns/DnsForwarder.cs`), which owns the whole egress pipeline (see below) — with no forwarder
     attached (mesh-only/legacy seams) `DnsServer.ForwardQueryAsync` has nothing to fall back to and SERVFAILs,
     never plaintext :53.
   - Redirection (direct-doh only): Linux [IDNETDNS chain](dns-redirect.md), macOS [pf anchor](pf-dns-redirect.md),
     Windows [adapter-DNS override](win-dns-override.md). On Windows the resolver binds loopback:53 whenever the
     override is wanted (adapter DNS has no port) — at the address `WinResolverBind`'s fallback chain could actually
     hold (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias, never the dnscache stub's `127.0.0.53`), and the
     override points the adapters at exactly that address.
   - **Failed redirection installs are retried**: a failed `SetupDnsRedirect` is NOT converged state — it retries in place
     with a short backoff (3 attempts × 2 s), then again on every later policy change, without rebuilding an
     already-healthy resolver; one transient kernel fault at session start cannot leave system DNS unredirected for the
     whole session. A DoH resolver that cannot bind, or whose redirection still fails after those retries, flips THIS
     session to `system` (`DegradeToSystem`) — the provider routes are disposed, their IPs handed back to the local-exit
     router, and the matrix re-runs once (`EnsureLocalDns` loops at most two passes). Reconnect to retry direct-doh.
4. **Observation composes** ([exit routing](../exit-routing/exit-node-domain-routing.md),
   [capture mode](../exit-routing/domain-capture-mode.md)): the DoH resolver's `onForwardedAnswer` feeds `s.Domains`
   whenever the policy wishes observation in a Full-tunnel (non-exit-node) session (`RulesApply` — since plan
   full-tunnel-app-domain-rules every Full-tunnel session, not a separate route mode) — read live, so flipping
   rules/capture needs no rebuild and no second resolver.
   Observation is **DoH-fed only** now: the former gateway-mode forwarding resolver (and its captured upstreams) is gone,
   so observing what this machine resolves requires `direct-doh`.
5. **Re-pin** every `DohRepinInterval` (30 min), **per provider**: the provider's own hostname is resolved **over DoH
   through its current pin** (`DohClient.ResolveAddressesAsync`) — never through system DNS, which points at us. A dead
   own-dial falls back to asking **through another provider's client** (the log names the helper); a provider whose re-pin
   gets no answer keeps its last-good pins. A new set moves routes first (stale
   out → `LocalExitRouter.Apply()` releases its own routes for the new IPs → ours in), then
   `DnsForwarder.UpdatePinnedAddresses` + `DohClient.UpdatePinnedAddresses` rebuild the pooled handler, so no connection
   ever goes to an unrouted address. An engine auto-reconnect tears the redirection down first, so it re-pins from a clean
   system resolver at step 1.
6. **`system`** short-circuits every step above: `ClientDnsModes.IsDoh()` is false, so no pre-resolution or pin (step 1),
   no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so the resolver is
   zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system DNS untouched (mode
   system)"). `DegradeToSystem` returns early — nothing in the mode can fail into a degrade. The connect log line says
   `dns system`.
7. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed, provider routes disposed —
   all before the local-exit routes and the global routing flush.

# The forwarder pipeline (DnsForwarder)

One class, shared by the desktop `DnsServer` and Android's `TunDnsResponder` (plan dns-doh-failover-cache). Per query:
parse → **fresh cache hit** (A answers only) → **single-flight join** (concurrent queries for one name share one
upstream exchange, each waiter gets its own id patched back) → the **ordered provider loop**: dial provider i, on
failure its per-provider **breaker** counts (2 failures → open, cooling 30 s, doubling per open up to a 300 s cap,
half-open probe; one throttled `doh-breaker-open:{url}` log line per opening, `doh-breaker-close:{url}` on recovery;
skipping a cooled provider logs nothing) → store the answer with its TTL. A successful failover words one throttled
`doh-failover:{url}` line ("answered by … after N earlier provider(s) failed"). Exhaustion: **serve-stale** — an expired
cached answer within `clamp(ttl, 30, 1800)` s of grace is served with TTL rendered 3 (no event, counters show it); else
one aggregated `AllProvidersFailed` event (every provider + reason) → SERVFAIL. Cache: LRU 2048 entries, TTL capped at
3600 s, NXDOMAIN cached 30 s; pins refresh live (`UpdatePinnedAddresses`). Counters ride the stats frame: `cacheHits`,
`staleHits` and per-provider `providerForwards` (order-aligned with `dohProviders`). Never a plaintext :53 fallback.

# Android: the same two modes through TunDnsResponder

Android has no desktop-style redirect — its `direct-doh` is answered inside the tunnel
([Android client](../../clients/android-client.md)):

- The per-device choice lives in `routing.json` (`dnsMode` = `"direct-doh"` | `"system"`, default `system`; a stored
  `"gateway"` or anything else reads as `system`), with the ordered DoH provider list (`dohProviders`, the same preset
  table) — edited on the SPA DNS page like desktops.
- `direct-doh`: **every** configured provider host is **pre-resolved over the ordinary network before `Establish()`**
  (the tunnel is not up yet; 5 s per host, bounded before the carrier ladder), the phone's resolver is pointed INTO the
  tunnel and a `TunDnsResponder`
  (`src/IdNet.Core/Dns/TunDnsResponder.cs`, with the `TunIp` IPv4/UDP codec) consumes the device's DNS packets off the
  tunnel fd: `<device>.<network>.idnet` from the live member directory, a provider host from its
  pre-resolved pin set (recursion guard; a host whose pre-resolution failed gets an EMPTY set → that lookup SERVFAILs
  while the forwarder parks the provider), and foreign names over the `DnsForwarder`'s provider clients on
  **protected sockets** (`VpnService.protect` — direct egress outside the tunnel), chain order and breaker included.
  **No plain-UDP fallback** — the whole chain failing answers SERVFAIL, the same posture as the desktop resolver.
  Zero providers surviving configuration → no resolver is built at all (warn: the session keeps system DNS).
- **The carrier ladder**: rung 1 is the canonical `AddDnsServer("127.0.0.1")`; some devices (proven on Samsung One UI)
  reject loopback tunnel DNS servers outright from `VpnService.check`, so the platform falls back to carrying the resolver
  on an UNOWNED address inside the overlay subnet (queries then arrive as ordinary routed packets; our own interface IP
  would be delivered in-kernel and never reach the fd). Core supports this via `TunIp.TryParseDnsQuery(…, alsoAcceptDestination)`
  + `TunDnsResponder(carrierAddress:)` — claim queries aimed at the carrier and reply FROM that exact address.
- `system`: no `AddDnsServer`, no responder — the phone's resolvers stay exactly as they are and their :53 rides the
  tunnel as ordinary traffic.
- Android never steers: the former `SteerDns` option and the :53 steering rule are gone from Core.

# Interface (new / changed members)

| type | member | notes |
|---|---|---|
| `ClientDnsModes` | `Default = System`, `IsDoh(this ClientDnsMode)` | `IsDoh` = direct-doh only — every "a DoH mode" branch in the Engine (pinning, routes, re-pin, degrade, `DnsStatus` provider/pins) uses it, so `System` can never fall into one |
| `DohClient` (Core) | ctor `protectSocket`, `pinnedAddresses` (optional) | pinned → `ConnectCallback` uses the pin for the URL's host and the handler sets `UseProxy = false`; Android passes `protectSocket` for direct egress (desktop Linux uses SO_MARK via `useSocketMark`) |
| | `PinnedAddresses`, `Host`, `UpdatePinnedAddresses(list)` | empty list ignored (keep the last good pin); same set keeps the warm pool |
| | `UpdateUrl(url)`, `ResolveAddressesAsync(host, ct)` | a host change drops the pin (the caller re-pins); A records over DoH, null on failure / no A |
| `DohProviderRoutes` | `SetPins(IReadOnlyList<(Url, Pins)>)`, `Apply`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | direct host routes only, grouped by owning provider (a re-pin moves only its owner's routes); `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `DnsForwarder` (Core) | ctor `(providers, clientFactory, diag)`, `ForwardAsync(byte[])`, `ProviderClient(url)`, `UpdatePinnedAddresses(url, pins)`, `Stats`/`CacheHits`/`StaleHits`/`ProviderForwards`, `event AllProvidersFailed`, `ProviderUrls` | the whole egress pipeline (cache → single-flight → ordered failover → breaker → serve-stale); constants: cooldown 30 s doubling to 300 s, 2 failures to open, LRU 2048, TTL cap 3600 s, negative 30 s, stale grace `clamp(ttl,30,1800)` |
| `DnsServer` (Core) | `Counters` (6-tuple incl. `CacheHits`, `StaleHits`) | cache hits never counted as forwards; 0 outside a DoH session |
| `LocalExitRouter` | ctor `excluded` predicate | pinned provider IPs stay out of the router's per-IP sets for the whole session |
| `DnsServer` (Core) | `ForwardMode { Direct, Doh }` | `Doh` forwards foreign names over the attached client (no upstreams = SERVFAIL); `Direct` (the default) answers the zone only and REFUSES everything else. The forwarding/`Tunnel` kinds and the plain-upstream path are gone |
| `TunDnsResponder` (Core) | `Consume(byte[] ipPacket)` | Android's tunnel-fd DNS answering (zone + pinned host + protected DoH; true = consumed) |
| `Engine` | `DnsObservationStatus.DnsMode` / `DohProviders` / `DohPinned` (per provider, aligned) / `DoH` / `CacheHits` / `StaleHits` / `ProviderForwards` | effective mode (`"direct-doh"` | `"system"` — a degraded session reports `system`, empty provider list); `Mode` is `"doh"` or `"zone-only"`; the counter tail is the 1 Hz stats frame's |
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health: whether resolved names are actually reaching the exit rules, and — when rules want them but nothing observes — the reason the once-per-apply `exit-rules inert: …` log line quoted (Routing page's amber label) |
| `Engine` (internal test seams) | `ProviderHostResolver(url, ct)`, `DohClientFactory(url, pins, diag)`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath` | production keeps the defaults |
| `TunDnsResponder` (Core) | ctor `providerPins: IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>` | per-provider pre-resolved pins (empty set → SERVFAIL for that provider's host; a non-A query for a pinned host answers NODATA) |

# Status / UI

The 1 Hz stats frame's `dns` object carries the fields above (`doH` = error-only DoH stats: count, last time, last
message). The Connection card shows a `dns:` line ONLY as the DoH warning — `dns: N DoH error(s), last: <msg>` in warn
colour, printed whenever the resolver reported errors (count > 0; no recency gate since plan
[#102](https://github.com/idchrono/id-network/issues/102), which retired the old effective-mode/provider/pins/port line
and the one-minute highlight — the DNS tab owns the mode words); the dedicated **DNS** page's card holds the mode selector and the **ordered provider multi-select** (rows with
↑/↓/remove + an add row: preset picker or custom https URL, duplicates refused — shown for `direct-doh` only) — one machine-wide choice for every profile, stated once in the card's own subtitle ("DNS for foreign
names while connected — one machine-wide choice for every profile (*.idnet always resolves from the mesh)") — plan #102 dropped the `#dns-mode`
Field label twin (the select keeps `aria-label="DNS for foreign names"`); the add row's custom URL is validated client-side (plan #72, per entry since plan dns-doh-failover-cache): `validateDohUrl` flags a non-empty non-`https://` value with the `SetDns` 400 wording verbatim ("unknown DoH provider '<x>' — use cloudflare, google, adguard or an https URL") under the field (`#dns-provider-url-error`, `input-error` + `aria-invalid`) and disables both `#dns-provider-add` and `#save-dns` until fixed; an empty URL just means "nothing to add" (the check holds custom endpoints to https although `DohProviders.Resolve` also admits http://); `#save-dns` PUTs `dohProviders` in the visible row order and the dirty dot is order-sensitive; an empty chain renders an in-card warning (a direct-doh session would fall back to system DNS at connect); under mesh-only it stays visible with an in-card warning ("DNS steering is inactive while Mesh Only") instead of hiding. The selector offers exactly two
items: "Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide) (default)" and "DoH, direct — from
this machine's own connection". The frame also carries the chain (`dohProviders` — live provider endpoints, empty when degraded; `dohPinned` — per-provider pin lists,
aligned) and the forwarder counters (`cacheHits`, `staleHits`, `providerForwards` — per provider, same order).
A `system` session reports `dnsMode: "system"`, `dohProviders: []`, `dohPinned: []` —
and the Connection card prints no dns line for it at all (`dnsModeLineView` returns null without DoH errors). The Routing page's observation panel understands the `doh` resolver.

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root; forwarder internals in
`DnsForwarderTests`): strict/tolerant mode parsing
(removed names read as the default), shared preset table, SERVFAIL without upstreams, pinned connect to an
unresolvable host over real sockets, re-pin semantics (incl. two-provider re-pin with cross-provider fallback and
dead-provider pin freeze), provider-route add/remove/retry/crash cleanup (per provider), local-exit
exclusion, multi-provider failover / dead-at-connect drop / all-dead degrade to `system`, and the engine matrix (direct-doh with host routes, Linux direct without routes, system = no redirect and no
pre-resolution, degrade to system on pre-resolution and on redirect failure, observation fed by DoH answers, re-pin over
DoH moving routes, and `system`: no pin/routes/redirect + zone-only, the dedicated inert reason with rules, never
degrades). The settings surface lives in `RoutingSettingsTests` (default chain, `SetDns` validation/merge incl. removed-name
rejection and per-entry provider garbage, list file shape, retired scalar key ignored) plus the `/api/routing` slot
roundtrip, the strict `dohProviders` 400s and the retired-scalar 400 in `DesktopWebApiTests`; Android's responder in
`TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL,
pinned-host recursion guard, pin map). Still manual (plan acceptance criteria): WAN captures per platform, `cleanup-routing`
after a killed client, Windows busy :53 on a live ICS/dnscache host (the bind chain itself is automated on faked
probes/exec in `WinDnsOverrideTests`), on-device Android tunnel + DoH.

# Caveats

- **Provider outage** = the chain fails over; the whole chain down = stale cache within grace, else SERVFAIL for foreign
  names until recovery (zone answers unaffected) — no plain-UDP fallback, never plaintext :53.
- **Bootstrap**: system DNS broken at connect → the session degrades to `system`, whose lookups are the OS resolvers'
  own (ordinary tunnel traffic) — never a dead end.
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address).
- macOS redirection (the [pf anchor](pf-dns-redirect.md)) works on any host now — the resolver forwards nothing to
  :53, so the old stub-host loop concern (and its refusal) is gone with the forwarding resolver.
- Windows: a busy loopback:53 runs the bind-fallback chain (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias);
  only when EVERY step fails does a DoH session degrade to `system`. The override covers every UP DNS-carrying adapter
  ([win-dns-override](win-dns-override.md)).
- **`system` trade-offs** (accepted by the plan): `*.idnet` names do not resolve system-wide (no split-DNS / NRPT /
  `/etc/resolver/idnet`) — reach peers by overlay IP; per-domain exit rules go inert with the dedicated reason
  `DNS mode 'system' — this machine's lookups are not forwarded or observed` (once-per-apply `exit-rules inert: …` line,
  `ObservationInertReason`, the Routing page's amber label; observe-only capture with zero rules stays silent); lookups
  are the OS resolvers' plaintext :53 — encrypted to the exit node inside the tunnel in TUN-default, but in the clear
  from there (or from this machine in LOCAL-default).
