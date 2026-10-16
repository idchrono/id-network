---
type: feature
status: completed
created: 2026-10-16
updated: 2026-10-16
---

# Client DNS mode `system` — switch DNS forwarding off on the client

## Status: Completed (2026-10-16 — 6d523bf)

## Summary

Add a fourth client DNS mode, `system` ("Don't touch system DNS"), on every client platform (Linux, macOS, Windows,
Android). A session in this mode does not forward DNS at all. System DNS is never redirected through the local
resolver, `MeshNode` never steers :53 queries to a Dns-capable exit node, no DoH provider is pinned and no observation
resolver runs. The OS resolves names exactly as it would without idnet: its :53 packets are ordinary traffic. Full
tunnel carries them to the exit node and NATs them out, LOCAL-default sends them out directly, and a LAN resolver stays
on the LAN through the bypass. This is for users who want idnet to stay out of name resolution. The trade-offs are
accepted: `*.idnet` names do not resolve system-wide in this mode, and per-domain exit rules go inert, with the existing
warning.

## Context

Today there is no way to switch DNS forwarding off on a full-tunnel client:

- **`direct-doh` / `tunnel-doh`** redirect system DNS unconditionally to a loopback DoH resolver
  (`Engine.EnsureLocalDnsLocked`, `src/IdNet.Client.Core/Tunnel/Engine.cs:841`; Linux IDNETDNS chain, macOS pf anchor,
  Windows adapter-DNS override).
- **`gateway`** does not redirect, but `MeshNode.OnTunPacketAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:633`) rewrites
  every UDP :53 query to the selected exit node's overlay IP when that node `ServesDns`. With ≥1 exit rule or capture
  wished, a forwarding resolver plus redirection is installed for observation as well.
- **Mesh-only** (the "Full tunnel" checkbox off) is the only DNS-untouched state, and it also gives up the tunnel itself.
- **Android** has no DNS modes. It never sets resolvers, but `MeshNode` steering is always on in full tunnel
  (`IdNetVpnService.cs:139–150`).

