using System.Text;

namespace IdNet.Core.Crypto;

/// <summary>Send/receive key pair of one plane, from one party's point of view.</summary>
public readonly record struct SessionKeyPair(byte[] Send, byte[] Recv);

/// <summary>The three planes' keys (control TCP, UDP, data-link) from one party's point of view.</summary>
public sealed record SessionSideKeys(SessionKeyPair Tcp, SessionKeyPair Udp, SessionKeyPair Link);

/// <summary>Per-plane, per-direction keys of one client ↔ server session (plan #17 "Session key schedule"):
/// each key is <c>HKDF-SHA256(ikm = k1‖k2, salt = handshakeHash, info = label)</c>, where <c>(k1, k2)</c> is the
/// Noise IK <c>Split()</c> output. <c>k1</c>/<c>k2</c> themselves are never used as traffic keys. c2s = client
/// (initiator) → server (responder); s2c the reverse.</summary>
public sealed class SessionKeys
{
    public const string TcpC2SLabel = "idnet-tcp-c2s";
    public const string TcpS2CLabel = "idnet-tcp-s2c";
    public const string UdpC2SLabel = "idnet-udp-c2s";
    public const string UdpS2CLabel = "idnet-udp-s2c";
    public const string LinkC2SLabel = "idnet-link-c2s";
    public const string LinkS2CLabel = "idnet-link-s2c";

    public byte[] TcpC2S { get; }
    public byte[] TcpS2C { get; }
    public byte[] UdpC2S { get; }
    public byte[] UdpS2C { get; }
    public byte[] LinkC2S { get; }
    public byte[] LinkS2C { get; }

    private SessionKeys(byte[] tcpC2S, byte[] tcpS2C, byte[] udpC2S, byte[] udpS2C, byte[] linkC2S, byte[] linkS2C)
    {
        TcpC2S = tcpC2S;
        TcpS2C = tcpS2C;
        UdpC2S = udpC2S;
        UdpS2C = udpS2C;
        LinkC2S = linkC2S;
        LinkS2C = linkS2C;
    }

    /// <summary>Derive the six session keys from the handshake's <c>Split()</c> output and final handshake hash.</summary>
    public static SessionKeys Derive(ReadOnlySpan<byte> k1, ReadOnlySpan<byte> k2, ReadOnlySpan<byte> handshakeHash)
    {
        if (k1.Length != Crypto.KeyLen || k2.Length != Crypto.KeyLen)
        {
            throw new ArgumentException("Split keys must be 32 bytes each.");
        }

        if (handshakeHash.IsEmpty)
        {
            throw new ArgumentException("Handshake hash must not be empty.", nameof(handshakeHash));
        }

        var ikm = new byte[2 * Crypto.KeyLen];
        k1.CopyTo(ikm);
        k2.CopyTo(ikm.AsSpan(Crypto.KeyLen));
        var salt = handshakeHash.ToArray(); // a local function cannot capture the span parameter
        try
        {
            byte[] Key(string label) => Crypto.Hkdf(ikm, Crypto.KeyLen, salt, Encoding.ASCII.GetBytes(label));
            return new SessionKeys(
                Key(TcpC2SLabel), Key(TcpS2CLabel),
                Key(UdpC2SLabel), Key(UdpS2CLabel),
                Key(LinkC2SLabel), Key(LinkS2CLabel));
        }
        finally
        {
            Array.Clear(ikm);
        }
    }

    /// <summary>Split a completed <see cref="NoiseIK"/> handshake (consumes its one-shot <see cref="NoiseIK.Split"/>)
    /// and derive the session keys. <see cref="NoiseIK.Split"/> returns (send, recv) per role, so the responder's
    /// pair is swapped back to the canonical (k1, k2) here — both sides end up with identical keys.</summary>
    public static SessionKeys FromHandshake(NoiseIK handshake)
    {
        ArgumentNullException.ThrowIfNull(handshake);
        var hash = handshake.HandshakeHash;
        var (send, recv) = handshake.Split();
        try
        {
            return handshake is NoiseIK.Initiator ? Derive(send, recv, hash) : Derive(recv, send, hash);
        }
        finally
        {
            Array.Clear(send);
            Array.Clear(recv);
        }
    }

    /// <summary>Client (initiator) view: send = c2s, receive = s2c.</summary>
    public SessionSideKeys ForInitiator() => new(new(TcpC2S, TcpS2C), new(UdpC2S, UdpS2C), new(LinkC2S, LinkS2C));

    /// <summary>Server (responder) view: send = s2c, receive = c2s.</summary>
    public SessionSideKeys ForResponder() => new(new(TcpS2C, TcpC2S), new(UdpS2C, UdpC2S), new(LinkS2C, LinkC2S));
}
