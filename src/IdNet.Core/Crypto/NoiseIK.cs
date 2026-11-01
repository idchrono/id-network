using System.Security.Cryptography;
using System.Text;

namespace IdNet.Core.Crypto;

/// <summary>
/// Noise SymmetricState with its embedded CipherState (Noise spec rev 34 §5.1–5.2) for the
/// <c>25519_ChaChaPoly_SHA256</c> suite: HASH = SHA-256 (HASHLEN 32), cipher = ChaCha20-Poly1305 with the
/// Noise nonce (4 zero bytes || 64-bit little-endian n), HKDF = the Noise two-output HKDF over HMAC-SHA256.
///
/// Not thread-safe: a handshake drives one instance from a single thread. The embedded cipher is named
/// k/n here to avoid confusion with the transport <see cref="CipherState"/>, which has its own framing.
/// </summary>
internal sealed class NoiseSymmetricState
{
    public const int HashLen = 32;

    /// <summary>Nonce 2^64−1 is reserved by the spec (§5.1) and must never be used to encrypt or decrypt.</summary>
    private const ulong ReservedNonce = ulong.MaxValue;

    private byte[] _ck = Array.Empty<byte>();
    private byte[] _h = Array.Empty<byte>();
    private byte[]? _k;
    private ulong _n;

    /// <summary>Runs <c>InitializeSymmetric(protocolName)</c>.</summary>
    public NoiseSymmetricState(string protocolName) => InitializeSymmetric(Encoding.ASCII.GetBytes(protocolName));

    /// <summary>h — the handshake hash (a copy), used as AEAD associated data and for channel binding.</summary>
    public byte[] HandshakeHash => (byte[])_h.Clone();

    /// <summary>True once <see cref="MixKey"/> has run (k is non-empty).</summary>
    public bool HasKey => _k is not null;

    // ---- SymmetricState (§5.2) ------------------------------------------------------------

    /// <summary>h = name zero-padded to HASHLEN if it fits, else HASH(name); ck = h; k = empty.</summary>
    private void InitializeSymmetric(byte[] protocolName)
    {
        if (protocolName.Length <= HashLen)
        {
            _h = new byte[HashLen];
            protocolName.CopyTo(_h, 0);
        }
        else
        {
            _h = Crypto.Sha256(protocolName);
        }
        _ck = (byte[])_h.Clone();
        _k = null;
        _n = 0;
    }

