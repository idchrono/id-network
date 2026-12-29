using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan per-client-keys, the UDP plane: every datagram between a client and the server is
/// <c>[nonce 12][AEAD_udp(seq ‖ padLen ‖ Wire datagram ‖ pad)]</c> under the client's own session. The server finds the
/// session by source endpoint (trial over the active sessions on a miss), drops replays and anything no session opens
/// without a reply, answers WhoAmI sealed, and forgets a session's keys the moment the session ends. Driven with raw
/// registered members (no MeshNode) so every assertion targets the wire.</summary>
public class UdpSessionPlaneTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);

    private sealed record Member(RawControlConn Conn, KeyPair Kp) : IDisposable
    {
        public byte[] Id => Kp.Id;
        public string Hex => Identity.Display(Kp.Id);

        public byte[] WhoAmI() => Conn.SealDatagram(UdpType.WhoAmI, Id, [], []);

        public void Dispose() => Conn.Dispose();
    }

    private static async Task<Member> RegisterAsync(MeshServerFixture fx, CancellationToken ct)
    {
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "udp-plane", ct);
        Assert.Null(rej);
        Assert.NotNull(reg);
        return new Member(conn, kp);
    }

    private static IPEndPoint ServerEp(MeshServerFixture fx) => new(IPAddress.Loopback, fx.Server.UdpPort);

    private static UdpClient Socket() => new(new IPEndPoint(IPAddress.Loopback, 0));

    /// <summary>The next datagram on <paramref name="sock"/>, or null when none arrives within <paramref name="wait"/>. The
    /// receive itself is cancelled on timeout, so no abandoned read steals a later datagram.</summary>
    private static async Task<byte[]?> ReceiveOrNullAsync(UdpClient sock, TimeSpan wait, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try { return (await sock.ReceiveAsync(timeout.Token)).Buffer; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>Sends a WhoAmI sealed under <paramref name="m"/>'s session from <paramref name="sock"/> and returns the opened reply.</summary>
    private static async Task<Wire.Parsed> WhoAmIAsync(MeshServerFixture fx, Member m, UdpClient sock, CancellationToken ct)
    {
        await sock.SendAsync(m.WhoAmI(), ServerEp(fx), ct);
        var reply = await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(reply);
        Assert.True(m.Conn.TryOpenDatagram(reply!, out var env), "the WhoAmIResp must open under the member's own session");
        Assert.Equal(UdpType.WhoAmIResp, env.Type);
        return env;
    }

    private static bool HasPlainMagic(ReadOnlySpan<byte> datagram)
    {
        Span<byte> magic = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(magic, Wire.Magic);
        return datagram.IndexOf(magic) >= 0;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Replayed_Datagram_And_Replayed_WhoAmI_Are_Dropped_Without_Any_Reply()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // #628: must outlast the 5 s receives plus the 27 s relayed-counter wait below
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var b = await RegisterAsync(fx, cts.Token);
        using var sockA = Socket();
        using var sockB = Socket();
        await WhoAmIAsync(fx, a, sockA, cts.Token);
        await WhoAmIAsync(fx, b, sockB, cts.Token);

        // A replayed WhoAmI: the first copy is answered, the byte-identical second one is not.
        var probe = a.WhoAmI();
        await sockA.SendAsync(probe, ServerEp(fx), cts.Token);
        Assert.NotNull(await ReceiveOrNullAsync(sockA, TimeSpan.FromSeconds(5), cts.Token));
        var dropped = fx.Server.UdpDroppedCount;
        await sockA.SendAsync(probe, ServerEp(fx), cts.Token);
        Assert.Null(await ReceiveOrNullAsync(sockA, Quiet, cts.Token)); // no reply to a replay — nothing to fingerprint
        Assert.True(fx.Server.UdpDroppedCount > dropped, "the replay is counted in dropped=");

        // A replayed data datagram: relayed once, never twice.
        var data = a.Conn.SealDatagram(UdpType.Data, a.Id, b.Id, [7, 7, 7]);
        var relayedBeforeData = fx.Server.UdpRelayedCount;
        await sockA.SendAsync(data, ServerEp(fx), cts.Token);
        var first = await ReceiveOrNullAsync(sockB, TimeSpan.FromSeconds(5), cts.Token);
        Assert.NotNull(first);
        Assert.True(b.Conn.TryOpenDatagram(first!, out var env));
        Assert.Equal(a.Id, env.SrcId);
        // Issue #628: the server bumps the relayed counter AFTER the loopback relay has already delivered to B, so under a
        // storm the UDP-loop thread can be descheduled between the two — B receives the datagram (and this test proceeds)
        // before the increment is visible, and a one-shot baseline reads the stale pre-increment value (observed: the
        // replay check then compared 0 against the just-landed 1). Wait for the first relay's increment to land before
        // baselining; the claim (the replay is never relayed — the counter stays put) is unchanged.
        await ControlClient.WaitUntilAsync(() => fx.Server.UdpRelayedCount > relayedBeforeData, cts.Token, 25_000);
        var relayed = fx.Server.UdpRelayedCount;
        await sockA.SendAsync(data, ServerEp(fx), cts.Token);
        Assert.Null(await ReceiveOrNullAsync(sockB, Quiet, cts.Token));
        Assert.Equal(relayed, fx.Server.UdpRelayedCount);

        // A fresh datagram (next seq) still flows: the replay did not poison the window.
        await sockA.SendAsync(a.Conn.SealDatagram(UdpType.Data, a.Id, b.Id, [8]), ServerEp(fx), cts.Token);
        var next = await ReceiveOrNullAsync(sockB, TimeSpan.FromSeconds(5), cts.Token);
        Assert.NotNull(next);
        Assert.True(b.Conn.TryOpenDatagram(next!, out var nextEnv));
        Assert.Equal([8], nextEnv.Body.ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Datagram_From_A_New_Source_Endpoint_Is_Matched_By_Trial_And_Moves_The_Relay_Target()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var oldest = await RegisterAsync(fx, cts.Token); // the trial goes newest first — the oldest session is the worst case
        using var mid = await RegisterAsync(fx, cts.Token);
        using var newest = await RegisterAsync(fx, cts.Token);
        using var first = Socket();
        await WhoAmIAsync(fx, newest, first, cts.Token);

        // Two endpoints the server has never seen: only the trial over the active sessions can attribute them.
        using var roamed = Socket();
        var env = await WhoAmIAsync(fx, oldest, roamed, cts.Token);
        Assert.Equal(oldest.Id, env.DstId);
        Assert.Equal(roamed.Client.LocalEndPoint, Wire.DecodeEndpoint(env.Body.Span)); // the reply reports the new endpoint
        Assert.Equal(roamed.Client.LocalEndPoint!.ToString(), fx.Server.SnapshotMembers().Single(m => m.NodeIdHex == oldest.Hex).ObservedUdp);

        // The newest member roams too: its old endpoint mapping does not stand in the way.
        using var moved = Socket();
        await WhoAmIAsync(fx, newest, moved, cts.Token);
        Assert.Equal(moved.Client.LocalEndPoint!.ToString(), fx.Server.SnapshotMembers().Single(m => m.NodeIdHex == newest.Hex).ObservedUdp);
        Assert.Null(fx.Server.SnapshotMembers().Single(m => m.NodeIdHex == mid.Hex).ObservedUdp); // nobody else's endpoint moved
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Datagrams_No_Session_Opens_Are_Dropped_Silently_And_Counted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        using var a = await RegisterAsync(fx, cts.Token);
        using var sock = Socket();
        await WhoAmIAsync(fx, a, sock, cts.Token); // the endpoint is mapped: the hot path is tried first, then the trial

        using var stranger = SessionCipher.ForDatagrams(KeyPair.Generate().Public); // a well-formed datagram under a key no session holds
        var noise = new[]
        {
            new byte[] { 1, 2, 3 },                                                   // garbage, shorter than any sealed datagram
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(120),        // garbage of a plausible length
            Wire.Encode(UdpType.WhoAmI, a.Id, [], []),                               // a PLAIN WhoAmI naming a real member
            stranger.Seal(Wire.Encode(UdpType.WhoAmI, a.Id, [], [])),                // sealed, but under foreign keys
        };
        var dropped = fx.Server.UdpDroppedCount;
        foreach (var d in noise)
        {
            await sock.SendAsync(d, ServerEp(fx), cts.Token);
        }

        Assert.Null(await ReceiveOrNullAsync(sock, Quiet, cts.Token)); // not a single byte back
        await ControlClient.WaitUntilAsync(() => fx.Server.UdpDroppedCount >= dropped + noise.Length, cts.Token);

        await WhoAmIAsync(fx, a, sock, cts.Token); // the genuine member is unaffected
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task WhoAmI_And_WhoAmIResp_Are_Sealed_On_The_Wire()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        // What a real MeshNode puts on the wire: point its data port at a capture socket and record its first WhoAmI.
        using var capture = Socket();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { ServerUdp = (IPEndPoint)capture.Client.LocalEndPoint! });
        await node.StartAsync(cts.Token);
        var nodeProbe = await ReceiveOrNullAsync(capture, TimeSpan.FromSeconds(5), cts.Token);
        Assert.NotNull(nodeProbe);
        Assert.False(Wire.TryParse(nodeProbe!, out _)); // not a plain envelope
        Assert.False(HasPlainMagic(nodeProbe!));         // no constant magic anywhere
        Assert.True(nodeProbe!.Length >= SessionCipher.Overhead + 37); // nonce ‖ AEAD(seq ‖ padLen ‖ 37-byte envelope ‖ pad) ‖ tag

        // ...and what the server answers: sealed for the member alone.
        using var a = await RegisterAsync(fx, cts.Token);
        using var sock = Socket();
        var probe = a.WhoAmI();
        Assert.False(HasPlainMagic(probe));
        await sock.SendAsync(probe, ServerEp(fx), cts.Token);
        var reply = await ReceiveOrNullAsync(sock, TimeSpan.FromSeconds(5), cts.Token);
        Assert.NotNull(reply);
        Assert.False(Wire.TryParse(reply!, out _));
        Assert.False(HasPlainMagic(reply!));
        Assert.True(a.Conn.TryOpenDatagram(reply!, out var env));
        Assert.Equal(UdpType.WhoAmIResp, env.Type);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Session_Ended_By_Control_Eof_Or_Eviction_Stops_Opening_Datagrams()
    {
        // #628: 60 s hang-net — the test's own op stack (three registrations + three WhoAmI round trips + the eviction
        // wait) is thread-pool driven end to end and a storm-stalled stack outlasted the old 20 s, which fired inside
        // the quiet-window receive below (observed: the cancellation read as an OperationCanceledException). The quiet
        // windows and the null answers are the claim — the hang-net only bounds a hung test, never the outcome.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var left = await RegisterAsync(fx, cts.Token);
        using var evicted = await RegisterAsync(fx, cts.Token);
        using var stays = await RegisterAsync(fx, cts.Token);
        using var sockLeft = Socket();
        using var sockEvicted = Socket();
        using var sockStays = Socket();
        await WhoAmIAsync(fx, left, sockLeft, cts.Token);
        await WhoAmIAsync(fx, evicted, sockEvicted, cts.Token);
        await WhoAmIAsync(fx, stays, sockStays, cts.Token);

        left.Conn.Tcp.Dispose(); // control EOF: the server removes the member
        Assert.True(fx.Server.EvictMember(evicted.Hex)); // the revoke path
        await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().All(m => m.NodeIdHex != left.Hex && m.NodeIdHex != evicted.Hex), cts.Token);

        // Fresh (never replayed) datagrams under the removed sessions: from the known endpoints (the hot path) and from a
        // new one (the trial) — none is answered.
        using var elsewhere = Socket();
        await sockLeft.SendAsync(left.WhoAmI(), ServerEp(fx), cts.Token);
        await sockEvicted.SendAsync(evicted.WhoAmI(), ServerEp(fx), cts.Token);
        await elsewhere.SendAsync(left.WhoAmI(), ServerEp(fx), cts.Token);
        Assert.Null(await ReceiveOrNullAsync(sockLeft, Quiet, cts.Token));
        Assert.Null(await ReceiveOrNullAsync(sockEvicted, TimeSpan.FromMilliseconds(100), cts.Token));
        Assert.Null(await ReceiveOrNullAsync(elsewhere, TimeSpan.FromMilliseconds(100), cts.Token));

        await WhoAmIAsync(fx, stays, sockStays, cts.Token); // the remaining member keeps its plane
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Reregistration_Retires_The_Previous_Sessions_Datagram_Keys()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();
        var (cfg, kp) = fx.Mint();
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);
        var (c1, r1, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "rereg", cts.Token);
        using var first = new Member(c1, kp);
        Assert.NotNull(r1);
        using var sock = Socket();
        await WhoAmIAsync(fx, first, sock, cts.Token);

        var (c2, r2, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "rereg", cts.Token);
        using var second = new Member(c2, kp);
        Assert.NotNull(r2);

        await sock.SendAsync(first.WhoAmI(), ServerEp(fx), cts.Token);
        Assert.Null(await ReceiveOrNullAsync(sock, Quiet, cts.Token)); // the superseded session's keys open nothing
        await WhoAmIAsync(fx, second, sock, cts.Token);                  // the new session's do
    }
}
