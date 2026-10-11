---
type: Reference
title: Wire protocol (v1) normative spec
description: Byte-level wire protocol specification for second implementations, pinned by golden test vectors.
tags: [protocol, wire-format, spec]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-22T00:00:00Z }
---

# idnet wire protocol (v1) — normative spec for second implementations

Everything here is implemented in `src/IdNet.Core` (`Wire.cs`, `Noise.cs`, `Crypto.cs`, `CipherState.cs`, `Control.cs`, `Identity.cs`) and pinned by golden tests in `tests/IdNet.Tests/ProtocolVectorsTests.cs`. A new client (Android/Kotlin, iOS) must match this byte-for-byte.

## Identity & membership

- Static identity: **X25519** keypair. NodeId = first 16 bytes of SHA-256(publicKey); hex-encoded lowercase for display/JSON (`Identity.Fingerprint`).
- Membership MAC (control-plane admission), **network-bound** — the only form the server accepts: `AuthMac = HMAC-SHA256(psk, networkId || "|" || nodeIdHex || "|" || pubKeyHex)` — ASCII pipes; `networkId` is the register frame's `Network` field, the two ids are lowercase-hex; result lowercase hex. PSK is the raw bytes of the network's shared secret. (An earlier unbound form `HMAC(psk, nodeIdHex||"|"||pubKeyHex)` for the `default` network is REMOVED — registering without `Network` is refused.)

## Control plane (TCP)

Framing: `[4-byte big-endian length][UTF-8 JSON]`, one polymorphic object per frame, discriminator property `"t"` written **first**. Unknown types must be ignored, not fatal. Types: `register` / `registered` / `rejected` (`{"t":"rejected","reason":"..."}` — server refuses the register (bad membership MAC), then closes; clients must surface it, never hang) / `peer-joined` / `peer-left` / `punch-req` / `punch-hint` / `ping` (node→server keepalive) — server replies to ping with a Pong on the same stream; any received frame refreshes liveness. A client waiting for `registered` must apply its own response timeout (~10 s) against silent servers. Optional version fields (`register.clientVersion`, `registered.serverVersion`, peer-entry `clientVersion`) carry each side's build stamp and are omitted when null — old peers/clients interoperate unchanged. The optional `registered.Update` field (`{"Version","BaseUrl","Artifacts":{platform→sha256}}`) announces client artifacts published on the server's public download endpoint for self-update; it is a FIELD, not a new message type (no discriminator change), omitted when the server has no published artifacts or downloads are disabled — old clients ignore unknown fields. Integrity: the per-platform SHA-256 map travels only over this authenticated channel while files come from the unauthenticated `baseUrl`, so a MITM can swap files but cannot forge their hashes.

Liveness contract: node sends `"t":"ping"` every 15 s of silence and treats the link dead after 60 s without any inbound frame; server evicts members silent >45 s (authoritative presence). Server closes all control connections on shutdown so clients observe EOF immediately.

## UDP data plane envelope (`Wire.cs`)

Every datagram: `[magic u32 BE = "IDN1" (0x49444E31)][type u8][srcId 16B][dstId 16B][body...]`.
Types: `1 HsInit`, `2 HsReply` (bodies are Noise m1/m2; an unanswered handshake attempt is re-initiated after ~8 s), `3 Data` (CipherState frame, see below — a zero-length payload inside the encrypted frame is a keepalive probe: it refreshes the receiver's liveness clock but is deliberately **not** answered in kind — an echo is itself a probe and two answering nodes would bounce empty frames at line rate forever — and it is never written to the TUN), `6 WhoAmI` (empty body; server replies type `7` with body = encoded endpoint and records the sender's observed address), `4 Ping` / `5 Pong` — plaintext liveness probes: a node answers only when srcId is a known member (no reflection for strangers); a directly-received Pong confirms the UDP path but, being unauthenticated, never counts as session life. A sweep every 20 s (`Options.KeepaliveInterval`) probes idle peers; a session with no *authenticated* reply for 3× that interval while we keep sending is torn down and re-handshaked (a restarted peer's reset counters would otherwise fail AEAD silently forever).
Server relays any non-WhoAmI datagram verbatim to `dstId`'s member. Endpoint encoding: `[family u8 0=v4|1=v6][addr][port u16 BE]`; endpoint lists prefix with `[count u8]`.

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

control Register JSON (exact bytes, discriminator first; Network is REQUIRED — a register without it is refused):
  {"t":"register","NodeIdHex":"2397...ec017","PubKeyHex":"7a1a...8522","Hostname":"phone","Gateway":true,"Dns":false,"Network":"default","AuthMac":"3eb3...3f0d"}
control Ping JSON: {"t":"ping"}
```

## Obfuscation ("stealth", anti-DPI) — optional, per-network

Enabled by the client (`up --stealth`, Android checkbox); the server auto-detects and needs no flag. Keys derive from the mesh PSK: `SHA256(label || psk)` with labels `idnet-stealth-tcp-c2s-v1` / `-s2c-` (control, direction-separated) and `idnet-stealth-udp-v1`.

* Control TCP: each frame becomes `[4-byte BE len][nonce(12)||ct||tag]` sealing the whole plain frame; server sniffs the first body byte (`{` = plain). Old clients unaffected.
* UDP envelope: sealed as `[nonce][ct||tag]` over the full `Wire` datagram with 0..32 B random padding (also inside control seals, up to 64 B) so sizes stop fingerprinting. Receivers dual-parse — magic first, then box open — so mixed meshes work and the relay still forwards verbatim; a wrong PSK simply fails authentication like foreign traffic.
