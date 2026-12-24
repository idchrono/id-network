---
type: Component
title: Node agent (MeshNode)
description: Core mesh engine (MeshNode) owning TUN, encrypted sessions, packet forwarding over the relay-first data plane (with the LAN-direct lane for same-subnet peers), control-heartbeat RTT and active exit-peer RTT probing.
tags: [core, engine, mesh]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-24T11:05:12Z }
sources:
  - id: spec-433
    resource: https://github.com/idchrono/id-network/issues/433
    title: 'Coordination: the presence reaper follows the wall clock and the server node never retries its join — monotonic liveness, retried join'
  - id: spec-431
    resource: https://github.com/idchrono/id-network/issues/431
    title: 'Mesh: a handshake responder never flushes the peer''s queued packets — flush after installing responder keys and after a racing enqueue'
  - id: spec-408
    resource: https://github.com/idchrono/id-network/issues/408
    title: 'Linux: LinuxTun.Dispose never wakes its blocked reader, so idnetN outlives the session — wake via eventfd + poll, join, then close'
  - id: tun-dispose-tests
    resource: tests/IdNet.Tests/LinuxTunDisposeTests.cs
    title: LinuxTunDisposeTests — Dispose wakes a parked reader and releases the device; cancellation wakes but leaves closing to Dispose; a hung-up device ends the reader; Dispose on the reader thread does not join itself
  - id: spec-379
    resource: https://github.com/idchrono/id-network/issues/379
    title: 'Client: a dead control link can stall recovery silently — bound the redial dial (10 s), size the unit''s stop timeout over TeardownGrace, journal redial failures'
  - id: spec-339
    resource: https://github.com/idchrono/id-network/issues/339
    title: 'Client web UI freezes and lies during tunnel reconnection — redial ceiling 300 s, the ReconnectAttempt announcement'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
  - id: spec-329
    resource: https://github.com/idchrono/id-network/issues/329
  - id: spec-321
    resource: https://github.com/idchrono/id-network/issues/321
    title: 'Whole-project review 2026-11-25: minor findings sweep — item 9: the outage cache (mesh-cache.json) is written once per snapshot or restore, not once per member'
  - id: spec-318
    resource: https://github.com/idchrono/id-network/issues/318
    title: 'Mesh liveness: keep one-way flows'' sessions, monotonic heartbeat clock, wakeable reconnect backoff'
  - id: spec-306
    resource: https://github.com/idchrono/id-network/issues/306
    title: 'Presence liveness cycles in the lab — the control heartbeat is unconditional per PingInterval (a received control frame is no liveness evidence toward the server); pinned by PresenceLivenessCycleTests'
  - id: spec-300
    resource: https://github.com/idchrono/id-network/issues/300
    title: 'Route trace in Diagnostics — MeshNode.ExplainRoute (the walk with a recorder, no side effects) and MeshNode.ArmFlowTap (one-shot flow tap on the outbound and inbound packet paths)'
  - id: route-trace-core
    resource: src/IdNet.Core/Mesh/RouteTrace.cs
    title: IRouteWalkRecorder, RouteWalkOutcome, RouteExplanation, RouteTraceRecorder (#300)
  - id: flow-tap
    resource: src/IdNet.Core/Mesh/FlowTap.cs
    title: IFlowTap, FlowTapResult, FlowTap — the one-shot observation of one flow (#300)
  - id: spec-294
    resource: https://github.com/idchrono/id-network/issues/294
    title: "Decompose MeshNode into single-responsibility collaborators behind the facade"
  - id: spec-244
    resource: https://github.com/idchrono/id-network/issues/244
    title: "Control supervisor: a throwing host handler on the link-loss path kills control-plane liveness"
  - id: spec-242
    resource: https://github.com/idchrono/id-network/issues/242
    title: "Presence reaper evicts a just-re-registered member (remove-by-id TOCTOU)"
  - id: spec-213
    resource: https://github.com/idchrono/id-network/issues/213
    title: "Server admission hardening: pre-auth rate limits (flood guard) and a server-approved gateway role (claim && approval, registration echo)"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: issue-190
    resource: https://github.com/idchrono/id-network/issues/190
    title: 'Live exit-node ping: ICMP RTT probe in MeshNode + a second hero tile next to the server ping'
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: tun-errno
    resource: src/IdNet.Core/Tun/Tun.cs
    title: LinuxTun.Describe — errno translation for /dev/net/tun open + TUNSETIFF failures (EPERM/EACCES → root/CAP_NET_ADMIN, ENOENT/ENODEV → sudo modprobe tun), plan manage-running-client #73
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: control-session
    resource: src/IdNet.Core/Protocol/ControlSession.cs
    title: client side of the Noise IK session (ConnectAsync, BeginRekey)
  - id: datagram-plane
    resource: src/IdNet.Core/Crypto/DatagramPlane.cs
    title: the node's rekeyable UDP and data-link planes
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: 'Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: MeshNode façade — ctor wiring (registration, directory frames, data-link and exit-probe edges, the datagram planes), the packet path, the public surface (incl. Options.RouteFor — the ONE ordered-table walk of PickExitPeer + RouteRefuse; PacketAppFor / KernelRouteFor flow hooks)
  - id: meshnode-context
    resource: src/IdNet.Core/Mesh/MeshNodeContext.cs
    title: MeshNodeContext — the shared state (Options, keys, TUN, UDP socket, counters, throttle), written by exactly one owner, read by ≥2 collaborators (#294)
  - id: peer-directory
    resource: src/IdNet.Core/Mesh/PeerDirectory.cs
    title: PeerDirectory (+ Peer) — per-peer link state, the overlay-IP index, the gateway anchor + preferred selection, the outage directory cache, the on-link prefix cache
  - id: egress-router
    resource: src/IdNet.Core/Mesh/EgressRouter.cs
    title: EgressRouter — the ONE egress routing walk (PickExitPeer / PickFlowExitPeer / RouteRefuse), the FragmentAffinity table and the local-egress sink; owns RefusedVerdictId
  - id: exit-prober
    resource: src/IdNet.Core/Mesh/ExitProber.cs
    title: ExitProber — the exit-peer ICMP RTT probe loop, stamp attribution and sample ring (plan #190)
  - id: datalink-pump
    resource: src/IdNet.Core/Mesh/DataLinkPump.cs
    title: DataLinkPump (+ DataLinkConn) — the live TCP data-link, its supervisor with capped backoff and the bounded drop-oldest send queue
  - id: control-plane-link
    resource: src/IdNet.Core/Mesh/ControlPlaneLink.cs
    title: 'ControlPlaneLink — the control-plane state machine: dial + Noise-IK register with the #250 plane rollback, supervisor (pings, dead-link detection, reconnect), rekey, the heartbeat RTT ring'
  - id: flow-key
    resource: src/IdNet.Core/Mesh/FlowKey.cs
    title: FlowKey — the IPv4 TCP/UDP 5-tuple handed to the host's app-gateway hook (parsed by IpV4.TryFlow)
  - id: fragment-affinity
    resource: src/IdNet.Core/Mesh/FragmentAffinity.cs
    title: FragmentAffinity — later fragments follow their first fragment's remembered verdict — node, local, refusal (1 024 entries, 5 s)
  - id: transport
    resource: src/IdNet.Core/Mesh/DataTransport.cs
    title: DataTransport { Udp, Tcp }
  - id: counters
    resource: src/IdNet.Core/Mesh/TrafficStats.cs
    title: traffic counters (UDP + link frames)
  - id: client-host-cli
    resource: src/IdNet.Client.Core/App/ClientHost.cs
    title: shared client program — command dispatch, the bare-start / deep-link gates and cleanup-routing's leftover verification (plan #71)
  - id: plan-lan-direct
    resource: https://github.com/idchrono/id-network/issues/178
    title: 'Data plane: LAN-direct — peers in the same subnet talk directly, bypassing the relay'
---

# Node agent (`MeshNode`)

Runs on every device in the mesh: owns the TUN interface, establishes encrypted sessions to peers, moves packets between the kernel stack and UDP, and sends every data-plane frame through the coordination server's relay — clients never talk to each other's addresses. Engine: `src/IdNet.Core/Mesh/MeshNode.cs` — a façade over single-responsibility collaborators since [#294](https://github.com/idchrono/id-network/issues/294) (see [Structure](#structure-plan-294)); on Linux and macOS driven by the shared client `Engine` (`src/IdNet.Client.Core/Tunnel/Engine.cs`, headless via `--config FILE`) inside **`idnet-client-linux`** / **`idnet-client-mac`**, and on Android by the `VpnService` (see [android-client.md](../clients/android-client.md)).

## Structure (plan #294)

`MeshNode.cs` is the façade: the ctor wiring (registration application, directory frames, the data-link and exit-probe edges, the two datagram planes), the TUN/UDP packet path, the public surface (events, status, test hooks — all unchanged by the decomposition) and the `Options` record. The engine state lives in collaborators that reference **only** the shared context plus their ctor seams — never each other, never back to the façade:

| file | owns |
|---|---|
| `MeshNodeContext.cs` | the shared state (`Options`, node keypair + hex, TUN, UDP socket, `TrafficCounters`, `DiagThrottle`, the disposed/transport/token flags) — each field written by exactly one owner, read by ≥2 collaborators |
| `PeerDirectory.cs` | `Peer` (per-peer link state), `_peers`/`_ipToNode`/gateways indexes, the gateway anchor + preferred selection, the outage `mesh-cache.json` read/write, the on-link prefix cache (`IsOnLink`/`IpInPrefix`), LAN-candidate sanitize + pin bookkeeping |
| `EgressRouter.cs` | the ONE egress routing walk (`PickExitPeer`/`PickFlowExitPeer` + `RouteRefuse`), the `FragmentAffinity` table, the live `LocalEgress` sink; owns `RefusedVerdictId` (the `MeshNode` const aliases it). Since #300 the walk takes an optional `IRouteWalkRecorder` (null on the packet path), and `Explain` runs it for the route trace |
| `RouteTrace.cs` · `FlowTap.cs` | #300 [route trace](../features/observability/route-trace.md) seams: the walk recorder and `RouteExplanation`; the one-shot `FlowTap` the façade holds in its single tap slot |
| `ExitProber.cs` | the exit-peer ICMP RTT probe loop — interval, stamp attribution, sample ring and `ExitRtt` snapshot (the façade keeps the target walk + the send edge) |
| `DataLinkPump.cs` | `DataLinkConn` (socket, raw stream, bounded drop-oldest send queue, single writer) and the pump: dial/hello/accept supervisor with capped backoff (`Start`/`Stop`/`Dispose`) |
| `ControlPlaneLink.cs` | the control-plane state machine: dial + Noise-IK register with the #250 plane capture/rollback (the connect bounded by `Options.ControlDialTimeout`, 10 s since #379), the supervisor (heartbeat pings, dead-link detection, reconnect with capped backoff — 1 s doubling to `LinkReconnectMaxBackoff`, 300 s since #339), session rekey, the heartbeat RTT ring; raises `LinkLost`/`LinkRestored`, the #339 `ReconnectAttempt` and the #379 `ReconnectFailed` under the #244 `SafeInvoke` contract — the façade re-fires them on the public events |

Two seams deliberately stay on the façade: the two datagram-plane fields (`_udpPlane`/`_linkPlane`) — `MeshNodeConnectLeakTests` reflects them by name to prove the #250 rollback — reached by ControlPlaneLink through capture/write/rekey delegates, and the raw directory-frame handler passed in whole. The `IpInPrefix`/`FragmentAffinityCount`-style test hooks forward rather than move.

## Lifecycle (`StartAsync`)

1. Connect TCP control socket to the server and run the client side of the [session handshake](PROTOCOL.md#session-layer-client--server) (`ControlSession.ConnectAsync`): m1 proves our node key to the server key from the config (`serverPub`, 32 bytes — the `MeshNode(KeyPair, serverPub, ITun, Options)` ctor) and carries `Register`.
2. Read m2 — its payload must be `Registered{AssignedIp, Peers[]}` → store `OverlayIp`, populate peer directory (and an overlay-IP→nodeId map for fast TUN lookup); install the session's UDP and data-link planes (`DatagramPlane` from the session's `udp-*` / `link-*` keys). EOF right after m1 (the server refused silently: unknown/revoked key, wrong server key, replay) throws `HandshakeRejectedException` with `MeshNode.HandshakeRefusedMessage` — "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config" — which the client `Engine` treats as a fatal connect failure (no endless retry). Every later control frame is sealed under the session's tcp keys.
3. Launch background loops and **return** (so callers can proceed):
   - `_tun.RunAsync(OnTunPacket…)` — the data-plane driver,
   - `UdpReceiveLoopAsync` — inbound frames → decrypt → write to TUN,
    - `ControlReadLoopAsync` — apply `PeerJoined` / `PeerLeft`,
    - `WhoAmILoopAsync` — send a `WhoAmI` probe immediately, then every 10 s, so the server's view of our UDP endpoint (its relay target for us) and our NAT binding stay fresh (no probe while the tcp transport is active — the loop then only carries the stats heartbeat),
    - `KeepaliveSweepAsync` — every 20 s: encrypted keepalive to every sessioned peer not heard from for ¾ of an interval, stale-session teardown,
    - `RekeyLoopAsync` (one per live control session) — every `Options.RekeyInterval` (5 min) sends `rekey-init` and, on `rekey-ok`, switches the tcp keys, rekeys the UDP / link planes (the previous receive key stays valid for `RekeyGrace`, 10 s) and pings under the new key; no `rekey-ok` within `RekeyTimeout` (30 s) → `LinkLost("rekey-timeout")` and a full reconnect ([rekey](PROTOCOL.md#rekey-rekey-init--rekey-ok)).
4. With `Options.Transport = Tcp`, open the [TCP data-link](#data-plane-transport-udp--tcp-data-link) before returning (waits ≤ 12 s for the first attempt; a slow link keeps retrying in the background).

The UDP socket is bound to an ephemeral local port in the constructor (so receives work and `WhoAmI` reports a real address); it stays bound in tcp mode too (unused).

## TUN device (`Tun.cs`)

- **`LinuxTun`** — opens `/dev/net/tun` close-on-exec (`O_RDWR | O_CLOEXEC`, octal `02000000`: a process spawned while the device is open — the non-service self-update starts its successor before this instance tears down — must not inherit the descriptor and keep the device alive), issues `ioctl(TUNSETIFF)` with flags `IFF_TUN | IFF_NO_PI` (raw IP packets, no extra header) and creates a wake eventfd (`EFD_NONBLOCK | EFD_CLOEXEC`; if that fails the TUN descriptor is closed and the open throws `TunException` — the reader never runs without a way to wake it). The descriptor stays blocking, so `write()` keeps its semantics under load. The reader runs on a dedicated long-running thread so it never starves the ThreadPool, and `poll()`s the TUN descriptor next to the eventfd with no timeout, then does one `read()` per `POLLIN` (spec [#408](https://github.com/idchrono/id-network/issues/408): on Linux a `close()` from another thread does not abort a `read()` already blocked on the descriptor — the parked call keeps the open file, and so the device, attached). `POLLERR`/`POLLHUP`/`POLLNVAL` on the TUN descriptor (a device deleted with `ip link del`) ends the reader, so `RunAsync` completes and the client `Engine`'s tunnel-death watcher reconnects. Cancelling `RunAsync`'s token wakes the reader and ends it but closes nothing — the descriptor stays open until `Dispose`. **`Dispose()`** (idempotent) marks the device stopping, wakes the eventfd, joins the reader for up to 2 s and only then closes the TUN descriptor and the eventfd, once, under the write lock (so a concurrent `Write` or a late cancellation wake never touches a closed or reused descriptor number); the last close of the non-persistent device makes the kernel remove the interface, so the next session gets `idnet0` again rather than `idnet1`. Called from inside the packet callback (the reader's own thread) it does not join itself; a reader still inside the callback after 2 s closes the descriptors itself when it returns, and `Dispose` logs `tun: reader still busy after 2 s — the device closes when it returns` to the diag sink — the same wake-join-close order `WinTun.Dispose` follows ([#321](https://github.com/idchrono/id-network/issues/321) item 10). An internal constructor over an already-open descriptor (`LinuxTun(int fd, string name, …)`) lets `LinuxTunDisposeTests` drive this over a pipe with no root. Requires **root or CAP_NET_ADMIN**; open/TUNSETIFF failures translate the errno into the actionable hint (`LinuxTun.Describe`, plan [#73](https://github.com/idchrono/id-network/issues/73)): `EPERM`/`EACCES` → "need root or CAP_NET_ADMIN", `ENOENT` (no `/dev/net/tun`) and `ENODEV` (module not loaded) → "try: sudo modprobe tun" — and callers add no blanket root suffix on top (a module-less failure must not be told to use sudo alone).
- **Fault isolation** — `MeshNode` wraps the packet callback so an exception inside one packet's handling (e.g. a queued `SocketException` when the kernel reports an ICMP port-unreachable for a frame sent to a dead endpoint) is logged and skipped, never allowed to kill the reader loop: the control plane staying green must not hide a silent data-plane death.
- **`LoopbackTun`** — an in-memory pair (via `System.Threading.Channels`) used by tests and single-host experiments with no privileges: writing to one end makes the packet readable on the other.

## Outbound path: TUN → encrypted UDP (`OnTunPacketAsync`)

```mermaid
flowchart TD
    P[packet from TUN] --> D{dst maps to a peer?}
    D -- yes --> S{session ready?}
    D -- "no, full tunnel / configured resolver" --> X[PickExitPeer:<br/>app node → rules → LAN subnet →<br/>preferred → candidates → anchor → first gateway]
    D -- "no, not tunneled" --> DROP[ignore, not our mesh]
    X --> S
    S -- no --> Q[buffer packet; start handshake HsInit]
    S -- yes --> E[CipherState.Seal → Data frame]
    E --> R[SendFrameAsync: via the server relay]
```

`ExtractDestination` reads the IPv4 destination at header offset 16 (IPv4-only in this MVP). If no session exists yet, the packet is queued and a handshake begins; the queue drains as soon as the session exists, **whichever side completed the handshake** ([#431](https://github.com/idchrono/id-network/issues/431)): the initiator's `OnHandshakeReply` drains after installing the keys, and the responder — `OnHandshakeInit` over the relay, `OnDirectHandshakeInit` on the bare LAN line — drains right after its own `HsReply`, which goes first so the initiator holds the keys when the first Data frame arrives. `SendIpPacketAsync` re-checks `SessionReady` after starting the handshake, so a packet enqueued while the session was being established (a racing reply or responder drain, or a peer key backfilled mid-flight) rides the same drain instead of stranding until a later flush. `FlushQueueAsync` dequeues under the queue lock while `SessionReady`, so concurrent drains never send a packet twice.

**Route trace seams** ([#300](https://github.com/idchrono/id-network/issues/300), [route trace](../features/observability/route-trace.md)). `ExplainRoute(dest)` answers where a data packet to `dest` would go, as a `RouteExplanation` (action `gateway|local|block|none|mesh`, source, row index, node, steps). It runs the same dispatch and `EgressRouter` walk as this path, with a recorder and without side effects. `ArmFlowTap(dest, destPort, ttl)` arms the façade's single tap slot. `OnTunPacketAsync` then calls `TapOutbound` for every packet and records the first verdict of the tapped flow at each exit of this path: `peer` + node before the send, `refused` (a block row or default), `reflected`, or `no-route`. The inbound delivery calls `TapInbound` right before the TUN write. While disarmed, each check is one volatile read of a null field. Arming a second tap throws, and the tap disarms on `Dispose` or its TTL.

## Inbound path: UDP → TUN (`UdpReceiveLoopAsync`)
Per-datagram dispatch lives in `HandleDatagramAsync(buffer, link)`, shared by the UDP loop and the TCP data-link reader: it first opens the session datagram with the receiving plane (the link's plane for a data-link frame, the UDP plane otherwise — a datagram that does not open, e.g. a replay or another session's keys, is dropped; before the first registration there is no plane and everything is dropped). Every frame arrives via the server relay either way, and the source address is never recorded. It then parses the inner envelope and dispatches `HsInit` / `HsReply` / `Data`; a type byte that is not a defined `UdpType` fails `Wire.TryParse` outright (#329), so the reserved 4/5 and any other undefined byte never reach that dispatch, while a parsed envelope of a type the node does not consume (`WhoAmI` / `WhoAmIResp`) is ignored. Each packet is processed inside a per-frame guard so one bad frame can never kill the receive loop: `CryptographicFailure` (forged handshake/data) is dropped silently, any other exception is logged (`udp: receive handler faulted (…) — frame dropped, loop continues`) and skipped; cancellation/disposal during teardown ends the loop cleanly. Established-session data is decrypted with that peer's recv `CipherState`; on success it's written straight to the TUN (on macOS that write must use a pinned buffer — see [macos-client.md](../clients/macos-client.md#known-pitfalls)). A zero-length decrypted payload is a keepalive probe, not an IP packet — it is answered in kind and never handed to the stack.

## Session establishment
- **Initiator** (`StartHandshakeAsync`): `Handshake.Initiate(ourPriv, peerPub)`, store `Pending`, send `HsInit`. On `HsReply`: `Pending.Complete(m2)` → set Send/Recv ciphers → flush queue. An attempt that never gets an `HsReply` (dropped packet, peer still starting or not yet known to the relay) is abandoned and re-initiated on the next outbound packet once it is older than 8 s (diag `udp: handshake to <peer> went unanswered — re-initiating`) — a single lost first attempt must not wedge the peer pair forever. A placeholder peer whose static key the directory hasn't delivered yet is skipped (nothing to authenticate against) until `UpsertPeer` adopts the real key.
- **Responder** (`OnHandshakeInit`): `Handshake.Respond(m1, ourPriv)` (throws on forged input → dropped) → set ciphers → reply `HsReply` (through the relay, like every frame) → drain the peer's queued packets ([#431](https://github.com/idchrono/id-network/issues/431)). On a simultaneous open — both sides have an in-flight `HsInit` — the **lower** static key abandons its own initiator side and answers as the responder; that drain is what keeps the packets it queued from stranding until a later handshake. `OnDirectHandshakeInit` mirrors the whole thing on the bare LAN line during an outage.
- **Stale-session recovery** (`KeepaliveSweepAsync`): a session where authenticated replies stopped while we keep sending (peer restarted — its replay window/keys reset, so every frame now fails its AEAD silently forever) is torn down after ~60 s (3× the 20 s keepalive interval): ciphers and any pending handshake dropped, the next packet re-handshakes. Nothing about the peer's address needs fixing on our side — the relay already follows the restarted peer's fresh `ObservedUdp` (its first `WhoAmI` or relayed frame). The sweep also probes, on **rx silence** ([#318](https://github.com/idchrono/id-network/issues/318)): every session-ready peer that sent us no authenticated frame for ¾ of a keepalive interval (`now - LastEncryptedRxUtc >= ¾ × KeepaliveInterval` — the sweep itself runs once per interval, so a full-interval threshold could leave a peer that went quiet just after one sweep unprobed until the sweep after next) gets an encrypted empty-payload Data keepalive, whatever our own tx activity — at most one per peer per sweep. The peer answers it in kind (`OnData`, every shipped build), which refreshes the session's liveness clock; the answer is throttled to one per **½ interval** of the answerer's own keepalive tx (`LastKeepaliveTxUtc`) — enough to stop probe ping-pong, since the prober's own stamp is only an RTT old when the answer lands, yet loose enough that probes from an out-of-phase sweep, arriving slightly less than one interval apart, are all answered (a full-interval throttle swallowed every other answer, pushing the prober's rx age past 2× the interval). The probe also keeps our NAT binding toward the server fresh. Probing on rx silence is what keeps a steady one-way flow (camera RTP, syslog, statsd) alive: the sender's tx is always busy while the receiver writes nothing, and when the sweep probed only after an interval with neither rx nor tx, neither side probed and the sender tore the session down every 60–80 s. Two-way traffic refreshes the rx clock and needs no probe; a one-way session costs one probe plus its answer per interval. Probes count as sent Data — `SendFrameAsync` stamps `LastDataTxUtc` for every non-empty Data body, and a sealed probe is never empty — so an idle session to a vanished peer is still torn down within ~3× the interval by its own unanswered probes.

## Data plane: relay + LAN-direct (`SendFrameAsync`)
Every outbound data-plane frame — `HsInit`, `HsReply`, `Data` and the empty-`Data` keepalive — is sealed under our session (`SealDatagram`: udp-c2s, or link-c2s on a data-link) and goes to the **server**, which opens it, re-seals it under the recipient's session and relays it by `dstId` (plan #15 removed the old P2P path; #17 made the outer seal per client; #178 re-opened a *same-subnet* lane beside the relay — see [LAN-direct lane](#lan-direct-lane-plan-178)):

- `ActiveTransport == Tcp` → enqueue on the [data-link](#data-plane-transport-udp--tcp-data-link) (a down link drops and counts the frame — handshake retries and keepalives heal it);
- otherwise → UDP from the node's single socket to `Options.ServerUdp`.

Relay is always the baseline send target. The one extra target is a pinned same-subnet peer: once `DirectEp` is set (see [LAN-direct lane](#lan-direct-lane-plan-178) below), `Data` frames go there **instead of** the relay (with relay rescue if the direct send throws). Otherwise the server delivers to the destination's data-link when one is bound, else to its `ObservedUdp` — the source the server last saw from that member (`WhoAmI` or any frame it relayed for it), see [server.md](../server/server.md#udp-loop-whoami--relay). Consequences: client↔client bytes cross the server twice (counted in its `relayed=` heartbeat counter and the traffic ledger) for every peer that is not a live direct peer, NAT type no longer matters (a client only needs outbound UDP to the server, or the tcp transport), and the server learns traffic volume and timing between relayed members — but never plaintext: sessions stay end-to-end between the two peers. The receiving code is identical for every carrier — transparency lives entirely in routing, not new message types (see [wire-protocol.md](wire-protocol.md)).

**Socket exemption** is unchanged and still needed: under a full tunnel the UDP socket (and the control / data-link sockets) is `TryMark`ed (SO_MARK, Linux) or passed to `ProtectSocket` (Android `VpnService.protect`), and the per-OS server bypass route (Linux fwmark rule, macOS / Windows server escape route) keeps the relay traffic out of our own TUN.

## LAN-direct lane (plan #178)

A same-subnet peer can be reached without the server. The node keeps, per peer, `LanCandidates` (the `PeerEntry.LanAddresses` claim: RFC1918 `ip:port`s the peer announced and the server sanitized) and `DirectEp` (the live pin).

- **On-link predicate** (`IsOnLink`): the candidate address falls in one of this host's live non-loopback, non-TUN IPv4 prefixes (30 s cache, owned by `PeerDirectory` since #294; `Options.LocalSubnetsProvider` injects CIDRs for tests). Announcements change → the on-link set is recomputed and any stale pin drops.
- **Dual-copy then pin** (UDP transport only): while unpinned, a `Data` frame goes to the relay AND to every on-link candidate as a bare unsealed `Wire` envelope (the payload's Noise frame is the same as over the relay); the first candidate whose frame arrives **authenticated** (AEAD opens) pins the peer, and everything after flows direct-only. A failed direct send clears the pin back to dual/relay. Keepalives never take the direct path, and a stale keepalive teardown clears the pin.
- **Announcement surface**: `MeshPeer.SameSubnet` (candidates on-link OR pinned — shown even with `direct = off`, it is a reachability fact) and `DirectActive` (traffic is actually bypassing the server now) drive the desktop Devices list's `LAN` badge and the doctor's `peer-path` wording (`online — relay | lan | lan, direct`). The active per-peer endpoint set is also reported to the platform (`Options.DirectEndpointsChanged`): macOS/Windows add `/32` escape routes around their full tunnel (`DirectEndpointRoutes`, cleanup-routing sweeps its `mesh-direct-routes.json`); Linux/Android escape by socket mark/protection instead.
- **Outage mode** (control down, `Options.Direct` on, UDP transport): the node answers **raw** LAN `HsInit` handshakes only from a source address equal to one of that member's **cached** candidates while on-link, throttled by `LanHandshakeBudget` (default 5/min per source, 10/min global); after the bare `HsReply` it drains the peer's queued packets exactly like the relay path ([#431](https://github.com/idchrono/id-network/issues/431)). The cache is `mesh-cache.json` (`Options.DirectoryCachePath`, written on every directory change and read at startup before dialing, mode 0600; a whole-file rewrite, so a batch writes it ONCE — a `Registered` snapshot after its reconcile, a startup restore after the whole cache is applied — and only a single live `PeerJoined`/leave writes per event, spec [#321](https://github.com/idchrono/id-network/issues/321) item 9; `MeshDirectoryCache.Save` keeps a per-path write count the tests observe) — so a same-subnet session can (re)handshake and keep working while the server is down. Initiating during outage: when control is down, `StartHandshakeAsync` sends its `HsInit` raw to the on-link candidates too.
- **Switches & counters**: `direct = off|lan` (client-local: `RoutingSettings` key `direct`, CLI `--direct off`; `off` must be byte-identical to the relay-only build). The stats heartbeat grows `, direct tx=… rx=…` (bare direct frames sent/received, `TrafficStats.DirectFramesSent/DirectFramesReceived`); with `direct = off` the suffix is absent.

## Data-plane transport (UDP / TCP data-link)

`Options.Transport` (`DataTransport { Udp, Tcp }`, default `Udp`; plan tcp-data-transport) is a manual "UDP is bad here" switch. With `Tcp`, every data-plane frame — handshakes, `Data`, keepalives — rides ONE TCP connection to the coordination server (the **data-link**, on the control port), and the server relays it exactly as it relays UDP. Wire details: [wire-protocol.md](wire-protocol.md#tcp-data-link-optional-data-plane-carrier), normative: [PROTOCOL.md](PROTOCOL.md#tcp-data-link-optional-data-plane-transport).

- **Effective transport.** `ActiveTransport` follows `Options.Transport` once registered (every `Registered` carries the required `DataToken` that opens the link); before the first registration it reads `Udp`. It is settled in `ApplyRegistration` BEFORE `OverlayIp` is published, so hosts that wait for the overlay IP read a final value.
- **No UDP at all.** `SendFrameAsync` picks the link whenever `ActiveTransport == Tcp`, and `WhoAmILoopAsync` skips its probe, so a tcp node sends **zero UDP datagrams** (pinned by tests). The LAN-direct lane is part of that rule: `SendFrameAsync` only ever dual-copies or pins when `ActiveTransport == Udp`, so a tcp node's traffic to peers and exits always transits the server.
- **Link lifecycle.** After every successful (re)registration `RestartDataLink` tears down the old link and starts a supervisor bound to the new token: dial `ServerControlTcp` (socket `TryMark`ed on Linux full tunnel and passed to `ProtectSocket` on Android, both before connect — like the control socket; `NoDelay`, `SO_KEEPALIVE`), send `DataLinkHello` in a sealed opening frame under the session's link-c2s key (`DataLinkFraming.SealOpening`), await a `DataLinkAccepted` that opens under link-s2c (10 s budget for dial + hello + accept), then run a reader (`HandleDatagramAsync` per frame) and a single writer draining a bounded send queue (1024 frames, drop-oldest — producers never block). A link lost while control stays up is re-dialled with the same token, backoff 1→2→4…30 s; a refusal (close instead of accept) ends the supervisor until the next registration brings a fresh token. Control loss stops the link (it belongs to the dead registration); `DisposeAsync` closes it. While the link is down, frames are dropped and counted — handshake retries and keepalives heal the session.
- **Diagnostics.** Event lines only: `transport: tcp data-link up to …`, `… down (…) — reconnecting in Ns`, `… failed (…) — retrying in Ns`, `… refused by the server — waiting for the next registration`, (no per-frame route trace). The stats heartbeat gains `link tx=… rx=… up|down` and `transport=tcp|udp`, and its `drops … data-link=N` counter carries the link drops; link bytes also count into the wire tx/rx totals (`TrafficCounters.LinkFrameSent/Received`, `DropDataLink`).
- **Trade-offs.** TCP-over-TCP: helps where loss is UDP-specific (policing, aggressive UDP NAT timeouts), can be worse than UDP on randomly lossy links (outer head-of-line blocking + double retransmission); all of a node's peers share one stream. See [deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport).

## Client (`idnet-client-linux`)

The Linux **`idnet-client-linux`** client binary (separate from the server's `idnet-server`); on first connect the
`Engine` runs the exact lifecycle below:

```bash
# a web-UI-generated config file (carries the node key + the server's public key + server/ports + network id):
sudo idnet-client-linux --config office-phone.json --web off

idnet-client-linux cleanup-routing                          # remove full-tunnel ip rules/table left behind (crash recovery); verifies afterwards — idnet rules still present (e.g. run without rights) exit 1 with a sudo hint instead of claiming success (plan #71)
```

With `--config`, identity comes from the config's `nodeKeyHex` (the server-minted key) and the server's identity from
`serverPubHex` (its X25519 public key) — nothing else to distribute; the network is the config's. `ClientConfig.Parse`
requires `server`, a 32-byte `nodeKeyHex`, a 32-byte `serverPubHex` and a valid `network`, and a profile lacking a node
key, server key or network is refused at connect with a hint to re-import a fresh config (the removed `pskHex` field of an
old config is ignored).

The client logs everything to its ring buffer (web UI log panel + stderr for a service/journal — and on desktop processes additionally into a SQLite store at `<config dir>/idnet.db`, see [logging](../features/observability/file-logging.md)): connect/disconnect,
mesh up with the assigned overlay IP, `[mesh] + <name> joined` presence events, and debug-level event diagnostics (the
`MeshNode.Options.Diag` sink → `AppLog.Debug`, no prefix) —
handshake establishment, unanswered-handshake retries and failures, stale-session teardown, control-plane reconnects,
and a per-minute counter heartbeat (`stats: udp tx=… rx=…[, link tx=… rx=… up|down], peers=…, control=…, transport=udp|tcp, drops no-peer=N no-exit=N auth-failed=N spoofed=N data-link=N`).
Per-packet / per-frame lines are deliberately NOT logged — no send/recv lines, no frame-route lines, no per-packet drop
lines (no peer, no exit, failed auth): on a busy mesh they flood the log and load the system. Traffic volume and drops stay
visible in the heartbeat's tx/rx and `drops` counters; repeating faults (packet handler, UDP receive) are throttled to
one line per 30 s with a ` (+N suppressed)` suffix ([file logging](../features/observability/file-logging.md#levels)). This is the first thing to look at when a member
"connects" but traffic doesn't flow (repeated `udp: handshake … went unanswered — re-initiating` with a flat rx counter).

Connect: resolve the server to IPv4, create `LinuxTun("idnet%d")`, build a `MeshNode`, start it in the background, wait for the assigned overlay IP (≤15 s), then wire up the kernel:

```bash
ip addr add <overlay>/16 dev idnetN
ip link set   idnetN     up mtu 1400
ip route replace 100.64.0.0/16 dev idnetN      # one aggregate route; TUN is layer-3, no ARP needed
```

Ctrl+C leaves the mesh: it disposes the node, then the `LinuxTun`, whose `Dispose()` wakes and joins the reader before it closes the descriptor — which removes `idnetN` together with its address and routes. Running without privileges fails fast when TUN creation is refused, with the translated errno message ("EPERM — not permitted: need root or CAP_NET_ADMIN", or the `sudo modprobe tun` hint when the module is missing) — never a generic one.

**Overlay-IP reassignment.** The server allocates overlay IPs from an in-memory counter, so a server restart hands out *different* addresses on (re)registration (a quick eviction+rejoin without a server restart instead gets the same IP back from the short lease). A long-lived client process therefore watches `MeshNode.OverlayIp`: when a (re)registration assigns a new one, the client re-runs the `ip addr add … / route replace …` wiring for it. The old address is left on the interface — harmless, and peers whose directory is not yet updated keep reaching the node on it. Without this, a node would silently keep only its pre-restart IP after the server comes back and become unreachable to the mesh under its new address.

## Presence notifications (`PeerPresenceChanged`) & roster

The agent raises `event Action<MeshPresence>` for peers as seen through the directory:
- **Joined=true** on first sight of a peer id (a `PeerJoined` whose id isn't already in `_peers`). Later `PeerJoined`s for a known id are directory refreshes (e.g. its re-registration) and stay silent. Peers learned from the initial `Registered.Peers` snapshot predate this node, so they don't announce either.
- **Joined=false** on `PeerLeft`, which now also removes the peer from `_peers`/`_ipToNode`.
- **Registration-time reconcile** ([#251](https://github.com/idchrono/id-network/issues/251)): `Registered.Peers` is authoritative about membership — after every (re)registration upsert, `ApplyRegistration` removes every sessionless local peer absent from the snapshot (the outage-cache seed can carry members that left while this node was offline, their `PeerLeft` never delivered) through the same `RemoveDepartedPeer` bookkeeping the live `PeerLeft` case does: `Joined=false` fires for the pruned peer, its escape routes retire (`DirectEndpointsChanged []`), and the outage cache rewrite drops it. Session guard: an absent peer with an ESTABLISHED session is never pruned — after a server restart the first re-registering node sees everyone else absent, but end-to-end sessions outlive the server, and pruning one blackholes the direction of the node that kept its side until the stale-session teardown; such a peer re-announces via `PeerJoined` (live) or is pruned at the next registration once its session is torn down. The departure itself tears no session down, but the data plane does: `SessionLooksStale` wants a Data frame sent AFTER the last authenticated receive, and keepalive probes count as sent Data frames, so even an idle session to a vanished peer is torn down within ~3× `KeepaliveInterval` by its own unanswered probes and the guarded entry is pruned by the next registration's reconcile (or re-added by `PeerJoined`). ([#318](https://github.com/idchrono/id-network/issues/318) corrected the earlier claim here that probes do not count and an idle session may never look stale.) Peers the snapshot carries are reconciled, never cleared-and-re-added: they keep their directory state and fire no presence event.

Each `MeshPresence` carries the peer's device hostname as `Name`. The desktop client subscribes and logs `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left` (web UI log panel + stderr), falling back to a short node id when unnamed. Right after joining it also calls `GetPeers()` (a snapshot of `(NodeIdHex, Name, OverlayIp)`) to print the **full list of already-connected devices** by name — sourced from the server's `Registered.Peers`. Closing a node (`DisposeAsync`) closes its control socket so the server observes the departure and broadcasts `PeerLeft` to everyone else.

## Exit node & full tunnel

The gateway advertises itself with `Register.Gateway=true` — a CLAIM since [#213](https://github.com/idchrono/id-network/issues/213): the server only marks a member a gateway when its device record is also operator-approved, and the directory entry (`PeerEntry.Gateway`) carries that effective conjunction — an unapproved claim shows up as a plain member everywhere (and the claimant's own `MeshNode.GatewayApproved` property reads `false`, refreshed per registration; `Engine.GatewayApproved` surfaces it for the web/doctor, and the `gateway-approval` check warns). A promoted record flips the live directory entry without a reconnect, so `MeshNode.UpsertPeer` remembers the first such peer as `_gatewayNodeId` (exposed via `HasGateway`) as soon as the approval lands.

An exit node is **a mesh member in the gateway role**, and the mesh has as many as its operator makes effective: the
server supplies a **built-in exit** — its own embedded mesh node (device `server`,
[server.md](../server/server.md#embedded-mesh-node-embeddedservernode)) always advertises the gateway claim
(`AdvertiseGateway: true`, since [#334](https://github.com/idchrono/id-network/issues/334)), and becomes effective
the moment the operator approves the `server` record in Devices (claim && approval, #213; until then it is a plain
member). An external host can opt in the same way: `idnet-client-linux --exit-node` advertises the gateway over the
control channel like any other client (its config keypair + TUN). Remote members reach either gateway through the
server relay, like any peer — the built-in one is simply already on the server host, so its exit traffic does not
cross the relay twice; at startup an external gateway's host enables forwarding + MASQUERADE for the overlay space
(`100.64.0.0/10`) using idempotent iptables chains (the server's own host state is set up by its embedded node, not
by `--exit-node`). With no gateway approved and up, full-tunnel members find none and drop their non-mesh traffic
([leak guard](../features/exit-routing/leak-guard.md)) — never silently past the tunnel.

A full-tunnel member (`MeshNode.Options.FullTunnel=true` — every desktop **consumer** connection (the exit-node role is excluded — see below), or the Android client's "full tunnel" switch) differs from a split one in two ways:
- **Data plane** — in `OnTunPacketAsync`, a packet whose destination is not a known mesh overlay IP is routed to the advertised gateway peer (encrypted over that session) instead of dropped. The gateway host itself forwards + NATs those packets out its WAN (`ip_forward=1` + MASQUERADE); return traffic re-enters via conntrack and routes back through `idnetN`.
- **Loop avoidance** — idnet stamps `SO_MARK = MeshNode.SocketMark` on its own control (TCP), data-plane (UDP) and — tcp transport — data-link (TCP) sockets, so the kernel can steer them around the TUN. The client sets up policy routing: table 200 holds `<overlay>/16 + default via <tun>`, an `fwmark … lookup main` rule sends idnet's marked traffic out the real gateway, and a lower-priority rule points everything else at table 200. Teardown (Ctrl+C / systemd `ExecStopPost=idnet-client-linux cleanup-routing`) removes those rules without touching the main routing table.

Requires root/`CAP_NET_ADMIN`. The exit host sees tunneled plaintext — foreign-name DNS queries ride it too in the
default `system` mode (ordinary :53 traffic through the tunnel; [client DNS
modes](../features/system-dns/client-dns-modes.md)). The exit serves no DNS itself.
The exit-role host is a decryption point for the network's exit traffic (see
[security-and-limitations.md](security-and-limitations.md) for the trust model); exit traffic also
transits the server relay like any peer-to-peer flow. Experimental — validated in-process, not
against every NAT/firewall combination.

## Multiple exit nodes & selection

A mesh has as many exit nodes as its operator makes effective — the server's built-in exit (its embedded `server`
node, once approved) plus any external devices in the client's gateway role ([#334](https://github.com/idchrono/id-network/issues/334)), each just another host:

```bash
sudo idnet-client-linux --config gw-ru.json --exit-node        # on VPS "gw-ru" — an internet exit for the mesh
sudo idnet-client-linux --config gw-eu.json --exit-node        # on VPS "gw-eu"
```

`--exit-node` sets `Options.AdvertiseGateway=true` (the node announces `Register.Gateway=true`) and runs
`ExitNode.SetupNat()` once the overlay IP is up: idempotent `IDNET`/`IDFWD` iptables chains + `ip_forward`,
MASQUERADE over `100.64.0.0/10` (the whole CGNAT range, so any future re-addressing is covered too). The teardown
counterpart `ExitNode.TeardownNat()` deletes the two jump rules and flushes + deletes both chains — best effort and
idempotent, run at every exit-role session's end (`Engine.TeardownAsync` → `platform.TeardownExitNodeNat`, #247) and
by the Linux uninstaller; it deliberately does not revert `ip_forward` (the runtime value has no owner — the sysctl
drop-in and its uninstaller own persistence). The server's built-in exit is not a client session and has no
`--exit-node` flag: `EmbeddedServerNode` runs the same `SetupNat`/`TeardownNat` pair around the node's lifetime, with
the installer owning `90-idnet-server.conf` ([server.md](../server/server.md#embedded-mesh-node-embeddedservernode)).

An exit-node does **not** install full-tunnel policy routing for its own host: the Engine skips `SetupFullTunnel`
for `ExitNode` sessions and passes `FullTunnel=false` to MeshNode (basic TUN addressing — overlay /16 in the main
table — plus NAT/forwarding still apply). Without that exclusion, packets it writes into its TUN while forwarding
other members' traffic would match the priority-100 rule, get re-routed back out through this node's own mesh and
re-exit via whatever gateway *its* `PickExitPeer()` auto-picks — silently blackholing "switched" egress onto a
different exit. (Regression of 2a03b3f, which made full tunnel unconditional for every desktop connection.)

Full-tunnel clients choose which one to use: `PickExitPeer()` resolves *preferred* (set at CONNECT time only —
`Options.PreferredGatewayNodeId` / `ConnectParams.PreferredExitNodeId`; the runtime `SetPreferredGateway` setter and the
`select-gateway` message left with the live pick in [#347](https://github.com/idchrono/id-network/issues/347), the
machinery itself stays dormant) → anchored gateway (`_gatewayNodeId`,
the first seen) → any available → none. The client's target SAVES as the routing table's `Default` and applies at the
NEXT connect — the session's target is frozen at connect (`Session.ConnectTarget`), so a saved change rides the web UI's
reconnect banner instead of switching live. DNS does not follow the selection — foreign-name
egress is each client's own fixed [DNS egress](../features/system-dns/client-dns-modes.md) (#352). When the preferred gateway leaves (`PeerLeft`) its
preference clears and traffic falls back automatically. The desktop web UI exposes an "Exit node" dropdown in the Connection
settings card
(`GET /api/gateways` — see [desktop-client.md](../clients/desktop-client.md#exit-node-selection)) and Android the same SPA
picker (see [android-client.md](../clients/android-client.md)); with no preference set, behavior is exactly as before. Client full-tunnel sessions hand the node the one routing table behind this order (none of them on exit-node sessions): `Options.RouteFor` consults the compiled table row by row for every packet — the app identity of the flow where `PacketAppFor` names one (Android's owner uid, macOS's socket owner), the session's observed domains for `domain` rows — and the first enabled match decides: a live `gateway` wins, a `block` row answers `refused` and the packet meets `RouteRefuse`, a `local` row is a verdict resolved below the tunnel; the kernel echo (`KernelRouteFor`, Linux's SNAT slot) leads, and the tail runs preferred (connect-time only) → the frozen default (`RouteDefault`) → anchor → first available (plan [one routing table #283](https://github.com/idchrono/id-network/issues/283), freeze in [#347](https://github.com/idchrono/id-network/issues/347); a dead row gateway falls through to the next row, never blackholing). Fragments follow: the later fragments of a datagram follow their first fragment's remembered verdict through `FragmentAffinity` — its node, a local reflection, or its refusal, in which case they drop silently ([#286](https://github.com/idchrono/id-network/issues/286); [full tunnel](../features/exit-routing/full-tunnel.md#engine-gating)). The chain-connection feature that once let clients hop through two servers was removed in favor of this selection model — there are no nested TUNs or multi-hop profiles anymore.

## Heartbeat & reconnect (control channel)

Idle TCP control links die silently behind intermediate NATs (~30-60 s), which used to evict quiet members (`PeerLeft` churn). The protocol now carries `ControlPing`/`ControlPong`:

- **Node** — a supervisor task owns the control stream: it reads directory frames and sends a `ControlPing` on a fixed 15 s cadence — a monotonic cadence (the next ping is due one `PingInterval` after the previous one, measured with the control link's `TimeProvider` `GetTimestamp`/`GetElapsedTime`, [#318](https://github.com/idchrono/id-network/issues/318)), NOT an idle timer restarted by received frames (#306). The asymmetry is the point: the server counts only frames sent *toward* it as liveness, so a received frame is no liveness evidence toward it — gating the ping on "one interval with no inbound frame at all" let any peer flapping faster than the cadence keep every quiet member silent through its PeerJoined/PeerLeft storm, and the presence reaper then evicted and closed those links while the rejoin fed the next round (the lab's self-sustaining ~60 s cycle; `PresenceLivenessCycleTests` pins that a broadcast storm silences neither the heartbeat nor the membership). Every received frame (incl. Pongs) still refreshes the client's own liveness clock (`_lastControlActivityTs`, a monotonic timestamp too); if nothing arrives for 60 s (~3 missed pings + margin) the link is treated as half-open — blackholed TCP never errors on its own, only silence reveals it — and the node reconnects with capped exponential backoff (1→2→4…max **300 s** — `ControlPlaneLink.LinkReconnectMaxBackoff`, raised from 30 s by [#339](https://github.com/idchrono/id-network/issues/339): a server that stays down was re-dialled, host route-repair step and all, every half-minute for hours), re-registering against the server. Each attempt's TCP connect is **bounded** (#379, `MeshNode.Options.ControlDialTimeout`, default **10 s** — null = production, the `PingInterval` test-knob pattern): a black-holed endpoint drops the SYN and the kernel retries for ~2 min, which read as a hung attempt logged at debug only; the deadline (a CTS linked to the caller's, so a shutdown / forced-reconnect cancel stays a cancel) fails the attempt with a descriptive `TimeoutException` — `control dial to <endpoint> timed out after 10 s — the endpoint never accepted the connection` (#376: name the failure, never surface a bare cancel). Exactly one read stays in flight per stream; abandoning a pending read attaches a fault-observer so dead-link detection can't leak unobserved exceptions. OS-level `SO_KEEPALIVE` is enabled as a backstop. Every host callback the supervisor raises — `LinkLost`, `LinkRestored`, the `Diag` narration — runs through the non-throwing `SafeInvoke`/`SafeDiag` guards ([#244](https://github.com/idchrono/id-network/issues/244)): the task is fire-and-forget, so an escaping handler throw would silently kill all control-plane liveness — a throwing host handler instead costs one narrated line, never the loop, at every site including the restore call on reconnect success (swallowed in place, the loss timestamp cleared).
- **Control-link clock** ([#318](https://github.com/idchrono/id-network/issues/318)): every elapsed-time decision of `ControlPlaneLink` — the ping cadence and the 60 s dead-link check — runs on monotonic timestamps of `MeshNodeContext.Clock` (a `TimeProvider`, `TimeProvider.System` in production), so a wall-clock step (NTP, a manual change) can neither silence the pings until the server's 45 s presence reaper evicts the node (backward step) nor fake a `no-reply` reconnect (forward step). Wall-clock stamps — `LinkLost`/`LinkRestored` times, link uptime and downtime, the heartbeat RTT stamps — read the same provider's `GetUtcNow()`; the file has no direct `DateTime.UtcNow` read (a source-scan test pins it). `MeshNode.Clock` is the internal test hook, set before `StartAsync` (`HeartbeatClockTests` steps the wall clock ±1 h while monotonic time runs on). The peer timestamps of the stale-session sweep stay wall-clock.
- **Waking the reconnect** ([#318](https://github.com/idchrono/id-network/issues/318)): the backoff waits on a single-slot `_wake` semaphore with the backoff as its timeout, so any number of wake calls before the next wait merge into one immediate redial; a wake resets the series to 1 s (if that redial fails too, the next waits 2 s), and a wake that arrived during a dial that then succeeded is discarded so it cannot skip a later outage's backoff. Each dial runs under its own token linked to the supervisor's. Two entry points, both on `MeshNode` (and forwarded by `Engine.ForceReconnect` / `Engine.WakeReconnect`):
  - `ForceReconnect()` — the platform reports the old network gone: drops the live control socket, cancels an in-flight dial (a dial hung on a server that accepted but never answers m1; it is logged as a failed attempt — `reconnect attempt #N failed — aborted by a forced reconnect` — and the loop keeps running) and wakes a pending backoff. Disruptive: it drops a healthy link too.
  - `WakeReconnect()` — the platform reports a new network: a no-op while the supervisor is reading a live link, otherwise it only wakes the backoff — including the first backoff after a loss, while the dead socket is still installed and `ControlUp` still reads true. Safe on spurious callbacks (registration, non-default networks); Android calls it from `OnAvailable` ([android-client.md](../clients/android-client.md)).
- **Redial announcements** ([#339](https://github.com/idchrono/id-network/issues/339)): every redial the loop starts — the first one after a loss and every later one up the ladder — raises `ControlPlaneLink.ReconnectAttempt(attemptNumber)` through the same `SafeInvoke` contract, immediately after the `tcp: reconnect attempt #N` line it mirrors (strictly additive: one event, raised after an existing increment, the dial/register/rekey sequence untouched). `MeshNode.ControlLinkReconnectAttempt` forwards it; the desktop host puts the number on the card ([desktop-client.md](../clients/desktop-client.md#control-link-flap-on-the-card-spec-339)). The loop's own counter runs across the node's life and is NOT reset by a successful restore — consumers that show it to a human number their own outage.
- **Redial failure journal** ([#379](https://github.com/idchrono/id-network/issues/379)): every redial ATTEMPT that FAILED — the first after a loss, every later one up the ladder, a forced-reconnect abort included — raises `ControlPlaneLink.ReconnectFailed(attemptNumber, reason, nextBackoff)` from the loop's per-attempt catch through the same `SafeInvoke` contract: the fact the loop's debug line already had (`tcp: reconnect attempt #N failed — …`) but the journal could not see. The loss is Warn and the restore is Info, while the failures were debug-only — a journal-only reader saw the sandwich with a hole where the story is (#379's incident shape: the failures invisible between the loss and the restore). `MeshNode.ControlLinkReconnectFailed` forwards it; the desktop host turns it into an Info line — `control reconnect attempt #N failed — <reason>; retrying in <backoff>s`, the backoff already armed for the next attempt — completing the Warn → Info → Info sandwich ([desktop-client.md](../clients/desktop-client.md#traffic-and-link-statistics-statsstore)). Strictly additive: the ladder, the dial/register/rekey sequence and the #244 throwing-handler contract all ride the existing catch, and the server's embedded node never subscribes. Tests: `ReconnectFailureJournalTests`.
- **Heartbeat RTT** (plan client-web-ui-server-ping — purely additive observation, cadence and liveness untouched): the send tick is stamped only after a successful `ControlPing` write, and the `ControlPong` arm — which otherwise just keeps the liveness clock — turns the stamp's age into the round trip. One pong consumes one stamp (`_pingSentTicks`, 0 = none outstanding), so a pong is attributed to exactly one heartbeat; the outstanding stamp is cleared wherever the link is declared lost (`NoteLinkLost`) and again before the freshly (re)connected stream is adopted, so the first pong after a reconnect is never attributed to a dead link and a failed ping write can never start the clock. Samples land in a drop-oldest ring of the last 12 (≈3 min at the default cadence; the ring and its stamp live on `ControlPlaneLink` since #294); `MeshNode.ControlRtt` snapshots it thread-safe: `ControlRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc)` — `Avg` = ring mean, `Jitter` = the ring's mean absolute deviation, both null until ≥2 samples, `AtUtc` = when the last sample landed, the whole snapshot null until the first sample; a backward system-clock step is discarded rather than poisoning the ring. Hosts read it for the stats frame ([desktop-client.md](../clients/desktop-client.md#traffic-and-link-statistics-statsstore)). `MeshNode.Options.PingInterval` (test knob, same pattern as `KeepaliveInterval`) shrinks the 15 s cadence for tests — null/absent keeps production behaviour byte-identical.
- **Exit-peer RTT** (plan [exit-node-ping #190](https://github.com/idchrono/id-network/issues/190) — the ACTIVE twin of the heartbeat RTT, purely additive observation, zero wire change): once per `ExitPingInterval` (5 s default; test knob `Options.ExitPingInterval`) the node echoes one ICMP request to the **effective** exit peer (`PickExitPeer()` with no destination — the same walk `ActiveGatewayNodeId` reports) through the ordinary `SendIpPacketAsync` path, so the probe rides the same live carrier as user data (relay, LAN-direct lane, TCP data-link) and is queued like any packet while that peer's handshake is in flight. The packet is `IcmpProbe.BuildPeerEchoRequest(our overlay IP, peer overlay)` — src is OUR OWN address so the remote host's kernel answers us, and the request carries the codec's **second magic pair** (`PeerMagicId`/`PeerMagicSeq`, distinct from the `TunSelfTest` `MagicId`/`MagicSeq`) so exit probes and self-test probes can never recognize each other. The kernel answer rides back as an ordinary authenticated Data frame — an old exit build answers it too, there is no new wire type. `OnData` recognizes it (`IsPeerEchoReply`) right after the keepalive branch and **before** the anti-spoof verdict, folds it into the sample and swallows it — the local stack never sees an echo it did not send. Attribution mirrors the heartbeat: one outstanding stamp (`_exitProbeSentTicks` on `ExitProber`, armed only after a delivered send, cleared on `NoteLinkLost` and on retarget), a reply from another address never completes it (`IsPeerEchoReplyFrom`), and a backward clock step or an age over 10 intervals (the probe sat in the handshake queue) is dropped rather than poisoning the ring. Drop-oldest ring of 12 with the same mean/MAD aggregates, snapshotted as `MeshNode.ExitRtt` → `ExitRttSample(LastMs, AvgMs, JitterMs, AtUtc, NodeIdHex)` — the ring retargets (and the snapshot goes null) when the effective exit changes, so a snapshot never mixes two exits. Nothing is probed — and the snapshot is null — while the node has no full tunnel (no gateway target), has the exit-role/forwarding advertisement (it IS an exit), or has no advertising gateway. Hosts read it for the stats frame ([desktop-client.md](../clients/desktop-client.md#traffic-and-link-statistics-statsstore)).
- **Server** — replies to every ping with a Pong, stamps liveness on any **inbound** frame — registration included, it IS liveness evidence; frames a member merely RECEIVES (broadcasts toward it) never stamp it, which is why the node's ping cadence is unconditional (#306) — and runs a presence reaper that evicts members silent longer than the timeout (default 45 s; configurable for tests). Each stamp carries BOTH clocks since [#433](https://github.com/idchrono/id-network/issues/433): `Member.LastSeenTs` (monotonic, `TimeProvider.GetTimestamp`) is what the reaper, the lease age and the management plane's `Online` flag measure elapsed time on (`GetElapsedTime`), while `Member.LastSeenUtc` (`GetUtcNow`) is display-only — a server wall-clock step can neither mass-evict a pinging fleet (forward) nor freeze the reaper (backward), the server-side twin of the #318 control-link seam above; `CoordinationServer.cs` has no direct `DateTime.UtcNow` read (a source-scan test pins it), and the Tai64N sanity checks' wall values ride the same seam. Eviction goes through the normal departure path (`PeerLeft` broadcast + `PresenceChanged`). Both removal paths are identity-guarded ([#242](https://github.com/idchrono/id-network/issues/242)): a re-registration REUSES the same `Member` object and rebinds its `ControlConn`, so a removal lands only while the registry still holds the exact registration its actor captured — a connection close removes the member only if its socket is still the bound one, and a reaper sweep removes it only if the id still holds the snapshotted member AND the snapshotted connection, skipping (diag `sweep skipped`) rather than evicting a fresh session that would sit "connected" but invisible. Reconnecting nodes and already-reaped entries are never double-counted.
- **Server shutdown** closes live control connections so nodes observe EOF immediately instead of waiting out a dead link.