    /// <summary>(ck, temp_k) = HKDF(ck, ikm, 2); k = temp_k; n = 0.</summary>
    public void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var (ck, tempK) = Hkdf(_ck, inputKeyMaterial);
        CryptographicOperations.ZeroMemory(_ck);
        if (_k is not null)
        {
            CryptographicOperations.ZeroMemory(_k);
        }
        _ck = ck;
        _k = tempK; // HASHLEN == 32 == cipher key length, so no truncation is needed.
        _n = 0;
    }

    /// <summary>h = HASH(h || data).</summary>
    public void MixHash(ReadOnlySpan<byte> data)
    {
        var buf = new byte[_h.Length + data.Length];
        _h.CopyTo(buf, 0);
        data.CopyTo(buf.AsSpan(_h.Length));
        _h = Crypto.Sha256(buf);
    }

    /// <summary>ciphertext = EncryptWithAd(h, plaintext); MixHash(ciphertext). Without a key the plaintext
    /// passes through unencrypted (and is still mixed into h).</summary>
    public byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        var ciphertext = EncryptWithAd(_h, plaintext);
        MixHash(ciphertext);
        return ciphertext;
    }

    /// <summary>plaintext = DecryptWithAd(h, ciphertext); MixHash(ciphertext). Throws
    /// <see cref="CryptographicFailure"/> on authentication failure, leaving h and n unchanged.</summary>
    public byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        var plaintext = DecryptWithAd(_h, ciphertext);
        MixHash(ciphertext);
        return plaintext;
    }

    /// <summary>(k1, k2) = HKDF(ck, zero-length ikm, 2): k1 encrypts initiator→responder, k2 the reverse.</summary>
    public (byte[] K1, byte[] K2) Split() => Hkdf(_ck, ReadOnlySpan<byte>.Empty);

    /// <summary>Zeroes ck, h and k. The state must not be used afterwards.</summary>
    public void Clear()
    {
        CryptographicOperations.ZeroMemory(_ck);
        CryptographicOperations.ZeroMemory(_h);
        if (_k is not null)
        {
            CryptographicOperations.ZeroMemory(_k);
        }
        _k = null;
    }

    // ---- CipherState (§5.1) ---------------------------------------------------------------

    private byte[] EncryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> plaintext)
    {
        if (_k is null)
        {
            return plaintext.ToArray();
        }

        ThrowIfNonceExhausted();
        var ciphertext = Crypto.Seal(_k, _n, ad, plaintext);
        _n++;
        return ciphertext;
    }

    private byte[] DecryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> ciphertext)
    {
        if (_k is null)
        {
            return ciphertext.ToArray();
        }

        ThrowIfNonceExhausted();
        var plaintext = Crypto.Open(_k, _n, ad, ciphertext)
            ?? throw new CryptographicFailure("Noise: AEAD authentication failed");
        _n++;
        return plaintext;
    }

    private void ThrowIfNonceExhausted()
    {
        if (_n == ReservedNonce)
        {
            throw new InvalidOperationException("Noise: nonce exhausted (2^64-1 is reserved)");
        }
    }

    // ---- HKDF (§4.3) ----------------------------------------------------------------------

    /// <summary>Noise HKDF with two outputs: temp = HMAC(ck, ikm); out1 = HMAC(temp, 0x01);
    /// out2 = HMAC(temp, out1 || 0x02). Equivalent to RFC 5869 with salt = ck, empty info, 64 bytes.
    /// Deliberately not <see cref="Crypto.HkdfSplit"/>, which uses ck as IKM with no salt.</summary>
    internal static (byte[] Out1, byte[] Out2) Hkdf(byte[] chainingKey, ReadOnlySpan<byte> inputKeyMaterial)
    {
        var temp = Crypto.HmacSha256(chainingKey, inputKeyMaterial);
        try
        {
            var out1 = Crypto.HmacSha256(temp, [0x01]);
            var buf = new byte[HashLen + 1];
            out1.CopyTo(buf, 0);
            buf[HashLen] = 0x02;
            var out2 = Crypto.HmacSha256(temp, buf);
            CryptographicOperations.ZeroMemory(buf);
            return (out1, out2);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(temp);
        }
    }
}

/// <summary>An ephemeral X25519 key pair in the form one <see cref="IEphemeralCodec"/> puts it on the wire.</summary>
public sealed class EphemeralKeyPair
{
    /// <param name="privateKey">Raw 32-byte X25519 private key (used with <see cref="Crypto.Dh"/>).</param>
    /// <param name="wire">The 32 bytes sent for the <c>e</c> token. The codec's
    /// <see cref="IEphemeralCodec.Decode"/> of these bytes must be a public key whose X25519 DH with any peer
    /// private key equals DH with <paramref name="privateKey"/>'s public key.</param>
    /// <exception cref="ArgumentException">Either array is not exactly 32 bytes.</exception>
    public EphemeralKeyPair(byte[] privateKey, byte[] wire)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(wire);
        if (privateKey.Length != Crypto.KeyLen)
        {
            throw new ArgumentException($"Ephemeral private key must be {Crypto.KeyLen} bytes.", nameof(privateKey));
        }
        if (wire.Length != NoiseIK.EphemeralLength)
        {
            throw new ArgumentException($"Ephemeral wire form must be {NoiseIK.EphemeralLength} bytes.", nameof(wire));
        }
        PrivateKey = privateKey;
        Wire = wire;
    }

    /// <summary>Raw 32-byte X25519 private key.</summary>
    public byte[] PrivateKey { get; }

    /// <summary>The <see cref="NoiseIK.EphemeralLength"/> bytes that go on the wire for the <c>e</c> token.</summary>
    public byte[] Wire { get; }
}

