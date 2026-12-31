using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Crypto;
using IdNet.Tests.Vectors;
using Xunit;

namespace IdNet.Tests;

/// <summary>Golden vectors for the peer ↔ peer XK handshake (spec #635): the v2 derivation — the transcript riding
/// in k2's HKDF info slot under the IdNet-XK-2 name — pinned byte-exact, with the v1 (IdNet-XK-1) vectors of the
/// same inputs kept as negative tests: v1 keys and messages fail closed under v2 (AEAD refusal /
/// CryptographicFailure, no session, no reply) until every node upgrades.</summary>
public class HandshakeVectorsTests
{
    private static readonly HandshakeVector V = HandshakeVectors.All[0];

    private static byte[] Priv(string hex) => Convert.FromHexString(hex);

    /// <summary>The golden handshake driven through the real API with the vector's fixed ephemerals.</summary>
    private static (Handshake A, Handshake B, byte[] M1) RunGolden()
    {
        var sA = Priv(V.StaticA);
        var sR = Priv(V.StaticR);
        var (pending, m1) = Handshake.Initiate(sA, Crypto.PublicKeyFromPrivate(sR), Priv(V.EphemeralA));
        var (b, m2) = Handshake.Respond(m1, sR, Priv(V.EphemeralB));
        return (pending.Complete(m2), b, m1);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_V2_Handshake_Derives_The_Golden_Keys_Byte_Exact()
    {
        var (a, b, m1) = RunGolden();

        Assert.True(a.IsComplete && b.IsComplete);
        Assert.Equal(V.M1, m1.ToHex()); // m1 is version-invariant: k1 and the m1 layout never moved (#635)
        Assert.Equal(V.TranscriptV2, a.TranscriptHash.ToHex());
        Assert.Equal(V.TranscriptV2, b.TranscriptHash.ToHex());
        Assert.Equal(V.SendKeyA, a.SendKey!.ToHex()); // HkdfSplit(k2): the initiator sends ka…
        Assert.Equal(V.RecvKeyA, a.RecvKey!.ToHex());
        Assert.Equal(V.RecvKeyA, b.SendKey!.ToHex()); // …and the responder mirrors it
        Assert.Equal(V.SendKeyA, b.RecvKey!.ToHex());

        // The pre-change (v1) derivation of the SAME DH inputs gives different keys — binding the transcript moved them.
        Assert.NotEqual(V.SendKeyA, V.SendKeyAV1);
        Assert.NotEqual(V.RecvKeyA, V.RecvKeyAV1);

        // The derivation itself, pinned at the primitive level: k2 = HKDF(salt "idnet-k2", ikm es‖ss‖ee, info transcript).
        var es = Crypto.Dh(Priv(V.EphemeralA), Crypto.PublicKeyFromPrivate(Priv(V.StaticR)));
        var ss = Crypto.Dh(Priv(V.StaticA), Crypto.PublicKeyFromPrivate(Priv(V.StaticR)));
        var ee = Crypto.Dh(Priv(V.EphemeralA), Crypto.PublicKeyFromPrivate(Priv(V.EphemeralB)));
        var k2 = Crypto.Hkdf([.. es, .. ss, .. ee], 32, Encoding.UTF8.GetBytes("idnet-k2"), a.TranscriptHash);
        Assert.Equal(V.K2V2, k2.ToHex());
        var (ka, kb) = Crypto.HkdfSplit(k2);
        Assert.Equal(V.SendKeyA, ka.ToHex());
        Assert.Equal(V.RecvKeyA, kb.ToHex());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Identical_DH_Inputs_Under_A_Differently_Ordered_Transcript_Derive_Different_Keys_That_Never_Cross_Open()
    {
        var eA = Crypto.PublicKeyFromPrivate(Priv(V.EphemeralA));
        var eB = Crypto.PublicKeyFromPrivate(Priv(V.EphemeralB));
        var sA = Crypto.PublicKeyFromPrivate(Priv(V.StaticA));
        var sR = Crypto.PublicKeyFromPrivate(Priv(V.StaticR));

        // Identical ephemeral/static DH values for both sessions — only the transcript's eA/eB ordering differs.
        var es = Crypto.Dh(Priv(V.EphemeralA), sR);
        var ss = Crypto.Dh(Priv(V.StaticA), sR);
        var ee = Crypto.Dh(Priv(V.EphemeralA), eB);
        byte[] ikm = [.. es, .. ss, .. ee];

        var tCanonical = Handshake.Transcript(eA, eB, sA); // the order the handshake computes
        var tSwapped = Handshake.Transcript(eB, eA, sA);   // eA/eB swapped in the transcript input
        Assert.NotEqual(tCanonical, tSwapped);
        Assert.Equal(V.TranscriptV2, tCanonical.ToHex()); // the canonical order is the golden v2 transcript

        var salt = Encoding.UTF8.GetBytes("idnet-k2");
        var (ka1, kb1) = Crypto.HkdfSplit(Crypto.Hkdf(ikm, 32, salt, tCanonical));
        var (ka2, kb2) = Crypto.HkdfSplit(Crypto.Hkdf(ikm, 32, salt, tSwapped));
        Assert.Equal(V.SendKeyA, ka1.ToHex()); // the canonical derivation is the session the golden handshake holds
        Assert.NotEqual(ka1, ka2);
        Assert.NotEqual(kb1, kb2);
        Assert.NotEqual(ka1, kb2); // no direction collides across the two derivations
        Assert.NotEqual(kb1, ka2);

        // A frame sealed under one session's keys never opens under the other's — the splice is cryptographically closed.
        var tx1 = new CipherState(ka1);
        var frame = tx1.Seal("splice"u8);
        var rx1 = new CipherState(ka1); // one key per direction: A.SendKey == B.RecvKey
        Assert.Equal("splice", Encoding.UTF8.GetString(rx1.Open(frame)!)); // control: the session's own keys round-trip
        Assert.Null(new CipherState(ka2).Open(frame)); // the other session's matching direction key refuses it
        Assert.Null(new CipherState(kb2).Open(frame)); // …and so does its other direction
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Frame_Sealed_Under_The_V2_Keys_Opens_While_The_Same_Frame_Under_V1_Keys_Fails()
    {
        var (a, b, _) = RunGolden();

        var tx = new CipherState(a.SendKey!);
        var rx = new CipherState(b.RecvKey!);
        var frame = tx.Seal("v2 session"u8);
        Assert.Equal("v2 session", Encoding.UTF8.GetString(rx.Open(frame)!)); // the v2 keys open

        // The same payload sealed under the v1 (pre-change) keys of the same inputs: a valid v1 frame…
        var txV1 = new CipherState(Convert.FromHexString(V.SendKeyAV1));
        var frameV1 = txV1.Seal("v2 session"u8);
        Assert.Equal("v2 session", Encoding.UTF8.GetString(new CipherState(Convert.FromHexString(V.SendKeyAV1)).Open(frameV1)!)); // …round-trips under the v1 session's own keys…

        // …but never opens under the v2 keys (a fresh receive state: the AEAD itself refuses, not the replay window).
        Assert.Null(new CipherState(a.SendKey!).Open(frameV1));

        // And at the handshake layer the v1 m2 fails verification outright — CryptographicFailure, no session.
        var (pending, _) = Handshake.Initiate(Priv(V.StaticA), Crypto.PublicKeyFromPrivate(Priv(V.StaticR)), Priv(V.EphemeralA));
        Assert.Throws<CryptographicFailure>(() => pending.Complete(Convert.FromHexString(V.M2V1)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void V1_Peer_Messages_Against_A_V2_Node_Fail_Closed_With_No_Session_And_No_Reply()
    {
        // Where a version-mismatched reply lands in the mesh: MeshNode.OnHandshakeReply catches exactly this
        // CryptographicFailure and drops it — no keys installed, so no session and nothing goes back (#212
        // posture; the same discipline drops an unopenable m1 before any peer entry is touched — covered by
        // ActiveProbe_ForgedMessages_OnlyEverThrowCryptographicFailure and the forged-claim relay test in
        // LanOutageTests). A mixed-version attempt stays silent — no live session on either side: the
        // mismatched side rejects the reply as unverifiable, nothing goes back. The upgraded node's directory
        // peer entry is gated on completion (#681): m1 is wire-identical across versions (k1 and the m1 layout
        // never moved), so it opens normally, but for a source the directory does NOT already carry the
        // responder holds the keys in a transient pending structure instead of creating an entry — the entry
        // materialises only when the first Data frame from that source opens under the pending keys, and the
        // pending expires after the handshake retry window, so a version-mismatched (or any other) handshake that
        // never completes leaves no directory peer entry behind (MeshResponderGateTests). A source the directory
        // DOES carry keeps the install-on-m1 path — its entry is directory-driven, not handshake-driven — but a
        // never-completing handshake over it carries no live session either way, and the stale-session teardown
        // reaps the dead keys.
        var sA = Priv(V.StaticA);
        var sR = Priv(V.StaticR);
        var eA = Priv(V.EphemeralA);
        var eB = Priv(V.EphemeralB);
        var pubR = Crypto.PublicKeyFromPrivate(sR);

        // The v1 peer's m1 — wire-identical to v2's (k1 and the m1 layout never changed), pinned by the golden vector.
        var (pending, m1) = Handshake.Initiate(sA, pubR, eA);
        Assert.Equal(V.M1, m1.ToHex());

        // The v2 node answers in its own form: its m2's tag seals under the v2 keys and transcript.
        var (_, m2) = Handshake.Respond(m1, sR, eB);
        Assert.NotEqual(V.M2V1, m2.ToHex()); // the reply is NOT the v1 m2 — a v1 peer cannot verify it

        // The v1 side's verification of that reply fails: its tag (k2_v1 over transcript_v1) is not the reply's —
        // a v1 peer's Complete throws CryptographicFailure here, so the handshake is dropped: no session, no reply.
        var es = Crypto.Dh(eA, pubR);
        var ss = Crypto.Dh(sA, pubR);
        var ee = Crypto.Dh(eA, Crypto.PublicKeyFromPrivate(eB));
        byte[] ikm = [.. es, .. ss, .. ee];
        var k2V1 = Crypto.Hkdf(ikm, 32, Encoding.UTF8.GetBytes("idnet-k2"), []);
        var tV1 = Crypto.Sha256([.. Encoding.ASCII.GetBytes("IdNet-XK-1"), .. m1[..32], .. m2[..32], .. Crypto.PublicKeyFromPrivate(sA)]);
        Assert.Equal(V.K2V1, k2V1.ToHex()); // the in-test v1 recomputation is the golden v1 derivation…
        Assert.Equal(V.TranscriptV1, tV1.ToHex());
        var v1Tag = Crypto.Seal(k2V1, 0, tV1, ReadOnlySpan<byte>.Empty);
        Assert.False(CryptographicOperations.FixedTimeEquals(v1Tag, m2[32..])); // …and the v2 reply's tag is not it.

        // Mirror direction: a v1 m2 fed to a v2 initiator fails verification outright — CryptographicFailure, no keys.
        Assert.Throws<CryptographicFailure>(() => pending.Complete(Convert.FromHexString(V.M2V1)));
    }
}
