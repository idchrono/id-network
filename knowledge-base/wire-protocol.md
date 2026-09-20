# Wire protocol

Two transports: a **UDP data plane** (encrypted traffic + handshake) and a **TCP control plane** (registration/directory/punch). Source of truth: `src/IdNet.Core/Wire.cs` and `Control.cs`.

> **The server/client split (plan SPLIT) changed NO wire format** — every frame, field and type below is exactly as it
> was. What changed is *server-side policy* only: a node's identity is now frequently a server-minted node key (web-UI
> "Add device"), and registration additionally checks the `clients.json` record (revoked / pubkey match) before the MAC
> is verified against the **network's** PSK (still the shared network secret — see [security-and-limitations.md](./security-and-limitations.md)).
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
The server treats *any* peer-directed type (everything except `WhoAmI`) uniformly: it looks up `dstId`'s observed UDP endpoint and forwards the **entire original datagram verbatim**. The receiver parses an identical envelope whether it arrived directly or through the relay — routing is transparent. See [server.md](./server.md).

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
| `register` | `Register` | node → server | `NodeIdHex`, `PubKeyHex`, `Hostname`, `Gateway?`, `ClientVersion?`, `Platform?` (`"android"` \| `"darwin"` \| `"linux"` \| `"windows"` — client build platform, for update offers), `Network` (network id — REQUIRED; a register without it is the removed legacy form and is refused), `AuthMac` (hex HMAC — see below) |
| `registered` | `Registered` | server → node | `AssignedIp`, `Peers[]` (`PeerEntry`), `ServerVersion?`, `Subnet?` (the joined network's overlay CIDR; absent = `100.64.0.0/16`), `LatestUpdate?` (`UpdateOffer` — a newer client build for this node's platform is on the server), `Routing?` (`RoutingPolicy` — the network's exit-routing policy; absent = unset, first advertised exit carries everything) |
| `rejected` | `RegisterRejected` | server → node | `Reason` — bad MAC, unknown network, or the keypair already lives in another network; the server then closes the connection |
| `peer-joined` | `PeerJoined` | server → nodes | `Peer` (`PeerEntry`) — also re-broadcast when a member's observed endpoint is first learned, so peers can go direct |
| `peer-left` | `PeerLeft` | server → nodes | `NodeIdHex` |
| `punch-req` | `PunchRequest` | node → server | `ToNodeIdHex` — "I want to reach this peer" |
| `punch-hint` | `PunchHint` | server → target node | `FromNodeIdHex`, `Endpoints[]` (requester's observed addresses) |
| `upd-req` | `UpdateRequest` | node → server | `UpdateId` — "stream me this artifact"; the channel is already authenticated by registration, no extra credential |
| `upd-data` | `UpdateData` | server → node | `UpdateId`, `Offset` (contiguous from 0), `Data` (base64; 128 KiB of bytes → ~175 KiB of JSON, under the 1 MiB frame cap) |
| `upd-end` | `UpdateEnd` | server → node | `UpdateId`, `Size`, `Sha256` (lowercase hex over the whole artifact) — the node verifies both over the reassembled bytes before trusting the file |
| `upd-err` | `UpdateError` | server → node | `UpdateId`, `Reason` — unknown id (deleted between offer and request, or never existed); no data/end follows |
| `routing` | `RoutingUpdated` | server → nodes | `Routing?` (`RoutingPolicy`) — the network's exit-routing policy changed (or was **cleared** when absent). Full-tunnel members re-route from the next packet on; no re-registration |

### Unknown discriminators (protocol evolution)

`ControlFraming.ReadAsync` checks the `"t"` discriminator against the build's known set BEFORE deserializing. An
unknown type (a newer peer broadcasting a message this build predates) is skipped and surfaced as an internal
`ControlUnknown(type)` — **never an exception**: an unknown type must not kill the control link, or a mixed-version
mesh would loop into reconnect storms every time the newer side sends something new. `ControlUnknown` is never
serialized (it has no wire discriminator).

### `UpdateOffer` (in `Registered.LatestUpdate`)
```jsonc
{ "updateId": "u-1a2b3c", "platform": "android", "version": "2026.09.18.120000",
  "size": 48230412, "sha256": "…", "uploadedAtUtc": "2026-09-18T11:00:00Z" }
```
Metadata only — the bytes travel on demand via `upd-req`. Present only when the node reported **both** `Platform`
and `ClientVersion` in `register` AND the server's `UpdateStore` holds a build for that platform that is strictly
newer (`AppVersion.Compare`) than the client's version — so old clients (either field absent) and up-to-date clients
never see the field, and a server holding an older build never offers a downgrade. The client re-checks the same
comparison locally before surfacing an update button (defense against a mis-stamped upload).

### `PeerEntry` (directory record)
```jsonc
{ "nodeIdHex": "...", "pubKeyHex": "...", "overlayIp": "100.64.x.y", "endpoints": ["ip:port", ...],
  "gateway": true,        // peer advertises internet exit (an exit node in the mesh)
  "clientVersion": "2026.09.18.120000" }
```

### `RoutingPolicy` (in `Registered.Routing` / `RoutingUpdated.Routing`)
```jsonc
{ "defaultExit": "gw-eu",               // exit name for traffic no rule matches; null/absent = first advertised exit
  "rules": [
    { "kind": "zone",   "match": "ru",               "exit": "gw-ru" },
    { "kind": "domain", "match": "mail.example.com", "exit": "gw-eu" } ] }
```
`kind` is `zone` (a TLD/zone: everything under it) or `domain` (it and its subdomains); both use the same suffix
semantics — `ru` matches `yandex.ru` and `a.b.ru` but not `yandex.ru2` or `notru`. Rules are evaluated in list
order — **first match wins**, the order IS the priority. Exit names are the devices' directory names (DNS labels).
Decision per destination (client-side, in `MeshNode.PickExitPeer`): rule match on the destination's *learned* domain
(passive DNS observation) → named default → first advertised exit → any usable exit; a chosen exit without a live
session fails over down that chain from the next packet.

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
removed legacy path). See [server.md](./server.md) and [security-and-limitations.md](./security-and-limitations.md).
The MAC itself remains PSK-based, not per-device-certificate based.