/// <summary>
/// Wire encoding of the Noise <c>e</c> token. A codec (a) generates an ephemeral key pair together with its wire
/// form, and (b) decodes received wire bytes back to an X25519 public key (Montgomery u). The wire form is always
/// exactly <see cref="NoiseIK.EphemeralLength"/> bytes.
///
/// <see cref="NoiseIK"/> mixes the <b>decoded</b> public key into the transcript on both sides (the sender
/// decodes its own wire bytes too), so both peers hash identical bytes whatever the codec, and with
/// <see cref="IdentityCodec"/> the transcript is exactly standard Noise.
/// </summary>
public interface IEphemeralCodec
{
    /// <summary>Generate a fresh ephemeral key pair. The caller takes ownership of the returned arrays.</summary>
    EphemeralKeyPair Generate();

    /// <summary>Decode <see cref="NoiseIK.EphemeralLength"/> wire bytes to a 32-byte X25519 public key.
    /// Must accept every byte string of that length (rejecting low-order keys is the handshake's job).</summary>
    byte[] Decode(ReadOnlySpan<byte> wire);
}

/// <summary>Standard Noise encoding: the 32-byte X25519 public key goes on the wire as is (used by the official
/// test vectors). Recognisable on the wire; production traffic uses an Elligator2 codec instead.</summary>
public sealed class IdentityCodec : IEphemeralCodec
{
    public static readonly IdentityCodec Instance = new();

    private IdentityCodec()
    {
    }

    public EphemeralKeyPair Generate()
    {
        var privateKey = Crypto.GeneratePrivateKey();
        return new EphemeralKeyPair(privateKey, Crypto.PublicKeyFromPrivate(privateKey));
    }

    /// <summary>Key pair for a given private key (wire = its X25519 public key), e.g. a fixed ephemeral for test
    /// vectors. The returned pair holds its own copy of <paramref name="privateKey"/>.</summary>
    public static EphemeralKeyPair FromPrivateKey(ReadOnlySpan<byte> privateKey)
        => new(privateKey.ToArray(), Crypto.PublicKeyFromPrivate(privateKey));

    public byte[] Decode(ReadOnlySpan<byte> wire)
    {
        if (wire.Length != NoiseIK.EphemeralLength)
        {
            throw new ArgumentException($"Ephemeral wire form must be {NoiseIK.EphemeralLength} bytes.", nameof(wire));
        }
        return wire.ToArray();
    }
}

/// <summary>
/// Elligator2 encoding of the <c>e</c> token (production): the wire carries a 32-byte
/// <see cref="Elligator2"/> representative, indistinguishable from uniform random bytes, instead of a Curve25519
/// point. <see cref="Generate"/> takes a hidden key pair from <see cref="Elligator2.GenerateHiddenKeyPair"/>
/// (rejection sampling, roughly 0.5–1 ms) and <see cref="Decode"/> is <see cref="Elligator2.Decode"/>.
///
/// <para>Transcript: <see cref="NoiseIK"/> mixes <c>Decode(wire)</c> on both sides. For a hidden key pair that is
/// the <b>dirty</b> u the representative decodes to, not the clean X25519 public key of the private key: the
/// receiver can only ever see the dirty u, so the sender must hash the same bytes or the transcripts diverge.
/// DH against the dirty u equals DH against the clean key (the peer's clamped scalar annihilates the low-order
/// component), so the key schedule is unaffected. Because the decoded u is what gets hashed, the two most
/// significant bits of the representative, which <see cref="Elligator2.Decode"/> ignores, are not authenticated:
/// flipping them on the wire changes neither the transcript nor any derived key.</para>
/// </summary>
public sealed class Elligator2Codec : IEphemeralCodec
{
    public static readonly Elligator2Codec Instance = new();

    private Elligator2Codec()
    {
    }

    /// <summary>Hidden key pair: wire = the representative of the private key's dirty public key.</summary>
    public EphemeralKeyPair Generate()
    {
        var (privateKey, _, representative) = Elligator2.GenerateHiddenKeyPair();
        return new EphemeralKeyPair(privateKey, representative);
    }

    /// <summary>Representative → u (total: every 32-byte string decodes; the top two bits are ignored).</summary>
    /// <exception cref="ArgumentException">The input is not exactly 32 bytes.</exception>
    public byte[] Decode(ReadOnlySpan<byte> wire) => Elligator2.Decode(wire);
}

