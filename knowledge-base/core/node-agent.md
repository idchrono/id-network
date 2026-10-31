---
type: Component
title: Node agent (MeshNode)
description: Core mesh engine (MeshNode) owning TUN, encrypted sessions, packet forwarding, path selection with relay fallback and control-heartbeat RTT.
tags: [core, engine, mesh]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-27T17:37:22Z }
sources:
  - id: meshnode
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: MeshNode engine (incl. the TCP data-link lifecycle; Options.FlowGatewayFor and the per-flow first step of PickExitPeer)
  - id: flow-key
    resource: src/IdNet.Core/Mesh/FlowKey.cs
    title: FlowKey — the IPv4 TCP/UDP 5-tuple handed to the host's app-gateway hook (parsed by IpV4.TryFlow)
  - id: fragment-affinity
    resource: src/IdNet.Core/Mesh/FragmentAffinity.cs
    title: FragmentAffinity — later fragments of a hooked datagram follow its first fragment (1 024 entries, 5 s)
  - id: transport
    resource: src/IdNet.Core/Mesh/DataTransport.cs
    title: DataTransport { Udp, Tcp }
  - id: counters
    resource: src/IdNet.Core/Mesh/TrafficStats.cs
    title: traffic counters (UDP + link frames)
---

# Node agent (`MeshNode`)

Runs on every device in the mesh: owns the TUN interface, establishes encrypted sessions to peers, moves packets between the kernel stack and UDP, and falls back to relay when a direct path isn't available. Engine: `src/IdNet.Core/Mesh/MeshNode.cs`; on Linux and macOS driven by the shared client `Engine` (`src/IdNet.Client.Core/Tunnel/Engine.cs`, headless via `--config FILE`) inside **`idnet-client-linux`** / **`idnet-client-mac`**, and on Android by the `VpnService` (see [android-client.md](../clients/android-client.md)).

## Lifecycle (`StartAsync`)

1. Connect TCP control socket to the server; send `Register` with a PSK MAC over our identity.
2. Read the first reply — must be `Registered{AssignedIp, Peers[]}` → store `OverlayIp`, populate peer directory (and an overlay-IP→nodeId map for fast TUN lookup).
3. Launch background loops and **return** (so callers can proceed):
   - `_tun.RunAsync(OnTunPacket…)` — the data-plane driver,
   - `UdpReceiveLoopAsync` — inbound frames → decrypt → write to TUN,
    - `ControlReadLoopAsync` — apply `PeerJoined` / `PunchHint`,
    - `WhoAmILoopAsync` — send a `WhoAmI` probe immediately, then every 10 s (no probe while the tcp transport is active — the loop then only carries the stats heartbeat),
    - `KeepaliveSweepAsync` — every 20 s: encrypted keepalive to idle sessioned peers, plaintext Pings around in-flight handshakes, stale-session teardown.
