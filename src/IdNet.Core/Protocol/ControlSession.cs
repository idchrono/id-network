using System.Buffers.Binary;
using System.Security.Cryptography;
using IdNet.Core.Crypto;

namespace IdNet.Core.Protocol;

/// <summary>Client ↔ server control session (plan #17): a <c>Noise_IK_25519_ChaChaPoly_SHA256</c> handshake with
/// Elligator2-hidden ephemerals and prologue <c>"idnet-session-v1"</c> over a <see cref="Stream"/>, then the sealed
/// transport. The initiator is the client (static = its node key, remote static = the server public key); the
/// responder is the server (static = the server key).
///
/// <para>Handshake on the wire: <c>[4-byte BE len][m1]</c>, then <c>[4-byte BE len][m2]</c>, where
/// m1 = e (Elligator2 representative, 32) ‖ enc(s) (48) ‖ enc(TAI64N (12) ‖ padLen (1) ‖ payload ‖ pad 0..64) and
/// m2 = e (32) ‖ enc(padLen (1) ‖ payload ‖ pad 0..64). The payloads are opaque bytes (the Register / Registered JSON),
/// so the server can run admission between reading m1 and writing m2 — <see cref="AcceptAsync"/> hands back an
/// <see cref="Incoming"/> the caller either completes or aborts (closing without writing a byte). Every step is
/// bounded by the caller's <see cref="CancellationToken"/>. A malformed, unauthenticated or wrongly keyed message
/// throws <see cref="CryptographicFailure"/>; a peer closing mid-handshake throws <see cref="EndOfStreamException"/>.</para>
///
/// <para>After m2 both sides derive <see cref="SessionKeys"/> and the session itself is the transport stream: one
/// <see cref="WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/> = one frame
/// <c>[4-byte BE len][nonce 12][ChaCha20-Poly1305_tcp(seq u64 BE ‖ padLen ‖ frame bytes ‖ pad 0..64)]</c> under the
/// tcp-c2s / tcp-s2c key in strict sequence mode (a gap, repeat or bad tag throws on read), and reads re-emit the
/// written bytes verbatim — exactly what <see cref="ControlFraming"/> needs.
/// Writes are serialized (the sequence order must match the wire order). The inner stream is not owned: disposing
/// the session leaves it open (only <see cref="Incoming.Abort"/> closes it).</para></summary>
public sealed class ControlSession : Stream
{
    public const string PrologueText = "idnet-session-v1";

    /// <summary>Random padding ceiling inside m1 / m2 (bytes).</summary>
    public const int HandshakeMaxPad = SessionCipher.ControlMaxPad;

    /// <summary>Largest frame one transport write may carry: a whole <see cref="ControlFraming"/> frame
    /// ([4-byte len][JSON up to 1 MiB]).</summary>
    public const int MaxTransportFrame = 4 + (1 << 20);

    private const int LengthPrefix = 4;
    private const int Message1PayloadHeader = Tai64N.Length + 1; // TAI64N ‖ padLen
    private const int Message2PayloadHeader = 1;                 // padLen
    private const int MaxSealedFrame = MaxTransportFrame + SessionCipher.Overhead + SessionCipher.ControlMaxPad;

    private static readonly byte[] Prologue = System.Text.Encoding.ASCII.GetBytes(PrologueText);

    private readonly Stream _inner;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private SessionCipher _tx;
    private SessionCipher _rx;
    private SessionCipher? _rxNext;  // rekey: the armed next receive key — tried when the current one fails, adopted on first success
    private Action? _rxSwitched;     // invoked once when the armed key is adopted
    private byte[] _pending = [];
    private int _pos;

    internal ControlSession(Stream inner, SessionKeys keys, bool isInitiator, byte[] remoteStaticPub, byte[] handshakeHash)
    {
        _inner = inner;
        Keys = keys;
        IsInitiator = isInitiator;
        LocalKeys = isInitiator ? keys.ForInitiator() : keys.ForResponder();
        RemoteStaticPub = remoteStaticPub;
        HandshakeHash = handshakeHash;
        _tx = SessionCipher.ForControl(LocalKeys.Tcp.Send);
        _rx = SessionCipher.ForControl(LocalKeys.Tcp.Recv);
    }

    /// <summary>All six session keys (tcp / udp / link × c2s / s2c).</summary>
    public SessionKeys Keys { get; }

    /// <summary>This side's view of <see cref="Keys"/> (send / receive per plane) — the udp and link pairs are for the
    /// datagram planes.</summary>
    public SessionSideKeys LocalKeys { get; }

