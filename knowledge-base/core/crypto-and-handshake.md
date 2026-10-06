---
type: Reference
title: Cryptography & handshake
description: Primitives and XK-like authenticated key exchange, transport frames, replay protection.
tags: [crypto, handshake, security]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-22T00:00:00Z }
---

# Cryptography & handshake

All protocol crypto lives in `src/IdNet.Core/Crypto/Crypto.cs` (primitives), `Noise.cs` (handshake) and `CipherState.cs` (transport framing). The primitives are vetted libraries; the *protocol* around them is purpose-built for idnet.

> ⚠️ This handshake was designed from first principles for this project. It has unit tests (`tests/IdNet.Tests/HandshakeTests.cs`) covering mutual authentication, tamper rejection and replay — but it has **not** had an external security audit. See [security-and-limitations.md](security-and-limitations.md).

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

## Handshake — XK-like, protocol name `"IdNet-XK-1"`

Precondition: **the initiator already knows the responder's static public key** (it is in the peer directory). The responder learns the initiator's static only by decrypting message 1.

```
m1 = eA ‖ AEAD_{k1}( sA )          k1 = HKDF(es, "idnet-k1")        es = DH(eA_priv, sR)
m2 = eB ‖ tag                       tag = Seal(k2, aad=transcript, "")

    ss         = DH(sA_priv, sR)   == responder's DH(sR_priv, sA)     (mutual static binding)
    ee         = DH(eA_priv, eB)                                        (forward secrecy)
    k2         = HKDF( es ‖ ss ‖ ee , "idnet-k2" )
    transcript = SHA-256( "IdNet-XK-1" ‖ eA ‖ eB ‖ sA )
```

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

so `A.send == B.recv` and vice versa, while the two directions use **different** keys (no nonce reuse across a session). Both sides also store an equal `TranscriptHash`.

## Transport frames (`CipherState`)

One `CipherState` per direction. A frame is:

```
[ counter : u64 big-endian ][ ciphertext ‖ tag(16) ]
```

- The AEAD nonce comes from the same counter; the 8-byte header is passed as **associated data**, so a frame cannot be reordered or replayed without breaking its tag.
- A **sliding-window replay guard** (window = 64 frames) additionally rejects captured-but-valid-looking replays: it tracks the highest accepted counter plus a 64-bit bitmap of recent counters, tolerating UDP reordering up to 64 behind and dropping duplicates or too-old frames (`IsFresh`/`MarkAccepted`).
- `Reset(newKey)` zeroes counters + keys for reuse after a re-handshake on the same connection.

## Known gaps / hardening TODOs (be honest)

1. **Handshake→transport binding is implicit.** The session key commits to both ephemerals and statics, but the stored `TranscriptHash` is *not* mixed into transport keys nor used as AAD on the first data frame. Binding it explicitly would prevent certain cross-session splice attacks — a cheap hardening step not yet done.
2. **No PSK / post-compromise ratchet.** Re-handshakes reset counters but there's no continuous key rotation; long-lived sessions keep one set of keys until torn down.
3. **Not audited.** Treat as experimental crypto-adjacent code, reviewed only by unit tests.
