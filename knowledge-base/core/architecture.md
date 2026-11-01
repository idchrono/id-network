---
type: Architecture
title: System architecture
description: 'High-level system overview: server and client binaries, components, two-plane design (UDP or TCP data-link data plane), threading model, overlay addressing.'
tags: [architecture, overview]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-11-01T00:58:13Z }
sources:
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
---

# Architecture

## Big picture

idnet ships as a Linux server + client pair (plus an Android client) built from a shared core:

- **Coordination server** (`src/IdNet.Server` → `idnet-server`; engine `src/IdNet.Core/Coordination/CoordinationServer.cs`) — a small always-on service on a host with a public IP. It never sees plaintext traffic; it only (a) keeps the member directory, (b) hands out overlay IPs, (c) learns each node's public UDP endpoint (`WhoAmI` and every relayed frame), (d) relays every encrypted data-plane frame between members — the data plane is relay-only, clients never send to each other directly, and (e) hosts the embedded web admin UI (per-device clients). Clients are minted in that UI: each gets a server-generated X25519 node key and a record in `clients.json` (`ClientStore`), which is what registration and revocation key off. DNS is none of its business — every client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)).
- **Node agent** (engine `src/IdNet.Core/Mesh/MeshNode.cs`; on Linux the `idnet-client-linux` binary's `Engine`, headless via `--config FILE`) — runs on every device in the mesh. It owns a TUN interface, encrypts/decrypts packets to peers, and sends every frame through the server relay. It takes its identity + credentials from a web-UI-generated config file (`--config`: node key + network PSK + network id) — there is no local-keypair fallback.

The Android client (`src/IdNet.Client.Droid`) reuses `MeshNode` unchanged (`VpnService`); see [android-client.md](../clients/android-client.md). The desktop clients share one application layer, `src/IdNet.Client.Core` (profiles, the tunnel `Engine`, CLI and web UI), behind an OS seam (`IClientPlatform`): `src/IdNet.Client.Linux` is its Linux implementation (`idnet-client-linux` — `LinuxTun`, ip/iptables routing + exit-node NAT; consumer connections are full tunnel, the exit-node role routes its host normally) and `src/IdNet.Client.Mac` its Darwin one (`idnet-client-mac` — `MacTun`/utun, ifconfig/route, pf); see [desktop-client.md](../clients/desktop-client.md) and [macos-client.md](../clients/macos-client.md).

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

With the optional **tcp** transport a node opens a **third connection** — a second TCP connection to the server's control port, the *data-link* — and carries all of its data-plane frames over it instead of UDP (relay-only; the server delivers each frame to its destination over that member's own link or UDP):

```
        ┌────────────┐   control (TCP/JSON)    ┌───────────────────┐   control (TCP/JSON)   ┌────────────┐
        │ Node A     │◄───────────────────────►│  Coordination     │◄──────────────────────►│ Node B     │
        │ (tcp mode) │   data-link (TCP,       │  Server           │   data (UDP) — or B's  │ (udp/tcp)  │
        │            │◄─[u16 len][datagram])──►│  relay by dstId   │◄─ own data-link ──────►│            │
        └────────────┘                         └───────────────────┘                        └────────────┘
```

## The two planes

### Control plane — TCP + length-prefixed JSON
Node ↔ server only. Reliable, easy to reason about through NATs/firewalls. Carries registration and the peer directory (no peer addresses). Framing and message shapes are in [wire-protocol.md](wire-protocol.md). The node connects once at startup (`MeshNode.StartAsync`) and keeps the socket open; `ControlReadLoopAsync` applies incremental updates (`PeerJoined`, `PeerLeft`).

### Data plane — UDP with a fixed envelope
Node → server → node: relay-only — every frame goes to the server, which forwards it to the destination member. Every datagram is `[magic|type|srcId16|dstId16|body]`. Because the destination id is always present, **one** UDP socket multiplexes every peer *and* can be relayed by the server verbatim — there is no separate "relay" message type. Details in [wire-protocol.md](wire-protocol.md).