    /// <summary>True on the client (initiator) side.</summary>
    public bool IsInitiator { get; }

    /// <summary>The peer's authenticated static public key (initiator: the server key it dialled; responder: the
    /// client's node key from m1).</summary>
    public byte[] RemoteStaticPub { get; }

    /// <summary>Final Noise handshake hash (channel binding).</summary>
    public byte[] HandshakeHash { get; }

    // ---- handshake ------------------------------------------------------------------------

    /// <summary>Client side: send m1 carrying <paramref name="payload"/> (the Register JSON), read m2 and return the
    /// established session with the server's m2 payload (the Registered JSON).</summary>
    public static Task<(ControlSession Session, byte[] Reply)> ConnectAsync(Stream inner, byte[] localStaticPriv,
        byte[] serverStaticPub, ReadOnlyMemory<byte> payload, CancellationToken ct)
        => ConnectAsync(inner, localStaticPriv, serverStaticPub, payload, HandshakeSeams.Default, ct);

    internal static async Task<(ControlSession Session, byte[] Reply)> ConnectAsync(Stream inner, byte[] localStaticPriv,
        byte[] serverStaticPub, ReadOnlyMemory<byte> payload, HandshakeSeams seams, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(localStaticPriv);
        ArgumentNullException.ThrowIfNull(serverStaticPub);
        var ik = new NoiseIK.Initiator(localStaticPriv, serverStaticPub, Prologue, Elligator2Codec.Instance, seams.Ephemeral);
        var m1 = ik.WriteMessage1(BuildMessage1Payload(seams.Timestamp ?? Tai64N.Now(), payload.Span, seams.Pad()));
        await WriteMessageAsync(inner, m1, ct).ConfigureAwait(false);

        var m2 = await ReadMessageAsync(inner, NoiseIK.Message2Length(Message2PayloadHeader), ct).ConfigureAwait(false);
        var reply = ParseMessage2Payload(ik.ReadMessage2(m2));
        var hash = ik.HandshakeHash;
        var keys = SessionKeys.FromHandshake(ik);
        return (new ControlSession(inner, keys, isInitiator: true, (byte[])serverStaticPub.Clone(), hash), reply);
    }

    /// <summary>Server side: read and authenticate m1. Returns the client's static key, TAI64N timestamp and payload
    /// without writing anything; the caller decides (admission) and then calls <see cref="Incoming.CompleteAsync"/>
    /// or <see cref="Incoming.Abort"/>. Throws on a malformed or unauthenticated m1 (wrong server key, garbage,
    /// plain JSON) — the caller then closes silently.</summary>
    public static Task<Incoming> AcceptAsync(Stream inner, byte[] localStaticPriv, CancellationToken ct)
        => AcceptAsync(inner, localStaticPriv, HandshakeSeams.Default, ct);

    internal static async Task<Incoming> AcceptAsync(Stream inner, byte[] localStaticPriv, HandshakeSeams seams,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(localStaticPriv);
        var m1 = await ReadMessageAsync(inner, NoiseIK.Message1Length(Message1PayloadHeader), ct).ConfigureAwait(false);
        return ReadMessage1(inner, m1, localStaticPriv, seams);
    }

    /// <summary>Server side when the caller already read the connection's first <c>[4-byte BE len][message]</c> frame
    /// itself (<paramref name="m1"/> = the message without its length prefix): authenticate it as m1, exactly like
    /// <see cref="AcceptAsync(Stream, byte[], CancellationToken)"/>. Throws <see cref="CryptographicFailure"/> on a
    /// message that is not a valid m1 for this server key.</summary>
    public static Incoming Accept(Stream inner, byte[] m1, byte[] localStaticPriv)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(m1);
        ArgumentNullException.ThrowIfNull(localStaticPriv);
        if (m1.Length < NoiseIK.Message1Length(Message1PayloadHeader) || m1.Length > NoiseIK.MaxMessageLength)
        {
            throw new CryptographicFailure($"session handshake: bad message length {m1.Length}");
        }

