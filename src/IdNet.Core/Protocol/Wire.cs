using System.Buffers.Binary;
using System.Net;

namespace IdNet.Core.Protocol;

/// <summary>Data-plane UDP datagram types (shared by nodes and the server/relay).</summary>
public enum UdpType : byte
{
    HsInit = 1,     // Noise message 1 (initiator -> responder)
    HsReply = 2,    // Noise message 2 (responder -> initiator)
    Data = 3,       // encrypted IP packet frame
    // 4 and 5 are reserved (the retired plaintext peer-to-peer Ping/Pong; the data plane is relay-only) — never reuse them: an old peer
    // may still send them, and receivers must keep dropping them as unknown types.
    WhoAmI = 6,    // node -> server: report my observed public endpoint (STUN-like)
    WhoAmIResp = 7, // server -> node: your observed endpoint
}

/// <summary>Wire framing for the UDP data plane. Every datagram carries a fixed envelope so one socket
/// can multiplex many peers and be relayed by the server without new message types:</summary>
public static class Wire
{
    public const uint Magic = 0x4944_4E31; // "IDN1" big-endian

    private const int HeaderLen = 4 + 1 + 16 + 16; // magic | type | srcId | dstId

    /// <summary>Encode a datagram: [magic][type][srcId(16)][dstId(16)][body].</summary>
    public static byte[] Encode(UdpType type, ReadOnlySpan<byte> srcId, ReadOnlySpan<byte> dstId, ReadOnlySpan<byte> body)
    {
        var buf = new byte[HeaderLen + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), Magic);
        buf[4] = (byte)type;
        srcId.CopyTo(buf.AsSpan(5, 16));
        dstId.CopyTo(buf.AsSpan(21, 16));
        body.CopyTo(buf.AsSpan(HeaderLen));
        return buf;
    }

    public readonly record struct Parsed(UdpType Type, byte[] SrcId, byte[] DstId, ReadOnlyMemory<byte> Body);

    /// <summary>Parse and validate a datagram. Returns false on bad magic/length (junk / other protocol)
    /// or an unknown type byte (incl. the retired 4/5 — receivers drop them, see <see cref="UdpType"/>).</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out Parsed parsed)
    {
        parsed = default;
        if (data.Length < HeaderLen)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(data[..4]) != Magic)
        {
            return false;
        }

        if (!Enum.IsDefined((UdpType)data[4]))
        {
            return false; // unknown/retired type byte — never surface a bogus enum value to the switch
        }

        // Body is copied out so callers can reuse the receive buffer.
        parsed = new Parsed((UdpType)data[4], data.Slice(5, 16).ToArray(), data.Slice(21, 16).ToArray(), data[HeaderLen..].ToArray());
        return true;
    }

    /// <summary>Compact endpoint encoding for WhoAmIResp (the node's server-observed public endpoint): [family][addr][port BE u16].</summary>
    public static byte[] EncodeEndpoint(EndPoint ep) => ep switch
    {
        IPEndPoint v4 when v4.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork => Enc((byte)0, v4.Address.GetAddressBytes(), (ushort)v4.Port),
        IPEndPoint v6 => Enc((byte)1, v6.Address.GetAddressBytes(), (ushort)v6.Port),
        _ => throw new ArgumentException("unsupported endpoint"),
    };

    private static byte[] Enc(byte family, byte[] addr, ushort port)
    {
        var b = new byte[1 + addr.Length + 2];
        b[0] = family;
        Buffer.BlockCopy(addr, 0, b, 1, addr.Length);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1 + addr.Length), port);
        return b;
    }

    public static IPEndPoint? DecodeEndpoint(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3)
        {
            return null;
        }

        byte family = data[0];
        if (family is not (0 or 1))
        {
            return null; // only 0 = v4 and 1 = v6 are defined (see EncodeEndpoint); anything else is malformed
        }

        int addrLen = family == 0 ? 4 : 16;
        if (data.Length < 1 + addrLen + 2)
        {
            return null;
        }

        var ip = new IPAddress(data.Slice(1, addrLen).ToArray());
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(1 + addrLen));
        return new IPEndPoint(ip, port);
    }
}
