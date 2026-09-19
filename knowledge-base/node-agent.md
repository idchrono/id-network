# Node agent (`MeshNode`)

Runs on every device in the mesh: owns the TUN interface, establishes encrypted sessions to peers, moves packets between the kernel stack and UDP, and falls back to relay when a direct path isn't available. Engine: `src/IdNet.Core/MeshNode.cs`; on Linux driven by the **`idnet-desktop`** client's `Engine` (`src/IdNet.Desktop/Engine.cs`, headless via `--config FILE`), on macOS by `IdNet.Mac`, and on Android by the `VpnService` (see [android-client.md](./android-client.md)).

## Lifecycle (`StartAsync`)

1. Connect TCP control socket to the server; send `Register` with a PSK MAC over our identity.
2. Read the first reply — must be `Registered{AssignedIp, Peers[]}` → store `OverlayIp`, populate peer directory (and an overlay-IP→nodeId map for fast TUN lookup).
3. Launch background loops and **return** (so callers can proceed):
   - `_tun.RunAsync(OnTunPacket…)` — the data-plane driver,
   - `UdpReceiveLoopAsync` — inbound frames → decrypt → write to TUN,
    - `ControlReadLoopAsync` — apply `PeerJoined` / `PunchHint`,
    - `WhoAmILoopAsync` — send a `WhoAmI` probe immediately, then every 10 s,
    - `KeepaliveSweepAsync` — every 20 s: encrypted keepalive to idle sessioned peers, plaintext Pings around in-flight handshakes, stale-session teardown.

The UDP socket is bound to an ephemeral local port in the constructor (so receives work and `WhoAmI` reports a real address).

## TUN device (`Tun.cs`)

- **`LinuxTun`** — opens `/dev/net/tun`, issues `ioctl(TUNSETIFF)` with flags `IFF_TUN | IFF_NO_PI` (raw IP packets, no extra header), then does blocking `read()`/`write()`. The reader runs on a dedicated long-running thread so it never starves the ThreadPool; `Dispose()` closes the fd, which unblocks the pending read. Requires **root or CAP_NET_ADMIN**.
- **Fault isolation** — `MeshNode` wraps the packet callback so an exception inside one packet's handling (e.g. a queued `SocketException` when the kernel reports an ICMP port-unreachable for a frame sent to a dead endpoint) is logged and skipped, never allowed to kill the reader loop: the control plane staying green must not hide a silent data-plane death.
- **`LoopbackTun`** — an in-memory pair (via `System.Threading.Channels`) used by tests and single-host experiments with no privileges: writing to one end makes the packet readable on the other.

## Outbound path: TUN → encrypted UDP (`OnTunPacketAsync`)

```mermaid
flowchart TD
    P[packet from TUN] --> FT{full tunnel?}
    FT -- yes --> OBS[DomainRouter.Observe:<br/>learn IP→domain from DNS]
    OBS --> D{dst maps to a peer?}
    FT -- no --> D
    D -- yes --> S{session ready?}
    D -- "no, full tunnel / configured resolver" --> X[PickExitPeer:<br/>rule → default → first → any]
    D -- "no, not tunneled" --> DROP[ignore, not our mesh]
    X --> S
    S -- no --> Q[buffer packet; start handshake HsInit]
    S -- yes --> E[CipherState.Seal → Data frame]
    E --> R[path selection below]
```

`ExtractDestination` reads the IPv4 destination at header offset 16 (IPv4-only in this MVP). If no session exists yet, the packet is queued and a handshake begins; once it completes, `FlushQueueAsync` drains buffered packets as Data frames.

## Inbound path: UDP → TUN (`UdpReceiveLoopAsync`)
Parses the envelope and dispatches `HsInit` / `HsReply` / `Data` / `Ping` / `Pong`. Each packet is processed inside a `try/catch (CryptographicFailure)` so one forged or malformed frame can never kill the receive loop. Established-session data is decrypted with that peer's recv `CipherState`; on success it's written straight to the TUN. A zero-length decrypted payload is a keepalive probe, not an IP packet — it is answered in kind and never handed to the stack.

