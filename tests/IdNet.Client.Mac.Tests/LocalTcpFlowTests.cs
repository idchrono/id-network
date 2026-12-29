using System.Buffers.Binary;
using System.Net;
using System.Text;
using IdNet.Client.Mac;
using Xunit;

namespace IdNet.Tests;

/// <summary><see cref="LocalTcpFlow"/> off-macOS, no sockets and no root: hand-built realistic IPv4/TCP bytes drive
/// the two legs through the injected sinks — the spike's byte shape (<c>src</c> = the real server, window 65535, DF,
/// TTL 64, both checksums) going in, exact packets asserted coming out. Every packet that reaches a sink passes the
/// sink's own guard (addresses, window/DF/TTL, IP and TCP checksums recomputed, and — for the app leg — dst = the
/// overlay address, the plan's non-local-injection ban), so every test proves that invariant on every packet.
/// The numbers asserted (seq/ack per direction, payload-before-FIN ordering, RST placement) are the handshake /
/// splice / half-close / RST use cases of the #19 spike; loss behaviour (duplicates, out-of-window, forged RSTs) is
/// proven ignored-never-crashed, and the timers are driven through the relay's sweep hook with the injected clock.</summary>
public sealed class LocalTcpFlowTests
{
    private const byte Fin = 0x01;
    private const byte Syn = 0x02;
    private const byte Rst = 0x04;
    private const byte Psh = 0x08;
    private const byte Ack = 0x10;

    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7"); // the app (the SYN's source)
    private static readonly IPAddress Server = IPAddress.Parse("93.184.216.34"); // the real destination (the SYN's target)
    private static readonly IPAddress Local = IPAddress.Parse("192.168.42.23");  // the WAN address egress carries
    private const int AppPort = 52608;     // the app's ephemeral port (the spike's capture used one of these)
    private const int ServerPort = 443;
    private const int LocalPort = 49321;   // the tuple port the relay picked for the upstream leg
    private const uint AppIsn = 0xC0FFEE01; // the app's own ISN — high, like a real socket's
    private const uint ServerIsn = 777_777; // the server's ISN

    private long _nowMs = 1_000_000;

    // ---- the handshake and the byte shapes -------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Syn_Injects_SynAck_To_The_App_And_Transmits_Syn_To_The_Server()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net, mss: 1460);

        var synAck = Assert.Single(app.Packets);
        Assert.Equal(Syn | Ack, Flags(synAck));
        uint isn = Seq(synAck);
        Assert.Equal(AppIsn + 1, AckOf(synAck));       // the app's SYN + 1, from its ISN
        Assert.Equal(ServerPort, Sport(synAck));       // it answers AS the server
        Assert.Equal(AppPort, Dport(synAck));

        var syn = Assert.Single(net.Packets);
        Assert.Equal(Syn, Flags(syn));
        Assert.Equal(isn, Seq(syn));                   // one random ISN serves both legs' SYNs
        Assert.Equal(0u, AckOf(syn));
        Assert.Equal(LocalPort, Sport(syn));
        Assert.Equal(ServerPort, Dport(syn));
        Assert.Equal(TcpFlowState.SynSent, flow.State);

