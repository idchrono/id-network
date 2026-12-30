// Golden vectors for the peer ↔ peer XK handshake (IdNet-XK-2) — spec #635 bound the handshake transcript into the
// transport keys (k2's HKDF info slot), retiring the v1 (IdNet-XK-1) derivation. The v1 vectors of the SAME inputs
// are kept as NEGATIVE tests: v1 keys and messages must fail closed under v2 (AEAD refusal / CryptographicFailure,
// no session, no reply) until every node upgrades.
//
// Inputs are the house golden constants: sA = 32×0x41 (PrivA), sR = 32×0x53, eA = 00..1f, eB = 01..20 — the same
// eA/eB/sA the transcript vector in ProtocolVectorsTests pins. Every value below was computed independently of the
// implementation (RFC 7748 X25519, RFC 5869 HKDF-SHA256, RFC 8439 ChaCha20-Poly1305) and is pinned byte-exact:
//   es = DH(eA_priv, sR_pub)   ss = DH(sA_priv, sR_pub)   ee = DH(eA_priv, eB_priv)
//   k1 = HKDF(salt = "idnet-k1", ikm = es, info = ∅)                          — unchanged by #635, so m1 never moved
//   m1 = eA_pub ‖ AEAD_k1(nonce 0, aad = eA_pub, pt = sA_pub)                 — version-invariant wire bytes
//   transcript_v2 = SHA-256("IdNet-XK-2" ‖ eA_pub ‖ eB_pub ‖ sA_pub)
//   k2_v2 = HKDF(salt = "idnet-k2", ikm = es ‖ ss ‖ ee, info = transcript_v2) — #635: the transcript rides in info
//   (ka, kb) = HKDF(salt = ∅, ikm = k2, info = ∅, 64 B) — the initiator sends ka, receives kb; the responder mirrors
//   m2 = eB_pub ‖ AEAD_k2(nonce 0, aad = transcript, pt = ∅)                  — tag only
// v1 of the same inputs: transcript over "IdNet-XK-1", k2 with info = ∅, and the m2 whose tag seals under those.

namespace IdNet.Tests.Vectors;

internal sealed record HandshakeVector(
    string StaticA,      // sA_priv — the initiator's static private key (32×0x41, the house golden identity)
    string StaticR,      // sR_priv — the responder's static private key (32×0x53)
    string EphemeralA,   // eA_priv — the initiator's ephemeral private key (00..1f); pinned for the golden vector, production generates fresh
    string EphemeralB,   // eB_priv — the responder's ephemeral private key (01..20)
    string M1,           // wire m1 = eA ‖ AEAD_k1(sA) — identical under v1 and v2 (k1 and the m1 layout never changed)
    string TranscriptV2, // SHA-256("IdNet-XK-2" ‖ eA ‖ eB ‖ sA) over the real public keys
    string K2V2,         // HKDF(salt = "idnet-k2", ikm = es‖ss‖ee, info = transcript_v2) — the transcript-bound transport key
    string SendKeyA,     // v2 ka = HkdfSplit(k2_v2)[0] — the initiator sends, the responder receives
    string RecvKeyA,     // v2 kb = HkdfSplit(k2_v2)[1] — the initiator receives, the responder sends
    string TranscriptV1, // SHA-256("IdNet-XK-1" ‖ eA ‖ eB ‖ sA) — the retired derivation, negative tests only
    string K2V1,         // HKDF(salt = "idnet-k2", ikm = es‖ss‖ee, info = ∅) — the pre-#635 transport key
    string SendKeyAV1,   // v1 ka — a frame sealed under it never opens under v2 keys
    string RecvKeyAV1,   // v1 kb
    string M2V1);        // wire m2 = eB ‖ tag — the v1 tag over (k2_v1, transcript_v1): fails closed under v2

internal static class HandshakeVectors
{
    public static readonly HandshakeVector[] All =
    [
        new(
            StaticA: "4141414141414141414141414141414141414141414141414141414141414141",
            StaticR: "5353535353535353535353535353535353535353535353535353535353535353",
            EphemeralA: "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f",
            EphemeralB: "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20",
            M1: "8f40c5adb68f25624ae5b214ea767a6ec94d829d3d7b5e1ad1ba6f3e2138285f3295242f09786c32e2e9be13359bcaffed9ea50a399f670b70d32e5b419983f2197202d2e1caa104f89bb81e7968fe4b",
            TranscriptV2: "5d0386b20574d8e8c0976722cabcd8dcfdb8ad77d52e2039e865aca19a90aeb9",
            K2V2: "d31826900197e48e3746182a5fae8eb09601769e258b866785e801d7fa38b9e9",
            SendKeyA: "d5495031795279a957e7f5a4225a92d15d0909ebe1b96af81e3ddf9e168860c9",
            RecvKeyA: "d4df8f25847607cdc5accf771e9d4ce0cd2c550bb65f1e1e83910c333f30db7b",
            TranscriptV1: "8042b5d648337105a8063af70f22b617f7bc5e02589b5bd5ffedb5aae15b00bb",
            K2V1: "878e650242f155a8cf5da26f9fe2ca5281d74d860779edd87baecb931f279780",
            SendKeyAV1: "4b22d14f80a44c5169f43448cdc7b6fce9f06b6b82bdbaa40dcd0b582c3925cb",
            RecvKeyAV1: "698523e4c1b84ec5d71f2c5399f011dba8970d2af83f2b9e177583efb58519d5",
            M2V1: "07a37cbc142093c8b755dc1b10e86cb426374ad16aa853ed0bdfc0b2b86d1c7c4ffe62fb9617223bb1bb76e5f059733b"),
    ];
}