        return ReadMessage1(inner, m1, localStaticPriv, HandshakeSeams.Default);
    }

    private static Incoming ReadMessage1(Stream inner, byte[] m1, byte[] localStaticPriv, HandshakeSeams seams)
    {
        var ik = new NoiseIK.Responder(localStaticPriv, Prologue, Elligator2Codec.Instance, seams.Ephemeral);
        var (remoteStatic, plain) = ik.ReadMessage1(m1);
        var (timestamp, payload) = ParseMessage1Payload(plain);
        return new Incoming(inner, ik, remoteStatic, timestamp, payload, seams);
    }

    /// <summary>Responder state between m1 and m2: m1 is authenticated (the peer holds the private key of
    /// <see cref="RemoteStaticPub"/>) but proves nothing about freshness or authorisation — that is the caller's call.
    /// Single use: either <see cref="CompleteAsync"/> or <see cref="Abort"/>.</summary>
    public sealed class Incoming
    {
        private readonly Stream _inner;
        private readonly NoiseIK.Responder _ik;
        private readonly HandshakeSeams _seams;
        private int _used;

        internal Incoming(Stream inner, NoiseIK.Responder ik, byte[] remoteStaticPub, byte[] timestamp, byte[] payload,
            HandshakeSeams seams)
        {
            _inner = inner;
            _ik = ik;
            _seams = seams;
            RemoteStaticPub = remoteStaticPub;
            Timestamp = timestamp;
            Payload = payload;
        }

        /// <summary>The client's static public key, authenticated by m1.</summary>
        public byte[] RemoteStaticPub { get; }

        /// <summary>The 12-byte TAI64N stamp from m1 (replay check: accept only if newer than the last accepted one).</summary>
        public byte[] Timestamp { get; }

        /// <summary>The m1 payload (the Register JSON).</summary>
        public byte[] Payload { get; }

        /// <summary>Send m2 carrying <paramref name="payload"/> (the Registered JSON) and return the established session.</summary>
        public Task<ControlSession> CompleteAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
            => CompleteAsync(payload, established: null, ct);

        /// <inheritdoc cref="CompleteAsync(ReadOnlyMemory{byte}, CancellationToken)"/>
        /// <param name="established">Invoked with the session after its keys exist but BEFORE m2 is written — the server
        /// installs the session's datagram keys there, so a client that sends its first UDP datagram the instant m2 lands
        /// is never dropped for a session the server has not bound yet.</param>
        public async Task<ControlSession> CompleteAsync(ReadOnlyMemory<byte> payload, Action<ControlSession>? established, CancellationToken ct)
        {
            Claim();
            var m2 = _ik.WriteMessage2(BuildMessage2Payload(payload.Span, _seams.Pad()));
            var hash = _ik.HandshakeHash;
            var keys = SessionKeys.FromHandshake(_ik);
            var session = new ControlSession(_inner, keys, isInitiator: false, (byte[])RemoteStaticPub.Clone(), hash);
            established?.Invoke(session);
            await WriteMessageAsync(_inner, m2, ct).ConfigureAwait(false);
            return session;
        }

        /// <summary>Refuse the client: close the inner stream without writing anything.</summary>
        public void Abort()
        {
            Claim();
            _inner.Dispose();
        }

        private void Claim()
        {
            if (Interlocked.Exchange(ref _used, 1) != 0)
            {
                throw new InvalidOperationException("The incoming handshake was already completed or aborted.");
            }
        }
    }

    /// <summary>Test seams for deterministic vectors: a fixed ephemeral, timestamp and padding. Production uses
    /// <see cref="Default"/> (fresh Elligator2 ephemeral, <see cref="Tai64N.Now"/>, random pad 0..64).</summary>
    internal sealed record HandshakeSeams(EphemeralKeyPair? Ephemeral = null, byte[]? Timestamp = null, byte[]? FixedPad = null)
    {
        public static readonly HandshakeSeams Default = new();

        public byte[] Pad() => FixedPad is { } pad
            ? (byte[])pad.Clone()
            : RandomNumberGenerator.GetBytes(RandomNumberGenerator.GetInt32(HandshakeMaxPad + 1));
    }

    /// <summary>m1 payload: TAI64N (12) ‖ padLen (1) ‖ body ‖ pad.</summary>
    internal static byte[] BuildMessage1Payload(ReadOnlySpan<byte> timestamp, ReadOnlySpan<byte> body, ReadOnlySpan<byte> pad)
    {
        if (timestamp.Length != Tai64N.Length)
        {
            throw new ArgumentException("TAI64N stamp must be 12 bytes.", nameof(timestamp));
        }

        RequirePad(pad);
        var plain = new byte[Message1PayloadHeader + body.Length + pad.Length];
        timestamp.CopyTo(plain);
        plain[Tai64N.Length] = (byte)pad.Length;
        body.CopyTo(plain.AsSpan(Message1PayloadHeader));
        pad.CopyTo(plain.AsSpan(Message1PayloadHeader + body.Length));
        return plain;
    }

    /// <summary>Inverse of <see cref="BuildMessage1Payload"/>; throws <see cref="CryptographicFailure"/> when the
    /// layout or the stamp is invalid.</summary>
    internal static (byte[] Timestamp, byte[] Body) ParseMessage1Payload(ReadOnlySpan<byte> plain)
    {
        if (plain.Length < Message1PayloadHeader)
        {
            throw new CryptographicFailure("session m1: payload too short");
        }

        var padLen = plain[Tai64N.Length];
        if (padLen > HandshakeMaxPad || Message1PayloadHeader + padLen > plain.Length)
        {
            throw new CryptographicFailure("session m1: bad padding");
        }

        var timestamp = plain[..Tai64N.Length];
        if (!Tai64N.TryDecode(timestamp, out _))
        {
            throw new CryptographicFailure("session m1: bad TAI64N timestamp");
        }

        return (timestamp.ToArray(), plain[Message1PayloadHeader..^padLen].ToArray());
    }

    /// <summary>m2 payload: padLen (1) ‖ body ‖ pad.</summary>
    internal static byte[] BuildMessage2Payload(ReadOnlySpan<byte> body, ReadOnlySpan<byte> pad)
    {
        RequirePad(pad);
        var plain = new byte[Message2PayloadHeader + body.Length + pad.Length];
        plain[0] = (byte)pad.Length;
        body.CopyTo(plain.AsSpan(Message2PayloadHeader));
        pad.CopyTo(plain.AsSpan(Message2PayloadHeader + body.Length));
        return plain;
    }

    /// <summary>Inverse of <see cref="BuildMessage2Payload"/>; throws <see cref="CryptographicFailure"/> on a bad layout.</summary>
    internal static byte[] ParseMessage2Payload(ReadOnlySpan<byte> plain)
    {
        if (plain.Length < Message2PayloadHeader)
        {
            throw new CryptographicFailure("session m2: payload too short");
        }

        var padLen = plain[0];
        if (padLen > HandshakeMaxPad || Message2PayloadHeader + padLen > plain.Length)
        {
            throw new CryptographicFailure("session m2: bad padding");
        }

        return plain[Message2PayloadHeader..^padLen].ToArray();
    }

    private static void RequirePad(ReadOnlySpan<byte> pad)
    {
        if (pad.Length > HandshakeMaxPad)
        {
            throw new ArgumentException($"Handshake padding is at most {HandshakeMaxPad} bytes.", nameof(pad));
        }
    }

    /// <summary>One handshake message in a single write: [4-byte BE len][message].</summary>
    private static async Task WriteMessageAsync(Stream inner, byte[] message, CancellationToken ct)
    {
        var frame = new byte[LengthPrefix + message.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, message.Length);
        message.CopyTo(frame, LengthPrefix);
        await inner.WriteAsync(frame, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Read [4-byte BE len][message] with minLength ≤ len ≤ the Noise maximum; the length is checked before
    /// the body is read, so garbage cannot make us buffer more than one Noise message.</summary>
    private static async Task<byte[]> ReadMessageAsync(Stream inner, int minLength, CancellationToken ct)
    {
        var header = new byte[LengthPrefix];
        await ReadExactAsync(inner, header, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len < minLength || len > NoiseIK.MaxMessageLength)
        {
            throw new CryptographicFailure($"session handshake: bad message length {len}");
        }

        var message = new byte[len];
        await ReadExactAsync(inner, message, ct).ConfigureAwait(false);
        return message;
    }

    private static async Task ReadExactAsync(Stream inner, byte[] buffer, CancellationToken ct)
    {
        for (var off = 0; off < buffer.Length;)
        {
            var n = await inner.ReadAsync(buffer.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("session handshake: peer closed the connection");
            }

            off += n;
        }
    }

    // ---- rekey (plan per-client-keys) ---------------------------------------------------------

    /// <summary>Client side of a rekey: a fresh IK m1 under the same static keys (same code, prologue and Elligator2
    /// ephemeral as the TCP handshake) with a fresh TAI64N stamp and no body, to send as <see cref="RekeyInit"/>.
    /// <see cref="RekeyInitiator.Complete"/> turns the server's m2 into the new <see cref="SessionKeys"/>.</summary>
    public static RekeyInitiator BeginRekey(byte[] localStaticPriv, byte[] serverStaticPub)
        => BeginRekey(localStaticPriv, serverStaticPub, HandshakeSeams.Default);

    internal static RekeyInitiator BeginRekey(byte[] localStaticPriv, byte[] serverStaticPub, HandshakeSeams seams)
    {
        ArgumentNullException.ThrowIfNull(localStaticPriv);
        ArgumentNullException.ThrowIfNull(serverStaticPub);
        var ik = new NoiseIK.Initiator(localStaticPriv, serverStaticPub, Prologue, Elligator2Codec.Instance, seams.Ephemeral);
        var m1 = ik.WriteMessage1(BuildMessage1Payload(seams.Timestamp ?? Tai64N.Now(), ReadOnlySpan<byte>.Empty, seams.Pad()));
        return new RekeyInitiator(ik, m1);
    }

    /// <summary>Server side of a rekey: authenticate a <see cref="RekeyInit"/>'s m1 exactly like a connection's first m1.
    /// The caller checks <see cref="RekeyResponder.RemoteStaticPub"/> against the session's node key and the stamp against
    /// its replay table before calling <see cref="RekeyResponder.Complete"/>. Throws <see cref="CryptographicFailure"/>
    /// on a malformed or unauthenticated m1.</summary>
    public static RekeyResponder AcceptRekey(byte[] m1, byte[] localStaticPriv)
    {
        ArgumentNullException.ThrowIfNull(m1);
        ArgumentNullException.ThrowIfNull(localStaticPriv);
        if (m1.Length < NoiseIK.Message1Length(Message1PayloadHeader) || m1.Length > NoiseIK.MaxMessageLength)
        {
            throw new CryptographicFailure($"session rekey: bad message length {m1.Length}");
        }

        var ik = new NoiseIK.Responder(localStaticPriv, Prologue, Elligator2Codec.Instance, HandshakeSeams.Default.Ephemeral);
        var (remoteStatic, plain) = ik.ReadMessage1(m1);
        var (timestamp, _) = ParseMessage1Payload(plain);
        return new RekeyResponder(ik, remoteStatic, timestamp);
    }

    /// <summary>A rekey in flight on the client: <see cref="Message1"/> goes out in a <see cref="RekeyInit"/>; the m2 from
    /// the <see cref="RekeyOk"/> completes it. Single use.</summary>
    public sealed class RekeyInitiator
    {
        private readonly NoiseIK.Initiator _ik;

        internal RekeyInitiator(NoiseIK.Initiator ik, byte[] m1)
        {
            _ik = ik;
            Message1 = m1;
        }

        /// <summary>The m1 to send (without a length prefix).</summary>
        public byte[] Message1 { get; }

        /// <summary>Read the server's m2 and derive the new session keys. Throws <see cref="CryptographicFailure"/> on a bad m2.</summary>
        public SessionKeys Complete(byte[] m2)
        {
            ArgumentNullException.ThrowIfNull(m2);
            ParseMessage2Payload(_ik.ReadMessage2(m2));
            return SessionKeys.FromHandshake(_ik);
        }
    }

    /// <summary>A rekey m1 the server authenticated: <see cref="Complete"/> writes nothing itself — it returns the m2 for the
    /// <see cref="RekeyOk"/> and the new keys. Single use.</summary>
    public sealed class RekeyResponder
    {
        private readonly NoiseIK.Responder _ik;

        internal RekeyResponder(NoiseIK.Responder ik, byte[] remoteStaticPub, byte[] timestamp)
        {
            _ik = ik;
            RemoteStaticPub = remoteStaticPub;
            Timestamp = timestamp;
        }

        /// <summary>The static key the m1 proves — a rekey must name the session's own node key.</summary>
        public byte[] RemoteStaticPub { get; }

        /// <summary>The m1's TAI64N stamp — must be newer than the last accepted one for that node.</summary>
        public byte[] Timestamp { get; }

        /// <summary>Build the m2 (padded, no body) and derive the new session keys.</summary>
        public (byte[] Message2, SessionKeys Keys) Complete()
        {
            var m2 = _ik.WriteMessage2(BuildMessage2Payload(ReadOnlySpan<byte>.Empty, HandshakeSeams.Default.Pad()));
            return (m2, SessionKeys.FromHandshake(_ik));
        }
    }

    /// <summary>Switch the tcp send key (rekey): every later write is sealed under <paramref name="key"/> starting at
    /// seq 0. Waits for an in-flight write, so no frame straddles the switch.</summary>
    public async Task SwitchSendKeyAsync(byte[] key, CancellationToken ct)
    {
        var next = SessionCipher.ForControl(key);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var old = _tx;
            _tx = next;
            old.Dispose();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Write one frame under the current tcp send key, then switch to <paramref name="key"/> — atomically w.r.t.
    /// every other writer (one gate hold), so the peer sees exactly this frame as the last one under the old key. The
    /// server sends its <see cref="RekeyOk"/> this way.</summary>
    public async Task WriteThenSwitchSendKeyAsync(ReadOnlyMemory<byte> buffer, byte[] key, CancellationToken ct)
    {
        var next = SessionCipher.ForControl(key);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFrameLockedAsync(buffer, ct).ConfigureAwait(false);
            var old = _tx;
            _tx = next;
            old.Dispose();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Switch the tcp receive key (rekey): the next frame read must be sealed under <paramref name="key"/>
    /// with seq 0. Call from the reading side between frames (not concurrently with a read).</summary>
    public void SwitchReceiveKey(byte[] key)
    {
        var old = _rx;
        _rx = SessionCipher.ForControl(key);
        old.Dispose();
    }

    /// <summary>Arm the next tcp receive key (rekey, server side): frames keep opening under the current key until one
    /// fails it and opens under <paramref name="key"/> (seq 0) — that frame is the peer's first after its switch, and the
    /// armed key becomes current for good (the old one is never tried again). <paramref name="switched"/> runs once, on
    /// that frame, on the reading thread. Call from the reading side between frames.</summary>
    public void ArmReceiveKey(byte[] key, Action? switched = null)
    {
        _rxNext?.Dispose();
        _rxNext = SessionCipher.ForControl(key);
        _rxSwitched = switched;
    }

    // ---- transport stream -----------------------------------------------------------------

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        if (buffer.Length > MaxTransportFrame)
        {
            throw new ArgumentOutOfRangeException(nameof(buffer), $"control frame larger than {MaxTransportFrame} bytes");
        }

        // Seal and write under one gate: the strict receiver needs the wire order to match the seq order.
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteFrameLockedAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Seal <paramref name="buffer"/> under the current send key and write it; the caller holds the write gate.</summary>
    private async Task WriteFrameLockedAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length > MaxTransportFrame)
        {
            throw new ArgumentOutOfRangeException(nameof(buffer), $"control frame larger than {MaxTransportFrame} bytes");
        }

        var box = _tx.Seal(buffer.Span);
        var frame = new byte[LengthPrefix + box.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, box.Length);
        box.CopyTo(frame, LengthPrefix);
        await _inner.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_pos >= _pending.Length)
        {
            var header = new byte[LengthPrefix];
            if (!await ReadFull(header, cancellationToken).ConfigureAwait(false))
            {
                return 0; // clean EOF
            }

            var len = BinaryPrimitives.ReadInt32BigEndian(header);
            if (len < SessionCipher.Overhead || len > MaxSealedFrame)
            {
                throw new InvalidDataException($"bad session frame length {len}");
            }

            var body = new byte[len];
            if (!await ReadFull(body, cancellationToken).ConfigureAwait(false))
            {
                return 0; // peer gone mid-frame
            }

            if (!_rx.TryOpen(body, out var payload))
            {
                if (_rxNext is not { } next || !next.TryOpen(body, out payload))
                {
                    throw new InvalidDataException("session control frame failed authentication or sequence check");
                }

                // The peer's first frame under its rekeyed send key: adopt the armed key for good.
                var old = _rx;
                _rx = next;
                _rxNext = null;
                old.Dispose();
                var switched = _rxSwitched;
                _rxSwitched = null;
                switched?.Invoke();
            }

            _pending = payload; // one sealed write = one whole ControlFraming frame: re-emit verbatim
            _pos = 0;
        }

        var n = Math.Min(buffer.Length, _pending.Length - _pos);
        _pending.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    private async Task<bool> ReadFull(byte[] dst, CancellationToken ct)
    {
        for (var off = 0; off < dst.Length;)
        {
            var n = await _inner.ReadAsync(dst.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            off += n;
        }

        return true;
    }

    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException("use the async path");
    public override int Read(Span<byte> buffer) => throw new NotSupportedException("use the async path");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("use the async path");
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("use the async path");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tx.Dispose();
            _rx.Dispose();
            _rxNext?.Dispose();
            _writeGate.Dispose();
        }

        base.Dispose(disposing);
    }
}