        // the ISN is per-flow random, not a constant (the spike's 0x5A5A5A5A was a capture aid only)
        NewFlow(app, net);
        Assert.NotEqual(isn, Seq(net.Packets[^1]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SynAck_Completes_Upstream_Handshake_Then_Data_Splices_Both_Ways()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);

        Accept(flow, net); // server's SYN-ACK → a bare ACK closes the upstream handshake
        var third = net.Last;
        Assert.Equal(Ack, Flags(third));
        Assert.Equal(isn + 1, Seq(third));
        Assert.Equal(ServerIsn + 1, AckOf(third));
        Assert.Equal(TcpFlowState.Established, flow.State);

        // app → server: the payload rides upstream, the app gets its ACK
        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n");
        flow.Handle(AppPacket(AppIsn + 1, ServerIsn + 1, Ack, request));
        var up = net.Last;
        Assert.Equal(Psh | Ack, Flags(up));
        Assert.Equal(isn + 1, Seq(up));
        Assert.Equal(ServerIsn + 1, AckOf(up));
        Assert.Equal(request, Payload(up));
        var appAck = app.Last;
        Assert.Equal(Ack, Flags(appAck));
        Assert.Equal(AppIsn + 1 + (uint)request.Length, AckOf(appAck));
        Assert.Equal(2, app.Count);                                    // SYN-ACK + this ACK, no chatter of its own

        // server → app: payload segmented-free (one MSS), acked upstream
        var body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n");
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Psh | Ack, body));
        var down = app.Last;
        Assert.Equal(Psh | Ack, Flags(down));
        Assert.Equal(isn + 1, Seq(down));
        Assert.Equal(AppIsn + 1 + (uint)request.Length, AckOf(down));
        Assert.Equal(body, Payload(down));
        var netAck = net.Last;
        Assert.Equal(Ack, Flags(netAck));
        Assert.Equal(ServerIsn + 1 + (uint)body.Length, AckOf(netAck));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Downstream_Read_Twice_The_Announced_MSS_Is_Split_At_The_Mss()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net, mss: 256);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        int before = app.Count;

        var body = new byte[512];
        new Random(2).NextBytes(body);
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Psh | Ack, body));

        Assert.Equal(before + 2, app.Count); // exactly two injected segments: an oversized one would be dropped
        var first = app.Packets[before];
        var second = app.Packets[before + 1];
        Assert.Equal(body[..256], Payload(first));
        Assert.Equal(body[256..], Payload(second));
        Assert.Equal(isn + 1, Seq(first));
        Assert.Equal(isn + 257, Seq(second)); // the second segment starts where the first ended
        Assert.Equal(AppIsn + 1, AckOf(first));
        Assert.Equal(AppIsn + 1, AckOf(second));
        var netAck = net.Last;
        Assert.Equal(Ack, Flags(netAck));
        Assert.Equal(ServerIsn + 513, AckOf(netAck)); // the whole read, acked once
    }

    // ---- half-close both ways ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Payload_And_Fin_Go_Upstream_In_Order_Then_The_Server_Fin_Closes()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);

        // one segment carrying payload AND the FIN: upstream sees the bytes first, then the FIN
        var bye = Encoding.ASCII.GetBytes("bye");
        flow.Handle(AppPacket(AppIsn + 1, 0, Ack | Fin, bye));
        var data = net.Packets[^2];
        Assert.Equal(Psh | Ack, Flags(data));
        Assert.Equal(bye, Payload(data));
        var fin = net.Last;
        Assert.Equal(Fin | Ack, Flags(fin));
        Assert.Equal(isn + 4, Seq(fin));                          // the three payload bytes consumed their sequences
        Assert.Equal(ServerIsn + 1, AckOf(fin));
        var appAck = app.Last;
        Assert.Equal(Ack, Flags(appAck));
        Assert.Equal(AppIsn + 1 + 3 + 1, AckOf(appAck));          // one ACK covers data and FIN
        Assert.Equal(TcpFlowState.Closing, flow.State);

        // the server's FIN ends it: the app gets FIN + ACK, and the flow is finished
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Fin | Ack));
        var toApp = app.Last;
        Assert.Equal(Fin | Ack, Flags(toApp));
        Assert.Equal(isn + 1, Seq(toApp));                        // nothing was ever sent toward the app
        Assert.Equal(AppIsn + 5, AckOf(toApp));
        Assert.Equal(Ack, Flags(net.Last));
        Assert.Equal(ServerIsn + 2, AckOf(net.Last));             // the FIN is acked upstream
        Assert.True(flow.Finished);
        Assert.Equal(TcpFlowState.Closed, flow.State);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_Fin_Half_Closes_Toward_The_App_While_The_App_Leg_Keeps_Working()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);

        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Fin | Ack));
        var toApp = app.Last;
        Assert.Equal(Fin | Ack, Flags(toApp));
        Assert.Equal(isn + 1, Seq(toApp));
        Assert.Equal(AppIsn + 1, AckOf(toApp));
        Assert.Equal(ServerIsn + 2, AckOf(net.Last));             // the FIN acked upstream
        Assert.Equal(TcpFlowState.Closing, flow.State);

        // the other direction stays open: a tail request still splices
        var tail = Encoding.ASCII.GetBytes("tail");
        flow.Handle(AppPacket(AppIsn + 1, ServerIsn + 2, Ack, tail));
        Assert.Equal(tail, Payload(net.Last));
        Assert.Equal(isn + 1, Seq(net.Last));
        Assert.Equal(ServerIsn + 2, AckOf(net.Last));

        flow.Handle(AppPacket(AppIsn + 5, ServerIsn + 2, Fin | Ack));
        Assert.Equal(Fin | Ack, Flags(net.Last));
        Assert.Equal(isn + 5, Seq(net.Last));                     // "tail" consumed four sequences
        Assert.True(flow.Finished);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Data_And_Fin_Before_The_Connect_Completes_Are_Buffered_And_Flushed_In_Order()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);

        var post = Encoding.ASCII.GetBytes("POST /x HTTP/1.0\r\n");
        flow.Handle(AppPacket(AppIsn + 1, 0, Ack, post));         // nothing is forwarded yet ...
        flow.Handle(AppPacket(AppIsn + 1 + (uint)post.Length, 0, Fin | Ack));
        Assert.Single(net.Packets);                               // ... only the SYN has left
        Assert.Equal(AppIsn + 1 + (uint)post.Length + 1, AckOf(app.Last)); // the app is ACKed: we own the bytes

        Accept(flow, net);                                        // the connect completes: flush in arrival order
        Assert.Equal(3, net.Count);                               // SYN, data, FIN — no bare ACK behind them
        var data = net.Packets[1];
        Assert.Equal(Psh | Ack, Flags(data));
        Assert.Equal(post, Payload(data));
        Assert.Equal(isn + 1, Seq(data));
        Assert.Equal(ServerIsn + 1, AckOf(data));
        var fin = net.Packets[2];
        Assert.Equal(Fin | Ack, Flags(fin));
        Assert.Equal(isn + 1 + (uint)post.Length, Seq(fin));      // the FIN sits right behind the payload
    }

    // ---- the RST paths -----------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refused_Upstream_Resets_The_App_After_Connect()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Assert.Single(app.Packets);                               // already connected (termination's documented limit)

        flow.HandleServer(ServerPacket(0, isn + 1, Rst | Ack));   // the server refused the SYN
        var rst = app.Last;
        Assert.Equal(Rst, Flags(rst));
        Assert.Equal(isn + 1, Seq(rst));
        Assert.Equal(0u, AckOf(rst));
        Assert.Equal(2, app.Count);
        Assert.Equal(1, net.Count);                               // nothing else went upstream
        Assert.True(flow.Finished);
        Assert.Equal(TcpFlowState.Reset, flow.State);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_Rst_Mid_Connection_Resets_The_App()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        int sent = net.Count;

        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Rst));
        var rst = app.Last;
        Assert.Equal(Rst, Flags(rst));
        Assert.Equal(isn + 1, Seq(rst));
        Assert.Equal(sent, net.Count);                            // the RST came from the server; we send nothing back
        Assert.True(flow.Finished);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void App_Rst_Resets_Upstream_And_Needs_No_Rst_Back()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        int toApp = app.Count;

        flow.Handle(AppPacket(AppIsn + 1, 0, Rst));               // in-window: exactly the sequence we have ACKed
        var rst = net.Last;
        Assert.Equal(Rst, Flags(rst));
        Assert.Equal(isn + 1, Seq(rst));
        Assert.Equal(0u, AckOf(rst));
        Assert.Equal(toApp, app.Count);                           // the app caused this; nothing is injected back
        Assert.True(flow.Finished);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Forged_Rst_For_A_Dead_Tuple_Is_Ignored_While_The_Flow_Is_Alive()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        int toApp = app.Count;
        int up = net.Count;

        // the #19 leg (c) capture: the kernel answers an injected segment to a gone socket with `Flags [R], seq 1,
        // win 0`, src = the overlay address — numbers of the provoking packet, never the app's send sequence
        flow.Handle(TcpPacket(Overlay, Server, AppPort, ServerPort, 1, isn + 1, Rst, window: 0));
        Assert.Equal(toApp, app.Count);
        Assert.Equal(up, net.Count);
        Assert.False(flow.Finished);

        // and the flow still carries data afterwards: the forged RST changed nothing
        var keep = Encoding.ASCII.GetBytes("keep");
        flow.Handle(AppPacket(AppIsn + 1, ServerIsn + 1, Ack, keep));
        Assert.Equal(keep, Payload(net.Last));
        Assert.Equal(up + 1, net.Count);
        Assert.Equal(toApp + 1, app.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Duplicate_Segments_Are_Delivered_Once()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        int up = net.Count;
        int toApp = app.Count;

        var hi = Encoding.ASCII.GetBytes("hi");
        flow.Handle(AppPacket(AppIsn + 1, 0, Ack, hi));           // delivered once ...
        flow.Handle(AppPacket(AppIsn + 1, 0, Ack, hi));           // ... the retransmit only earns a repeated ACK back
        Assert.Equal(up + 1, net.Count);                          // to the app, no second data upstream
        Assert.Equal(hi, Payload(net.Packets[up]));
        Assert.Equal(1, net.CountWhere(p => Payload(p).Length > 0));
        Assert.Equal(AppIsn + 3, AckOf(app.Packets[^2]));         // the data ACK and the repeat ACK ...
        Assert.Equal(AppIsn + 3, AckOf(app.Last));                // ... carry the same number

        var yo = Encoding.ASCII.GetBytes("yo");
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Psh | Ack, yo));
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Psh | Ack, yo));
        Assert.Equal(toApp + 3, app.Count);                       // the second copy earns only a re-ACK upstream ...
        Assert.Equal(ServerIsn + 3, AckOf(net.Last));
        Assert.Equal(2, TotalDown(app));                          // ... and "yo" is delivered exactly once
        Assert.Equal(1, app.CountWhere(p => Payload(p).Length > 0));
    }

    // ---- timers (the relay's sweep hook) ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryExpire_Resets_A_Connect_That_Never_Completed()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        long t0 = _nowMs;

        Assert.False(flow.TryExpire(t0 + LocalTcpFlow.ConnectTimeoutMs - 1));
        Assert.True(flow.TryExpire(t0 + LocalTcpFlow.ConnectTimeoutMs));

        var rst = app.Last;                                        // the app hangs in "connecting" no longer
        Assert.Equal(Rst, Flags(rst));
        Assert.Equal(Seq(net.Packets[0]) + 1, Seq(rst));
        Assert.Equal(1, net.Count);                                // the unanswered SYN left no upstream state to reset
        Assert.True(flow.Finished);
        int packets = app.Count;
        Assert.True(flow.TryExpire(t0 + 10 * LocalTcpFlow.ConnectTimeoutMs)); // idempotent, silent
        Assert.Equal(packets, app.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryExpire_Resets_An_Idle_Connected_Flow_Both_Ways()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        _nowMs += 60_000;
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Ack)); // pure ACK: activity, no packet out
        int quiet = net.Count;

        Assert.False(flow.TryExpire(_nowMs + LocalTcpFlow.IdleTimeoutMs - 1));
        Assert.True(flow.TryExpire(_nowMs + LocalTcpFlow.IdleTimeoutMs));

        Assert.Equal(Rst, Flags(net.Last));                        // upstream learns too — the flow is gone
        Assert.Equal(quiet, net.Count - 1);
        Assert.Equal(Rst, Flags(app.Last));
        Assert.Equal(isn + 1, Seq(app.Last));
        Assert.True(flow.Finished);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Closed_Flow_Is_Expire_Ready_And_Silent()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);
        flow.HandleServer(ServerPacket(ServerIsn + 1, isn + 1, Fin | Ack));
        flow.Handle(AppPacket(AppIsn + 1, ServerIsn + 2, Fin | Ack));
        Assert.Equal(TcpFlowState.Closed, flow.State);
        int packets = app.Count + net.Count;

        Assert.True(flow.TryExpire(_nowMs));                       // the relay's sweep evicts it right away ...
        flow.Handle(AppPacket(AppIsn + 2, 0, Ack));                // ... and the app's trailing ACK goes nowhere
        Assert.Equal(packets, app.Count + net.Count);
    }

    // ---- the never-throw contract --------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handle_Never_Throws_On_Junk_And_Ignores_Foreign_Tuples()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var flow = NewFlow(app, net);
        uint isn = Seq(net.Packets[0]);
        Accept(flow, net);

        var real = AppPacket(AppIsn + 1, 0, Ack, [1, 2, 3, 4]);
        var random = new Random(4321);
        for (var i = 0; i < 2_000; i++)
        {
            var junk = new byte[random.Next(0, 90)];
            random.NextBytes(junk);
            flow.Handle(junk);                                     // whatever the bytes: no throw, no crash
            flow.HandleServer(junk);

            // header-mutated copies of a real segment — parsed down to the option / payload slicing, then ignored by
            // the tuple check (the port is fixed wrong first, so a mutation can neither deliver nor reset anything)
            var mangled = (byte[])real.Clone();
            Write16(mangled, 20, 65535);
            mangled[random.Next(0, mangled.Length)] ^= (byte)(1 << random.Next(8));
            flow.Handle(mangled.AsSpan(0, random.Next(0, mangled.Length)));
            flow.HandleServer(mangled);
        }

        // foreign tuples are ignored without a trace: the tap may deliver another flow's segment
        int before = app.Count + net.Count;
        flow.Handle(TcpPacket(IPAddress.Parse("100.64.0.9"), Server, AppPort, ServerPort, 5, 0, Ack));
        flow.HandleServer(TcpPacket(Server, Local, 8080, LocalPort, 5, 0, Ack));
        flow.HandleServer(TcpPacket(IPAddress.Parse("1.2.3.4"), Local, ServerPort, LocalPort, 5, 0, Ack));
        Assert.Equal(before, app.Count + net.Count);

        // the state machine survived the storm: data still splices with the right numbers
        flow.Handle(AppPacket(AppIsn + 1, 0, Ack, [9]));
        Assert.Equal(new byte[] { 9 }, Payload(net.Last));
        Assert.Equal(isn + 1, Seq(net.Last));
        Assert.Equal(before + 2, app.Count + net.Count);           // the forwarded data + the app's ACK, nothing else
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Constructor_Rejects_A_Packet_That_Is_Not_A_Bare_Syn()
    {
        var app = new Sink(Server, Overlay);
        var net = new Sink(Local, Server);
        var ack = AppPacket(AppIsn, 0, Ack);
        var syn = AppPacket(AppIsn, 0, Syn);

        Assert.Throws<ArgumentException>(() => new LocalTcpFlow(ack, Local, LocalPort, app.Add, net.Add));
        Assert.Throws<ArgumentException>(() => new LocalTcpFlow(syn[..10], Local, LocalPort, app.Add, net.Add));
        Assert.Throws<ArgumentException>(() => new LocalTcpFlow([], Local, LocalPort, app.Add, net.Add));
        Assert.Empty(app.Packets);
        Assert.Empty(net.Packets);
    }

    // ---- driving helpers -----------------------------------------------------------------------------------------

    private LocalTcpFlow NewFlow(Sink app, Sink net, int mss = 1460)
    {
        var syn = TcpPacket(Overlay, Server, AppPort, ServerPort, AppIsn, 0, Syn, SynOptions(mss));
        return new LocalTcpFlow(syn, Local, LocalPort, app.Add, net.Add, () => Interlocked.Read(ref _nowMs));
    }

    /// <summary>The server completes the upstream handshake.</summary>
    private static void Accept(LocalTcpFlow flow, Sink net)
    {
        flow.HandleServer(ServerPacket(ServerIsn, Seq(net.Packets[0]) + 1, Syn | Ack));
    }

    private static byte[] SynOptions(int mss) => [(byte)2, 4, (byte)(mss >> 8), (byte)mss, 1, 1, 0, 0];

    private static byte[] AppPacket(uint seq, uint ack, byte flags, byte[]? payload = null)
        => TcpPacket(Overlay, Server, AppPort, ServerPort, seq, ack, flags, payload: payload);

    private static byte[] ServerPacket(uint seq, uint ack, byte flags, byte[]? payload = null)
        => TcpPacket(Server, Local, ServerPort, LocalPort, seq, ack, flags, payload: payload);

    /// <summary>A real IPv4/TCP packet with both checksums filled — what the pump and the BPF tap hand over.</summary>
    private static byte[] TcpPacket(IPAddress src, IPAddress dst, int sport, int dport, uint seq, uint ack, byte flags,
        byte[]? options = null, byte[]? payload = null, ushort window = 65535)
    {
        var optLen = options?.Length ?? 0;
        var payLen = payload?.Length ?? 0;
        var total = 40 + optLen + payLen;                             // IPv4 + TCP headers are 40 bytes
        var p = new byte[total];
        p[0] = 0x45;
        Write16(p, 2, (ushort)total);
        p[6] = 0x40;                                                    // DF
        p[8] = 64;                                                      // TTL
        p[9] = 6;                                                       // TCP
        src.GetAddressBytes().CopyTo(p, 12);
        dst.GetAddressBytes().CopyTo(p, 16);
        Write16(p, 20, (ushort)sport);
        Write16(p, 22, (ushort)dport);
        Write32(p, 24, seq);
        Write32(p, 28, ack);
        p[32] = (byte)((5 + optLen / 4) << 4);
        p[33] = flags;
        Write16(p, 34, window);
        options?.CopyTo(p, 40);
        payload?.CopyTo(p, 40 + optLen);
        Write16(p, 10, Sum(p.AsSpan(0, 20), 0));                        // the checksum fields are still zero
        Write16(p, 36, Sum(p.AsSpan(20), PseudoSeed(src, dst, total - 20)));
        return p;
    }

    /// <summary>Every sink in these tests is this recorder: it validates each packet as it arrives, so an injected
    /// packet with a non-local destination, a bad checksum or off-shape header fails the test right there.</summary>
    private sealed class Sink
    {
        internal readonly List<byte[]> Packets = [];
        private readonly IPAddress _src;
        private readonly IPAddress _dst;

        internal Sink(IPAddress src, IPAddress dst)
        {
            _src = src;
            _dst = dst;
        }

        internal int Count => Packets.Count;

        internal byte[] Last => Packets[^1];

        internal void Add(byte[] packet)
        {
            AssertValid(packet, _src, _dst);
            Packets.Add(packet);
        }

        internal int CountWhere(Func<byte[], bool> where) => Packets.Count(where);

        private static void AssertValid(byte[] p, IPAddress wantSrc, IPAddress wantDst)
        {
            Assert.True(p.Length >= 40, $"sink packet too short: {p.Length} bytes");
            Assert.Equal(0x45, p[0]);                                   // IPv4, IHL 5
            Assert.Equal((ushort)p.Length, U16(p, 2));                  // its length field tells the truth
            Assert.Equal(0x40, p[6]);                                   // DF, no fragment offset
            Assert.Equal(64, p[8]);                                     // TTL 64
            Assert.Equal(6, p[9]);                                      // TCP
            Assert.Equal(wantSrc.GetAddressBytes(), p[12..16]);         // src: the server (app leg) / the WAN (up)
            Assert.Equal(wantDst.GetAddressBytes(), p[16..20]);         // dst: the overlay (app leg) / the server
            Assert.Equal(0x50, p[32]);                                  // data offset 5: plain 20-byte header
            Assert.Equal((ushort)65535, U16(p, 34));                    // the full window the spike used

            var ip = U16(p, 10);
            Write16(p, 10, 0);
            Assert.True(ip == Sum(p.AsSpan(0, 20), 0), $"IPv4 checksum of {Convert.ToHexString(p)}");
            Write16(p, 10, ip);

            var tcp = U16(p, 36);
            Write16(p, 36, 0);
            var want = Sum(p.AsSpan(20), PseudoSeed(wantSrc, wantDst, p.Length - 20));
            Assert.True(tcp == want || (want == 0 && tcp == 0xFFFF), $"TCP checksum of {Convert.ToHexString(p)}");
            Write16(p, 36, tcp);
        }
    }

    /// <summary>Bytes delivered downstream (toward the app) across the sink's packets — the "delivered once" measure.</summary>
    private static int TotalDown(Sink app) => app.Packets.Sum(p => Payload(p).Length);

    private static byte Flags(byte[] p) => p[33];
    private static uint Seq(byte[] p) => U32(p, 24);
    private static uint AckOf(byte[] p) => U32(p, 28);
    private static int Sport(byte[] p) => U16(p, 20);
    private static int Dport(byte[] p) => U16(p, 22);
    private static byte[] Payload(byte[] p) => p[(40 + (((p[32] >> 4) - 5) * 4))..U16(p, 2)];

    private static uint PseudoSeed(IPAddress src, IPAddress dst, int tcpLen)
        => (U32(src.GetAddressBytes(), 0) >> 16) + (U32(src.GetAddressBytes(), 0) & 0xFFFF)
         + (U32(dst.GetAddressBytes(), 0) >> 16) + (U32(dst.GetAddressBytes(), 0) & 0xFFFF)
         + 6 + (uint)tcpLen;

    /// <summary>The Internet checksum (RFC 1071) — computed while the checksum field itself is zero.</summary>
    private static ushort Sum(Span<byte> data, uint seed)
    {
        uint sum = seed;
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

    private static ushort U16(byte[] p, int at) => BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(at, 2));
    private static uint U32(byte[] p, int at) => BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(at, 4));
    private static void Write16(byte[] p, int at, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(at, 2), v);
    private static void Write32(byte[] p, int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(at, 4), v);
}
