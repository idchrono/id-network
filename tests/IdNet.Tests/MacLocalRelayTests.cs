using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using IdNet.Client.Mac;
using IdNet.Core.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace IdNet.Tests;

/// <summary>The macOS "this device" relay (plan macos-app-groups, phase 2 step 11) off-macOS, on loopback: <c>Handle</c>'s packet
/// classification, and the TCP leg end to end — a synthetic SYN seeded through <c>Handle</c> records the destination, a client
/// bound to the SYN's source port connects to the relay listener (standing in for pf's <c>rdr</c>), and the relay splices it to a
/// loopback echo server through an injected plain-socket factory (no <c>IP_BOUND_IF</c> off macOS). A "reset" is asserted as a
/// <see cref="SocketError.ConnectionReset"/> on receive — a 0-byte read (FIN) fails the assertion. The ICMP leg is covered by its
/// pure reply builder / parser everywhere and end to end only where ICMP datagram sockets exist (macOS, permitted Linux).</summary>
public sealed class MacLocalRelayTests
{
    private static readonly TimeSpan Io = TimeSpan.FromSeconds(15); // generous: a refused loopback connect takes ~2 s on Windows
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private const byte Syn = 0x02;
    private const byte Ack = 0x10;

    private readonly ITestOutputHelper _output;
    private long _nowMs = 1_000_000;

    public MacLocalRelayTests(ITestOutputHelper output) => _output = output;

    /// <summary>A relay over plain loopback sockets (UDP ones bound to <c>127.0.0.1:0</c>) on the test clock; synthesized UDP /
    /// ICMP replies go to <paramref name="replies"/> (default: discarded), warnings to <paramref name="diag"/> (default:
    /// discarded). The ICMP socket is a loopback UDP stand-in (its sends fail and are swallowed), so ICMP classification is the
    /// same on every host — unless <paramref name="realIcmp"/> asks for a real <c>SOCK_DGRAM</c> / <c>IPPROTO_ICMP</c> one.</summary>
    private MacLocalRelay NewRelay(Channel<byte[]>? replies = null, ConcurrentQueue<Socket>? udpSockets = null,
        Action<string>? diag = null, bool realIcmp = false) =>
        new((type, protocol) =>
            {
                if (protocol == ProtocolType.Icmp && !realIcmp)
                {
                    protocol = ProtocolType.Udp;
                }

                var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
                if (type == SocketType.Dgram && protocol == ProtocolType.Udp)
                {
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    udpSockets?.Enqueue(socket);
                }

                return socket;
            },
            packet => replies?.Writer.TryWrite(packet),
            () => Interlocked.Read(ref _nowMs),
            diag ?? (_ => { }));

    // ---- Handle --------------------------------------------------------------------------------------------

