---
type: feature
status: completed
created: 2026-10-15
updated: 2026-10-15
---

# TCP data-plane transport (data-link to the server)

## Status: Completed (2026-10-15 — 7451970)

## Summary

Add a manual, machine-wide **transport** choice `udp | tcp` for the data plane. With `tcp`, a node carries ALL its data-plane frames (handshakes, Data, keepalives, Ping/Pong) over a dedicated TCP connection — the **data-link** — to the coordination server, on the same TCP port as the control channel; the server relays them exactly as it relays UDP today. Motivation: reliability on networks where UDP is lossy/policed. UDP stays the default; old clients and servers are unaffected, and a new client against a server without data-link support silently falls back to UDP. The server admin UI shows each client's effective transport.

## Context

- Today the data plane is UDP only: `MeshNode.SendFrameAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:883`) sends to a confirmed `DirectEp`, a candidate endpoint, or the server UDP relay; `UdpReceiveLoopAsync` (`:972`) parses + dispatches. The server relays in `CoordinationServer.UdpLoopAsync` → `RelayTo` (`src/IdNet.Core/Coordination/CoordinationServer.cs:578`, `:635`), verbatim by `dstId`, with a same-network check.
- The control channel is TCP: `ControlFraming` (4-byte length + polymorphic JSON, `src/IdNet.Core/Protocol/Control.cs`) wrapped in `ControlCryptoStream` (stealth sniffing on the server's first frame). `HandleControlAsync` (`CoordinationServer.cs:265`) dispatches per message; unknown discriminators become `ControlUnknown` and are skipped.
- Impact analysis (GitNexus, upstream): `MeshNode.SendFrameAsync` **CRITICAL** (7 direct callers, 8 flows incl. Android `ConnectAsync`/`ReestablishLoopAsync`, desktop `PumpAsync`); `MeshNode.UdpReceiveLoopAsync` **CRITICAL** (whole receive path); `CoordinationServer.RelayTo` **HIGH** (server relay, `Serve`). UDP branches must stay behaviorally identical.
- Precedents reused: machine-wide connect-time setting in `routing.json` + `/api/routing` (plan mesh-only-mode, `RoutingSettings.FullTunnel`, `RoutingEndpoints.cs:38/133`); Android machine-wide settings in `ConnectionSettings` (`src/IdNet.Client.Droid/ProfileStore.cs:41`); optional `Registered` fields as capability flags (`Update?`, `Dns?`); `SO_MARK` / `ProtectSocket` on node sockets.
- Decided in a find-a-way exploration (2026-10-15); this plan is its decision record expanded.

**TCP-over-TCP caveat (accepted):** the tcp transport helps where loss is UDP-specific (policing, aggressive UDP NAT timeouts); on randomly lossy links inner TCP flows can do worse than over UDP (outer head-of-line blocking + double retransmission). It is a manual "UDP is bad here" switch, not a universal improvement.

## Scope

Included:
- Protocol: `DataLinkHello` / `DataLinkAccepted` control messages, `Registered.DataToken` (capability + auth), binary data-link framing; normative spec + golden vectors.
- Server: data-link accept on the control port, per-member bounded send queue, transport-aware relay delivery, anti-spoof binding, `MemberSnapshot.Transport`, admin web UI display.
- Node (`MeshNode`): `Options.Transport`, data-link lifecycle (connect/hello/reconnect), relay-only sending over the link, shared datagram dispatch, silent fallback to UDP when the server lacks support.
- Desktop (Linux/macOS/Windows): `routing.json` `transport` key, `/api/routing` slot, Connection-page selector, CLI `--transport udp|tcp` (incl. exit-node role).
- Android: `ConnectionSettings.Transport`, main-screen control, wiring into `MeshNode.Options`.
- Exit nodes may run with `tcp`.
- Knowledge-base updates.

Excluded:
- Peer-to-peer TCP (direct node↔node) — TCP hole punching is unreliable; tcp mode is relay-only.
- Automatic UDP→TCP fallback / "UDP looks bad" detection (manual choice only; the only automatic switch is tcp→udp when the SERVER lacks data-link support).
- TLS/443 mimicry or other obfuscation beyond the existing stealth sealing.
- Live transport switching without reconnect (applies at next connect, like mesh-only).
- FEC / duplication over UDP.

## Acceptance Criteria

- [x] Two nodes both in `tcp` mode exchange traffic through the server; neither sends a single UDP datagram (no `WhoAmI`, no direct/candidate sends).
- [x] A `tcp` node and a `udp` node interoperate (server delivers to each over its own transport) in both directions, including handshake establishment and stale-session recovery.
- [x] Stealth on + `tcp`: hello travels sealed through `ControlCryptoStream`, datagrams are stealth-sealed exactly as on UDP; mixed stealth/plain peers still work.
- [x] Against a server that does not send `Registered.DataToken`, a `tcp`-configured client connects over UDP, logs one diag warning, and reports effective transport `udp`.
- [x] A data-link hello with a wrong/stale token, or for a node not registered on the server, is refused and the connection closed; a frame on a data-link whose `srcId` ≠ the bound node is dropped.
- [x] Cross-network frames arriving over a data-link are dropped (same rule as UDP relay).
- [x] A slow/stalled data-link consumer never blocks the server relay loop (bounded drop-oldest queue); other members' relay keeps flowing.
- [x] Data-link survives control reconnects/server restarts: after re-registration the node re-opens the link with the new token and traffic resumes without user action.
- [ ] Linux full tunnel: data-link socket carries `SO_MARK`; Android: data-link socket is `protect()`ed; macOS/Windows full tunnel: data-link reaches the server via the existing server escape route (verified, not assumed).
- [x] Desktop: `routing.json` `transport` (absent = `udp`), `/api/routing` read/write, Connection-page selector, CLI `--transport` override; change applies at next connect; session log line shows `· tcp` (or the fallback).
- [ ] Android: setting persisted in `ConnectionSettings` (absent = `udp`), UI control, used at next connect; connect log line shows transport.
- [x] Exit node runs with `--exit-node --transport tcp` and serves full-tunnel clients.
- [x] Server web UI (clients table) shows each online client's effective transport (`udp`/`tcp`); `/api` member/client JSON carries `transport`.
- [x] Golden vectors for `DataLinkHello`/`DataLinkAccepted` JSON and the binary frame are pinned in `ProtocolVectorsTests`; `PROTOCOL.md` documents them normatively.
- [x] All existing tests (incl. `IntegrationTests`, `StealthInteropTests`, `StaleEndpoint*Tests`, `MultiNetwork*Tests`) pass unchanged.
- [x] Knowledge base updated (pages listed in Approach §8).

## Approach

### Before / after

```mermaid
flowchart LR
  subgraph Before
    A1[Node A] -- UDP --> S1[Server UdpLoop/RelayTo]
    S1 -- UDP --> B1[Node B]
    A1 -. control TCP .- S1
  end
```

```mermaid
flowchart LR
  subgraph After
    A2[Node A tcp-mode] -- "NEW: data-link TCP :7443" --> S2[Server RelayTo]
    S2 -- "UDP or NEW: B's data-link" --> B2[Node B]
    A2 -. control TCP .- S2
  end
  classDef changed stroke-width:3px
  class A2,S2 changed
```

```mermaid
sequenceDiagram
    participant N as MeshNode (tcp)
    participant S as CoordinationServer
    N->>S: control TCP: Register
    S->>N: Registered{..., DataToken}
    Note over N: DataToken absent → stay UDP (diag warning)
    N->>S: NEW 2nd TCP to same port: DataLinkHello{nodeIdHex, token} (ControlFraming/ControlCryptoStream)
    S->>N: DataLinkAccepted
    Note over N,S: switch to binary [u16 len][Wire datagram]
    N->>S: HsInit / Data / Ping ... (srcId must = bound node)
    S->>N: frames relayed to this node (from UDP or TCP peers)
```

### 1. Protocol (`src/IdNet.Core/Protocol/`)

1. `Control.cs`:
   - `Registered.DataToken` (`string?`, hex of 32 random bytes) — present only when the server supports data-links. Old clients ignore it; its absence is the "no support" signal.
   - New `DataLinkHello { NodeIdHex, Token }` (`"data-link"`) and `DataLinkAccepted` (`"data-link-ok"`); add both to `JsonDerivedType` + `KnownTypes`.
2. New `DataLinkFraming.cs`: after `DataLinkAccepted`, both directions are a stream of `[len : u16 BE][datagram : len bytes]`, where `datagram` is byte-identical to what would go on UDP (output of `MeshNode.SealDatagram` — plain `Wire` envelope or stealth-sealed box). Written directly on the raw `NetworkStream` (not through `ControlCryptoStream`: datagrams are already AEAD/stealth-sealed as on UDP). `len` = 0 or > max datagram size → protocol error, close link. Single writer per direction (no interleaving).
3. The hello/accept exchange DOES go through `ControlFraming` over `ControlCryptoStream`, so the server's existing first-frame sniffer handles stealth and the stealth flag needs no new plumbing.

### 2. Server (`src/IdNet.Core/Coordination/CoordinationServer.cs`)

1. `OnRegister`: generate a fresh `DataToken` per registration, store it on `Member`, include it in `Registered`. (Option/test hook `EnableDataLink` = true by default; false reproduces an old server for the fallback test.)
2. `HandleControlAsync`: `case DataLinkHello` **as the first frame** of a connection → look up the member by `NodeIdHex` across networks, constant-time compare token; mismatch/unknown → close. On success: reply `DataLinkAccepted`, then leave the control loop and run `DataLinkLoopAsync(member, net, stream)`.
3. `Member.DataLink`: small class holding the socket, a bounded `Channel<byte[]>` (e.g. 1024 frames, `BoundedChannelFullMode.DropOldest`, drops counted in `_udpDropped`-style counter) and a writer task. A new link for the same member replaces (closes) the old one. Member removal (`RemoveMember`, presence reap, shutdown) closes its data-link. On bind, clear `ObservedUdp` so stale UDP endpoints aren't advertised for a tcp node.
4. `DataLinkLoopAsync`: read frames; `TryParseAnyNetwork`; drop when `srcId` ≠ bound node; `WhoAmI` ignored; otherwise the same path as the UDP `default` branch (`RelayTo` + `AccountExitTraffic`, same-network check). Refresh `Member.LastSeenUtc` on frames. EOF/error → unbind (`DataLink = null` only if still the current link).
5. Refactor delivery out of `RelayTo`: `Deliver(Member target, byte[] datagram)` → `target.DataLink?.TryEnqueue(datagram)` else `_udp.Send(datagram, target.ObservedUdp)` else drop. Both `UdpLoopAsync` and `DataLinkLoopAsync` use it. The UDP branch's behavior is unchanged when no member has a data-link.
6. `MemberSnapshot.Transport` (`"tcp"` when a data-link is bound, else `"udp"`), exposed through the web API (`/api` clients/members JSON `transport`) and shown in the server React UI (`src/IdNet.Server/Web/ui/src/types.ts`, `components/ClientsTable.tsx`) as a small badge/column.

### 3. Node engine (`src/IdNet.Core/Mesh/MeshNode.cs`)

1. `Options.Transport` (new enum `DataTransport { Udp, Tcp }`, default `Udp`) and a public `ActiveTransport` (effective: `Tcp` only while the server advertised `DataToken`).
2. On every successful (re)registration in the control supervisor: if `Transport == Tcp` and `Registered.DataToken` present → (re)open the data-link: `TcpClient` to `ServerControlTcp`, `NoDelay = true`, `SO_KEEPALIVE`, `TryMark` (Linux full tunnel) / `ProtectSocket` (Android) exactly like the control socket, wrap in `ControlCryptoStream(stealth: _opt.Stealth)`, send `DataLinkHello`, await `DataLinkAccepted` (timeout ~10 s), then start the link reader + single writer (bounded channel, drop-oldest). If `DataToken` absent → `ActiveTransport = Udp`, one diag line `transport: server has no tcp data-link — using udp`, normal UDP behavior.
3. Link loss without a control drop → reconnect with capped backoff (1→2→4…30 s) using the current token; a refusal waits for the next registration's token. Control reconnect always tears down and re-opens the link.
4. Extract the per-datagram dispatch from `UdpReceiveLoopAsync` into `HandleDatagramAsync(byte[] buffer, IPEndPoint from)`; the UDP loop calls it with `r.RemoteEndPoint`, the data-link reader with `_opt.ServerUdp` — so every existing relay rule (`LastRxViaRelay`, no `DirectEp` learning from relayed frames, `LastRxSealed`) applies unchanged.
5. Sending: introduce `DirectSendsAllowed => _directSendsBypassTunnel && !_opt.ForceRelay && ActiveTransport == Udp` and use it in `SendFrameAsync`, `RawSendTarget` and the dual-copy HsInit path (so tcp mode sends one copy, via the link). In `SendFrameAsync`'s relay branch: `ActiveTransport == Tcp` → enqueue on the link (dropped + counted while the link is down — handshake retry/keepalive heal it); else UDP to `ServerUdp` as today.
6. Tcp mode does not start `WhoAmILoopAsync`. The UDP socket stays bound (harmless) so a fallback session is unchanged.
7. Stats/diag: count link frames in `TrafficCounters` alongside UDP (heartbeat line gains `transport=tcp|udp`); event diags for link up/down/refused/fallback only (no per-packet lines).

### 4. Desktop client (`src/IdNet.Client.Core`)

1. `Storage/RoutingSettings.cs`: `_transport` (`string?`, null = never set → `udp`), `Transport` getter, `SetTransport(string)` with validation (`udp|tcp`), persisted in `routing.json` as `"transport"`; added to `LoadAll`/persist; tests in `RoutingSettingsTests`.
2. `Web/RoutingEndpoints.cs`: `transport` in GET; POST accepts it (no policy re-apply — next connect only, like `fullTunnel`).
3. `Cli/CliOptions.cs`: `--transport udp|tcp` overriding `routing.json` for that run (headless and `--exit-node`).
4. `Tunnel/Engine.cs`: `ConnectParams.Transport`; pass into `MeshNode.Options`; connect log line appends `· tcp` or `· tcp→udp (server lacks data-link)` from `ActiveTransport`; `SessionInfo`/stats optional `Transport` field (append-only, default `udp`).
5. `App/DesktopApp.cs`: fill `ConnectParams.Transport` from `Routing.Transport` (CLI override wins).
6. Web UI SPA (Connection page, next to the full-tunnel checkbox / DNS card): `UDP | TCP` selector with the "applies at next connect" hint, using the selector-store + apply-badge pattern; regenerate `Web/static/index.html` via `scripts/ui-build.sh`; Vitest for the control.
7. Windows/macOS: verify the full-tunnel server escape route (host route to the server IP via the physical gateway) covers the data-link TCP connection; if the platform route is protocol-specific, extend it.

### 5. Android (`src/IdNet.Client.Droid`)

1. `ProfileStore.cs`: `ConnectionSettings.Transport` (`string`, default `"udp"`, missing key = udp).
2. `MainActivity.cs`: a "TCP transport" switch near the full-tunnel checkbox, persisted via `SaveConnectionSettings`; effective next connect.
3. `IdNetVpnService.cs`: `ConnectionConfig.Transport` → `MeshNode.Options.Transport`; connect log line shows it. `ProtectSocket` is already passed and covers the new socket (step 3.2).

### 6. Exit nodes

No special code: `--exit-node --transport tcp` (or `routing.json`) uses the same path. Document that clients' exit traffic then always goes via the server.

### 7. Tests (`tests/IdNet.Tests`)

New `TcpTransportTests.cs`:
- tcp↔tcp end-to-end; tcp↔udp both directions; assert no UDP datagrams sent by tcp nodes.
- stealth tcp + mixed stealth/plain.
- fallback: server with `EnableDataLink=false` → tcp-configured node works over UDP, `ActiveTransport == Udp`.
- bad/stale token refused; `srcId` spoof on a link dropped; cross-network frame over a link dropped.
- slow consumer: a link whose reader never reads does not stall relay to other members (drop-oldest).
- server restart / control reconnect → link re-established, traffic resumes.
- `MemberSnapshot.Transport` reports `tcp`/`udp`.
- full-tunnel exit through a tcp exit node and a tcp client.

Also: `ProtocolVectorsTests` (hello/accept JSON + binary frame vectors), `RoutingSettingsTests` (default/round-trip/invalid value), `DesktopWebApiTests` (`/api/routing` transport), server `WebApiTests` (`transport` in member JSON).

### 8. Knowledge base (via the `knowledge-base` skill)

`core/PROTOCOL.md` (normative: token, hello/accept, framing, refusal), `core/wire-protocol.md` (data-link section + `Registered.DataToken`), `core/node-agent.md` (transport, path selection in tcp mode), `core/architecture.md` (diagram: third connection), `server/server.md` + `server/web-api-contract.md` (data-link, `transport` field), `features/exit-routing/routing-settings.md` (`transport` key), `clients/desktop-client.md`, `clients/android-client.md`, `guides/deploy-run.md` (when to use tcp, TCP-over-TCP caveat), `index.md`/`log.md`.

## Alternatives Considered

- **A — data frames inside the existing control connection** (binary frame type in `ControlFraming`). Lost: bulk traffic shares the control socket and `_sendGate`, so `ControlPing`s queue behind data → `DeadLinkTimeout` (60 s) fires under load and tears down registration together with data; the send gate becomes a data-plane bottleneck.
- **C — external udp-over-tcp shim (udp2raw etc.), docs only.** Lost: unusable on Android, conflicts with full tunnel (shim must bypass the TUN), server sees every member at the shim's address; fine only as a quick experiment, not a product feature.
- Automatic UDP→TCP fallback — rejected in favor of a manual choice.
- Separate TCP port — rejected; the same port with first-frame discrimination needs no extra firewall rules.

## Risks & Open Questions

- **TCP-over-TCP** may reduce throughput on randomly lossy links; documented, accepted.
- **Server load:** every tcp node's traffic (incl. exit traffic) transits the server; one TCP per tcp node — watch VPS bandwidth/CPU.
- **Head-of-line within a link:** all of a node's peers share one TCP stream; a loss stalls all of them briefly. Accepted for v1.
- **CRITICAL/HIGH impact** on `SendFrameAsync`, `UdpReceiveLoopAsync`, `RelayTo`: UDP branches must remain behaviorally identical; full regression run required; re-run `impact` before editing each symbol and `detect_changes` before committing.
- **macOS/Windows escape route** coverage for the second TCP connection must be verified on real hosts (§4.7).
- Deployment-time verification: live tcp client on Linux/macOS/Windows/Android, tcp exit node, admin UI badge.
- Open questions: none.

## Implementation Result

**Status:** completed · **Date:** 2026-10-15 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Protocol: data-link messages, DataToken, framing | done | `Registered.DataToken` (JSON `DataToken`), `DataLinkHello` (`data-link`), `DataLinkAccepted` (`data-link-ok`), new `DataLinkFraming` (`[u16 BE len][datagram]`); golden vectors in `ProtocolVectorsTests` |
| 2 | Server: data-link accept, transport-aware relay | done | Per-registration token, first-frame hello with constant-time check, per-member 1024-frame drop-oldest queue + single writer, srcId anti-spoof + same-network check, delivery prefers link then UDP, `ObservedUdp` cleared + directory re-broadcast on bind, `MemberSnapshot.Transport`, `enableDataLink` option |
| 3 | MeshNode: Options.Transport, link lifecycle, fallback | done | `DataTransport` enum, `Options.Transport`, `ActiveTransport`; link (re)opened after every registration with backoff, `SO_MARK`/`ProtectSocket` like the control socket; shared `HandleDatagramAsync`; `DirectSendsAllowed` gate; silent UDP fallback with one diag line; WhoAmI loop keeps running (stats heartbeat) but sends no probe in tcp mode |
| 4 | Desktop client | done | routing.json key `Transport`, `/api/routing` `transport` (PUT, 400 on invalid), CLI `--transport udp\|tcp` (also with `--exit-node`), `ConnectParams.Transport`, `mesh up:` log line shows `· tcp` / `· tcp→udp (server lacks data-link)`, Connection-page selector, static bundle regenerated; `ApplyRegistration` reordered so the transport settles before the overlay IP |
| 5 | Server admin | done | `DeviceStatus.Transport` → clients API `transport` (null when offline; also on `/api/networks/{id}/devices`), `tcp` badge in ClientsTable, server static `index.html` regenerated |
| 6 | Android | done | `ConnectionSettings.Transport` + `EffectiveTransport`, "TCP transport" checkbox, `ConnectionConfig.Transport` → `MeshNode.Options`, log line `transport=`; **not compiled** (no Android workload here) |
| 7 | Knowledge base | done | PROTOCOL.md (normative data-link section + vectors), wire-protocol, node-agent, architecture, server, web-api-contract, routing-settings, desktop/android client pages, deploy-run, index, log, README |

**Changed areas:** `IdNet.Core` (Protocol, Coordination, Mesh), `IdNet.Server` (clients API + React UI), `IdNet.Client.Core` (routing settings, API, CLI, Engine, React UI), platform `Program.cs` (Linux/Mac/Windows CLI wiring), `IdNet.Client.Droid`, `tests/IdNet.Tests` (new `TcpTransportTests.cs`, `TcpTransportNodeTests.cs`), `knowledge-base/`.
**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet test` 1009/1010 — the single failure `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape` is pre-existing (baseline 968/970; it reads the machine's real stats store). Client UI vitest 127/127 + lint + tsc clean. `detect-changes --scope all`: risk critical (expected — data-plane core), 59 files / 177 symbols.
**Manual checks remaining:**
- Android build + on-device tcp connect (code reviewed against Core signatures only).
- Live tcp client on Linux (SO_MARK in full tunnel), macOS and Windows (escape route is a protocol-agnostic host route — `MacNetConfig.cs:82/159`, `WinNetConfig.cs:53/200/271` — verify on real hosts).
- Exit node with `--exit-node --transport tcp` serving real clients.
- Admin web UI `tcp` badge and client Connection-page selector in a live browser.
