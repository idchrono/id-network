using System.Security.Cryptography;
using System.Text;

namespace IdNet.Core.Crypto;

/// <summary>
/// Noise-inspired XK-like authenticated key exchange over X25519 + ChaCha20-Poly1305.
///
/// Precondition: the initiator already knows the responder's static public key (from the control
/// directory). The responder learns the initiator's static from message 1, which is confidential
/// because it is sealed under a key derived from DH(eA, sR) — only the real responder can open it.
///
///   m1 = eA || AEAD_{k1}(sA)          k1 = HKDF(salt = "idnet-k1", ikm = es, info = ∅)        es = DH(eA,sR)
///   m2 = eB || tag                    tag = MAC_{k2}(transcript)
///     ss = DH(sA,sR)  (mutual static binding — completing requires the matching private statics)
///     ee = DH(eA,eB)  (forward secrecy from ephemerals)
///     k2 = HKDF(salt = "idnet-k2", ikm = es || ss || ee, info = transcript)
///     transcript = SHA256(ProtoName || eA || eB || sA)   — the AAD of m2's tag AND the info slot of k2 (#635): every
///                                                            transport frame is keyed by the handshake that made it.
///
/// HKDF is HKDF-SHA256 (RFC 5869), 32-byte output. The label rides in the SALT slot (third positional argument of
/// <see cref="Crypto.Hkdf"/>). k1 keeps the empty-info layout every shipped build derives; k2 (#635) carries the
/// transcript in the info slot — a wire-breaking key-schedule change shipped behind the IdNet-XK-2 name bump, so a v1
/// peer and a v2 node fail closed until both sides upgrade: the mismatched side establishes no session and silently
/// drops the reply (the upgraded side still answers the version-invariant m1; the reply is rejected as unverifiable).
///
/// A completed handshake authenticates both peers: an attacker without sR cannot read m1 nor derive
/// ss; one without the claimed initiator's private static cannot produce a tag that verifies.
/// Transport keys are split from k2 so each direction uses a distinct key (no nonce reuse).
/// </summary>
public sealed class Handshake
{
    public const string ProtocolName = "IdNet-XK-2";

    public required bool IsInitiator { get; init; }
    public byte[]? SendKey { get; private set; }
    public byte[]? RecvKey { get; private set; }
    public bool IsComplete => SendKey is not null && RecvKey is not null;
    public byte[] TranscriptHash { get; private set; } = Array.Empty<byte>();
    /// <summary>Peer's static public key, authenticated on completion.</summary>
    public byte[] PeerStaticPub { get; private set; } = Array.Empty<byte>();

    // ---- Initiator side --------------------------------------------------------------

    /// <summary>Pending initiator state between sending m1 and receiving m2.</summary>
    public sealed class PendingInitiator(byte[] ePriv, byte[] localPriv, byte[] rs)
    {
        internal readonly byte[] EPriv = ePriv;
        internal readonly byte[] LocalPriv = localPriv;   // sA private
        internal readonly byte[] Rs = rs;                 // responder static pub

        /// <summary>Consume m2: derive keys and verify the responder's tag. Throws on tamper.</summary>
        public Handshake Complete(byte[] msg2)
        {
            var (eB, tag) = Unframe(msg2, M2Len);

            var es = Dh(EPriv, Rs);                 // DH(eA,sR) — same value the responder computed
            var ss = Dh(LocalPriv, Rs);             // DH(sA_priv,sR_pub) == responder's DH(sR_priv,sA_pub)
            var ee = Dh(EPriv, eB);                 // DH(eA,eB)

            var sAPub = Crypto.PublicKeyFromPrivate(LocalPriv);
            var transcript = Transcript(PublicKeyOfEph(), eB, sAPub);
            var k2 = DeriveTransportKey(es, ss, ee, transcript); // transcript-bound: the keys commit to this handshake

            var expectedTag = Crypto.Seal(k2, 0, transcript, ReadOnlySpan<byte>.Empty); // ct empty -> tag only
            if (!CryptographicOperations.FixedTimeEquals(expectedTag, tag))
            {
                throw new CryptographicFailure("m2 authentication failed");
            }

            var (ka, kb) = Crypto.HkdfSplit(k2);
            return new Handshake { IsInitiator = true, SendKey = ka, RecvKey = kb, TranscriptHash = transcript, PeerStaticPub = Rs };
        }

        private byte[] PublicKeyOfEph() => Crypto.PublicKeyFromPrivate(EPriv);
    }

    public static (PendingInitiator pending, byte[] msg1) Initiate(ReadOnlySpan<byte> localStaticPriv, ReadOnlySpan<byte> remoteStaticPub)
        => Initiate(localStaticPriv, remoteStaticPub, ePriv: null);

    /// <summary>Test-vector seam — a fixed initiator ephemeral, the <c>NoiseIK</c> constructors' injected-ephemeral
    /// parameter under the same rule: for the golden vectors only; production callers use the two-argument form, and
    /// reusing an ephemeral across handshakes destroys forward secrecy. The array is copied, never aliased.</summary>
    internal static (PendingInitiator pending, byte[] msg1) Initiate(ReadOnlySpan<byte> localStaticPriv, ReadOnlySpan<byte> remoteStaticPub, byte[]? ePriv)
    {
        var e = (ePriv ?? Crypto.GeneratePrivateKey()).ToArray();
        var eA = Crypto.PublicKeyFromPrivate(e);
        var es = Dh(e, remoteStaticPub);

        var k1 = DeriveKey(es, "idnet-k1");
        var sAPub = Crypto.PublicKeyFromPrivate(localStaticPriv);
        var ctS = Crypto.Seal(k1, 0, eA, sAPub);   // seal initiator's static pub; only responder can open

        return (new PendingInitiator(e, localStaticPriv.ToArray(), remoteStaticPub.ToArray()), Frame(eA, ctS));
    }

