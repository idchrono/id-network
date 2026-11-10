---
type: Domain
title: Client DNS modes (direct-doh / system)
description: 'The machine-wide client DNS choice: `system` (default, OS resolvers untouched) or `direct-doh` (DoH out the machine''s own connection, provider pinned, failures degrade to `system`); the zone-only resolver is always up.'
tags: [client, dns, doh, linux, macos, windows, android]
status: stable
generated: { by: agent/128-qwen3.8-flash-next, at: 2026-11-09T06:10:00+05:00 }
sources:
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
    title: Connect-time pinning, EnsureLocalDns mode matrix, DegradeToSystem, re-pin loop, DnsStatus
  - id: mode
    resource: src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs
    title: ClientDnsMode enum + wire names (ClientDnsModes) — DirectDoh | System, Default = System
  - id: routes
    resource: src/IdNet.Client.Core/Tunnel/DohProviderRoutes.cs
    title: Provider route owner (direct host routes, state file, CleanupLeftovers)
  - id: doh
    resource: src/IdNet.Core/Dns/DohClient.cs
    title: Pinned-endpoint seam, protectSocket (Android), UpdatePinnedAddresses, ResolveAddressesAsync (re-pin over DoH)
  - id: dnsserver
    resource: src/IdNet.Core/Dns/DnsServer.cs
    title: ForwardMode.Doh without upstreams = SERVFAIL (no plaintext fallback); ForwardMode.Direct = zone-only
  - id: bind
    resource: src/IdNet.Core/Net/WinResolverBind.cs
    title: Windows :53 bind-fallback chain (plain → SO_REUSEADDR → marker alias)
  - id: providers
    resource: src/IdNet.Core/Dns/DohProviders.cs
    title: DoH provider preset table (cloudflare / google / adguard / https URL)
  - id: routing
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RoutingSettings.DnsMode / DohProvider, SetDns (unknown stored values read as system)
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: dnsMode / dohProvider slots on GET/PUT /api/routing (strict PUT, removed names 400)
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/dns/DnsCard.tsx
    title: DNS page's card (own nav tab since plan web-ui-dns-updates-pages) — mode selector (2 items, system marked default, no visible Field label since plan #102 — the subtitle states the choice once), provider box shown for direct-doh only; under mesh-only it stays visible with an in-card warning instead of hiding
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: 'dnsModeLineView — the Connection card''s dns line: the DoH warning only (null without errors; plan #102 dropped the mode/provider words and the 60 s highlight)'
  - id: tunresponder
    resource: src/IdNet.Core/Dns/TunDnsResponder.cs
    title: TunDnsResponder/TunIp — Android's in-tunnel DNS responder (zone from the peer list, protected DoH, no UDP fallback)
  - id: droid
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: Android DNS baking at Establish — loopback ladder + TunDnsResponder(carrierAddress:) for loopback-rejecting devices
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Pinning, no-fallback, provider routes, exclusion, engine mode matrix, degrade-to-system (settings store covered by RoutingSettingsTests)
---

# Purpose

Every full-tunnel desktop session (Linux, macOS, Windows) runs a loopback resolver that answers `*.idnet` from the mesh
directory. The machine-wide **DNS mode** — one choice for every profile, configured on the web UI's dedicated **DNS** page (plan web-ui-dns-updates-pages) — decides
what happens to every other name, and whether system DNS is redirected through that resolver at all:

| mode | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `system` **(default)** | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |
| `direct-doh` | `ForwardMode.Doh`, **no plain upstreams** | redirected (always) | DoH out this machine's own connection | this machine's IP |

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
  it) and `RoutingSettings.DohProvider` (preset `cloudflare` | `google` | `adguard` or an http(s) URL; default
  `cloudflare`; only meaningful in `direct-doh` — `system` keeps whatever is stored), stored as the
  `DnsMode`/`DohProvider` keys of `~/.config/idnet/routing.json`
  ([store](../exit-routing/routing-settings.md)). DNS egress shapes every connection this device makes and has no
  server-side meaning, so it lives with the LAN-bypass subnets, not in a saved *server* configuration. Never-set keys
  are omitted from the file. `profiles.json` carries no DNS keys: any `DnsMode`/`DohProvider` key found there is ignored
  on load and dropped on the next save.
- **Provider table** — `DohProviders.Resolve(urlOrPreset)` (AdGuard = the *unfiltered* endpoint); the Android
  provider picker and the desktop DNS page's card share it, so both accept the same values.
- **Wire names** — `ClientDnsModes.DirectDoh` / `System` (`"system"`); `TryParse` (strict, the API validation —
  anything else is null), `ParseOrDefault` (tolerant, stored files — removed names read as the default), `ToWire()`.
