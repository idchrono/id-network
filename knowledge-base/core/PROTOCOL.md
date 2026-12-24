---
type: Reference
title: Wire protocol (v1) normative spec
description: Byte-level wire protocol specification for second implementations, pinned by golden test vectors — the client ↔ server session layer (Noise IK, session-sealed control / UDP / data-link) and the inner relay envelope.
tags: [protocol, wire-format, spec, session, noise-ik]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-24T11:05:12Z }
sources:
  - id: spec-433
    resource: https://github.com/idchrono/id-network/issues/433
    title: 'Coordination: the presence reaper follows the wall clock and the server node never retries its join — monotonic liveness, retried join'
  - id: spec-461
    resource: https://github.com/idchrono/id-network/issues/461
    title: 'GitHub Releases as the only update source — registered.Update, registered.UpdateSignPublicHex and update-notify deprecated: receive-only, never sent'
  - id: spec-430
    resource: https://github.com/idchrono/id-network/issues/430
    title: 'Docs: correct the CipherState Reset, transcript-binding and wire-uniformity claims that contradict the code'
  - id: spec-329
    resource: https://github.com/idchrono/id-network/issues/329
    title: "Whole-project review 2026-11-25: minor findings sweep"
  - id: spec-313
    resource: https://github.com/idchrono/id-network/issues/313
    title: "Coordination admission: refuse replayed in-window m1s, keep out-of-order control frames non-fatal, cap the data-link trial-open"
  - id: tai64n-replay-floor
    resource: src/IdNet.Core/Crypto/Tai64NReplayFloor.cs
    title: Tai64NReplayFloor — per-node handshake replay table (floor + accepted in-window stamps)
  - id: spec-306
    resource: https://github.com/idchrono/id-network/issues/306
    title: 'Presence liveness cycles in the lab — the control ping is a fixed 15 s cadence, not a silence timer: a received frame never delays the next ping'
  - id: spec-242
    resource: https://github.com/idchrono/id-network/issues/242
    title: "Presence reaper evicts a just-re-registered member (remove-by-id TOCTOU)"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: spec-186
    resource: https://github.com/idchrono/id-network/issues/186
    title: "UI: LAN badge grey for tcp-transport peers — direct needs UDP on both sides"
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: 'Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: control-session
    resource: src/IdNet.Core/Protocol/ControlSession.cs
    title: ControlSession — IK handshake over the control TCP, sealed transport stream, rekey initiator/responder
  - id: session-cipher
    resource: src/IdNet.Core/Crypto/SessionCipher.cs
    title: SessionCipher — [nonce 12][AEAD(seq ‖ padLen ‖ payload ‖ pad)], strict seq (control) / 64-entry window (datagrams)
  - id: session-keys
    resource: src/IdNet.Core/Crypto/SessionKeys.cs
    title: SessionKeys — HKDF(k1‖k2, salt = handshake hash, info = idnet-{tcp,udp,link}-{c2s,s2c})
  - id: datagram-plane
    resource: src/IdNet.Core/Crypto/DatagramPlane.cs
    title: DatagramPlane — rekeyable UDP / link plane with a grace window for the previous receive key
  - id: tai64n
    resource: src/IdNet.Core/Crypto/Tai64N.cs
    title: TAI64N timestamps (replay check of m1)
  - id: control
    resource: src/IdNet.Core/Protocol/Control.cs
    title: control messages incl. DataLinkHello / DataLinkAccepted / Registered.DataToken / UpdateNotify / RekeyInit / RekeyOk
  - id: datalink-framing
    resource: src/IdNet.Core/Protocol/DataLinkFraming.cs
    title: sealed data-link opening frame + binary framing [u16 len][datagram]
  - id: coordination-server
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: admission, silent refusal, UDP session lookup, relay re-seal, rekey responder
  - id: vectors
    resource: tests/IdNet.Tests/ProtocolVectorsTests.cs
    title: golden vectors (incl. Session_IK_Message_Shape, Session_Transport_Frame_Layout)
  - id: notify-framing
    resource: tests/IdNet.Tests/UpdateNotifyFramingTests.cs
    title: update-notify round-trip (with/without Announcement) + unknown-discriminator skip on a live stream
  - id: plan-lan-direct
    resource: https://github.com/idchrono/id-network/issues/178
    title: 'Data plane: LAN-direct — peers in the same subnet talk directly, bypassing the relay'
---

# idnet wire protocol (v1) — normative spec for second implementations

Everything here is implemented in `src/IdNet.Core` (`Protocol/ControlSession.cs`, `Crypto/SessionCipher.cs`, `Crypto/SessionKeys.cs`, `Crypto/DatagramPlane.cs`, `Crypto/Tai64N.cs`, `Crypto/NoiseIK.cs`, `Crypto/Elligator2.cs`, `Wire.cs`, `Noise.cs`, `Crypto.cs`, `CipherState.cs`, `Control.cs`, `DataLinkFraming.cs`, `Identity.cs`) and pinned by golden tests in `tests/IdNet.Tests/ProtocolVectorsTests.cs`. A new client (Android/Kotlin, iOS) must match this byte-for-byte.