/// <summary>
/// Noise IK handshake, <c>Noise_IK_25519_ChaChaPoly_SHA256</c> (Noise spec rev 34), on top of
/// <see cref="NoiseSymmetricState"/>:
/// <code>
///   &lt;- s
///   ...
///   -&gt; e, es, s, ss
///   &lt;- e, ee, se
/// </code>
/// The initiator knows the responder's static public key in advance; the responder learns the initiator's static
/// key from message 1. Initialisation: h = ck = the protocol name (exactly 32 bytes, so used unhashed), then
/// MixHash(prologue) (both sides must pass the same prologue or message 1 fails to decrypt), then MixHash(responder
/// static public key) for the pre-message.
///
/// <para>Message layout (E = <see cref="EphemeralLength"/> = 32, AEAD tag = 16):</para>
/// <list type="bullet">
/// <item>m1 = e (E) || EncryptAndHash(s_I) (32 + 16) || EncryptAndHash(payload1) (payload + 16)
///   = 32 + (32 + 16) + payload + 16 = 96 + payload bytes (<see cref="Message1Length"/>).</item>
/// <item>m2 = e (E) || EncryptAndHash(payload2) = 32 + payload + 16 = 48 + payload bytes
///   (<see cref="Message2Length"/>).</item>
/// </list>
/// The <c>e</c> tokens go through an <see cref="IEphemeralCodec"/>; the transcript always mixes the decoded public
/// key. Messages are limited to <see cref="MaxMessageLength"/> bytes as in the spec. <see cref="Split"/> yields
/// (k1, k2) from the final chaining key: k1 encrypts initiator to responder, k2 the reverse, with nonces 0, 1, ...
/// per direction (<see cref="Crypto.Seal"/> nonce format). <see cref="HandshakeHash"/> is the final h, for channel
/// binding.
///
/// <para>State machine: each step runs exactly once and in order (initiator: <see cref="Initiator.WriteMessage1"/>,
/// <see cref="Initiator.ReadMessage2"/>, <see cref="Split"/>; responder: <see cref="Responder.ReadMessage1"/>,
/// <see cref="Responder.WriteMessage2"/>, <see cref="Split"/>); anything else throws
/// <see cref="InvalidOperationException"/>. Any failure inside a step (bad length, AEAD authentication failure,
/// an all-zero DH result from a low-order peer key) poisons the object: its key material is zeroed with
/// <see cref="CryptographicOperations.ZeroMemory"/>, <see cref="CryptographicFailure"/> is thrown, and every later
/// step or <see cref="Split"/> throws <see cref="CryptographicFailure"/> as well. A failed handshake is never
/// retried: start a new one. Static and ephemeral private keys are zeroed as soon as the handshake completes, the
/// chaining key by <see cref="Split"/>.</para>
///
/// <para>Constant time: secrets only flow through X25519 (BouncyCastle, constant time), the Noise HKDF (HMAC-SHA256)
/// and ChaCha20-Poly1305; the all-zero DH check is a branch-free OR over the bytes. Branches depend only on public
/// data (lengths, state) and on the success or failure of a step. Not thread-safe.</para>
///
/// <para>An injected <c>ephemeral</c> is for test vectors and for codecs that need a specific key form (such as
/// Elligator2 hidden key pairs); reusing an ephemeral across handshakes destroys forward secrecy.</para>
/// </summary>
public abstract class NoiseIK
{
    public const string ProtocolName = "Noise_IK_25519_ChaChaPoly_SHA256";

    /// <summary>Wire size of an encoded ephemeral key (the identity and the Elligator2 codec alike).</summary>
    public const int EphemeralLength = 32;

    /// <summary>Noise maximum message size (spec §3).</summary>
    public const int MaxMessageLength = 65535;

    private const int DhLen = Crypto.KeyLen;
    private const int EncryptedStaticLength = DhLen + Crypto.TagLen;

    private readonly NoiseSymmetricState _state;
    private readonly IEphemeralCodec _codec;
    private readonly bool _isInitiator;
    private readonly byte[] _localStaticPriv;
    private readonly byte[] _localStaticPub;
    private byte[]? _ephemeralPriv;
    private byte[]? _ephemeralWire;
    private byte[]? _remoteStatic;    // rs
    private byte[]? _remoteEphemeral; // re (decoded)
    private byte[]? _handshakeHash;
    private int _completedSteps;
    private bool _split;
    private bool _failed;