Related docs: `knowledge-base/features/system-dns/client-dns-modes.md` (mode matrix), the archived plans
`plans/archive/features/client-dns-modes.md`, `gateway-doh-dns.md` and `mesh-only-mode.md` (precedent for "zone-only, no
redirect, steering off"). The open bug `plans/bugs/windows-exit-rules-dns-observation.md` owns the inert-diagnostics
machinery (`ObservationInertReason`) this plan reuses — no conflict, the new mode only adds one more reason.

Impact analysis (GitNexus, upstream):
- `MeshNode.OnTunPacketAsync` — **CRITICAL** (74 impacted; Android `OnStartCommand`/`ReestablishLoopAsync`, desktop
  `PumpAsync`). Mitigation: one extra flag check whose default (`true`) preserves today's behavior for every existing
  caller.
- `Engine.EnsureLocalDnsLocked` — **HIGH** (`PumpAsync`, `OnExitRoutingChanged`, `RequestConnect`). Mitigation: a new
  branch of the existing matrix plus matrix tests.
- `ClientDnsModes` — graph shows 0 callers, but a text search found extension/static calls in
  `RoutingSettings.cs:107,122,146,524,771`, `Engine.cs` and `RoutingEndpoints.cs:40`, all of which go through
  `TryParse`/`ToWire`/`ParseOrDefault`.

## Scope

Included:
- `ClientDnsMode.System` with wire name `"system"`, accepted by `routing.json` and `GET/PUT /api/routing` through the
  existing `TryParse`/`ParseOrDefault` path.
- Engine: a `system` session pins no provider, starts no re-pin loop, installs no provider routes, runs a zone-only
  loopback resolver with no redirection (observation forced off), disables MeshNode :53 steering and never degrades.
- Core: `MeshNode.Options.SteerDns` (default `true`) gates the :53 steering rule.
- Desktop web UI: a 4th item in the DNS card's mode selector, the provider box hidden for it, a `dns: system` line on
  the Connection card, and hint text.
- Android: a machine-wide setting in `ConnectionSettings` and a checkbox on the main screen. Off sets `SteerDns: false`.
- Exit rules under `system`: not blocked; the existing "inert" warning (log line + `ObservationInertReason` → Routing
  page amber label) carries a dedicated reason.
- Knowledge base update (`knowledge-base/features/system-dns/client-dns-modes.md`, Android client page).

Excluded:
- Resolving `*.idnet` system-wide in `system` mode (no split-DNS / NRPT / `/etc/resolver/idnet` / `resolvectl domain`).
- Live switching mid-session — applied at the next connect like every other DNS mode.
- Protocol, server, exit-node role changes; `--no-dns`/`dns.json` (the exit role's own serving) untouched.
- Changing the default mode (stays `direct-doh` on desktop; Android's default stays steering = today's behavior).
- CLI flag for the mode (desktop has none for DNS modes today).

## Acceptance Criteria

- [x] `ClientDnsModes.TryParse("system")` → `System`, `ToWire(System)` → `"system"`; `PUT /api/routing {dnsMode:"system"}`
      persists `"DnsMode":"system"` in `routing.json` and `GET` returns it; an unknown value is still a 400.
- [x] Connecting a full-tunnel desktop session with `system`: no provider pre-resolution (no `ProviderHostResolver`
      call), no `DohProviderRoutes`, no re-pin loop, no `SetupDnsRedirect` call, resolver kind `zone-only` on plain
      loopback; the connect log line says `dns system`.
- [x] In that session, UDP :53 queries to a non-member IP are NOT rewritten (`TrafficStats.DnsSteered` stays 0) even
      when the selected exit node advertises `ServesDns`; they are routed like any other packet (exit peer in TUN
      default).
- [ ] System DNS configuration on Linux/macOS/Windows is byte-identical to disconnected for the whole session
      (manual check per platform); internet name resolution keeps working through the OS resolvers.
- [x] With ≥1 exit rule and `system`: log line `exit-rules inert: DNS observation not running (DNS mode 'system' — …)`
      once per apply, `DnsStatus.ObservationActive=false`, `ObservationInertReason` set; Routing page shows the amber
      label. With observe-only capture (zero rules) no warning, as today.
- [x] Stats `dns.dnsMode` = `"system"`, `dohProvider` null, `dohPinned` empty; the Connection card shows
      `dns: system DNS (not forwarded)` with no provider/port suffix.
- [x] DNS card: 4th option "Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide)"; the provider
      box hides for it; save → "applied at the next connect" + reconnect banner, as for the other modes.
- [x] Exit-node and mesh-only sessions ignore `system` exactly like they ignore the other modes (effective `gateway`,
      zone-only, `FullTunnel=false` so no steering anyway).
- [ ] Android: a "DNS through the exit node" checkbox (default checked = today) persists in `connection_settings_json`
      as `DnsMode` (`"gateway"` | `"system"`; missing → `"gateway"`); unchecked → the next connect builds
      `MeshNode.Options(SteerDns: false)`, logs `dns: system — lookups use the phone's resolvers as-is (not steered)`,
      and `DnsSteered` stays 0.
- [x] Default `SteerDns=true`: every existing `GatewayDohDnsTests` steering test passes unchanged; the server and
      exit-node role are unaffected.
- [x] An older client reading a `routing.json` with `"system"` falls back to `direct-doh` (tolerant parse) — no crash.

## Approach

1. **Mode enum — `src/IdNet.Client.Core/Tunnel/ClientDnsMode.cs`**
   - Add `System` to `ClientDnsMode`, with a doc comment: no redirect, no steering, no DoH, zone-only loopback resolver
     nothing points at; exit rules inert.
   - `ClientDnsModes`: `public const string System = "system";` plus a case in `ToWire` and `TryParse`. `Default` stays
     `DirectDoh`.
   - Add a helper `public static bool IsDoh(this ClientDnsMode m) => m is ClientDnsMode.DirectDoh or ClientDnsMode.TunnelDoh;`.
     Every Engine check that today reads `!= ClientDnsMode.Gateway` but means "a DoH mode" switches to `IsDoh()`, so
     `System` can never fall into a DoH branch.

2. **Core steering flag — `src/IdNet.Core/Mesh/MeshNode.cs`**
   - `Options`: new trailing parameter `bool SteerDns = true` (keeps positional/named callers compiling). Document it
     next to `FullTunnel`: when false, full-tunnel :53 queries are not rewritten to the Dns-capable exit node and ride
     the tunnel as ordinary packets.
   - `OnTunPacketAsync` (line 633): the condition becomes `_opt.FullTunnel && _opt.SteerDns && IpV4.IsUdpDnsQuery(span) && !_ipToNode.ContainsKey(ip)`.
     Nothing else changes: packets fall through to the normal exit-peer path.

3. **Engine — `src/IdNet.Client.Core/Tunnel/Engine.cs`**
   - `ConnectCore` (~534): keep `var dnsMode = p.ExitNode || p.MeshOnly ? Gateway : p.DnsMode;` and change the
     pre-resolution guard from `dnsMode != Gateway` to `dnsMode.IsDoh()`, so `System` skips pinning.
   - `MeshNode.Options` construction (~593): pass `SteerDns: dnsMode != ClientDnsMode.System`. Add a comment that
     exit-node and mesh-only have `FullTunnel=false`, so steering is already off for them.
   - Connect log line (~647): `dns {dnsMode.ToWire()}` already prints `system`, no change needed.
   - `EnsureLocalDnsLocked` (~856):
     - `observe` gains `&& s.DnsMode != ClientDnsMode.System`.
     - `useDoh` uses `s.DnsMode.IsDoh()`.
     - Result: `kind = ZoneOnly`, `wantRedirect = false`, and the `else if (!wantRedirect)` branch's `RemoveRedirect` is
       a no-op.
     - Inert: compute `rulesInert` from the policy's wish independently of the mode, i.e.
       `var wished = !ExitNode && !MeshOnly && ExitRouting is { WantsObservation: true }`, then
       `rulesInert = wished && s.DnsRoutingReady && RuleCount > 0`.
     - When `s.DnsMode == System`, set
       `inertReason = SystemModeInertReason` (`"DNS mode 'system' — this machine's lookups are not forwarded or observed"`)
       before the `NoUpstreamsInertReason` fallback.
     - The zone-only log line must not say "no exit-routing rules active" for this mode. Use the removal message only
       when a redirect was installed (already guarded) and add a `system` variant of the local-dns line: "system DNS
       untouched (mode system)".
   - `DegradeToGateway` (~1076): change the early return to `if (!s.DnsMode.IsDoh()) return false;`. `System` never
     degrades, and nothing in it can fail into a degrade.
   - `RepinLoopAsync` (~1100), `ApplyDohPins` (~1125), the `DohProviderRoutes` creation (~1268) and the re-pin start
     (~1301): switch to `IsDoh()`.
   - `DnsStatus` (~374): `DohProvider`/`DohPinned` use `IsDoh()`, so `System` reports null/[]. `DnsMode` reports
     `"system"`.
   - `ConnectParams` doc (~22/39): mention `System`.

4. **Settings / API** — `RoutingSettings.SetDns` and `RoutingEndpoints` need no code change (both go through
   `TryParse`/`ToWire`). Update the doc comments that list the three names. Validation: when mode = `system`, a
   provider is not required; keep whatever is stored, as `gateway` does.

5. **Desktop web UI — `src/IdNet.Client.Core/Web/ui/src`**
   - `pages/connection/DnsCard.tsx`: add `<option value="system">Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide)</option>`.
     Change the provider-box guard to `mode !== "gateway" && mode !== "system"`. Extend the hint: "System: idnet leaves
     DNS alone — the OS resolvers answer everything (through the tunnel as ordinary traffic), mesh names resolve only by
     overlay IP, and per-domain exit rules cannot match."
   - `utils.ts` `dnsModeLineView`: add the label `system: "system DNS (not forwarded)"`. The provider suffix guard
     becomes "a DoH mode" (`direct-doh`/`tunnel-doh`).
   - `types.ts:101`: add `"system"` to the union.
   - Routing page: no change. The amber inert label already renders `ObservationInertReason`.
   - Rebuild `Web/static/index.html` via `scripts/ui-build.sh`.

6. **Android — `src/IdNet.Client.Droid`**
   - `ProfileStore.cs` `ConnectionSettings`: new parameter `string DnsMode = "gateway"` plus an `[JsonIgnore] bool SteerDns`
     that is true unless the value is `"system"` (trim/case-insensitive). A missing key deserializes to the default.
   - `MainActivity.cs`: a `_dnsSteerCb` CheckBox "DNS through the exit node (off = phone's own resolvers, not
     forwarded)", placed after the Full-tunnel checkbox and following the `_tcpTransportCb` pattern (save on
     `CheckedChange`, set in `OnResume`, effective at the next connect). Pass `SteerDns: gs.SteerDns` into
     `ConnectionConfig` (~324).
   - `IdNetVpnService.cs`: `ConnectionConfig` gets `bool SteerDns = true`; `MeshNode.Options(... SteerDns: cfg.SteerDns)`
     (~122). The log line at ~149 states which path is active (steered vs `system`).
   - A checkbox rather than a selector, because Android has no DoH modes. The stored value uses the desktop wire names
     for parity.

