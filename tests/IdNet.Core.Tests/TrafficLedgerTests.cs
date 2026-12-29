using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The additive per-node traffic ledger (plan sqlite-storage-and-server-dashboard task 07): exact byte
/// attribution over relayed frames (tx on sender / rx on receiver), the exit subset mirroring AccountExitTraffic's
/// classification by construction (exit_tx attributed to a known client sending toward a gateway member, exit_rx to a
/// known client receiving from one, only when BOTH ends are known members), unknown senders counted in totals but never
/// in the exit subset, departure clearing classification while pending counters survive, TakeDelta snapshot-and-zero
/// semantics (second take empty), and Restore handing failed writes back. End-to-end wiring through both relay loops +
/// reconciliation against GetExitTrafficForClient lives in <see cref="TrafficRelayWiringTests"/>.</summary>
public class TrafficLedgerTests
{
    private static readonly byte[] ClientA = Seed(0xA1);
    private static readonly byte[] ClientB = Seed(0xB2);
    private static readonly byte[] GatewayG = Seed(0xF1); // distinct prefix from A/B

    private static byte[] Seed(byte b)
    {
        var id = new byte[16];
        id[0] = b; // nodes key off their first 8 bytes — distinct seeds give distinct keys
        return id;
    }

    private static string Hex(byte[] id) => Convert.ToHexString(id).ToLowerInvariant();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tap_Attributes_Totals_And_Exit_Subset_Exactly_And_Second_Take_Is_Empty()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember(Hex(ClientA), present: true, gateway: false);
        ledger.SetMember(Hex(ClientB), present: true, gateway: false);
        ledger.SetMember(Hex(GatewayG), present: true, gateway: true);

        Assert.Empty(ledger.TakeDelta()); // nothing tapped yet

        ledger.Tap(ClientA, ClientB, 100); // plain peer relay: totals only
        ledger.Tap(ClientA, GatewayG, 200); // client → exit: exit_tx on the sending client
        ledger.Tap(GatewayG, ClientA, 300); // exit → client: exit_rx on the receiving client

        var d = ledger.TakeDelta();
        var a = d[Hex(ClientA)];
        Assert.Equal(300L, a.Tx);   // 100 (→B) + 200 (→G)
        Assert.Equal(300L, a.Rx);   // ←G
        Assert.Equal(200L, a.ExitTx);
        Assert.Equal(300L, a.ExitRx);

        var b = d[Hex(ClientB)];
        Assert.Equal(0L, b.Tx);     // B never sent
        Assert.Equal(100L, b.Rx);
        Assert.Equal(0L, b.ExitTx); // no gateway involved for B
        Assert.Equal(0L, b.ExitRx);

        var g = d[Hex(GatewayG)];
        Assert.Equal(300L, g.Tx);   // G's own relayed sends count in its totals…
        Assert.Equal(200L, g.Rx);
        Assert.Equal(0L, g.ExitTx); // …but the pair accounting attributes the exit subset to the CLIENT end only —
        Assert.Equal(0L, g.ExitRx); // exactly what GetExitTrafficForClient(clientId) reports per {client}:{exit} key.

        Assert.Empty(ledger.TakeDelta()); // snapshot-and-zero: everything was handed out
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Ends_Count_In_Totals_But_Never_In_Exit_Subset()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember(Hex(GatewayG), present: true, gateway: true);
        var stranger = Seed(0x51); // never registered

        ledger.Tap(stranger, GatewayG, 77); // dst IS a known gateway but src is unknown → AccountExitTraffic would early-return; no exit attribution
        ledger.Tap(GatewayG, stranger, 55); // symmetric: known gateway src, unknown dst → no exit attribution either

        var d = ledger.TakeDelta();
        Assert.Equal(77L, d[Hex(stranger)].Tx);
        Assert.Equal(55L, d[Hex(stranger)].Rx);
        Assert.Equal(0L, d[Hex(stranger)].ExitTx);
        Assert.Equal(0L, d[Hex(stranger)].ExitRx);
        Assert.Equal(55L, d[Hex(GatewayG)].Tx);
        Assert.Equal(77L, d[Hex(GatewayG)].Rx);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Departure_Clears_Classification_But_Counters_Keep_Accumulating()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember(Hex(ClientA), present: true, gateway: false);
        ledger.SetMember(Hex(GatewayG), present: true, gateway: true);
        ledger.Tap(ClientA, GatewayG, 10);
        Assert.NotEmpty(ledger.TakeDelta());

