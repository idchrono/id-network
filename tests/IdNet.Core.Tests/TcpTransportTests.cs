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
    // Issue #628: the in-process relay/accept/close outcomes these waits bound are sampled against a loaded host —
    // a full-suite run's thread-pool contention held a relayed frame past the old 5 s once. The budget only bounds how
    // long a real defect may take to surface; the test ceilings below outlast it.
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(20);

    private sealed class Raw(RawControlConn conn, Registered reg, KeyPair kp) : IDisposable
    {
        public RawControlConn Conn { get; } = conn;
        public Registered Reg { get; } = reg;
        public KeyPair Kp { get; } = kp;
        public string Id => Identity.Display(Kp.Id);

        public void Dispose() => Conn.Dispose();
    }

    private static async Task<Raw> RegisterAsync(MeshServerFixture fx, CancellationToken ct)
    {
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "raw", ct);
        Assert.Null(rej);
        Assert.NotNull(reg);
        return new Raw(conn, reg!, kp);
    }

    /// <summary>Opens a data-link for member <paramref name="m"/> with its own id and registration token.</summary>
    private static Task<TcpClient?> OpenLinkAsync(CoordinationServer server, Raw m, CancellationToken ct, int receiveBuffer = 0) =>
        OpenLinkAsync(server, m.Conn, m.Id, m.Reg.DataToken!, ct, receiveBuffer);

    /// <summary>Opens a second TCP connection whose first frame is a DataLinkHello sealed under <paramref name="sealer"/>'s
    /// session link-c2s key (as MeshNode does). Returns the connection when the server answered DataLinkAccepted — which must
    /// open under the same session's link-s2c key — or null when it closed the connection without writing a byte (refusal).</summary>
    private static async Task<TcpClient?> OpenLinkAsync(CoordinationServer server, RawControlConn sealer, string nodeIdHex, string token, CancellationToken ct, int receiveBuffer = 0)
    {
        var c = new TcpClient();
        if (receiveBuffer > 0)
        {
            c.ReceiveBufferSize = receiveBuffer;
        }

        await c.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        await c.GetStream().WriteAsync(Hello(sealer.LinkTx, nodeIdHex, token), ct);
        byte[]? reply;
        try { reply = await DataLinkFraming.ReadOpeningAsync(c.GetStream(), ct).WaitAsync(Short, ct); }
        catch (IOException) { reply = null; } // reset instead of a FIN — still a refusal
        if (reply is not null)
        {
            Assert.IsType<DataLinkAccepted>(DataLinkFraming.OpenOpening(sealer.LinkRx, reply)); // sealed under OUR session's link-s2c key
            return c;
        }

        c.Dispose();
        return null;
    }

    /// <summary>The wire bytes of a DataLinkHello sealed with <paramref name="tx"/>.</summary>
    private static byte[] Hello(SessionCipher tx, string nodeIdHex, string token) =>
        DataLinkFraming.SealOpening(tx, new DataLinkHello { NodeIdHex = nodeIdHex, Token = token });

    /// <summary>The sealed body (no length prefix) of a DataLinkHello carrying an extra <paramref name="extraChars"/>-char
    /// field — still a valid hello once opened (unknown JSON fields are ignored), but far bigger than a real one.</summary>
    private static byte[] PaddedHelloBody(SessionCipher tx, string nodeIdHex, string token, int extraChars)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(ControlFraming.Serialize(new DataLinkHello { NodeIdHex = nodeIdHex, Token = token }))!.AsObject();
        json["pad"] = new string('x', extraChars);
        return tx.Seal(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    /// <summary>Sends <paramref name="hello"/> as the first frame of a fresh connection and asserts the server closes it
    /// without writing a single byte (no accept, no error — a silent refusal).</summary>
    private static async Task AssertClosedSilentlyAsync(CoordinationServer server, byte[] hello, CancellationToken ct)
    {
        using var c = await ControlClient.SendRawAsync(server, hello, ct);
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(c));
    }

    /// <summary>A UDP member: binds a loopback socket and probes WhoAmI (sealed under its session) so the server learns its endpoint.</summary>
    private static async Task<UdpClient> UdpMemberAsync(MeshServerFixture fx, Raw m, CancellationToken ct)
    {
        var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var probe = m.Conn.SealDatagram(UdpType.WhoAmI, m.Kp.Id, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty);
        await u.SendAsync(probe, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), ct);
        await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().Any(x => x.NodeIdHex == m.Id && x.ObservedUdp is not null), ct);
        var resp = await u.ReceiveAsync(ct).AsTask().WaitAsync(Short, ct); // consume the WhoAmIResp so the socket starts empty
        Assert.True(m.Conn.TryOpenDatagram(resp.Buffer, out var p) && p.Type == UdpType.WhoAmIResp);
        return u;
    }

    /// <summary>Next relayed datagram on a UDP member's socket, opened under that member's session (WhoAmI replies skipped).</summary>
    private static async Task<Wire.Parsed> ReceiveUdpAsync(Raw m, UdpClient u, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(Short);
        while (true)
        {
            var r = await u.ReceiveAsync(t.Token);
            Assert.True(m.Conn.TryOpenDatagram(r.Buffer, out var p));
            if (p.Type != UdpType.WhoAmIResp)
            {
                return p;
            }
        }
    }

    /// <summary>Next datagram on a member's data-link, opened under that member's session link-s2c key (never its udp key).</summary>
    private static async Task<Wire.Parsed> ReceiveLinkAsync(Raw m, TcpClient link, CancellationToken ct)
    {
        var frame = await DataLinkFraming.ReadAsync(link.GetStream(), ct).WaitAsync(Short, ct);
        Assert.NotNull(frame);
        Assert.False(m.Conn.UdpRx.TryOpen(frame, out _)); // the link plane has its own keys
        Assert.True(m.Conn.TryOpenLinkDatagram(frame, out var p));
        return p;
    }

    /// <summary>A Data envelope from <paramref name="src"/> to <paramref name="dst"/> for UDP, sealed under
    /// <paramref name="sealedBy"/>'s session udp-c2s key (default: the sender's own — a different one forges the srcId).</summary>
    private static byte[] Frame(Raw src, Raw dst, string body, Raw? sealedBy = null) =>
        (sealedBy ?? src).Conn.SealDatagram(UdpType.Data, src.Kp.Id, dst.Kp.Id, System.Text.Encoding.UTF8.GetBytes(body));

    /// <summary>The same for a data-link: sealed under the session's link-c2s key.</summary>
    private static byte[] LinkFrame(Raw src, Raw dst, string body, Raw? sealedBy = null) =>
        (sealedBy ?? src).Conn.SealLinkDatagram(UdpType.Data, src.Kp.Id, dst.Kp.Id, System.Text.Encoding.UTF8.GetBytes(body));

    private static string Body(Wire.Parsed p) => System.Text.Encoding.UTF8.GetString(p.Body.Span);

    private static string? TransportOf(MeshServerFixture fx, Raw m) =>
        fx.Server.SnapshotMembers().FirstOrDefault(x => x.NodeIdHex == m.Id)?.Transport;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Registered_Carries_A_Fresh_DataToken_Per_Registration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        Assert.NotNull(a.Reg.DataToken);
        Assert.Equal(64, a.Reg.DataToken!.Length); // hex of 32 random bytes
        Assert.Equal(32, Convert.FromHexString(a.Reg.DataToken).Length);
        Assert.NotEqual(a.Reg.DataToken, b.Reg.DataToken);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Good_Hello_Is_Accepted_And_Transport_Flips_To_Tcp_And_Back()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        Assert.Equal("udp", TransportOf(fx, a));

        var link = await OpenLinkAsync(fx.Server, a, cts.Token);
        Assert.NotNull(link);
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, a) == "tcp", cts.Token);
        // The management-plane projection (web API clients table) reports the same path.
        Assert.Equal("tcp", fx.Server.GetDevices().Single(d => d.NodeIdHex == a.Id).Transport);

        link!.Dispose(); // link gone, member stays registered over its control channel
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, a) == "udp", cts.Token);
        Assert.Contains(fx.Server.SnapshotMembers(), x => x.NodeIdHex == a.Id);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wrong_Token_And_Unknown_Node_Are_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        var wrong = new string('0', 64);
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.LinkTx, a.Id, wrong), cts.Token);
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.LinkTx, a.Id, "not-hex"), cts.Token);

        var (_, stranger) = fx.Mint(); // a valid record, but never registered on the server
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.LinkTx, Identity.Display(stranger.Id), a.Reg.DataToken!), cts.Token); // a's own session must name a's own node
        Assert.Equal("udp", TransportOf(fx, a));
        Assert.NotNull(await OpenLinkAsync(fx.Server, a, cts.Token)); // the refusals left a's session usable
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Hello_Under_A_Wrong_Key_Is_Closed_Silently()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        using var foreign = SessionCipher.ForDatagrams(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)); // nobody's link key
        await AssertClosedSilentlyAsync(fx.Server, Hello(foreign, a.Id, a.Reg.DataToken!), cts.Token);
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.UdpTx, a.Id, a.Reg.DataToken!), cts.Token); // a's session, but its udp key — the link plane has its own

        Assert.Equal("udp", TransportOf(fx, a));
        using var ok = await OpenLinkAsync(fx.Server, a, cts.Token);
        Assert.NotNull(ok);
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, a) == "tcp", cts.Token);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Foreign_Token_Under_Another_Session_Is_Closed_Silently()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);

        // A holds a valid session but presents B's identity and token: the hello opens under A's session, whose member's token it is not.
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.LinkTx, b.Id, b.Reg.DataToken!), cts.Token);
        await AssertClosedSilentlyAsync(fx.Server, Hello(a.Conn.LinkTx, a.Id, b.Reg.DataToken!), cts.Token);
        Assert.Equal("udp", TransportOf(fx, a));
        Assert.Equal("udp", TransportOf(fx, b));

        using var linkB = await OpenLinkAsync(fx.Server, b, cts.Token); // B's own hello still binds — to B's session
        Assert.NotNull(linkB);
        await ControlClient.WaitUntilAsync(() => TransportOf(fx, b) == "tcp", cts.Token);
        Assert.Equal("udp", TransportOf(fx, a));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Replayed_Hello_Is_Closed_Silently()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        var hello = Hello(a.Conn.LinkTx, a.Id, a.Reg.DataToken!);
        using var first = await ControlClient.SendRawAsync(fx.Server, hello, cts.Token);
        var reply = await DataLinkFraming.ReadOpeningAsync(first.GetStream(), cts.Token).WaitAsync(Short, cts.Token);
        Assert.IsType<DataLinkAccepted>(DataLinkFraming.OpenOpening(a.Conn.LinkRx, reply!));

        await AssertClosedSilentlyAsync(fx.Server, hello, cts.Token); // the same bytes again: the session's replay window refuses them
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Oversized_Opening_Is_Not_Opened_And_Leaves_The_Replay_Window_Untouched()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        using var bigTx = SessionCipher.ForDatagrams(key);
        using var smallTx = SessionCipher.ForDatagrams(key); // a second sender on the same key: its first seal takes the same seq
        using var rx = SessionCipher.ForDatagrams(key);
        var oversized = PaddedHelloBody(bigTx, "node", "token", 5_000);
        Assert.True(oversized.Length > DataLinkFraming.MaxOpening);
        using (var probe = SessionCipher.ForDatagrams(key))
        {
            Assert.True(probe.TryOpen(oversized, out _)); // validly sealed — only its size refuses it
        }

        Assert.Null(DataLinkFraming.OpenOpening(rx, oversized));
        var legal = DataLinkFraming.SealOpening(smallTx, new DataLinkHello { NodeIdHex = "node", Token = "token" });
        Assert.IsType<DataLinkHello>(DataLinkFraming.OpenOpening(rx, legal.AsSpan(4))); // same seq: the refusal never marked the window
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Oversized_Hello_Under_The_Right_Key_Is_Closed_Silently()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);

        var body = PaddedHelloBody(a.Conn.LinkTx, a.Id, a.Reg.DataToken!, 5_000); // right key, node and token — only the size is wrong
        var frame = new byte[4 + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(4));
        await AssertClosedSilentlyAsync(fx.Server, frame, cts.Token);
        Assert.Equal("udp", TransportOf(fx, a));

        using var ok = await OpenLinkAsync(fx.Server, a, cts.Token); // a normal hello on a new connection still binds
        Assert.NotNull(ok);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Link_Is_Bound_To_Its_Session_And_Closes_With_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfg, kp) = fx.Mint();
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);
        var (c1, r1, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "raw", cts.Token);
        using var _c1 = c1;
        using var link = await OpenLinkAsync(fx.Server, c1, Identity.Display(kp.Id), r1!.DataToken!, cts.Token);
        Assert.NotNull(link);

        // A re-registration retires the session the link was bound to: the server closes the link with it.
        var (c2, _, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "raw", cts.Token);
        using var _c2 = c2;
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(link!));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stale_Token_From_A_Previous_Registration_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var (cfg, kp) = fx.Mint();
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);
        var (c1, r1, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "raw", cts.Token);
        using var _c1 = c1;
        var (c2, r2, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "raw", cts.Token);
        using var _c2 = c2;
        Assert.NotEqual(r1!.DataToken, r2!.DataToken);

        await AssertClosedSilentlyAsync(fx.Server, Hello(c1.LinkTx, Identity.Display(kp.Id), r1.DataToken!), cts.Token); // the retired session's keys open nothing
        await AssertClosedSilentlyAsync(fx.Server, Hello(c2.LinkTx, Identity.Display(kp.Id), r1.DataToken!), cts.Token); // the current session, the old token
        using var ok = await OpenLinkAsync(fx.Server, c2, Identity.Display(kp.Id), r2.DataToken!, cts.Token);
        Assert.NotNull(ok);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Hello_After_Register_On_The_Same_Connection_Closes_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Frames_Relay_From_Link_To_Udp_And_From_Udp_To_Link()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token); // tcp member
        using var b = await RegisterAsync(fx, cts.Token); // udp member
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a, cts.Token);
        Assert.NotNull(link);

        // tcp-link -> UDP
        await DataLinkFraming.WriteAsync(link!.GetStream(), LinkFrame(a, b, "a-to-b-over-link"), cts.Token);
        var atB = await ReceiveUdpAsync(b, udpB, cts.Token);
        Assert.Equal("a-to-b-over-link", Body(atB));
        Assert.Equal(a.Kp.Id, atB.SrcId);

        // UDP -> tcp-link
        var back = Frame(b, a, "b-to-a-over-udp");
        await udpB.SendAsync(back, new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort), cts.Token);
        var atA = await ReceiveLinkAsync(a, link, cts.Token);
        Assert.Equal("b-to-a-over-udp", Body(atA));
        Assert.Equal(b.Kp.Id, atA.SrcId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Link_To_Link_Relay_Works()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var linkA = await OpenLinkAsync(fx.Server, a, cts.Token);
        using var linkB = await OpenLinkAsync(fx.Server, b, cts.Token);

        await DataLinkFraming.WriteAsync(linkA!.GetStream(), LinkFrame(a, b, "tcp-to-tcp"), cts.Token);
        Assert.Equal("tcp-to-tcp", Body(await ReceiveLinkAsync(b, linkB!, cts.Token)));

        await DataLinkFraming.WriteAsync(linkB!.GetStream(), LinkFrame(b, a, "tcp-to-tcp-back"), cts.Token); // and the other way
        var atA = await ReceiveLinkAsync(a, linkA, cts.Token);
        Assert.Equal("tcp-to-tcp-back", Body(atA));
        Assert.Equal(b.Kp.Id, atA.SrcId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Udp_Keyed_Frame_On_A_Link_Is_Dropped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a, cts.Token);

        var s = link!.GetStream();
        await DataLinkFraming.WriteAsync(s, Frame(a, b, "udp-keyed"), cts.Token); // a's session, but its udp key: not a link datagram
        await DataLinkFraming.WriteAsync(s, LinkFrame(a, b, "link-keyed"), cts.Token);
        Assert.Equal("link-keyed", Body(await ReceiveUdpAsync(b, udpB, cts.Token))); // processed in order: the first never relayed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Spoofed_SrcId_On_A_Link_Is_Dropped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var c = await RegisterAsync(fx, cts.Token); // the identity A tries to impersonate
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var link = await OpenLinkAsync(fx.Server, a, cts.Token);

        var s = link!.GetStream();
        await DataLinkFraming.WriteAsync(s, LinkFrame(c, b, "spoofed", sealedBy: a), cts.Token); // A's own session, C's srcId
        await DataLinkFraming.WriteAsync(s, LinkFrame(a, b, "genuine"), cts.Token);

        // The link is processed in order: had the spoof been relayed, it would arrive first.
        Assert.Equal("genuine", Body(await ReceiveUdpAsync(b, udpB, cts.Token)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stalled_Link_Consumer_Does_Not_Block_Relay_To_Others()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // the 10k-frame flood + a widened relay wait must both fit
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token); // sender, tcp
        using var b = await RegisterAsync(fx, cts.Token); // healthy receiver, udp
        using var c = await RegisterAsync(fx, cts.Token); // stalled receiver, tcp — never reads
        using var udpB = await UdpMemberAsync(fx, b, cts.Token);
        using var linkA = await OpenLinkAsync(fx.Server, a, cts.Token);
        using var linkC = await OpenLinkAsync(fx.Server, c, cts.Token, receiveBuffer: 4096);
        Assert.NotNull(linkC);

        // ~14 MB toward C: far beyond C's socket buffers plus the 1024-frame queue, so C's writer is stuck and the
        // queue overflows. If enqueueing blocked, A's link loop would stall here and the marker below never arrive.
        var s = linkA!.GetStream();
        var bulk = new byte[1400];
        for (int i = 0; i < 10_000; i++)
        {
            await DataLinkFraming.WriteAsync(s, a.Conn.SealLinkDatagram(UdpType.Data, a.Kp.Id, c.Kp.Id, bulk), cts.Token); // sealed per frame: a repeated datagram is a replay
        }

        await DataLinkFraming.WriteAsync(s, LinkFrame(a, b, "marker"), cts.Token);
        Assert.Equal("marker", Body(await ReceiveUdpAsync(b, udpB, cts.Token)));
        Assert.Equal("tcp", TransportOf(fx, c)); // the stalled link is still bound — only its own oldest frames are lost
    }
}
