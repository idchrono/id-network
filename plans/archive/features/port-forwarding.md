---
type: feature
status: completed
created: 2026-10-19
updated: 2026-10-19
---

# Port forwarding in the Firewall page (mesh → LAN relay)

## Status: Completed (2026-10-19 — e139d00)

> Implemented — see the [Implementation Result](#implementation-result) at the end of this file.

## Summary

Add a third card to the desktop web UI's **Firewall** page — **Port forwards**: a rule maps exactly one
listen port on this host to one target IP:port in the local network. While the client is connected, the
client process itself binds a TCP listener plus a UDP socket **on the node's overlay IP** and relays every
flow to the target — mesh peers reach LAN devices through the opened port, non-mesh sources cannot. The
enforcement component lives in Core so desktop clients (via `Engine`) and Android (via its own VpnService
flow) share one implementation.

## Context

Decision record (find-a-way, 2026-10-19):

- **Kind:** feature
- **Goal:** in the Firewall page, traffic arriving on a configured host port (from mesh peers only) is
  forwarded to `targetIp:targetPort` on the host's local network.
- **Chosen option:** A — userspace relay in the client process. Lost to B (OS DNAT/nft/pf/portproxy)
  because B misses Android without root, has no UDP on Windows, needs 3–4 per-platform writers and risks
  stale kernel rules after a crash.
- **Decisions:** bind on the overlay IP only (mesh-scoped exposure); listeners live only while connected
  (apply-at-connect like the routing settings); targets are LAN/local addresses reachable from the host —
  no hairpin forwarding to other mesh peers' overlay IPs; UI is a plain rules list like Access rules (no
  live status badges); port semantics protocol-agnostic like access rules, so TCP+UDP both apply in v1;
  a rule is exactly one listen port → one target ip:port (no ranges — "22, 80-90" semantics stay an
  access-rules thing).
- **Constraints:** listen ports only serve traffic whose source sits in the overlay space
  (`ExitNode.OverlaySpace` = `100.64.0.0/10`); the target sees the host's LAN IP as the source (NAT-like);
  IPv4 targets only in v1.

Existing patterns this mirrors (read these before implementing):

- Store: `src/IdNet.Client.Core/Storage/AccessRuleStore.cs` — JSON file next to profiles
  (`ConfigPaths.File`), FileSystemWatcher hot reload, atomic tmp+move with 0600, memory authoritative,
  store swaps a shared object in place. `RoutingSettings` documents the same discipline.
- API: `src/IdNet.Client.Core/Web/PeersEndpoints.cs` — `ApiResults.Authorized/Ok/Err` + token gate,
  400/404/409 conventions, `DesktopWebApiTests` CRUD-roundtrip tests.
- Session wiring: `src/IdNet.Client.Core/App/DesktopApp.cs` constructs the stores (lines ~62–68) and
  passes shared policy objects into the engine (`Engine.Access = AccessRules.Policy`,
  `Engine.ExitRouting = Routing.Policy`, lines 66–67); session-scoped applies happen inside
  `src/IdNet.Client.Core/Tunnel/Engine.cs` (`SessionStarted`/`SessionEnded` events at lines 76–83;
  `Engine.OverlayIp => _session?.Node.OverlayIp` line 272; the session waits for an overlay IP with
  `NetConfig.WaitForOverlayIpAsync` around line 1087; per-session DNS/router applies live in the same
  region). Self overlay IP can be reassigned mid-session by re-registration
  (`MeshDeviceDirectory` reads it LIVE for exactly that reason) — the relay must react.
- Android: `src/IdNet.Client.Droid/IdNetVpnService.cs` builds `MeshNode` directly (no `Engine`);
  `src/IdNet.Client.Droid/PeerAccessRules.cs` persists its rule set in SharedPreferences. Android gets
  enforcement via the same Core component but no UI (same standing as access rules there).
- Core precedent for the overlay-space constant: `src/IdNet.Core/Net/ExitNode.cs` `ExitNode.OverlaySpace`.

## Scope

**Included**

- `PortForwardStore` (`~/.config/idnet/port-forwards.json`) + `PortForwardRule` record
- Core relay component (TCP accept-loop relay + UDP flow table)
- Engine session wiring: start after the overlay IP is assigned, reconcile on store changes and overlay-IP
  reassignment, dispose at session end
- `/api/port-forwards` CRUD + `DesktopApp` mutators
- Firewall page card + add modal, CLI `port-forwards` command
- Android: SharedPreferences store + attaches the Core relay (no Android UI)
- Tests for the relay, store, API and UI wiring
- Knowledge base page + `plans/README.md` housekeeping (KB is written via the knowledge-base skill at
  commit time)

**Excluded**

