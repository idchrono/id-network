using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using IdNet.Core.Crypto;
using IdNet.Tests.Vectors;

namespace IdNet.Tests;

public class NoiseIKTests
{
    private const string ProtocolName = "Noise_IK_25519_ChaChaPoly_SHA256";

    /// <summary>The prologue #17 binds into every client &lt;-&gt; server session.</summary>
    private static readonly byte[] SessionPrologue = "idnet-session-v1"u8.ToArray();

    // ---- SymmetricState (Noise spec rev 34 §5.2) ------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    public void NoiseHkdf_MatchesRfc5869WithChainingKeyAsSalt(int ikmLength)
    {
        for (var i = 0; i < 8; i++)
        {
            var ck = RandomNumberGenerator.GetBytes(32);
            var ikm = RandomNumberGenerator.GetBytes(ikmLength);

            var (out1, out2) = NoiseSymmetricState.Hkdf(ck, ikm);

            var expected = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 64, ck, []);
            Assert.Equal(expected[..32], out1);
            Assert.Equal(expected[32..], out2);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void EncryptAndHash_DecryptAndHash_RoundTripBetweenStatesWithIdenticalHistory()
    {
        var (sender, receiver, key) = PairWithKey();

        for (var i = 0; i < 4; i++)
        {
            var payload = RandomNumberGenerator.GetBytes(i * 17);
            var hBefore = sender.HandshakeHash;

            var ciphertext = sender.EncryptAndHash(payload);
            Assert.Equal(payload.Length + Crypto.TagLen, ciphertext.Length);
            // k from MixKey, AD = h before the call, nonce = message index: checkable with the raw AEAD.
            Assert.Equal(payload, Crypto.Open(key, (ulong)i, hBefore, ciphertext));

            var plaintext = receiver.DecryptAndHash(ciphertext);
            Assert.Equal(payload, plaintext);
            Assert.Equal(sender.HandshakeHash, receiver.HandshakeHash);
        }

        var (s1, s2) = sender.Split();
        var (r1, r2) = receiver.Split();
        Assert.Equal(s1, r1);
        Assert.Equal(s2, r2);
        Assert.NotEqual(s1, s2);
    }

    // ---- Handshake (Noise_IK_25519_ChaChaPoly_SHA256) -------------------------------------

    public static TheoryData<int> VectorIndices
    {
        get
        {
            var data = new TheoryData<int>();
            for (var i = 0; i < NoiseIKVectors.All.Length; i++)
            {
                data.Add(i);
            }
            return data;
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(VectorIndices))]
    public void Handshake_MatchesOfficialVector(int index)
    {
        var v = NoiseIKVectors.All[index];
        Assert.Equal(Hex(v.InitRemoteStatic), Crypto.PublicKeyFromPrivate(Hex(v.RespStatic)));
        var initiator = new NoiseIK.Initiator(Hex(v.InitStatic), Hex(v.InitRemoteStatic), Hex(v.InitPrologue),
            IdentityCodec.Instance, IdentityCodec.FromPrivateKey(Hex(v.InitEphemeral)));
        var responder = new NoiseIK.Responder(Hex(v.RespStatic), Hex(v.RespPrologue),
            IdentityCodec.Instance, IdentityCodec.FromPrivateKey(Hex(v.RespEphemeral)));

        // m1: -> e, es, s, ss + payload
        var m1 = initiator.WriteMessage1(Hex(v.Messages[0].Payload));
        Assert.Equal(v.Messages[0].Ciphertext, Convert.ToHexStringLower(m1));
        var (remoteStatic, payload1) = responder.ReadMessage1(m1);
        Assert.Equal(Crypto.PublicKeyFromPrivate(Hex(v.InitStatic)), remoteStatic);
        Assert.Equal(Hex(v.Messages[0].Payload), payload1);

        // m2: <- e, ee, se + payload
        var m2 = responder.WriteMessage2(Hex(v.Messages[1].Payload));
        Assert.Equal(v.Messages[1].Ciphertext, Convert.ToHexStringLower(m2));
        Assert.Equal(Hex(v.Messages[1].Payload), initiator.ReadMessage2(m2));

        if (v.HandshakeHash is not null)
        {
            Assert.Equal(v.HandshakeHash, Convert.ToHexStringLower(initiator.HandshakeHash));
        }
        Assert.Equal(initiator.HandshakeHash, responder.HandshakeHash);

        // Transport: even indices initiator -> responder (k1), odd responder -> initiator (k2), nonce 0, 1, ... per
        // direction, empty AD.
        var (initiatorSend, initiatorRecv) = initiator.Split();
        var (responderSend, responderRecv) = responder.Split();
        Assert.Equal(initiatorSend, responderRecv);
        Assert.Equal(initiatorRecv, responderSend);
        ulong toResponder = 0, toInitiator = 0;
        for (var m = 2; m < v.Messages.Length; m++)
        {
            var fromInitiator = m % 2 == 0;
            var (sendKey, recvKey) = fromInitiator ? (initiatorSend, responderRecv) : (responderSend, initiatorRecv);
            var nonce = fromInitiator ? toResponder++ : toInitiator++;
            var plaintext = Hex(v.Messages[m].Payload);

            var ciphertext = Crypto.Seal(sendKey, nonce, [], plaintext);

            Assert.Equal(v.Messages[m].Ciphertext, Convert.ToHexStringLower(ciphertext));
            Assert.Equal(plaintext, Crypto.Open(recvKey, nonce, [], ciphertext));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IdentityCodec_RoundTripWithRandomKeys_KeysMatchCrosswiseAndPayloadsArrive()
    {
        for (var i = 0; i < 16; i++)
        {
            var initiatorStatic = Crypto.GeneratePrivateKey();
            var responderStatic = Crypto.GeneratePrivateKey();
            var prologue = RandomNumberGenerator.GetBytes(i * 3);
            var payload1 = RandomNumberGenerator.GetBytes(i * 11);
            var payload2 = RandomNumberGenerator.GetBytes(i * 5);

            var initiator = new NoiseIK.Initiator(initiatorStatic, Crypto.PublicKeyFromPrivate(responderStatic), prologue, IdentityCodec.Instance);
            var responder = new NoiseIK.Responder(responderStatic, prologue, IdentityCodec.Instance);

            var m1 = initiator.WriteMessage1(payload1);
            var (remoteStatic, received1) = responder.ReadMessage1(m1);
            var m2 = responder.WriteMessage2(payload2);
            var received2 = initiator.ReadMessage2(m2);

            Assert.Equal(Crypto.PublicKeyFromPrivate(initiatorStatic), remoteStatic);
            Assert.Equal(payload1, received1);
            Assert.Equal(payload2, received2);
            Assert.Equal(initiator.HandshakeHash, responder.HandshakeHash);
            var (initiatorSend, initiatorRecv) = initiator.Split();
            var (responderSend, responderRecv) = responder.Split();
            Assert.Equal(initiatorSend, responderRecv);
            Assert.Equal(initiatorRecv, responderSend);
            Assert.NotEqual(initiatorSend, initiatorRecv);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IdentityCodec_PutsThePublicKeyOnTheWire()
    {
        var pair = IdentityCodec.Instance.Generate();

        Assert.Equal(Crypto.PublicKeyFromPrivate(pair.PrivateKey), pair.Wire);
        Assert.Equal(pair.Wire, IdentityCodec.Instance.Decode(pair.Wire));
        Assert.Throws<ArgumentException>(() => IdentityCodec.Instance.Decode(new byte[31]));

        var responderStatic = Crypto.GeneratePrivateKey();
        var initiator = new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), Crypto.PublicKeyFromPrivate(responderStatic), [], IdentityCodec.Instance, pair);
        Assert.Equal(pair.Wire, initiator.WriteMessage1([1, 2, 3])[..NoiseIK.EphemeralLength]);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(1, 1)]
    [InlineData(16, 33)]
    [InlineData(1000, 1)]
    [InlineData(1, 1400)]
    public void MessageSizes_MatchTheDocumentedLayout(int payload1Length, int payload2Length)
    {
        var (initiator, responder) = NewIdentityPair();

        var m1 = initiator.WriteMessage1(RandomNumberGenerator.GetBytes(payload1Length));
        responder.ReadMessage1(m1);
        var m2 = responder.WriteMessage2(RandomNumberGenerator.GetBytes(payload2Length));
        initiator.ReadMessage2(m2);

        // m1 = e (32) + encrypted s (32 + 16) + payload + tag (16); m2 = e (32) + payload + tag (16).
        Assert.Equal(32 + (32 + 16) + payload1Length + 16, m1.Length);
        Assert.Equal(32 + payload2Length + 16, m2.Length);
        Assert.Equal(m1.Length, NoiseIK.Message1Length(payload1Length));
        Assert.Equal(m2.Length, NoiseIK.Message2Length(payload2Length));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Message1_LargerThanNoiseMaximum_IsRejectedWithoutConsumingTheStep()
    {
        var (initiator, responder) = NewIdentityPair();
        var maxPayload = NoiseIK.MaxMessageLength - NoiseIK.Message1Length(0);

        Assert.Throws<ArgumentException>(() => initiator.WriteMessage1(new byte[maxPayload + 1]));

        var m1 = initiator.WriteMessage1(new byte[maxPayload]);
        Assert.Equal(NoiseIK.MaxMessageLength, m1.Length);
        Assert.Equal(maxPayload, responder.ReadMessage1(m1).Payload.Length);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void StepsOutOfOrderOrRepeated_ThrowInvalidOperationException()
    {
        var (initiator, responder) = NewIdentityPair();

        Assert.Throws<InvalidOperationException>(() => initiator.ReadMessage2(new byte[NoiseIK.Message2Length(0)]));
        Assert.Throws<InvalidOperationException>(() => responder.WriteMessage2([2]));
        Assert.Throws<InvalidOperationException>(() => initiator.Split());
        Assert.Throws<InvalidOperationException>(() => initiator.HandshakeHash);

        var m1 = initiator.WriteMessage1([1]);
        Assert.Throws<InvalidOperationException>(() => initiator.WriteMessage1([1]));
        Assert.Throws<InvalidOperationException>(() => initiator.Split());

        responder.ReadMessage1(m1);
        Assert.Throws<InvalidOperationException>(() => responder.ReadMessage1(m1));
        Assert.Throws<InvalidOperationException>(() => responder.Split());
        Assert.Throws<InvalidOperationException>(() => responder.HandshakeHash);

        var m2 = responder.WriteMessage2([2]);
        Assert.Throws<InvalidOperationException>(() => responder.WriteMessage2([2]));
        Assert.Throws<InvalidOperationException>(() => responder.ReadMessage1(m1));

        initiator.ReadMessage2(m2);
        Assert.Throws<InvalidOperationException>(() => initiator.ReadMessage2(m2));
        Assert.Throws<InvalidOperationException>(() => initiator.WriteMessage1([1]));

        initiator.Split();
        responder.Split();
        Assert.Throws<InvalidOperationException>(() => initiator.Split());
        Assert.Throws<InvalidOperationException>(() => responder.Split());
        // The handshake hash stays readable after Split (channel binding).
        Assert.Equal(initiator.HandshakeHash, responder.HandshakeHash);
    }

    /// <summary>X25519 points of small order (and non-canonical encodings of 0 and 1): DH with any of them is
    /// all-zero. The list libsodium blocks.</summary>
    public static TheoryData<string> LowOrderPoints => new()
    {
        "0000000000000000000000000000000000000000000000000000000000000000", // 0
        "0100000000000000000000000000000000000000000000000000000000000000", // 1 (order 4)
        "e0eb7a7c3b41b8ae1656e3faf19fc46ada098deb9c32b1fd866205165f49b800", // order 8
        "5f9c95bca3508c24b1d0b1559c83ef5b04445cc4581c8e86d8224eddd09f1157", // order 8
        "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", // p - 1 (order 2)
        "edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", // p = 0 mod p
        "eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", // p + 1 = 1 mod p
    };

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(LowOrderPoints))]
    public void Initiator_LowOrderResponderStatic_ThrowsCryptographicFailureAndStaysPoisoned(string point)
    {
        var initiator = new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), Hex(point), [], IdentityCodec.Instance);

        Assert.Throws<CryptographicFailure>(() => initiator.WriteMessage1([1]));

        Assert.Throws<CryptographicFailure>(() => initiator.WriteMessage1([1]));
        Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(new byte[NoiseIK.Message2Length(0)]));
        Assert.Throws<CryptographicFailure>(() => initiator.Split());
        Assert.Throws<InvalidOperationException>(() => initiator.HandshakeHash);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(LowOrderPoints))]
    public void Responder_LowOrderInitiatorEphemeral_ThrowsCryptographicFailureAndStaysPoisoned(string point)
    {
        var (initiator, responder) = NewIdentityPair();
        var m1 = initiator.WriteMessage1([1, 2, 3]);
        Hex(point).CopyTo(m1, 0);

        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(m1));

        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(m1));
        Assert.Throws<CryptographicFailure>(() => responder.WriteMessage2([4]));
        Assert.Throws<CryptographicFailure>(() => responder.Split());
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(LowOrderPoints))]
    public void Initiator_LowOrderResponderEphemeral_ThrowsCryptographicFailure(string point)
    {
        var (initiator, responder) = NewIdentityPair();
        responder.ReadMessage1(initiator.WriteMessage1([1]));
        var m2 = responder.WriteMessage2([2]);
        Hex(point).CopyTo(m2, 0);

        Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(m2));
        Assert.Throws<CryptographicFailure>(() => initiator.Split());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MismatchedPrologue_FailsMessage1()
    {
        var responderStatic = Crypto.GeneratePrivateKey();
        var initiator = new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), Crypto.PublicKeyFromPrivate(responderStatic), [1], IdentityCodec.Instance);
        var responder = new NoiseIK.Responder(responderStatic, [2], IdentityCodec.Instance);

        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(initiator.WriteMessage1([])));
    }

    // ---- Elligator2 codec -----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_WireIsARepresentativeThatDecodesToADhEquivalentKey()
    {
        var peer = Crypto.GeneratePrivateKey();
        var peerPub = Crypto.PublicKeyFromPrivate(peer);
        for (var i = 0; i < 8; i++)
        {
            var pair = Elligator2Codec.Instance.Generate();
            var decoded = Elligator2Codec.Instance.Decode(pair.Wire);

            Assert.Equal(Elligator2.Decode(pair.Wire), decoded);
            // decoded is the dirty u, not necessarily the clean public key, but DH with it is the same.
            Assert.Equal(Crypto.Dh(pair.PrivateKey, peerPub), Crypto.Dh(peer, decoded));
        }
        Assert.Throws<ArgumentException>(() => Elligator2Codec.Instance.Decode(new byte[31]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_RoundTripWithRandomKeys_KeysMatchCrosswiseAndPayloadsArrive()
    {
        for (var i = 0; i < 8; i++)
        {
            var initiatorStatic = Crypto.GeneratePrivateKey();
            var responderStatic = Crypto.GeneratePrivateKey();
            var prologue = RandomNumberGenerator.GetBytes(i * 3);
            var payload1 = RandomNumberGenerator.GetBytes(i * 11);
            var payload2 = RandomNumberGenerator.GetBytes(i * 5);

            var initiator = new NoiseIK.Initiator(initiatorStatic, Crypto.PublicKeyFromPrivate(responderStatic), prologue, Elligator2Codec.Instance);
            var responder = new NoiseIK.Responder(responderStatic, prologue, Elligator2Codec.Instance);

            var m1 = initiator.WriteMessage1(payload1);
            var (remoteStatic, received1) = responder.ReadMessage1(m1);
            var m2 = responder.WriteMessage2(payload2);
            var received2 = initiator.ReadMessage2(m2);

            // Same layout as the identity codec: m1 = e (32) + encrypted s (32 + 16) + payload + tag (16),
            // m2 = e (32) + payload + tag (16).
            Assert.Equal(32 + (32 + 16) + payload1.Length + 16, m1.Length);
            Assert.Equal(32 + payload2.Length + 16, m2.Length);
            Assert.Equal(NoiseIK.Message1Length(payload1.Length), m1.Length);
            Assert.Equal(NoiseIK.Message2Length(payload2.Length), m2.Length);
            Assert.Equal(Crypto.PublicKeyFromPrivate(initiatorStatic), remoteStatic);
            Assert.Equal(payload1, received1);
            Assert.Equal(payload2, received2);
            Assert.Equal(initiator.HandshakeHash, responder.HandshakeHash);
            var (initiatorSend, initiatorRecv) = initiator.Split();
            var (responderSend, responderRecv) = responder.Split();
            Assert.Equal(initiatorSend, responderRecv);
            Assert.Equal(initiatorRecv, responderSend);
            Assert.NotEqual(initiatorSend, initiatorRecv);
        }
    }

    // The tamper loops flip the LOWEST bit of each byte. With the Elligator2 codec the two most significant bits of a
    // representative (bits 6 and 7 of byte 31 of each e token) are ignored by Elligator2.Decode, and the transcript
    // hashes the decoded u, so flipping just those bits is expected to go unnoticed (see
    // Elligator2Codec_TopTwoBitsOfARepresentative_AreMalleableButChangeNothing). Bit 0 of every byte, including byte
    // 31 of e (bit 248 of r), is significant.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_Message1WithAnyByteTampered_ThrowsCryptographicFailure()
    {
        var h = new ElligatorHandshake();
        Assert.Equal(h.Payload1, h.NewResponder().ReadMessage1(h.Message1).Payload); // the genuine m1 is accepted

        for (var pos = 0; pos < h.Message1.Length; pos++)
        {
            var tampered = (byte[])h.Message1.Clone();
            tampered[pos] ^= 0x01;
            var responder = h.NewResponder();

            Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(tampered));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_Message2WithAnyByteTampered_ThrowsCryptographicFailure()
    {
        var h = new ElligatorHandshake();
        Assert.Equal(h.Payload2, h.NewInitiatorAfterMessage1().ReadMessage2(h.Message2)); // the genuine m2 is accepted

        for (var pos = 0; pos < h.Message2.Length; pos++)
        {
            var tampered = (byte[])h.Message2.Clone();
            tampered[pos] ^= 0x01;
            var initiator = h.NewInitiatorAfterMessage1();

            Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(tampered));
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0x40)]
    [InlineData(0x80)]
    [InlineData(0xC0)]
    public void Elligator2Codec_TopTwoBitsOfARepresentative_AreMalleableButChangeNothing(int mask)
    {
        // Elligator2.Decode ignores the representative's top two bits (random padding), and NoiseIK hashes the decoded
        // u, not the wire bytes. So an on-path attacker can flip these bits without detection, but gains nothing: the
        // transcript, every derived key and the handshake hash are exactly those of the untouched messages (it is no
        // more than replaying them). The next bit down (bit 253 of r) is part of the decoded value and must fail.
        var h = new ElligatorHandshake();
        var last = NoiseIK.EphemeralLength - 1;
        var m1 = (byte[])h.Message1.Clone();
        m1[last] ^= (byte)mask;
        var m2 = (byte[])h.Message2.Clone();
        m2[last] ^= (byte)mask;

        var responder = h.NewResponder();
        var (remoteStatic, payload1) = responder.ReadMessage1(m1);
        // Same state as for the genuine m1: with the same ephemeral the responder writes the very same m2.
        Assert.Equal(h.Message2, responder.WriteMessage2(h.Payload2));
        var initiator = h.NewInitiatorAfterMessage1();
        var payload2 = initiator.ReadMessage2(m2);

        Assert.Equal(h.InitiatorStaticPub, remoteStatic);
        Assert.Equal(h.Payload1, payload1);
        Assert.Equal(h.Payload2, payload2);
        Assert.Equal(h.HandshakeHash, initiator.HandshakeHash);
        Assert.Equal(h.HandshakeHash, responder.HandshakeHash);
        var (initiatorSend, initiatorRecv) = initiator.Split();
        var (responderSend, responderRecv) = responder.Split();
        Assert.Equal(h.InitiatorKeys.SendKey, initiatorSend);
        Assert.Equal(h.InitiatorKeys.RecvKey, initiatorRecv);
        Assert.Equal(h.InitiatorKeys.SendKey, responderRecv);
        Assert.Equal(h.InitiatorKeys.RecvKey, responderSend);

        var significant = (byte[])h.Message1.Clone();
        significant[last] ^= 0x20;
        Assert.Throws<CryptographicFailure>(() => h.NewResponder().ReadMessage1(significant));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_WrongResponderStaticKey_ThrowsCryptographicFailure()
    {
        var responderStatic = Crypto.GeneratePrivateKey();
        var someoneElse = Crypto.PublicKeyFromPrivate(Crypto.GeneratePrivateKey());
        var initiator = new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), someoneElse, [], Elligator2Codec.Instance);
        var responder = new NoiseIK.Responder(responderStatic, [], Elligator2Codec.Instance);

        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(initiator.WriteMessage1([1, 2, 3])));
        Assert.Throws<CryptographicFailure>(() => responder.Split());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_TruncatedMessages_ThrowCryptographicFailure()
    {
        var h = new ElligatorHandshake();

        // Below the minimum size (rejected before any crypto) and one byte short (AEAD tag check fails).
        foreach (var length in new[] { 0, 1, NoiseIK.EphemeralLength, NoiseIK.Message1Length(0) - 1, h.Message1.Length - 1 })
        {
            var responder = h.NewResponder();
            Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(h.Message1[..length]));
        }
        foreach (var length in new[] { 0, 1, NoiseIK.EphemeralLength, NoiseIK.Message2Length(0) - 1, h.Message2.Length - 1 })
        {
            var initiator = h.NewInitiatorAfterMessage1();
            Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(h.Message2[..length]));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_RepeatedSteps_ThrowInvalidOperationException()
    {
        var h = new ElligatorHandshake();
        var initiator = h.NewInitiator();
        var responder = h.NewResponder();

        var m1 = initiator.WriteMessage1(h.Payload1);
        Assert.Throws<InvalidOperationException>(() => initiator.WriteMessage1(h.Payload1));
        responder.ReadMessage1(m1);
        Assert.Throws<InvalidOperationException>(() => responder.ReadMessage1(m1));
        var m2 = responder.WriteMessage2(h.Payload2);
        Assert.Throws<InvalidOperationException>(() => responder.WriteMessage2(h.Payload2));
        initiator.ReadMessage2(m2);
        Assert.Throws<InvalidOperationException>(() => initiator.ReadMessage2(m2));

        Assert.Equal(h.InitiatorKeys.SendKey, initiator.Split().SendKey);
        responder.Split();
        Assert.Throws<InvalidOperationException>(() => initiator.Split());
        Assert.Throws<InvalidOperationException>(() => responder.Split());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Elligator2Codec_AfterAFailure_ObjectRefusesFurtherUseAndHoldsNoKeyMaterial()
    {
        var h = new ElligatorHandshake();

        var responder = h.NewResponder();
        var tampered1 = (byte[])h.Message1.Clone();
        tampered1[^1] ^= 0x01;
        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(tampered1));
        // Poisoned: even the genuine message is refused, and nothing can be derived from the partial state.
        Assert.Throws<CryptographicFailure>(() => responder.ReadMessage1(h.Message1));
        Assert.Throws<CryptographicFailure>(() => responder.WriteMessage2(h.Payload2));
        Assert.Throws<CryptographicFailure>(() => responder.Split());
        Assert.Throws<InvalidOperationException>(() => responder.HandshakeHash);
        AssertKeyMaterialZeroed(responder);

        var initiator = h.NewInitiatorAfterMessage1();
        var tampered2 = (byte[])h.Message2.Clone();
        tampered2[^1] ^= 0x01;
        Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(tampered2));
        Assert.Throws<CryptographicFailure>(() => initiator.ReadMessage2(h.Message2));
        Assert.Throws<CryptographicFailure>(() => initiator.WriteMessage1(h.Payload1));
        Assert.Throws<CryptographicFailure>(() => initiator.Split());
        Assert.Throws<InvalidOperationException>(() => initiator.HandshakeHash);
        AssertKeyMaterialZeroed(initiator);
    }

    // ---- Real use: client (initiator) <-> server (responder) session, as #17 wires it ----------
    // Client static = its server-minted node key, remote static = the server's public key, prologue
    // "idnet-session-v1", Elligator2 ephemerals, m1 payload = TAI64N || padLen || Register JSON || pad.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Wire_TopBitOfEveryEphemeral_IsRandomWithElligator2_AndAlwaysZeroWithTheIdentityCodec()
    {
        // The reason the Elligator2 codec exists: a raw X25519 public key is < 2^255, so bit 7 of byte 31 of the first
        // 32 bytes of every connection is always 0 — a one-bit DPI fingerprint of "Curve25519 handshake here". With
        // Elligator2 representatives that bit must be set in about half of all m1 and m2. N = 200: sigma =
        // sqrt(0.25 / N) = 0.035, so |p - 0.5| < 0.21 is a 6 sigma bound (false failure < 4e-9 per run). The same
        // counter run over the identity codec must see 0, which proves the test catches a regression that puts the
        // clean public key on the wire.
        const int n = 200;
        const double sixSigma = 6 * 0.035355;
        var elligator = CountTopBitOfEphemerals(Elligator2Codec.Instance, n);
        var identity = CountTopBitOfEphemerals(IdentityCodec.Instance, n);

        Assert.True(Math.Abs(elligator.Message1 / (double)n - 0.5) < sixSigma, $"Elligator2 m1: bit 255 set in {elligator.Message1}/{n}");
        Assert.True(Math.Abs(elligator.Message2 / (double)n - 0.5) < sixSigma, $"Elligator2 m2: bit 255 set in {elligator.Message2}/{n}");
        Assert.Equal((0, 0), identity);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ActiveProbe_RandomBytesAsMessage1OrMessage2_OnlyEverThrowCryptographicFailure() // meaningfulness: asserts via AssertOnlyCryptographicFailure (only CryptographicFailure may escape the probe)
    {
        // A censor or scanner connects and sends arbitrary bytes. The #17 server must be able to treat every probe as one
        // ordinary failure (close silently), so the responder may throw nothing but CryptographicFailure — no
        // ArgumentException, IndexOutOfRangeException or InvalidOperationException leaking a different code path. Same
        // for a client that sent m1 and gets garbage back instead of m2.
        var serverStatic = Crypto.GeneratePrivateKey();
        var message1Lengths = Enumerable.Range(0, 201)
            .Concat([NoiseIK.Message1Length(0), NoiseIK.Message1Length(RegisterPayload(padLength: 32).Length),
                NoiseIK.MaxMessageLength, NoiseIK.MaxMessageLength + 1]);
        foreach (var length in message1Lengths)
        {
            var probe = RandomNumberGenerator.GetBytes(length);
            var responder = new NoiseIK.Responder(serverStatic, SessionPrologue, Elligator2Codec.Instance);

            AssertOnlyCryptographicFailure(() => responder.ReadMessage1(probe), $"m1 probe of {length} bytes");
        }

        var h = new ElligatorHandshake();
        var message2Lengths = Enumerable.Range(0, 201)
            .Concat([NoiseIK.Message2Length(0), NoiseIK.Message2Length(RegisteredPayload().Length),
                NoiseIK.MaxMessageLength, NoiseIK.MaxMessageLength + 1]);
        foreach (var length in message2Lengths)
        {
            var garbage = RandomNumberGenerator.GetBytes(length);
            var initiator = h.NewInitiatorAfterMessage1();

            AssertOnlyCryptographicFailure(() => initiator.ReadMessage2(garbage), $"m2 of {length} random bytes");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CodecMismatch_BetweenClientAndServer_FailsMessage1OnTheReadingSide()
    {
        // One side upgraded, the other not: the server must reject m1 (it reads the e token with the wrong codec, so its
        // es differs and the encrypted static fails to open), never accept it with keys that do not match the client's.
        var serverStatic = Crypto.GeneratePrivateKey();
        var serverPub = Crypto.PublicKeyFromPrivate(serverStatic);
        var pairs = new (IEphemeralCodec Client, IEphemeralCodec Server)[]
        {
            (Elligator2Codec.Instance, IdentityCodec.Instance),
            (IdentityCodec.Instance, Elligator2Codec.Instance),
        };
        foreach (var (clientCodec, serverCodec) in pairs)
        {
            for (var i = 0; i < 4; i++)
            {
                var client = new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), serverPub, SessionPrologue, clientCodec);
                var server = new NoiseIK.Responder(serverStatic, SessionPrologue, serverCodec);
                var m1 = client.WriteMessage1(RegisterPayload());

                AssertOnlyCryptographicFailure(() => server.ReadMessage1(m1),
                    $"client {clientCodec.GetType().Name}, server {serverCodec.GetType().Name}");
                Assert.Throws<CryptographicFailure>(() => server.Split());
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ReplayedMessage1_IsAcceptedByAFreshResponder_ButYieldsAnUnrelatedSession()
    {
        // Noise IK gives message 1 no replay protection: a recorded genuine m1 replayed to the server is accepted again,
        // with the same client static key and payload. The replayer gains no access to the original session, because the
        // new responder's ephemeral is fresh, so its handshake hash and transport keys are unrelated — and it cannot
        // finish the new session either (no client private keys). Rejecting the replay itself (so the server does not
        // answer and confirm itself to a prober) therefore belongs to the layer above: #17 puts a TAI64N timestamp in
        // payload1 and accepts only ts > the last one seen for that client.
        var clientStatic = Crypto.GeneratePrivateKey();
        var serverStatic = Crypto.GeneratePrivateKey();
        var original = Connect(clientStatic, serverStatic, RegisterPayload());
        var (originalSend, originalRecv) = original.Client.Split();
        original.Server.Split();

        var replayTarget = new NoiseIK.Responder(serverStatic, SessionPrologue, Elligator2Codec.Instance);
        var (remoteStatic, payload1) = replayTarget.ReadMessage1(original.Message1);
        var replayM2 = replayTarget.WriteMessage2(RegisteredPayload());

        Assert.Equal(Crypto.PublicKeyFromPrivate(clientStatic), remoteStatic);
        Assert.Equal(original.Payload1, payload1);
        Assert.NotEqual(original.Message2[..NoiseIK.EphemeralLength], replayM2[..NoiseIK.EphemeralLength]);
        Assert.NotEqual(original.Client.HandshakeHash, replayTarget.HandshakeHash);
        var (replaySend, replayRecv) = replayTarget.Split();
        foreach (var replayKey in new[] { replaySend, replayRecv })
        {
            Assert.NotEqual(originalSend, replayKey);
            Assert.NotEqual(originalRecv, replayKey);
        }
        // A frame of the genuine session does not open under the replayed session's keys.
        var frame = Crypto.Seal(originalSend, 0, [], "{\"t\":\"ping\"}"u8);
        Assert.Null(Crypto.Open(replayRecv, 0, [], frame));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SessionKeys_SealFramesInEachDirection_AndAreUniquePerHandshake()
    {
        // After Split the keys must actually work as #17's transport keys: client -> server frames open under the server's
        // receive key and under no other key, and the reverse. Two consecutive handshakes between the same node key and
        // server key (a reconnect, a 5-minute rekey) must share nothing: fresh ephemerals mean no key reuse across
        // sessions, and the handshake hash, used for channel binding and as HKDF salt for the per-plane keys, is unique.
        var clientStatic = Crypto.GeneratePrivateKey();
        var serverStatic = Crypto.GeneratePrivateKey();
        var sessions = new List<(byte[] Hash, byte[] ClientSend, byte[] ClientRecv)>();

        for (var s = 0; s < 2; s++)
        {
            var session = Connect(clientStatic, serverStatic, RegisterPayload());
            var (clientSend, clientRecv) = session.Client.Split();
            var (serverSend, serverRecv) = session.Server.Split();
            Assert.Equal(session.Client.HandshakeHash, session.Server.HandshakeHash);

            for (ulong nonce = 0; nonce < 3; nonce++)
            {
                var toServer = RandomNumberGenerator.GetBytes(64 + (int)nonce * 500);
                var sealedToServer = Crypto.Seal(clientSend, nonce, [], toServer);
                Assert.Equal(toServer, Crypto.Open(serverRecv, nonce, [], sealedToServer));
                Assert.Null(Crypto.Open(serverSend, nonce, [], sealedToServer));
                Assert.Null(Crypto.Open(clientRecv, nonce, [], sealedToServer));

                var toClient = RandomNumberGenerator.GetBytes(1400);
                var sealedToClient = Crypto.Seal(serverSend, nonce, [], toClient);
                Assert.Equal(toClient, Crypto.Open(clientRecv, nonce, [], sealedToClient));
                Assert.Null(Crypto.Open(clientSend, nonce, [], sealedToClient));
                Assert.Null(Crypto.Open(serverRecv, nonce, [], sealedToClient));
            }

            sessions.Add((session.Client.HandshakeHash, clientSend, clientRecv));
        }

        var (first, second) = (sessions[0], sessions[1]);
        Assert.NotEqual(first.Hash, second.Hash);
        foreach (var key in new[] { second.ClientSend, second.ClientRecv })
        {
            Assert.NotEqual(first.ClientSend, key);
            Assert.NotEqual(first.ClientRecv, key);
        }
        // A frame of the first session does not open in the second one at the same nonce.
        var oldFrame = Crypto.Seal(first.ClientSend, 0, [], "{\"t\":\"ping\"}"u8);
        Assert.Null(Crypto.Open(second.ClientSend, 0, [], oldFrame));
    }

    /// <summary>m1 payload in #17's layout: TAI64N (12) || padLen (1) || Register JSON || random pad (0..64).</summary>
    private static byte[] RegisterPayload(int? padLength = null)
    {
        var pad = padLength ?? RandomNumberGenerator.GetInt32(65);
        var json = """{"t":"register","network":"home","nodeIdHex":"9f2c4e1a7b3d5f60","name":"laptop","version":"1.4.0"}"""u8;
        return [.. RandomNumberGenerator.GetBytes(12), (byte)pad, .. json, .. RandomNumberGenerator.GetBytes(pad)];
    }

    /// <summary>m2 payload in #17's layout: padLen (1) || Registered JSON || random pad (0..64).</summary>
    private static byte[] RegisteredPayload()
    {
        var pad = RandomNumberGenerator.GetInt32(65);
        var json = """{"t":"registered","ip":"100.64.0.7","dataToken":"3b1f9a0c"}"""u8;
        return [(byte)pad, .. json, .. RandomNumberGenerator.GetBytes(pad)];
    }

    private sealed record Session(NoiseIK.Initiator Client, NoiseIK.Responder Server, byte[] Payload1, byte[] Message1, byte[] Message2);

    /// <summary>One complete client -> server handshake with Elligator2 ephemerals (not yet split).</summary>
    private static Session Connect(byte[] clientStatic, byte[] serverStatic, byte[] payload1)
    {
        var client = new NoiseIK.Initiator(clientStatic, Crypto.PublicKeyFromPrivate(serverStatic), SessionPrologue, Elligator2Codec.Instance);
        var server = new NoiseIK.Responder(serverStatic, SessionPrologue, Elligator2Codec.Instance);
        var m1 = client.WriteMessage1(payload1);
        Assert.Equal(payload1, server.ReadMessage1(m1).Payload);
        var payload2 = RegisteredPayload();
        var m2 = server.WriteMessage2(payload2);
        Assert.Equal(payload2, client.ReadMessage2(m2));
        return new Session(client, server, payload1, m1, m2);
    }

    /// <summary>Runs <paramref name="n"/> full handshakes between one client and one server key (in parallel: an
    /// Elligator2 handshake costs ~5 ms of CPU) and counts how often bit 7 of byte 31 of the e token is set.</summary>
    private static (int Message1, int Message2) CountTopBitOfEphemerals(IEphemeralCodec codec, int n)
    {
        var clientStatic = Crypto.GeneratePrivateKey();
        var serverStatic = Crypto.GeneratePrivateKey();
        var serverPub = Crypto.PublicKeyFromPrivate(serverStatic);
        int message1 = 0, message2 = 0;
        Parallel.For(0, n, _ =>
        {
            var client = new NoiseIK.Initiator(clientStatic, serverPub, SessionPrologue, codec);
            var server = new NoiseIK.Responder(serverStatic, SessionPrologue, codec);
            var m1 = client.WriteMessage1(RegisterPayload());
            server.ReadMessage1(m1);
            var m2 = server.WriteMessage2(RegisteredPayload());
            client.ReadMessage2(m2);

            Interlocked.Add(ref message1, m1[NoiseIK.EphemeralLength - 1] >> 7);
            Interlocked.Add(ref message2, m2[NoiseIK.EphemeralLength - 1] >> 7);
        });
        return (message1, message2);
    }

    private static void AssertOnlyCryptographicFailure(Action step, string context)
    {
        var ex = Record.Exception(step);
        Assert.True(ex is CryptographicFailure,
            $"{context}: expected CryptographicFailure, got {(ex is null ? "success" : $"{ex.GetType().Name}: {ex.Message}")}");
    }

    /// <summary>After a failed step the object must hold no key material: static and ephemeral private keys and the
    /// symmetric state (ck, h, k) are zeroed. Read through reflection because none of it is exposed.</summary>
    private static void AssertKeyMaterialZeroed(NoiseIK handshake)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var zero = new byte[32];

        Assert.Equal(zero, (byte[])typeof(NoiseIK).GetField("_localStaticPriv", Flags)!.GetValue(handshake)!);
        Assert.Equal(zero, (byte[])typeof(NoiseIK).GetField("_ephemeralPriv", Flags)!.GetValue(handshake)!);
        var state = (NoiseSymmetricState)typeof(NoiseIK).GetField("_state", Flags)!.GetValue(handshake)!;
        Assert.False(state.HasKey);
        Assert.Equal(zero, state.HandshakeHash);
        Assert.Equal(zero, (byte[])typeof(NoiseSymmetricState).GetField("_ck", Flags)!.GetValue(state)!);
    }

    /// <summary>One genuine Elligator2-codec handshake with fixed statics, ephemerals and payloads. A fresh initiator
    /// therefore re-creates m1 byte for byte (and a fresh responder m2), so the tamper loops need neither new hidden key
    /// pairs nor a new m1 per iteration.</summary>
    private sealed class ElligatorHandshake
    {
        private static readonly byte[] Prologue = "idnet elligator test prologue"u8.ToArray();

        private readonly byte[] _initiatorStatic = Crypto.GeneratePrivateKey();
        private readonly byte[] _responderStatic = Crypto.GeneratePrivateKey();
        private readonly EphemeralKeyPair _initiatorEphemeral = Elligator2Codec.Instance.Generate();
        private readonly EphemeralKeyPair _responderEphemeral = Elligator2Codec.Instance.Generate();

        public ElligatorHandshake()
        {
            var initiator = NewInitiator();
            var responder = NewResponder();
            Message1 = initiator.WriteMessage1(Payload1);
            responder.ReadMessage1(Message1);
            Message2 = responder.WriteMessage2(Payload2);
            initiator.ReadMessage2(Message2);
            HandshakeHash = initiator.HandshakeHash;
            InitiatorKeys = initiator.Split();
        }

        public byte[] Payload1 { get; } = RandomNumberGenerator.GetBytes(8);
        public byte[] Payload2 { get; } = RandomNumberGenerator.GetBytes(8);
        public byte[] InitiatorStaticPub => Crypto.PublicKeyFromPrivate(_initiatorStatic);
        public byte[] Message1 { get; }
        public byte[] Message2 { get; }
        public byte[] HandshakeHash { get; }
        public (byte[] SendKey, byte[] RecvKey) InitiatorKeys { get; }

        public NoiseIK.Initiator NewInitiator()
            => new(_initiatorStatic, Crypto.PublicKeyFromPrivate(_responderStatic), Prologue, Elligator2Codec.Instance, _initiatorEphemeral);

        public NoiseIK.Responder NewResponder() => new(_responderStatic, Prologue, Elligator2Codec.Instance, _responderEphemeral);

        /// <summary>An initiator that has written the genuine m1 and now waits for m2.</summary>
        public NoiseIK.Initiator NewInitiatorAfterMessage1()
        {
            var initiator = NewInitiator();
            Assert.Equal(Message1, initiator.WriteMessage1(Payload1));
            return initiator;
        }
    }

    private static (NoiseIK.Initiator Initiator, NoiseIK.Responder Responder) NewIdentityPair()
    {
        var responderStatic = Crypto.GeneratePrivateKey();
        var prologue = "idnet test prologue"u8.ToArray();
        return (
            new NoiseIK.Initiator(Crypto.GeneratePrivateKey(), Crypto.PublicKeyFromPrivate(responderStatic), prologue, IdentityCodec.Instance),
            new NoiseIK.Responder(responderStatic, prologue, IdentityCodec.Instance));
    }

    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    /// <summary>Two states with identical history (init, prologue, a cleartext token, MixKey), plus the
    /// cipher key k that MixKey must have produced, derived independently via RFC 5869.</summary>
    private static (NoiseSymmetricState Sender, NoiseSymmetricState Receiver, byte[] Key) PairWithKey()
    {
        var prologue = RandomNumberGenerator.GetBytes(12);
        var token = RandomNumberGenerator.GetBytes(32);
        var dh = RandomNumberGenerator.GetBytes(32);

        var sender = new NoiseSymmetricState(ProtocolName);
        var receiver = new NoiseSymmetricState(ProtocolName);
        foreach (var s in new[] { sender, receiver })
        {
            s.MixHash(prologue);
            s.MixHash(token);
            s.MixKey(dh);
            Assert.True(s.HasKey);
        }

        // MixHash never touches ck, so ck is still the padded protocol name when MixKey runs.
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, dh, 64, Encoding.ASCII.GetBytes(ProtocolName), [])[32..];
        return (sender, receiver, key);
    }
}