    private protected NoiseIK(bool isInitiator, ReadOnlySpan<byte> localStaticPriv, ReadOnlySpan<byte> prologue,
        IEphemeralCodec codec, EphemeralKeyPair? ephemeral)
    {
        ArgumentNullException.ThrowIfNull(codec);
        RequireKeyLength(localStaticPriv, nameof(localStaticPriv));
        _isInitiator = isInitiator;
        _codec = codec;
        _localStaticPriv = localStaticPriv.ToArray();
        _localStaticPub = Crypto.PublicKeyFromPrivate(localStaticPriv);
        if (ephemeral is not null)
        {
            _ephemeralPriv = (byte[])ephemeral.PrivateKey.Clone();
            _ephemeralWire = (byte[])ephemeral.Wire.Clone();
        }

        _state = new NoiseSymmetricState(ProtocolName);
        _state.MixHash(prologue);
    }

    /// <summary>m1 size for a payload of the given length: 32 + (32 + 16) + payload + 16.</summary>
    public static int Message1Length(int payloadLength) => EphemeralLength + EncryptedStaticLength + payloadLength + Crypto.TagLen;

    /// <summary>m2 size for a payload of the given length: 32 + payload + 16.</summary>
    public static int Message2Length(int payloadLength) => EphemeralLength + payloadLength + Crypto.TagLen;

    /// <summary>The final handshake hash h (a copy), for channel binding. Available once the handshake is complete
    /// (also after <see cref="Split"/>); before that, or after a failure, it throws
    /// <see cref="InvalidOperationException"/>.</summary>
    public byte[] HandshakeHash => (byte[]?)_handshakeHash?.Clone()
        ?? throw new InvalidOperationException("Noise IK: the handshake is not complete");

    /// <summary>Transport keys: the initiator sends with k1 and receives with k2, the responder the reverse. Callable
    /// once, after the last handshake message; zeroes the remaining handshake state.</summary>
    public (byte[] SendKey, byte[] RecvKey) Split()
    {
        ThrowIfFailed();
        if (_completedSteps != 2 || _split)
        {
            throw new InvalidOperationException("Noise IK: Split must be called exactly once, after the handshake completes");
        }

        _split = true;
        var (k1, k2) = _state.Split();
        _state.Clear();
        return _isInitiator ? (k1, k2) : (k2, k1);
    }

    /// <summary>Initiator side: knows the responder's static public key.</summary>
    public sealed class Initiator : NoiseIK
    {
        /// <param name="localStaticPriv">Initiator static private key (32 bytes).</param>
        /// <param name="remoteStaticPub">Responder static public key (32 bytes), the <c>&lt;- s</c> pre-message.</param>
        /// <param name="prologue">Data both sides bind into the transcript; must match the responder's.</param>
        /// <param name="codec">Wire encoding of the <c>e</c> tokens.</param>
        /// <param name="ephemeral">Fixed ephemeral (copied); null generates one with <paramref name="codec"/>.</param>
        public Initiator(ReadOnlySpan<byte> localStaticPriv, ReadOnlySpan<byte> remoteStaticPub, ReadOnlySpan<byte> prologue,
            IEphemeralCodec codec, EphemeralKeyPair? ephemeral = null)
            : base(isInitiator: true, localStaticPriv, prologue, codec, ephemeral)
        {
            RequireKeyLength(remoteStaticPub, nameof(remoteStaticPub));
            _remoteStatic = remoteStaticPub.ToArray();
            _state.MixHash(_remoteStatic);
        }

        /// <summary><c>-&gt; e, es, s, ss</c> + payload. Returns m1 (<see cref="Message1Length"/> bytes).</summary>
        public byte[] WriteMessage1(ReadOnlySpan<byte> payload)
        {
            BeginStep(0, nameof(WriteMessage1));
            RequireFits(Message1Length(payload.Length), nameof(payload));
            try
            {
                var e = WriteEphemeral();                                     // e
                MixDh(_ephemeralPriv!, _remoteStatic!);                       // es
                var encryptedStatic = _state.EncryptAndHash(_localStaticPub); // s
                MixDh(_localStaticPriv, _remoteStatic!);                      // ss
                var encryptedPayload = _state.EncryptAndHash(payload);

                var message = Concat(e, encryptedStatic, encryptedPayload);
                CompleteStep();
                return message;
            }
            catch (Exception ex)
            {
                throw Fail(ex);
            }
        }