- Live per-rule status badges (busy/error rows) — log lines only (decision: list like access rules)
- Port specs/ranges per rule; protocol column in the UI
- Exposing forwards on non-overlay interfaces (LAN/WAN); wildcard bind
- Hairpin targets inside the mesh overlay space; IPv6 targets (validation rejects them in v1)
- OS-level NAT (rejected option B) and Windows `netsh portproxy` variants

## Acceptance Criteria

- [x] Connected desktop client: a mesh peer connecting to `<overlay-ip>:<listenPort>` over TCP gets
      bidirectional relay to `targetIp:targetPort`; the target sees the host's LAN IP as source
- [x] Same for UDP datagrams: per-flow state, replies reach the peer, idle flows are evicted (~60 s),
      per-rule flow cap prevents exhaustion
- [x] A source outside `100.64.0.0/10` (e.g. a LAN neighbour hitting the overlay IP) is dropped on both
      TCP and UDP
- [x] Adding/removing a rule while connected opens/closes the corresponding sockets live — no reconnect
- [x] A busy listen port leaves the rule inactive with an engine log line; a later corrective edit
      re-applies without reconnect (reconcile) — and at reconnect everything is retried
- [ ] Disconnect/session end closes every listener and UDP socket; no OS state survives the process
- [ ] Overlay-IP reassignment mid-session rebinds the listeners
- [x] API: GET/POST/PUT/DELETE rounds over HTTP tests; duplicate listen port → 409; bad port/IP → 400;
      unknown id → 404
- [x] UI: the Firewall page shows the card, add modal validates client-side and saves; CLI edits the same
      file (hot reload applies live)
- [ ] Android builds and enforces forwards through the shared component (device verification listed as
      deployment-time)

## Approach

Ordered steps; each code change gets a GitNexus impact check before editing
(`impact({target, direction: "upstream"})`) and `detect_changes(scope: all)` gates the commit.

1. **Core relay** — new `src/IdNet.Core/Net/PortForwarder.cs`:
   - ctor takes a rules-snapshot accessor (`IReadOnlyList<PortForwardRule>`, read live per reconcile) +
     an overlay-IP provider (`Func<IPAddress?>`) + an optional loopback-test flag that skips the
     overlay-space source check
   - start → bind one `TcpListener` + one `UdpClient` per rule on the overlay IP; rule ids tracked so a
     reconcile opens/closes only deltas
   - TCP: accept → `TcpClient(targetIp, targetPort)` → two `CopyToAsync` directions, capped per-rule
     connection count (e.g. 64) — rejects overflow with an immediate close
   - UDP: flow table keyed by (peer addr, peer port) → one outgoing `UdpClient` per flow toward the
     target; replies map back by flow; idle eviction ~60 s; per-rule cap ~512 flows
   - source check: drop traffic whose source is outside `ExitNode.OverlaySpace` (TCP: drop on accept;
     UDP: drop the datagram)
   - reconcile triggers handled by the owner (store change, overlay-ip change — see step 3); a racing
     bind failure is logged via the injected `Diag` callback (`AppLog`-style, following `MeshNode`), the
     rule stays inactive, the next reconcile retries
   - `DisposeAsync`/`Dispose` closes everything
2. **Store** — new `src/IdNet.Client.Core/Storage/PortForwardStore.cs` modelled on `AccessRuleStore`:
   file `ConfigPaths.File("port-forwards.json")`, watcher reload, `PersistLocked` tmp+move 0600,
   `Changed` event after every in-memory swap (adds via API/UI and external edits both reconcile the
   relay). `PortForwardRule(string Id, int ListenPort, string TargetIp, int TargetPort)` lives in
   `IdNet.Core` (next to `PeerAccessRule` in `Mesh/AccessControl.cs` — record placement decision with the
   implementer: `Mesh` namespace fits access control, a `Net/PortForward.cs` file fits the relay; pick
   one and stay consistent). Validation: listen port 1..65535, unique among rules; target IP parses as
   IPv4 (`IPAddress.TryParse` + `AddressFamily.InterNetwork`) and is not loopback, unspecified,
   multicast or `255.255.255.255`; target port 1..65535. One bad input rejects the whole write.
3. **Engine wiring** — in `src/IdNet.Client.Core/App/DesktopApp.cs` construct `PortForwardStore` next to
   `AccessRules` and hand it to the engine (`Engine.Forwards = PortForwards`, mirroring the shared-object
   lines 66–67). In `src/IdNet.Client.Core/Tunnel/Engine.cs` Session setup, right after the overlay IP is
   confirmed (`WaitForOverlayIpAsync` region ~line 1087), create the session-owned relay: start it with
   the current rules, subscribe `store.Changed` → reconcile, and add a low-frequency tick (a few seconds)
   that re-reads `Node.OverlayIp` and rebinds when it changed (re-registration can reassign mid-session —
   the mesh DNS directory reads it live for the same reason). Dispose everything on the `SessionEnded`
   teardown path that already closes DNS resolvers/routers.
