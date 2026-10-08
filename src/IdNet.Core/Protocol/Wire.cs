using System.Buffers.Binary;
using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;

namespace IdNet.Core.Protocol;

/// <summary>Data-plane UDP datagram types (shared by nodes and the server/relay).</summary>
public enum UdpType : byte
{
    HsInit = 1,     // Noise message 1 (initiator -> responder)
    HsReply = 2,    // Noise message 2 (responder -> initiator)
    Data = 3,       // encrypted IP packet frame
    Ping = 4,       // liveness / NAT keepalive probe
    Pong = 5,       // reply to Ping (marks an endpoint as directly reachable)
    WhoAmI = 6,     // node -> server: report my observed public endpoint (STUN-like)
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

    public readonly record struct Parsed(UdpType Type, byte[] SrcId, byte[] DstId, ReadOnlyMemory<byte> Body, bool Sealed);

    /// <summary>Dual-mode parse: plain envelope first (constant magic), then a stealth box if one is configured. Receivers
    /// always accept both — every member holds the PSK and can open boxes — so mixed stealth/plain meshes interoperate and
    /// the relay forwards datagrams verbatim without re-encoding. <see cref="Parsed.Sealed"/> tells the caller how the frame
    /// arrived so replies can mirror the peer's mode (a stealth-off peer holds no box and could never open a sealed reply).</summary>
    public static bool TryParseAny(ReadOnlySpan<byte> data, StealthBox? box, out Parsed parsed)
    {
        if (TryParse(data, out parsed))
        {
            return true;
        }

        if (box is not null && box.TryOpen(data, out var inner) && TryParse(inner, out var open))
        {
            parsed = open with { Sealed = true };
            return true;
        }
        return false;
    }

    /// <summary>Parse and validate a datagram. Returns false on bad magic/length (junk / other protocol).</summary>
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

        var type = (UdpType)data[4];
        // Body is copied out so callers can reuse the receive buffer.
        parsed = new Parsed(type, data.Slice(5, 16).ToArray(), data.Slice(21, 16).ToArray(), data[HeaderLen..].ToArray(), false);
        return true;
    }

    /// <summary>Compact endpoint encoding for WhoAmIResp and punch hints: [family][addr][port BE u16].</summary>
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
        int addrLen = family == 0 ? 4 : 16;
        if (data.Length < 1 + addrLen + 2)
        {
            return null;
        }

        var ip = new IPAddress(data.Slice(1, addrLen).ToArray());
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(1 + addrLen));
        return new IPEndPoint(ip, port);
    }

    /// <summary>Encode a list of endpoints (for punch hints) as [count u8][ep...][ep...].</summary>
    public static byte[] EncodeEndpoints(IReadOnlyList<IPEndPoint> eps)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)Math.Min(eps.Count, 255));
        foreach (var ep in eps.Take(255)) { var e = EncodeEndpoint(ep); ms.Write(e); }
        return ms.ToArray();
    }

    public static List<IPEndPoint> DecodeEndpoints(ReadOnlySpan<byte> data)
    {
        var list = new List<IPEndPoint>();
        if (data.Length < 1)
        {
            return list;
        }

        int count = data[0], off = 1;
        for (int i = 0; i < count && off < data.Length; i++)
        {
            byte family = data[off];
            int addrLen = family == 0 ? 4 : 16;
            var ep = DecodeEndpoint(data.Slice(off, 1 + addrLen + 2));
            if (ep is null)
            {
                break;
            }

            list.Add(ep); off += 1 + addrLen + 2;
        }
        return list;
    }
}