        /// <summary><c>&lt;- e, ee, se</c>: authenticates the responder and returns its payload.</summary>
        public byte[] ReadMessage2(ReadOnlySpan<byte> message)
        {
            BeginStep(1, nameof(ReadMessage2));
            try
            {
                RequireMessageLength(message, Message2Length(0), "message 2");
                ReadEphemeral(message[..EphemeralLength]);                    // e
                MixDh(_ephemeralPriv!, _remoteEphemeral!);                    // ee
                MixDh(_localStaticPriv, _remoteEphemeral!);                   // se
                var payload = _state.DecryptAndHash(message[EphemeralLength..]);

                CompleteStep();
                return payload;
            }
            catch (Exception ex)
            {
                throw Fail(ex);
            }
        }
    }

    /// <summary>Responder side: learns the initiator's static public key from message 1.</summary>
    public sealed class Responder : NoiseIK
    {
        /// <param name="localStaticPriv">Responder static private key (32 bytes).</param>
        /// <param name="prologue">Data both sides bind into the transcript; must match the initiator's.</param>
        /// <param name="codec">Wire encoding of the <c>e</c> tokens.</param>
        /// <param name="ephemeral">Fixed ephemeral (copied); null generates one with <paramref name="codec"/>.</param>
        public Responder(ReadOnlySpan<byte> localStaticPriv, ReadOnlySpan<byte> prologue, IEphemeralCodec codec,
            EphemeralKeyPair? ephemeral = null)
            : base(isInitiator: false, localStaticPriv, prologue, codec, ephemeral)
        {
            _state.MixHash(_localStaticPub);
        }

        /// <summary><c>-&gt; e, es, s, ss</c>: returns the initiator's static public key and payload. Message 1 proves
        /// nothing about freshness or authorisation: the caller decides whether it trusts that static key.</summary>
        public (byte[] RemoteStaticPub, byte[] Payload) ReadMessage1(ReadOnlySpan<byte> message)
        {
            BeginStep(0, nameof(ReadMessage1));
            try
            {
                RequireMessageLength(message, Message1Length(0), "message 1");
                ReadEphemeral(message[..EphemeralLength]);                    // e
                MixDh(_localStaticPriv, _remoteEphemeral!);                   // es
                _remoteStatic = _state.DecryptAndHash(message.Slice(EphemeralLength, EncryptedStaticLength)); // s
                MixDh(_localStaticPriv, _remoteStatic);                       // ss
                var payload = _state.DecryptAndHash(message[(EphemeralLength + EncryptedStaticLength)..]);

                CompleteStep();
                return ((byte[])_remoteStatic.Clone(), payload);
            }
            catch (Exception ex)
            {
                throw Fail(ex);
            }
        }

        /// <summary><c>&lt;- e, ee, se</c> + payload. Returns m2 (<see cref="Message2Length"/> bytes).</summary>
        public byte[] WriteMessage2(ReadOnlySpan<byte> payload)
        {
            BeginStep(1, nameof(WriteMessage2));
            RequireFits(Message2Length(payload.Length), nameof(payload));
            try
            {
                var e = WriteEphemeral();                                     // e
                MixDh(_ephemeralPriv!, _remoteEphemeral!);                    // ee
                MixDh(_ephemeralPriv!, _remoteStatic!);                       // se
                var encryptedPayload = _state.EncryptAndHash(payload);

                var message = Concat(e, encryptedPayload);
                CompleteStep();
                return message;
            }
            catch (Exception ex)
            {
                throw Fail(ex);
            }
        }
    }

    // ---- shared tokens --------------------------------------------------------------------

    /// <summary>Token <c>e</c> on the sending side: take the injected ephemeral or generate one, then MixHash the
    /// public key the receiver will decode from the wire bytes.</summary>
    private byte[] WriteEphemeral()
    {
        if (_ephemeralPriv is null)
        {
            var generated = _codec.Generate();
            _ephemeralPriv = generated.PrivateKey;
            _ephemeralWire = generated.Wire;
        }
        _state.MixHash(DecodeEphemeral(_ephemeralWire!));
        return _ephemeralWire!;
    }