    // ---- Responder side --------------------------------------------------------------

    /// <summary>Consume m1 and produce the completed handshake + message 2. Throws if m1 is forged.</summary>
    public static (Handshake done, byte[] msg2) Respond(byte[] msg1, ReadOnlySpan<byte> localStaticPriv /* sR */)
        => Respond(msg1, localStaticPriv, ePrivB: null);

    /// <summary>Test-vector seam — a fixed responder ephemeral; same rule as the Initiate seam above: for the golden
    /// vectors only, the array copied and never aliased.</summary>
    internal static (Handshake done, byte[] msg2) Respond(byte[] msg1, ReadOnlySpan<byte> localStaticPriv, byte[]? ePrivB)
    {
        var (eA, ctS) = Unframe(msg1, M1Len);

        var es = Dh(localStaticPriv, eA);         // DH(sR,eA) == initiator's DH(eA,sR)
        var k1 = DeriveKey(es, "idnet-k1");
        var sAPub = Crypto.Open(k1, 0, eA, ctS) ?? throw new CryptographicFailure("m1 authentication failed");

        var eBPriv = (ePrivB ?? Crypto.GeneratePrivateKey()).ToArray();
        var eB = Crypto.PublicKeyFromPrivate(eBPriv);
        var ee = Dh(eBPriv, eA);                  // DH(eB,eA) == initiator's DH(eA,eB)
        var ss = Dh(localStaticPriv, sAPub);      // DH(sR,sA)

        var transcript = Transcript(eA, eB, sAPub);
        var k2 = DeriveTransportKey(es, ss, ee, transcript); // same (es,ss,ee) order -> identical key on both sides
        var tag = Crypto.Seal(k2, 0, transcript, ReadOnlySpan<byte>.Empty);

        var (ka, kb) = Crypto.HkdfSplit(k2);       // responder mirrors initiator's send/recv
        return (new Handshake { IsInitiator = false, SendKey = kb, RecvKey = ka, TranscriptHash = transcript, PeerStaticPub = sAPub }, Frame(eB, tag));
    }

    // ---- shared math -----------------------------------------------------------------

    private static byte[] DeriveTransportKey(byte[] es, byte[] ss, byte[] ee, byte[] transcript)
        => HKDFConcat("idnet-k2", [es, ss, ee], transcript);

    /// <summary>HKDF(salt = label, ikm = <paramref name="ikm"/>, info = ∅), 32 bytes — the label is the salt, not the info.</summary>
    private static byte[] DeriveKey(byte[] ikm, string label) => Crypto.Hkdf(ikm, 32, Encoding.UTF8.GetBytes(label));

    /// <summary>Canonical transcript both sides compute once eA,eB,sA are known.</summary>
    public static byte[] Transcript(byte[] eA, byte[] eB, byte[] sA) => Crypto.Sha256(Concat(Encoding.ASCII.GetBytes(ProtocolName), eA, eB, sA));

    /// <summary>HKDF(salt = label, ikm = parts[0] ‖ parts[1] ‖ …, info = <paramref name="info"/>), 32 bytes — the
    /// label is the salt, not the info.</summary>
    private static byte[] HKDFConcat(string label, byte[][] parts, byte[] info)
        => Crypto.Hkdf(Concat(parts), 32, Encoding.UTF8.GetBytes(label), info);

    internal static byte[] Frame(byte[] a, ReadOnlySpan<byte> b) { var o = new byte[a.Length + b.Length]; Buffer.BlockCopy(a, 0, o, 0, a.Length); b.CopyTo(o.AsSpan(a.Length)); return o; }

    // #212 exception discipline: every handshake primitive speaks exactly one failure — CryptographicFailure — so
    // callers (the mesh receive loops) keep one silent-drop path and a probe never surfaces a raw CLR fault.
    // PROTOCOL.md pins the message bodies: m1 = eA(32) || AEAD(sA 32)[=32+tag], m2 = eB(32) || tag — exact lengths.
    internal const int M1Len = 32 + 32 + Crypto.TagLen;
    internal const int M2Len = 32 + Crypto.TagLen;

    private static (byte[], byte[]) Unframe(byte[] m, int expectedLen)
    {
        if (m.Length != expectedLen) // strict #270: an over-long sealed static would bind a NodeId from non-32-byte key material, a short one is a forgery — no compat shims for bytes no shipped build sends
        {
            throw new CryptographicFailure($"handshake message must be exactly {expectedLen} bytes, got {m.Length}");
        }

        return (m[..32], m[32..]);
    }

    private static byte[] Dh(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey)
    {
        try
        {
            return Crypto.Dh(privateKey, publicKey);
        }
        catch (InvalidOperationException e) // BouncyCastle's low-order-point rejection — a peer-supplied curve point is untrusted input
        {
            throw new CryptographicFailure($"DH rejected the public key ({e.Message})");
        }
    }

    private static byte[] Concat(params byte[][] parts) { var t = new byte[parts.Sum(p => p.Length)]; int o = 0; foreach (var p in parts) { Buffer.BlockCopy(p, 0, t, o, p.Length); o += p.Length; } return t; }
}

public sealed class CryptographicFailure(string msg) : Exception(msg);
