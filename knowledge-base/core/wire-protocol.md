---
type: Reference
title: Wire protocol
description: UDP data-plane envelope and TCP control-plane framing with all message types, fields, and membership MAC.
tags: [protocol, wire-format, udp, tcp]
status: stable
generated: { by: agent/opencode, at: 2026-10-17T16:39:57Z }
sources:
  - id: wire
    resource: src/IdNet.Core/Protocol/Wire.cs
    title: UDP envelope
  - id: control
    resource: src/IdNet.Core/Protocol/Control.cs
    title: control messages + framing
  - id: datalink
    resource: src/IdNet.Core/Protocol/DataLinkFraming.cs
    title: TCP data-link binary framing
---

# Wire protocol

Two planes: a **data plane** (encrypted traffic + handshake — UDP by default, optionally carried over a [TCP data-link](#tcp-data-link-optional-data-plane-carrier) to the server) and a **TCP control plane** (registration/directory/punch). Source of truth: `src/IdNet.Core/Protocol/Wire.cs`, `Control.cs` and `DataLinkFraming.cs`.

> **The server/client split (plan SPLIT) changed NO wire format** — every frame, field and type below is exactly as it
> was. What changed is *server-side policy* only: a node's identity is now frequently a server-minted node key (web-UI
> "Add device"), and registration additionally checks the `clients.json` record (revoked / pubkey match) before the MAC
> is verified against the **network's** PSK (still the shared network secret — see [security-and-limitations.md](security-and-limitations.md)).
> Old clients and new servers interoperate on the `default` network unchanged.

---

## UDP data plane (`Wire`)

Every datagram starts with a fixed 37-byte envelope so one socket can multiplex all peers *and* be relayed by the server without any special message type.

```
offset  size  field
0       4     magic = "IDN1" (big-endian u32 0x4944_4E31)   — cheap filter for foreign traffic
4       1     type (UdpType)
5       16    srcId      — sender NodeId (first 16 bytes of SHA-256(pubkey))
21      16    dstId      — recipient NodeId; server relays by this value
37      ..    body        — type-specific payload
```

`Wire.TryParse` rejects anything shorter than the header or with a bad magic (returns `false`, caller ignores). The body is copied out so receive buffers can be reused.

### Message types (`UdpType`)

| Value | Name | Direction | Body | Handled by node? |
|---|---|---|---|---|
| 1 | `HsInit` | initiator → responder | Noise message **m1** (80 bytes) | yes — runs the handshake as responder; an unanswered attempt is re-initiated after ~8 s |
| 2 | `HsReply` | responder → initiator | Noise message **m2** (48 bytes) | yes — completes the pending initiator |
| 3 | `Data` | either way | a transport frame `[counter u64 BE][ct‖tag]` (`CipherState`) | yes — decrypt, write to TUN; an **empty payload** is a keepalive probe: it refreshes session liveness but is **not answered** (an echo is itself a probe — two answering nodes would bounce empty frames at line rate forever), and never written to the TUN |
| 4 | `Ping` | node → peer (idle probe) | empty | yes — replies Pong when srcId is a known member; unknown senders are dropped (no reflector for strangers) |
| 5 | `Pong` | reply to Ping | empty | yes — arriving *directly* confirms the UDP path (`DirectEp`); being plaintext it deliberately does not count as session liveness |
| 6 | `WhoAmI` | node → server | empty | handled by the *server* only |
| 7 | `WhoAmIResp` | server → node | observed endpoint (`EncodeEndpoint`) | received; currently informational on the node |

### Keepalive & stale-session recovery

A periodic sweep (every `Options.KeepaliveInterval`, default **20 s**) keeps idle links warm and heals dead sessions:

- **Session-ready peer, link idle** → an *encrypted* empty-payload `Data` probe. The receiver does **not** answer in kind — a probe is itself an empty-payload frame, so mutual echoing would bounce at line rate forever (regression-tested). Each node probes on its own sweep instead: on a live link both sides' sweeps keep both liveness clocks fresh; on a broken one, the sender's clock simply goes stale and the 3×-interval teardown below does its job.
- **Handshake in flight** → plaintext `Ping`s ride along to keep NAT bindings and hole punches warm.
- **Stale session** — we keep sending but no frame has *authenticated* from the peer for 3× the interval: its state was reset (a restart starts counters at 0, so every frame fails AEAD silently forever). The sweep tears the session down (keys + `DirectEp`), and the next packet re-handshakes over current directory endpoints. Buffered traffic is queued drop-oldest (256 packets) meanwhile; endpoint candidates are tried newest-first since a restarted peer's fresh address arrives last.

### Relay semantics
The server treats *any* peer-directed type (everything except `WhoAmI`) uniformly: it looks up `dstId`'s member and forwards the **entire original datagram verbatim** — over that member's TCP data-link when one is bound, else to its observed UDP endpoint. The receiver parses an identical envelope whether it arrived directly, through the UDP relay or over a data-link — routing is transparent. See [server.md](../server/server.md).

### TCP data-link (optional data-plane carrier)

With the machine-wide **tcp** transport (plan tcp-data-transport) a node sends the very same datagrams — byte for byte, stealth-sealed or plain — over a second TCP connection to the server's **control port** instead of UDP. Sequence:

1. `registered.DataToken` present (the server supports links) → the node dials the control host:port again and sends `data-link {NodeIdHex, Token}` as the connection's first frame (control framing, sealed when stealth is on).
2. The server checks the node is registered and the token matches the current registration (constant time) → `data-link-ok`; otherwise it just closes the connection.
3. From then on both directions are binary frames on the raw stream: `[len : u16 BE][datagram]`, `1 ≤ len ≤ 65535` (`DataLinkFraming`; len 0 or a truncated frame = protocol error, close).

Server side, a link speaks only for its bound node (a frame with another `srcId` is dropped), `WhoAmI` is ignored, cross-network frames are dropped as on UDP, and the per-link send queue is bounded (1024, drop-oldest). A tcp node is relay-only — it sends no UDP at all. No `DataToken` → the node stays on UDP. Normative details and golden vectors: [PROTOCOL.md](PROTOCOL.md#tcp-data-link-optional-data-plane-transport); behaviour: [node-agent.md](node-agent.md#data-plane-transport-udp--tcp-data-link) and [server.md](../server/server.md#tcp-data-links).

### Endpoint encoding
Used in `WhoAmIResp` bodies and control-plane punch hints:

```
[ family : u8 (0 = IPv4, 1 = IPv6) ][ address (4 or 16 bytes) ][ port : u16 big-endian ]
```

A list of endpoints is `[ count : u8 ][ endpoint … ]` (`EncodeEndpoints`, max 255).

---

## TCP control plane (`Control.cs`)

Node ↔ server only. Framing: **4-byte big-endian length** followed by a UTF-8 JSON document, serialized as polymorphic with discriminator property `"t"`. `ControlFraming.ReadAsync` returns `null` on clean EOF (peer disconnected). Max frame 1 MiB (`InvalidDataException` otherwise).

### Messages

| `"t"` | Record | Direction | Fields |
|---|---|---|---|
| `register` | `Register` | node → server | `NodeIdHex`, `PubKeyHex`, `Hostname`, `Gateway?` (this node offers internet exit), `LanSubnets?` (CIDRs of the physical LAN behind this gateway, advertised for subnet-aware exit selection + into-tunnel rules — plan lan-subnet-access; absent = none, old clients omit it; server strips it from non-gateways and drops malformed entries), `Dns?` (this gateway serves mesh DNS on its overlay IP with DoH egress — plan gateway-doh-dns; absent = false, old clients omit it), `ClientVersion?` (app build stamp for server-side diagnostics; old clients omit it), `Network` (network id — REQUIRED; a register without it is the removed legacy form and is refused), `AuthMac` (hex HMAC — see below) |
| `registered` | `Registered` | server → node | `AssignedIp`, `Peers[]` (`PeerEntry`), `ServerVersion?`, `Subnet?` (the joined network's overlay CIDR; absent = `100.64.0.0/16`), `Dns?` (`DnsEndpoint` — the network's DNS endpoint; absent on old servers / while no gateway is registered), `Update?` (`UpdateAnnouncement` `{Version, BaseUrl, Artifacts:{platform→sha256}}`, PascalCase on the wire as declared) — announces client artifacts published on the server's public downloads endpoint for self-update (plan client-auto-update); a FIELD not a message type, omitted when nothing is published or `--dl` is off, old clients ignore it; runtime changes are pushed to live members as an [`update-notify`](#messages) frame. The per-platform SHA-256 map travels only over this authenticated channel while files come from the unauthenticated `BaseUrl` — see [client self-update](../features/client-updates/client-self-update.md) and [PROTOCOL.md](PROTOCOL.md) for the normative shape; `DataToken?` (lowercase hex of 32 random bytes, fresh per registration) — present only when the server accepts [TCP data-links](#tcp-data-link-optional-data-plane-carrier); its absence is the "no support" signal (old servers), old clients ignore it |
| `rejected` | `RegisterRejected` | server → node | `Reason` — bad MAC, unknown network, or the keypair already lives in another network; the server then closes the connection |
| `peer-joined` | `PeerJoined` | server → nodes | `Peer` (`PeerEntry`) — also re-broadcast when a member's observed endpoint is first learned, so peers can go direct |
| `peer-left` | `PeerLeft` | server → nodes | `NodeIdHex` |
| `punch-req` | `PunchRequest` | node → server | `ToNodeIdHex` — "I want to reach this peer" |
| `punch-hint` | `PunchHint` | server → target node | `FromNodeIdHex`, `Endpoints[]` (requester's observed addresses) |
| `dns-policy` | `DnsPolicy` | server → node | `Dns?` (`DnsEndpoint`) — pushed to a network's members when the served DNS endpoint changes (gateway (re)registration, leave, or a web-UI change); also sent **per client** in reply to `select-gateway`, pointing at that client's chosen exit-node; `null` = the server no longer serves DNS for that network (clients fall back to their normal DNS) |
| `select-gateway` | `SelectGateway` | node → server | `NodeIdHex?` — this client's preferred exit-node gateway (`null`/absent = clear, auto-pick). The server stores it on the member and answers with a per-client `DnsPolicy` for that gateway's overlay IP (falling back to the network-wide endpoint when cleared or unknown) so DNS follows the selected exit |
| `data-link` | `DataLinkHello` | node → server | `NodeIdHex`, `Token` (the current `Registered.DataToken`) — valid ONLY as the first frame of a separate TCP connection to the control port; turns that connection into the node's data-link. Any other position → the server closes the connection |
| `data-link-ok` | `DataLinkAccepted` | server → node | no fields — hello accepted; the next bytes in both directions are binary `[u16 len][datagram]` frames (a refusal is a plain close, no message) |
| `update-notify` | `UpdateNotify` | server → nodes | `Announcement?` (`UpdateAnnouncement`, same shape as `Registered.Update`; omitted on the wire when null so an old reader never sees the property) — broadcast to every live member whenever the self-update announcement changes at runtime: catalog publish / delete-latest fallback / downloads switched off, or a public-address change re-stamping `BaseUrl` (plan update-push-on-publish). Clients apply it through the same value-deduped path as the registration seed (`MeshNode.SetUpdate`); null = clear any standing offer. Old clients skip it via the unknown-type rule |

### Unknown discriminators (protocol evolution)

`ControlFraming.ReadAsync` checks the `"t"` discriminator against the build's known set BEFORE deserializing. An
unknown type (a newer peer broadcasting a message this build predates) is skipped and surfaced as an internal
`ControlUnknown(type)` — **never an exception**: an unknown type must not kill the control link, or a mixed-version
mesh would loop into reconnect storms every time the newer side sends something new. `ControlUnknown` is never
serialized (it has no wire discriminator).

### `PeerEntry` (directory record)
```jsonc
{ "nodeIdHex": "...", "pubKeyHex": "...", "overlayIp": "100.64.x.y", "endpoints": ["ip:port", ...],
  "gateway": true,        // peer advertises internet exit (an exit node in the mesh)
  "lanSubnets": ["192.168.50.0/24"],   // physical LANs behind this gateway — subnet-aware pick + into-tunnel rules; absent = none (plan lan-subnet-access); server strips it from non-gateways, drops malformed entries
  "dns": false,           // gateway serves mesh DNS on its overlay IP with DoH egress (plan gateway-doh-dns); absent = false
  "clientVersion": "2026.09.18.120000" }
```

### `DnsEndpoint` (in `Registered.Dns` / `DnsPolicy.Dns`)
```jsonc
{ "ip": "100.64.0.1", "port": 53 }
```
The network's DNS endpoint (plan server-controlled-dns): the **gateway's** overlay IP + the server's DNS listen
port, present only while a gateway is registered (default network). Clients point their resolver at it — the Linux
desktop forwards a local resolver there, Android passes the IP to `VpnService.Builder` (UDP/53). Absent/`null`
means "no mesh DNS right now" (old servers, DNS disabled, or no gateway): members keep their normal DNS.

### Membership authentication (`Membership`)
Joining is gated by a shared network **PSK** AND a **per-client record**. A node proves its network membership by MAC-ing
its identity, and the server verifies in constant time:

```
AuthMac = HMAC-SHA256( psk , "{networkId}|{nodeIdHex}|{pubKeyHex}" )
```
(hex-encoded on the wire.) `psk` is always the **network's** PSK — the same value every client of that network carries
in its config. The network id is mixed into the MAC input, so a PSK reused/stolen for one network cannot forge a join
into another. This binds each join to a specific keypair in a specific network (you can't register someone else's id
without the network PSK) and keeps the MAC check stateless. The unbound legacy form
(`HMAC(psk, "{nodeIdHex}|{pubKeyHex}")` for the `default` network) is **removed**.

On top of the MAC, the server applies the **per-client record** check: the record looked up by `(network, nodeIdHex)`
must exist, be not revoked, and have its stored `pubKeyHex` match — that is what gives per-device revocation. The record
is required on **every** network, the `default` network included (an unrecorded keypair is refused everywhere — the
removed legacy path). See [server.md](../server/server.md) and [security-and-limitations.md](security-and-limitations.md).
The MAC itself remains PSK-based, not per-device-certificate based.
