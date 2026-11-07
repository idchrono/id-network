using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IdNet.Client.Mac;

/// <summary>Byte shaping for the routing-bypass egress (issue #19, spike #2 leg (b)): Ethernet + IPv4 +
/// TCP/UDP/ICMPv4 builders and parsers over raw <see cref="BpfDevice"/> frames — pure except for the
/// next-hop helper, so it is unit-testable without a device, without root, on any host.
/// <para/>
/// Addresses in the parsed/built headers are big-endian <see cref="uint"/>s (the <c>FlowKey</c> form
/// <see cref="MacLocalRelay"/> already uses); Ethernet source/destination MACs are 6-byte spans. Built
/// frames carry DF, TTL 64 and IP id 1 (deterministic like <c>UdpOverIpv4.Build</c>), and are
/// zero-padded to the 60-byte minimum Ethernet frame (the NIC's FCS takes it to 64), exactly as the
/// spike transmitted them.
/// <para/>
/// Checksums use a local one's-complement sum: <see cref="MacLocalRelay"/>'s copy is private, and the
/// small duplication of a dozen lines was accepted over re-opening that class (recorded in the task's
/// Result). The parser trusts header fields for where things start but never past the captured bytes:
/// BPF records carry what <c>caplen</c> captured, and the 60-byte minimum-frame pad is expected —
/// field extraction never reads the frame tail.</summary>
internal static class BpfFraming
{
    internal const int EthernetHeaderLen = 14;
    internal const int MinFrameLen = 60;
    internal const ushort EtherTypeIpv4 = 0x0800;
    private const int IpHeaderLen = 20;
    private const byte IpProtoIcmp = 1;
    private const byte IpProtoTcp = 6;
    private const byte IpProtoUdp = 17;
    private const byte TcpDataOffset20 = 0x50; // data offset 5 (×4 = 20 bytes), no options

    /// <summary>An Ethernet + IPv4 + TCP frame with every checksum filled (the shape of the spike's
    /// <c>BuildTcp</c>). The IPs are big-endian.</summary>
    internal static byte[] BuildTcpFrame(ReadOnlySpan<byte> sourceMac, ReadOnlySpan<byte> destinationMac,
        uint sourceIp, uint destinationIp, ushort sourcePort, ushort destinationPort,
        uint sequence, uint acknowledge, byte flags, ReadOnlySpan<byte> payload = default)
    {
        var segmentLen = 20 + payload.Length;
        var frame = NewFrame(sourceMac, destinationMac, sourceIp, destinationIp, IpProtoTcp, segmentLen, out var at);
        var segment = frame.AsSpan(at, segmentLen);

        WriteU16(segment, 0, sourcePort);
        WriteU16(segment, 2, destinationPort);
        WriteU32(segment, 4, sequence);
        WriteU32(segment, 8, acknowledge);
        segment[12] = TcpDataOffset20;
        segment[13] = flags;
        WriteU16(segment, 14, 65535); // window
        payload.CopyTo(frame.AsSpan(at + 20));

        WriteU16(segment, 18, SegmentChecksum(sourceIp, destinationIp, IpProtoTcp, segment));
        return frame;
    }

    /// <summary>An Ethernet + IPv4 + UDP frame; a UDP checksum that computes to 0 goes out as 0xFFFF
    /// (0 on the wire means "not computed"). The IPs are big-endian.</summary>
    internal static byte[] BuildUdpFrame(ReadOnlySpan<byte> sourceMac, ReadOnlySpan<byte> destinationMac,
        uint sourceIp, uint destinationIp, ushort sourcePort, ushort destinationPort, ReadOnlySpan<byte> payload)
    {
        var segmentLen = 8 + payload.Length;
        var frame = NewFrame(sourceMac, destinationMac, sourceIp, destinationIp, IpProtoUdp, segmentLen, out var at);
        var segment = frame.AsSpan(at, segmentLen);

        WriteU16(segment, 0, sourcePort);
        WriteU16(segment, 2, destinationPort);
        WriteU16(segment, 4, (ushort)segmentLen);
        payload.CopyTo(frame.AsSpan(at + 8));

        WriteU16(segment, 6, SegmentChecksum(sourceIp, destinationIp, IpProtoUdp, segment));
        return frame;
    }