7. **Tests — `tests/IdNet.Tests`**
   - `ClientDnsModesTests`:
     - `Mode_Names_Round_Trip` gets an `[InlineData("system", System)]` case.
     - New `System_Mode_Touches_No_Dns()`, modeled on `Gateway_Mode_Keeps_The_Pre_Feature_Path`: no `dns-redirect` in
       the recording platform log, no `add-direct`/`add-tunnel`, the resolver hook is never called, `DnsStatus.Mode` is
       `"zone-only"`, `DnsMode` is `"system"`, and `DohProvider` is null.
     - New `System_Mode_With_Rules_Reports_Inert()`: `ObservationActive=false` and the reason contains "system".
     - New `System_Mode_Does_Not_Degrade()`: a `FailRedirect` platform still produces no redirect attempt.
   - `GatewayDohDnsTests`: a new case where `MeshNode.Options(FullTunnel: true, SteerDns: false)` with a `ServesDns`
     gateway leaves `DnsSteered == 0` and the query reaches the exit peer unmodified. The existing steering tests stay
     unchanged and act as the default-true regression check.
   - `RoutingSettingsTests` / `DesktopWebApiTests`: a `"system"` roundtrip through `SetDns` and `/api/routing`.

8. **Docs** (`knowledge-base` skill): add a `system` row and mode-matrix bullet to
   `knowledge-base/features/system-dns/client-dns-modes.md`, plus a caveat (no `*.idnet` system-wide, rules inert,
   plaintext :53 to the OS resolvers, through the exit node in TUN-default). Add the new checkbox to
   `knowledge-base/clients/android-client.md`, and an entry to `log.md`.