    /// <summary>Token <c>e</c> on the receiving side: decode re and MixHash it.</summary>
    private void ReadEphemeral(ReadOnlySpan<byte> wire)
    {
        _remoteEphemeral = DecodeEphemeral(wire);
        _state.MixHash(_remoteEphemeral);
    }

    private byte[] DecodeEphemeral(ReadOnlySpan<byte> wire)
    {
        var publicKey = _codec.Decode(wire);
        if (publicKey.Length != DhLen)
        {
            throw new CryptographicFailure("Noise IK: the codec decoded an ephemeral of the wrong length");
        }
        return publicKey;
    }

    /// <summary>MixKey(DH(priv, pub)), rejecting an all-zero result (a zero or low-order peer key).</summary>
    private void MixDh(byte[] privateKey, byte[] publicKey)
    {
        byte[] shared;
        try
        {
            shared = Crypto.Dh(privateKey, publicKey);
        }
        catch (InvalidOperationException)
        {
            // BouncyCastle's X25519Agreement throws "X25519 agreement failed" when the result is all-zero.
            throw LowOrderFailure();
        }

        try
        {
            if (IsAllZero(shared))
            {
                throw LowOrderFailure();
            }
            _state.MixKey(shared);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static CryptographicFailure LowOrderFailure()
        => new("Noise IK: X25519 result is all-zero (low-order peer public key)");

    /// <summary>ORs every byte, so the time does not depend on where a non-zero byte is.</summary>
    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        var acc = 0;
        foreach (var b in data)
        {
            acc |= b;
        }
        return acc == 0;
    }

    // ---- state machine --------------------------------------------------------------------

    private void ThrowIfFailed()
    {
        if (_failed)
        {
            throw new CryptographicFailure("Noise IK: the handshake failed earlier; this object can no longer be used");
        }
    }

    private void BeginStep(int step, string name)
    {
        ThrowIfFailed();
        if (_completedSteps != step)
        {
            throw new InvalidOperationException($"Noise IK: {name} called out of order or more than once");
        }
    }

    private void CompleteStep()
    {
        _completedSteps++;
        if (_completedSteps == 2)
        {
            _handshakeHash = _state.HandshakeHash;
            ZeroPrivateKeys(); // only ck is still needed, for Split
        }
    }

    /// <summary>Poison the object: zero all key material and turn the error into a <see cref="CryptographicFailure"/>.</summary>
    private CryptographicFailure Fail(Exception ex)
    {
        _failed = true;
        ZeroPrivateKeys();
        _state.Clear();
        return ex as CryptographicFailure
            ?? new CryptographicFailure($"Noise IK: handshake failed ({ex.GetType().Name}: {ex.Message})");
    }

    private void ZeroPrivateKeys()
    {
        CryptographicOperations.ZeroMemory(_localStaticPriv);
        if (_ephemeralPriv is not null)
        {
            CryptographicOperations.ZeroMemory(_ephemeralPriv);
        }
    }

    // ---- helpers --------------------------------------------------------------------------

    private static void RequireKeyLength(ReadOnlySpan<byte> key, string name)
    {
        if (key.Length != DhLen)
        {
            throw new ArgumentException($"X25519 key must be {DhLen} bytes.", name);
        }
    }

    /// <summary>Outgoing size check, before any state change: an oversized payload is a caller error.</summary>
    private static void RequireFits(int messageLength, string name)
    {
        if (messageLength > MaxMessageLength)
        {
            throw new ArgumentException($"Noise message would exceed {MaxMessageLength} bytes.", name);
        }
    }

    private static void RequireMessageLength(ReadOnlySpan<byte> message, int minimum, string what)
    {
        if (message.Length < minimum || message.Length > MaxMessageLength)
        {
            throw new CryptographicFailure($"Noise IK: {what} has an invalid length ({message.Length} bytes)");
        }
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts)
        {
            total += part.Length;
        }

        var output = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(output, offset);
            offset += part.Length;
        }
        return output;
    }
}