    /// <summary>An Ethernet + IPv4 + ICMPv4 frame — the echo shape the spike pinged with (type, code,
    /// id, sequence, payload; message checksum filled). The IPs are big-endian.</summary>
    internal static byte[] BuildIcmpFrame(ReadOnlySpan<byte> sourceMac, ReadOnlySpan<byte> destinationMac,
        uint sourceIp, uint destinationIp, byte type, byte code, ushort identifier, ushort sequence,
        ReadOnlySpan<byte> payload = default)
    {
        var messageLen = 8 + payload.Length;
        var frame = NewFrame(sourceMac, destinationMac, sourceIp, destinationIp, IpProtoIcmp, messageLen, out var at);
        var message = frame.AsSpan(at, messageLen);

        message[0] = type;
        message[1] = code;
        WriteU16(message, 4, identifier);
        WriteU16(message, 6, sequence);
        payload.CopyTo(frame.AsSpan(at + 8));

        WriteU16(message, 2, Checksum(message));
        return frame;
    }

    /// <summary>A parsed view of one raw Ethernet frame (see <see cref="TryParseFrame"/>). The IPs are
    /// big-endian; <see cref="TransportOffset"/> is where the TCP/UDP/ICMP header starts (the Ethernet +
    /// IPv4 headers in front of it) or −1 when there is no transport view (non-IPv4, a later fragment,
    /// another protocol). The ports are set for TCP/UDP heads, the ICMP fields for any ICMPv4 message
    /// (id/sequence are the echo pair; other types keep whatever words sit at those offsets).</summary>
    internal readonly record struct ParsedFrame(
        ushort EtherType,
        bool IsIpv4,
        byte Protocol,
        uint SourceIp,
        uint DestinationIp,
        bool MoreFragments,
        ushort FragmentOffset,
        int TransportOffset,
        ushort SourcePort,
        ushort DestinationPort,
        byte IcmpType,
        byte IcmpCode,
        ushort IcmpId,
        ushort IcmpSequence);

    /// <summary>Parses one raw Ethernet frame: the ethertype, then for IPv4 the version/IHL sanity,
    /// protocol, addresses and fragment bits, then TCP/UDP ports or the ICMP type/code/id/sequence.
    /// Frames shorter than an Ethernet header, non-IPv4 version nibbles, bad IHLs, total lengths below
    /// the header length and truncated transport headers are rejected (<c>false</c>); a non-IPv4
    /// ethertype parses to <c>IsIpv4 == false</c> so callers can count drops by reason.</summary>
    internal static bool TryParseFrame(ReadOnlySpan<byte> frame, out ParsedFrame parsed)
    {
        parsed = default;
        if (frame.Length < EthernetHeaderLen)
        {
            return false;
        }

        var etherType = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(12, 2));
        if (etherType != EtherTypeIpv4)
        {
            parsed = new ParsedFrame { EtherType = etherType, TransportOffset = -1 }; // ARP and friends: not ours to parse
            return true;
        }

        if (frame.Length < EthernetHeaderLen + IpHeaderLen || (frame[14] >> 4) != 4)
        {
            return false;
        }

        var ihl = (frame[14] & 0x0F) * 4;
        if (ihl < IpHeaderLen || frame.Length < EthernetHeaderLen + ihl)
        {
            return false;
        }

