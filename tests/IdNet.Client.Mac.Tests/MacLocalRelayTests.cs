using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using IdNet.Client.Mac;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS "this device" termination relay (issue #19), off-macOS on a fake egress: <c>Handle</c> classifies and
/// terminates with realistic wire bytes, the fake <see cref="IUpstreamEgress"/> records the IPv4 packets the relay puts
/// upstream, and tap frames fed back through it drive the answers — TCP termination through <see cref="LocalTcpFlow"/>'s exact
/// numbers, UDP two-destinations-one-source-port, ICMP id preservation, the drop counters, the sweep. No sockets, no root: the
/// raw BPF device itself (open, ioctls, Wi-Fi frame translation under a live /1 split) is a manual host check, never faked
/// here. AC5 — every packet the relay injects has dst = the overlay address — is guarded by the validating reply sink every
/// scenario drives its packets through.</summary>
public sealed class MacLocalRelayTests
{
    private static readonly TimeSpan Io = TimeSpan.FromSeconds(15);
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private static readonly IPAddress Wan = IPAddress.Parse("192.0.2.55"); // the egress interface address
    private static readonly IPAddress Remote = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress Other = IPAddress.Parse("1.0.0.53");
    private static readonly byte[] ServerMac = [0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff];
    private static readonly byte[] WanMac = [0x02, 0x00, 0x00, 0x00, 0x00, 0x01];
    private const byte Fin = 0x01;
    private const byte Syn = 0x02;
    private const byte Rst = 0x04;
    private const byte Psh = 0x08;
    private const byte Ack = 0x10;

    private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
    private readonly ConcurrentQueue<string> _warnings = [];
    private long _nowMs = 1_000_000;

    /// <summary>A relay over a fresh fake egress (source address <see cref="Wan"/>) on the test clock; every reply sink packet
    /// lands in <see cref="_replies"/> after the AC5 guard (dst = overlay) is asserted right there, warnings are recorded.</summary>
    private (MacLocalRelay Relay, FakeEgress Egress) NewRelay()
    {
        var egress = new FakeEgress(U32(Wan));
        var relay = new MacLocalRelay(egress, Reply, () => Interlocked.Read(ref _nowMs), _warnings.Enqueue);
        return (relay, egress);
    }

    /// <summary>The reply sink: <b>the AC5 guard</b> — every packet the relay injects must have dst = the overlay address.</summary>
    private void Reply(byte[] packet)
    {
        Assert.True(packet.Length >= 20, $"{packet.Length}-byte injected packet");
        Assert.Equal(0x45, packet[0]); // no options, IPv4
        Assert.Equal(U32(Overlay), ReadU32(packet, 16));
        _replies.Writer.TryWrite(packet);
    }

    // ---- TCP termination ------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Syn_Terminates_Locally_And_Opens_An_Upstream_Syn()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            Assert.Equal(RelayAction.Consumed, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 0x11223344)));

            var synAck = ReadReply();
            Assert.Equal(U32(Remote), ReadU32(synAck, 12)); // src = the real server …
            Assert.Equal(6, synAck[9]);
            Assert.Equal(443, ReadU16(synAck, 20));
            Assert.Equal(50_000, ReadU16(synAck, 22));
            Assert.Equal(Syn | Ack, synAck[33]);
            Assert.Equal(0x11223344u + 1, ReadU32(synAck, 28)); // … and the handshake answers the app's own SYN

            var upstream = Assert.Single(egress.SentAll());
            Assert.Equal(0x45, upstream[0]); // a full IPv4 packet — the egress does the Ethernet framing
            Assert.Equal(6, upstream[9]);
            Assert.Equal(U32(Wan), ReadU32(upstream, 12));
            Assert.Equal(U32(Remote), ReadU32(upstream, 16));
            Assert.Equal(443, ReadU16(upstream, 22));
            Assert.Equal(Syn, upstream[33]);
            Assert.InRange(ReadU16(upstream, 20), (ushort)1024, ushort.MaxValue); // the relay-chosen upstream source port
            Assert.Equal(1, relay.TcpFlowCount);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handshake_Completes_On_The_Tap_And_Data_Splices_Both_Ways()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply(); // SYN-ACK
            var localPort = OpenUpstream(egress);

            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack)); // the server's answer arrives on the tap
            Assert.Equal(RelayAction.Consumed, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Ack, seq: 1001)));

            // app → server: the payload leaves through the egress with the relay's source
            Assert.Equal(RelayAction.Consumed,
                relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Psh | Ack, seq: 1001, payload: Encoding.ASCII.GetBytes("GET /"))));
            ReadReply(); // the terminating relay ACKs the app itself
            var outFront = Last(egress);
            Assert.Equal("GET /", Encoding.ASCII.GetString(outFront, outFront.Length - 5, 5));
            Assert.Equal(U32(Wan), ReadU32(outFront, 12));
            Assert.Equal(localPort, ReadU16(outFront, 20));

            // server → app: a tap frame becomes an injection with dst = the overlay
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 6, 1001, Psh | Ack, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK")));
            var down = ReadReply();
            Assert.Equal(443, ReadU16(down, 20));
            Assert.Equal(50_000, ReadU16(down, 22));
            Assert.Equal("HTTP/1.1 200 OK", Encoding.ASCII.GetString(down, 40, 15));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Half_Close_Travels_Both_Ways_And_The_Closed_Flow_Leaves_On_The_Sweep()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            var localPort = OpenUpstream(egress);
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack));

            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Fin | Ack, seq: 1001)); // the app half-closes
            var upFin = Last(egress);
            Assert.Equal(Fin | Ack, upFin[33]);
            Assert.Equal(U32(Remote), ReadU32(upFin, 16));

            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 6, 1002, Fin | Ack)); // the server half-closes back
            var downFin = ReadUntil(p => (p[33] & Fin) != 0);
            Assert.Equal(443, ReadU16(downFin, 20));

            relay.Sweep(); // both legs FINed: the finished flow is simply gone
            Assert.Equal(0, relay.TcpFlowCount);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_Reset_Reaches_The_App_As_A_Reset()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            var localPort = OpenUpstream(egress);
            // a refused connect shows up on the wire as a reset: the app learns it only after "connected" (the documented
            // limitation of termination)
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Rst));
            var down = ReadUntil(p => (p[33] & Rst) != 0);
            Assert.Equal(443, ReadU16(down, 20));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Re_Syn_On_A_Live_Tuple_Resets_And_Replaces_The_Flow()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            var firstPort = OpenUpstream(egress);

            Assert.Equal(RelayAction.Consumed, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 2000))); // last SYN wins
            var synAck = ReadReply();
            Assert.Equal(2001u, ReadU32(synAck, 28)); // the new SYN's numbers, not the old flow's
            Assert.Equal(1, relay.TcpFlowCount);
            var replacement = Last(egress);
            Assert.Equal(Syn, replacement[33]);
            Assert.NotEqual(firstPort, ReadU16(replacement, 20)); // a fresh upstream port: late answers of the old tuple miss
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Flow_Segments_Are_Dropped_Counted_And_Warned_Once_A_Minute()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            // a bare ACK of a never-opened tuple, and a kernel-forged RST (src = overlay) for a dead one
            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Ack)));
            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Rst)));
            Assert.Equal(2L, relay.DroppedUnknownFlow);
            var warning = Assert.Single(_warnings); // the first drop took the slot: the line names every counter as of then
            Assert.Contains("unknown flows 1", warning);

            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Ack)));
            Assert.Equal(3L, relay.DroppedUnknownFlow);
            Assert.Single(_warnings); // one line a minute …
            Interlocked.Add(ref _nowMs, 60_000);
            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Ack)));
            Assert.Equal(2, _warnings.Count); // … and the next minute gets the next line
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Forged_Kernel_Rst_On_A_Live_Flow_Is_Ignored_Not_Counted()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            var localPort = OpenUpstream(egress);
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack));

            // spike #2 leg (c): the kernel forges an RST (src = overlay) whose numbers are of a lost packet, never of ours
            Assert.Equal(RelayAction.Consumed, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Rst, seq: 999999)));
            Assert.Equal(0L, relay.DroppedUnknownFlow);

            // the flow still owns the tuple: data still splices
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Psh | Ack, seq: 1001, payload: [0x0a]));
            Assert.Equal(0x0a, Last(egress)[^1]);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sweep_Resets_Idle_Tcp_Flows()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            OpenUpstream(egress);
            Assert.Equal(1, relay.TcpFlowCount);

            Interlocked.Add(ref _nowMs, LocalTcpFlow.ConnectTimeoutMs + 1); // the upstream never answered
            relay.Sweep();
            Assert.Equal(0, relay.TcpFlowCount);
            var reset = ReadReply(); // the app is reset, not left hanging on a dead connection
            Assert.Equal(Rst, reset[33] & Rst);
            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Ack, seq: 1001)));
            Assert.Equal(1L, relay.DroppedUnknownFlow); // after the sweep the tuple is a stranger again
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tcp_Flow_Cap_Is_Enforced()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            for (var i = 0; i <= MacLocalRelay.TcpFlowCap; i++)
            {
                Assert.Equal(RelayAction.Consumed, relay.Handle(TcpPacket(Overlay, 20_000 + i % 40_000, Remote, 443, Syn, seq: (uint)i)));
            }

            Assert.Equal(MacLocalRelay.TcpFlowCap, relay.TcpFlowCount); // oldest evicted, table bounded
        }
    }

    // ---- UDP -------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Two_Destinations_One_Source_Port_Go_Out_And_Answer_Back()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            var query = Encoding.ASCII.GetBytes("dns-query!");
            Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 40_000, 53, query)));
            Assert.Equal(RelayAction.Consumed, relay.Handle(UdpOverIpv4.Build(Overlay, Other, 40_000, 53, query)));
            Assert.Equal(1, relay.UdpSessionCount); // one session, both destinations

            var outFront = egress.SentAll();
            Assert.Equal(2, outFront.Length);
            for (var d = 0; d < 2; d++)
            {
                Assert.Equal(U32(Wan), ReadU32(outFront[d], 12));                             // the source is rewritten to the egress address …
                Assert.Equal(40_000, ReadU16(outFront[d], 20));                                // … the port stays the app's, so answers demultiplex
                Assert.Equal(d == 0 ? U32(Remote) : U32(Other), ReadU32(outFront[d], 16));
                Assert.Equal(53, ReadU16(outFront[d], 22));
                Assert.True(query.SequenceEqual(outFront[d].AsSpan(28, 10)));
                var pseudo = OnesSum(outFront[d].AsSpan(12, 8), 17u + (uint)(outFront[d].Length - 20));
                Assert.Equal(0xFFFFu, OnesSum(outFront[d].AsSpan(20), pseudo)); // the rewrite kept the UDP checksum honest
            }

            // both answers arrive on the tap and go back to the app's source port
            egress.Tap(BuildUdp(Remote, Wan, 53, 40_000, [1, 2, 3]));
            egress.Tap(BuildUdp(Other, Wan, 53, 40_000, [4, 5, 6]));
            AssertSynthesizedReply(ReadReply(), Remote, 40_000, [1, 2, 3]);
            AssertSynthesizedReply(ReadReply(), Other, 40_000, [4, 5, 6]);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Two_Sessions_To_The_Same_Destination_Stay_Apart()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 40_000, 53, [1]));
            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 40_001, 53, [2]));
            Assert.Equal(2, relay.UdpSessionCount);

            egress.Tap(BuildUdp(Remote, Wan, 53, 40_001, [9])); // answers demultiplex on the local port too
            var reply = ReadReply();
            Assert.Equal(40_001, ReadU16(reply, 22));
            Assert.Equal(9, reply[28]);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Session_Idles_Out_After_Two_Minutes()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 50_001, 53, [1]));
            Assert.True(relay.HasUdpSession(50_001));

            Interlocked.Add(ref _nowMs, 120_000); // exactly the TTL is not "idle for longer than"
            relay.Sweep();
            Assert.True(relay.HasUdpSession(50_001));

            Interlocked.Add(ref _nowMs, 1);
            relay.Sweep();
            Assert.False(relay.HasUdpSession(50_001));

            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 50_001, 53, [1])); // the app keeps using the port: a new session
            Assert.True(relay.HasUdpSession(50_001));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Cap_Evicts_The_Least_Recently_Used_Session()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            for (var port = 40_000; port < 40_000 + MacLocalRelay.UdpSessionCap; port++)
            {
                relay.Handle(UdpOverIpv4.Build(Overlay, Remote, port, 53, [1]));
            }

            Assert.Equal(MacLocalRelay.UdpSessionCap, relay.UdpSessionCount); // at the cap: all still live
            Assert.True(relay.HasUdpSession(40_000));

            Interlocked.Add(ref _nowMs, 1);
            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 50_000, 53, [1]));
            Assert.Equal(MacLocalRelay.UdpSessionCap, relay.UdpSessionCount);
            Assert.False(relay.HasUdpSession(40_000)); // the least recently used one made room
            Assert.True(relay.HasUdpSession(50_000));
        }
    }

    // ---- ICMP ------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Icmp_Echo_Goes_Out_With_The_Apps_Id_And_Comes_Back_With_It()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            var data = Encoding.ASCII.GetBytes(new string('p', 32));
            Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpPacket(Overlay, Remote, 8, 0xBEEF, 7, data)));
            Assert.Equal(RelayAction.Consumed, relay.Handle(IcmpPacket(Overlay, Remote, 8, 0x1234, 8, data)));

            var outFront = egress.SentAll();
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(1, outFront[i][9]);
                Assert.Equal(U32(Wan), ReadU32(outFront[i], 12)); // the source is the egress address …
                Assert.Equal(8, outFront[i][20]);                 // … the request leaves as an echo request …
                ushort id = i == 0 ? (ushort)0xBEEF : (ushort)0x1234;
                Assert.Equal(id, ReadU16(outFront[i], 24));       // … with the APP's id and sequence, by construction
                Assert.Equal((ushort)(7 + i), ReadU16(outFront[i], 26));
                Assert.True(data.SequenceEqual(outFront[i].AsSpan(28, 32)));
                Assert.Equal(0xFFFFu, OnesSum(outFront[i].AsSpan(0, 20), 0)); // the source rewrite kept both checksums valid
                Assert.Equal(0xFFFFu, OnesSum(outFront[i].AsSpan(20), 0));
            }

            // answers come back with the ids the relay itself put on the wire — round-trip exactly
            egress.Tap(BuildIcmp(Remote, Wan, 0, 0x1234, 8, data));
            AssertIcmpReply(ReadReply(), Remote, 0x1234, 8, data);
            egress.Tap(BuildIcmp(Remote, Wan, 0, 0xBEEF, 7, data));
            AssertIcmpReply(ReadReply(), Remote, 0xBEEF, 7, data);

            egress.Tap(BuildIcmp(Remote, Wan, 0, 0xBEEF, 7, data)); // a duplicate has no pending request any more
            Assert.False(_replies.Reader.TryRead(out _));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Non_Echo_Icmp_Other_Protocols_And_Fragments_Are_Dropped_And_Counted()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            Assert.Equal(RelayAction.Dropped, relay.Handle(IcmpPacket(Overlay, Remote, 11, 1, 1, [0x45, 0x50]))); // time exceeded
            Assert.Equal(RelayAction.Dropped, relay.Handle(With(UdpOverIpv4.Build(Overlay, Remote, 40_000, 53, [1]), 6, 0x20))); // fragmented UDP
            Assert.Equal(RelayAction.Dropped, relay.Handle(With(TcpPacket(Overlay, 50_000, Remote, 443, Syn), 6, 0x20))); // and TCP:
            // the write-back era's "later TCP fragments go for kernel reassembly" is gone — a terminating relay reassembles nothing
            var gre = TcpPacket(Overlay, 50_000, Remote, 443, Syn);
            gre[9] = 47;
            Assert.Equal(RelayAction.Dropped, relay.Handle(gre)); // GRE — protocols outside the legacy trio die with it

            Assert.Equal(1L, relay.DroppedIcmpType);
            Assert.Equal(2L, relay.DroppedFragments);
            Assert.Equal(1L, relay.DroppedProtocol);
            Assert.Equal(0L, relay.DroppedMalformed);
            var warning = Assert.Single(_warnings); // the first drop took the minute's slot naming every counter as of then —
            Assert.Contains("ICMP types 1", warning); // the three drops after it only moved the counters above
            Assert.Contains("fragments 0", warning);
            Assert.Contains("other protocols 0", warning);
            Assert.Contains("malformed 0", warning);
            Assert.Contains("unknown flows 0", warning);
        }
    }

    // ---- the tap, the guard and the never-throw contract ------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tap_Frames_Miss_By_Tuple_And_Our_Own_Echoed_Transmits_Are_Dropped()
    {
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            ReadReply();
            var localPort = OpenUpstream(egress);

            // the tap echoes our own transmissions (measured, spike #2 leg (b)): the same SYN-ACK Outbound connects nothing
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack), BpfFrameDirection.Outbound);
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Psh | Ack, seq: 1001, payload: [0x0a])); // terminates (ACK), buffers
            ReadReply();
            Assert.Single(egress.SentAll()); // still only the SYN upstream — the Outbound frame never established the flow

            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack)); // Inbound now establishes: the buffer flushes
            var sent = egress.SentAll();
            Assert.Equal(2, sent.Length);
            Assert.Equal(0x0a, sent[^1][^1]);

            // frames that match no tuple of ours simply miss — the WAN carries the whole host's traffic
            egress.Tap(BuildTcp(Remote, Wan, 443, 9_999, 5, 1, Psh | Ack, [1]));  // a stranger's local port
            egress.Tap(BuildUdp(Other, Wan, 53, 40_000, [1]));                    // no UDP session
            egress.Tap(BuildIcmp(Other, Wan, 0, 1, 1, [1]));                      // no pending echo
            egress.Tap(BuildTcp(Remote, Other, 443, localPort, 5, 1, Psh | Ack)); // not addressed to this egress
            egress.Tap([.. new byte[14], .. new byte[46]]);                       // an all-zero (non-IPv4) frame
            Assert.False(_replies.Reader.TryRead(out _));
            Assert.Equal(2, egress.SentAll().Length);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handle_Answers_Dropped_For_Junk_And_Never_Throws_The_Fuzz()
    {
        var (relay, _) = NewRelay();
        using (relay)
        {
            Assert.Equal(RelayAction.Dropped, relay.Handle([1, 2, 3]));                                    // short
            Assert.Equal(RelayAction.Dropped, relay.Handle(With(TcpPacket(Overlay, 1, Remote, 2, Syn), 0, 0x60))); // not IPv4
            Assert.Equal(RelayAction.Dropped, relay.Handle(With(TcpPacket(Overlay, 1, Remote, 2, Syn), 0, 0x44))); // IHL < 20
            Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 1, Remote, 2, Syn)[..30]));        // truncated TCP
            var udp = UdpOverIpv4.Build(Overlay, Remote, 50_001, 53, [1]);
            Assert.Equal(RelayAction.Dropped, relay.Handle(udp[..24]));                                        // truncated UDP
            Assert.Equal(RelayAction.Dropped, relay.Handle(With(udp, 24, 0x10)));                               // lying UDP length
            Assert.Equal(RelayAction.Dropped, relay.Handle(IcmpPacket(Overlay, Remote, 8, 1, 1, [1])[..26]));   // truncated ICMP

            var rnd = new Random(20261107); // no crash, no hang, no throw: only the two defined answers
            for (var i = 0; i < 300; i++)
            {
                var junk = new byte[rnd.Next(0, 64)];
                rnd.NextBytes(junk);
                var action = relay.Handle(junk);
                Assert.True(action is RelayAction.Consumed or RelayAction.Dropped, $"fuzz iteration {i} answered {action}");
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Injected_Packet_Carries_The_Overlay_Destination_End_To_End()
    {
        // the plan's AC5 at relay level: drive everything through and let the validating sink guard each write — TCP handshake,
        // data both ways, FIN, UDP two-destinations, ICMP echo. A single non-overlay destination throws inside Reply().
        var (relay, egress) = NewRelay();
        using (relay)
        {
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1000));
            var localPort = OpenUpstream(egress);
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 5, 1, Syn | Ack));
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Psh | Ack, seq: 1001, payload: [0x0a]));
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 6, 1001, Psh | Ack, [0x0b]));
            relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Fin | Ack, seq: 1002));
            egress.Tap(BuildTcp(Remote, Wan, 443, localPort, 7, 1003, Fin | Ack));

            relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 40_000, 53, [1, 2]));
            egress.Tap(BuildUdp(Remote, Wan, 53, 40_000, [3, 4]));

            var data = Encoding.ASCII.GetBytes(new string('p', 32));
            relay.Handle(IcmpPacket(Overlay, Remote, 8, 0xBEEF, 7, data));
            egress.Tap(BuildIcmp(Remote, Wan, 0, 0xBEEF, 7, data));

            var seen = 0;
            while (_replies.Reader.TryRead(out _))
            {
                seen++;
            }

            Assert.True(seen >= 6, $"{seen} injected packets"); // guard held across every protocol; the writes really flowed
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dispose_Closes_The_Egress_And_Drops_Everything()
    {
        var (relay, egress) = NewRelay();
        relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1));
        relay.Handle(UdpOverIpv4.Build(Overlay, Remote, 50_001, 53, [1]));
        relay.Handle(IcmpPacket(Overlay, Remote, 8, 1, 1, [1]));
        relay.Dispose();

        Assert.True(egress.Disposed); // no BPF descriptors after cleanup leans on this (production: closes the device)
        Assert.Equal(RelayAction.Dropped, relay.Handle(TcpPacket(Overlay, 50_000, Remote, 443, Syn, seq: 1)));
        Assert.Equal(0, relay.TcpFlowCount);
        Assert.Equal(0, relay.UdpSessionCount);
        relay.Dispose(); // idempotent
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    /// <summary>The upstream SYN the relay sent first — its relay-chosen source port.</summary>
    private static int OpenUpstream(FakeEgress egress) => ReadU16(egress.SentAll()[0], 20);

    private static byte[] Last(FakeEgress egress)
    {
        var sent = egress.SentAll();
        return sent[^1];
    }

    private byte[] ReadReply()
    {
        Assert.True(_replies.Reader.WaitToReadAsync().AsTask().Wait(Io), "no reply within the timeout");
        Assert.True(_replies.Reader.TryRead(out var packet));
        return packet;
    }

    private byte[] ReadUntil(Func<byte[], bool> match)
    {
        while (true)
        {
            var p = ReadReply();
            if (match(p))
            {
                return p;
            }
        }
    }

    /// <summary>Checks a synthesized UDP answer — IPv4/UDP from the server to the overlay IP and <paramref name="appPort"/>,
    /// valid checksums — and its payload.</summary>
    private static void AssertSynthesizedReply(byte[] p, IPAddress server, int appPort, byte[] payload)
    {
        Assert.True(p.Length >= 28, $"{p.Length}-byte reply");
        Assert.Equal(0x45, p[0]);
        Assert.Equal(17, p[9]);
        Assert.Equal(p.Length, ReadU16(p, 2));
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(0, 20), 0)); // IPv4 header checksum
        Assert.Equal(U32(server), ReadU32(p, 12));
        Assert.Equal(appPort, ReadU16(p, 22));
        Assert.Equal(p.Length - 20, ReadU16(p, 24));
        Assert.NotEqual(0, ReadU16(p, 26)); // 0 would mean "not computed"
        var pseudo = OnesSum(p.AsSpan(12, 8), 17u + (uint)(p.Length - 20));
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(20), pseudo)); // UDP over pseudo-header + header + payload
        Assert.True(payload.SequenceEqual(p.AsSpan(28, payload.Length)));
    }

    /// <summary>Checks an injected ICMP echo reply: from the remote to the overlay, the id / seq / payload and both checksums.</summary>
    private static void AssertIcmpReply(byte[] p, IPAddress remote, ushort id, ushort seq, byte[] data)
    {
        Assert.Equal(0x45, p[0]);
        Assert.Equal(1, p[9]);
        Assert.Equal(p.Length, ReadU16(p, 2));
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(0, 20), 0));
        Assert.Equal(U32(remote), ReadU32(p, 12));
        Assert.Equal(0, p[20]);
        Assert.Equal(id, ReadU16(p, 24));
        Assert.Equal(seq, ReadU16(p, 26));
        Assert.True(data.SequenceEqual(p.AsSpan(28, data.Length)));
        Assert.Equal(0xFFFFu, OnesSum(p.AsSpan(20), 0));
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

    /// <summary>A 40-byte IPv4 + TCP packet (no options; seq / ack / payload as asked — the relay and the flows do not read
    /// checksums, the tap-frame builders below do compute them).</summary>
    internal static byte[] TcpPacket(IPAddress src, int srcPort, IPAddress dst, int dstPort, byte flags, uint seq = 0,
        uint ack = 0, byte[]? payload = null)
    {
        var p = new byte[40 + (payload?.Length ?? 0)];
        p[0] = 0x45;
        p[2] = (byte)(p.Length >> 8);
        p[3] = (byte)p.Length;
        p[8] = 64;
        p[9] = 6;
        src.GetAddressBytes().CopyTo(p, 12);
        dst.GetAddressBytes().CopyTo(p, 16);
        WriteU16(p, 20, (ushort)srcPort);
        WriteU16(p, 22, (ushort)dstPort);
        WriteU32(p, 24, seq);
        WriteU32(p, 28, ack);
        p[32] = 0x50; // data offset 5 words
        p[33] = flags;
        payload?.CopyTo(p, 40);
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
        WriteU16(p, 24, id);
        WriteU16(p, 26, seq);
        data.CopyTo(p, 28);
        var icmp = (ushort)~OnesSum(p.AsSpan(20), 0);
        p[22] = (byte)(icmp >> 8);
        p[23] = (byte)icmp;
        return p;
    }

    /// <summary>A real Ethernet tap frame carrying that TCP segment (what the BPF device hands the relay).</summary>
    private static byte[] BuildTcp(IPAddress src, IPAddress dst, int srcPort, int dstPort, uint seq, uint ack, byte flags,
        ReadOnlySpan<byte> payload = default) =>
        BpfFraming.BuildTcpFrame(ServerMac, WanMac, U32(src), U32(dst), (ushort)srcPort, (ushort)dstPort, seq, ack, flags, payload);

    private static byte[] BuildUdp(IPAddress src, IPAddress dst, int srcPort, int dstPort, ReadOnlySpan<byte> payload) =>
        BpfFraming.BuildUdpFrame(ServerMac, WanMac, U32(src), U32(dst), (ushort)srcPort, (ushort)dstPort, payload);

    private static byte[] BuildIcmp(IPAddress src, IPAddress dst, byte type, ushort id, ushort seq, ReadOnlySpan<byte> payload) =>
        BpfFraming.BuildIcmpFrame(ServerMac, WanMac, U32(src), U32(dst), type, 0, id, seq, payload);

    /// <summary>A server → egress tap TCP frame, for the platform-level scenario in <c>MacPlatformTests</c>.</summary>
    internal static byte[] ServerToEgressTcp(uint seq, uint ack, byte flags, IPAddress server, IPAddress wan, int serverPort, int localPort) =>
        BuildTcp(server, wan, serverPort, localPort, seq, ack, flags);

    /// <summary>A server → egress tap UDP frame, for the platform-level scenario in <c>MacPlatformTests</c>.</summary>
    internal static byte[] ServerToEgressUdp(IPAddress server, IPAddress wan, int serverPort, int appPort, ReadOnlySpan<byte> payload) =>
        BuildUdp(server, wan, serverPort, appPort, payload);

    /// <summary>The big-endian <c>uint</c> form of an IPv4 address (what the relay and framing take).</summary>
    internal static uint U32(IPAddress address) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    internal static ushort ReadU16(byte[] p, int at) => (ushort)((p[at] << 8) | p[at + 1]);
    internal static uint ReadU32(byte[] p, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(at, 4));
    private static void WriteU16(byte[] p, int at, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(at, 2), v);
    private static void WriteU32(byte[] p, int at, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(at, 4), v);

    /// <summary>A copy of <paramref name="packet"/> with the byte at <paramref name="offset"/> replaced.</summary>
    private static byte[] With(byte[] packet, int offset, byte value)
    {
        var copy = (byte[])packet.Clone();
        copy[offset] = value;
        return copy;
    }

    /// <summary>A fake <see cref="IUpstreamEgress"/>: records the IPv4 packets the relay sends, feeds tap frames back into the
    /// relay's registered read-loop callback (the production loop is the BPF device's; tests stay deterministic).</summary>
    internal sealed class FakeEgress : IUpstreamEgress
    {
        private readonly TaskCompletionSource _loopStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action<ReadOnlySpan<byte>, BpfFrameDirection>? _onFrame;

        internal FakeEgress(uint localAddress) => LocalAddress = localAddress;

        public string InterfaceName => "fake0";
        public uint LocalAddress { get; }
        public bool Disposed { get; private set; }

        private readonly ConcurrentQueue<byte[]> _sent = [];

        /// <summary>A snapshot of the IPv4 packets handed to <see cref="TryTransmit"/> so far.</summary>
        public byte[][] SentAll() => [.. _sent];

        public bool TryTransmit(ReadOnlySpan<byte> ipv4Packet)
        {
            if (Disposed)
            {
                return false;
            }

            _sent.Enqueue(ipv4Packet.ToArray());
            return true;
        }

        public void RunReadLoop(CancellationToken cancellation, Action<ReadOnlySpan<byte>, BpfFrameDirection> onFrame)
        {
            Volatile.Write(ref _onFrame, onFrame);
            _loopStarted.TrySetResult();
            cancellation.WaitHandle.WaitOne(); // stands in for the device's blocking read until Dispose cancels it
        }

        /// <summary>Hands one frame to the relay's tap, like the device's read loop (default <see cref="BpfFrameDirection.Inbound"/>).</summary>
        public void Tap(byte[] frame, BpfFrameDirection direction = BpfFrameDirection.Inbound)
        {
            Assert.True(_loopStarted.Task.Wait(Io), "the relay never started its tap loop");
            Volatile.Read(ref _onFrame)!(frame, direction);
        }

        public void Dispose() => Disposed = true;
    }
}
