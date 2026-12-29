using System.Security.Cryptography;
using Xunit;
using IdNet.Core.Crypto;

namespace IdNet.Tests;

public class HandshakeTests
{
    private static byte[] NewPriv() => Crypto.GeneratePrivateKey();

    /// <summary>Run a full handshake and return both completed sides.</summary>
    private static (Handshake A, Handshake B) DoHandshake(out byte[] sApriv, out byte[] sRpriv)
    {
        sApriv = NewPriv(); var pubA = Crypto.PublicKeyFromPrivate(sApriv);
        sRpriv = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(sRpriv);

        var (pending, m1) = Handshake.Initiate(sApriv, pubR);
        Assert.Equal(32 + 32 + Crypto.TagLen, m1.Length); // eA || sealed(sA)[=32+tag]

        var (b, m2) = Handshake.Respond(m1, sRpriv);
        var a = pending.Complete(m2);
        return (a, b);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Both_Sides_Derive_Matching_Transport_Keys()
    {
        var (a, b) = DoHandshake(out _, out _);

        Assert.True(a.IsComplete && b.IsComplete);
        // Cross-direction keys match: A.send == B.recv and vice versa.
        Assert.Equal(a.SendKey!, b.RecvKey!);
        Assert.Equal(a.RecvKey!, b.SendKey!);
        // Each direction uses a distinct key (no nonce reuse across the session).
        Assert.NotEqual(a.SendKey!, a.RecvKey!);
        Assert.Equal(a.TranscriptHash, b.TranscriptHash);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Peer_Static_Is_Authenticated_On_Both_Sides()
    {
        var (a, b) = DoHandshake(out var sApriv, out var sRpriv);
        Assert.Equal(Crypto.PublicKeyFromPrivate(sRpriv), a.PeerStaticPub); // A authenticated B
        Assert.Equal(Crypto.PublicKeyFromPrivate(sApriv), b.PeerStaticPub); // B authenticated A
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Transport_Frames_Roundtrip()
    {
        var (a, b) = DoHandshake(out _, out _);
        var tx = new CipherState(a.SendKey!);
        var rx = new CipherState(b.RecvKey!);

        Assert.Equal("hello mesh", System.Text.Encoding.UTF8.GetString(rx.Open(tx.Seal("hello mesh"u8))!));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tampered_M2_Is_Rejected()
    {
        var sA = NewPriv(); var sR = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(sR); // consistent responder
        var (pending, m1) = Handshake.Initiate(sA, pubR);
        var (_, m2) = Handshake.Respond(m1, sR);

        m2[^1] ^= 0x80; // flip a bit in the tag
        Assert.Throws<CryptographicFailure>(() => pending.Complete(m2));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wrong_Responder_Cannot_Decrypt_M1()
    {
        var sA = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(NewPriv());
        var (_, m1) = Handshake.Initiate(sA, pubR);
        Assert.Throws<CryptographicFailure>(() => Handshake.Respond(m1, NewPriv())); // not the sealed-to responder
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Oversized_And_Undersized_Frames_Are_Rejected()
    {
        // #270 strict frame lengths: PROTOCOL.md pins m1 = eA||sealed static = 80 B, m2 = eB||tag = 48 B.
        // A valid-tag frame of any other length must not create a peer whose NodeId derives from non-32-byte key material.
        var sA = NewPriv(); var sR = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(sR);
        var (pending, m1) = Handshake.Initiate(sA, pubR);
        var (_, m2) = Handshake.Respond(m1, sR);
        Assert.Equal(80, m1.Length); // sealed static 32 + tag: an extra plaintext byte (33 B → 81 B total) is a forgery of shape, not a variant
        Assert.Equal(48, m2.Length);

        Assert.Throws<CryptographicFailure>(() => Handshake.Respond(Handshake.Frame(m1, new byte[] { 0x42 }), sR)); // 81 B, sealed static 33
        Assert.Throws<CryptographicFailure>(() => Handshake.Respond(m1[..79], sR));                                  // 79 B, sealed static truncated
        Assert.Throws<CryptographicFailure>(() => pending.Complete(Handshake.Frame(m2, new byte[] { 0 })));          // 49 B — the embedded tag stays VALID; only the length lies
        Assert.Throws<CryptographicFailure>(() => pending.Complete(m2[..47]));                                       // 47 B
        Assert.Throws<CryptographicFailure>(() => Handshake.Respond(Array.Empty<byte>(), sR));                       // the pre-#270 floor of ">= 48" is gone: any wrong length is refused
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Replay_Window_Rejects_Duplicates_And_Too_Old()
    {
        var key = new byte[32]; RandomNumberGenerator.Fill(key);
        var tx = new CipherState(key);
        var rx = new CipherState(key);

        var f0 = tx.Seal(new byte[] { 1 }); // counter 0
        var f1 = tx.Seal(new byte[] { 2 }); // counter 1

        Assert.NotNull(rx.Open(f1));   // accept newest first (reorder)
        Assert.NotNull(rx.Open(f0));   // older but within window -> ok
        Assert.Null(rx.Open(f0));      // replay of an already-accepted frame -> rejected
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restarted_Peer_Counters_Are_Rejected_By_The_Old_Window()
    {
        // Why a stale session must be TORN DOWN, not reused: after a peer restarts, its fresh CipherState counts from 0
        // while the old receiver's replay window sits far ahead — every frame is dropped as "too old", even with a valid
        // key. Recovery means replacing both CipherStates (MeshNode does this by re-handshaking).
        var key = new byte[32]; RandomNumberGenerator.Fill(key);

        var txOld = new CipherState(key);
        var rxOld = new CipherState(key);
        for (int i = 0; i < 100; i++)
        {
            Assert.NotNull(rxOld.Open(txOld.Seal(new byte[] { (byte)i }))); // advance the window far ahead
        }

        var txNew = new CipherState(key); // "peer restarted": counters begin again at 0
        Assert.Null(rxOld.Open(txNew.Seal("post-restart"u8))); // silently dropped by the old receiver...
        var rxNew = new CipherState(key); // ...but a fresh session state accepts it fine
        Assert.Equal("post-restart", System.Text.Encoding.UTF8.GetString(rxNew.Open(txNew.Seal("post-restart"u8))!));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ActiveProbe_ForgedMessages_OnlyEverThrowCryptographicFailure()
    {
        // #212, mirroring NoiseIKTests' active-probe contract for the mesh XK handshake: the receive loops catch
        // CryptographicFailure to drop forgeries silently, so a scanner's probe must throw nothing else — no
        // ArgumentException from a short body, no InvalidOperationException from a low-order curve point.
        var serverStatic = NewPriv();

        foreach (var length in Enumerable.Range(0, 97).Concat([32 + Crypto.TagLen, 32 + Crypto.TagLen + 1, 512]))
        {
            var probe = RandomNumberGenerator.GetBytes(length);
            AssertOnlyCryptographicFailure(() => Handshake.Respond(probe, serverStatic), $"m1 probe of {length} random bytes");
        }

        // All-zero eA: X25519 low-order point — BouncyCastle rejects it, and the rejection must arrive as CryptographicFailure.
        var zeroEa = Handshake.Frame(new byte[32], RandomNumberGenerator.GetBytes(Crypto.TagLen));
        AssertOnlyCryptographicFailure(() => Handshake.Respond(zeroEa, serverStatic), "all-zero eA");

        var (pending, m1) = Handshake.Initiate(NewPriv(), Crypto.PublicKeyFromPrivate(serverStatic));
        Assert.Equal(32 + 32 + Crypto.TagLen, m1.Length); // the honest m1 shape is untouched by the hardening
        foreach (var length in Enumerable.Range(0, 97))
        {
            var m2 = RandomNumberGenerator.GetBytes(length);
            AssertOnlyCryptographicFailure(() => pending.Complete(m2), $"m2 of {length} random bytes");
        }

        // A peer static claimed by the directory is peer-claimed data: a low-order point must not crash Initiate.
        AssertOnlyCryptographicFailure(() => Handshake.Initiate(NewPriv(), new byte[32]), "all-zero remote static");
    }

    private static void AssertOnlyCryptographicFailure(Action step, string context)
    {
        var ex = Record.Exception(step);
        Assert.True(ex is CryptographicFailure,
            $"{context}: expected CryptographicFailure, got {(ex is null ? "success" : $"{ex.GetType().Name}: {ex.Message}")}");
    }
}