**Optional carrier: TCP data-link** (plan tcp-data-transport). A machine-wide, manual `transport = tcp` choice sends the same datagrams, byte for byte, as `[u16 len][datagram]` frames over a dedicated TCP connection to the server (same port as control, opened with a `data-link` hello carrying the `Registered.DataToken`). Such a node never sends UDP — every frame is relayed by the server, which picks link or UDP per destination. A server without support omits the token and the node silently stays on UDP. See [node-agent.md](node-agent.md#data-plane-transport-udp--tcp-data-link).

## Components (Core)

| Class | File | Responsibility |
|---|---|---|
| `Crypto` | Crypto.cs | Thin wrappers over vetted primitives: X25519 DH, ChaCha20-Poly1305 AEAD, HKDF-SHA256, SHA-256. No protocol logic here. |
| `Handshake` / `PendingInitiator` | Noise.cs | The XK-like authenticated key exchange (see [crypto-and-handshake.md](crypto-and-handshake.md)). Produces per-direction transport keys + a transcript hash. |
| `CipherState` | CipherState.cs | One direction of an established session: counter-in-frame AEAD with a 64-frame sliding-window replay guard. |
| `KeyPair`, `Identity` | Identity.cs | Long-term X25519 identity; NodeId = first 16 bytes of SHA-256(pubkey); JSON persistence. |
| `Wire` | Wire.cs | UDP envelope encode/parse + compact endpoint encoding. |
| Control DTOs, `Membership`, `ControlFraming` | Control.cs | TCP message records (polymorphic JSON), PSK HMAC auth, length-prefixed framing. |
| `ITun`, `LinuxTun`, `LoopbackTun` | Tun.cs | Layer-3 virtual interface: real Linux `/dev/net/tun` via ioctl; in-memory pair for tests. |
| `CoordinationServer` | CoordinationServer.cs | The server (see [server.md](../server/server.md)). |
| `MeshNode` | MeshNode.cs | The agent engine (see [node-agent.md](node-agent.md)). |

## Threading model

Nothing is pinned to a specific thread; concurrency comes from independent loops that communicate through concurrent collections (`ConcurrentDictionary`) and per-peer locks. On the **server**: one `AcceptLoopAsync` spawns a fire-and-forget `HandleControlAsync` per TCP connection, plus a single `UdpLoopAsync`; a connection whose first frame is a `data-link` hello becomes a `DataLinkLoopAsync` (reader) with its own writer task draining a bounded per-link queue. Registry mutations take `_gate`; broadcasts are best-effort (a vanished peer is cleaned up by its own read loop).

On a **node**, after registration completes (`StartAsync` returns), these run concurrently:
- the TUN reader — on Linux a dedicated blocking thread inside `LinuxTun.RunAsync` (so it never starves the ThreadPool);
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

    Note over A,B: Both nodes registered earlier; the server knows each one's<br/>observed UDP endpoint (WhoAmI) — peers never learn it.
    App->>A: IPv4 packet, dst = 100.64.x.y (B)
    A->>A: OnTunPacket → map overlay IP to peer B
    Note over A,B: No session yet → buffer packet, start handshake
    A->>S: HsInit (Noise m1), dstId = B
    S->>B: relayed verbatim
    B->>S: HsReply (Noise m2), dstId = A
    S->>A: relayed verbatim
    Note over A,B: Both derive matching transport keys; buffered packets flushed as Data frames
    A->>S: Data frame (ChaCha20-Poly1305)
    S->>B: relayed verbatim
    B->>App: decrypt → write to TUN(B)
```

`MeshNode.SendFrameAsync` always sends the envelope to the server (UDP, or the data-link in tcp mode); the server forwards it verbatim to `dstId`'s data-link or observed endpoint. The receiving code is identical for both carriers — relay transparency lives entirely in routing, not in new message types. See [node-agent.md](node-agent.md#relay-only-data-plane-sendframeasync).

## Overlay addressing

Every member gets an IPv4 from the hosted network's overlay subnet — `100.64.0.0/16` (the RFC 6598 shared address space; the server hosts exactly this one `default` network) — assigned sequentially by the server starting at `.1`. The subnet is routed through each node's TUN (`ip route replace 100.64.0.0/16 dev idnetN`). Because a TUN device carries raw IP packets (no Ethernet/ARP), one aggregate route suffices — the agent demultiplexes by destination address to pick the peer session.