        ledger.SetMember(Hex(ClientA), present: false, gateway: false); // reaper eviction
        ledger.Tap(ClientA, GatewayG, 20);

        var a = ledger.TakeDelta()[Hex(ClientA)];
        Assert.Equal(20L, a.Tx);  // totals keep covering every relayed frame…
        Assert.Equal(0L, a.ExitTx); // …but the exit subset stops like AccountExitTraffic's member lookup would
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reregister_With_Flipped_Gateway_Flag_Changes_Classification()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember(Hex(ClientA), present: true, gateway: false);
        ledger.SetMember(Hex(ClientB), present: true, gateway: false);

        ledger.Tap(ClientA, ClientB, 10); // neither is a gateway → no exit bytes
        Assert.Equal(0L, ledger.TakeDelta()[Hex(ClientA)].ExitTx);

        ledger.SetMember(Hex(ClientB), present: true, gateway: true); // B re-registers advertising the gateway role
        ledger.Tap(ClientA, ClientB, 15);
        Assert.Equal(15L, ledger.TakeDelta()[Hex(ClientA)].ExitTx);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restore_Hands_Failed_Writes_Back_To_The_Next_Take()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember(Hex(ClientA), present: true, gateway: true);
        ledger.Tap(ClientA, ClientB, 42);
        var taken = ledger.TakeDelta();
        Assert.Empty(ledger.TakeDelta());

        ledger.Restore(Hex(ClientA), taken[Hex(ClientA)]);
        var again = ledger.TakeDelta();
        Assert.Equal(42L, again[Hex(ClientA)].Tx);
        Assert.Equal(0L, again[Hex(ClientA)].Rx);

        // Restoring an unseen node materializes it under the canonical hex identity.
        var fresh = Seed(0x91);
        ledger.Restore(Hex(fresh), new TrafficLedger.Delta(1, 2, 3, 4));
        var restored = ledger.TakeDelta()[Hex(fresh)];
        Assert.Equal(new TrafficLedger.Delta(1, 2, 3, 4), restored);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Non_Hex_And_Short_Ids_Are_Ignored_By_Cold_Path_EntryPoints()
    {
        var ledger = new TrafficLedger();
        ledger.SetMember("not-hex!!", present: true, gateway: true);   // defensive: registration ids are hex, garbage must not throw
        ledger.SetMember("aabb", present: true, gateway: true);        // valid hex but < 8 bytes → unkeyable
        ledger.Restore("zzz", new TrafficLedger.Delta(1, 1, 1, 1));
        Assert.Empty(ledger.TakeDelta()); // nothing recorded anywhere
    }
}

