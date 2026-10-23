---
type: Reference
title: Wire protocol (v1) normative spec
description: Byte-level wire protocol specification for second implementations, pinned by golden test vectors.
tags: [protocol, wire-format, spec]
status: stable
generated: { by: agent/opencode, at: 2026-10-23T01:17:27Z }
sources:
  - id: control
    resource: src/IdNet.Core/Protocol/Control.cs
    title: control messages incl. DataLinkHello / DataLinkAccepted / Registered.DataToken / UpdateNotify
  - id: datalink-framing
    resource: src/IdNet.Core/Protocol/DataLinkFraming.cs
    title: binary data-link framing [u16 len][datagram]
  - id: vectors
    resource: tests/IdNet.Tests/ProtocolVectorsTests.cs
    title: golden vectors
  - id: notify-framing
    resource: tests/IdNet.Tests/UpdateNotifyFramingTests.cs
    title: update-notify round-trip (with/without Announcement) + unknown-discriminator skip on a live stream
---

# idnet wire protocol (v1) — normative spec for second implementations

Everything here is implemented in `src/IdNet.Core` (`Wire.cs`, `Noise.cs`, `Crypto.cs`, `CipherState.cs`, `Control.cs`, `DataLinkFraming.cs`, `Identity.cs`) and pinned by golden tests in `tests/IdNet.Tests/ProtocolVectorsTests.cs`. A new client (Android/Kotlin, iOS) must match this byte-for-byte.

## Identity & membership

- Static identity: **X25519** keypair. NodeId = first 16 bytes of SHA-256(publicKey); hex-encoded lowercase for display/JSON (`Identity.Fingerprint`).
- Membership MAC (control-plane admission), **network-bound** — the only form the server accepts: `AuthMac = HMAC-SHA256(psk, networkId || "|" || nodeIdHex || "|" || pubKeyHex)` — ASCII pipes; `networkId` is the register frame's `Network` field, the two ids are lowercase-hex; result lowercase hex. PSK is the raw bytes of the network's shared secret. (An earlier unbound form `HMAC(psk, nodeIdHex||"|"||pubKeyHex)` for the `default` network is REMOVED — registering without `Network` is refused.)

## Control plane (TCP)