**Before / After** (full-tunnel session, foreign name):

```mermaid
flowchart LR
  App1[App] --> OS1[OS resolver] -->|udp/53 dst=ISP DNS| TUN1[TUN] --> MN1[MeshNode steering] -->|rewrite dst| GW1[exit node :53 → DoH]
```

```mermaid
flowchart LR
  App2[App] --> OS2[OS resolver] -->|udp/53 dst=ISP DNS| TUN2[TUN] --> MN2["MeshNode (NEW: SteerDns=false)"]:::changed -->|unchanged, NAT| GW2[exit node → ISP DNS]
  classDef changed stroke-width:3px
```

Engine matrix after the change:

```mermaid
flowchart TD
  M{session DNS mode} -->|direct-doh / tunnel-doh| D[DoH resolver + redirect + pin]
  M -->|gateway| G[zone-only or observing forwarder · steering ON]
  M -->|"NEW: system"| S[zone-only, no redirect · steering OFF · rules inert]:::changed
  M -->|exit node / mesh-only| Z[zone-only · FullTunnel off]
  classDef changed stroke-width:3px
```

## Alternatives Considered

- **Live-switchable mode (`MeshNode.SetSteerDns` + hot-swap in `EnsureLocalDns`)**: rejected. It mixes semantics (some
  transitions live, `system ↔ doh` still needs a connect-time pin taken before the TUN exists), adds race surface under
  `_dnsGate`, and costs L / high versus M / medium. Every DNS mode is connect-time today. If wanted later, make it a
  separate task covering all modes.
- **Separate "DNS forwarding" checkbox orthogonal to the mode**: rejected by the user in favor of a 4th mode item. An
  orthogonal flag would also create meaningless combinations (doh mode + forwarding off).
- **Turning off only the gateway steering, or only the exit role's serving (`--no-dns`)**: rejected. The user asked for
  everything off at once.
- **Keeping `*.idnet` resolving via OS split-DNS (resolvectl / `/etc/resolver` / NRPT)**: out of scope by user
  decision. It is per-platform work and still touches system DNS configuration.