## Session establishment
- **Initiator** (`StartHandshakeAsync`): `Handshake.Initiate(ourPriv, peerPub)`, store `Pending`, send `HsInit`. On `HsReply`: `Pending.Complete(m2)` → set Send/Recv ciphers → flush queue. An attempt that never gets an `HsReply` (dropped packet, peer still starting, stale/dead endpoint) is abandoned and re-initiated on the next outbound packet once it is older than 8 s — a single lost first attempt must not wedge the peer pair forever. A placeholder peer whose static key the directory hasn't delivered yet is skipped (nothing to authenticate against) until `UpsertPeer` adopts the real key.
- **Responder** (`OnHandshakeInit`): `Handshake.Respond(m1, ourPriv)` (throws on forged input → dropped) → set ciphers → reply `HsReply`. If the frame arrived directly (source ≠ server UDP endpoint), that source is recorded as a confirmed direct path (`DirectEp`) — this is also how a node whose directory entry was learned through NAT learns a sender's real address: the sender's first direct frame carries the truth in its source field.
- **Stale-session recovery** (`KeepaliveSweepAsync`): a session where authenticated replies stopped while we keep sending (peer restarted — its replay window/keys reset, so every frame now fails its AEAD silently forever) is torn down after ~60 s (3× the 20 s keepalive interval): ciphers and `DirectEp` dropped, the next packet re-handshakes over the current directory endpoints. The sweep also probes: idle session-ready peers get an encrypted empty-payload Data keepalive; peers with a handshake in flight get plaintext Pings to keep NAT bindings and hole punches warm.
- **Responder** (`OnHandshakeInit`): `Handshake.Respond(m1, ourPriv)` (throws on forged input → dropped) → set ciphers → reply `HsReply`. If the frame arrived directly (source ≠ server UDP endpoint), that source is recorded as a confirmed direct path (`DirectEp`) — this is also how a node whose directory entry was learned through NAT learns a sender's real address: the sender's first direct frame carries the truth in its source field.

## Path selection & relay fallback (`SendFrameAsync`)
For each outbound frame, in priority order:

1. **`ForceRelay`** set → always send to the server (used by tests; also a manual "relay-only" mode).
2. peer has `DirectEp` (a confirmed direct endpoint) → send there directly.
3. peer has directory endpoints but none confirmed yet → try the **most recently learned** non-loopback candidate directly (endpoints are only appended, so after a peer restarts its fresh address beats stale entries that would blackhole frames).
4. otherwise → send to the **server**, which relays it verbatim by `dstId`.

The receiving code is identical regardless of path — relay transparency lives entirely in routing, not new message types (see [wire-protocol.md](./wire-protocol.md)).

## Client (`idnet-desktop`)