/// <summary>Task-07 wiring proof through the REAL relay loops: two clients + one gateway register over the control
/// plane, raw session-sealed datagrams traverse <c>UdpLoopAsync</c>, and the ledger's deltas match the exact on-wire byte counts
/// of the SENDER's sealed datagrams (the server re-seals per recipient; the taps count what it received)
/// AND reconcile with the untouched <c>_exitTraffic</c> Devices-column accounting (GetExitTrafficForClient) — exit_tx /
/// exit_rx attributed identically by construction because both taps ride the same successful-relay branch.</summary>
public class TrafficRelayWiringTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Relayed_Frames_Land_In_Ledger_With_Exact_Wire_Bytes_And_Reconcile_With_Exit_Accounting()
    {
        var ledger = new TrafficLedger();
        await using var fx = MeshServerFixture.Create(traffic: ledger);

        // Control connections stay open for the whole test: dropping one would run RemoveMember and relay would stop.
        var a = await RegisterNodeAsync(fx, gateway: false);
        var b = await RegisterNodeAsync(fx, gateway: false);
        var g = await RegisterNodeAsync(fx, gateway: true);

        using var sockA = new UdpClient();
        using var sockB = new UdpClient();
        using var sockG = new UdpClient();
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);

        // Learn every member's observed UDP endpoint WITHOUT relaying anything (WhoAmI is answered, never counted).
        foreach (var (sock, node) in new[] { (sockA, a), (sockB, b), (sockG, g) })
        {
            await DrainWhoAmiAsync(sock, node, serverEp);
        }

        Assert.Empty(ledger.TakeDelta()); // registration + whoami must not have tapped a single byte

        var fAb = a.Conn.SealDatagram(UdpType.Data, a.Id, b.Id, NewBody(7));   // peer-to-peer relay
        var fAg = a.Conn.SealDatagram(UdpType.Data, a.Id, g.Id, NewBody(100)); // client → exit
        var fGa = g.Conn.SealDatagram(UdpType.Data, g.Id, a.Id, NewBody(50));  // exit → client

        await sockA.SendAsync(fAb, serverEp);
        AssertRelayed(b, await ReceiveAsync(sockB), a, 7);
        await sockA.SendAsync(fAg, serverEp);
        AssertRelayed(g, await ReceiveAsync(sockG), a, 100);
        await sockG.SendAsync(fGa, serverEp);
        AssertRelayed(a, await ReceiveAsync(sockA), g, 50);

        // Sync barrier: UdpLoopAsync handles datagrams strictly one at a time, so a WhoAmI round-trip issued AFTER the
        // last data frame proves every preceding relay iteration — including its post-delivery tap line (the UDP send
        // happens BEFORE accounting) — has fully run. Receipt alone would race that gap.
        await DrainWhoAmiAsync(sockA, a, serverEp);

        var d = ledger.TakeDelta();
        Assert.Equal(fAb.Length + fAg.Length, d[a.Hex].Tx);
        Assert.Equal(fGa.Length, d[a.Hex].Rx);
        Assert.Equal(fAg.Length, d[a.Hex].ExitTx);
        Assert.Equal(fGa.Length, d[a.Hex].ExitRx);
        Assert.Equal(fAb.Length, d[b.Hex].Rx);
        Assert.Equal(0L, d[b.Hex].ExitTx); // B never touched the gateway
        Assert.Equal(fGa.Length, d[g.Hex].Tx);
        Assert.Equal(fAg.Length, d[g.Hex].Rx);

        Assert.Empty(ledger.TakeDelta());

        // Reconciliation: the ledger's exit subset for client A equals the untouched pair accounting byte-for-byte.
        var pairs = fx.Server.GetExitTrafficForClient(a.Hex);
        Assert.Equal(new ExitTrafficStats(fAg.Length, fGa.Length), pairs[g.Hex]);

        a.Conn.Dispose();
        b.Conn.Dispose();
        g.Conn.Dispose();
    }

    private readonly record struct Node(RawControlConn Conn, byte[] Id, string Hex);

    private static async Task<Node> RegisterNodeAsync(MeshServerFixture fx, bool gateway)
    {
        var name = "tw" + Guid.NewGuid().ToString("n")[..8];
        var cfg = fx.Clients.CreateClient(name, serverHost: "127.0.0.1");
        if (gateway)
        {
            fx.Clients.SetApprovedGateway(cfg.ClientId!, true); // plan #213: exit accounting keys off the EFFECTIVE role — an advertised gateway in these tests carries the approval
        }

        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        var hex = Identity.Display(kp.Id);
        using var cts = new CancellationTokenSource(Timeout);
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp,
            Convert.FromHexString(cfg.ServerPubHex), cfg.Network, name, cts.Token, gateway: gateway);
        Assert.NotNull(reg); // admitted — otherwise every later assertion is meaningless
        return new Node(conn, kp.Id, hex);
    }

    private static async Task DrainWhoAmiAsync(UdpClient sock, Node node, IPEndPoint serverEp)
    {
        await sock.SendAsync(node.Conn.SealDatagram(UdpType.WhoAmI, node.Id, new byte[16], []), serverEp);
        _ = await ReceiveAsync(sock); // the WhoAmIResp — drained so later receives are pure relay
    }

    /// <summary>The datagram the recipient got is the sender's envelope, re-sealed under the RECIPIENT's session.</summary>
    private static void AssertRelayed(Node to, byte[] datagram, Node from, int bodyLen)
    {
        Assert.True(to.Conn.TryOpenDatagram(datagram, out var env), "the relayed datagram must open under the recipient's session");
        Assert.Equal(UdpType.Data, env.Type);
        Assert.Equal(from.Id, env.SrcId);
        Assert.Equal(to.Id, env.DstId);
        Assert.Equal(bodyLen, env.Body.Length);
    }

    private static byte[] NewBody(int len) => new byte[len]; // zeros ride the wire verbatim; relay never inspects bodies

    private static async Task<byte[]> ReceiveAsync(UdpClient sock)
    {
        using var cts = new CancellationTokenSource(Timeout);
        try
        {
            return (await sock.ReceiveAsync(cts.Token)).Buffer;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("no datagram received within 5 s");
        }
    }

    private static string Hex(byte[] id) => Convert.ToHexString(id).ToLowerInvariant();
}