Framing: `[4-byte big-endian length][UTF-8 JSON]`, one polymorphic object per frame, discriminator property `"t"` written **first**. Unknown types must be ignored, not fatal. Types: `register` / `registered` / `rejected` (`{"t":"rejected","reason":"..."}` — server refuses the register (bad membership MAC), then closes; clients must surface it, never hang) / `peer-joined` / `peer-left` / `punch-req` / `punch-hint` / `update-notify` / `ping` (node→server keepalive) — server replies to ping with a Pong on the same stream; any received frame refreshes liveness. A client waiting for `registered` must apply its own response timeout (~10 s) against silent servers. Optional version fields (`register.clientVersion`, `registered.serverVersion`, peer-entry `clientVersion`) carry each side's build stamp and are omitted when null — old peers/clients interoperate unchanged. The optional `registered.Update` field (`{"Version","BaseUrl","Artifacts":{platform→sha256}}`) announces client artifacts published on the server's public download endpoint for self-update; it is a FIELD, not a new message type (no discriminator change), omitted when the server has no published artifacts or downloads are disabled — old clients ignore unknown fields. Integrity: the per-platform SHA-256 map travels only over this authenticated channel while files come from the unauthenticated `baseUrl`, so a MITM can swap files but cannot forge their hashes. When that announcement changes during a live session — catalog publish/delete reload, or a public-address change re-stamping `BaseUrl` — the server broadcasts `update-notify` (`{"t":"update-notify","Announcement":{…}}`; `Announcement` has exactly the shape of `registered.Update`, omitted when null); clients apply it through the same value-deduped path as their registration seed, and a missing/null `Announcement` clears any standing offer. Old readers skip the frame by the unknown-type rule above. The optional `registered.DataToken` field (lowercase hex of 32 random bytes) announces that the server accepts a TCP data-link (see [TCP data-link](#tcp-data-link-optional-data-plane-transport)); `data-link` / `data-link-ok` are the two message types that open one.

Liveness contract: node sends `"t":"ping"` every 15 s of silence and treats the link dead after 60 s without any inbound frame; server evicts members silent >45 s (authoritative presence). Server closes all control connections on shutdown so clients observe EOF immediately.

## UDP data plane envelope (`Wire.cs`)

Every datagram: `[magic u32 BE = "IDN1" (0x49444E31)][type u8][srcId 16B][dstId 16B][body...]`.
Types: `1 HsInit`, `2 HsReply` (bodies are Noise m1/m2; an unanswered handshake attempt is re-initiated after ~8 s), `3 Data` (CipherState frame, see below — a zero-length payload inside the encrypted frame is a keepalive probe: it refreshes the receiver's liveness clock but is deliberately **not** answered in kind — an echo is itself a probe and two answering nodes would bounce empty frames at line rate forever — and it is never written to the TUN), `6 WhoAmI` (empty body; server replies type `7` with body = encoded endpoint and records the sender's observed address), `4 Ping` / `5 Pong` — plaintext liveness probes: a node answers only when srcId is a known member (no reflection for strangers); a directly-received Pong confirms the UDP path but, being unauthenticated, never counts as session life. A sweep every 20 s (`Options.KeepaliveInterval`) probes idle peers; a session with no *authenticated* reply for 3× that interval while we keep sending is torn down and re-handshaked (a restarted peer's reset counters would otherwise fail AEAD silently forever).
Server relays any non-WhoAmI datagram verbatim to `dstId`'s member. Endpoint encoding: `[family u8 0=v4|1=v6][addr][port u16 BE]`; endpoint lists prefix with `[count u8]`.

## TCP data-link (optional data-plane transport)

A node configured for the **tcp** transport carries every data-plane datagram (handshakes, `Data`, keepalives, `Ping`/`Pong`) over a second TCP connection to the server — the **data-link** — instead of UDP. The datagrams themselves are unchanged; only their carrier differs. Old clients and old servers are unaffected.

1. **Capability + credential.** A server that supports data-links includes `"DataToken":"<64 lowercase hex chars>"` in **every** `registered` (32 fresh random bytes per registration; the property is omitted otherwise — PascalCase, written after `Update` when present). A token is valid only for the registration that issued it: a re-registration replaces it, so an older token no longer opens links. A client that asked for tcp but receives no `DataToken` MUST run on UDP for that registration (silent fallback; the reference client logs one diag line `transport: server has no tcp data-link — using udp`).
2. **Dial.** The node opens a NEW TCP connection to the **same host:port as the control channel** (no extra port). The connection is a data-link from its first frame; it never carries a control session.
3. **Hello.** The FIRST frame is `{"t":"data-link","NodeIdHex":"<node id hex>","Token":"<DataToken>"}`, sent with control framing (`[4-byte BE len][JSON]`) and — when stealth is on — sealed exactly like a control frame (the server's first-frame sniffer picks the mode; c2s/s2c keys as for control). A `data-link` frame anywhere but first on a connection makes the server close that connection.
4. **Accept / refuse.** The server looks the node up across all networks and compares the token in constant time against the CURRENT registration's. Match → it replies `{"t":"data-link-ok"}` (control framing, same seal mode). Unknown node, missing/non-hex/mismatching token, or a server with data-links disabled → it closes the connection without a reply. The node treats EOF or any frame other than `data-link-ok` as a refusal and must not retry with the same token (wait for the next registration's token). The reference client bounds dial + hello + accept to 10 s.
5. **Binary phase.** Immediately after `data-link-ok`, both directions switch — on the RAW TCP stream, never through the control seal — to a sequence of frames:

   ```
   [len : u16 big-endian][datagram : len bytes]        1 ≤ len ≤ 65535
   ```

   `datagram` is byte-identical to what would be sent as one UDP datagram: a plain `Wire` envelope, or the stealth-sealed box when stealth is on (it is already AEAD/stealth-protected, hence no extra layer). `len = 0`, a truncated header or a payload cut short by EOF is a protocol error → close the link; EOF exactly at a frame boundary is a clean close. Each frame is written with a single write and each direction has a single writer (no interleaving). Real frames are ≤ ~1600 B.
6. **Server rules on a bound link.** A node has at most one link: a new accepted link replaces (closes) the previous one. Binding clears the member's observed UDP endpoint (re-broadcast as `peer-joined` when one was known), so peers never chase a stale UDP address. Every received frame refreshes the member's liveness. A frame whose `srcId` ≠ the bound node is dropped (anti-spoof); `WhoAmI` (type 6) is ignored; every other type is relayed exactly like a UDP datagram — verbatim by `dstId`, same-network only. Delivery to ANY member (whether the frame came over UDP or a link) uses that member's link when one is bound, else UDP to its observed endpoint, else the frame is dropped. The server's per-link send queue is bounded (1024 frames) and drops the OLDEST frame when full, so one stalled consumer never blocks relay to others. Member removal (leave, eviction, revoke, shutdown) closes its link.
7. **Node rules.** A tcp node is relay-only: it never sends a UDP datagram (no `WhoAmI`, no direct or candidate sends) and never learns a direct endpoint from link frames (they are treated as relayed — "from the server"). It re-opens the link after every (re)registration with the new token; a link lost while the control channel stays up is re-dialled with the same token (reference backoff 1→2→4…30 s). While the link is down, outbound frames are dropped (handshake retries and keepalives heal the session).

## Handshake (`Noise.cs`, protocol name `"IdNet-XK-1"`) — XK-like, initiator knows responder's static from the directory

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

```
privA       = 4141...41 (32x 0x41, clamped by X25519 internally)
pubA        = 7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522
nodeIdHex   = 2397429a87d7d9ba0bbcf46f399ec017
psk         = "test-mesh-psk-0123456789abcdef" (UTF-8 bytes)
networkId   = "default"
AuthMac     = 3eb36f2d3874ad5691ef8a313a8fc44f0ec5767f7016f41ea22d0b7f10cd3f0d   (network-bound, see above)

WhoAmI frame, srcId=a0..af, dstId=00..0f:
  49444e31 06 a0a1...aeaf 0001...0e0f   (full hex: 49444e3106a0a1a2a3a4a5a6a7a8a9aaabacadaeaf000102030405060708090a0b0c0d0e0f)
endpoint 203.0.113.9:7443 = 00 cb007109 1d13 → hex "00cb0071091d13"

transcript(eA=00..1f, eB=01..20, sA=pubA)
  = 8389838c8fd0e79c8b98e84a1a5967e873885c4c18b58b29aa9a121d28e9a93c

CipherState(key=42x32, counter 0) seal("idnet") =
  0000000000000000 || ct||tag → "000000000000000030028a4e69bbfcd0992cfae27ebf35980c5bebea4e"

control Register JSON (exact bytes, discriminator first; Network is REQUIRED — a register without it is refused; no
DNS fields since plan dns-two-mode-unification — a legacy `Dns` field from old peers parses harmlessly as an
unknown-field skip):
  {"t":"register","NodeIdHex":"2397...ec017","PubKeyHex":"7a1a...8522","Hostname":"phone","Gateway":true,"Network":"default","AuthMac":"3eb3...3f0d"}
control Ping JSON: {"t":"ping"}

data-link (token = 00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff):
  hello JSON:    {"t":"data-link","NodeIdHex":"2397429a87d7d9ba0bbcf46f399ec017","Token":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}
  accepted JSON: {"t":"data-link-ok"}
  registered with token (AssignedIp=100.64.0.2, no peers, other optional fields null):
                 {"t":"registered","AssignedIp":"100.64.0.2","Peers":[],"DataToken":"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"}
  a registered WITHOUT DataToken still parses (DataToken = null) and re-serializes without the key
  binary frame of the 5-byte datagram 49444e3106 → "000549444e3106"
  malformed (reader must reject): "0000" (len 0), "00" (truncated header), "000501020304" (payload 4 of 5 bytes)
  writer refuses len 0 and len 65536; frames of 1, 1600 and 65535 bytes round-trip; EOF at a boundary = clean end
```

## Obfuscation ("stealth", anti-DPI) — always on

ALWAYS ON in current builds: there is no client-side opt-out anymore (no flag, no checkbox, no profile field — `MeshNode.Options.Stealth` defaults to `true`, and the only remaining off-switches are internal: the embedded exit's loopback link and mixed-mode tests). Keys derive from the mesh PSK exactly as before: `SHA256(label || psk)` with labels `idnet-stealth-tcp-c2s-v1` / `-s2c-` (control, direction-separated) and `idnet-stealth-udp-v1`.

* Control TCP: sealed from byte one — the FIRST frame of every current-build client already arrives as `[4-byte BE len][nonce(12)||ct||tag]` sealing the whole plain frame.
* UDP envelope: sealed as `[nonce][ct||tag]` over the full `Wire` datagram with 0..32 B random padding (also inside control seals, up to 64 B) so sizes stop fingerprinting. A node seals for any peer it has not heard from yet and afterwards mirrors that peer's mode (`LastRxSealed`): once a peer proves itself plain, replies stay plain, because an old stealth-off peer could never open a sealed frame. Receivers dual-parse — magic first, then box open — so mixed meshes work and the relay still forwards verbatim; a wrong PSK simply fails authentication like foreign traffic.
* TCP data-link: the hello/accept pair is sealed like any control frame; the binary datagrams after it are NOT re-sealed — each carries the same stealth box it would carry on UDP.

**Interop.** Servers keep dual-mode acceptance so older plain members and the loopback embedded exit interoperate unchanged: on control TCP the server sniffs the first body byte (`{` = plain JSON, anything else = sealed), and on UDP `Wire.TryParseAny` dual-parses every datagram (plain magic first, then stealth-box open). The client flag `--stealth` is a deprecated no-op — accepted so old units/scripts still start, it logs one warning and is ignored. Minted configs still carry `"stealth": true`, purely as wire compat read by OLD clients (which then seal too); current builds ignore the field entirely.