Two layers, nested:

- **Outer — the client ↔ server session** ([Session layer](#session-layer-client--server)). Every byte a node exchanges with the server (control TCP, UDP datagrams, the TCP data-link) is sealed under keys of that node's own Noise IK session with the server. There is no unsealed mode and no network-wide key.
- **Inner — the relay envelope and the end-to-end peer session** ([UDP data plane envelope](#udp-data-plane-envelope-wirecs); the *Handshake* and *Transport frames* sections below). A `Wire` datagram addressed to a peer carries that peer pair's own XK-like session frames; the server opens the outer layer, re-seals it for the recipient and never sees the inner plaintext.

## Identity

- Static identity: **X25519** keypair. NodeId = first 16 bytes of SHA-256(publicKey); hex-encoded lowercase for display/JSON (`Identity.Fingerprint`).
- **Client static key** = the server-minted node key (`nodeKeyHex` in the client config); the server's `clients.json` record holds its fingerprint and public key.
- **Server static key** = an X25519 keypair minted on the server's first boot and persisted as `<data>/server-key.json` (`ServerKeyStore`). Its public half is printed at startup (`server key : <hex>`) and stamped into every minted config as `serverPubHex` (64 lowercase hex chars; `ClientConfig.Parse` rejects a missing or malformed value).
- Admission is by the static key the handshake proves, not by a shared secret. (The network PSK, its membership MAC `Register.AuthMac` and the PSK-keyed "stealth" seal were **removed** in #17; there is no compatibility mode.)

## Session layer (client ↔ server)

Normative for plan [#17](https://github.com/idchrono/id-network/issues/17). Initiator = the client (every node, the server's embedded mesh node included — it dials over loopback with its own record); responder = the server.

### Handshake (control TCP, first two frames)

`Noise_IK_25519_ChaChaPoly_SHA256` (`NoiseIK`, see [crypto-and-handshake.md](crypto-and-handshake.md#noise-ik-client--server)), prologue ASCII `"idnet-session-v1"`, ephemerals encoded with **Elligator2** (`Elligator2Codec`: the 32 `e` bytes on the wire are a representative, indistinguishable from random). Pattern `<- s … -> e, es, s, ss` / `<- e, ee, se`. Each message travels as `[4-byte BE len][message]` on the control TCP connection.

```
m1 frame = [len u32 BE][ e 32 ][ enc(s_client) 32+16 ][ enc(m1 payload) + 16 ]        len = 96 + |m1 payload|
m1 payload = TAI64N 12 ‖ padLen u8 ‖ Register JSON ‖ random pad (padLen = 0..64)

m2 frame = [len u32 BE][ e 32 ][ enc(m2 payload) + 16 ]                                len = 48 + |m2 payload|
m2 payload = padLen u8 ‖ Registered JSON ‖ random pad (padLen = 0..64)
```

- `e` = Elligator2 representative of the sender's fresh ephemeral; `enc(…)` = Noise `EncryptAndHash` (ChaCha20-Poly1305, 16-byte tag). Bytes 4..35 of both frames are the representative, so they carry no constant pattern (tested over 2000 handshakes: per-bit frequency 0.5 ± 0.06, lengths vary with padding); bytes 0..3 are the plaintext length (≤ 65535), so the first two bytes of both frames are always `00 00`.
- The JSON bodies are bare control JSON (the [control plane](#control-plane-inside-the-session) object without its own length prefix), discriminator `"t"` first.
- **TAI64N** (`Tai64N`): 8-byte BE seconds label `2^62 + 10 + unix seconds`, then 4-byte BE nanoseconds. Byte order = chronological order.
- **Server read rules.** The server reads the connection's first `[4-byte BE len][body]` with `1 ≤ len ≤ 65535` within the first-frame bound (30 s by default). It first tries the body as a [data-link opening frame](#data-link-opening-frame) (only a body of at most 4096 bytes is trial-opened); otherwise as m1 (shorter than `96 + 13` bytes, a wrong server key, garbage or a plain JSON `register` all fail authentication).

### Admission and the silent-failure rule

After m1 authenticates, the server admits the client only when **all** of these hold:

1. the m1 payload parses as a `register` frame whose `NodeIdHex` = fingerprint(proven static key) and `PubKeyHex` = that key (cross-checks — the handshake already proves the key);
2. `Network` = `default` (the only hosted network);
3. a `clients.json` record exists for that node id, is **not revoked**, and stores that public key;
4. the m1's TAI64N is not more than 5 min ahead of the server clock, and is either newer than the last one accepted for that node (the floor, which then advances) or an **unseen** stamp strictly inside the floor's 5-minute past window (#269) — any stamp already accepted for that node is a replay and is refused (#313). The replay table (floor + up to 64 accepted in-window stamps, pruned at `floor − window`) is in memory, checked and advanced atomically, and shared with [rekeys](#rekey-rekey-init--rekey-ok); after a server restart it starts empty (see [security-and-limitations.md](security-and-limitations.md#residual-risks-of-the-session-layer)).

**Silent failure.** Any failure before m2 — m1 does not authenticate, the record is unknown/revoked/mismatched, a replayed or stale stamp, a foreign network or identity, no first frame within the bound — closes the TCP connection **without writing a single byte**. The reason goes only to the server's log (`tcp: <remote> node=<id8> refused silently — <reason>` / `tcp: <remote> handshake failed (…) — closing silently`). There is no `rejected` message type any more (deleted: every refusal is pre-m2 and silent). A refusal closes immediately; only a connection that sends nothing waits for the first-frame bound.

On acceptance the server derives the session keys, binds the member's UDP/link session **before** writing m2 (so a `WhoAmI` the client sends the instant it reads m2 is never lost), replaces any older live control connection of that node (its keys stop opening anything), and answers m2 carrying `Registered`. From then on every control frame in both directions is a [transport frame](#control-transport-frame).

**Client side.** A client that sees EOF after sending m1 and before any m2 raises `HandshakeRejectedException` with exactly: `the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config` (`MeshNode.HandshakeRefusedMessage`). This is a fatal connect failure (no endless retry). A client waiting for m2 applies its own ~10 s timeout against silent servers.

### Key schedule

`Split()` of the completed handshake gives `(k1, k2)` in initiator order (the responder swaps its `(send, recv)` back). Six 32-byte keys are derived; `k1` / `k2` are never used directly:

```
key(label) = HKDF-SHA256(ikm = k1 ‖ k2, salt = h, info = ASCII(label), L = 32)      h = final Noise handshake hash

labels: idnet-tcp-c2s   idnet-tcp-s2c    — control transport frames
        idnet-udp-c2s   idnet-udp-s2c    — UDP datagrams
        idnet-link-c2s  idnet-link-s2c   — TCP data-link opening frames + datagrams
```

c2s = client → server (client sends / server receives), s2c the reverse.

### Control transport frame

One sealed frame per control message:

```
[len u32 BE][ nonce 12 ][ ChaCha20-Poly1305_k( seq u64 BE ‖ padLen u8 ‖ inner ‖ pad ) ][ tag 16 ]
len  = 12 + 8 + 1 + |inner| + padLen + 16
k    = tcp-c2s (client → server) / tcp-s2c (server → client)
inner = one complete control frame [4-byte BE len][UTF-8 JSON] (≤ 4 + 1 MiB)
```

- `nonce` = 12 fresh random bytes per frame (no visible counter); AAD empty; `padLen` = 0..64 random bytes of random padding.
- **Strict sequence:** the first frame under a key carries `seq = 0`, every next one exactly the previous + 1 (TCP is ordered). A bad tag, a gap, a repeat or a bad length closes the connection.
- Seal + write happen under one write gate, so wire order = seq order.

### UDP and data-link datagram

```
[ nonce 12 ][ ChaCha20-Poly1305_k( seq u64 BE ‖ padLen u8 ‖ Wire datagram ‖ pad ) ][ tag 16 ]
overhead = 37 + padLen,  padLen = 0..32
k = udp-c2s / udp-s2c on UDP;  link-c2s / link-s2c on a TCP data-link
```

- `nonce` random, AAD empty, `seq` per sending cipher starting at 0 (reserved atomically, so concurrent senders never repeat one).
- **Replay window:** the receiver keeps a 64-entry sliding window per session, plane and direction — a `seq` already seen or older than the highest accepted − 63 is rejected; reordering inside the window is accepted. A rejected datagram is indistinguishable from a wrong-key one and is dropped without any reply (a replayed `WhoAmI` gets no answer).
- `Wire datagram` = the inner [`IDN1` envelope](#udp-data-plane-envelope-wirecs) with `srcId` = the sender's own node id.

**Server session lookup (UDP).** Hot path: the session last seen at the datagram's source endpoint (one AEAD open). On a miss (first datagram, new NAT mapping, roamed client): trial over the **active** sessions only, newest first; a hit re-points the endpoint at that session. A datagram no session opens is dropped silently and counted in the heartbeat's `dropped=`.

**Relay re-seal.** The server opens a datagram with the sender's session, then:

1. drops it unless the inner `srcId` = the session's node id (anti-spoof);
2. `WhoAmI` (type 6) → records the source as the node's observed endpoint (only for the node's CURRENT session) and answers a `WhoAmIResp` (type 7, `srcId` = 16 zero bytes, `dstId` = the requester, body = the endpoint encoding) sealed under the sender's `udp-s2c`;
3. any other type with a 16-byte `dstId` → re-encodes the same envelope and seals it with the **destination's** session under that session's next `seq`: its `link-s2c` when a data-link is bound, else its `udp-s2c` to its observed UDP endpoint; no live session or no transport → dropped. The inner payload (the end-to-end peer session frame) is untouched.

A session's keys stop opening anything when it closes: on control EOF, re-registration (the superseded session), presence reap, eviction / revoke, and server shutdown. A data-link bound to a closed session is closed with it.

### Data-link opening frame

The first frame of a data-link connection is

```
[len u32 BE][ nonce 12 ][ ChaCha20-Poly1305_link-c2s( seq ‖ padLen ‖ data-link JSON ‖ pad 0..32 ) ][ tag 16 ]      1 ≤ len ≤ 4096
```

sealed with the session's **link** datagram cipher (`DataLinkFraming.SealOpening`): it takes that cipher's next `seq`, so the link datagrams that follow continue the same sequence and a replayed hello fails the receiver's window. The server trial-opens the first frame under the `link-c2s` key of every active session, newest first — but only a body of at most `DataLinkFraming.MaxOpening` = 4096 bytes: a longer one is refused before any decrypt (#313), so the 65,535-byte first-frame bound never buys N trial opens; only a `data-link` hello that opens counts (anything else goes on to the m1 path). It accepts when the session is still the member's current one, the hello's `NodeIdHex` is that member, and its `Token` equals the member's current `DataToken` (constant time); it answers `data-link-ok` sealed the same way under `link-s2c`. Otherwise it closes without a reply. Details: [TCP data-link](#tcp-data-link-optional-data-plane-transport).

### Rekey (`rekey-init` / `rekey-ok`)

Every 5 minutes (`MeshNode.Options.RekeyInterval`) the client runs a fresh IK handshake **inside** the sealed control channel; every reconnect is a full handshake anyway (no session resumption).

```
client → server  {"t":"rekey-init","M1":"<base64 m1>"}    m1 payload = TAI64N 12 ‖ padLen ‖ pad 0..64 (no body)
server → client  {"t":"rekey-ok","M2":"<base64 m2>"}      m2 payload = padLen ‖ pad 0..64 (no body)
```

The inner m1/m2 use the same pattern, prologue and Elligator2 codec as the connection handshake, without the `[len]` prefix. The server answers only when m1 authenticates, proves the **session's own** static key (a rekey cannot switch identity), the session is still the member's current one, and the stamp is newer than the last accepted for that node — or is an **unseen** stamp strictly inside its 5-minute past window (#269): any stamp already accepted for that node (by a registration or an earlier rekey) is a replay and is refused (#313), a stamp at or older than the window edge stays refused, and an admitted in-window stamp never rewinds the floor (same replay table, in memory — empty after a server restart). A refused rekey is logged (`rekey refused — …`) and **closes the connection**; the client then reconnects with a full handshake.

Key switch — lossless in both directions:

| Step | Server | Client |
|---|---|---|
| 1 | installs the new udp / link **receive** keys (the previous ones keep opening for the 10 s grace) | — |
| 2 | arms the new tcp receive key: frames keep opening under the old key until one fails it and opens under the new one (seq 0) | — |
| 3 | writes `rekey-ok` under the old tcp send key and switches the tcp send key in the same gate hold | reads `rekey-ok`: switches the tcp receive key, rekeys the udp / link planes (new send key now; previous receive key in grace for 10 s), switches the tcp send key |
| 4 | switches the udp / link **send** keys when the armed tcp key opens its first frame | sends a `ping` — the first frame under the new tcp key, i.e. the confirmation |

- New ciphers start at `seq = 0` with a fresh window. Only one previous receive generation is kept per plane (`DatagramPlane`).
- **Grace period:** 10 s for the previous udp / link receive key. The tcp key has no grace (TCP is ordered: the switch is positional).
- **Timeout:** no `rekey-ok` within 30 s (`RekeyTimeout`) → the client reports link loss `rekey-timeout`, tears the control connection down and reconnects (full handshake). An unsolicited `rekey-ok` also triggers a reconnect.

### Session vectors

```
TAI64N(2026-01-01T00:00:00Z) = 400000006955b90a00000000

Session_IK_Message_Shape (fixed statics privA / ServerPriv, fixed Elligator2 ephemerals, stamp above,
                          Register body {"t":"register"} + pad EE EE EE, Registered body {"t":"registered"} + pad DD DD):
  |m1 frame| = 4 + 32 + 48 + 12 + 1 + 16 + 3 + 16          bytes 4..35 = the client representative
  |m2 frame| = 4 + 32 + 1 + 18 + 2 + 16                    bytes 4..35 = the server representative
  SHA-256(m1)    = 115c33e24463083121565df2a82f8a68cba876fd0fa31f7dfea570ad18ec850e
  SHA-256(m2)    = e9704ac22ebfed65f7832f7e34c8b4c3811079efd59638cf97af7e42a1fea807
  handshake hash = aa2d862dec207fcd575c98c49f0b2908b6fe3b4ed826dbb38796ff1ecf011f4f
  tcp-c2s        = d72fa3da6db8e8cd3c77b0c3e96a0a49dc9815346cd4e51feb87d976aa4e0971

Session_Transport_Frame_Layout (keys = Derive(k1 = 01×32, k2 = 02×32, h = 03×32); tcp-c2s; nonce 00..0b; seq 0;
                                pad AA AA AA; inner = control ping frame 0000000c {"t":"ping"}):
  00000038000102030405060708090a0b29ea928dda94b540706319d0001c63543ac868b84acd0c35417e707e865dde3729a6a0a35b3bf19c150e2e62
```

## Control plane (inside the session)

Inner framing: `[4-byte big-endian length][UTF-8 JSON]`, one polymorphic object per frame, discriminator property `"t"` written **first** — carried one-per-[transport frame](#control-transport-frame), except `register` / `registered`, which are the m1 / m2 payloads. Unknown types must be ignored, not fatal; a known type whose `"t"` is not the first property is undecodable and is skipped the same way (#313). Types: `register` (m1 payload) / `registered` (m2 payload) / `peer-joined` / `peer-left` / `update-notify` / `select-gateway` / `ping` (node→server keepalive) — server replies to ping with a `pong` on the same stream; any received frame refreshes liveness / `data-link` / `data-link-ok` (only on a [data-link](#tcp-data-link-optional-data-plane-transport)) / `rekey-init` / `rekey-ok` ([rekey](#rekey-rekey-init--rekey-ok)). There is no `rejected` type: the server refuses only before m2, silently. Optional version fields (`register.clientVersion`, `registered.serverVersion`, peer-entry `clientVersion`) carry each side's build stamp and are omitted when null. **Deprecated update fields (receive-only since [#461](https://github.com/idchrono/id-network/issues/461)).** The optional `registered.Update` field (`{"Version","BaseUrl","Artifacts":{platform→sha256}}` — a FIELD, not a message type), the optional trailing `registered.UpdateSignPublicHex` (64 lowercase hex) and the `update-notify` type (`{"t":"update-notify","Announcement":{…}}`, `Announcement` shaped like `registered.Update`, omitted when null) are **never sent** by a #461 server. Before #461 they announced the client artifacts published on the server's download endpoint, named the root a client took as its update source, vouched for that root's `manifest.json` (spec [#210](https://github.com/idchrono/id-network/issues/210)'s strict announcement binding) and carried the server's update-signing key a client pinned. They stay in the schema — with the `update-notify` discriminator — so an older server's frames still parse; a receiver MUST ignore them: client updates come only from the official update feed, whose `manifest.json` is verified against a release key built into the client (outside this protocol).
 The required `registered.DataToken` field (lowercase hex of 32 random bytes) is the credential that opens a TCP data-link (see [TCP data-link](#tcp-data-link-optional-data-plane-transport)). Both `register` and each peer entry (`PeerEntry`) may carry an optional `lanAddresses`: up to 8 `"ip:port"` strings, RFC1918 only, canonicalized and deduped by the server before redistribution (`LanEndpoints.Sanitize`) — the member's LAN-direct candidate endpoints (plan #178). Absent or empty means the member publishes none (its client has `direct = off` or no LAN interface). This is the only peer address the directory has ever carried since #15 removed `endpoints`. `register` and `PeerEntry` also take an optional `Transport` (plan #186): only the literal `"tcp"` is ever written (the routing.json shape) — the data transport the member declared at registration, stored and echoed verbatim by the server, updated on re-registration when a member reconnects on the other transport; absent means udp, so an old member reads as udp. Directory readers grey the LAN badge on it (the direct copy is UDP-only, so either tcp side rules a direct path out by design) — a display fact only, routing never consults it.
 The gateway role is a **server-approved property** since [#213](https://github.com/idchrono/id-network/issues/213): `register.Gateway` stays a claim, and the directory's `PeerEntry.Gateway` publishes the effective conjunction (claim && the record's `approvedGateway`) — an unapproved claim reads as a plain member everywhere, receivers included. `registered` answers a claim with the optional boolean `GatewayApproved` (written only when the registration declared `gateway: true`; `WhenWritingNull`) — true = role effective, false = awaiting approval, absent = no claim or a pre-#213 server. Both directions stay back-compatible: old clients ignore the field, old servers never send it.

Liveness contract: node sends `"t":"ping"` every 15 s regardless of inbound traffic — the cadence is fixed, a received frame NEVER delays the next ping, because only frames the server RECEIVES feed its presence clock (#306) — and treats the link dead after 60 s without any inbound frame; server evicts members silent >45 s (authoritative presence — measured on the server's MONOTONIC clock since [#433](https://github.com/idchrono/id-network/issues/433): the reaper, the lease age and the management plane's Online flag run on a `TimeProvider` seam's `GetElapsedTime`, wall values — the Tai64N sanity checks, the displayed last-seen — on its `GetUtcNow`, so a server clock step can neither mass-evict a pinging fleet nor freeze the reaper) — each eviction targets exactly the registration (member object + control connection) the stale snapshot captured, so a re-registration that lands between snapshot and eviction survives: its registration frame already re-stamped the liveness clock and the sweep finds a foreign socket (#242). Server closes all control connections on shutdown so clients observe EOF immediately.

## UDP data plane envelope (`Wire.cs`)

Every inner datagram (the plaintext of a [session datagram](#udp-and-data-link-datagram)): `[magic u32 BE = "IDN1" (0x49444E31)][type u8][srcId 16B][dstId 16B][body...]`. A plain `Wire` datagram is never sent or accepted on the wire — it always travels inside the session seal.
**Parse contract (#329).** A datagram with a short header, a bad magic **or a `type` byte that is none of the values listed below** is not a `Wire` datagram: the reference parser rejects all three the same way (`Wire.TryParse` → false) and the receiver drops it with no reply — the reserved `4`/`5` never reach a handler, and an implementation must not invent a value for an unknown byte.
Types: `1 HsInit`, `2 HsReply` (bodies are Noise m1/m2; an unanswered handshake attempt is re-initiated after ~8 s), `3 Data` (CipherState frame, see below — a zero-length payload inside the encrypted frame is a keepalive probe: it refreshes the receiver's liveness clock and is never written to the TUN; see the keepalive rule below for how it is answered), `6 WhoAmI` (empty body; server replies type `7` with body = encoded endpoint and records the sender's observed address); `4` and `5` are **reserved** (the retired plaintext peer-to-peer Ping/Pong) — never reuse them, receivers drop them as unknown types. **Keepalive rule.** A sweep every 20 s (`Options.KeepaliveInterval`) sends a keepalive probe to every session-ready peer from which nothing authenticated has been received for ¾ of that interval, whatever the node's own tx activity. A receiver **MUST** answer a probe in kind with its own empty-payload `Data` frame, throttled to at most one answer per ½ interval per peer (measured from its own last keepalive tx) — without the answer a one-way flow (the sender transmits, the receiver writes nothing back) leaves the sender's rx clock to go stale, and the session is torn down every few intervals. The throttle prevents ping-pong: when the answer lands, the prober's own last-keepalive stamp is only an RTT old, so it does not answer the answer. Probes and answers count as sent `Data`, so a session with no *authenticated* reply for 3× that interval while we keep sending — including only our own unanswered probes to a vanished peer — is torn down and re-handshaked (a restarted peer's reset counters would otherwise fail AEAD silently forever). There is no dedicated keepalive frame type: probe and answer are both ordinary empty-payload `Data` frames.
The data plane is relay-first: a node sends every peer-directed datagram to the server, and the server [re-seals](#udp-and-data-link-datagram) any non-WhoAmI datagram for `dstId`'s member (its data-link when bound, else the member's last observed UDP source). The one exception is the [LAN-direct data plane](#lan-direct-data-plane-plan-178) below: frames to a same-subnet peer may additionally — or, once pinned, exclusively — travel as **unsealed** envelopes straight to that peer's LAN address. Endpoint encoding (the `WhoAmIResp` body): `[family u8 0=v4|1=v6][addr][port u16 BE]` — only those two family values exist, so a decoder must reject any other byte as malformed (and any body shorter than family + address + port) rather than reading it as IPv4 (#329).

## LAN-direct data plane (plan #178)

Peers whose hosts share a local subnet may exchange data-plane frames without the server. Normative rules:

- **Envelope.** A direct frame is the **bare** `Wire` datagram — `[magic][type][srcId][dstId][body]` — written straight to the peer's LAN `ip:port`. There is NO client ↔ server session seal around it (the recipient has no way to open one — the server is not on this path); security stays exactly the end-to-end Noise XK session inside, unchanged from the relayed path. Only types `1 HsInit`, `2 HsReply`, `3 Data` ever appear on the LAN wire; `4`/`5` remain never-sent, `6`/`7` (`WhoAmI`) remain node → server only.
- **Candidates.** Each client announces `lanAddresses` (see [Control plane](#control-plane-inside-the-session)); the recipient treats a candidate as usable only when its address is on one of its own hosts' live local prefixes (the on-link predicate). Traffic to a peer is always relayed AND dual-sent to every on-link candidate until an authenticated `Data` frame from one candidate PINS the peer to that single endpoint; thereafter direct-only (a socket failure falls back to relay and re-duals). The pin drops on `peer-left`, on a changed `lanAddresses` announcement, and on a failed direct send.
- **Handshakes ride the relay** while the control connection is up (dual-copy of `HsInit` included); raw `HsInit` is sent directly only in outage mode.
- **Outage mode.** `HsInit` arriving raw (unsealed, on the LAN) is answered only while the control connection is DOWN, only from a source address present in that member's cached `lanAddresses` (directory cache `mesh-cache.json`, path `Options.DirectoryCachePath`), only when the source is on-link, and under a token bucket (default 5/min per source, 10/min global). A node with a live control connection never answers a raw handshake — it is exactly the pin-or-relay regime above.
- **Keepalives are never sent directly** and are never answered on the direct path: liveness stays bound to the relayed keepalive rule above, so an idle direct session simply falls back after teardown — no new liveness machinery.
- **`direct = off`** (client-local) must produce traffic byte-identical to the relay-only build: no candidates announced, none honored, nothing sent directly.

## TCP data-link (optional data-plane transport)

A node configured for the **tcp** transport carries every data-plane datagram (handshakes, `Data`, keepalives) over a second TCP connection to the server — the **data-link** — instead of UDP. The inner datagrams are unchanged; only their carrier and outer keys (`link-*` instead of `udp-*`) differ.

1. **Credential.** The server includes `"DataToken":"<64 lowercase hex chars>"` in **every** `registered` — a required property (32 fresh random bytes per registration; PascalCase, written after `Update` when present); a `registered` without it does not parse. A token is valid only for the registration that issued it: a re-registration replaces it (and closes the old session's link), so an earlier token no longer opens links.
2. **Dial.** The node opens a NEW TCP connection to the **same host:port as the control channel** (no extra port). The connection is a data-link from its first frame; it never carries a control session.
3. **Hello.** The FIRST frame is `{"t":"data-link","NodeIdHex":"<node id hex>","Token":"<DataToken>"}` in a [sealed opening frame](#data-link-opening-frame) under the session's `link-c2s` key. A `data-link` frame inside a control session makes the server close that connection.
4. **Accept / refuse.** The server finds the session by trial over the active sessions' `link-c2s` keys and checks session currency, node id and token (constant time). Match → `{"t":"data-link-ok"}` in an opening frame under `link-s2c`. Anything else (no session opens it, a replayed hello, a foreign or stale token, a retired session) → it closes the connection without a reply. The node treats EOF or any frame other than `data-link-ok` as a refusal and must not retry with the same token (wait for the next registration's token). The reference client bounds dial + hello + accept to 10 s.
5. **Binary phase.** Immediately after `data-link-ok`, both directions switch to a sequence of frames on the raw TCP stream:

   ```
   [len : u16 big-endian][datagram : len bytes]        1 ≤ len ≤ 65535
   ```

   `datagram` is a [session datagram](#udp-and-data-link-datagram) under `link-c2s` / `link-s2c` (continuing the opening frame's sequence) — already AEAD-protected, hence no extra layer. `len = 0`, a truncated header or a payload cut short by EOF is a protocol error → close the link; EOF exactly at a frame boundary is a clean close. Each frame is written with a single write and each direction has a single writer (no interleaving). Real frames are ≤ ~1600 B.
6. **Server rules on a bound link.** A node has at most one link: a new accepted link replaces (closes) the previous one. Binding clears the member's observed UDP endpoint (nothing is re-broadcast — peers never learn endpoints), so relay to it never goes to a stale UDP address. Frames open under the bound session only (no trial); a `udp-*`-keyed frame does not open. Every received frame refreshes the member's liveness. A frame whose inner `srcId` ≠ the bound node is dropped (anti-spoof); `WhoAmI` (type 6) is ignored; every other type is re-sealed for `dstId` exactly like a UDP datagram. Delivery to ANY member (whether the frame came over UDP or a link) uses that member's link when one is bound, else UDP to its observed endpoint, else the frame is dropped. The server's per-link send queue is bounded (1024 frames) and drops the OLDEST frame when full, so one stalled consumer never blocks relay to others. Member removal (leave, eviction, revoke, shutdown) and the end of the session the link is bound to close it.
7. **Node rules.** A tcp node never sends a UDP datagram (no `WhoAmI`; its data-plane frames all ride the link). It re-opens the link after every (re)registration with the new token and the new session's link keys; a link lost while the control channel stays up is re-dialled with the same token (reference backoff 1→2→4…30 s). While the link is down, outbound frames are dropped (handshake retries and keepalives heal the session). A rekey rekeys a live link in place.

## Handshake (`Noise.cs`, protocol name `"IdNet-XK-1"`) — XK-like, initiator knows responder's static from the directory

The end-to-end peer ↔ peer session, carried inside the relay envelope (unchanged by the session layer):

```
m1 = eA(32) || AEAD_k1(sA_pub),  k1 = HKDF-SHA256(DH(eA,sR), salt="idnet-k1", info="", len=32)   // nonce 0, AAD = eA
m2 = eB(32) || tag,              tag = AEAD_k2(AAD=transcript, plaintext="")                        // nonce 0
k2 = HKDF-SHA256(es||ss||ee, salt="idnet-k2", info="", len=32), es=DH(eA,sR) ss=DH(sA,sR) ee=DH(eA,eB)
transcript = SHA-256(ASCII("IdNet-XK-1") || eA || eB || sA_pub)
transport keys: (ka,kb) = HKDF-SHA256(k2, 64) → initiator sends ka / receives kb; responder mirrors.
```

## Transport frames (`CipherState.cs`, body of type `3`)

`[counter u64 BE][ciphertext || tag(16)]` — ChaCha20-Poly1305 with nonce = counter (96-bit LE convention per RFC 8439), AAD = the 8 counter bytes; counters start at 0 and increment per send. Receiver keeps a sliding window of accepted counters (replay rejection).

## Golden test vectors (fixed inputs)

Session-layer vectors: see [Session vectors](#session-vectors).

```
privA       = 4141...41 (32x 0x41, clamped by X25519 internally)
pubA        = 7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522
nodeIdHex   = 2397429a87d7d9ba0bbcf46f399ec017

WhoAmI frame, srcId=a0..af, dstId=00..0f:
  49444e31 06 a0a1...aeaf 0001...0e0f   (full hex: 49444e3106a0a1a2a3a4a5a6a7a8a9aaabacadaeaf000102030405060708090a0b0c0d0e0f)
endpoint 203.0.113.9:7443 = 00 cb007109 1d13 → hex "00cb0071091d13"

transcript(eA=00..1f, eB=01..20, sA=pubA)
  = 8389838c8fd0e79c8b98e84a1a5967e873885c4c18b58b29aa9a121d28e9a93c

CipherState(key=42x32, counter 0) seal("idnet") =
  0000000000000000 || ct||tag → "000000000000000030028a4e69bbfcd0992cfae27ebf35980c5bebea4e"

control Register JSON (exact bytes, discriminator first; `Network` is a required property; no DNS fields — an unknown
field such as `Dns` is skipped by the reader):
  {"t":"register","NodeIdHex":"2397...ec017","PubKeyHex":"7a1a...8522","Hostname":"phone","Gateway":true,"Network":"default"}
control Register JSON from a tcp-transport node (plan #186 — only tcp registers carry `Transport`, declared before
`Network` in declaration order; the udp bytes above are unchanged, pinned by ProtocolVectorsTests):
  {"t":"register","NodeIdHex":"2397...ec017","PubKeyHex":"7a1a...8522","Hostname":"phone","Gateway":true,"Transport":"tcp","Network":"default"}
control Ping JSON: {"t":"ping"}

data-link (token = 00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff):
  hello JSON:    {"t":"data-link","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","Token":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}
  accepted JSON: {"t":"data-link-ok"}
  registered with token (AssignedIp=100.64.0.2, no peers, other optional fields null):
                 {"t":"registered","AssignedIp":"100.64.0.2","Peers":[],"DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}
  a registered WITHOUT DataToken is rejected by the reader (JsonException — DataToken is required)
  binary frame of the 5-byte datagram 49444e3106 → "000549444e3106"
  malformed (reader must reject): "0000" (len 0), "00" (truncated header), "000501020304" (payload 4 of 5 bytes)
  writer refuses len 0 and len 65536; frames of 1, 1600 and 65535 bytes round-trip; EOF at a boundary = clean end
```

## Removed: the PSK obfuscation layer

The former "stealth" layer — `StealthBox` keys `SHA256(label ‖ network PSK)` shared by every member, the server's first-byte sniff for a plain loopback link, dual plain/sealed UDP parsing (`Wire.TryParseAny`, `LastRxSealed`) and the membership MAC — was **removed** by [#17](https://github.com/idchrono/id-network/issues/17). The anti-DPI properties it aimed at are now provided per client by the [session layer](#session-layer-client--server) for everything after the framing — Elligator2 ephemerals, random nonces, encrypted sequence numbers and 0..64 / 0..32 B padding; the TCP framing itself (plaintext `[len u32 BE]` control frames, `[len u16 BE]` data-link frames) keeps constant leading bytes (see [security-and-limitations](security-and-limitations.md#what-the-client--server-session-layer-protects-per-client-keys), section 'What the client ↔ server session layer protects').
