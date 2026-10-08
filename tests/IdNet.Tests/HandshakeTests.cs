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

    [Fact]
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

    [Fact]
    public void Peer_Static_Is_Authenticated_On_Both_Sides()
    {
        var (a, b) = DoHandshake(out var sApriv, out var sRpriv);
        Assert.Equal(Crypto.PublicKeyFromPrivate(sRpriv), a.PeerStaticPub); // A authenticated B
        Assert.Equal(Crypto.PublicKeyFromPrivate(sApriv), b.PeerStaticPub); // B authenticated A
    }

    [Fact]
    public void Transport_Frames_Roundtrip()
    {
        var (a, b) = DoHandshake(out _, out _);
        var tx = new CipherState(a.SendKey!);
        var rx = new CipherState(b.RecvKey!);

        Assert.Equal("hello mesh", System.Text.Encoding.UTF8.GetString(rx.Open(tx.Seal("hello mesh"u8))!));
    }

    [Fact]
    public void Tampered_M2_Is_Rejected()
    {
        var sA = NewPriv(); var sR = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(sR); // consistent responder
        var (pending, m1) = Handshake.Initiate(sA, pubR);
        var (_, m2) = Handshake.Respond(m1, sR);

        m2[^1] ^= 0x80; // flip a bit in the tag
        Assert.Throws<CryptographicFailure>(() => pending.Complete(m2));
    }

    [Fact]
    public void Wrong_Responder_Cannot_Decrypt_M1()
    {
        var sA = NewPriv(); var pubR = Crypto.PublicKeyFromPrivate(NewPriv());
        var (_, m1) = Handshake.Initiate(sA, pubR);
        Assert.Throws<CryptographicFailure>(() => Handshake.Respond(m1, NewPriv())); // not the sealed-to responder
    }

    [Fact]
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

    [Fact]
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
}