4. With `Options.Transport = Tcp` and a `Registered.DataToken`, open the [TCP data-link](#data-plane-transport-udp--tcp-data-link) before returning (waits ≤ 12 s for the first attempt; a slow link keeps retrying in the background).

The UDP socket is bound to an ephemeral local port in the constructor (so receives work and `WhoAmI` reports a real address); it stays bound in tcp mode too (unused, so a fallback-to-UDP session behaves exactly as before).

## TUN device (`Tun.cs`)

- **`LinuxTun`** — opens `/dev/net/tun`, issues `ioctl(TUNSETIFF)` with flags `IFF_TUN | IFF_NO_PI` (raw IP packets, no extra header), then does blocking `read()`/`write()`. The reader runs on a dedicated long-running thread so it never starves the ThreadPool; `Dispose()` closes the fd, which unblocks the pending read. Requires **root or CAP_NET_ADMIN**.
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
    E --> R[path selection below]
```

`ExtractDestination` reads the IPv4 destination at header offset 16 (IPv4-only in this MVP). If no session exists yet, the packet is queued and a handshake begins; once it completes, `FlushQueueAsync` drains buffered packets as Data frames.

## Inbound path: UDP → TUN (`UdpReceiveLoopAsync`)
Per-datagram dispatch lives in `HandleDatagramAsync(buffer, from)`, shared by the UDP loop (`from` = the datagram's source) and the TCP data-link reader (`from` = `Options.ServerUdp`, so link frames count as relayed — `LastRxViaRelay`, no `DirectEp` learning, `LastRxSealed` all apply unchanged). It parses the envelope and dispatches `HsInit` / `HsReply` / `Data` / `Ping` / `Pong`. Each packet is processed inside a per-frame guard so one bad frame can never kill the receive loop: `CryptographicFailure` (forged handshake/data) is dropped silently, any other exception is logged (`udp: receive handler faulted (…) — frame dropped, loop continues`) and skipped; cancellation/disposal during teardown ends the loop cleanly. Established-session data is decrypted with that peer's recv `CipherState`; on success it's written straight to the TUN (on macOS that write must use a pinned buffer — see [macos-client.md](../clients/macos-client.md#known-pitfalls)). A zero-length decrypted payload is a keepalive probe, not an IP packet — it is answered in kind and never handed to the stack.

## Session establishment
- **Initiator** (`StartHandshakeAsync`): `Handshake.Initiate(ourPriv, peerPub)`, store `Pending`, send `HsInit`. On `HsReply`: `Pending.Complete(m2)` → set Send/Recv ciphers → flush queue. An attempt that never gets an `HsReply` (dropped packet, peer still starting, stale/dead endpoint) is abandoned and re-initiated on the next outbound packet once it is older than 8 s — a single lost first attempt must not wedge the peer pair forever. A placeholder peer whose static key the directory hasn't delivered yet is skipped (nothing to authenticate against) until `UpsertPeer` adopts the real key. **Stale-endpoint fallback:** each re-initiation increments a per-peer unanswered counter; at 2 consecutive failures every subsequent HsInit goes out twice — raw candidate send plus an explicit relay copy to the server, which forwards from its fresh view of the peer's socket (dual-send diag line `udp: HsInit -> … dual-send (candidate + relay) after N failures`). The counter resets on any authenticated frame from the peer, when `DirectEp` moves, or when the endpoint list grows. FM4 nodes (`_directSendsBypassTunnel == false`) and `ForceRelay` never raw-send at all — single copy via server (plan stale-endpoint-handshake-deadlock; tests: StaleEndpointHandshakeTests).
- **Responder** (`OnHandshakeInit`): `Handshake.Respond(m1, ourPriv)` (throws on forged input → dropped) → set ciphers → reply `HsReply`. If the frame arrived directly (source ≠ server UDP endpoint), that source is recorded as a confirmed direct path (`DirectEp`) — this is also how a node whose directory entry was learned through NAT learns a sender's real address: the sender's first direct frame carries the truth in its source field.
- **Stale-session recovery** (`KeepaliveSweepAsync`): a session where authenticated replies stopped while we keep sending (peer restarted — its replay window/keys reset, so every frame now fails its AEAD silently forever) is torn down after ~60 s (3× the 20 s keepalive interval): ciphers and `DirectEp` dropped, the next packet re-handshakes over the current directory endpoints. The sweep also probes: idle session-ready peers get an encrypted empty-payload Data keepalive; peers with a handshake in flight get plaintext Pings to keep NAT bindings and hole punches warm.

## Path selection & relay fallback (`SendFrameAsync`)
For each outbound frame, in priority order:

1. **Direct sends not allowed** (`DirectSendsAllowed` false — `ForceRelay` set (tests; a manual "relay-only" mode), an FM4 node without the socket exemption, or the tcp transport active) → always send to the server.
2. peer has `DirectEp` (a confirmed direct endpoint) → send there directly.
3. peer has directory endpoints but none confirmed yet → try the **most recently learned** non-loopback candidate directly (endpoints are only appended, so after a peer restarts its fresh address beats stale entries that would blackhole frames).
4. otherwise → send to the **server**, which relays it verbatim by `dstId`.

"Send to the server" means UDP to `Options.ServerUdp` — or, while `ActiveTransport == Tcp`, an enqueue on the data-link (see below). The receiving code is identical regardless of path — relay transparency lives entirely in routing, not new message types (see [wire-protocol.md](wire-protocol.md)).

## Data-plane transport (UDP / TCP data-link)

`Options.Transport` (`DataTransport { Udp, Tcp }`, default `Udp`; plan tcp-data-transport) is a manual "UDP is bad here" switch. With `Tcp`, every data-plane frame — handshakes, `Data`, keepalives, `Ping`/`Pong` — rides ONE TCP connection to the coordination server (the **data-link**, on the control port), and the server relays it exactly as it relays UDP. Wire details: [wire-protocol.md](wire-protocol.md#tcp-data-link-optional-data-plane-carrier), normative: [PROTOCOL.md](PROTOCOL.md#tcp-data-link-optional-data-plane-transport).

- **Effective transport.** `ActiveTransport` is `Tcp` only while `Options.Transport == Tcp` AND the last registration carried `Registered.DataToken`; otherwise `Udp` (also before the first registration). It is settled in `ApplyRegistration` BEFORE `OverlayIp` is published, so hosts that wait for the overlay IP read a final value. A server without data-links → `Udp` plus one diag line `transport: server has no tcp data-link — using udp` (once per node).
- **Relay-only.** `DirectSendsAllowed => _directSendsBypassTunnel && !ForceRelay && ActiveTransport == Udp` gates `SendFrameAsync`, `RawSendTarget` and therefore the dual-copy HsInit fallback — a tcp node sends one copy, via the link, and **zero UDP datagrams** (no `WhoAmI`, no direct/candidate sends; pinned by tests). Peer-to-peer TCP does not exist; a tcp node's exit traffic always transits the server.
- **Link lifecycle.** After every successful (re)registration `RestartDataLink` tears down the old link and starts a supervisor bound to the new token: dial `ServerControlTcp` (socket `TryMark`ed on Linux full tunnel and passed to `ProtectSocket` on Android, both before connect — like the control socket; `NoDelay`, `SO_KEEPALIVE`), send `DataLinkHello` through a `ControlCryptoStream` (sealed when stealth is on), await `DataLinkAccepted` (10 s budget for dial + hello + accept), then run a reader (`HandleDatagramAsync` per frame) and a single writer draining a bounded send queue (1024 frames, drop-oldest — producers never block). A link lost while control stays up is re-dialled with the same token, backoff 1→2→4…30 s; a refusal (close instead of accept) ends the supervisor until the next registration brings a fresh token. Control loss stops the link (it belongs to the dead registration); `DisposeAsync` closes it. While the link is down, frames are dropped and counted — handshake retries and keepalives heal the session.
- **Diagnostics.** Event lines only: `transport: tcp data-link up to …`, `… down (…) — reconnecting in Ns`, `… failed (…) — retrying in Ns`, `… refused by the server — waiting for the next registration`, (no per-frame route trace). The stats heartbeat gains `link tx=… rx=… up|down` and `transport=tcp|udp`, and its `drops … data-link=N` counter carries the link drops; link bytes also count into the wire tx/rx totals (`TrafficCounters.LinkFrameSent/Received`, `DropDataLink`).
- **Trade-offs.** TCP-over-TCP: helps where loss is UDP-specific (policing, aggressive UDP NAT timeouts), can be worse than UDP on randomly lossy links (outer head-of-line blocking + double retransmission); all of a node's peers share one stream. See [deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport).

## Client (`idnet-client-linux`)

The Linux **`idnet-client-linux`** client binary (separate from the server's `idnet-server`); on first connect the
`Engine` runs the exact lifecycle below:

```bash
# a web-UI-generated config file (carries the node key + network PSK + server/ports + network id):
sudo idnet-client-linux --config office-phone.json --web off

idnet-client-linux cleanup-routing                          # remove full-tunnel ip rules/table left behind (crash recovery)
```

With `--config`, identity comes from the config's `nodeKeyHex` (the server-minted key) and the PSK from `pskHex` (the
network's) — nothing else to distribute; the network is the config's. There is no other form: a config without
`nodeKeyHex`/`clientId`/`network` (the removed legacy form) fails `ClientConfig.Parse`, and a profile lacking a node
key or network is refused at connect with a hint to re-import a fresh config.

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

Ctrl+C leaves the mesh (disposes node + closes the fd). Running without privileges fails fast with a clear "need root/CAP_NET_ADMIN" message when TUN creation is refused.

**Overlay-IP reassignment.** The server allocates overlay IPs from an in-memory counter, so a server restart hands out *different* addresses on (re)registration (a quick eviction+rejoin without a server restart instead gets the same IP back from the short lease). A long-lived client process therefore watches `MeshNode.OverlayIp`: when a (re)registration assigns a new one, the client re-runs the `ip addr add … / route replace …` wiring for it. The old address is left on the interface — harmless, and peers whose directory is not yet updated keep reaching the node on it. Without this, a node would silently keep only its pre-restart IP after the server comes back and become unreachable to the mesh under its new address.

## Presence notifications (`PeerPresenceChanged`) & roster

The agent raises `event Action<MeshPresence>` for peers as seen through the directory:
- **Joined=true** on first sight of a peer id (a `PeerJoined` whose id isn't already in `_peers`). Later `PeerJoined`s for a known id are endpoint refreshes and stay silent. Peers learned from the initial `Registered.Peers` snapshot predate this node, so they don't announce either.
- **Joined=false** on `PeerLeft`, which now also removes the peer from `_peers`/`_ipToNode`.

Each `MeshPresence` carries the peer's device hostname as `Name`. The desktop client subscribes and logs `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left` (web UI log panel + stderr), falling back to a short node id when unnamed. Right after joining it also calls `GetPeers()` (a snapshot of `(NodeIdHex, Name, OverlayIp)`) to print the **full list of already-connected devices** by name — sourced from the server's `Registered.Peers`. Closing a node (`DisposeAsync`) closes its control socket so the server observes the departure and broadcasts `PeerLeft` to everyone else.

## Exit node & full tunnel

The gateway advertises itself with `Register.Gateway=true`; the server stores it on the `Member`, carries it in every directory entry (`PeerEntry.Gateway`), and `MeshNode.UpsertPeer` remembers the first such peer as `_gatewayNodeId` (exposed via `HasGateway`).

An exit node is **a mesh member in the gateway role**. The mesh ALWAYS has one: the coordination server runs an
always-on **embedded exit node** (device `exit-node`, `AdvertiseGateway=true` — plan server-embedded-exit-node;
see [server.md](../server/server.md#embedded-exit-node-embeddedexitnode) — its TUN `idnetE%d`, host shape via
`GatewayIface`, `ExitNode.SetupNat()`). External exit clients work alongside it as
just another gateway: `idnet-client-linux --exit-node` advertises the gateway over the control channel like any
other client (its config keypair + TUN). Remote members reach an external gateway by direct UDP or relay; at
startup its host enables forwarding + MASQUERADE for the overlay space (`100.64.0.0/10`) using idempotent iptables
chains. The embedded exit needs no host-side prep beyond the server unit's own grants — and because it rides a
loopback relay-only data-link, it is immune to direct-path problems (FM4-class) by construction.

A full-tunnel member (`MeshNode.Options.FullTunnel=true` — every desktop **consumer** connection BY DEFAULT (the exit-node role and the machine-wide [mesh-only mode](../features/exit-routing/mesh-only-mode.md) are excluded — see below), or the Android client's "full tunnel" switch) differs from a split one in two ways:
- **Data plane** — in `OnTunPacketAsync`, a packet whose destination is not a known mesh overlay IP is routed to the advertised gateway peer (encrypted over that session) instead of dropped. The gateway host itself forwards + NATs those packets out its WAN (`ip_forward=1` + MASQUERADE); return traffic re-enters via conntrack and routes back through `idnetN`.
- **Loop avoidance** — idnet stamps `SO_MARK = MeshNode.SocketMark` on its own control (TCP), data-plane (UDP) and — tcp transport — data-link (TCP) sockets, so the kernel can steer them around the TUN. The client sets up policy routing: table 200 holds `<overlay>/16 + default via <tun>`, an `fwmark … lookup main` rule sends idnet's marked traffic out the real gateway, and a lower-priority rule points everything else at table 200. Teardown (Ctrl+C / systemd `ExecStopPost=idnet-client-linux cleanup-routing`) removes those rules without touching the main routing table.

Requires root/`CAP_NET_ADMIN`. The exit node sees tunneled plaintext — foreign-name DNS queries ride it too in the
default `system` mode (ordinary :53 traffic through the tunnel; [client DNS
modes](../features/system-dns/client-dns-modes.md)). The exit serves no DNS itself.
With the embedded exit this decryption point IS the server process (see
[security-and-limitations.md](security-and-limitations.md) for the accepted trust-model change); exit traffic also
transits the server twice (public in → relay → loopback data-link out), so CPU per frame roughly doubles versus a
remote gateway ([deploy-run.md](../guides/deploy-run.md) sizing note). Experimental — validated in-process, not
against every NAT/firewall combination.

## Multiple exit nodes & selection

A mesh always has at least ONE exit node — the server's embedded one (device `exit-node`, above). Additional exits are external devices running the client's gateway role, each just another host:

```bash
sudo idnet-client-linux --config gw-ru.json --exit-node        # on VPS "gw-ru" — an ADDITIONAL exit beside the server's built-in one
sudo idnet-client-linux --config gw-eu.json --exit-node        # on VPS "gw-eu"
```

`--exit-node` sets `Options.AdvertiseGateway=true` (the node announces `Register.Gateway=true`) and runs
`ExitNode.SetupNat()` once the overlay IP is up: idempotent `IDNET`/`IDFWD` iptables chains + `ip_forward`,
MASQUERADE over `100.64.0.0/10` (the whole CGNAT range, so any future re-addressing is covered too).

An exit-node does **not** install full-tunnel policy routing for its own host: the Engine skips `SetupFullTunnel`
for `ExitNode` sessions and passes `FullTunnel=false` to MeshNode (basic TUN addressing — overlay /16 in the main
table — plus NAT/forwarding still apply). Without that exclusion, packets it writes into its TUN while forwarding
other members' traffic would match the priority-100 rule, get re-routed back out through this node's own mesh and
re-exit via whatever gateway *its* `PickExitPeer()` auto-picks — silently blackholing "switched" egress onto a
different exit. (Regression of 2a03b3f, which made full tunnel unconditional for every desktop connection.)

A desktop [mesh-only](../features/exit-routing/mesh-only-mode.md) consumer session does the same for the opposite
reason — zero host footprint: the Engine skips `SetupFullTunnel`/`SetupLocalExitBase`, never creates the per-destination
routers, and passes `FullTunnel=false`, so only the interface's overlay-subnet route exists and peers are reachable by
overlay IP alone.

Full-tunnel clients choose which one to use: `PickExitPeer()` resolves *preferred* (set at connect time via
`Options.PreferredGatewayNodeId`, or live via `SetPreferredGateway(nodeIdHex?)`) → anchored gateway (`_gatewayNodeId`,
the first seen) → any available → none. A runtime switch needs no reconnect — the preference is re-evaluated for every
outbound packet, so the server stores the per-client preference. DNS does not follow the selection — foreign-name
egress is each client's own DNS mode ([client DNS modes](../features/system-dns/client-dns-modes.md)). When the preferred gateway leaves (`PeerLeft`) its
preference clears and traffic falls back automatically. The desktop web UI exposes an "Exit node" dropdown on the Connection card
(`GET /api/gateways`, `POST /api/gateway/select` — see [desktop-client.md](../clients/desktop-client.md#exit-node-selection)) and Android a spinner on the main screen (see [android-client.md](../clients/android-client.md)); with no preference set, behavior is exactly as before. Client full-tunnel sessions hand the node hooks that wrap this order (none of them on the server's embedded exit, exit-node sessions or Mesh only): `Options.FlowGatewayFor` — the exit node a flow's app group names (plan traffic-rules-app-groups; only for non-DNS IPv4 TCP/UDP packets, parsed allocation-free by `IpV4.TryFlow` into a `FlowKey`, skipped for destinations inside a live advertised LAN subnet; the later fragments of a datagram whose first fragment it routed follow that node through `FragmentAffinity`) — then the matched domain rules (`RuleGatewaysFor`) ahead of the preference and the policy candidates (`GatewayCandidatesFor`) after it; independent of the hooks, the advertiser of a LAN subnet containing the destination ([LAN access](../features/exit-routing/lan-subnet-access.md)) is picked right after the rules, before the preference ([route modes](../features/exit-routing/route-modes.md#engine-gating)). The chain-connection feature that once let clients hop through two servers was removed in favor of this selection model — there are no nested TUNs or multi-hop profiles anymore.

## Heartbeat & reconnect (control channel)

Idle TCP control links die silently behind intermediate NATs (~30-60 s), which used to evict quiet members (`PeerLeft` churn). The protocol now carries `ControlPing`/`ControlPong`:

- **Node** — a supervisor task owns the control stream: it reads directory frames, and whenever no frame arrives within 15 s it sends a `ControlPing`. Every received frame (incl. Pongs) refreshes a liveness clock; if nothing arrives for 60 s (~3 missed pings + margin) the link is treated as half-open — blackholed TCP never errors on its own, only silence reveals it — and the node reconnects with capped exponential backoff (1→2→4…max 30 s), re-registering against the server. Exactly one read stays in flight per stream; abandoning a pending read attaches a fault-observer so dead-link detection can't leak unobserved exceptions. OS-level `SO_KEEPALIVE` is enabled as a backstop.
- **Heartbeat RTT** (plan client-web-ui-server-ping — purely additive observation, cadence and liveness untouched): the send tick is stamped only after a successful `ControlPing` write, and the `ControlPong` arm — which otherwise just keeps the liveness clock — turns the stamp's age into the round trip. One pong consumes one stamp (`_pingSentTicks`, 0 = none outstanding), so a pong is attributed to exactly one heartbeat; the outstanding stamp is cleared wherever the link is declared lost (`NoteLinkLost`) and again before the freshly (re)connected stream is adopted, so the first pong after a reconnect is never attributed to a dead link and a failed ping write can never start the clock. Samples land in a drop-oldest ring of the last 12 (≈3 min at the default cadence); `MeshNode.ControlRtt` snapshots it thread-safe: `ControlRttSample(double? LastMs, double? AvgMs, double? JitterMs, DateTime? AtUtc)` — `Avg` = ring mean, `Jitter` = the ring's mean absolute deviation, both null until ≥2 samples, `AtUtc` = when the last sample landed, the whole snapshot null until the first sample; a backward system-clock step is discarded rather than poisoning the ring. Hosts read it for the stats frame ([desktop-client.md](../clients/desktop-client.md#traffic-and-link-statistics-statsstore)). `MeshNode.Options.PingInterval` (test knob, same pattern as `KeepaliveInterval`) shrinks the 15 s cadence for tests — null/absent keeps production behaviour byte-identical.
- **Server** — replies to every ping with a Pong, stamps `Member.LastSeenUtc` on any frame, and runs a presence reaper that evicts members silent longer than the timeout (default 45 s; configurable for tests). Eviction goes through the normal departure path (`PeerLeft` broadcast + `PresenceChanged`). A member's own connection close only removes it if its socket is still the bound one — reconnecting nodes and already-reaped entries are never double-counted.
- **Server shutdown** closes live control connections so nodes observe EOF immediately instead of waiting out a dead link.