    [Fact]
    public void Handle_Answers_WriteBack_For_Tcp_And_Consumed_For_Udp_And_Icmp_Echo()
    {
        using var relay = NewRelay();

        Assert.Equal(RelayAction.WriteBack, relay.Handle(TcpPacket(Overlay, 50_000, IPAddress.Parse("93.184.216.34"), 443, Syn)));
        Assert.Equal(RelayAction.WriteBack, relay.Handle(TcpPacket(Overlay, 50_000, IPAddress.Parse("93.184.216.34"), 443, Ack)));
        Assert.Equal(RelayAction.WriteBack, relay.Handle(TcpPacket(Overlay, 50_000, IPAddress.Parse("93.184.216.34"), 443, Syn | Ack)));
        Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, 50_001, ClosedPort(), [1, 2, 3])));
        Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpProbe.BuildEchoRequest(Overlay)));
    }

    [Fact]
    public void Handle_Drops_Malformed_And_Short_Input_Without_Throwing()
    {
        using var relay = NewRelay();
        var tcp = TcpPacket(Overlay, 50_000, IPAddress.Parse("93.184.216.34"), 443, Syn);

        Assert.Equal(RelayAction.Dropped, relay.Handle([]));
        Assert.Equal(RelayAction.Dropped, relay.Handle(tcp.AsSpan(0, 19)));            // shorter than an IPv4 header
        Assert.Equal(RelayAction.Dropped, relay.Handle(tcp.AsSpan(0, 30)));            // TCP header cut short
        Assert.Equal(RelayAction.Dropped, relay.Handle(With(tcp, 0, 0x65)));           // IPv6 version nibble
        Assert.Equal(RelayAction.Dropped, relay.Handle(With(tcp, 0, 0x44)));           // IHL below the minimum
        Assert.Equal(RelayAction.Dropped, relay.Handle(With(tcp, 0, 0x4F)));           // IHL past the end of the packet
        Assert.Equal(6, relay.DroppedMalformed);

        var random = new Random(1234);
        for (var i = 0; i < 2_000; i++)
        {
            var junk = new byte[random.Next(0, 80)];
            random.NextBytes(junk);
            var action = relay.Handle(junk); // must not throw, whatever the bytes
            Assert.True(Enum.IsDefined(action));
        }
    }

    [Fact]
    public void Handle_Answers_Dropped_After_Dispose()
    {
        var relay = NewRelay();
        relay.Dispose();

        Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, IPAddress.Parse("93.184.216.34"), 443, Syn)));
    }

    // ---- the TCP relay -------------------------------------------------------------------------------------

    [Fact]
    public async Task Seeded_Syn_Relays_To_The_Original_Destination_And_Back()
    {
        using var echo = new EchoServer();
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        Assert.Equal(RelayAction.WriteBack, relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, echo.Port, Syn)));

        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));
        await client.SendAsync(Encoding.ASCII.GetBytes("hello"), SocketFlags.None);

        Assert.Equal("hello", await ReadExactly(client, 5));
    }

    [Fact]
    public async Task Half_Close_Propagates_Both_Ways()
    {
        using var echo = new EchoServer();
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, echo.Port, Syn));
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));

        await client.SendAsync(Encoding.ASCII.GetBytes("ping"), SocketFlags.None);
        client.Shutdown(SocketShutdown.Send); // our FIN must reach the echo server as EOF ...

        await echo.SawEof.Task.WaitAsync(Io);
        // ... while its direction stays open: "bye" is sent only AFTER that EOF, then its own FIN ends our read
        Assert.Equal("pingbye", await ReadToEnd(client));
    }

    [Fact]
    public async Task Last_Syn_For_A_Source_Port_Wins()
    {
        using var echo = new EchoServer();
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, ClosedPort(), Syn));
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, echo.Port, Syn));

        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));
        await client.SendAsync(Encoding.ASCII.GetBytes("again"), SocketFlags.None);

        Assert.Equal("again", await ReadExactly(client, 5));
    }

    [Fact]
    public async Task No_Pending_Entry_Resets_The_Client()
    {
        using var echo = new EchoServer();
        using var relay = NewRelay();
        using var client = BoundClient(out _);
        relay.Handle(TcpPacket(Overlay, 1, IPAddress.Loopback, echo.Port, Syn)); // a different source port: not ours

        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));

        await AssertReset(client);
        Assert.Equal(0, echo.Accepted);
    }

    [Fact]
    public async Task Upstream_Refused_Resets_The_Client()
    {
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, ClosedPort(), Syn));

        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));

        await AssertReset(client);
    }

    [Fact]
    public async Task Entry_Older_Than_30_Seconds_Is_Not_Claimed()
    {
        using var echo = new EchoServer();
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, echo.Port, Syn));
        Interlocked.Add(ref _nowMs, MacLocalRelay.PendingTtlMs + 1);

        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));

        await AssertReset(client);
        Assert.Equal(0, echo.Accepted);
    }

    [Fact]
    public async Task Upstream_Reset_Resets_The_Client()
    {
        using var echo = new EchoServer(resetOnData: true);
        using var relay = NewRelay();
        using var client = BoundClient(out var clientPort);
        relay.Handle(TcpPacket(Overlay, clientPort, IPAddress.Loopback, echo.Port, Syn));
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, relay.Port));

        await client.SendAsync(Encoding.ASCII.GetBytes("x"), SocketFlags.None);

        await AssertReset(client);
    }

    [Fact]
    public async Task Dispose_Closes_The_Listener()
    {
        var relay = NewRelay();
        var port = relay.Port;
        relay.Dispose();

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port)).WaitAsync(Io));
    }

    // ---- the UDP relay -------------------------------------------------------------------------------------

    [Fact]
    public async Task Udp_One_Source_Port_Reaches_Two_Servers_And_Gets_Synthesized_Replies()
    {
        var replies = Channel.CreateUnbounded<byte[]>();
        using var a = new UdpEchoServer();
        using var b = new UdpEchoServer();
        using var relay = NewRelay(replies);
        const int appPort = 40_000;

        Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, appPort, a.Port, "to-a"u8.ToArray())));
        Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, appPort, b.Port, "to-b!"u8.ToArray())));

        var byServer = new Dictionary<int, string>();
        for (var i = 0; i < 2; i++)
        {
            var (serverPort, payload) = AssertSynthesizedReply(await NextReply(replies), appPort);
            byServer[serverPort] = payload;
        }

        Assert.Equal("to-a", byServer[a.Port]);
        Assert.Equal("to-b!", byServer[b.Port]); // odd length: the checksum's zero pad byte
        Assert.Equal(1, relay.UdpSessionCount); // endpoint-independent: one upstream socket for both destinations ...
        Assert.Equal(await a.FirstSender.Task.WaitAsync(Io), await b.FirstSender.Task.WaitAsync(Io)); // ... seen from one port
    }

    [Fact]
    public async Task Udp_Session_Idles_Out_After_Two_Minutes()
    {
        var replies = Channel.CreateUnbounded<byte[]>();
        var made = new ConcurrentQueue<Socket>();
        using var echo = new UdpEchoServer();
        using var relay = NewRelay(replies, made);
        relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, 40_001, echo.Port, "x"u8.ToArray()));
        await NextReply(replies);

        Interlocked.Add(ref _nowMs, MacLocalRelay.UdpIdleMs);
        relay.SweepUdp();
        Assert.True(relay.HasUdpSession(40_001)); // exactly at the TTL: kept

        Interlocked.Add(ref _nowMs, 1);
        relay.SweepUdp();
        Assert.Equal(0, relay.UdpSessionCount);
        Assert.True(made.TryPeek(out var closed));
        Assert.Throws<ObjectDisposedException>(() => closed.Available); // its socket is closed

        relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, 40_001, echo.Port, "y"u8.ToArray()));
        Assert.Equal((echo.Port, "y"), AssertSynthesizedReply(await NextReply(replies), 40_001)); // a fresh session works
        Assert.Equal(2, made.Count);
    }

    [Fact]
    public void Udp_Cap_Evicts_The_Least_Recently_Used_Session()
    {
        var made = new ConcurrentQueue<Socket>();
        using var sink = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); // never reads
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sinkPort = ((IPEndPoint)sink.LocalEndPoint!).Port;
        using var relay = NewRelay(udpSockets: made);
        const int firstPort = 10_000;

        for (var i = 0; i < MacLocalRelay.UdpSessionCap; i++)
        {
            Interlocked.Increment(ref _nowMs);
            Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, firstPort + i, sinkPort, [0])));
        }

        Interlocked.Increment(ref _nowMs);
        relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, firstPort, sinkPort, [0])); // the oldest is used again
        Interlocked.Increment(ref _nowMs);
        relay.Handle(UdpOverIpv4.Build(Overlay, IPAddress.Loopback, firstPort + MacLocalRelay.UdpSessionCap, sinkPort, [0]));

        Assert.Equal(MacLocalRelay.UdpSessionCap, relay.UdpSessionCount);
        Assert.True(relay.HasUdpSession(firstPort));
        Assert.False(relay.HasUdpSession(firstPort + 1)); // the least recently used went
        Assert.True(relay.HasUdpSession(firstPort + MacLocalRelay.UdpSessionCap));
        Assert.Throws<ObjectDisposedException>(() => made.ElementAt(1).Available);
    }

    [Fact]
    public void Fragmented_Udp_Is_Dropped()
    {
        using var relay = NewRelay();
        var moreFragments = UdpOverIpv4.Build(Overlay, IPAddress.Loopback, 40_002, 53, [1, 2, 3]);
        moreFragments[6] = 0x20; // MF, offset 0
        var laterFragment = UdpOverIpv4.Build(Overlay, IPAddress.Loopback, 40_002, 53, [1, 2, 3]);
        laterFragment[6] = 0x00;
        laterFragment[7] = 0x10; // offset 16 × 8 bytes

        Assert.Equal(RelayAction.Dropped, relay.Handle(moreFragments));
        Assert.Equal(RelayAction.Dropped, relay.Handle(laterFragment));
        Assert.Equal(0, relay.UdpSessionCount);
        Assert.Equal(2, relay.DroppedFragments);
    }

    // ---- the ICMP echo relay and drop accounting -----------------------------------------------------------

    [Fact]
    public void Echo_Reply_Builder_Keeps_Id_And_Seq_Swaps_Addresses_And_Checksums_Verify()
    {
        var remote = IPAddress.Parse("93.184.216.34");
        var request = IcmpPacket(Overlay, remote, type: 8, id: 0xBEEF, seq: 0x0102, "abcde"u8.ToArray()); // odd length

        var reply = MacLocalRelay.BuildEchoReply(U32(new IPAddress(request.AsSpan(16, 4))), U32(new IPAddress(request.AsSpan(12, 4))),
            0xBEEF, 0x0102, request.AsSpan(28));

        Assert.Equal(request.Length, reply.Length);
        Assert.Equal(0x45, reply[0]);
        Assert.Equal(1, reply[9]);
        Assert.Equal(reply.Length, (reply[2] << 8) | reply[3]);
        Assert.Equal(0xFFFFu, OnesSum(reply.AsSpan(0, 20), 0)); // IPv4 header checksum
        Assert.Equal(remote, new IPAddress(reply.AsSpan(12, 4)));  // swapped: from the remote ...
        Assert.Equal(Overlay, new IPAddress(reply.AsSpan(16, 4))); // ... to the overlay source of the request
        Assert.Equal(0, reply[20]); // echo reply
        Assert.Equal(0, reply[21]);
        Assert.Equal(0xBEEF, (reply[24] << 8) | reply[25]);
        Assert.Equal(0x0102, (reply[26] << 8) | reply[27]);
        Assert.Equal("abcde", Encoding.ASCII.GetString(reply, 28, reply.Length - 28));
        Assert.Equal(0xFFFFu, OnesSum(reply.AsSpan(20), 0)); // ICMP checksum over header + data
    }

    [Fact]
    public void Echo_Reply_Parser_Takes_Both_Socket_Forms_And_Rejects_Everything_Else()
    {
        var withHeader = IcmpPacket(IPAddress.Parse("93.184.216.34"), Overlay, type: 0, id: 0x1234, seq: 9, "data"u8.ToArray());
        var bare = withHeader.AsSpan(20).ToArray(); // what a Linux ping socket returns; macOS keeps the IPv4 header

        Assert.True(MacLocalRelay.TryParseEchoReply(bare, out var id, out var seq, out var dataAt));
        Assert.Equal((0x1234, 9, 8), ((int)id, (int)seq, dataAt));
        Assert.True(MacLocalRelay.TryParseEchoReply(withHeader, out id, out seq, out dataAt));
        Assert.Equal((0x1234, 9, 28), ((int)id, (int)seq, dataAt));

        Assert.False(MacLocalRelay.TryParseEchoReply([], out _, out _, out _));
        Assert.False(MacLocalRelay.TryParseEchoReply(bare.AsSpan(0, 7), out _, out _, out _));       // short ICMP header
        Assert.False(MacLocalRelay.TryParseEchoReply(withHeader.AsSpan(0, 27), out _, out _, out _)); // short after the IP header
        Assert.False(MacLocalRelay.TryParseEchoReply(With(bare, 0, 8), out _, out _, out _));         // an echo request
        Assert.False(MacLocalRelay.TryParseEchoReply(With(bare, 0, 3), out _, out _, out _));         // destination unreachable
        Assert.False(MacLocalRelay.TryParseEchoReply(With(bare, 1, 1), out _, out _, out _));         // a non-zero code
        Assert.False(MacLocalRelay.TryParseEchoReply(With(withHeader, 9, 17), out _, out _, out _));  // not ICMP
        Assert.False(MacLocalRelay.TryParseEchoReply(With(withHeader, 0, 0x44), out _, out _, out _)); // IHL below the minimum
    }

    [Fact]
    public void Icmp_Echo_Goes_Out_One_Datagram_Icmp_Socket_Per_Relay()
    {
        var asked = new ConcurrentQueue<(SocketType, ProtocolType)>();
        using var relay = new MacLocalRelay((type, protocol) =>
            {
                asked.Enqueue((type, protocol));
                var standIn = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); // sends fail, swallowed
                standIn.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                return standIn;
            },
            _ => { },
            () => Interlocked.Read(ref _nowMs),
            _ => { });
        var remote = IPAddress.Parse("93.184.216.34");

        Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpPacket(Overlay, remote, type: 8, id: 1, seq: 1, [1, 2])));
        Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpPacket(Overlay, remote, type: 8, id: 1, seq: 2, [1, 2])));

        Assert.Equal((SocketType.Dgram, ProtocolType.Icmp), Assert.Single(asked)); // one socket, made on first use
        var truncated = IcmpPacket(Overlay, remote, type: 8, id: 1, seq: 3, []);
        Assert.Equal(RelayAction.Dropped, relay.Handle(truncated.AsSpan(0, 27))); // ICMP header cut short
        Assert.Equal(1, relay.DroppedMalformed);
    }

    [Fact]
    public void Gre_Icmp_Timestamp_And_Fragment_Are_Dropped_Counted_And_Warned_Once_A_Minute()
    {
        var warnings = new ConcurrentQueue<string>();
        using var relay = NewRelay(diag: warnings.Enqueue);
        var remote = IPAddress.Parse("93.184.216.34");
        var gre = With(TcpPacket(Overlay, 50_000, remote, 443, Syn), 9, 47);
        var timestamp = IcmpPacket(Overlay, remote, type: 13, id: 1, seq: 1, new byte[12]);
        var fragment = With(IcmpPacket(Overlay, remote, type: 8, id: 1, seq: 1, [1, 2, 3]), 6, 0x20); // MF set

        Assert.Equal(RelayAction.Dropped, relay.Handle(gre));
        Assert.Equal(RelayAction.Dropped, relay.Handle(timestamp));
        Assert.Equal(RelayAction.Dropped, relay.Handle(fragment));

        Assert.Equal((1L, 1L, 1L, 0L), (relay.DroppedProtocol, relay.DroppedIcmpType, relay.DroppedFragments, relay.DroppedMalformed));
        var first = Assert.Single(warnings); // three drops within the same minute: one warning
        Assert.Contains("IP protocol 47", first);

        Interlocked.Add(ref _nowMs, 59_999);
        relay.Handle(gre);
        Assert.Single(warnings); // still within the minute

        Interlocked.Add(ref _nowMs, 1);
        relay.Handle(timestamp);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("ICMP message of type 13", warnings.Last());
        Assert.Contains("other protocols 2, ICMP types 2", warnings.Last());
        Assert.Equal((2L, 2L), (relay.DroppedProtocol, relay.DroppedIcmpType));
    }

    /// <summary>The ICMP leg end to end through a real <c>SOCK_DGRAM</c> / <c>IPPROTO_ICMP</c> socket, pinging 127.0.0.1. Runs
    /// on macOS, and on Linux when <c>net.ipv4.ping_group_range</c> admits the test's group (there the kernel rewrites the id:
    /// the (remote, seq) fallback must restore it). Returns early — skipped — where no such socket can be made: Windows has no
    /// ICMP datagram sockets (ProtocolNotSupported), a Linux host outside ping_group_range gets EACCES. xunit 2 has no runtime
    /// skip; the reason is in the test output.</summary>
    [Fact]
    public async Task Icmp_Echo_To_Loopback_Comes_Back_With_The_Original_Id_And_Seq()
    {
        try
        {
            new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Icmp).Dispose();
        }
        catch (SocketException ex)
        {
            _output.WriteLine($"skipped: no ICMP datagram sockets on this host ({ex.SocketErrorCode})");
            return;
        }

        var replies = Channel.CreateUnbounded<byte[]>();
        using var relay = NewRelay(replies, realIcmp: true);

        Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpPacket(Overlay, IPAddress.Loopback, type: 8, id: 0x4242, seq: 7, "ping!"u8.ToArray())));

        var reply = await NextReply(replies);
        Assert.Equal(0xFFFFu, OnesSum(reply.AsSpan(0, 20), 0));
        Assert.Equal(IPAddress.Loopback, new IPAddress(reply.AsSpan(12, 4)));
        Assert.Equal(Overlay, new IPAddress(reply.AsSpan(16, 4)));
        Assert.Equal((0, 0x4242, 7), ((int)reply[20], (reply[24] << 8) | reply[25], (reply[26] << 8) | reply[27]));
        Assert.Equal("ping!", Encoding.ASCII.GetString(reply, 28, reply.Length - 28));
        Assert.Equal(0xFFFFu, OnesSum(reply.AsSpan(20), 0));
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static async Task<byte[]> NextReply(Channel<byte[]> replies)
    {
        using var cts = new CancellationTokenSource(Io);
        return await replies.Reader.ReadAsync(cts.Token);
    }

    /// <summary>Checks a synthesized reply — IPv4/UDP, no options, valid header and UDP checksums (the UDP one non-zero), from
    /// a loopback server to the overlay IP and <paramref name="appPort"/> — and returns the server port and the payload.</summary>
    private static (int ServerPort, string Payload) AssertSynthesizedReply(byte[] p, int appPort)
    {
        Assert.True(p.Length >= 28, $"{p.Length}-byte reply");
        Assert.Equal(0x45, p[0]);
        Assert.Equal(17, p[9]);
        Assert.Equal(p.Length, (p[2] << 8) | p[3]);
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(0, 20), 0)); // IPv4 header checksum
        Assert.Equal(IPAddress.Loopback, new IPAddress(p.AsSpan(12, 4)));
        Assert.Equal(Overlay, new IPAddress(p.AsSpan(16, 4)));
        Assert.Equal(appPort, (p[22] << 8) | p[23]);
        Assert.Equal(p.Length - 20, (p[24] << 8) | p[25]);
        Assert.NotEqual(0, (p[26] << 8) | p[27]); // 0 would mean "no checksum"
        var pseudo = OnesSum(p.AsSpan(12, 8), 17u + (uint)(p.Length - 20));
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(20), pseudo)); // UDP checksum over pseudo-header + header + payload
        return ((p[20] << 8) | p[21], Encoding.ASCII.GetString(p, 28, p.Length - 28));
    }

    /// <summary>The folded 16-bit ones'-complement sum of <paramref name="data"/> (zero-padded to even) on top of
    /// <paramref name="sum"/>; a span that includes a valid checksum sums to 0xFFFF.</summary>
    private static uint OnesSum(ReadOnlySpan<byte> data, uint sum)
    {
        for (var i = 0; i < data.Length; i += 2)
        {
            sum += (uint)(data[i] << 8) + (i + 1 < data.Length ? data[i + 1] : 0u);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return sum;
    }

    /// <summary>A 40-byte IPv4 + TCP packet (no options; checksums are not looked at by the relay).</summary>
    internal static byte[] TcpPacket(IPAddress src, int srcPort, IPAddress dst, int dstPort, byte flags)
    {
        var p = new byte[40];
        p[0] = 0x45;
        p[3] = 40;
        p[8] = 64;
        p[9] = 6;
        src.GetAddressBytes().CopyTo(p, 12);
        dst.GetAddressBytes().CopyTo(p, 16);
        p[20] = (byte)(srcPort >> 8);
        p[21] = (byte)srcPort;
        p[22] = (byte)(dstPort >> 8);
        p[23] = (byte)dstPort;
        p[32] = 0x50; // data offset 5 words
        p[33] = flags;
        return p;
    }

    /// <summary>An IPv4 ICMP message (no options) with id / seq / data and valid header and ICMP checksums.</summary>
    private static byte[] IcmpPacket(IPAddress src, IPAddress dst, byte type, ushort id, ushort seq, byte[] data)
    {
        var p = new byte[28 + data.Length];
        p[0] = 0x45;
        p[2] = (byte)(p.Length >> 8);
        p[3] = (byte)p.Length;
        p[8] = 64;
        p[9] = 1;
        src.GetAddressBytes().CopyTo(p, 12);
        dst.GetAddressBytes().CopyTo(p, 16);
        var ip = (ushort)~OnesSum(p.AsSpan(0, 20), 0);
        p[10] = (byte)(ip >> 8);
        p[11] = (byte)ip;
        p[20] = type;
        p[24] = (byte)(id >> 8);
        p[25] = (byte)id;
        p[26] = (byte)(seq >> 8);
        p[27] = (byte)seq;
        data.CopyTo(p, 28);
        var icmp = (ushort)~OnesSum(p.AsSpan(20), 0);
        p[22] = (byte)(icmp >> 8);
        p[23] = (byte)icmp;
        return p;
    }

    /// <summary>The big-endian <c>uint</c> form of an IPv4 address (what the relay's builders take).</summary>
    private static uint U32(IPAddress address) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static byte[] With(byte[] packet, int offset, byte value)
    {
        var copy = (byte[])packet.Clone();
        copy[offset] = value;
        return copy;
    }

    /// <summary>A client socket already bound to a loopback port, so the test knows its source port before connecting.</summary>
    private static Socket BoundClient(out int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        return socket;
    }

    /// <summary>A loopback port nothing listens on (bound, then released).</summary>
    private static int ClosedPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task<string> ReadExactly(Socket socket, int count)
    {
        using var cts = new CancellationTokenSource(Io);
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, cts.Token);
            Assert.True(n > 0, $"EOF after {read} of {count} bytes");
            read += n;
        }

        return Encoding.ASCII.GetString(buffer);
    }

    private static async Task<string> ReadToEnd(Socket socket)
    {
        using var cts = new CancellationTokenSource(Io);
        var all = new MemoryStream();
        var buffer = new byte[256];
        while (true)
        {
            var n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            if (n == 0)
            {
                return Encoding.ASCII.GetString(all.ToArray());
            }

            all.Write(buffer, 0, n);
        }
    }

    /// <summary>The peer reset the connection: a receive fails with <see cref="SocketError.ConnectionReset"/>. A graceful EOF
    /// (0-byte read) or a timeout fails the assertion.</summary>
    private static async Task AssertReset(Socket socket)
    {
        using var cts = new CancellationTokenSource(Io);
        var buffer = new byte[64];
        var ex = await Assert.ThrowsAsync<SocketException>(async () =>
        {
            while (true)
            {
                var n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
                Assert.True(n > 0, "graceful EOF (FIN) where a reset (RST) was expected");
            }
        });
        Assert.Equal(SocketError.ConnectionReset, ex.SocketErrorCode);
    }

    /// <summary>A loopback echo server: echoes every read; on EOF sends "bye" and half-closes (or, with
    /// <c>resetOnData</c>, resets the connection on the first read).</summary>
    private sealed class EchoServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly bool _resetOnData;
        private readonly CancellationTokenSource _life = new();
        private int _accepted;

        public EchoServer(bool resetOnData = false)
        {
            _resetOnData = resetOnData;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoop();
        }

        public int Port { get; }

        public int Accepted => Volatile.Read(ref _accepted);

        public TaskCompletionSource SawEof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            _life.Cancel();
            _listener.Stop();
        }

        private async Task AcceptLoop()
        {
            try
            {
                while (true)
                {
                    var socket = await _listener.AcceptSocketAsync(_life.Token);
                    Interlocked.Increment(ref _accepted);
                    _ = Serve(socket);
                }
            }
            catch (Exception) { /* stopped */ }
        }

        private async Task Serve(Socket socket)
        {
            using (socket)
            {
                try
                {
                    var buffer = new byte[1024];
                    while (true)
                    {
                        var n = await socket.ReceiveAsync(buffer, SocketFlags.None, _life.Token);
                        if (n == 0)
                        {
                            SawEof.TrySetResult();
                            await socket.SendAsync(Encoding.ASCII.GetBytes("bye"), SocketFlags.None, _life.Token);
                            socket.Shutdown(SocketShutdown.Send);
                            await socket.ReceiveAsync(buffer, SocketFlags.None, _life.Token); // until the relay closes
                            return;
                        }

                        if (_resetOnData)
                        {
                            socket.LingerState = new LingerOption(true, 0);
                            socket.Close();
                            return;
                        }

                        await socket.SendAsync(buffer.AsMemory(0, n), SocketFlags.None, _life.Token);
                    }
                }
                catch (Exception) { /* connection ended */ }
            }
        }
    }

    /// <summary>A loopback UDP echo server that remembers the first sender.</summary>
    private sealed class UdpEchoServer : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _life = new();

        public UdpEchoServer()
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
            _ = Serve();
        }

        public int Port { get; }

        public TaskCompletionSource<IPEndPoint> FirstSender { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            _life.Cancel();
            _socket.Dispose();
        }

        private async Task Serve()
        {
            try
            {
                var buffer = new byte[2048];
                while (true)
                {
                    var got = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _life.Token);
                    var sender = (IPEndPoint)got.RemoteEndPoint;
                    FirstSender.TrySetResult(sender);
                    await _socket.SendToAsync(buffer.AsMemory(0, got.ReceivedBytes), SocketFlags.None, sender, _life.Token);
                }
            }
            catch (Exception) { /* stopped */ }
        }
    }
}
