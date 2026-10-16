---
type: Domain
title: Client DNS egress modes (direct-doh / tunnel-doh / gateway / system)
description: Machine-wide choice of where a full-tunnel desktop client's foreign-name lookups go — DoH from the machine itself (default), DoH through the mesh, gateway-served DNS, or `system` (DNS forwarding off, the OS resolvers untouched) — with the DoH provider pinned at connect as recursion guard and no plaintext fallback.
tags: [client, dns, doh, linux, macos, windows, android]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-16T12:00:00Z }
sources:
  - id: system-plan
    resource: plans/features/client-dns-system-mode.md
    title: Feature plan (fourth mode `system` — DNS forwarding off; MeshNode.Options.SteerDns; Android checkbox)
  - id: plan
    resource: plans/archive/features/client-dns-modes.md
    title: Feature plan (decisions 1–7, acceptance criteria)
  - id: win-plan
    resource: plans/bugs/windows-exit-rules-dns-observation.md
    title: Bug plan (Windows :53 bind chain, multi-adapter override, inert diagnostics)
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
  - id: bind
    resource: src/IdNet.Core/Net/WinResolverBind.cs
    title: Windows :53 bind-fallback chain (plain → SO_REUSEADDR → marker alias)
  - id: providers
    resource: src/IdNet.Client.Core/Storage/DohProviders.cs
    title: Provider preset table shared with the exit role (GatewayDnsSettings delegates)
  - id: routing
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: RoutingSettings.DnsMode / DohProvider, SetDns, SeedFromLegacyProfiles migration
  - id: api
    resource: src/IdNet.Client.Core/Web/RoutingEndpoints.cs
    title: dnsMode / dohProvider slots on GET/PUT /api/routing
  - id: ui-conn
    resource: src/IdNet.Client.Core/Web/ui/src/pages/ConnectionPage.tsx
    title: Connection-page DNS card, Connection-card dns line (React SPA sources; built into Web/static/index.html)
  - id: ui-routing
    resource: src/IdNet.Client.Core/Web/ui/src/pages/RoutingPage.tsx
    title: Routing-page doh-aware observation panel
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: Options.SteerDns gating the full-tunnel :53 steering rule in OnTunPacketAsync
  - id: ui-dns-card
    resource: src/IdNet.Client.Core/Web/ui/src/pages/connection/DnsCard.tsx
    title: DNS card mode selector (4 items), provider box hidden for gateway/system
  - id: ui-utils
    resource: src/IdNet.Client.Core/Web/ui/src/utils.ts
    title: dnsModeLineView — the Connection card's dns line labels
  - id: droid
    resource: src/IdNet.Client.Droid/ProfileStore.cs
    title: Android ConnectionSettings.DnsMode / SteerDns (the "DNS through the exit node" checkbox)
  - id: tests
    resource: tests/IdNet.Tests/ClientDnsModesTests.cs
    title: Pinning, no-fallback, provider routes, exclusion, engine mode matrix (settings store covered by RoutingSettingsTests)
---

# Purpose

Every full-tunnel desktop session (Linux, macOS, Windows) runs a loopback resolver that answers `*.idnet` from the mesh
directory. The machine-wide **DNS mode** — one choice for every profile, configured on the web UI's Connection page (its own card) — decides
what happens to every other name, and whether system DNS is redirected through that resolver at all:

