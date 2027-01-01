---
type: Reference
title: Cryptography & handshake
description: Primitives, the peer ↔ peer XK-like key exchange, the client ↔ server Noise IK session (Elligator2, session ciphers, rekey), transport frames, replay protection.
tags: [crypto, handshake, security]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-31T02:50:24+05:00 }
---

# Cryptography & handshake

All protocol crypto lives in `src/IdNet.Core/Crypto/Crypto.cs` (primitives), `Noise.cs` (handshake) and `CipherState.cs` (transport framing). The primitives are vetted libraries; the *protocol* around them is purpose-built for idnet. `NoiseIK.cs` and `Elligator2.cs` add a standard Noise IK handshake and Elligator2 key hiding; together with `SessionKeys.cs`, `SessionCipher.cs`, `DatagramPlane.cs`, `ReplayWindow.cs`, `Tai64N.cs` and `Protocol/ControlSession.cs` they form the **client ↔ server session** that seals everything a node exchanges with the server (see [Noise IK](#noise-ik-client--server), [Session layer](#session-layer-built-on-noise-ik) and [Elligator2](#elligator2-encoding) below).

> ⚠️ This handshake was designed from first principles for this project. It has unit tests (`tests/IdNet.Core.Tests/HandshakeTests.cs`, `HandshakeVectorsTests.cs`) covering mutual authentication, tamper rejection, replay and byte-exact golden vectors — but it has **not** had an external security audit. See [security-and-limitations.md](security-and-limitations.md).

## Primitives (`Crypto` class)

| Operation | Implementation | Notes |
|---|---|---|
| X25519 DH | BouncyCastle `X25519Agreement` | 32-byte shared secret; used for all key agreement. |
| AEAD | .NET built-in `ChaCha20Poly1305` | Key 32, nonce 12, tag 16. Output is `ciphertext‖tag`. |
| KDF / Split | HKDF-SHA256 (`System.Security.Cryptography.HKDF`) | `HkdfSplit(ck)` → two independent 32-byte keys via a single 64-byte expand. |
| Hash | SHA-256 | Transcript hashing, NodeId fingerprints. |

**Nonce construction.** ChaCha20's 12-byte nonce is `[4 zero bytes ‖ counter as little-endian u64]` (`CounterNonce`). The same `counter` value also appears (big-endian) in the frame header and is bound into the AEAD as associated data — see transport below.

## Identity keys

Each node has a long-term X25519 static keypair (`KeyPair`, persisted as hex JSON). Let:
- initiator A: private `sA_priv`, public `sA`
- responder B: private `sR_priv`, public `sR` (= the "rs" that A already knows from the directory)

## Handshake — XK-like, protocol name `"IdNet-XK-2"`

Precondition: **the initiator already knows the responder's static public key** (it is in the peer directory). The responder learns the initiator's static only by decrypting message 1.

```
m1 = eA ‖ AEAD_{k1}( sA )          k1 = HKDF(salt = "idnet-k1", ikm = es, info = ∅)        es = DH(eA_priv, sR)
m2 = eB ‖ tag                       tag = Seal(k2, aad=transcript, "")

    ss         = DH(sA_priv, sR)   == responder's DH(sR_priv, sA)     (mutual static binding)
    ee         = DH(eA_priv, eB)                                        (forward secrecy)
    transcript = SHA-256( "IdNet-XK-2" ‖ eA ‖ eB ‖ sA )
    k2         = HKDF(salt = "idnet-k2", ikm = es ‖ ss ‖ ee, info = transcript)   — the transcript rides in the info slot
```

`HKDF` here is full RFC 5869 HKDF-SHA256 with a 32-byte output. The label is the **salt**, not the info: `Noise.cs` passes it as the third positional argument of `Crypto.Hkdf(ikm, outputLen, salt, info)`. `k1` keeps the empty-info layout every shipped build derives; `k2` carries the handshake **transcript** in the info slot, so every transport frame is keyed by the handshake that made it (the transcript is the AAD of m2's tag as well). The label stays in the salt for both keys — moving it to info would break the handshake with every old peer. The session layer below puts its label in the info slot instead (`SessionKeys`).

Because the transcript commits to the protocol name, the two names derive different keys for the same DH inputs: a peer still on the old derivation (`"IdNet-XK-1"`, `info = ∅`) and a node on this one (`"IdNet-XK-2"`) establish **no** peer session until both sides upgrade — the mismatch fails closed: the mismatched side establishes no session and silently drops the reply (the upgraded side still answers the version-invariant m1; the reply is rejected as unverifiable). And since #681 the upgraded side's directory peer entry is gated on completion: an m1 from a source the directory does not already carry leaves the responder's keys in a transient pending structure — no entry, no keys — materialised only when the first Data frame from that source opens under them, and expired after the handshake retry window if none does, so a version-mismatched (or any other) handshake that never completes leaves no directory peer entry behind (`MeshResponderGateTests`; a source the directory DOES carry keeps the install-on-m1 path, its entry being directory-driven). The client ↔ server session layer is untouched, so members keep coordinating throughout (the upgrade note is in [deploy-run.md](../guides/deploy-run.md)).

Byte layout on the wire (inside a UDP envelope body, see [wire-protocol.md](wire-protocol.md)):

| Message | Bytes | Size |
|---|---|---|
| `m1` (`HsInit`) | `eA(32) ‖ sealed(sA)(32+tag16)` | 80 |
| `m2` (`HsReply`) | `eB(32) ‖ tag(16)` | 48 |

### Why it authenticates both sides (on completion)

- **Responder authenticity to A:** the only way to produce a `tag` that verifies under `k2` is to know `ss = DH(sA, sR)`. An attacker without `sR_priv` cannot even read `m1` (sealed under `es`, which needs `sR`) to learn `sA`, and cannot compute `ss`.
- **Initiator authenticity to B:** a completed handshake means the peer could derive matching transport keys — which requires both ephemerals and the static binding. As in Noise, authentication is only guaranteed for *completed* sessions; an attacker who can't complete never gets traffic accepted.

### Transport key split (direction separation)

`(ka, kb) = HkdfSplit(k2)` with:
- initiator A → `SendKey = ka`, `RecvKey = kb`
- responder B → `SendKey = kb`, `RecvKey = ka`

so `A.send == B.recv` and vice versa, while the two directions use **different** keys (no nonce reuse across a session). Both sides also store an equal `TranscriptHash` — the very transcript `k2`'s info slot commits to.

**Golden vectors.** `tests/IdNet.Core.Tests/Vectors/HandshakeVectors.cs` (`HandshakeVectorsTests`) pins the v2 derivation byte-exact — transcript, `k2`, the split keys and `m1` — computed independently of the implementation, and keeps the v1 vectors of the same inputs as negative tests: v1 keys and messages fail closed under v2. A property test covers splice resistance: identical DH inputs under a differently ordered transcript derive different keys, and frames sealed under one session never open under the other's. `ProtocolVectorsTests.Noise_Transcript_Hash` pins the transcript over fixed raw inputs (the value in [PROTOCOL.md](PROTOCOL.md#golden-test-vectors-fixed-inputs)).

## Transport frames (`CipherState`)

One `CipherState` per direction. A frame is:

```
[ counter : u64 big-endian ][ ciphertext ‖ tag(16) ]
```

- The AEAD nonce comes from the same counter; the 8-byte header is passed as **associated data**, so a frame cannot be reordered or replayed without breaking its tag.
- A **sliding-window replay guard** (window = 64 frames) additionally rejects captured-but-valid-looking replays: it tracks the highest accepted counter plus a 64-bit bitmap of recent counters, tolerating UDP reordering up to 63 behind and dropping duplicates or too-old frames (`IsFresh`/`MarkAccepted`).
- **Thread-safety.** `Seal` is safe to call concurrently — it reserves its counter atomically — but `Open`'s check-and-mark is **not**: two concurrent opens can both pass `IsFresh` before either `MarkAccepted` lands and admit a replay. One instance carries one peer's receive direction, so the **caller** serializes access per peer — `MeshNode` does it with the `lock (peer)` around `OnData`; nothing inside `CipherState` makes sharing safe. Contrast `SessionCipher`, whose replay check-and-mark IS atomic ([Session layer](#session-layer-built-on-noise-ik)).
- No in-place reset: a re-handshake never reuses a `CipherState` — `MeshNode` installs new instances (fresh key, send counter 0, empty replay window). The replaced **receive** cipher is not dropped outright: it is retained as a generation that keeps opening frames until its own grace ends (10 s — the control plane's `RekeyGrace` window, for the same reason: a frame sealed under the old send key, still in flight when the peer switched, must not be lost), newest first and capped at `DatagramPlane.MaxReceiveGenerations` = 64 — over the cap the oldest generation is evicted early and frames sealed under it then fail to open (counted at the drop stage, never silently lost); replay stays per generation. The replaced **send** cipher is dropped — the peer still accepts its key for the grace. Key bytes are not zeroed (left to the GC).

## Noise IK (client ↔ server)

> **Status: in use.** `src/IdNet.Core/Crypto/NoiseIK.cs` drives every client ↔ server session: `ControlSession` runs it with prologue `idnet-session-v1` and the `Elligator2Codec` (client static = its server-minted X25519 node key, server static = `<data>/server-key.json`). The byte layouts are normative in [PROTOCOL.md](PROTOCOL.md#session-layer-client--server); how the session keys are used is summarised in [Session layer](#session-layer-built-on-noise-ik) below. The peer ↔ peer XK-like handshake above is unrelated — it still runs end to end inside the relayed datagrams, and this session layer does not touch its keys. Like the rest of this file, it has **not had an external security audit**.

**Pattern** `Noise_IK_25519_ChaChaPoly_SHA256` (`NoiseIK.ProtocolName`), Noise spec rev 34, implemented on the project's own primitives (no external Noise library):

```
<- s
...
-> e, es, s, ss
<- e, ee, se
```

- **Symmetric state** (`internal NoiseSymmetricState`, spec §5.1–5.2): `h`, `ck`, `k`, `n` with `MixHash`, `MixKey`, `EncryptAndHash` / `DecryptAndHash` (AD = `h`) and `Split`. Hash SHA-256; AEAD = `Crypto.Seal` / `Open` (ChaCha20-Poly1305, nonce = 4 zero bytes ‖ `n` as u64 LE — already the Noise format); nonce 2^64−1 is reserved and throws. The Noise HKDF is RFC 5869 with salt = `ck`, ikm = DH output, empty info, 64 bytes (via `Crypto.HmacSha256`) — deliberately **not** `Crypto.HkdfSplit`, which takes `ck` as IKM with no salt.
- **Initialisation and prologue.** `h = ck` = the protocol name (exactly 32 bytes, so used unhashed), then `MixHash(prologue)`, then `MixHash(responder static)` for the `<- s` pre-message. Both sides must pass the same prologue, otherwise message 1 fails to decrypt.
- **Initiator** knows the responder's static public key; the **responder** learns the initiator's static key from m1. `ReadMessage1` proves nothing about freshness or authorisation — the caller decides whether it trusts that static key.

**Ephemeral codec seam.** The `e` tokens go through `IEphemeralCodec` (`Generate()` → `EphemeralKeyPair(PrivateKey, Wire)`, `Decode(wire)` → X25519 u). Both codecs put exactly 32 bytes (`NoiseIK.EphemeralLength`) on the wire:

| Codec | Wire bytes for `e` | Use |
|---|---|---|
| `IdentityCodec.Instance` | the X25519 public key as is (standard Noise) | official test vectors; recognisable on the wire |
| `Elligator2Codec.Instance` | an Elligator2 representative from `Elligator2.GenerateHiddenKeyPair()` | production: indistinguishable from random bytes |

The transcript always mixes the **decoded** public key, on both sides (the sender decodes its own wire bytes too). With `IdentityCodec` that is exactly standard Noise, so the vectors stay valid. With `Elligator2Codec` it is the *dirty* u the representative decodes to (see below), not the clean public key of the private key: the receiver can only see the dirty u, so the sender must hash the same bytes. DH against the dirty u equals DH against the clean key, so the key schedule is unaffected. Consequence: the two most significant bits of a representative, which `Decode` ignores, are **not authenticated** — flipping them on the wire changes neither the transcript nor any derived key (tested), which is harmless. Any other bit flip fails the handshake.

**API**

| Member | Meaning |
|---|---|
| `new NoiseIK.Initiator(localStaticPriv, remoteStaticPub, prologue, codec, ephemeral = null)` | `ephemeral` (copied) is for test vectors only; `null` generates one with `codec`. Reusing an ephemeral destroys forward secrecy. |
| `Initiator.WriteMessage1(payload)` → m1 | `-> e, es, s, ss` + payload |
| `Initiator.ReadMessage2(m2)` → payload | `<- e, ee, se`; authenticates the responder |
| `new NoiseIK.Responder(localStaticPriv, prologue, codec, ephemeral = null)` | |
| `Responder.ReadMessage1(m1)` → `(RemoteStaticPub, Payload)` | |
| `Responder.WriteMessage2(payload)` → m2 | |
| `Split()` → `(SendKey, RecvKey)` | once, after the last message; zeroes the remaining handshake state |
| `HandshakeHash` | final `h` (a copy), for channel binding; throws `InvalidOperationException` before completion or after a failure |
| `Message1Length(p)`, `Message2Length(p)`, `EphemeralLength` = 32, `MaxMessageLength` = 65535 | size helpers |

**Message sizes** (payload length `p`, AEAD tag 16; asserted by tests):

| Message | Layout | Size |
|---|---|---|
| m1 | `e(32) ‖ EncryptAndHash(s_I)(32+16) ‖ EncryptAndHash(payload)(p+16)` | 96 + p |
| m2 | `e(32) ‖ EncryptAndHash(payload)(p+16)` | 48 + p |

Messages are capped at 65535 bytes as in the spec; an oversized outgoing payload throws `ArgumentException` before any state change (the object stays usable).

**Split direction.** `Split()` derives `(k1, k2)` from the final `ck`: k1 encrypts initiator → responder, k2 the reverse. The initiator gets `SendKey = k1, RecvKey = k2`, the responder the opposite, with nonces 0, 1, … per direction in `Crypto.Seal` format. Transport framing, padding, replay windows and rekeying are not part of this primitive (they come with).

**Failure and poisoning.** Each step runs exactly once and in order (initiator `WriteMessage1` → `ReadMessage2` → `Split`; responder `ReadMessage1` → `WriteMessage2` → `Split`); anything else throws `InvalidOperationException`. Any failure inside a step — wrong length, AEAD authentication failure (tampered byte, wrong responder static, mismatched prologue), an all-zero DH result from a low-order peer key — **poisons** the object: static and ephemeral private keys, `ck`, `h` and `k` are zeroed with `CryptographicOperations.ZeroMemory`, `CryptographicFailure` is thrown, and every later step or `Split` throws `CryptographicFailure` too. A failed handshake is never retried; start a new one. On success the private keys are zeroed as soon as the handshake completes, `ck` by `Split`. Low-order keys: BouncyCastle's `X25519Agreement` (inside `Crypto.Dh`) already throws on an all-zero result; `NoiseIK` maps that to `CryptographicFailure` and also checks the output with a branch-free OR.

**Forged-input contract.** Against attacker-supplied bytes the `Handshake` (XK) API throws **only** `CryptographicFailure`: `Unframe(m, expectedLen)` demands exactly `M1Len` (80) / `M2Len` (48) bytes before touching the buffer — any other length, oversized as well as undersized, is a cryptographic refusal, not an `IndexOutOfRangeException` — and every DH inside the steps runs through a local wrapper mapping `Crypto.Dh`'s all-zero-result `InvalidOperationException` onto the same poisoned `CryptographicFailure` (the `InvalidOperationException` above therefore marks only programmer misuse of the step sequence — never wire input). This is what lets a responder's catch-all UDP receive loop `catch (CryptographicFailure)` and drop a forged handshake silently without a fault-handler path. Pinned by `HandshakeTests.ActiveProbe_ForgedMessages_OnlyEverThrowCryptographicFailure` (truncated/garbage m1+m2 sweeps, all-zero remote static).

**Claimed-static binding on the responder.** XK m1 hands over `sA` encrypted — it authenticates nothing about *who* is claiming it. A mesh node answers an `HsInit` (relayed *or* LAN-direct during a control outage) only when `Identity.Fingerprint(static decrypted from m1)` equals the envelope's source id, which the session layer already authenticated (`Handshake.Initiate` with the sender's own key): mismatch throws `CryptographicFailure`, dropped silently before any peer entry is created or its keys touched, so a member cannot poison another node's peer book under a foreign identity. Honest handshakes are unaffected — the claim is the sender's real key. **Completion gating (#681).** Past the fingerprint gate, the relayed responder does not create a directory peer entry on m1 for a source the directory does not already carry — it holds the keys pending and materialises the entry only when the first Data frame from that source opens under them (the two-message exchange's only observable completion evidence), expiring the pending after the handshake retry window if none does. An incomplete handshake therefore leaves no directory peer entry; a source the directory already carries keeps the install-on-m1 path (`node-agent.md` → Session establishment). The LAN-direct outage responder is unchanged — its gate already requires a directory-known source.

**Constant time.** Secrets only flow through X25519 (BouncyCastle, constant time), HMAC-SHA256 and ChaCha20-Poly1305; branches depend only on lengths, state and step success. Not thread-safe (one handshake per thread).

**Test vectors** (`tests/IdNet.Core.Tests/Vectors/NoiseIKVectors.cs`, `tests/IdNet.Core.Tests/NoiseIKTests.cs`): every `Noise_IK_25519_ChaChaPoly_SHA256` entry of the official vector files as shipped by snow — <https://github.com/mcginty/snow> at commit `8ac60f51cfe3e010c84f0a454cc575ad9204fa12`, `tests/vectors/cacophony.txt` (1 entry; cacophony is released under the Unlicense) and `tests/vectors/snow.txt` (1 entry; snow is Apache-2.0 OR MIT). Both run with `IdentityCodec`: m1/m2 byte-exact, payloads, the cacophony handshake hash, crosswise split keys and all 6 transport messages. Property and negative tests cover the Elligator2-codec round trip, every-byte tampering of m1/m2, wrong responder static, truncation, reuse, low-order points and zeroing after a failure.

**Measured cost** (full handshake = both objects, m1, m2, both `Split`, including generating both ephemerals; 100 iterations on the x86 dev machine, Debug build): **≈ 5 ms with `Elligator2Codec`** (4.8–5.2 ms; 5.9 ms in one Release run) and **≈ 1 ms with `IdentityCodec`** (0.8–1.0 ms). The planning estimate was 0.5–1 ms; the Elligator codec is about 5× over it. The extra ~4 ms is the two hidden key pairs (rejection sampling plus `BigInteger` field arithmetic, ~0.5–0.9 ms CPU each). Timings are noisy on that machine and not yet measured on ARM.

## Elligator2 encoding

> **Status: in use.** `src/IdNet.Core/Crypto/Elligator2.cs` is used by `Elligator2Codec` in `NoiseIK.cs`, which every client ↔ server handshake and rekey uses, so the ephemerals in m1 / m2 look like random bytes on the wire. Not externally audited.

Purpose: make ephemeral keys on the wire indistinguishable from uniform random bytes. A raw Curve25519 public key is a DPI fingerprint (top bit always clear, low bits that reveal the subgroup). Elligator2 maps between Montgomery u-coordinates and 32-byte **representatives**.

**Port of Monocypher.** The code is a line-by-line port of Monocypher's Elligator scheme (`crypto_elligator_map`, `crypto_elligator_rev`, `crypto_x25519_dirty_fast`, `crypto_elligator_key_pair` in `src/monocypher.c`) — <https://github.com/LoupVaillant/Monocypher> at commit `f5f0a19a5dc6c14a49adb3cd63ea79a60f6ba77b`, licence BSD-2-Clause OR CC0-1.0. Nothing is written from scratch.

| Member | Map | Behaviour |
|---|---|---|
| `Elligator2.Decode(representative)` → u | direct (`crypto_elligator_map`) | total: every 32-byte string decodes; the top 2 bits are ignored, so the 254-bit r is always canonical; output is a canonical 32-byte u |
| `Elligator2.TryEncode(u, tweak, representative)` → bool | inverse (`crypto_elligator_rev`) | a representative exists iff u ≠ −A and −2u(u + A) is a square (about half of all u, independent of the tweak); tweak bit 0 picks the root (v sign), bits 6–7 become the representative's top 2 bits; the non-negative root is taken, so r < 2^254; false → output zeroed |
| `Elligator2.GenerateHiddenKeyPair()` → `(Priv, Pub, Representative)` | `crypto_elligator_key_pair` | random private key + random tweak, retry until the dirty public key encodes (~2 tries); `Pub` is the clean public key, for diagnostics only — the wire carries `Representative` |

One deliberate difference from Monocypher's C code: `TryEncode` **rejects u = −A** (as the paper and Monocypher's reference `elligator.py` do); the C code returns representative 0, which decodes to 0, not −A. No upstream vector covers that input.

**Dirty keys — why.** A clean X25519 public key is always in the prime-order subgroup. Only one curve point in eight is, so representatives of clean keys decode to points an observer can test for subgroup membership — a perfect distinguisher. Following Monocypher, the encoded key is *dirty*: `[clamp(k)]·B + [k mod 8]·lop`, where lop is a point of order 8 and `k mod 8` are the 3 low bits of the raw private key (cleared by clamping, so not key material). The encoded point is then uniform over the whole curve. The peer's clamped scalar is a multiple of 8 and annihilates the low-order component, so `X25519(peerPriv, Decode(representative)) == X25519(peerPriv, Pub)` (property test, 1 000 iterations). The dirty u is computed from two constant-time BouncyCastle X25519 calls (scalars `clamp(k)` and `clamp(k) + 8`), y-recovery without a square root, and a Montgomery chord addition with the public low-order table entry; 36 dirty-key vectors generated with Monocypher's reference `elligator_scalarmult.py` pin the result.

**Random top bits.** The inverse map produces only 254-bit values, so the two most significant bits of every representative are random tweak bits; `Decode` ignores them. A test over 10 000 generated representatives checks every one of the 256 bit positions is within 0.5 ± 0.03.

**Variable time on public values only.** GF(2^255−19) arithmetic uses `System.Numerics.BigInteger` and is **variable-time on purpose**. The private scalar only goes through BouncyCastle's constant-time X25519; the `BigInteger` code works on the clean point P, P + [8]B, the dirty point D and the cofactor c, all of which anyone can compute from the published dirty key, so timing reveals nothing about the scalar modulo the group order. Keys that fail to encode are discarded and never published. The only branch on raw secret bits not in Monocypher is the clamped-scalar overflow case, taken with probability 2^-252. Cost: ~0.5–0.9 ms CPU per hidden key pair on the x86 dev machine.

**Test vectors** (`tests/IdNet.Core.Tests/Elligator2Tests.cs`, data inline with source, commit and licence in the header), all from Monocypher at `f5f0a19`:
- direct map: 92 (representative, u) pairs — `tests/gen/vectors/elligator_dir` plus the deterministic output of `tests/gen/elligator-direct.py` (seed 12345), the same `elligator_dir.all.vec` upstream's `test.c` uses;
- inverse map: 77 (u, tweak, status, representative) vectors, 9 of them "no representative" — `tests/gen/vectors/elligator_inv` plus `tests/gen/elligator-inverse.py` (seed 12345);
- dirty keys: 36 vectors from `tests/gen/elligator_scalarmult.py` (Monocypher ships none for `crypto_x25519_dirty_fast` / `crypto_elligator_key_pair`; its `test.c` checks them only by properties).

## Session layer built on Noise IK

What the client ↔ server session adds on top of `NoiseIK` (normative layouts: [PROTOCOL.md](PROTOCOL.md#session-layer-client--server)):

- **Handshake payloads** (`ControlSession`): m1 = `TAI64N ‖ padLen ‖ Register JSON ‖ pad 0..64`, m2 = `padLen ‖ Registered JSON ‖ pad 0..64`. The TAI64N stamp (`Tai64N`, WireGuard's encoding: `2^62 + 10 + unix seconds` BE, then nanoseconds BE; `Now()` is strictly increasing in-process) lets the server reject a replayed m1: it must be strictly newer than the last stamp accepted for that node (the floor), or be an **unseen** stamp strictly inside its 5-minute past window — any stamp already accepted for that node is a replay and is refused (`Tai64NReplayFloor` keeps the floor plus the stamps accepted inside its window, at most `MaxSeen` = 64, pruned at `floor − window`; while it is full only a strictly newer stamp is admitted, and that cap is strict — the room is made (the oldest stamp evicted) *before* the new one is stored, so the table never holds more than `MaxSeen` entries at any point, not even transiently between the window prune and the add), a stamp at or older than the window edge stays refused, and an admitted in-window stamp never rewinds the floor. Registration and rekey share the one table, which the coordination server persists across restarts (`<data>/replay-floor.json`); the remaining residuals are an m1 the server never received (lost in transit), which an observer who recorded it can replay once inside the window, and — on a crash — the stamps accepted since the last flush, which the persisted table lost ([security-and-limitations.md](security-and-limitations.md#residual-risks-of-the-session-layer)). The same stamp is admitted only through a future-skew bound: `Tai64N.IsSane(stamp, nowUtc)` refuses anything more than `Tai64N.MaxFutureSkew` = 5 min ahead of the server clock (a client clock may lag freely, run ahead only within the window) — checked at BOTH registration and rekey admission, before the replay-floor comparison, because one far-future stamp accepted — or even stored on a refusal — would raise the floor past every honest handshake and permanently lock the node out (self-DoS); a refused far-future rekey installs and stores nothing, leaving the floor unpoisoned.
- **Key schedule** (`SessionKeys.Derive` / `FromHandshake`): `HKDF-SHA256(ikm = k1‖k2, salt = handshake hash, info = label)` for `idnet-{tcp,udp,link}-{c2s,s2c}`; `FromHandshake` swaps the responder's `Split()` pair back to the canonical order so both sides derive identical keys. `ForInitiator()` / `ForResponder()` give each side its send/receive view.
- **`SessionCipher`** (one direction of one plane): `[random nonce 12][ChaCha20-Poly1305(seq u64 BE ‖ padLen ‖ payload ‖ pad)]`, AAD empty, overhead 37 + pad. `ForControl` = pad 0..64 + **strict** sequence (first 0, then exactly +1); `ForDatagrams` = pad 0..32 + a **64-entry replay window** (`ReplayWindow`, the same algorithm as `CipherState`'s guard). Thread-safe: the send seq is reserved atomically, the one `ChaCha20Poly1305` runs behind a lock (the OpenSSL-backed instance is not safe for concurrent use — racing it once corrupted the cipher state, a SIGSEGV in `EVP_EncryptUpdate`), and the replay check-and-mark is atomic, so a datagram opened concurrently is accepted at most once. A failed open never burns a sequence number.
- **`DatagramPlane`** (UDP or data-link, rekeyable in place): the send cipher is swapped atomically; the receive side keeps every installed generation and opens under each one until its own grace ends (10 s, earned when the generation is replaced) — the grace is **per generation**, so a rekey cadence faster than the grace does not shorten it to a single interval and a frame delayed two generations back still opens inside the grace. Retention is capped at `MaxReceiveGenerations` = 64 (the grace window's worth of rekeys at the fastest sane cadence): over the cap the oldest generation is evicted early — frames sealed under it then fail to open, counted at the drop stage — which bounds both memory and the worst-case AEAD opens one unopenable datagram can force (one per retained generation). Only generations, never packets, are retained; replay stays per generation.
- **Rekey** (`BeginRekey` / `AcceptRekey`, `WriteThenSwitchSendKeyAsync`, `ArmReceiveKey`): every 5 minutes a fresh IK exchange with the same statics rides inside the sealed control channel (`rekey-init` / `rekey-ok`), giving every plane fresh keys with forward secrecy for the old ones once both sides have dropped them.

## Known gaps / hardening TODOs (be honest)

These concern the **peer ↔ peer** XK-like session; the client ↔ server session binds its keys to the Noise handshake hash and rekeys every 5 minutes.

1. **No pre-shared key / post-compromise ratchet.** Long-lived peer sessions no longer keep one key set until torn down — every established session **rekeys periodically** ([peer-session rekey](node-agent.md#session-establishment)): a fresh XK handshake (fresh ephemerals, so fresh `ee`) to the peer on a per-peer jittered deadline (`Options.PeerRekeyInterval`; null = 5 min mirroring the control-plane cadence, `TimeSpan.Zero` = off — one key set for the session's lifetime), riding the existing relayed `HsInit`/`HsReply` exchange with no wire-format change, completing through the reply path that installs the fresh pair (the replaced receive generation kept for the grace above) and re-arming the deadline. That bounds any single key set's lifetime — one interval plus the receive grace — when the rekey completes; an unanswered rekey is retried every handshake-retry window (8 s) while the session keeps working on the old keys, so the old key set persists until a rekey completes or the session is torn down. The fresh `ee` per re-handshake gives forward secrecy for the old keys once both sides have dropped them. What it does **not** buy is the ratchet itself: a node compromised mid-session reads everything it holds from that point on (the rekey rides through the compromised node), a key set captured while live is bounded in time rather than revoked, and there is still no pre-shared key.
2. **Not audited.** Treat as experimental crypto-adjacent code, reviewed only by unit tests.
