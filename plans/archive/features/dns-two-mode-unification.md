---
type: feature
status: completed
created: 2026-10-17
updated: 2026-10-17
---

# DNS: two modes on every client (direct-doh | system), mesh-DNS machinery removed

## Status: Completed (2026-10-17 — 8b0cbaa)

> Implemented — all 6 tasks done, see [Implementation Result](#implementation-result).

## Summary

The desktop web UI's "DNS for foreign names" selector offers 4 modes (`direct-doh`, `tunnel-doh`, `gateway`, `system`). This feature shrinks the choice to **two — `direct-doh` and `system`, default `system`** — on every client, and deletes the entire supporting machinery that becomes dead as a result: the `tunnel-doh` and `gateway` modes, gateway-mode upstream-forwarding observation, Android's gateway steering, and — because no consumer remains — the server/protocol mesh-DNS serving stack (`GatewayDns`, `ServesDns` advertisement, `DnsPolicy` push, the steering rule). Motivation: simplification in favor of stabilization — one machine-local choice ("don't touch DNS" by default, opt-in DoH direct), one degradation story (any DoH failure falls back to `system`, which always resolves names as ordinary tunnel traffic), and no DNS behavior that depends on a Dns-capable exit node.

Decision record (find-a-way, 2026-10-17): chosen option A (full removal) + full Android unification. Default = `system` is a deliberate reversal of client-dns-modes decision 3. Strict API rejects removed names. Old builds degrade to plain DNS through the tunnel (names keep resolving).

## Context

- Today's 4-mode selector: `src/IdNet.Client.Core/Web/ui/src/pages/connection/DnsCard.tsx:63-68`, stored machine-wide in `routing.json` (`RoutingSettings.DnsMode`), applied by the engine matrix in `Engine.EnsureLocalDns` (`src/IdNet.Client.Core/Tunnel/Engine.cs:830-1160`).
- `ClientDnsMode.Gateway` is load-bearing beyond the UI option: it is the internal effective mode for exit-node/mesh-only sessions (`Engine.cs:565`), the `ConnectParams.DnsMode` default (`Engine.cs:42`), and the degrade target for DoH failures (pre-resolve `Engine.cs:585`, bind `:1014`, redirect install `DegradeToGateway :1121`). For exit-node/mesh-only sessions `Gateway` is behaviorally identical to `System` (zone-only, no redirect, `FullTunnel=false` disables steering anyway) — `System` replaces it everywhere.
- Android is a separate mechanism today: per-profile `ConnectionSettings.DnsMode` (`"gateway"`/`"system"` → `SteerDns`, `src/IdNet.Client.Droid/ProfileStore.cs:45-53`). Android never calls `AddDnsServer` (`IdNetVpnService.cs:142-152`); its "gateway" rides entirely on the `MeshNode` steering rule redirecting the phone's :53 to a Dns-capable exit node.
- The resurrect blueprint for Android DoH is the archived plan `plans/archive/tasks/android-dns-over-https.md` (removed in `1801df0`): a `TunDnsResponder` in Core consuming DNS packets from the TUN fd (TunIp codec, `MeshDeviceDirectory` zone answers, pinned provider recursion guard) plus the `DohClient.protectSocket` seam — which still exists (`src/IdNet.Core/Dns/DohClient.cs:72`).
- Control-frame compatibility is already safe: unknown frame types are skipped as `ControlUnknown`, never fatal (`src/IdNet.Core/Protocol/Control.cs:224,252`; convention documented in the `1801df0` commit message). Old clients against a new server lose only DoH-at-exit: the steering gate checks the directory's Dns capability (`MeshNode.cs:450`), which disappears, so their :53 flows as ordinary NATed traffic.
- Dead-on-arrival already (no callers, ride along in the cleanup): `DnsServer.ForwardMode.Tunnel` + `tunnelForwarder` (`src/IdNet.Core/Dns/DnsServer.cs:354,364,672`), `DohOptions` (`src/IdNet.Core/Dns/DohClient.cs:24`).
- Related archived plans: `client-dns-modes` (the 4-mode feature this reverses), `client-dns-system-mode` (the `system` mode, kept), `gateway-doh-dns` (exit-node DNS serving, removed), `android-dns-over-https` (resurrected).

## Scope

**Included**
- Desktop client: selector, engine DNS matrix, settings validation/migration, status surfaces, API message text.
- Android client: per-profile DNS setting becomes `direct-doh`/`system` (default `system`); resurrect `TunDnsResponder` + protected DoH-direct; drop steering.
- Core/protocol/server: remove mesh-DNS serving end-to-end (`GatewayDns`, `ServesDns`, `DnsPolicy`/`DnsEndpoint`, steering rule, `--doh-url`/`--no-dns`, exit-role DNS status UI), plus the dead `DohRoute`/`DohOptions`/plain-upstream-forwarding paths.
- Tests and docs (README, knowledge-base) to match.

**Excluded**
- The zone resolver answering `*.idnet` from the live peer list — stays on desktop (loopback resolver) and returns on Android (inside `TunDnsResponder`).
- System-DNS redirection machinery (`dns-redirect`, `pf-dns-redirect`, `WinDnsOverride`) — still needed by `direct-doh`.
- `DohClient` pinning/repin, `DohProviders` preset table, `DohProviderRoutes` direct host routes (macOS/Windows) — all stay for `direct-doh`.
- Per-domain exit rules and observation capture — stays, now fed exclusively by DoH answers (`onForwardedAnswer`); observe-only capture via captured upstreams dies with gateway mode.

## Acceptance Criteria

- [x] Web UI "DNS for foreign names" offers exactly two options — "DoH, direct — from this machine's own connection" and "Don't touch system DNS — no forwarding" — with **system preselected by default**; the DoH provider box shows only for direct-doh; `Web/static/index.html` regenerated.
- [x] `routing.json` with a stored `tunnel-doh`/`gateway` reads as `system`; the next save rewrites it. `PUT /api/routing` with a removed name returns 400 with "use direct-doh or system".
- [x] DoH failure paths (provider pre-resolve failure at connect, resolver bind failure, redirect-install failure after retries) degrade the session to `system` with a loud log line; foreign names keep resolving as ordinary tunnel traffic; reconnect retries direct-doh.
- [x] Desktop exit-node and mesh-only sessions behave exactly as `system` (zone-only resolver, nothing redirected, `SteerDns` never set on desktop).
- [x] Android: per-profile DNS choice is direct-doh/system (default system); direct-doh answers `*.idnet` from the peer list on the tunnel fd and forwards foreign names over DoH via protected sockets (provider pinned before `Establish()`); system mode leaves the phone's resolvers as-is; no `SteerDns` anywhere.
- [x] Server no longer serves or advertises mesh DNS: `GatewayDns` deleted, embedded exit node NATs only, `--doh-url`/`IDNET_DOH_URL`/`--no-dns` gone, `DnsPolicy` frames never sent, server web UI shows no DNS status for the exit node.
- [x] Protocol trims land compatibly: new client against old server ignores a `DnsPolicy` frame (unknown-type skip verified by test); old clients against new server keep resolving names (steering gate fails → plain NAT path) — documented in README.
- [x] Dead code gone and suite green: `GatewayDns.cs`, `GatewayDnsSettings.cs`, `SystemNameservers.cs`, `DohRoute`, `DohOptions`, `ForwardMode.Tunnel` + upstream-forwarding path in `DnsServer`, `ResolverKind.Forwarding`, tunnel branch of `DohProviderRoutes`, `DnsPolicyTests`, `SystemNameserversTests`; `dotnet test IdNet.slnx` green; `dotnet build src/IdNet.Droid -c Release` compiles.
- [x] README + knowledge-base updated (2-mode table, new default, degrade story, Android DoH section, removal of mesh-DNS-serving sections); `knowledge-base/index.md`/`log.md` refreshed.

## Implementation Result

**Status:** completed · **Date:** 2026-10-17 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Desktop engine: two-mode ClientDnsMode, matrix + degrade, exit-role DNS serving removed | done | Enum → {DirectDoh, System} (default System, removed names parse tolerantly); Engine matrix Doh/ZoneOnly with DegradeToSystem; desktop exit role stops serving/advertising mesh DNS (GwDns*/ServeMeshDns/probe/GatewayDnsStatus gone, GatewayDnsSettings + SystemNameservers deleted, --no-dns/--doh-url removed); SetupDnsRedirect lost escapeNonLocal; DohProviderRoutes direct-only; engine-adjacent tests rewritten |
| 2 | Settings, API and web UI for the two modes | done | Validation message "use direct-doh or system"; PUT rejects removed names 400; stored removed names read as System; DnsCard two options with system default; dnsModeLineView/types/store updated; index.html regenerated byte-match |
| 3 | Core trims: DohClient route plumbing, DnsServer upstream forwarding | done | DohRoute/DohOptions/UpdateRoute/MarkForRoute deleted (SO_MARK unconditional); DnsServer: ForwardMode.Tunnel + tunnelForwarder + upstream machinery deleted; 5 forwarding tests removed, observer test rewritten onto DoH |
| 4 | Android: TunDnsResponder resurrect, direct-doh/system per profile | done | src/IdNet.Core/Dns/TunDnsResponder.cs resurrected+adapted (zone from peers, DoH via protected sockets, NO UDP fallback = SERVFAIL, provider pinned pre-Establish); ConnectionSettings.DnsMode direct-doh/system default system (stored "gateway" reads as system) + DohProvider picker; SteerDns/DnsPolicyChanged gone from Droid; 14 responder tests green; Droid Release build 0 errors |
| 5 | Server/protocol strip: mesh-DNS serving removed end-to-end | done | DnsPolicy/DnsEndpoint/Register.Dns/PeerEntry.Dns gone from the wire (unknown-frame skip pinned by test); CoordinationServer ServesDns+push, EmbeddedExitNode DNS seams, GatewayDns.cs, --doh-url/--no-dns, client OnDnsPolicyChanged/DnsEp, TrafficStats.DnsSteered all deleted; server UI exit card has no DNS status |
| 6 | Docs and knowledge-base refresh | done | README two-mode section + compat note; 28 KB pages synced (client-dns-modes rewritten with a removed-modes section; wire-protocol/PROTOCOL/web-api-contract/deploy-run/clients/troubleshooting skill); index.md + log.md updated |

**Changed areas:** Client.Core engine/settings/web UI (two-mode DNS, no exit-role serving) · Core (DnsServer/DohClient trims, TunDnsResponder, protocol frames, MeshNode steering removal) · Client.Droid (DoH direct + system, no steering) · Server (embedded exit NAT-only, flags gone) · README + knowledge-base.

**Verification:** dotnet build IdNet.slnx 0 errors; dotnet test IdNet.slnx **993/993 green**; UI tests **134/134**; ANDROID_HOME=$HOME/Android dotnet build src/IdNet.Client.Droid (Release) 0 errors. Baseline was 1029 → deltas are exactly the deleted removed-mode/forwarding/policy test classes plus the 14 resurrected responder tests.

**Manual checks remaining:** Android on-device VPN+DoH (direct-doh) and system-mode resolver pass-through; per-platform WAN captures (direct-doh 443-to-provider, no :53 egress; system mode DNS byte-identical); Windows real-host busy-:53 degrade to system; old gateway-mode build against the new server keeps resolving names; live-browser DNS card check.

**Environment note:** IntegrationTests occasionally exceeded a 10 s wait in full-suite runs during the run (three different tests, all green in isolation and in 4 consecutive full runs at the end) — timing flakes of the loopback integration harness, unrelated to the DNS changes.

**Implementation deviations from the plan (recorded):** Android's DNS choice landed as the global ConnectionSettings (single `connection_settings_json` store), not per-profile — matches the desktop machine-wide semantics and was documented as such in the KB; TunDnsResponder placed at `src/IdNet.Core/Dns/TunDnsResponder.cs`; `DohRoutesStatePath` renamed `DohProviderRoutesStatePath`; `TrafficStats.DnsSteered` counter removed with its only consumer.

## Approach

Ordered milestones; each keeps the tree compiling and the suite green.

### Milestone 1 — Desktop client: two modes, engine matrix simplification

1. **`ClientDnsMode`** (`src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs`): enum → `{ DirectDoh, System }`; wire names `"direct-doh" | "system"`; `Default = System`; `IsDoh()` → `m is DirectDoh`. Remove `TunnelDoh`/`Gateway` values, consts, and `ToWire`/`TryParse` arms.
2. **Engine matrix** (`Engine.cs`):
   - `ConnectParams.DnsMode` default → `System` (`:42`); effective mode for exit-node/mesh-only → `System` (`:565`).
   - Pre-resolve failure → `System` degrade (`:584-586`); `DegradeToGateway` → `DegradeToSystem` (`:1121-1137`, log text: falls back to untouched system DNS, names resolve as ordinary tunnel traffic, reconnect to retry DoH).
   - `EnsureLocalDns`/`EnsureLocalDnsLocked` (`:830-1160`): drop `ResolverKind.Forwarding`, the `DnsMode == TunnelDoh` route pick (`:970`), gateway/system branching text; Windows override-port condition simplifies to `wantRedirect` (only DoH redirects now); remove `s.DnsUpstreams` capture (`:1344`) and the `escapeNonLocal` computation (`:1029`) — always false without forwarding; drop the `escapeNonLocal` parameter from `IClientPlatform.SetupDnsRedirect` and all platform implementations (Linux `LinuxPlatform`, macOS, Windows, `RecordingPlatform` in tests) — mechanical.
   - Desktop never steers: pass `SteerDns: false` at `:635` (the `MeshNode` option itself dies in M3).
   - Provider routes (`:1311-1329`): direct-only — condition reduces to `s.DnsMode == DirectDoh && !SocketMarkEscapes`; remove the `ModeChanged`/`SetLocalDefault` hook and the `localDefault` parameter of `DohProviderRoutes`.
   - Status: `DnsObservationStatus` loses the `forwarding` mode and `Upstreams` field (`:340-380`); `GatewayDnsStatus`, `GwDnsEnabled`, the serve-Mesh-DNS probe (`:597-605`) and the `ServeDns`/`AdvertiseGateway` DNS capability wiring die (exit role stops advertising in M3 — remove the client-side plumbing here).
   - `OnDnsPolicyChanged`/`dnsPolicyHandler` (`:638,:644`): remove with the DnsPolicy push in M3; until then `EnsureLocalDns(s, ep)` keeps working unchanged.
3. **Support deletions**: `src/IdNet.Client.Core/Tunnel/SystemNameservers.cs` (delete + `SystemNameserversTests.cs`); `DohProviderRoutes` tunnel branch (`direct:false`, into-tunnel routes, `SetLocalDefault`, tunnel entries in the state file) — direct host routes stay.
4. **Settings + API** (`RoutingSettings.cs`, `RoutingEndpoints.cs`): validation text → "use direct-doh or system" (`RoutingSettings.cs:126`); `ParseOrDefault` reads removed names as `System` (already the unknown-name path); `SeedFromLegacyProfiles` unchanged logic — old per-profile values now parse to `System`. `PUT /api/routing` stays strict (TryParse → null → 400), message updated (`RoutingEndpoints.cs:40` comment).
5. **Web UI**: `DnsCard.tsx` — two options, "(default)" on system, hint text rewritten (no gateway sentence, provider box only for direct-doh); `utils.ts:480-492` `dnsModeLineView` labels → two entries, provider suffix for direct-doh only; `types.ts:92,101,193` unions/comments → 2 modes, drop `forwarding`; `store.ts:101` default `"system"`. Regenerate `Web/static/index.html` (`scripts/ui-build.sh`); update `__tests__/utils.test.ts`.
6. **Desktop tests**: rewrite `ClientDnsModesTests` (parse table, 2-mode matrix, degrade→system incl. the busy-port test), `RoutingSettingsTests` (round-trips, 400s, legacy migration mapping), `DnsDohForwardTests` (drop tunnel case), `DnsCaptureIntegrationTests` (drop/rewrite upstream-capture cases to DoH-fed capture), `MeshOnlyModeTests` default parameter. `DnsIntegrationTests`, `DnsRedirectCommandsTests`, `PfDnsRedirectTests`, `WinDnsOverrideTests` survive with signature updates where the `escapeNonLocal` param was removed.

### Milestone 2 — Android: direct-doh/system, TunDnsResponder resurrect

1. **Core: `TunDnsResponder`** — resurrect from `1801df0^` (`git show 1801df0^:src/IdNet.Core/TunDnsResponder.cs`), adapted to the new rules: `*.idnet` from `MeshDeviceDirectory`, provider host answered from the pre-resolved pin (recursion guard), foreign names over `DohClient` **with no plain-UDP fallback** (DoH failure = SERVFAIL — same posture as desktop), TunIp codec with IPv4/UDP checksums. Reuse `DnsServer`'s message codec helpers where they can be shared without dragging the socket machinery along.
2. **Core: `DohClient`** (`src/IdNet.Core/Dns/DohClient.cs`): delete `DohRoute`, `DohOptions`, `MarkForRoute`, `UpdateRoute`, `_route` and the `route` parameter; `MarkForRoute`'s Direct behavior (SO_MARK on Linux) becomes unconditional; `protectSocket` seam stays (Android). `DnsServer`: delete `ForwardMode.Tunnel`, `tunnelForwarder`, the plain-upstream forwarding path (`upstreams` parameter, `upstreamBind`, `socketMark`, `UpstreamSource`) — after M1 no caller passes upstreams; collapse `ForwardMode` to the Doh/zone distinction.
3. **Droid settings** (`ProfileStore.cs`, `MainActivity.cs`): `ConnectionSettings.DnsMode` → `"direct-doh" | "system"`, default `"system"`; `SteerDns` property replaced by DoH-enabled semantics; add per-profile `DohProvider` (preset spinner cloudflare/google/adguard/custom + URL field, same `DohProviders` table, default cloudflare). Editor UI replaces the steering checkbox with the mode choice + provider block; old stored `"gateway"` reads as `"system"`.
4. **Droid service** (`IdNetVpnService.cs`, `AndroidTun.cs`): in direct-doh mode — pre-resolve the provider host over the ordinary network before `Establish()` (5 s cap, kicked off to overlap registration), `builder.AddDnsServer("127.0.0.1")`, build `TunDnsResponder` with the pin + `protectSocket` seam, hand `AndroidTun` the consume callback, dispose the responder before the node at teardown; system mode — current behavior (no `AddDnsServer`, resolvers as-is). Remove `SteerDns` from `MeshNode.Options` usage, the `DnsPolicyChanged` subscription (`:125`) and the dns log lines (`:149-154`).
5. **Android tests**: resurrect `TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL, pinned-host recursion guard, mesh pass-through) adapted to no-fallback; `DohClientTests` protector test (Direct protects). Compile check: `ANDROID_HOME=$HOME/Android dotnet build src/IdNet.Droid -c Release` (project outside `IdNet.slnx`); on-device verification stays deployment-time per repo convention.

### Milestone 3 — Core/protocol/server: strip mesh-DNS serving (zero consumers remain)

1. **`MeshNode`** (`src/IdNet.Core/Mesh/MeshNode.cs`): remove the `SteerDns` option + the steering rule in `OnTunPacketAsync` (`:696-710`), `ServesDns` (`:450`), `SetServeDns` (`:388`), the `Dns`/`DnsEndpoint` property, `DnsPolicyChanged` event and the `Register` capability flag wiring.
2. **Protocol** (`src/IdNet.Core/Protocol/Control.cs`): remove `Register.Dns` (`:75`), the directory `Dns` flag on peer entries (`:136` + `Registry.cs` handling), the `DnsPolicy` frame and `DnsEndpoint` (`:117`). Compat: new client vs old server — unknown `DnsPolicy` frames are skipped (`ControlUnknown`, `Control.cs:224`); keep/extend a round-trip test proving the skip.
3. **Server** (`src/IdNet.Server/`): `Program.cs` — remove `--doh-url`/`IDNET_DOH_URL` (`:21,:31,:74,:139-145`), the `dnsEndpoint` resolver + `SendDnsPolicy` hook (`:213,:237`), the `dohUrl` pass-through (`:273`); `EmbeddedExitNode.cs` — remove `ServeDns: true` (`:360`), `_gwDns`/`_dnsFactory`/`dnsBind` seams (`:270-320,:412`), the `SetServeDns` degrade paths (`:425,:490`); `CoordinationServer.cs` — remove `ServesDns` (`:129`) and the DNS-endpoint push (`:607` area); keep `GatewayPresenceChanged` (other subscribers). Server web UI: drop the exit node's DNS status display (locate via the `GatewayDnsStatus`-shaped API field).
4. **Client Core leftovers**: delete `src/IdNet.Core/Dns/GatewayDns.cs`, `src/IdNet.Client.Core/Storage/GatewayDnsSettings.cs`, the `--no-dns`/`--doh-url` CLI flags in `CliOptions.cs` (`:11,:38-39,:80-87,:128-131`), the stats-frame GatewayDns block (`DesktopApp.cs`, `StatsStore.cs`, `ClientHost.cs`), and the DNS-policy handler plumbing left from M1.
5. **Tests**: delete `DnsPolicyTests.cs`, `GatewayDohDnsTests.cs` (the exit-serving suites); keep `DnsServerTests` zone/codec cases, drop its forwarding-via-upstream cases; sweep `IntegrationTests` for the mesh-DNS e2e flow (remove or repoint at client DoH).

### Milestone 4 — Docs

1. `README.md`: DNS section — 2-mode table (direct-doh/system, default system), degrade story, remove mesh-DNS-served-by-exit sections and `--doh-url`; add the old-builds compatibility note (steering gate fails → plain DNS through the tunnel).
2. `knowledge-base/`: rewrite `features/system-dns/client-dns-modes.md` (2 modes, default flip, degrade-to-system); trim `dns-redirect.md` (`escapeNonLocal` gone); check `win-dns-override.md`; update `clients/desktop-client.md`, `clients/android-client.md` (resurrected DoH section), `features/exit-routing/routing-settings.md` (mode values), `features/exit-routing/domain-capture-mode.md` (capture is DoH-fed), `features/exit-routing/local-exit-node.md` (provider-route interplay), `features/mesh-only-mode.md` if it mentions gateway DNS; refresh `index.md`/`log.md`.
3. `.agents/skills/troubleshooting/SKILL.md`: update the Mesh DNS / client DNS mode references to the new two-mode story.

### Before / After

```mermaid
flowchart TD
  subgraph BEFORE
    Q1[query :53] --> R{mode?}
    R -->|direct-doh| D1[DoH direct SO_MARK / host-routes]
    R -->|tunnel-doh| D2[DoH through TUN from exit gateway]
    R -->|gateway| D3[steer :53 to exit node DoH]
    R -->|system| D4[untouched]
    D2 & D3 --> S[server: GatewayDns + ServesDns + DnsPolicy push]
  end
  subgraph AFTER
    Q2[query :53] --> R2{mode?}
    R2 -->|direct-doh desktop| E1[DoH direct SO_MARK / host-routes]
    R2 -->|direct-doh android| E2[DoH direct protected sockets via TunDnsResponder]
    R2 -->|system default| E3[untouched]
  end
  classDef changed stroke-width:3px
  class D2,D3,S changed
```

## Alternatives Considered

- **Option B — hide the two modes in the UI only, keep the engine**: rejected — the goal is dead-code removal; the degrade path and forwarding machinery would live on.
- **Option C — replace the enum with two booleans**: rejected — more churn across wire format and history than the same result needs.
- **Android "align default only" / "leave Android as-is"**: rejected by decision — full unification was chosen; Android must not remain a steering consumer, which is what unlocks the server-side removal.
- **Keep server-side mesh DNS "just in case"**: rejected — with desktop and Android both unsteered it has zero consumers; keeping it would preserve the exact complexity this feature removes. Old builds are covered by the steering-gate fallback (plain NAT path).
- **Degrade DoH failures to "keep retrying / fail connect"**: rejected — the user chose stabilization: `system` always resolves names; switching to DoH is a manual, always-available remedy.

## Risks & Open Questions

- **Android resurrect fidelity**: `TunDnsResponder`/`TunIp` codec returns from git history (`1801df0^`); checksum/parse edge cases are covered by the resurrected tests, but on-device VPN+DoH behavior is deployment-time verification only (repo convention for Droid work).
- **`SetupDnsRedirect` signature change** (drop `escapeNonLocal`) touches every platform implementation and its tests — mechanical but wide; do it in one commit inside M1.
- **Old-server tolerance**: verify the client control loop skips an incoming `DnsPolicy` after the type is removed from its reader (extend the framing test) before deleting the client-side handler.
- **Behavior change on upgrade (accepted, must be documented)**: the default flips from direct-doh to system — fresh installs and unparseable stored values stop redirecting system DNS, so `*.idnet` no longer resolves system-wide and per-domain exit rules stay inert until the user picks direct-doh. Existing explicit `direct-doh` choices survive.
- **Windows :53 surface shrinks but remains**: only direct-doh binds loopback:53 now; the busy-port degrade path (→ system) must keep its loud log and must not break the tunnel.
- **Observe-only capture requires direct-doh**: gateway-mode upstream capture is gone; creating exit rules from captured domains now needs the DoH mode. Documented limitation, consistent with the system-mode rule-inertness that already exists.