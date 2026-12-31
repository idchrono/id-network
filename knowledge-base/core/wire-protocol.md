---
type: Reference
title: Wire protocol
description: UDP data-plane envelope, TCP data-link carrier and TCP control-plane framing with all message types and fields, all carried inside the per-client Noise IK session to the server.
tags: [protocol, wire-format, udp, tcp]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2026-12-31T06:10:24+05:00 }
---

# Wire protocol

Two planes: a **data plane** (encrypted traffic + handshake — UDP by default, optionally carried over a [TCP data-link](#tcp-data-link-optional-data-plane-carrier) to the server) and a **TCP control plane** (registration/directory). The data plane is relay-first: every peer-directed datagram goes node → server → node — except frames already handed to the [LAN-direct lane](#lan-direct-envelope-on-the-lan-wire) to a same-subnet peer. Source of truth: `src/IdNet.Core/Protocol/Wire.cs`, `Control.cs` and `DataLinkFraming.cs`.

> **Identity vs. authorization:** a node's identity is a server-minted node key (web-UI "Add device"). Every
> connection to the server starts with a Noise IK handshake that proves that key to the server (whose public key the
> config carries as `serverPubHex`); the server then checks the `clients.json` record (exists, not revoked, same
> pubkey) and the handshake's timestamp — any failure closes the connection silently. Everything below (control frames,
> UDP datagrams, data-link frames) travels sealed under that client's own session keys: the
> [session layer](PROTOCOL.md#session-layer-client--server) is normative in PROTOCOL.md. There is no network-wide
> secret (see [security-and-limitations.md](security-and-limitations.md)). Peers always run the same build: required
> fields (`Register.Network`, `Registered.DataToken`) have no fallback.

---

## UDP data plane (`Wire`)

Every datagram starts with a fixed 37-byte envelope so one socket can multiplex all peers *and* be relayed by the server without any special message type. On the wire the envelope is always the plaintext of a session datagram `[nonce 12][AEAD(seq ‖ padLen ‖ envelope ‖ pad 0..32)]` under the sender's `udp-*` (or, on a data-link, `link-*`) session key — a plain envelope is never sent or accepted ([PROTOCOL.md](PROTOCOL.md#udp-and-data-link-datagram)).

```
offset  size  field
0       4     magic = "IDN1" (big-endian u32 0x4944_4E31)   — cheap filter for foreign traffic
4       1     type (UdpType)
5       16    srcId      — sender NodeId (first 16 bytes of SHA-256(pubkey))
21      16    dstId      — recipient NodeId; server relays by this value
37      ..    body        — type-specific payload
```

`Wire.TryParse` rejects anything shorter than the header, with a bad magic, or with a **type byte that is not a defined `UdpType` value** — an undefined byte (including the retired `4`/`5`) returns `false` and the caller ignores the datagram, so no code downstream ever switches on a bogus enum value. The body is copied out so receive buffers can be reused.

The envelope and the session seal over it are **family-agnostic**: the `Data` body decrypts to one inner IP packet of either family, and the receiver demuxes by its version nibble (`MeshNode.OnTunPacketAsync` — 4 → `IpV4.Destination`, 6 → `IpV6.Destination`, anything else dropped). No wire change carries the overlay's IPv6 half; see [overlay addressing](architecture.md#overlay-addressing).

### Message types (`UdpType`)

| Value | Name | Direction | Body | Handled by node? |
|---|---|---|---|---|
| 1 | `HsInit` | initiator → responder | Noise message **m1** (80 bytes) | yes — runs the handshake as responder; an unanswered attempt is re-initiated after ~8 s |
| 2 | `HsReply` | responder → initiator | Noise message **m2** (48 bytes) | yes — completes the pending initiator |
| 3 | `Data` | either way | a transport frame `[counter u64 BE][ct‖tag]` (`CipherState`) | yes — decrypt, write to TUN; an **empty payload** is a keepalive probe: it refreshes session liveness, is **answered in kind** with the receiver's own empty-payload `Data` frame (throttled — see [Keepalive](#keepalive--stale-session-recovery)), and is never written to the TUN |
| 4, 5 | — | reserved | — | the retired plaintext peer-to-peer `Ping`/`Pong`; **never reuse** — an old peer may still send them, and `Wire.TryParse` fails their type byte as undefined, so they are dropped before any handler sees them |
| 6 | `WhoAmI` | node → server | empty | handled by the *server* only |
| 7 | `WhoAmIResp` | server → node | observed endpoint (`EncodeEndpoint`) | ignored by the node (informational) |

The `HsInit`/`HsReply`/`Data` bodies carry the two peers' own end-to-end XK-like session (protocol name `IdNet-XK-2`): its transport keys commit to the handshake transcript, so every `Data` frame is keyed by the handshake that made it — and a peer that has not upgraded establishes no session and silently drops the reply until both sides do: the upgraded side still answers the version-invariant m1, but the reply is rejected as unverifiable ([crypto-and-handshake.md](crypto-and-handshake.md)).

### Keepalive & stale-session recovery

A periodic sweep (every `Options.KeepaliveInterval`, default **20 s**) keeps idle sessions (and the node's NAT binding toward the server) warm and heals dead sessions:

- **Session-ready peer, rx silent** → an *encrypted* empty-payload `Data` probe, sent when nothing authenticated has been received from the peer for ¾ × the interval — whatever our own tx activity (a steady one-way flow keeps the sender's tx busy while the receiver writes nothing; probing only idle links let such a session go stale). At most one probe per peer per sweep; two-way traffic keeps the rx clock fresh and needs none.
- **Probe answer** → the receiver answers a probe in kind with its own empty-payload `Data` frame, which refreshes the prober's liveness clock. The answer is throttled to one per ½ × the interval per peer (measured from the answerer's own last keepalive tx), so there is no ping-pong: when the answer lands, the prober's own throttle stamp is only an RTT old, so it does not answer the answer. ½ (not a full interval) keeps every probe of an out-of-phase sweep answered. The answer is an ordinary empty-payload `Data` frame, like the probe — there is no dedicated keepalive type.
- **Probes count as sent data** — every sealed `Data` frame, probes and answers included, refreshes the sender's tx clock, so an idle session to a vanished peer is still torn down within ~3× the interval by its own unanswered probes.
- **Stale session** — we keep sending but no frame has *authenticated* from the peer for 3× the interval: its state was reset (a restart starts counters at 0, so every frame fails AEAD silently forever). The sweep tears the session down (keys + any pending handshake), and the next packet re-handshakes through the relay — which already delivers to the restarted peer's fresh observed endpoint. Buffered traffic is queued drop-oldest (256 packets) meanwhile.

### Relay semantics
Nodes send every peer-directed datagram (`HsInit`, `HsReply`, `Data`) to the server — never to a peer's address. The server finds the sender's session (by source endpoint, else by trial over the active sessions), opens the datagram, drops it unless the envelope's `srcId` is that session's node (anti-spoof), and treats *any* peer-directed type (everything except `WhoAmI`) uniformly: for a UDP datagram it records the sender's source as the sender's observed endpoint, then it looks up `dstId`'s member and **re-seals the same envelope under the recipient's session** (its next `seq`) — over that member's TCP data-link when one is bound (link keys), else to its observed UDP endpoint (udp keys). The end-to-end payload inside is untouched, so the server still cannot read member-to-member traffic; a replayed or foreign datagram opens under no session and is dropped without a reply. The receiver parses an identical envelope whether it arrived through the UDP relay or over a data-link — routing is transparent. See [server.md](../server/server.md). A third carrier exists for same-subnet members: the [LAN-direct envelope](#lan-direct-envelope-on-the-lan-wire) below, and the receiver still cannot tell.

#### LAN-direct envelope (on the LAN wire)

For peers on a shared local subnet, the same inner envelope travels **unsealed**: the bare `Wire` datagram is written straight to the peer's LAN `ip:port` candidate — no session seal; the two peers' end-to-end Noise XK session inside is the only protection, which is exactly what the relay itself never had access to. Only `HsInit`/`HsReply`/`Data` appear here (handshakes raw only while the control connection is down — outage mode; gating is normative in [PROTOCOL.md](PROTOCOL.md#lan-direct-data-plane)), and the receiving code path is identical: routing transparency across all three carriers lives in routing, not in new message types.

## TCP data-link (optional data-plane carrier)

With the machine-wide **tcp** transport a node sends the very same envelopes — sealed under the session's `link-*` keys instead of `udp-*` — over a second TCP connection to the server's **control port** instead of UDP. Sequence:

1. With `registered.DataToken` (sent on every registration) the node dials the control host:port again and sends `data-link {NodeIdHex, Token}` as the connection's first frame, sealed under the session's `link-c2s` key (`[4-byte BE len][nonce][AEAD(seq ‖ padLen ‖ JSON ‖ pad)]`).
2. The server finds the session whose `link-c2s` key opens it, checks it is the node's current session and the token matches the current registration (constant time) → `data-link-ok` sealed under `link-s2c`; otherwise it just closes the connection.
3. From then on both directions are binary frames on the raw stream: `[len : u16 BE][datagram]`, `1 ≤ len ≤ 65535` (`DataLinkFraming`; len 0 or a truncated frame = protocol error, close).

Server side, a link speaks only for its bound node (a frame with another `srcId` is dropped), `WhoAmI` is ignored, the link closes with the session it is bound to, and the per-link send queue is bounded (1024, drop-oldest). A tcp node is relay-only — it sends no UDP at all. Normative details and golden vectors: [PROTOCOL.md](PROTOCOL.md#tcp-data-link-optional-data-plane-transport); behaviour: [node-agent.md](node-agent.md#data-plane-transport-udp--tcp-data-link) and [server.md](../server/server.md#tcp-data-links).

### Endpoint encoding
Used in `WhoAmIResp` bodies:

```
[ family : u8 (0 = IPv4, 1 = IPv6) ][ address (4 or 16 bytes) ][ port : u16 big-endian ]
```

`Wire.DecodeEndpoint` returns `null` for a truncated body and for any **family byte other than 0 or 1** — those two are the only ones `EncodeEndpoint` ever writes, so anything else is malformed input, not a v4/v6 choice.

---

## TCP control plane (`Control.cs`)

Node ↔ server only. The connection opens with the [session handshake](PROTOCOL.md#handshake-control-tcp-first-two-frames): m1 carries the `register` JSON, m2 the `registered` JSON. Every later frame is one sealed transport frame `[4-byte BE len][nonce 12][AEAD_tcp(seq ‖ padLen ‖ frame ‖ pad 0..64)]` (strict seq — a gap, repeat or bad tag closes the connection). Inner framing: **4-byte big-endian length** followed by a UTF-8 JSON document, serialized as polymorphic with discriminator property `"t"`. `ControlFraming.ReadAsync` returns `null` on clean EOF (peer disconnected). Max frame 1 MiB (`InvalidDataException` otherwise).

### Messages

| `"t"` | Record | Direction | Fields |
|---|---|---|---|
| `register` | `Register` | node → server | `NodeIdHex`, `PubKeyHex`, `Hostname`, `Gateway?` (this node CLAIMS internet exit — the effective role additionally needs the device record's server approval; see [server.md](../server/server.md#registration-flow)), `LanAddresses?` (LAN-direct candidates), `Transport?` (only `"tcp"` is written — declares the data transport the node connects with), `ClientVersion?` (app build stamp for server-side diagnostics), `Network` (network id — a required property; anything but the hosted `default` is refused). Sent as the m1 payload; `NodeIdHex` / `PubKeyHex` must name the key the handshake proves (a mismatch is a silent refusal). Unknown fields are ignored |
| `registered` | `Registered` | server → node | `AssignedIp`, `Peers[]` (`PeerEntry`), `ServerVersion?`, `Subnet` (the joined network's overlay CIDR; always sent), `AssignedIpv6?` / `SubnetIpv6?` (`string?`, `WhenWritingNull`; the dual-stack halves — this member's /128 overlay IPv6 inside the network's random UULA /48, and the /48 CIDR itself, e.g. `"fd6a:f42c:9107::/48"`; both omitted on a v4-only network, and an older server never sends them — the node then stays v4-only, an older client ignores them; see [overlay addressing](architecture.md#overlay-addressing)), `Update?` (`UpdateAnnouncement` `{Version, BaseUrl, Artifacts:{platform→sha256}}`, PascalCase on the wire as declared) — **receive-only, never sent: older servers announced the client artifacts published on the server's downloads endpoint and named the root clients took as their update source. The property stays so an older server's frames still parse; current clients ignore it (`MeshNode.SetUpdate` still dedupes it into `UpdateChanged`, which nothing acts on) and update from the [official update feed](../features/client-updates/official-update-feed.md) only — see [client self-update](../features/client-updates/client-self-update.md#retired-the-server-source-the-announcement-and-the-key-pin); `DataToken` (required; lowercase hex of 32 random bytes, fresh per registration) — the credential that opens a [TCP data-link](#tcp-data-link-optional-data-plane-carrier); `GatewayApproved?` (`bool?`, `WhenWritingNull`) — the server's verdict on THIS registration's gateway claim, sent ONLY when it declared `gateway: true`: true = the role is effective (claim && approval), false = the claim awaits the device's approval in the web UI (the client doctor's `gateway-approval` check turns it into a Warn); absent = no claim, or an older server never echoes. Additive both directions: an old client ignores the field, an old server is answered as before; `UpdateSignPublicHex?` (`string?`, `WhenWritingNull`, trailing field) — **receive-only, never sent**: it once carried the server's update-signing public key — the client's pinned key (with the join-config field of the same name, also gone). Kept so an older server's frames still parse; clients ignore it — manifests verify against the built-in release key only. Unknown fields are ignored |
| `peer-joined` | `PeerJoined` | server → nodes | `Peer` (`PeerEntry`) — sent to the other members when a node (re-)registers |
| `peer-left` | `PeerLeft` | server → nodes | `NodeIdHex` |
| `select-gateway` | `SelectGateway` | node → server | `NodeIdHex?` — this client's preferred exit-node gateway (`null`/absent = clear, auto-pick). The server stores it on the member; no reply is sent and no DNS follows the selection (each client's DNS egress is its own fixed machine state) |
| `data-link` | `DataLinkHello` | node → server | `NodeIdHex`, `Token` (the current `Registered.DataToken`) — valid ONLY as the first frame of a separate TCP connection to the control port; turns that connection into the node's data-link. Any other position → the server closes the connection |
| `data-link-ok` | `DataLinkAccepted` | server → node | no fields — hello accepted; the next bytes in both directions are binary `[u16 len][datagram]` frames (a refusal is a plain close, no message) |
| `rekey-init` | `RekeyInit` | node → server | `M1` (base64 Noise IK m1: fresh ephemeral, same static keys, fresh TAI64N, no body) — sent every 5 minutes inside the live session ([rekey](PROTOCOL.md#rekey-rekey-init--rekey-ok)). A refused rekey closes the connection |
| `rekey-ok` | `RekeyOk` | server → node | `M2` (base64 m2) — both sides switch their tcp keys and udp / link send keys; the previous udp / link receive keys stay valid for 10 s. No `rekey-ok` within 30 s → the node reconnects with a full handshake |
| `update-notify` | `UpdateNotify` | server → nodes | `Announcement?` (`UpdateAnnouncement`, same shape as `Registered.Update`; omitted on the wire when null) — **receive-only, never sent**: an older server broadcast it to live members when its announcement changed (catalog publish, public update source saved, mesh listener rebound). The record and its discriminator stay so such a frame still parses; current clients ignore it. |


### Unknown discriminators (protocol evolution)

`ControlFraming.ReadAsync` checks the `"t"` discriminator against the build's known set BEFORE deserializing. An
unknown type (a newer peer broadcasting a message this build predates) is skipped and surfaced as an internal
`ControlUnknown(type)` — **never an exception**: an unknown type must not kill the control link, or a mixed-version
mesh would loop into reconnect storms every time the newer side sends something new. `ControlUnknown` is never
serialized (it has no wire discriminator).

The same never-fatal discipline covers a **known type whose body this build cannot decode**: a frame whose
deserialize throws `JsonException` / `InvalidOperationException` (a missing `required` member, a wrong field type —
mixed-version senders evolve message fields) or `NotSupportedException` (a `"t"` that is not the first property —
out-of-order metadata stays off, so there is one canonical form) is also skipped as `ControlUnknown(type)` on both readers,
never thrown — one malformed frame from an authenticated member must not tear the session down into a reconnect loop.
`ControlFraming.Deserialize` (the m1-payload and opening-frame decoder) returns null for the same shapes, so a pre-auth
m1 whose `register` has `"t"` out of order is refused silently like any other non-`register` payload. The skip is
visible, not silent: a one-in-N throttled diagnostic (N = 64: first occurrence + every 64th skip, static counter)
rides the reader's diag sink. Skipping cannot desync the stream — the sealed session decrypts and sequence-checks
the frame before any JSON decode. The deserializer *itself* still throws on required-member shapes (pinned by
`ProtocolVectorsTests`); live-session survival and the throttled diagnostic are covered by
`tests/IdNet.Core.Tests/UndecodableControlFrameTests.cs`.

### `PeerEntry` (directory record)
```jsonc
{ "nodeIdHex": "...", "pubKeyHex": "...", "overlayIp": "100.64.x.y", "hostname": "office-pc",
  "gateway": true,        // effective exit-node role: the peer claimed exit AND its device record is server-approved — an unapproved claim publishes false (plain member)
  "clientVersion": "2026.09.18.120000" }
```

Optional `lanAddresses`: up to 8 `"ip:port"` strings (RFC1918 only, server-sanitized) — the peer's LAN-direct candidates; absent when the peer publishes none. Optional `Transport`: the literal `"tcp"` — the data transport the member declared at registration. Only that value is ever written (an udp register keeps its older bytes), the server stores and echoes `Register.Transport` verbatim, and a member reconnecting on the other transport converges through the re-registration broadcast; absent means udp, so an old member reads as udp. Directory readers use it for the grey "direct needs UDP on both sides" LAN badge — display only, routing never consults it. No public peer addresses: the relay reads only session state, so the directory carries none of those. Unknown fields (e.g. a `dns` key, or the `endpoints` list an older server still sends) are ignored by the reader.

Optional `OverlayIpv6` (`string?`, `WhenWritingNull`): the member's /128 overlay IPv6 beside its `overlayIp` — **additive**, so a v4-only member's entry serializes WITHOUT the key and the pre-dual-stack bytes stay byte-identical (`WireRegisterShapeTests`), and an older server's directory never carries it (receivers keep working v4-only). It is what the local resolver answers the zone's AAAA lookups from ([client DNS egress](../features/system-dns/client-dns-modes.md)); `MeshPeer.OverlayIpv6` carries the same value out to the client's peer/gateway panels.

### Admission (session handshake)
Joining is gated by the node's **own key** and its **per-client record** — there is no shared secret. In front of that
sits the flood guard (always on — the `on|off` switch was
removed): token buckets
budget new TCP connections (5/s + 100/s global) and m1 handshakes (3/s per source) — over budget the connection closes
with zero bytes written, the same silent-refusal shape as a wrong key ([server.md](../server/server.md#server-admission-hardening-floodguard)). The client's m1
proves its static key (the server-minted node key) to the server key it dialled; the server then requires, in order:
a parseable `register` naming that key, `Network` = `default`, a `clients.json` record for fingerprint(key) that exists,
is not revoked and stores that pubkey, and a TAI64N stamp newer than the last one accepted for that node (replay
protection; the table persists across restarts; an **unseen** stamp strictly inside the 5-minute past window is admitted without ever rewinding
the floor — any stamp already accepted for that node, at registration or rekey, is a replay and is refused; the
remaining residuals are an m1 the server never received (lost in transit), which an observer who recorded it can
replay once inside the window, and — on a crash — the stamps accepted since the last flush, which the persisted
table lost and an observer can replay once —
[security-and-limitations.md](security-and-limitations.md#residual-risks-of-the-session-layer)).
Any failure closes the connection without writing a byte — a prober learns nothing, not even
that the port speaks idnet. The client maps "EOF right after m1" to one clear error ("the server did not accept the
connection — the device may be revoked, or the config is outdated / the server key changed; import a new config").
Revoking a record therefore both evicts the live session and makes every later handshake of that key fail silently.
Normative byte layouts: [PROTOCOL.md](PROTOCOL.md#session-layer-client--server); see also [server.md](../server/server.md)
and [security-and-limitations.md](security-and-limitations.md).