        var totalLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(16, 2));
        if (totalLen < ihl)
        {
            return false; // a total length below the header length cannot be on the wire
        }

        var fragments = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(20, 2));
        var proto = frame[23];
        parsed = new ParsedFrame
        {
            EtherType = etherType,
            IsIpv4 = true,
            Protocol = proto,
            SourceIp = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(26, 4)),
            DestinationIp = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(30, 4)),
            MoreFragments = (fragments & 0x2000) != 0,
            FragmentOffset = (ushort)(fragments & 0x1FFF), // 8-byte units; ≠ 0 ⇒ no transport header here
            TransportOffset = -1,
        };

        if (parsed.FragmentOffset != 0 || frame.Length < EthernetHeaderLen + ihl + 8)
        {
            return true; // a later fragment carries no transport header to parse
        }

        var transport = frame.Slice(EthernetHeaderLen + ihl);
        switch (proto)
        {
            case IpProtoTcp:
                {
                    if (transport.Length < 20 || (transport[12] >> 4) * 4 < 20)
                    {
                        return false; // a truncated TCP header, or a data offset lying below 20
                    }

                    parsed = parsed with
                    {
                        TransportOffset = EthernetHeaderLen + ihl,
                        SourcePort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(0, 2)),
                        DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(2, 2)),
                    };
                    break;
                }

            case IpProtoUdp:
                {
                    parsed = parsed with
                    {
                        TransportOffset = EthernetHeaderLen + ihl,
                        SourcePort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(0, 2)),
                        DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(2, 2)),
                    };
                    break;
                }

            case IpProtoIcmp:
                {
                    parsed = parsed with
                    {
                        TransportOffset = EthernetHeaderLen + ihl,
                        IcmpType = transport[0],
                        IcmpCode = transport[1],
                        IcmpId = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(4, 2)),
                        IcmpSequence = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(6, 2)),
                    };
                    break;
                }

            default:
                {
                    break; // GRE, ESP …: parsed IPv4, no transport view
                }
        }

        return true;
    }

    /// <summary>True when the frame's Ethernet <em>source</em> MAC (bytes 6..12) is
    /// <paramref name="mac"/> — the BPF tap on the WAN sees our own transmitted frames (measured, spike
    /// #2 leg (b)), so this is how the caller recognises and drops its own echoes.</summary>
    internal static bool IsFrom(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> mac) =>
        frame.Length >= 12 && mac.Length == 6 && frame.Slice(6, 6).SequenceEqual(mac);

    /// <summary>A resolved next hop for an egress destination: the WAN interface name (<c>en0</c>) with
    /// its own IPv4 (big-endian) and MAC, and the gateway to stamp as the Ethernet destination
    /// (big-endian) with its MAC from the ARP cache.</summary>
    internal readonly record struct NextHop(
        string Interface,
        uint InterfaceIp,
        byte[] InterfaceMac,
        uint Gateway,
        byte[] GatewayMac);

    /// <summary>How long a cached resolution stays valid — short, because a gateway swap (Wi-Fi roaming,
    /// DHCP renewal) must not black-hole flows for longer than it takes the ARP cache to follow.</summary>
    internal const long NextHopTtlMs = 30_000;

    private const long FailureTtlMs = 2_000; // a failed resolution retries sooner than a valid one expires
    private static readonly ConcurrentDictionary<uint, (NextHop? Hop, long AtMs)> NextHopCache = new();

    /// <summary>Resolves the next hop of a big-endian destination IPv4: gateway and interface from
    /// <c>route -n get -inet &lt;dst&gt;</c>, the gateway's MAC from <c>arp -na &lt;gw&gt;</c>, the
    /// interface's own IPv4 and MAC from <see cref="NetworkInterface"/> (unprivileged). Successes cache
    /// for <see cref="NextHopTtlMs"/>, failures for <see cref="FailureTtlMs"/> (so a per-packet caller
    /// cannot storm <c>route</c>/<c>arp</c> while one is cold). A failure is a warning through
    /// <paramref name="warn"/> — the flow is dropped like any lost datagram. Never throws; the tools
    /// themselves make this untestable off-host (manual check), its two output parsers are pure.</summary>
    internal static bool TryResolveNextHop(uint destination, out NextHop hop,
        Action<string>? warn = null, Func<long>? nowMs = null)
    {
        var now = nowMs is null ? Environment.TickCount64 : nowMs();
        if (NextHopCache.TryGetValue(destination, out var cached))
        {
            var ttl = cached.Hop is null ? FailureTtlMs : NextHopTtlMs;
            if (now - cached.AtMs < ttl)
            {
                hop = cached.Hop ?? default;
                return cached.Hop is not null;
            }
        }

        var resolved = ResolveNextHop(destination, warn);
        NextHopCache[destination] = (resolved, now);
        hop = resolved ?? default;
        return resolved is not null;
    }

    private static NextHop? ResolveNextHop(uint destination, Action<string>? warn)
    {
        var destinationText = FormatIpv4(destination);
        var route = TryCapture("/sbin/route", $"-n get -inet {destinationText}");
        if (route is null || !TryParseRouteOutput(route, out var iface, out var gateway))
        {
            warn?.Invoke($"bpf egress: no route to {destinationText} (route -n get)");
            return null;
        }

        var arp = TryCapture("/usr/sbin/arp", $"-na {FormatIpv4(gateway)}");
        if (arp is null || !TryParseArpEntry(arp, out var gatewayMac))
        {
            warn?.Invoke($"bpf egress: no ARP entry for gateway {FormatIpv4(gateway)} of {destinationText}");
            return null;
        }

        var (interfaceIp, interfaceMac) = LookupInterfaceAddress(iface);
        if (interfaceIp == 0 || interfaceMac.Length != 6)
        {
            warn?.Invoke($"bpf egress: interface {iface} has no IPv4 address and MAC for {destinationText}");
            return null;
        }

        return new NextHop(iface, interfaceIp, interfaceMac, gateway, gatewayMac);
    }

    /// <summary>Parses the <c>gateway:</c> and <c>interface:</c> lines of <c>route -n get -inet</c>
    /// output — both required, the gateway a dotted quad (big-endian). The destination/mask columns are
    /// deliberately ignored: on a summary route they name the network, not the hop.</summary>
    internal static bool TryParseRouteOutput(string output, out string iface, out uint gateway)
    {
        iface = string.Empty;
        gateway = 0;
        var sawGateway = false;
        foreach (var line in output.Split('\n'))
        {
            var at = line.IndexOf(':');
            if (at <= 0)
            {
                continue;
            }

            var key = line.AsSpan(0, at).Trim().ToString();
            var value = line.AsSpan(at + 1).Trim().ToString();
            if (key == "gateway" && TryParseIpv4(value, out gateway))
            {
                sawGateway = true;
            }
            else if (key == "interface" && value.Length > 0)
            {
                iface = value;
            }
        }

        return sawGateway && iface.Length > 0;
    }

    /// <summary>Parses the MAC out of an <c>arp -na &lt;gw&gt;</c> line: the token after <c>at</c>, six
    /// colon-separated hex groups — single-digit groups included (macOS prints <c>1:0:5e:0:2:0</c>);
    /// <c>(incomplete)</c> and cache misses reject.</summary>
    internal static bool TryParseArpEntry(string output, out byte[] mac)
    {
        mac = [];
        foreach (var line in output.Split('\n'))
        {
            var at = line.IndexOf(" at ", StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            var token = line.AsSpan(at + 4);
            var space = token.IndexOf(' ');
            if (space > 0)
            {
                token = token.Slice(0, space);
            }

            var groups = token.ToString().Split(':');
            if (groups.Length != 6)
            {
                continue;
            }

            var bytes = new byte[6];
            for (var i = 0; i < 6; i++)
            {
                if (!byte.TryParse(groups[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                {
                    bytes = [];
                    break;
                }
            }

            if (bytes.Length == 6)
            {
                mac = bytes;
                return true;
            }
        }

        return false;
    }

    /// <summary>The interface's own IPv4 (big-endian) and MAC, unprivileged; <c>(0, [])</c> when there
    /// is no such interface, no IPv4 on it, or no 6-byte MAC (utun/loopback shapes).</summary>
    internal static (uint Ip, byte[] Mac) LookupInterfaceAddress(string iface)
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.Name != iface)
                {
                    continue;
                }

                var mac = ni.GetPhysicalAddress().GetAddressBytes();
                uint ip = 0;
                foreach (var address in ni.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        ip = ToIpv4(address.Address);
                        break;
                    }
                }

                return (ip, mac.Length == 6 ? mac : []);
            }
        }
        catch
        {
            // a resolution failure is a warn + drop, never an exception out of a flow setup
        }

        return (0, []);
    }

    /// <summary>Runs a read-only tool with a timeout and returns its stdout; null on any failure
    /// (missing binary, nonzero exit — how <c>route</c> answers "not in table" — timeout, spawn error).</summary>
    private static string? TryCapture(string file, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch
                {
                    // best effort — the missing exit code rejects it below
                }

                return null;
            }

            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A new Ethernet + IPv4 frame with room for <paramref name="transportLen"/> transport
    /// bytes, zero-padded to <see cref="MinFrameLen"/>; the IP checksum is filled and the transport
    /// header is still zero. <paramref name="transportAt"/> is where it starts.</summary>
    private static byte[] NewFrame(ReadOnlySpan<byte> sourceMac, ReadOnlySpan<byte> destinationMac,
        uint sourceIp, uint destinationIp, byte proto, int transportLen, out int transportAt)
    {
        var totalLen = IpHeaderLen + transportLen;
        var frame = new byte[Math.Max(EthernetHeaderLen + totalLen, MinFrameLen)];
        destinationMac.CopyTo(frame.AsSpan(0, 6));
        sourceMac.CopyTo(frame.AsSpan(6, 6));
        WriteU16(frame, 12, EtherTypeIpv4);

        transportAt = EthernetHeaderLen + IpHeaderLen;
        var header = frame.AsSpan(EthernetHeaderLen, IpHeaderLen);
        header[0] = 0x45; // IPv4, IHL 5
        WriteU16(header, 2, (ushort)totalLen);
        WriteU16(header, 4, 1); // id — deterministic, the builder never randomises
        header[6] = 0x40; // DF, fragment offset 0
        header[8] = 64;   // TTL
        header[9] = proto;
        WriteU32(header, 12, sourceIp);
        WriteU32(header, 16, destinationIp);
        WriteU16(header, 10, Checksum(header));
        return frame;
    }

    /// <summary>The TCP/UDP checksum over the IPv4 pseudo-header plus the segment; 0 becomes 0xFFFF
    /// (UDP: a 0 on the wire means "not computed"; for TCP 0xFFFF is its one's-complement identity).</summary>
    private static ushort SegmentChecksum(uint source, uint destination, byte proto, ReadOnlySpan<byte> segment)
    {
        uint sum = proto + (uint)segment.Length;
        sum += (source >> 16) + (source & 0xFFFF);
        sum += (destination >> 16) + (destination & 0xFFFF);
        var cs = Checksum(segment, sum);
        return cs == 0 ? (ushort)0xFFFF : cs;
    }

    private static ushort Checksum(ReadOnlySpan<byte> data, uint sum = 0)
    {
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            sum += (uint)((data[i] << 8) | data[i + 1]);
        }

        if ((data.Length & 1) != 0)
        {
            sum += (uint)(data[^1] << 8);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    /// <summary>An IPv4 address as the big-endian <see cref="uint"/> the headers carry.</summary>
    internal static uint ToIpv4(IPAddress address) =>
        BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static string FormatIpv4(uint value) =>
        $"{value >> 24 & 0xFF}.{value >> 16 & 0xFF}.{value >> 8 & 0xFF}.{value & 0xFF}";

    private static bool TryParseIpv4(string text, out uint value)
    {
        value = 0;
        var octets = text.Split('.');
        if (octets.Length != 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if (!byte.TryParse(octets[i], out var octet))
            {
                return false;
            }

            value = value << 8 | octet;
        }

        return true;
    }

    private static void WriteU16(Span<byte> b, int at, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.Slice(at, 2), v);
    private static void WriteU32(Span<byte> b, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.Slice(at, 4), v);
}
