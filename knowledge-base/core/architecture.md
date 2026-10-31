---
type: Architecture
title: System architecture
description: 'High-level system overview: server and client binaries, components, two-plane design (UDP or TCP data-link data plane), threading model, overlay addressing.'
tags: [architecture, overview]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-31T18:49:13Z }
sources:
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
---

# Architecture

## Big picture

idnet ships as a Linux server + client pair (plus an Android client) built from a shared core:

- **Coordination server** (`src/IdNet.Server` → `idnet-server`; engine `src/IdNet.Core/Coordination/CoordinationServer.cs`) — a small always-on service on a host with a public IP. It never sees plaintext traffic; it only (a) keeps the member directory, (b) hands out overlay IPs, (c) helps nodes discover their own public endpoint and each other's endpoints, (d) relays encrypted frames when a direct path can't be used, and (e) hosts the embedded web admin UI (per-device clients). Clients are minted in that UI: each gets a server-generated X25519 node key and a record in `clients.json` (`ClientStore`), which is what registration and revocation key off. DNS is none of its business — every client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)).
- **Node agent** (engine `src/IdNet.Core/Mesh/MeshNode.cs`; on Linux the `idnet-client-linux` binary's `Engine`, headless via `--config FILE`) — runs on every device in the mesh. It owns a TUN interface, encrypts/decrypts packets to peers, and decides per peer whether to send directly or via the relay. It takes its identity + credentials from a web-UI-generated config file (`--config`: node key + network PSK + network id) — there is no local-keypair fallback.

The Android client (`src/IdNet.Client.Droid`) reuses `MeshNode` unchanged (`VpnService`); see [android-client.md](../clients/android-client.md). The desktop clients share one application layer, `src/IdNet.Client.Core` (profiles, the tunnel `Engine`, CLI and web UI), behind an OS seam (`IClientPlatform`): `src/IdNet.Client.Linux` is its Linux implementation (`idnet-client-linux` — `LinuxTun`, ip/iptables routing + exit-node NAT; consumer connections are full tunnel, the exit-node role routes its host normally) and `src/IdNet.Client.Mac` its Darwin one (`idnet-client-mac` — `MacTun`/utun, ifconfig/route, pf); see [desktop-client.md](../clients/desktop-client.md) and [macos-client.md](../clients/macos-client.md).

```
        ┌────────────┐   control (TCP/JSON)    ┌───────────────────┐
        │  Node A    │◄───────────────────────►│                   │
        │ TUN+session│                         │  Coordination     │
        └─────┬──────┘                         │  Server           │
              │ data (UDP, encrypted)          │ registry/whoami   │
   direct UDP │ or via relay                    │ punch-hints/relay │
              ▼                                 └────────▲──────────┘
        ┌────────────┐                                   │ control
        │  Node B    │◄───────────────────────────────────┘
        │ TUN+session│         data (UDP, encrypted)
        └────────────┘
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
Node ↔ server only. Reliable, easy to reason about through NATs/firewalls. Carries registration, the peer directory, and hole-punch hints. Framing and message shapes are in [wire-protocol.md](wire-protocol.md). The node connects once at startup (`MeshNode.StartAsync`) and keeps the socket open; `ControlReadLoopAsync` applies incremental updates (`PeerJoined`, `PunchHint`).

### Data plane — UDP with a fixed envelope
Node ↔ node (and server relay for fallback). Every datagram is `[magic|type|srcId16|dstId16|body]`. Because the destination id is always present, **one** UDP socket multiplexes every peer *and* can be relayed by the server verbatim — there is no separate "relay" message type. Details in [wire-protocol.md](wire-protocol.md).

**Optional carrier: TCP data-link** (plan tcp-data-transport). A machine-wide, manual `transport = tcp` choice sends the same datagrams, byte for byte, as `[u16 len][datagram]` frames over a dedicated TCP connection to the server (same port as control, opened with a `data-link` hello carrying the `Registered.DataToken`). Such a node never sends UDP and never goes direct — every frame is relayed by the server, which picks link or UDP per destination. A server without support omits the token and the node silently stays on UDP. See [node-agent.md](node-agent.md#data-plane-transport-udp--tcp-data-link).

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
- `ControlReadLoopAsync` — applies directory/punch updates;
- `WhoAmILoopAsync` — re-probes our public endpoint every 10 s so peers keep a reachable address (tcp transport: no probe, heartbeat only);
- tcp transport only: the data-link supervisor — one reader feeding the same dispatch as `UdpReceiveLoopAsync`, one writer draining a bounded drop-oldest queue, reconnect with backoff.

Shared per-peer state (session ciphers, pending handshake, output queue) is guarded by locking on the peer object during transitions.

## End-to-end: first packet from A to B

```mermaid
sequenceDiagram
    participant App as Local app → TUN(A)
    participant A as MeshNode A
    participant S as CoordinationServer
    participant B as MeshNode B

    Note over A,B: Both nodes registered earlier; server knows each other's<br/>observed UDP endpoint and broadcast it in the directory.
    App->>A: IPv4 packet, dst = 100.64.x.y (B)
    A->>A: OnTunPacket → map overlay IP to peer B
    Note over A,B: No session yet → buffer packet, start handshake
    A->>B: HsInit (Noise m1) — direct if endpoint known, else via S relay
    B->>A: HsReply (Noise m2)
    Note over A,B: Both derive matching transport keys; buffered packets flushed as Data frames
    A->>B: Data frame (ChaCha20-Poly1305)
    B->>App: decrypt → write to TUN(B)
```

If a direct UDP path is unavailable, `MeshNode.SendFrameAsync` sends the same envelope to the server instead; the server forwards it verbatim to `dstId`'s observed endpoint. The receiving code is identical either way — relay transparency lives entirely in routing, not in new message types. See [node-agent.md](node-agent.md#path-selection--relay-fallback-sendframeasync).

## Overlay addressing

Every member gets an IPv4 from the hosted network's overlay subnet — `100.64.0.0/16` (the CGNAT range Tailscale also uses; the server hosts exactly this one `default` network) — assigned sequentially by the server starting at `.1`. The subnet is routed through each node's TUN (`ip route replace 100.64.0.0/16 dev idnetN`). Because a TUN device carries raw IP packets (no Ethernet/ARP), one aggregate route suffices — the agent demultiplexes by destination address to pick the peer session.