- **API** — `GET/PUT /api/routing` carry the `dnsMode` + `dohProvider` slots: present sets, absent keeps. A removed or
  unknown mode is a 400 (`unknown DNS mode '<name>' — use direct-doh or system`); an unresolvable provider is a 400 too
  (validated before anything is written). Profiles never carry them: `PUT /api/profiles/{id}` accepts only `name`
  (plan #20 — any other key is a 400) and there is no create route.
- **Engine input** — `ConnectParams.DnsMode` / `DohProvider`. `ConnectParams.DnsMode` defaults to `System` — callers
  that never choose keep the system's DNS untouched; `DesktopApp.RequestConnect` passes
  `Routing.DnsMode`/`Routing.DohProvider`.
- **Applied at connect time** — no mid-session hot-swap; save on the web UI's **DNS** page and reconnect. Under mesh-only ([mesh-only mode](../exit-routing/mesh-only-mode.md)) the card stays editable but steering is off until a full-tunnel connect.

# Lifecycle

1. **Pin at connect** (`Engine.ConnectCore`, before the TUN exists; only in `direct-doh`): the provider host is resolved
   with plain system DNS — IPv4 only (an IPv6 address would bypass both the tunnel and the IPv4 host routes), bounded by
   `ProviderResolveTimeout` (5 s). Failure → the session runs `system` with a loud log line (names keep resolving as
   ordinary tunnel traffic); the connect itself never fails on it.
2. **Provider routes** (`DohProviderRoutes`, created in `PumpAsync` after routing setup and BEFORE the `LocalExitRouter`,
   so its exclusion set is live from the router's first apply) — direct-only now: on macOS/Windows a host route per
   pinned IP out the physical interface (`AddDirectRoute`), in either base. On Linux no route — the DoH socket carries
   `SO_MARK` 0x4944 and the fwmark rule sends it to the main table (`Engine.SocketMarkEscapes`); the helper is not
   created there. The into-tunnel route kind (the former tunnel-doh path) is gone. Pinned IPs are excluded from
   `LocalExitRouter`'s per-IP sets for the whole session (independent of the base), so the two owners never add or
   remove the same route (Windows deletes host routes by destination alone). The applied set is mirrored to
   `doh-provider-routes.json` (deleted when empty); `cleanup-routing` on every platform calls
   `DohProviderRoutes.CleanupLeftovers`. A failed add stays out of the applied set and is retried on the next re-pin or
   base switch.
3. **Resolver + redirection** (`EnsureLocalDns`; the DoH kind waits for `DnsRoutingReady`):
   - The DoH resolver is built with no upstreams, so `DnsServer.ForwardQueryAsync` has nothing to fall back to — a
     provider outage is SERVFAIL ("no plain upstreams configured, answering SERVFAIL" in the log), never plaintext :53.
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
5. **Re-pin** every `DohRepinInterval` (30 min): the provider's own hostname is resolved **over DoH through the current pin**
   (`DohClient.ResolveAddressesAsync`) — never through system DNS, which points at us. A new set moves routes first (stale
   out → `LocalExitRouter.Apply()` releases its own routes for the new IPs → ours in), then
   `DohClient.UpdatePinnedAddresses` rebuilds the pooled handler, so no connection ever goes to an unrouted address. A
   failure keeps the last pin. An engine auto-reconnect tears the redirection down first, so it re-pins from a clean
   system resolver at step 1.
6. **`system`** short-circuits every step above: `ClientDnsModes.IsDoh()` is false, so no pre-resolution or pin (step 1),
   no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so the resolver is
   zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system DNS untouched (mode
   system)"). `DegradeToSystem` returns early — nothing in the mode can fail into a degrade. The connect log line says
   `dns system`.
7. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed, provider routes disposed —
   all before the local-exit routes and the global routing flush.

# Android: the same two modes through TunDnsResponder

Android has no desktop-style redirect — its `direct-doh` is answered inside the tunnel
([Android client](../../clients/android-client.md)):

- The per-device choice lives in `routing.json` (`dnsMode` = `"direct-doh"` | `"system"`, default `system`; a stored
  `"gateway"` or anything else reads as `system`), with a DoH provider slot (`dohProvider`, the same preset table) —
  edited on the SPA DNS page like desktops.
- `direct-doh`: the provider host is **pre-resolved over the ordinary network before `Establish()`** (the tunnel is not up
  yet), the phone's resolver is pointed INTO the tunnel and a `TunDnsResponder`
  (`src/IdNet.Core/Dns/TunDnsResponder.cs`, with the `TunIp` IPv4/UDP codec) consumes the device's DNS packets off the
  tunnel fd: `<device>.<network>.idnet` from the live member directory, the pinned provider host from the
  pre-resolved cache (recursion guard), and foreign names over `DohClient` on **protected sockets**
  (`VpnService.protect` — direct egress outside the tunnel). **No plain-UDP fallback** — a DoH failure answers SERVFAIL,
  the same posture as the desktop resolver.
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
| `DohProviderRoutes` | `SetPins`, `Apply`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | direct host routes only; `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `LocalExitRouter` | ctor `excluded` predicate | pinned provider IPs stay out of the router's per-IP sets for the whole session |
| `DnsServer` (Core) | `ForwardMode { Direct, Doh }` | `Doh` forwards foreign names over the attached client (no upstreams = SERVFAIL); `Direct` (the default) answers the zone only and REFUSES everything else. The forwarding/`Tunnel` kinds and the plain-upstream path are gone |
| `TunDnsResponder` (Core) | `Consume(byte[] ipPacket)` | Android's tunnel-fd DNS answering (zone + pinned host + protected DoH; true = consumed) |
| `Engine` | `DnsObservationStatus.DnsMode` / `DohProvider` / `DohPinned` / `DoH` | effective mode (`"direct-doh"` | `"system"` — a degraded session reports `system`); `Mode` is `"doh"` or `"zone-only"` |
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health: whether resolved names are actually reaching the exit rules, and — when rules want them but nothing observes — the reason the once-per-apply `exit-rules inert: …` log line quoted (Routing page's amber label) |
| `Engine` (internal test seams) | `ProviderHostResolver`, `DohClientFactory`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath` | production keeps the defaults |

# Status / UI

The 1 Hz stats frame's `dns` object carries the fields above (`doH` = error-only DoH stats: count, last time, last
message). The Connection card shows a `dns:` line ONLY as the DoH warning — `dns: N DoH error(s), last: <msg>` in warn
colour, printed whenever the resolver reported errors (count > 0; no recency gate since plan
[#102](https://github.com/idchrono/id-network/issues/102), which retired the old effective-mode/provider/pins/port line
and the one-minute highlight — the DNS tab owns the mode words); the dedicated **DNS** page's card holds the mode selector and the provider presets /
custom URL (shown for `direct-doh` only) — one machine-wide choice for every profile, stated once in the card's own subtitle ("DNS for foreign
names while connected — one machine-wide choice for every profile (*.idnet always resolves from the mesh)") — plan #102 dropped the `#dns-mode`
Field label twin (the select keeps `aria-label="DNS for foreign names"`); while the preset is `custom` the URL draft is validated client-side (plan #72): `validateDohUrl` flags a non-empty non-`https://` value with the `SetDns` 400 wording verbatim ("unknown DoH provider '<x>' — use cloudflare, google, adguard or an https URL") under the field (`#dns-provider-url-error`, `input-error` + `aria-invalid`) and disables `#save-dns` until fixed; an empty URL defers to the server, like before (the check holds custom endpoints to https although `DohProviders.Resolve` also admits http://); under mesh-only it stays visible with an in-card warning ("DNS steering is inactive while Mesh Only") instead of hiding. The selector offers exactly two
items: "Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide) (default)" and "DoH, direct — from
this machine's own connection". A `system` session reports `dnsMode: "system"`, `dohProvider: null`, `dohPinned: []` —
and the Connection card prints no dns line for it at all (`dnsModeLineView` returns null without DoH errors). The Routing page's observation panel understands the `doh` resolver.

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root): strict/tolerant mode parsing
(removed names read as the default), shared preset table, SERVFAIL without upstreams, pinned connect to an
unresolvable host over real sockets, re-pin semantics, provider-route add/remove/retry/crash cleanup, local-exit
exclusion, and the engine matrix (direct-doh with host routes, Linux direct without routes, system = no redirect and no
pre-resolution, degrade to system on pre-resolution and on redirect failure, observation fed by DoH answers, re-pin over
DoH moving routes, and `system`: no pin/routes/redirect + zone-only, the dedicated inert reason with rules, never
degrades). The settings surface lives in `RoutingSettingsTests` (defaults, `SetDns` validation/merge incl. removed-name
rejection, file shape, garbage tolerance) plus the `/api/routing` slot roundtrip and the removed-name 400 in
`DesktopWebApiTests`; Android's responder in `TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL,
pinned-host recursion guard). Still manual (plan acceptance criteria): WAN captures per platform, `cleanup-routing`
after a killed client, Windows busy :53 on a live ICS/dnscache host (the bind chain itself is automated on faked
probes/exec in `WinDnsOverrideTests`), on-device Android tunnel + DoH.

# Caveats

- **Provider outage** = SERVFAIL for foreign names until it recovers (zone answers unaffected) — no plain-UDP fallback.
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
