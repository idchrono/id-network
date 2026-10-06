---
type: Domain
title: Client DNS egress modes (direct-doh / tunnel-doh / gateway)
description: Per-profile choice of where a full-tunnel desktop client's foreign-name lookups go — DoH from the machine itself (default), DoH through the mesh, or gateway-served DNS — with the provider pinned at connect as recursion guard and no plaintext fallback.
tags: [client, dns, doh, linux, macos, windows]
status: stable
generated: { by: agent/opencode-qwen3.8-27b, at: 2026-10-07T14:00:00Z }
sources:
  - id: plan
    resource: plans/features/client-dns-modes.md
    title: Feature plan (decisions 1–7, acceptance criteria)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Connect-time pinning, EnsureLocalDns mode matrix, degrade-to-gateway, re-pin loop, DnsStatus
  - id: mode
    resource: src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs
    title: ClientDnsMode enum + wire names (ClientDnsModes)
  - id: routes
    resource: src/IdNet.Client.Core/Tunnel/DohProviderRoutes.cs
    title: Provider route owner (host / into-tunnel routes, state file, CleanupLeftovers)
  - id: localexit
    resource: src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs
    title: Exclusion predicate + ModeChanged event
  - id: doh
    resource: src/IdNet.Core/Dns/DohClient.cs
    title: Pinned-endpoint seam, UpdatePinnedAddresses, ResolveAddressesAsync (re-pin over DoH)
  - id: dnsserver
    resource: src/IdNet.Core/Dns/DnsServer.cs
    title: ForwardMode.Doh without upstreams = SERVFAIL (no plaintext fallback)
  - id: providers
    resource: src/IdNet.Client.Core/Storage/DohProviders.cs
    title: Provider preset table shared with the exit role (GatewayDnsSettings delegates)
  - id: profile
    resource: src/IdNet.Client.Core/Storage/ProfileStore.cs
    title: Profile.DnsMode / Profile.DohProvider
  - id: api
    resource: src/IdNet.Client.Core/Web/ProfilesEndpoints.cs
    title: dnsMode / dohProvider on POST/PUT /api/profiles
  - id: ui
    resource: src/IdNet.Client.Core/Web/static/app.js
    title: Profile-editor DNS block, Connection-card dns line, doh-aware observation panel
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Settings, pinning, no-fallback, provider routes, exclusion, engine mode matrix
---

# Purpose

Every full-tunnel desktop session (Linux, macOS, Windows) runs a loopback resolver that answers `*.idnet` from the mesh
directory. The profile's **DNS mode** decides what happens to every other name — and whether system DNS is redirected
through that resolver at all:

