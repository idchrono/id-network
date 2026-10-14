using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan tcp-data-transport, task 02 — the SERVER side of TCP data-links, driven with raw sockets (no MeshNode):
/// token issuance, hello accept/refuse, transport-aware relay in both directions, anti-spoof and same-network rules,
/// the non-blocking drop-oldest send queue, and <see cref="MemberSnapshot.Transport"/>.</summary>
public class TcpTransportTests
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(5);

    private sealed class Raw(TcpClient conn, Registered reg, KeyPair kp) : IDisposable
    {
        public TcpClient Conn { get; } = conn;
        public Registered Reg { get; } = reg;
        public KeyPair Kp { get; } = kp;
        public string Id => Identity.Display(Kp.Id);

        public void Dispose() => Conn.Dispose();
    }

    private static async Task<Raw> RegisterAsync(MeshServerFixture fx, CancellationToken ct, string? network = null)
    {
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, network ?? NetworkInfo.DefaultNetworkId, "raw", ct);
        Assert.Null(rej);
        Assert.NotNull(reg);
        return new Raw(conn, reg!, kp);
    }

    /// <summary>Opens a second TCP connection and sends a DataLinkHello as its first frame. Returns the connection when the
    /// server answered DataLinkAccepted, or null when it closed the connection instead (refusal).</summary>
    private static async Task<TcpClient?> OpenLinkAsync(CoordinationServer server, string nodeIdHex, string token, CancellationToken ct, int receiveBuffer = 0)
    {
        var c = new TcpClient();
        if (receiveBuffer > 0)
        {
            c.ReceiveBufferSize = receiveBuffer;
        }

        await c.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var s = c.GetStream();
        await ControlFraming.WriteAsync(s, new DataLinkHello { NodeIdHex = nodeIdHex, Token = token }, ct);
        ControlMessage? reply;
        try { reply = await ControlFraming.ReadAsync(s, ct).WaitAsync(Short, ct); }
        catch (IOException) { reply = null; } // reset instead of a FIN — still a refusal
        if (reply is DataLinkAccepted)
        {
            return c;
        }

        Assert.Null(reply); // a refusal never answers — the server just closes
        c.Dispose();
        return null;
    }

    /// <summary>A plain UDP member: binds a loopback socket and probes WhoAmI so the server learns its endpoint.</summary>
    private static async Task<UdpClient> UdpMemberAsync(MeshServerFixture fx, Raw m, CancellationToken ct)
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var probe = Wire.Encode(UdpType.WhoAmI, m.Kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        await u.SendAsync(probe, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), ct);
        await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().Any(x => x.NodeIdHex == m.Id && x.ObservedUdp is not null), ct);
        var resp = await u.ReceiveAsync(ct).AsTask().WaitAsync(Short, ct); // consume the WhoAmIResp so the socket starts empty
        Assert.True(Wire.TryParse(resp.Buffer, out var p) && p.Type == UdpType.WhoAmIResp);
        return u;
    }

    /// <summary>Next relayed datagram on a UDP member's socket (WhoAmI replies skipped).</summary>
    private static async Task<Wire.Parsed> ReceiveUdpAsync(UdpClient u, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(Short);
        while (true)
        {
            var r = await u.ReceiveAsync(t.Token);
            Assert.True(Wire.TryParse(r.Buffer, out var p));
            if (p.Type != UdpType.WhoAmIResp)
            {
                return p;
            }
        }
    }

    private static async Task<Wire.Parsed> ReceiveLinkAsync(TcpClient link, CancellationToken ct)
    {
        var frame = await DataLinkFraming.ReadAsync(link.GetStream(), ct).WaitAsync(Short, ct);
        Assert.NotNull(frame);
        Assert.True(Wire.TryParse(frame, out var p));
        return p;
    }

    private static byte[] Frame(Raw src, Raw dst, string body) =>
        Wire.Encode(UdpType.Data, src.Kp.Id, dst.Kp.Id, System.Text.Encoding.UTF8.GetBytes(body));

    private static string Body(Wire.Parsed p) => System.Text.Encoding.UTF8.GetString(p.Body.Span);

    private static string? TransportOf(MeshServerFixture fx, Raw m) =>
        fx.Server.SnapshotMembers().FirstOrDefault(x => x.NodeIdHex == m.Id)?.Transport;

    [Fact]
    public async Task Registered_Carries_A_Fresh_DataToken_Per_Registration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        Assert.NotNull(a.Reg.DataToken);
        Assert.Equal(64, a.Reg.DataToken!.Length); // hex of 32 random bytes
        Assert.Equal(32, Convert.FromHexString(a.Reg.DataToken).Length);
        Assert.NotEqual(a.Reg.DataToken, b.Reg.DataToken);
    }

    [Fact]
    public async Task Good_Hello_Is_Accepted_And_Transport_Flips_To_Tcp_And_Back()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        Assert.Equal("udp", TransportOf(fx, a));

        var link = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);
        Assert.NotNull(link);
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, a) == "tcp", cts.Token);
        // The management-plane projection (web API clients table) reports the same path.
        Assert.Equal("tcp", fx.Server.GetNetworks().SelectMany(n => fx.Server.GetDevices(n.NetworkId)).Single(d => d.NodeIdHex == a.Id).Transport);

        link!.Dispose(); // link gone, member stays registered over its control channel
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, a) == "udp", cts.Token);
        Assert.Contains(fx.Server.SnapshotMembers(), x => x.NodeIdHex == a.Id);
    }

    [Fact]
    public async Task Wrong_Token_And_Unknown_Node_Are_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        var wrong = new string('0', 64);
        Assert.Null(await OpenLinkAsync(fx.Server, a.Id, wrong, cts.Token));
        Assert.Null(await OpenLinkAsync(fx.Server, a.Id, "not-hex", cts.Token));

        var (_, stranger) = fx.Mint(); // a valid record, but never registered on the server
        Assert.Null(await OpenLinkAsync(fx.Server, Identity.Display(stranger.Id), a.Reg.DataToken!, cts.Token));
        Assert.Equal("udp", TransportOf(fx, a));
    }

    [Fact]
    public async Task Stale_Token_From_A_Previous_Registration_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (cfg, kp) = fx.Mint();
        var psk = Convert.FromHexString(cfg.PskHex);
        var (c1, r1, _) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), psk, cfg.Network, "raw", cts.Token);
        using var _c1 = c1;
        var (c2, r2, _) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), psk, cfg.Network, "raw", cts.Token);
        using var _c2 = c2;
        Assert.NotEqual(r1!.DataToken, r2!.DataToken);

        Assert.Null(await OpenLinkAsync(fx.Server, Identity.Display(kp.Id), r1.DataToken!, cts.Token));
        using var ok = await OpenLinkAsync(fx.Server, Identity.Display(kp.Id), r2.DataToken!, cts.Token);
        Assert.NotNull(ok);
    }

    [Fact]
    public async Task Disabled_Server_Sends_No_Token_And_Refuses_Hellos()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(enableDataLink: false);
        using var a = await RegisterAsync(fx, cts.Token);
        Assert.Null(a.Reg.DataToken);
        Assert.Null(await OpenLinkAsync(fx.Server, a.Id, new string('0', 64), cts.Token));
    }

    [Fact]
    public async Task Hello_After_Register_On_The_Same_Connection_Closes_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        var s = a.Conn.GetStream();
        await ControlFraming.WriteAsync(s, new DataLinkHello { NodeIdHex = a.Id, Token = a.Reg.DataToken! }, cts.Token);
        ControlMessage? next;
        try { next = await ControlFraming.ReadAsync(s, cts.Token).WaitAsync(Short, cts.Token); }
        catch (IOException) { next = null; }
        Assert.Null(next); // closed, never accepted
        await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().All(x => x.NodeIdHex != a.Id), cts.Token);
    }

    [Fact]
    public async Task Frames_Relay_From_Link_To_Udp_And_From_Udp_To_Link()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token); // tcp member
        using var b = await RegisterAsync(fx, cts.Token); // udp member
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);
        Assert.NotNull(link);

        // tcp-link -> UDP
        await DataLinkFraming.WriteAsync(link!.GetStream(), Frame(a, b, "a-to-b-over-link"), cts.Token);
        var atB = await ReceiveUdpAsync(udpB, cts.Token);
        Assert.Equal("a-to-b-over-link", Body(atB));
        Assert.Equal(a.Kp.Id, atB.SrcId);

        // UDP -> tcp-link
        var back = Frame(b, a, "b-to-a-over-udp");
        await udpB.SendAsync(back, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), cts.Token);
        var atA = await ReceiveLinkAsync(link, cts.Token);
        Assert.Equal("b-to-a-over-udp", Body(atA));
        Assert.Equal(b.Kp.Id, atA.SrcId);
    }

    [Fact]
    public async Task Link_To_Link_Relay_Works()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var linkA = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);
        using var linkB = await OpenLinkAsync(fx.Server, b.Id, b.Reg.DataToken!, cts.Token);

        await DataLinkFraming.WriteAsync(linkA!.GetStream(), Frame(a, b, "tcp-to-tcp"), cts.Token);
        Assert.Equal("tcp-to-tcp", Body(await ReceiveLinkAsync(linkB!, cts.Token)));
    }

    [Fact]
    public async Task Spoofed_SrcId_On_A_Link_Is_Dropped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var c = await RegisterAsync(fx, cts.Token); // the identity A tries to impersonate
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);

        var s = link!.GetStream();
        await DataLinkFraming.WriteAsync(s, Frame(c, b, "spoofed"), cts.Token);
        await DataLinkFraming.WriteAsync(s, Frame(a, b, "genuine"), cts.Token);

        // The link is processed in order: had the spoof been relayed, it would arrive first.
        Assert.Equal("genuine", Body(await ReceiveUdpAsync(udpB, cts.Token)));
    }

    [Fact]
    public async Task Cross_Network_Frame_On_A_Link_Is_Dropped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);
        using var a = await RegisterAsync(fx, cts.Token);                  // default, tcp
        using var d = await RegisterAsync(fx, cts.Token);                  // default, udp (ordering witness)
        using var w = await RegisterAsync(fx, cts.Token, network: "work"); // other network, udp
        using var udpD = await UdpMemberAsync(fx, d, cts.Token);
        using var udpW = await UdpMemberAsync(fx, w, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);

        var s = link!.GetStream();
        await DataLinkFraming.WriteAsync(s, Frame(a, w, "cross-network"), cts.Token);
        await DataLinkFraming.WriteAsync(s, Frame(a, d, "same-network"), cts.Token);

        Assert.Equal("same-network", Body(await ReceiveUdpAsync(udpD, cts.Token))); // the link loop got past the cross-network frame
        await Task.Delay(200, cts.Token); // loopback slack: a relayed copy would have been sent BEFORE the witness frame
        Assert.Equal(0, udpW.Available);
    }

    [Fact]
    public async Task Stalled_Link_Consumer_Does_Not_Block_Relay_To_Others()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token); // sender, tcp
        using var b = await RegisterAsync(fx, cts.Token); // healthy receiver, udp
        using var c = await RegisterAsync(fx, cts.Token); // stalled receiver, tcp — never reads
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var linkA = await OpenLinkAsync(fx.Server, a.Id, a.Reg.DataToken!, cts.Token);
        using var linkC = await OpenLinkAsync(fx.Server, c.Id, c.Reg.DataToken!, cts.Token, receiveBuffer: 4096);
        Assert.NotNull(linkC);

        // ~14 MB toward C: far beyond C's socket buffers plus the 1024-frame queue, so C's writer is stuck and the
        // queue overflows. If enqueueing blocked, A's link loop would stall here and the marker below never arrive.
        var s = linkA!.GetStream();
        var bulk = Wire.Encode(UdpType.Data, a.Kp.Id, c.Kp.Id, new byte[1400]);
        for (int i = 0; i < 10_000; i++)
        {
            await DataLinkFraming.WriteAsync(s, bulk, cts.Token);
        }

        await DataLinkFraming.WriteAsync(s, Frame(a, b, "marker"), cts.Token);
        Assert.Equal("marker", Body(await ReceiveUdpAsync(udpB, cts.Token)));
        Assert.Equal("tcp", TransportOf(fx, c)); // the stalled link is still bound — only its own oldest frames are lost
    }
}
