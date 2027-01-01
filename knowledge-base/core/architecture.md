---
type: Architecture
title: System architecture
description: 'High-level system overview: server and client binaries, components, two-plane design (UDP or TCP data-link data plane), threading model, overlay addressing.'
tags: [architecture, overview]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2027-01-01T00:05:17+05:00 }
---

# Architecture

## Big picture

idnet ships as a Linux server + client pair (plus Android and OpenWrt router clients) built from a shared core:

- **Coordination server** (`src/IdNet.Server` → `idnet-server`; engine `src/IdNet.Core/Coordination/CoordinationServer.cs` — a façade over the collaborators `ServerContext` / `RegistryGate` / `UdpRelay` / `DataLinkServer` / `ControlConnectionHandler`) — a small always-on service on a host with a public IP. Its relay never sees plaintext traffic; it only (a) keeps the member directory, (b) hands out overlay addresses (an IPv4 and an IPv6 per member), (c) learns each node's public UDP endpoint (`WhoAmI` and every relayed frame), (d) relays encrypted data-plane frames between members — with one bypass: members on a shared local subnet may hand frames directly to each other over the LAN-direct lane, the relay never sees those — and (e) hosts the embedded web admin UI (per-device clients). Its embedded mesh node is also the mesh's **built-in internet exit**: once that device record is approved, the host decrypts and NATs the exit traffic members send it (see [security-and-limitations](security-and-limitations.md#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes)) — the relay path itself still carries ciphertext only. Clients are minted in that UI: each gets a server-generated X25519 node key and a record in `clients.json` (`ClientStore`), which is what registration and revocation key off. Every node talks to the server through its own **Noise IK session** (the server's static key lives in `<data>/server-key.json`): control, UDP and data-link traffic are sealed under per-client keys, and the relay opens each frame with the sender's session and re-seals it with the recipient's ([PROTOCOL.md](PROTOCOL.md#session-layer-client--server)). DNS is none of its business — every client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)).
- **Node agent** (engine `src/IdNet.Core/Mesh/MeshNode.cs` — a façade over the collaborators `MeshNodeContext` / `PeerDirectory` / `EgressRouter` / `ExitProber` / `DataLinkPump` / `ControlPlaneLink`; on Linux the `idnet-client-linux` binary's `Engine` (`src/IdNet.Client.Core/Tunnel/Engine.cs` — likewise a façade over the collaborators `EngineContext` / `DnsGate` / `ConnectionSupervisor` / `TeardownCoordinator` / `SessionPump` / `RouteTracePass` — its size is final: `ConnectCore` stays on the façade, the keep-list the accepted end-state ([desktop-client](../clients/desktop-client.md#the-engine-façade--settled-end-state))), headless via `--config FILE`) — runs on every device in the mesh. It owns a TUN interface, encrypts/decrypts packets to peers, and sends every frame through the server relay. It takes its identity + credentials from a web-UI-generated config file (`--config`: node key + the server's public key + network id) — there is no local-keypair fallback.

The Android client (`src/IdNet.Client.Droid`) reuses `MeshNode` unchanged (`VpnService`); see [android-client.md](../clients/android-client.md). The desktop clients share one application layer, `src/IdNet.Client.Core` (profiles, the tunnel `Engine`, CLI and web UI), behind an OS seam (`IClientPlatform`): `src/IdNet.Client.Linux` is its Linux implementation (`idnet-client-linux` — `LinuxTun`, ip/iptables routing + exit-node NAT; consumer connections are full tunnel, the exit-node role routes its host normally) and `src/IdNet.Client.Mac` its Darwin one (`idnet-client-mac` — `MacTun`/utun, ifconfig/route, pf); see [desktop-client.md](../clients/desktop-client.md) and [macos-client.md](../clients/macos-client.md). `src/IdNet.Client.OpenWrt` is its OpenWrt one (`idnet-client-openwrt`, musl aarch64 only dropped the x64 publish — `LinuxTun`, the reused `NetConfig` policy routing plus the LAN-gateway halves (MASQUERADE to the router's own overlay IP + a FORWARD leak guard), the dnsmasq DNS chain and a procd/UCI service; the router joins as an ordinary member and full-tunnels its home LAN, exit-node role and per-app rows refused by name); see [openwrt-client.md](../clients/openwrt-client.md).

```
        ┌────────────┐   control (TCP/JSON)    ┌───────────────────┐
        │  Node A    │◄───────────────────────►│                   │
        │ TUN+session│   data (UDP, encrypted) │  Coordination     │
        │            │◄───────────────────────►│  Server           │
        └────────────┘                         │ registry/whoami   │
                                               │ relay by dstId    │
        ┌────────────┐   data (UDP, encrypted) │                   │
        │  Node B    │◄───────────────────────►│                   │
        │ TUN+session│◄───────────────────────►│                   │
        └────────────┘   control (TCP/JSON)    └───────────────────┘
```

With the optional **tcp** transport a node opens a **third connection** — a second TCP connection to the server's control port, the *data-link* — and carries all of its data-plane frames over it instead of UDP (no LAN-direct either — that lane is UDP-only; the server delivers each frame to its destination over that member's own link or UDP):

```
        ┌────────────┐   control (TCP/JSON)    ┌───────────────────┐   control (TCP/JSON)   ┌────────────┐
        │ Node A     │◄───────────────────────►│  Coordination     │◄──────────────────────►│ Node B     │
        │ (tcp mode) │   data-link (TCP,       │  Server           │   data (UDP) — or B's  │ (udp/tcp)  │
        │            │◄─[u16 len][datagram])──►│  relay by dstId   │◄─ own data-link ──────►│            │
        └────────────┘                         └───────────────────┘                        └────────────┘
```

## The two planes

### Control plane — TCP + length-prefixed JSON
Node ↔ server only. Reliable, easy to reason about through NATs/firewalls. Opens with the session handshake (m1 carries `Register`, m2 `Registered`); every later frame is sealed under the session's tcp keys. Carries registration, the peer directory (no peer addresses) and the 5-minute rekeys. Framing and message shapes are in [wire-protocol.md](wire-protocol.md). The node connects once at startup (`MeshNode.StartAsync`) and keeps the socket open; `ControlReadLoopAsync` applies incremental updates (`PeerJoined`, `PeerLeft`).

### Data plane — UDP with a fixed envelope
Node → server → node: the relay — every frame goes to the server, which forwards it to the destination member. Beside it: Node ↔ Node on a shared LAN — the same envelope unsealed, straight to the peer's LAN address, only for same-subnet peers (see the [data plane paths](#data-plane-paths)). Every inner datagram is `[magic|type|srcId16|dstId16|body]`, sealed on the wire under the sender's session (`[nonce][AEAD(seq ‖ padLen ‖ datagram ‖ pad)]`). Because the destination id is always present, **one** UDP socket multiplexes every peer *and* the server can relay it — open with the sender's session, check `srcId`, re-seal with the recipient's — there is no separate "relay" message type. Details in [wire-protocol.md](wire-protocol.md).

**Optional carrier: TCP data-link**. A machine-wide, manual `transport = tcp` choice sends the same datagrams, byte for byte, as `[u16 len][datagram]` frames over a dedicated TCP connection to the server (same port as control, opened with a `data-link` hello carrying the `Registered.DataToken`). Such a node never sends UDP — every frame is relayed by the server, which picks link or UDP per destination. A server without support omits the token and the node silently stays on UDP. See [node-agent.md](node-agent.md#data-plane-transport-udp--tcp-data-link).

## Components (Core)

| Class | File | Responsibility |
|---|---|---|
| `Crypto` | Crypto.cs | Thin wrappers over vetted primitives: X25519 DH, ChaCha20-Poly1305 AEAD, HKDF-SHA256, SHA-256. No protocol logic here. |
| `Handshake` / `PendingInitiator` | Noise.cs | The XK-like authenticated key exchange (see [crypto-and-handshake.md](crypto-and-handshake.md)). Produces per-direction transport keys + a transcript hash. |
| `CipherState` | CipherState.cs | One direction of an established session: counter-in-frame AEAD with a 64-frame sliding-window replay guard. |
| `KeyPair`, `Identity` | Identity.cs | Long-term X25519 identity; NodeId = first 16 bytes of SHA-256(pubkey); JSON persistence. |
| `Wire` | Wire.cs | UDP envelope encode/parse + compact endpoint encoding. |
| Control DTOs, `ControlFraming` | Control.cs | TCP message records (polymorphic JSON, incl. `rekey-init` / `rekey-ok`), length-prefixed framing. |
| `ControlSession` | ControlSession.cs | Client ↔ server Noise IK session: handshake (Register in m1, Registered in m2), sealed control transport stream, rekey. |
| `SessionKeys`, `SessionCipher`, `DatagramPlane`, `ReplayWindow`, `Tai64N` | SessionKeys.cs, SessionCipher.cs, DatagramPlane.cs, ReplayWindow.cs, Tai64N.cs | Session key schedule, the `[nonce][AEAD(seq ‖ padLen ‖ payload ‖ pad)]` seal (strict seq / 64-entry window), rekeyable datagram planes, handshake timestamps. |
| `NoiseIK`, `Elligator2` | NoiseIK.cs, Elligator2.cs | `Noise_IK_25519_ChaChaPoly_SHA256` with Elligator2-hidden ephemerals (see [crypto-and-handshake.md](crypto-and-handshake.md)). |
| `ITun`, `LinuxTun`, `LoopbackTun` | Tun.cs | Layer-3 virtual interface: real Linux `/dev/net/tun` via ioctl; in-memory pair for tests. |
| `CoordinationServer` | CoordinationServer.cs | The server façade — public surface + startup over the collaborators ServerContext.cs, RegistryGate.cs, UdpRelay.cs, DataLinkServer.cs, ControlConnectionHandler.cs (see [server.md](../server/server.md)). |
| `MeshNode` | MeshNode.cs | The agent façade — public surface + ctor wiring over the collaborators MeshNodeContext.cs, PeerDirectory.cs, EgressRouter.cs, ExitProber.cs, DataLinkPump.cs, ControlPlaneLink.cs (see [node-agent.md](node-agent.md)). |

## Threading model

Nothing is pinned to a specific thread; concurrency comes from independent loops that communicate through concurrent collections (`ConcurrentDictionary`) and per-peer locks. On the **server**: one `AcceptLoopAsync` (the façade) spawns a fire-and-forget `ControlConnectionHandler.HandleControlAsync` per TCP connection, plus a single `UdpRelay.UdpLoopAsync`; a connection whose first frame is a `data-link` hello becomes a `DataLinkServer.DataLinkLoopAsync` (reader) with its own writer task draining a bounded per-link queue. Registry mutations take the `ServerContext.Gate` lock (the former `_gate`); broadcasts are best-effort (a vanished peer is cleaned up by its own read loop).

On a **node**, after registration completes (`StartAsync` returns), these run concurrently:
- the TUN reader — on Linux a dedicated thread inside `LinuxTun.RunAsync` (so it never starves the ThreadPool), blocked in `poll()` on the TUN descriptor and a wake eventfd that `Dispose` (or the token) signals before the descriptor is closed ([node-agent](node-agent.md#tun-device-tuncs));
- `UdpReceiveLoopAsync` — decrypts inbound frames and writes them into the TUN;
- `ControlReadLoopAsync` — applies directory updates;
- `WhoAmILoopAsync` — re-probes our public endpoint every 10 s so the server's relay target for us stays fresh (tcp transport: no probe, heartbeat only);
- tcp transport only: the data-link supervisor — one reader feeding the same dispatch as `UdpReceiveLoopAsync`, one writer draining a bounded drop-oldest queue, reconnect with backoff.

Shared per-peer state (session ciphers, pending handshake, output queue) is guarded by locking on the peer object during transitions.

## End-to-end: first packet from A to B

```mermaid
sequenceDiagram
    participant App as Local app → TUN(A)
    participant A as MeshNode A
    participant S as CoordinationServer
    participant B as MeshNode B

    Note over A,B: Both nodes registered earlier (each has its own session with the server); the server knows each one's<br/>observed UDP endpoint (WhoAmI) — peers never learn it.
    App->>A: IPv4 packet, dst = 100.64.x.y (B)
    A->>A: OnTunPacket → map overlay IP to peer B
    Note over A,B: No session yet → buffer packet, start handshake
    A->>S: HsInit (Noise m1), dstId = B
    S->>B: re-sealed for B's session
    B->>S: HsReply (Noise m2), dstId = A
    S->>A: re-sealed for A's session
    Note over A,B: Both derive matching transport keys; buffered packets flushed as Data frames
    A->>S: Data frame (ChaCha20-Poly1305)
    S->>B: re-sealed for B's session
    B->>App: decrypt → write to TUN(B)
```

### Data plane paths

```
relay:      peer ──sealed──▶ server ──re-sealed──▶ peer     (default; every transport; counted in relayed=)
LAN-direct: peer ────────── bare envelope ────────▶ peer     (same subnet; UDP transport; invisible to the server)
```

`MeshNode.SendFrameAsync` sends the envelope to the server (UDP, or the data-link in tcp mode); the server opens it with the sender's session, checks `srcId`, and re-seals the same envelope under the destination's session to `dstId`'s data-link or observed endpoint (the end-to-end payload is untouched). For a UDP node with a same-subnet peer, `Data` is additionally dual-copied as a bare envelope to every on-link LAN candidate until an authenticated frame pins the peer — then it goes direct-only. The receiving code is identical for every carrier — transparency lives entirely in routing, not in new message types. See [node-agent.md](node-agent.md#data-plane-relay--lan-direct-sendframeasync).

## Overlay addressing

The overlay is **dual-stack**: every member gets an address from each of the hosted network's two overlay subnets. The server hosts exactly this one `default` network.

- **IPv4** — `100.64.0.0/16` (the RFC 6598 shared address space), assigned sequentially by the server starting at `.1`, and routed through each node's TUN (`ip route replace 100.64.0.0/16 dev idnetN`).
- **IPv6** — the network's **IPv6 overlay subnet**: a **random unique-local /48 minted per network** (`fd` top byte + 40 random bits, inside `fc00::/7` — the IPv6 overlay *space*, the v6 twin of the CGNAT space `100.64.0.0/10` the IPv4 overlay allocates from). It is minted at first boot and **persisted** in `networks.json` as `ipv6Subnet`, the one field read back: a persisted /48 wins forever (the `server-key.json` pattern), so the network's prefix is stable across restarts while the member's /128 beside it is re-allocated fresh inside it (the restarted allocator re-sequences it), and a different install gets a different prefix — addresses are **not portable across servers**, exactly as with v4. Every member gets an **overlay IPv6 address** — a /128 inside it — allocated sequentially in the subnet's low-order 32 bits (first joiner gets base+1) beside its v4 address; the short lease that survives a quick reconnect carries both halves. The /48 is routed through the TUN beside the node's own /128 (`ip -6 addr add <v6>/128 dev idnetN` + `ip -6 route replace <subnet> dev idnetN`), best effort — a kernel with the v6 stack disabled keeps its working v4 tunnel.

Because a TUN device carries raw IP packets (no Ethernet/ARP), one aggregate route suffices **per family** — the agent demultiplexes by destination address to pick the peer session, reading the TUN packet's IP version nibble first (`MeshNode.OnTunPacketAsync`: 4 → `IpV4.Destination`, 6 → `IpV6.Destination`). The session, envelope and relay layers are **family-agnostic** — no wire change carries a v6 packet — so both families traverse the same relay-first data plane, and a same-subnet peer's [LAN-direct lane](#data-plane-paths) carries either family's envelope alike (the lane's own endpoints stay v4 — advertised LAN subnets are v4-only); only the destination lookup and the [inbound source policy](security-and-limitations.md#inbound-source-ip-anti-spoofing-inboundsourcepolicy) read a different header offset.