| mode | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `direct-doh` (default) | `ForwardMode.Doh`, **no plain upstreams** | redirected (always) | DoH out this machine's own connection | this machine's IP |
| `tunnel-doh` | same | redirected (always) | DoH through the mesh, leaving from the exit gateway | the gateway's IP |
| `gateway` | zone-only, or forwarding to the captured upstreams while observation is wished | redirected only for observation | :53 rides the TUN; `MeshNode` steers it to a Dns-capable exit node ([gateway-served DNS](../../../README.md#dns-exit-node-served)) | the exit node's IP (its own provider choice) |

An exit-node session never full-tunnels itself: zone-only resolver, no redirection, the mode is ignored. No protocol or
server changes — the choice is purely client-side and old builds ignore the profile fields. Android is out of scope (v1).

# Settings & API

- **Profile fields** — `Profile.DnsMode` (`"direct-doh"` | `"tunnel-doh"` | `"gateway"`; missing/unknown/null → `direct-doh`)
  and `Profile.DohProvider` (preset `cloudflare` | `google` | `adguard` or an http(s) URL; default `cloudflare`). The legacy
  `Dns`/`Doh*` keys of the archived dns-over-https profiles stay ignored and are dropped on the next save.
- **Provider table** — `DohProviders.Resolve(urlOrPreset)` (AdGuard = the *unfiltered* endpoint); `GatewayDnsSettings`
  (the exit role's `dns.json` / `--doh-url`) delegates to it, so both roles accept the same values.
- **Wire names** — `ClientDnsModes.TryParse` (strict, the API's validation), `ParseOrDefault` (tolerant, stored profiles),
  `ToWire()`.
- **API** — `POST/PUT /api/profiles` accept `dnsMode` + `dohProvider`: omitted on PUT = keep the stored values, omitted on
  POST = defaults, an unknown mode or unresolvable provider = 400.
- **Engine input** — `ConnectParams.DnsMode` / `DohProvider`. `ConnectParams.DnsMode` defaults to `Gateway` so callers that
  never choose keep the pre-feature path; `DesktopApp.RequestConnect` passes the profile's (parsed) value.
- **Applied at connect time** — no mid-session hot-swap; edit the profile and reconnect.

# Lifecycle

1. **Pin at connect** (`Engine.ConnectCore`, before the TUN exists): the provider host is resolved with plain system DNS —
   IPv4 only (an IPv6 address would bypass both the tunnel and the IPv4 host routes), bounded by `ProviderResolveTimeout`
   (5 s). Failure → the session runs `gateway` with a log line; the connect itself never fails on it.
2. **Provider routes** (`DohProviderRoutes`, created in `PumpAsync` after routing setup and BEFORE the `LocalExitRouter`, so
   its exclusion set is live from the router's first apply):
   - `direct-doh` on macOS/Windows: a host route per pinned IP out the physical interface (`AddDirectRoute`), in either
     base. On Linux no route — the DoH socket carries `SO_MARK` 0x4944 and the fwmark rule sends it to the main table
     (`Engine.SocketMarkEscapes`); the helper is not created there.
   - `tunnel-doh` in LOCAL-default ([local exit node](../exit-routing/local-exit-node.md)): an into-tunnel route per pinned
     IP (`AddTunnelRoute`), following `LocalExitRouter.ModeChanged` live; none in TUN-default (mark 0 → catch-all / the
     /1 split). Only in LOCAL-default on purpose: Linux' `Install/RemoveGlobalTunnelDefault` delete "the" rule at priority
     100 without a selector, which could hit a provider /32 rule sitting at the same priority.
   - Pinned IPs are excluded from `LocalExitRouter`'s per-IP sets for the whole session (independent of the base), so the
     two owners never add or remove the same route (Windows deletes host routes by destination alone).
   - The applied set is mirrored to `doh-provider-routes.json` (deleted when empty); `cleanup-routing` on every platform
     calls `DohProviderRoutes.CleanupLeftovers`. A failed add stays out of the applied set and is retried on the next re-pin
     or base switch.
3. **Resolver + redirection** (`EnsureLocalDns`; the doh/forwarding kinds wait for `DnsRoutingReady`, because the
   registration's DNS-policy seed arrives before routing exists):
   - The DoH resolver is built with `upstreams: []`, so `DnsServer.ForwardQueryAsync` has nothing to fall back to — a
     provider outage is SERVFAIL ("no plain upstreams configured, answering SERVFAIL" in the log), never plaintext :53.
   - Redirection: Linux [IDNETDNS chain](dns-redirect.md), macOS [pf anchor](pf-dns-redirect.md), Windows
     [adapter-DNS override](win-dns-override.md). The stub-escape flag is still derived from the captured upstreams when
     present. On Windows the resolver binds loopback:53 whenever the override is wanted (adapter DNS has no port).
    - **Failed redirection installs are retried**: a failed `SetupDnsRedirect` is NOT converged state — it retries in place with
      a short backoff (3 attempts × 2 s), then again on every later policy change, without rebuilding an already-healthy resolver;
      one transient kernel fault at session start cannot leave system DNS unredirected for the whole session. A DoH resolver that
      cannot bind, or whose redirection still fails after those retries, flips THIS session to `gateway` — the provider routes are
      disposed, their IPs handed back to the local-exit router, and the matrix re-runs once (`EnsureLocalDns` loops at most two
      passes). Reconnect to retry.
4. **Observation composes** ([exit routing](../exit-routing/exit-node-domain-routing.md),
   [capture mode](../exit-routing/domain-capture-mode.md)): the DoH resolver's `onForwardedAnswer` feeds `s.Domains`
   whenever the policy wishes observation — read live, so flipping rules/capture needs no rebuild and no second resolver.
   The marked-UDP forwarding resolver survives only for `gateway`-mode observation.
5. **Re-pin** every `DohRepinInterval` (30 min): the provider's own hostname is resolved **over DoH through the current pin**
   (`DohClient.ResolveAddressesAsync`) — never through system DNS, which points at us. A new set moves routes first (stale
   out → `LocalExitRouter.Apply()` releases its own routes for the new IPs → ours in), then
   `DohClient.UpdatePinnedAddresses` rebuilds the pooled handler, so no connection ever goes to an unrouted address. A
   failure keeps the last pin. An engine auto-reconnect tears the redirection down first, so it re-pins from a clean
   system resolver at step 1.
6. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed, provider routes disposed —
   all before the local-exit routes and the global routing flush.

# Interface (new / changed members)

| type | member | notes |
|---|---|---|
| `DohClient` (Core) | ctor `route`, `pinnedAddresses` (optional) | pinned → `ConnectCallback` uses the pin for the URL's host and the handler sets `UseProxy = false`; unpinned = the exit role's self-resolving path, unchanged |
| | `PinnedAddresses`, `Host`, `UpdatePinnedAddresses(list)` | empty list ignored (keep the last good pin); same set keeps the warm pool |
| | `UpdateUrl(url)` | a host change drops the pin (the caller re-pins) |
| | `ResolveAddressesAsync(host, ct)` | A records over DoH; null on failure / no A |
| `DohProviderRoutes` | `SetPins`, `Apply`, `SetLocalDefault`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `LocalExitRouter` | ctor `excluded` predicate, `ModeChanged` event | the event fires after the pass converged, under the router's lock — handlers must not call back into it |
| `Engine` | `DnsObservationStatus.DnsMode` / `DohProvider` / `DohPinned` / `DoH` | effective mode (a degraded session reports `gateway`); `Mode` gains `"doh"`; `Upstreams` = `[provider URL]` for a DoH resolver |
| `Engine` (internal test seams) | `ProviderHostResolver`, `DohClientFactory`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath` | production keeps the defaults |

# Status / UI

The 1 Hz stats frame's `dns` object carries the fields above (`doH` = error-only DoH stats: count, last time, last
message). The Connection card shows a `dns:` line (effective mode, provider, pinned IPs, resolver port, DoH errors —
highlighted for a minute after the last one). The Routing page's observation panel understands the `doh` resolver. The
profile editor has the mode selector and the provider presets / custom URL (hidden for `gateway`).

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root): settings tolerance incl.
legacy keys, strict/tolerant parsing, shared preset table, SERVFAIL without upstreams, pinned connect to an unresolvable
host over real sockets, re-pin semantics, provider-route add/remove/retry/crash cleanup, local-exit exclusion +
`ModeChanged`, and the engine matrix (direct-doh with host routes, Linux direct/tunnel without routes, gateway = no
redirect and no pre-resolution, degrade on pre-resolution and on redirect failure, observation fed by DoH answers,
re-pin over DoH moving routes). Still manual (plan acceptance criteria): WAN captures per platform, `tunnel-doh` in both
bases, `cleanup-routing` after a killed client, Windows busy :53.

# Caveats

- **Upgrade behavior change**: profiles without the field become `direct-doh` — lookups are attributed to the client's own
  IP at the provider; the ISP sees TLS to a public DoH endpoint. One-click `gateway` restores the old path.
- **Provider outage** = SERVFAIL for foreign names until it recovers (zone answers unaffected) — no plain-UDP fallback in v1.
- **Bootstrap**: system DNS broken at connect → `gateway`, which needs a live Dns-capable exit node.
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address).
- macOS redirection still requires a stub-resolver host ([pf-dns-redirect](pf-dns-redirect.md)); a non-stub host degrades
  to `gateway`.
- Windows: a busy loopback:53 degrades to `gateway`; the one-adapter limitation of [win-dns-override](win-dns-override.md)
  applies.
- `gateway` in LOCAL-default is unchanged from before: :53 leaves directly (or via observation upstreams), not through the
  gateway.