| mode | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `direct-doh` (default) | `ForwardMode.Doh`, **no plain upstreams** | redirected (always) | DoH out this machine's own connection | this machine's IP |
| `tunnel-doh` | same | redirected (always) | DoH through the mesh, leaving from the exit gateway | the gateway's IP |
| `gateway` | zone-only, or forwarding to the captured upstreams while observation is wished | redirected only for observation | :53 rides the TUN; `MeshNode` steers it to a Dns-capable exit node ([gateway-served DNS](../../../README.md#dns-exit-node-served)) | the exit node's IP (its own provider choice) |
| `system` | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass; never steered | the OS resolver (whoever it is) — idnet observes nothing |

An exit-node session never full-tunnels itself: zone-only resolver, no redirection, the mode is ignored. A **mesh-only**
session ([mesh-only mode](../exit-routing/mesh-only-mode.md) — the Connection page's "Full tunnel" checkbox off) forces
the exact same shape regardless of the stored mode: effective `gateway` (reported as such by `DnsStatus.DnsMode`), no
provider pre-resolution or pin at connect, no re-pin loop, zone-only resolver, no redirection. No protocol or
server changes — the choice is purely client-side machine state and the wire format is untouched. `system` (plan
[client-dns-system-mode](../../../plans/features/client-dns-system-mode.md)) is the "keep idnet out of name resolution"
choice without giving up the tunnel; exit-node and mesh-only sessions ignore it like every other mode. Android has no
mode selector — only the `gateway`/`system` pair, as the main screen's "DNS through the exit node" checkbox
([Android client](../../clients/android-client.md#connection-settings-global-not-per-profile)).

# Settings & API

- **Routing settings, not profile fields** — `RoutingSettings.DnsMode` (`"direct-doh"` | `"tunnel-doh"` | `"gateway"` |
  `"system"`; missing/unknown → `direct-doh`, so an older client reading `"system"` falls back to `direct-doh`) and `RoutingSettings.DohProvider` (preset `cloudflare` | `google` | `adguard` or an
  http(s) URL; default `cloudflare`), stored as the `DnsMode`/`DohProvider` keys of `~/.config/idnet/routing.json`
  ([store](../exit-routing/routing-settings.md)). DNS egress shapes every connection this device makes and has no
  server-side meaning, so it lives with the LAN-bypass subnets, not in a saved *server* configuration. Never-set keys
  are omitted from the file (pre-move shape kept). The brief per-profile shape this feature first landed in (`24f9267`)
  moved here 2026-10-08: `SeedFromLegacyProfiles` migrates the ACTIVE profile's choice (else the first profile carrying
  the keys) into routing.json once and never overwrites a configured value; profiles.json `DnsMode`/`DohProvider` keys
  are ignored on load and dropped on the next save, as are the legacy `Dns`/`Doh*` keys of the archived dns-over-https
  profiles.
- **Provider table** — `DohProviders.Resolve(urlOrPreset)` (AdGuard = the *unfiltered* endpoint); `GatewayDnsSettings`
  (the exit role's `dns.json` / `--doh-url`) delegates to it, so both roles accept the same values.
- **Wire names** — `ClientDnsModes.DirectDoh` / `TunnelDoh` / `Gateway` / `System` (`"system"`); `TryParse` (strict,
  the `SetDns`/API validation), `ParseOrDefault` (tolerant, stored files), `ToWire()`. `system` needs no provider —
  whatever is stored is kept, as for `gateway`.
- **API** — `GET/PUT /api/routing` carry the `dnsMode` + `dohProvider` slots: present sets, absent keeps, an unknown
  mode or unresolvable provider is a 400 (validated before anything is written). `POST/PUT /api/profiles` no longer
  accept them — a pre-move UI's keys stay ignored.
- **Engine input** — `ConnectParams.DnsMode` / `DohProvider`. `ConnectParams.DnsMode` defaults to `Gateway` so callers that
  never choose keep the pre-feature path; `DesktopApp.RequestConnect` passes `Routing.DnsMode`/`Routing.DohProvider`.
- **Applied at connect time** — no mid-session hot-swap; save on the Connection page (DNS card) and reconnect.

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
      present. On Windows the resolver binds loopback:53 whenever the override is wanted (adapter DNS has no port) — at the
      address `WinResolverBind`'s fallback chain could actually hold (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias,
      never the dnscache stub's `127.0.0.53`), and the override points the adapters at exactly that address.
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
6. **`system`** short-circuits every step above: `ClientDnsModes.IsDoh()` is false, so no pre-resolution or pin (step 1),
   no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so the resolver is
   zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system DNS untouched (mode
   system)"); `ConnectCore` builds `MeshNode.Options` with `SteerDns: false`, so `OnTunPacketAsync` never rewrites :53
   (`TrafficStats.DnsSteered` stays 0). `DegradeToGateway` returns early — nothing in the mode can fail into a degrade.
   The connect log line says `dns system`.
7. **Teardown** (under `_dnsGate`): resolver (and its DoH client) disposed, redirection removed, provider routes disposed —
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
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health (plan windows-exit-rules-dns-observation): whether resolved names are actually reaching the exit rules, and — when rules want them but nothing observes — the very reason the once-per-apply `exit-rules inert: …` log line quoted (Routing page's amber label); both optional + defaulted, so the wire shape only grows |
| `ClientDnsModes` | `System` (`"system"`), `IsDoh(this ClientDnsMode)` | `IsDoh` = direct-doh or tunnel-doh — every "a DoH mode" branch in the Engine (pinning, routes, re-pin, degrade, `DnsStatus` provider/pins) uses it, so `System` can never fall into one |
| `MeshNode.Options` (Core) | `SteerDns` (default `true`) | gates the full-tunnel :53 steering rule; false = queries ride the tunnel as ordinary packets to the exit peer. The desktop engine passes `dnsMode != System`; Android passes `ConnectionConfig.SteerDns`. No effect outside full tunnel |
| `Engine` (internal test seams) | `ProviderHostResolver`, `DohClientFactory`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath` | production keeps the defaults |

# Status / UI

The 1 Hz stats frame's `dns` object carries the fields above (`doH` = error-only DoH stats: count, last time, last
message). The Connection card shows a `dns:` line (effective mode, provider, pinned IPs, resolver port, DoH errors —
highlighted for a minute after the last one) and its **DNS** card holds the mode selector and the provider presets /
custom URL (hidden for `gateway` and `system`) — one machine-wide choice for every profile. The selector's 4th item is
"Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide)"; a `system` session reports
`dnsMode: "system"`, `dohProvider: null`, `dohPinned: []`, and its dns line reads `dns: system DNS (not forwarded)` with
no provider/port suffix (`dnsModeLineView` adds the suffix only for the two DoH modes). The Routing page's observation panel
(in the Exit nodes section) understands the `doh` resolver.

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root): strict/tolerant mode parsing,
shared preset table, SERVFAIL without upstreams, pinned connect to an unresolvable host over real sockets, re-pin
semantics, provider-route add/remove/retry/crash cleanup, local-exit exclusion + `ModeChanged`, and the engine matrix
(direct-doh with host routes, Linux direct/tunnel without routes, gateway = no redirect and no pre-resolution, degrade
on pre-resolution and on redirect failure, observation fed by DoH answers, re-pin over DoH moving routes, and `system`:
no pin/routes/redirect + zone-only, the dedicated inert reason with rules, never degrades). `SteerDns: false` not
steering even to a Dns-capable gateway is covered in `GatewayDohDnsTests`; the `system` settings/API roundtrip in
`RoutingSettingsTests` / `DesktopWebApiTests`. The settings
surface lives in `RoutingSettingsTests` (defaults, `SetDns` validation/merge, file shape, garbage tolerance, the
legacy-profiles migration incl. the DesktopApp first-start path) plus the `/api/routing` slot roundtrip in
`DesktopWebApiTests` and the drop-the-ignored-keys coverage in `DesktopProfileTests`/`ClientDnsModesTests`. Still manual
(plan acceptance criteria): WAN captures per platform, `tunnel-doh` in both bases, `cleanup-routing` after a killed
client, Windows busy :53 on a live ICS/dnscache host (the bind chain itself is automated on faked probes/exec in
`WinDnsOverrideTests` — plan windows-exit-rules-dns-observation).

# Caveats

- **Upgrade behavior change**: machines without a stored choice become `direct-doh` — lookups are attributed to the
  client's own IP at the provider; the ISP sees TLS to a public DoH endpoint. One-click `gateway` on the Connection page
  restores the old path. A 24f9267-era install keeps the ACTIVE profile's explicit choice through the one-time
  migration; profiles that disagreed lose their individual choices (one machine, one DNS egress).
- **Provider outage** = SERVFAIL for foreign names until it recovers (zone answers unaffected) — no plain-UDP fallback in v1.
- **Bootstrap**: system DNS broken at connect → `gateway`, which needs a live Dns-capable exit node.
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address).
- macOS redirection still requires a stub-resolver host ([pf-dns-redirect](pf-dns-redirect.md)); a non-stub host degrades
  to `gateway`.
- Windows: a busy loopback:53 runs the bind-fallback chain (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias);
  only when EVERY step fails does a DoH session degrade to `gateway`. The former one-adapter limitation is gone — the
  override covers every UP DNS-carrying adapter ([win-dns-override](win-dns-override.md)).
- **`system` trade-offs** (accepted by the plan): `*.idnet` names do not resolve system-wide (no split-DNS / NRPT /
  `/etc/resolver/idnet`) — reach peers by overlay IP; per-domain exit rules go inert with the dedicated reason
  `DNS mode 'system' — this machine's lookups are not forwarded or observed` (once-per-apply `exit-rules inert: …` line,
  `ObservationInertReason`, the Routing page's amber label; observe-only capture with zero rules stays silent); lookups
  are the OS resolvers' plaintext :53 — encrypted to the exit node inside the tunnel in TUN-default, but in the clear
  from there (or from this machine in LOCAL-default).
- `gateway` in LOCAL-default is unchanged from before: :53 leaves directly (or via observation upstreams), not through the
  gateway.