- **Blocking `system` while exit rules exist**: rejected. The inert warning is enough.

## Risks & Open Questions

- `OnTunPacketAsync` is CRITICAL in the graph. The flag must default to `true` and be checked first, and the
  regression suite (`GatewayDohDnsTests`, Android paths) must pass unchanged.
- Privacy: `system` sends plaintext :53 to whatever the OS uses (through the exit node in TUN-default, directly in
  LOCAL-default). The UI hint must say so plainly.
- Windows: with an ISP resolver on the WAN, the queries ride the full tunnel to the exit node, which NATs UDP — expected
  to work, needs a manual check. The macOS stub (mDNSResponder) and Linux systemd-resolved (127.0.0.53) forward to their
  configured upstreams, which then go through the TUN as normal traffic. Verify there is no dependency on the
  stub-escape path.
- Android Private DNS (DoT :853) is unaffected by steering either way. Note it in the docs.
- Open questions: none. The Android storage location (global `ConnectionSettings`, as `FullTunnel`/`Transport` are) and
  the checkbox rendering were decided in planning.

## Implementation Result

**Status:** completed · **Date:** 2026-10-16 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core: `MeshNode.Options.SteerDns` gates :53 steering | done | trailing `bool SteerDns = true`; `OnTunPacketAsync` steers only when set; new `GatewaySteeringTests.Full_Tunnel_Client_With_SteerDns_Off_Does_Not_Steer_Even_To_A_Capable_Gateway` |
| 2 | Client core: `ClientDnsMode.System` through settings, API and Engine | done | `System`/`"system"` + `IsDoh()`; Engine: no pin/routes/re-pin/redirect, zone-only, `SteerDns: dnsMode != System`, never degrades, `SystemModeInertReason`; DnsStatus reports `system`; tests in ClientDnsModes/RoutingSettings/DesktopWebApi |
| 3 | Desktop web UI: 4th DNS mode item and dns line | done | DnsCard 4th option + hidden provider box + hint; `dnsModeLineView` label `system DNS (not forwarded)`; vitest cases; client `Web/static/index.html` regenerated (server bundle untouched) |
| 4 | Android: "DNS through the exit node" checkbox → SteerDns | done | `ConnectionSettings.DnsMode` (`gateway` default / `system`) + `[JsonIgnore] SteerDns`; MainActivity checkbox; `ConnectionConfig.SteerDns` → `MeshNode.Options`; Droid build NOT run (no Android workload) — reviewed all construction sites |
| 5 | Update knowledge-base | done | client-dns-modes (4 modes, lifecycle, interface, caveats), android-client, exit-node-domain-routing inert reasons, index, log |

**Changed areas:**
- IdNet.Core: `MeshNode.Options.SteerDns`.
- IdNet.Client.Core: `ClientDnsMode`, `Engine` DNS matrix/pinning/status, doc comments in `RoutingSettings`/`RoutingEndpoints`, web UI sources + bundle.
- IdNet.Client.Droid: settings, main-screen checkbox, VPN service options.
- tests/IdNet.Tests and the UI vitest suite.
- knowledge-base.

**Verification:**
- `dotnet build IdNet.slnx`: 0 warnings / 0 errors.
- `dotnet test tests/IdNet.Tests`: 1011/1013. The 2 failures are the same tests that failed in the pre-run baseline: `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape` reads this host's real stats.json, and `EmbeddedExitNodeTests.Up_Path_Registers_The_Gateway_Advertises_The_Dns_Capability_And_Probes_NAT`.
- UI `npm test`: 130/130; `npm run build` + lint clean.

**Manual checks remaining:**
- Per platform (Linux/macOS/Windows) with `system`:
  - system DNS config byte-identical to disconnected for the whole session;
  - name resolution works through the OS resolvers (systemd-resolved / mDNSResponder stubs; a Windows WAN resolver via the exit node's NAT).
- Android:
  - build the Droid project (no workload on the implementing machine);
  - on device, unchecking "DNS through the exit node" leaves `DnsSteered` at 0 and lookups work.
- Live browser check of the DNS card 4th item, the hidden provider box and the `dns: system DNS (not forwarded)` line.
- No engine-level test proves the Engine passes `SteerDns: false` into its MeshNode (no seam onto `MeshNode.Options`). The core flag is covered by task 1, and the Engine side is a single line.