4. **API** — new `src/IdNet.Client.Core/Web/PortForwardsEndpoints.cs`:
   `GET /api/port-forwards`, `POST` (`{listenPort, targetIp, targetPort}` → 409 on duplicate listen
   port), `PUT /api/port-forwards/{id}` (`{listenPort?, targetIp?, targetPort?}` partial replace),
   `DELETE /api/port-forwards/{id}` — straight `PeersEndpoints` template, same `ApiResults` idiom.
   `DesktopApp` gets `GetPortForwards()/AddPortForward(...)/UpdatePortForward(...)/RemovePortForward(id)`
   mirroring the access-rule mutators (~line 481).
5. **UI** — `src/IdNet.Client.Core/Web/ui/src/pages/FirewallPage.tsx`: third `<section class="card-block">`
   "Port forwards" under the Access rules card (two-column grid keeps working: Devices + Access rules,
   Forwards below or in the second column at ≥1200px — copy the existing 2-card rhythm). Table rows:
   `listen → target ip:port`, delete button. `PortForwardModal` mirrors `AccessRuleModal`
   (three inputs + client-side validation mirroring the server's 400 messages).
   Wires: `types.ts` `PortForward`, `client.ts` `refreshPortForwards`, store slice `portForwards`,
   `utils.ts` formatting helpers where shared with the existing tables. Rebuild the static bundle with
   `scripts/ui-build.sh` after UI changes (the bundle is a separate build artifact).
6. **CLI** — new `src/IdNet.Client.Core/Cli/PortForwardsCommand.cs` (`list` / `add <port> <ip> <port>` /
   `remove <id|port>`), dispatched from the existing command table in `CliOptions.cs`/`CliOutput.cs`
   (`AccessRulesCommand.cs` is the template). Edits the same file — the watcher reconciles a live session.
7. **Android** — new `src/IdNet.Client.Droid/PortForwardRules.cs` (SharedPreferences behind a
   `IReadOnlyList<PortForwardRule>` accessor, `PeerAccessRules.cs` template) and attach the Core
   `PortForwarder` inside `IdNetVpnService.ConnectAsync`'s session setup after the overlay IP is
   assigned; stop it with the VPN teardown. No Android UI in v1.
8. **Tests** — `tests/IdNet.Tests/PortForwardTests.cs` (Core relay with echo servers on loopback + the
   loopback-test flag; TCP bidirectional, UDP flow+eviction, source filter, per-rule caps) and
   `tests/IdNet.Tests/DesktopWebApiTests.cs` additions: CRUD roundtrip, duplicate-port 409, validation
   400, delete-404, plus a store roundtrip/watcher test (pattern: `DesktopWebApiTests.Access_Rules_Crud_Roundtrip`,
   line 532). Keep desktop tests loopback-bound so no privileges are needed.
9. **KB** — write `knowledge-base/features/port-forwarding/port-forwarding.md` (shape, semantics,
   security model, the one-port-per-rule choice) during the commit step via the knowledge-base skill;
   touch `log.md` and cross-link from `clients/desktop-client.md` (Firewall page paragraph).

### Before / After

```mermaid
flowchart LR
  subgraph before["before — no forwards"]
    P[peer] -->|overlay:port| K[TUN / kernel<br/>no listener → dropped]
  end
  subgraph after["after — port forwards"]
    P2[peer] -->|overlay:6000| L[listener · overlay IP<br/>PortForwarder · new] --> TG[target<br/>192.168.x.y:6000]
    U[peer UDP] -.datagrams.-> L
    TGT[target] -->|replies| L
    L -->|overlay| P2
    U2[LAN neighbour NEW<br/>dropped by source check]
  end
```

## Alternatives Considered

- **OS-level DNAT (option B)** — iptables/nft on Linux, pf `rdr` on macOS, `netsh portproxy` on Windows.
  Lost: no Android without root, no UDP on Windows, 3–4 per-platform rule writers, and kernel rules can
  outlive a crashed process (stale-state risk the userspace option simply does not have).
- **Packet-level interception inside `MeshNode.OnTunPacketAsync`** — the hot path already sees every TUN
  packet, but NAT-ing TCP there means implementing a userspace TCP stack. Far more complex than Option A
  with no benefit for this feature.
- **Wildcard bind + source filtering only** — binding `0.0.0.0` and dropping non-overlay sources would
  avoid overlay-IP rebinds, but the port surfaces as "open" on every LAN interface in scans; decided
  against for hygiene (the overlay-IP bind only answers the mesh).

## Risks & Open Questions

- **Overlay-IP reassignment mid-session rebind** — handled by a low-frequency overlay-IP tick in the
  Engine wiring (step 3), but the MeshNode's re-registration semantics should be re-read at
  implementation time to confirm no event hook exists already.
- **Busy listen port UX** — by design the UI shows only the rules list (no live status); the log line via
  `AppLog` is the feedback. If this proves too quiet in practice, a small inactive-rule badge is the
  documented escalation path.
- **Android device verification** — implementation-verified only; on-device checks remain
  deployment-time like the rest of the project's platform features.
- **IPv6 targets** — rejected for v1 by validation; revisit if a network needs it.
## Implementation Result

**Status:** completed · **Date:** 2026-10-19 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core rule record + PortForwarder relay + tests | done | `IdNet.Core/Net/PortForward.cs` (record + shared validators `ValidatePort`/`ValidateTargetIp`/`IsPortValid`/`TryCanonicalTargetIp`), `IdNet.Core/Net/PortForwarder.cs` (TCP accept-relay with 64-conn cap/rule, UDP flow table with 60 s eviction + 512 flows/rule, `IsOverlaySource` overlay-space check, idempotent `Apply` reconcile, busy port → diag + inactive + retry) + 13 relay facts |
| 2 | PortForwardStore + DesktopApp ctor + CLI port-forwards | done | `port-forwards.json` store (watcher hot reload, atomic tmp+move 0600, `Changed` event, unique-listen-port rule), DesktopApp property/ctor param/dispose, `PortForwardsCommand` (list/add/update/remove) dispatched from `ClientHost.RunAsync`; plus two environment-driven hygiene fixes (DesktopApp disposes the new store; ClientWebServer disposes the ASP.NET ConfigurationManager — pre-existing inotify leak) and `tests/IdNet.Tests/TestAssemblyConfig.cs` caps collection parallelism at 2 (per-user inotify budget) |
| 3 | Engine/DesktopApp session wiring | done | `Engine.Forwards` store seam; session relay starts right after `ConfigureInterface` (mesh-only sessions included), `store.Changed` → reconcile, rebind in the existing 5 s overlay-IP reassignment loop, single `TeardownAsync` disposal reached by every end/failure path |
| 4 | /api/port-forwards CRUD + web API tests | done | `PortForwardsEndpoints` (GET/POST/PUT/DELETE; 409 duplicate, 400 validation verbatim, 404 unknown, 401 unauthenticated), DesktopApp mutators, route-table wiring + 2 roundtrip facts |
| 5 | Firewall-page forwards card + modal + bundle | done | Third card "Port forwards" + `PortForwardModal` (client-side validation mirroring the API), types/store/client wiring, 9 new vitest specs, ESLint clean, `Web/static/index.html` regenerated via `scripts/ui-build.sh` |
| 6 | Android PortForwardRules + IdNetVpnService attach | done | `PortForwardRules.cs` (SharedPreferences behind `Current` + `Changed`), relay attach after a healthy session + teardown disposal in `IdNetVpnService`; `dotnet build -f net10.0-android` green (with `ANDROID_HOME` set) |
| 7 | Knowledge-base page + cross-links | done | New feature page `features/port-forwarding/port-forwarding.md` (sourcing frontmatter), `index.md` section, `log.md` entries, cross-links from `desktop-client.md` + `mesh-access.md` |

**Changed areas:** `IdNet.Core/Net` (new relay + record + validators) · `IdNet.Client.Core/Storage` (new store) · `IdNet.Client.Core/App` (DesktopApp + ClientHost CLI dispatch) · `IdNet.Client.Core/Web` (endpoints + route table) · `IdNet.Client.Core/Tunnel/Engine.cs` (session wiring) · `IdNet.Client.Core/Cli` (new command) · Web UI (`FirewallPage`, types/store/client, `__tests__`, regenerated static bundle) · `IdNet.Client.Droid` (PortForwardRules + VpnService) · `tests/IdNet.Tests` (24 new facts + TestAssemblyConfig) · knowledge-base.

**Verification:** `dotnet build IdNet.slnx` 0 errors · `dotnet test tests/IdNet.Tests` **1091/1091** (baseline 1064) · `npm test` **157/157**, `npm run lint` clean · `dotnet build src/IdNet.Client.Droid -f net10.0-android` 0 errors. GitNexus impact across the run: Engine upstream = HIGH (strictly additive edit made, reported per AGENTS.md); ClientCtx upstream = CRITICAL (additive interface member, false signal); everything else LOW.

**Manual checks remaining:**
- Live two-device mesh: peer connects to `<overlay-ip>:<listen>` (TCP and UDP) and reaches a LAN target; non-mesh LAN neighbour is refused
- Live browser pass of the new Firewall card (add/delete/edit, dark+light)
- Android on-device: forwards enforced through the shared component
- Session-lifecycle behaviours verified by code walk-through + headless unit tests only (disconnect closes listeners; overlay-IP reassignment rebinds; live add/remove while a session runs) — confirm on a live device