The Linux **`idnet-desktop`** client binary (separate from the server's `idnet-server`); on first connect the
`Engine` runs the exact lifecycle below:

```bash
# a web-UI-generated config file (carries the node key + network PSK + server/ports + network id):
sudo idnet-desktop --config office-phone.json --web off

idnet-desktop cleanup-routing                          # remove full-tunnel ip rules/table left behind (crash recovery)
```

With `--config`, identity comes from the config's `nodeKeyHex` (the server-minted key) and the PSK from `pskHex` (the
network's) — nothing else to distribute; the network is the config's. There is no other form: a config without
`nodeKeyHex`/`clientId`/`network` (the removed legacy form) fails `ClientConfig.Parse`, and a profile lacking a node
key or network is refused at connect with a hint to re-import a fresh config.

The client logs everything to its ring buffer (web UI log panel + stderr for a service/journal): connect/disconnect,
mesh up with the assigned overlay IP, `[mesh] + <name> joined` presence events, and `[diag]` event diagnostics —
handshake establishment, unanswered-handshake retries and failures, stale-session teardown, control-plane reconnects,
throttled exit-routing decisions, and a per-minute UDP counter heartbeat (`stats: udp tx=… rx=…, peers=…, control=…`).
Per-packet send/recv lines are deliberately NOT logged: on a busy mesh they flood the log and load the system — traffic
volume stays visible in the stats heartbeat's tx/rx counters. This is the first thing to look at when a member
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

The simplest exit is **the server itself**: `idnet-server --exit-node` runs an embedded gateway node inside the coordination process — its own keypair (`--gateway-key`, default `/var/lib/idnet/server-gateway-key.json`) and TUN (`idnetgw%d`), registered over loopback with `AdvertiseGateway=true`. Remote members reach it through relay: `SendFrameAsync` never direct-sends to loopback endpoints (they would blackhole a remote sender; relaying reaches the embedded gateway fine). At startup the server enables forwarding + MASQUERADE for `100.64.0.0/16` using the same idempotent chains as `install-service.sh server --exit-node`.

When a member runs with `--full-tunnel`, its `Options.FullTunnel=true` changes two things:
- **Data plane** — in `OnTunPacketAsync`, a packet whose destination is not a known mesh overlay IP is routed to the advertised gateway peer (encrypted over that session) instead of dropped. The gateway host itself forwards + NATs those packets out its WAN (`ip_forward=1` + MASQUERADE); return traffic re-enters via conntrack and routes back through `idnetN`.
- **Loop avoidance** — idnet stamps `SO_MARK = MeshNode.SocketMark` on its own control (TCP) and data-plane (UDP) sockets, so the kernel can steer them around the TUN. The client sets up policy routing: table 200 holds `<overlay>/16 + default via <tun>`, an `fwmark … lookup main` rule sends idnet's marked traffic out the real gateway, and a lower-priority rule points everything else at table 200. Teardown (Ctrl+C / systemd `ExecStopPost=idnet-desktop cleanup-routing`) removes those rules without touching the main routing table.

Requires root/`CAP_NET_ADMIN`. The exit node sees tunneled plaintext; DNS is not force-tunneled. Experimental — validated in-process, not against every NAT/firewall combination.

## Multiple exit nodes & exit routing (`RoutingPolicy`)

A network may have SEVERAL exit nodes — each a device (or the server) running with the gateway role. A second one is
just another VPS:

```bash
sudo idnet-desktop --config gw-ru.json --exit-node        # on VPS "gw-ru"
sudo idnet-desktop --config gw-eu.json --exit-node        # on VPS "gw-eu"
```

`--exit-node` sets `Options.AdvertiseGateway=true` (the node announces `Register.Gateway=true`) and runs
`ExitNode.SetupNat()` once the overlay IP is up: idempotent `IDNET`/`IDFWD` iptables chains + `ip_forward`,
MASQUERADE over `100.64.0.0/10` (the whole CGNAT range, so multi-network clients are covered too). The server's
`--exit-node` path uses the same helper.

**Which exit carries which traffic** is the network's **exit-routing policy** (`RoutingPolicy`), edited per network in
the server's web UI ("Exit routing" card; exits are the devices badged `exit` there) or `PUT /api/networks/{id}/routing`:
a `defaultExit` plus ordered rules (`zone`/`domain` suffix → exit name; first match wins; max 100). The server persists
it (networks.json), delivers it in `Registered.Routing` at registration, and broadcasts `RoutingUpdated` on every
change — members re-route from the next packet, no reconnect.

The client decides per packet in `MeshNode.PickExitPeer` (full-tunnel mode), because packets carry IPs, not domains:

1. **Learn domains passively** — `DomainRouter.Observe` watches the DNS that already rides the tunnel (queries AND
   answers; the answer's question section names the domain its A records belong to). It keeps a TTL-bounded
   (30 s…24 h), size-bounded (16 domains/IP, 8192 entries) `IP → domain(s)` map. Nothing is synthesized or
   intercepted; what it cannot see (DoH/DoT to :443) simply has no domain and takes the default exit.
2. **Pick** — the first policy rule matching a learned domain names an exit; else the policy's `defaultExit`; else the
   first advertised exit (the legacy single-exit anchor); a named exit that is not in the directory or has no live
   session fails over down that chain. An exit is "usable" = session ready AND not stale — so failover is decided on
   real reachability, not the first blackholed packet: `MeshNode` opens gateway sessions **proactively**
   (`ProactiveGatewayHandshake` on first sight + keepalive-sweep retries) instead of waiting for traffic.
3. `GetExits()` snapshots the advertised exits (name, overlay IP, which one is the current default, session state)
   for the client web UIs; routing decisions are logged through a 30 s per-message throttle (`LogRoutingThrottled`).

When a named exit dies (VPS down, agent crash) its `PeerLeft`/re-registration churn is handled by the same chain: the
rule keeps naming it, the failover carries its traffic on the default until the exit's supervisor (or a restarted
service with the same key) re-joins and re-handshakes.

## Heartbeat & reconnect (control channel)

Idle TCP control links die silently behind intermediate NATs (~30-60 s), which used to evict quiet members (`PeerLeft` churn). The protocol now carries `ControlPing`/`ControlPong`:

- **Node** — a supervisor task owns the control stream: it reads directory frames, and whenever no frame arrives within 15 s it sends a `ControlPing`. Every received frame (incl. Pongs) refreshes a liveness clock; if nothing arrives for 60 s (~3 missed pings + margin) the link is treated as half-open — blackholed TCP never errors on its own, only silence reveals it — and the node reconnects with capped exponential backoff (1→2→4…max 30 s), re-registering against the server. Exactly one read stays in flight per stream; abandoning a pending read attaches a fault-observer so dead-link detection can't leak unobserved exceptions. OS-level `SO_KEEPALIVE` is enabled as a backstop.
- **Server** — replies to every ping with a Pong, stamps `Member.LastSeenUtc` on any frame, and runs a presence reaper that evicts members silent longer than the timeout (default 45 s; configurable for tests). Eviction goes through the normal departure path (`PeerLeft` broadcast + `PresenceChanged`). A member's own connection close only removes it if its socket is still the bound one — reconnecting nodes and already-reaped entries are never double-counted.
- **Server shutdown** closes live control connections so nodes observe EOF immediately instead of waiting out a dead link.




